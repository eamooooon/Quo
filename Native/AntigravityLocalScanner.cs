using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using CodexBar.Windows.Data;
using Microsoft.Data.Sqlite;

namespace CodexBar.Windows.Native;

/// Pure C# incremental Antigravity local scanner:
/// reads `conversations/*.db` (exact protobuf turns), `conversation_summaries.db` (titles/parents),
/// and `sidecar_data/usage-monitor/panel/data/trajectory_store.sqlite` (legacy estimated sessions),
/// caching each unchanged `.db` by `(size, mtime)` for sub-20ms warm refreshes.
public sealed class AntigravityLocalScanner
{
    private const int IndexVersion = 3;

    private static readonly Dictionary<string, string> EnumModelIds = new(StringComparer.Ordinal)
    {
        ["MODEL_GOOGLE_GEMINI_2_5_FLASH"] = "gemini-2.5-flash",
        ["MODEL_GOOGLE_GEMINI_2_5_FLASH_LITE"] = "gemini-2.5-flash-lite",
        ["MODEL_GOOGLE_GEMINI_2_5_FLASH_THINKING"] = "gemini-2.5-flash-thinking",
        ["MODEL_CLAUDE_4_5_SONNET"] = "claude-sonnet-4-5",
        ["MODEL_CLAUDE_4_5_SONNET_THINKING"] = "claude-sonnet-4-5-thinking",
    };

    private static readonly JsonSerializerOptions IndexJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly PricingCatalog pricing;
    private NativeIndex? index;

    public AntigravityLocalScanner()
    {
        this.pricing = PricingCatalog.LoadDefault();
    }

    public sealed record ScanOutput(CostPayload Cost, CodexHistory History);

    public ScanOutput Scan(bool forceRescan = false, int historyDays = 30)
    {
        this.gate.Wait();
        try
        {
            if (forceRescan || this.index == null)
            {
                this.index = forceRescan ? new NativeIndex() : LoadIndex();
            }

            var appData = AntigravityAppDataDir();
            var dirty = false;
            var activePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var convDir = Path.Combine(appData, "conversations");
            if (Directory.Exists(convDir))
            {
                foreach (var dbPath in SafeEnumerateDbs(convDir))
                {
                    activePaths.Add(dbPath);
                    var stamp = FileStampString(dbPath);
                    if (stamp.Length == 0)
                    {
                        continue;
                    }
                    if (this.index.Databases.TryGetValue(dbPath, out var cached) && cached.Stamp == stamp)
                    {
                        continue;
                    }
                    var parsed = this.ReadConversationDb(dbPath, stamp);
                    if (parsed != null)
                    {
                        this.index.Databases[dbPath] = parsed;
                        dirty = true;
                    }
                }
            }

            foreach (var stale in this.index.Databases.Keys.Where(k => !activePaths.Contains(k)).ToList())
            {
                this.index.Databases.Remove(stale);
                dirty = true;
            }

            // Refresh usage-monitor trajectory ledger if changed.
            var ledgerPath = Path.Combine(appData, "sidecar_data", "usage-monitor", "panel", "data", "trajectory_store.sqlite");
            if (File.Exists(ledgerPath))
            {
                var ledgerStamp = FileStampString(ledgerPath);
                if (ledgerStamp.Length > 0 && this.index.LedgerStamp != ledgerStamp)
                {
                    this.index.Ledger = this.ReadLedger(ledgerPath);
                    this.index.LedgerStamp = ledgerStamp;
                    dirty = true;
                }
            }

            if (dirty)
            {
                SaveIndex(this.index);
            }

            var summaries = ReadSummaries(Path.Combine(appData, "conversation_summaries.db"));
            var cost = BuildCostPayload(this.index.Databases.Values, historyDays);
            var history = BuildHistory(this.index.Databases.Values, this.index.Ledger, summaries);
            return new ScanOutput(cost, history);
        }
        finally
        {
            this.gate.Release();
        }
    }

    private DbRecord? ReadConversationDb(string dbPath, string stamp)
    {
        var sessionId = Path.GetFileNameWithoutExtension(dbPath);
        try
        {
            using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Cache=Shared");
            conn.Open();

            // 1. Read optional step timestamps/metadata for fallback timestamps.
            var stepTimesByUuid = new Dictionary<string, long>(StringComparer.Ordinal);
            var stepTimesByBot = new Dictionary<string, long>(StringComparer.Ordinal);
            try
            {
                using var stepCmd = conn.CreateCommand();
                stepCmd.CommandText = "SELECT metadata FROM steps WHERE typeof(metadata) = 'blob'";
                using var sr = stepCmd.ExecuteReader();
                while (sr.Read())
                {
                    if (sr.IsDBNull(0))
                    {
                        continue;
                    }
                    var bytes = (byte[])sr[0];
                    var meta = ParseStepMetadata(bytes);
                    if (meta.TimestampMs is { } ms)
                    {
                        if (!string.IsNullOrWhiteSpace(meta.StepUuid))
                        {
                            stepTimesByUuid[meta.StepUuid!] = ms;
                        }
                        if (!string.IsNullOrWhiteSpace(meta.BotId))
                        {
                            stepTimesByBot[meta.BotId!] = ms;
                        }
                    }
                }
            }
            catch (SqliteException)
            {
            }

            // 2. Read gen_metadata turns.
            var rawTurns = new List<(long RowIdx, ParsedTurn Turn)>();
            try
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT idx, data FROM gen_metadata WHERE typeof(data) = 'blob'";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    if (reader.IsDBNull(0) || reader.IsDBNull(1))
                    {
                        continue;
                    }
                    var idx = reader.GetInt64(0);
                    var bytes = (byte[])reader[1];
                    var turn = ParseTurn(bytes);
                    if (turn == null)
                    {
                        continue;
                    }
                    if (turn.TimestampMs == null)
                    {
                        if (!string.IsNullOrWhiteSpace(turn.StepUuid) && stepTimesByUuid.TryGetValue(turn.StepUuid!, out var ts1))
                        {
                            turn.TimestampMs = ts1;
                        }
                        else if (!string.IsNullOrWhiteSpace(turn.Usage?.BotId) && stepTimesByBot.TryGetValue(turn.Usage!.BotId!, out var ts2))
                        {
                            turn.TimestampMs = ts2;
                        }
                    }
                    rawTurns.Add((idx, turn));
                }
            }
            catch (SqliteException)
            {
                return null;
            }

            // Build label -> model map for turns that omit explicit model.
            var modelsByLabel = new Dictionary<string, string>(StringComparer.Ordinal);
            var conflictedLabels = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (_, turn) in rawTurns)
            {
                if (!string.IsNullOrWhiteSpace(turn.Label) && !string.IsNullOrWhiteSpace(turn.Model))
                {
                    if (modelsByLabel.TryGetValue(turn.Label!, out var prior) && prior != turn.Model)
                    {
                        conflictedLabels.Add(turn.Label!);
                    }
                    else
                    {
                        modelsByLabel[turn.Label!] = turn.Model!;
                    }
                }
            }

            var seenRows = new HashSet<long>();
            var seenResponses = new HashSet<string>(StringComparer.Ordinal);
            var rec = new DbRecord { SessionId = sessionId, Stamp = stamp };

            foreach (var (idx, turn) in rawTurns)
            {
                if (!seenRows.Add(idx))
                {
                    continue;
                }
                if (turn.Usage == null || turn.TimestampMs == null)
                {
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(turn.Usage.ResponseId) && !seenResponses.Add(turn.Usage.ResponseId!))
                {
                    continue;
                }

                var u = turn.Usage;
                var input = u.SystemPrompt + u.NewInput;
                var output = u.Output;
                var reasoning = u.Reasoning;
                var cacheRead = u.CacheRead;
                var total = input + output + cacheRead + reasoning;
                if (total <= 0)
                {
                    continue;
                }

                string? inherited = null;
                if (!string.IsNullOrWhiteSpace(turn.Label) && !conflictedLabels.Contains(turn.Label!))
                {
                    modelsByLabel.TryGetValue(turn.Label!, out inherited);
                }
                var model = string.IsNullOrWhiteSpace(turn.Model)
                    ? (string.IsNullOrWhiteSpace(inherited) ? "unknown" : inherited!.Trim())
                    : turn.Model!.Trim();

                var dto = DateTimeOffset.FromUnixTimeMilliseconds(turn.TimestampMs.Value).ToLocalTime();
                var dayKey = dto.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                if (rec.LatestMs == null || turn.TimestampMs.Value > rec.LatestMs.Value)
                {
                    rec.LatestMs = turn.TimestampMs.Value;
                }

                var cost = this.pricing.EstimateAntigravityCostUSD(model, input, cacheRead, output + reasoning);
                if (!rec.Days.TryGetValue(dayKey, out var byModel))
                {
                    rec.Days[dayKey] = byModel = new Dictionary<string, AgyBucket>(StringComparer.OrdinalIgnoreCase);
                }
                if (!byModel.TryGetValue(model, out var bucket))
                {
                    byModel[model] = bucket = new AgyBucket();
                }
                bucket.InputTokens += input;
                bucket.OutputTokens += output;
                bucket.ReasoningTokens += reasoning;
                bucket.CacheReadTokens += cacheRead;
                // Cache-hit denominator matching usage-monitor: new input + cache reads (excludes system prompt).
                bucket.CacheBasisTokens += u.NewInput + cacheRead;
                bucket.TotalTokens += total;
                if (cost.HasValue)
                {
                    bucket.CostUSD += cost.Value;
                    bucket.HasCost = true;
                }

                if (!rec.Hours.TryGetValue(dayKey, out var byHour))
                {
                    rec.Hours[dayKey] = byHour = new Dictionary<int, AgyHourBucket>();
                }
                var hour = dto.Hour;
                if (!byHour.TryGetValue(hour, out var hb))
                {
                    byHour[hour] = hb = new AgyHourBucket();
                }
                hb.Tokens += total;
                if (cost.HasValue)
                {
                    hb.CostUSD += cost.Value;
                    hb.HasCost = true;
                }
            }

            return rec;
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private LedgerData ReadLedger(string dbPath)
    {
        var ledger = new LedgerData();
        try
        {
            using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Cache=Shared");
            conn.Open();

            try
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT cascade_id, meta_json FROM conversations";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    if (reader.IsDBNull(0))
                    {
                        continue;
                    }
                    var id = reader.GetString(0).Trim();
                    if (id.Length == 0)
                    {
                        continue;
                    }
                    string? title = null, account = null;
                    long? lastModMs = null;
                    if (!reader.IsDBNull(1))
                    {
                        try
                        {
                            using var doc = JsonDocument.Parse(reader.GetString(1));
                            var root = doc.RootElement;
                            if (root.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String)
                            {
                                title = NullIfEmpty(t.GetString());
                            }
                            if (root.TryGetProperty("accountName", out var a) && a.ValueKind == JsonValueKind.String)
                            {
                                account = NullIfEmpty(a.GetString());
                            }
                            if (root.TryGetProperty("lastModifiedMs", out var m) && m.ValueKind == JsonValueKind.Number && m.TryGetInt64(out var ms))
                            {
                                lastModMs = ms;
                            }
                        }
                        catch (JsonException)
                        {
                        }
                    }
                    ledger.Conversations[id] = new LedgerConversation { Title = title, Account = account, LastModifiedMs = lastModMs };
                }
            }
            catch (SqliteException)
            {
            }

            var rows = new List<(string Id, long TsMs, string? Wire, string? ModelId, long Input, long Cached, long Output)>();
            var knownWires = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT cascade_id, accounting_json FROM steps";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    if (reader.IsDBNull(0) || reader.IsDBNull(1))
                    {
                        continue;
                    }
                    var id = reader.GetString(0).Trim();
                    if (id.Length == 0)
                    {
                        continue;
                    }
                    try
                    {
                        using var doc = JsonDocument.Parse(reader.GetString(1));
                        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() <= 11)
                        {
                            continue;
                        }
                        var arr = doc.RootElement;
                        if (arr[1].ValueKind != JsonValueKind.Number || !arr[1].TryGetInt64(out var tsMs))
                        {
                            continue;
                        }
                        var wire = arr[3].ValueKind == JsonValueKind.String ? NullIfEmpty(arr[3].GetString()) : null;
                        var modelId = arr[4].ValueKind == JsonValueKind.String ? NullIfEmpty(arr[4].GetString()) : null;
                        if (wire != null && modelId != null)
                        {
                            knownWires[wire] = modelId;
                        }
                        var input = arr[9].ValueKind == JsonValueKind.Number && arr[9].TryGetInt64(out var i) ? i : 0;
                        var cached = arr[10].ValueKind == JsonValueKind.Number && arr[10].TryGetInt64(out var c) ? c : 0;
                        var output = arr[11].ValueKind == JsonValueKind.Number && arr[11].TryGetInt64(out var o) ? o : 0;
                        var stepAccount = arr.GetArrayLength() > 19 && arr[19].ValueKind == JsonValueKind.String
                            ? NullIfEmpty(arr[19].GetString())
                            : null;
                        if (stepAccount != null)
                        {
                            var stepDayKey = DateTimeOffset.FromUnixTimeMilliseconds(tsMs).ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                            if (!ledger.DayAccounts.TryGetValue(id, out var dayAccs))
                            {
                                ledger.DayAccounts[id] = dayAccs = new Dictionary<string, string>(StringComparer.Ordinal);
                            }
                            dayAccs[stepDayKey] = stepAccount;
                        }
                        if (input + cached + output > 0)
                        {
                            rows.Add((id, tsMs, wire, modelId, input, cached, output));
                        }
                    }
                    catch (JsonException)
                    {
                    }
                }
            }
            catch (SqliteException)
            {
            }

            foreach (var row in rows)
            {
                var model = row.ModelId
                    ?? (row.Wire != null && knownWires.TryGetValue(row.Wire, out var k) ? k : null)
                    ?? (row.Wire != null && EnumModelIds.TryGetValue(row.Wire, out var e) ? e : null)
                    ?? row.Wire
                    ?? "unknown";
                var dayKey = DateTimeOffset.FromUnixTimeMilliseconds(row.TsMs).ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var cost = this.pricing.EstimateAntigravityCostUSD(model, row.Input, row.Cached, row.Output);

                if (!ledger.Days.TryGetValue(row.Id, out var byDay))
                {
                    ledger.Days[row.Id] = byDay = new Dictionary<string, Dictionary<string, AgyBucket>>(StringComparer.Ordinal);
                }
                if (!byDay.TryGetValue(dayKey, out var byModel))
                {
                    byDay[dayKey] = byModel = new Dictionary<string, AgyBucket>(StringComparer.OrdinalIgnoreCase);
                }
                if (!byModel.TryGetValue(model, out var b))
                {
                    byModel[model] = b = new AgyBucket();
                }
                b.InputTokens += row.Input;
                b.CacheReadTokens += row.Cached;
                b.OutputTokens += row.Output;
                b.CacheBasisTokens += row.Input + row.Cached;
                b.TotalTokens += row.Input + row.Cached + row.Output;
                if (cost.HasValue)
                {
                    b.CostUSD += cost.Value;
                    b.HasCost = true;
                }
            }
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
        {
        }
        return ledger;
    }

    private static Dictionary<string, SummaryRecord> ReadSummaries(string dbPath)
    {
        var result = new Dictionary<string, SummaryRecord>(StringComparer.Ordinal);
        if (!File.Exists(dbPath))
        {
            return result;
        }
        try
        {
            using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Cache=Shared");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT conversation_id, title, parent_conversation_id, last_modified_time FROM conversation_summaries";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (reader.IsDBNull(0))
                {
                    continue;
                }
                var id = reader.GetString(0).Trim();
                if (id.Length == 0)
                {
                    continue;
                }
                var title = reader.IsDBNull(1) ? null : NullIfEmpty(reader.GetString(1));
                var parent = reader.IsDBNull(2) ? null : NullIfEmpty(reader.GetString(2));
                DateTimeOffset? modified = null;
                if (!reader.IsDBNull(3) && DateTimeOffset.TryParse(reader.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
                {
                    modified = dto;
                }
                result[id] = new SummaryRecord(title, parent, modified);
            }
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
        {
        }
        return result;
    }

    private static CostPayload BuildCostPayload(IEnumerable<DbRecord> dbs, int historyDays)
    {
        var today = DateTime.Today;
        var todayKey = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var sinceKey = today.AddDays(-(Math.Max(historyDays, 1) - 1)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var dailyMap = new Dictionary<string, Dictionary<string, AgyBucket>>(StringComparer.Ordinal);
        foreach (var db in dbs)
        {
            foreach (var (dayKey, byModel) in db.Days)
            {
                if (string.CompareOrdinal(dayKey, sinceKey) < 0 || string.CompareOrdinal(dayKey, todayKey) > 0)
                {
                    continue;
                }
                if (!dailyMap.TryGetValue(dayKey, out var agg))
                {
                    dailyMap[dayKey] = agg = new Dictionary<string, AgyBucket>(StringComparer.OrdinalIgnoreCase);
                }
                foreach (var (model, b) in byModel)
                {
                    if (!agg.TryGetValue(model, out var target))
                    {
                        agg[model] = target = new AgyBucket();
                    }
                    target.Add(b);
                }
            }
        }

        var daily = new List<CostDailyEntry>();
        long total30d = 0;
        double cost30d = 0;
        var sawCost = false;
        long? todayTokens = null;
        double? todayCost = null;

        foreach (var dayKey in dailyMap.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            var byModel = dailyMap[dayKey];
            long dIn = 0, dOut = 0, dCr = 0, dReas = 0, dTotal = 0;
            double dCost = 0;
            var dHasCost = false;
            var breakdowns = new List<CostModelBreakdown>();

            foreach (var (model, b) in byModel.OrderByDescending(kv => kv.Value.CostUSD).ThenByDescending(kv => kv.Value.TotalTokens))
            {
                dIn += b.InputTokens;
                dOut += b.OutputTokens;
                dCr += b.CacheReadTokens;
                dReas += b.ReasoningTokens;
                dTotal += b.TotalTokens;
                if (b.HasCost)
                {
                    dCost += b.CostUSD;
                    dHasCost = true;
                }
                breakdowns.Add(new CostModelBreakdown
                {
                    ModelName = model,
                    TotalTokens = b.TotalTokens,
                    Cost = b.HasCost ? b.CostUSD : null,
                });
            }

            total30d += dTotal;
            if (dHasCost)
            {
                cost30d += dCost;
                sawCost = true;
            }
            if (dayKey == todayKey)
            {
                todayTokens = dTotal;
                todayCost = dHasCost ? dCost : null;
            }

            daily.Add(new CostDailyEntry
            {
                Date = dayKey,
                InputTokens = dIn,
                OutputTokens = dOut,
                CacheReadTokens = dCr,
                ReasoningTokens = dReas > 0 ? dReas : null,
                TotalTokens = dTotal,
                TotalCost = dHasCost ? dCost : null,
                ModelsUsed = breakdowns.Select(m => m.ModelName).ToList(),
                ModelBreakdowns = breakdowns,
            });
        }

        return new CostPayload
        {
            Provider = "antigravity",
            Source = "native-local",
            UpdatedAt = DateTimeOffset.Now,
            CurrencyCode = "USD",
            HistoryDays = historyDays,
            SessionTokens = todayTokens,
            SessionCostUSD = todayCost,
            Last30DaysTokens = total30d,
            Last30DaysCostUSD = sawCost ? cost30d : null,
            Daily = daily,
        };
    }

    private static CodexHistory BuildHistory(
        IEnumerable<DbRecord> dbs,
        LedgerData ledger,
        Dictionary<string, SummaryRecord> summaries)
    {
        var exactById = dbs.Where(d => d.Days.Count > 0)
            .GroupBy(d => d.SessionId)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var allIds = new SortedSet<string>(exactById.Keys, StringComparer.Ordinal);
        foreach (var id in ledger.Days.Keys)
        {
            allIds.Add(id);
        }

        var sessions = new List<CodexHistorySession>(allIds.Count);
        foreach (var id in allIds)
        {
            summaries.TryGetValue(id, out var summary);
            ledger.Conversations.TryGetValue(id, out var meta);

            Dictionary<string, Dictionary<string, AgyBucket>>? byDay;
            Dictionary<string, Dictionary<int, AgyHourBucket>>? byDayHours = null;
            bool estimated;
            long? latestMs = null;

            if (exactById.TryGetValue(id, out var exact))
            {
                byDay = exact.Days;
                byDayHours = exact.Hours;
                estimated = false;
                latestMs = exact.LatestMs;
            }
            else if (ledger.Days.TryGetValue(id, out var ledgerDays) && ledgerDays.Count > 0)
            {
                byDay = ledgerDays;
                estimated = true;
            }
            else
            {
                continue;
            }

            var days = new List<CodexHistoryDay>(byDay.Count);
            foreach (var dayKey in byDay.Keys.OrderBy(k => k, StringComparer.Ordinal))
            {
                var byModel = byDay[dayKey];
                long dayTokens = 0, dayCached = 0;
                double dayCost = 0;
                var dayHasCost = false;
                var models = new List<LocalUsageDayModel>(byModel.Count);

                foreach (var (model, b) in byModel.OrderByDescending(kv => kv.Value.TotalTokens))
                {
                    dayTokens += b.TotalTokens;
                    dayCached += b.CacheReadTokens;
                    if (b.HasCost)
                    {
                        dayCost += b.CostUSD;
                        dayHasCost = true;
                    }
                    models.Add(new LocalUsageDayModel
                    {
                        Model = model,
                        TotalTokens = b.TotalTokens,
                        InputTokens = b.CacheBasisTokens,
                        CachedInputTokens = b.CacheReadTokens,
                        EstimatedCostUSD = b.HasCost ? b.CostUSD : null,
                    });
                }

                if (dayTokens > 0)
                {
                    List<LocalUsageHour>? dayHours = null;
                    if (byDayHours != null && byDayHours.TryGetValue(dayKey, out var hMap) && hMap.Count > 0)
                    {
                        dayHours = hMap
                            .OrderBy(kv => kv.Key)
                            .Select(kv => new LocalUsageHour
                            {
                                Hour = kv.Key,
                                Tokens = kv.Value.Tokens,
                                EstimatedCostUSD = kv.Value.HasCost ? kv.Value.CostUSD : null,
                            })
                            .ToList();
                    }

                    string? dayAccount = null;
                    if (ledger.DayAccounts.TryGetValue(id, out var dayAccMap) && dayAccMap.TryGetValue(dayKey, out var accForDay))
                    {
                        dayAccount = accForDay;
                    }

                    days.Add(new CodexHistoryDay
                    {
                        Day = dayKey,
                        AccountId = dayAccount,
                        Tokens = dayTokens,
                        CachedInputTokens = dayCached,
                        CostUSD = dayHasCost ? dayCost : null,
                        Models = models,
                        Hours = dayHours,
                    });
                }
            }

            if (days.Count == 0)
            {
                continue;
            }

            DateTimeOffset? latestActivity = summary?.LastModified
                ?? (latestMs.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(latestMs.Value) : (DateTimeOffset?)null)
                ?? (meta?.LastModifiedMs is { } m ? DateTimeOffset.FromUnixTimeMilliseconds(m) : (DateTimeOffset?)null);

            sessions.Add(new CodexHistorySession
            {
                Id = id,
                Title = summary?.Title ?? meta?.Title,
                Provider = "antigravity",
                AccountId = meta?.Account,
                ParentSessionId = summary?.ParentId,
                LatestActivity = latestActivity,
                Estimated = estimated,
                Days = days,
            });
        }

        var creds = AntigravityApiClient.LoadCredentials();
        var currentAccount = NativeHttp.ReadJwtString(creds?.IdToken, "email") ?? creds?.Email;

        return new CodexHistory
        {
            CurrentAccountId = currentAccount,
            Sessions = sessions,
        };
    }

    // MARK: - Minimal Protobuf Wire Decoder (matches AntigravityProtoReader.swift)

    private sealed class ParsedUsage
    {
        public long SystemPrompt;
        public long NewInput;
        public long CacheRead;
        public long Output;
        public long Reasoning;
        public string? ResponseId;
        public string? BotId;
    }

    private sealed class ParsedTurn
    {
        public ParsedUsage? Usage;
        public long? TimestampMs;
        public string? Model;
        public string? Label;
        public string? StepUuid;
    }

    private readonly record struct StepMeta(string? StepUuid, string? BotId, long? TimestampMs);

    private static ParsedTurn? ParseTurn(ReadOnlySpan<byte> bytes)
    {
        var turn = new ParsedTurn();
        ulong? tsSeconds = null;
        ulong tsNanos = 0;
        var foundChat = false;
        var offset = 0;
        while (offset < bytes.Length)
        {
            if (!ReadField(bytes, ref offset, out var num, out var wire, out var val, out var slice))
            {
                return null;
            }
            if (num == 1 && wire == 2)
            {
                foundChat = true;
                if (!ParseChat(slice, turn, ref tsSeconds, ref tsNanos))
                {
                    return null;
                }
            }
            else if (num == 4 && wire == 2)
            {
                turn.StepUuid = ReadUtf8(slice);
            }
        }
        if (!foundChat)
        {
            return null;
        }
        if (tsSeconds is > 0 and <= 253_402_300_799 && tsNanos <= 999_999_999)
        {
            turn.TimestampMs = (long)tsSeconds.Value * 1000 + (long)(tsNanos / 1_000_000);
        }
        return turn;
    }

    private static bool ParseChat(ReadOnlySpan<byte> bytes, ParsedTurn turn, ref ulong? tsSeconds, ref ulong tsNanos)
    {
        var offset = 0;
        while (offset < bytes.Length)
        {
            if (!ReadField(bytes, ref offset, out var num, out var wire, out _, out var slice))
            {
                return false;
            }
            if (num == 4 && wire == 2)
            {
                turn.Usage ??= new ParsedUsage();
                if (!ParseUsage(slice, turn.Usage))
                {
                    return false;
                }
            }
            else if (num == 9 && wire == 2)
            {
                var gOff = 0;
                while (gOff < slice.Length)
                {
                    if (!ReadField(slice, ref gOff, out var gNum, out var gWire, out _, out var gSlice))
                    {
                        return false;
                    }
                    if (gNum == 4 && gWire == 2)
                    {
                        ParseTimestamp(gSlice, ref tsSeconds, ref tsNanos);
                    }
                }
            }
            else if (num == 19 && wire == 2)
            {
                turn.Model = ReadUtf8(slice);
            }
            else if (num == 21 && wire == 2)
            {
                turn.Label = ReadUtf8(slice);
            }
        }
        return true;
    }

    private static bool ParseUsage(ReadOnlySpan<byte> bytes, ParsedUsage usage)
    {
        var offset = 0;
        while (offset < bytes.Length)
        {
            if (!ReadField(bytes, ref offset, out var num, out var wire, out var val, out var slice))
            {
                return false;
            }
            switch (num)
            {
                case 1 when wire == 0: usage.SystemPrompt = (long)val; break;
                case 2 when wire == 0: usage.NewInput = (long)val; break;
                case 5 when wire == 0: usage.CacheRead = (long)val; break;
                case 7 when wire == 2: usage.BotId = ReadUtf8(slice); break;
                case 9 when wire == 0: usage.Output = (long)val; break;
                case 10 when wire == 0: usage.Reasoning = (long)val; break;
                case 11 when wire == 2: usage.ResponseId = ReadUtf8(slice); break;
            }
        }
        return true;
    }

    private static StepMeta ParseStepMetadata(ReadOnlySpan<byte> bytes)
    {
        string? uuid = null, botId = null;
        ulong? tsSeconds = null;
        ulong tsNanos = 0;
        var offset = 0;
        while (offset < bytes.Length)
        {
            if (!ReadField(bytes, ref offset, out var num, out var wire, out _, out var slice))
            {
                break;
            }
            if (num == 1 && wire == 2)
            {
                ParseTimestamp(slice, ref tsSeconds, ref tsNanos);
            }
            else if (num == 9 && wire == 2)
            {
                var subOff = 0;
                while (subOff < slice.Length)
                {
                    if (!ReadField(slice, ref subOff, out var sNum, out var sWire, out _, out var sSlice))
                    {
                        break;
                    }
                    if (sNum == 7 && sWire == 2)
                    {
                        botId = ReadUtf8(sSlice);
                    }
                }
            }
            else if (num == 12 && wire == 2)
            {
                uuid = ReadUtf8(slice);
            }
        }
        long? ms = tsSeconds is > 0 and <= 253_402_300_799 && tsNanos <= 999_999_999
            ? (long)tsSeconds.Value * 1000 + (long)(tsNanos / 1_000_000)
            : null;
        return new StepMeta(uuid, botId, ms);
    }

    private static void ParseTimestamp(ReadOnlySpan<byte> bytes, ref ulong? seconds, ref ulong nanos)
    {
        var offset = 0;
        while (offset < bytes.Length)
        {
            if (!ReadField(bytes, ref offset, out var num, out var wire, out var val, out _))
            {
                return;
            }
            if (num == 1 && wire == 0)
            {
                seconds = val;
            }
            else if (num == 2 && wire == 0)
            {
                nanos = val;
            }
        }
    }

    private static bool ReadField(
        ReadOnlySpan<byte> bytes,
        ref int offset,
        out int fieldNumber,
        out int wireType,
        out ulong varintValue,
        out ReadOnlySpan<byte> lengthDelimited)
    {
        fieldNumber = 0;
        wireType = 0;
        varintValue = 0;
        lengthDelimited = default;
        if (!ReadVarint(bytes, ref offset, out var tag))
        {
            return false;
        }
        fieldNumber = (int)(tag >> 3);
        wireType = (int)(tag & 7);
        if (fieldNumber <= 0)
        {
            return false;
        }
        switch (wireType)
        {
            case 0:
                return ReadVarint(bytes, ref offset, out varintValue);
            case 1:
                if (offset + 8 > bytes.Length) return false;
                offset += 8;
                return true;
            case 2:
                if (!ReadVarint(bytes, ref offset, out var len) || len > (ulong)(bytes.Length - offset))
                {
                    return false;
                }
                lengthDelimited = bytes.Slice(offset, (int)len);
                offset += (int)len;
                return true;
            case 5:
                if (offset + 4 > bytes.Length) return false;
                offset += 4;
                return true;
            default:
                return false;
        }
    }

    private static bool ReadVarint(ReadOnlySpan<byte> bytes, ref int offset, out ulong result)
    {
        result = 0;
        for (var i = 0; i < 10; i++)
        {
            if (offset >= bytes.Length)
            {
                return false;
            }
            var b = bytes[offset++];
            result |= (ulong)(b & 0x7F) << (i * 7);
            if ((b & 0x80) == 0)
            {
                return true;
            }
        }
        return false;
    }

    private static string? ReadUtf8(ReadOnlySpan<byte> slice)
    {
        var text = Encoding.UTF8.GetString(slice).Trim();
        return text.Length == 0 ? null : text;
    }

    // MARK: - Paths & Cache

    private static string AntigravityAppDataDir()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".gemini", "antigravity");
    }

    private static IEnumerable<string> SafeEnumerateDbs(string dir)
    {
        try
        {
            return Directory.EnumerateFiles(dir, "*.db", SearchOption.TopDirectoryOnly).ToList();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<string>();
        }
    }

    private static string FileStampString(string path)
    {
        try
        {
            var info = new FileInfo(path);
            var wal = path + "-wal";
            var walLen = File.Exists(wal) ? new FileInfo(wal).Length : 0;
            var walTicks = File.Exists(wal) ? new FileInfo(wal).LastWriteTimeUtc.Ticks : 0;
            return $"{info.Length}:{info.LastWriteTimeUtc.Ticks}:{walLen}:{walTicks}";
        }
        catch (IOException)
        {
            return "";
        }
    }

    private static string? NullIfEmpty(string? s)
    {
        var t = s?.Trim();
        return string.IsNullOrEmpty(t) ? null : t;
    }

    private static string IndexFilePath => Path.Combine(AppSettings.Directory, "cache", "antigravity-native-index.json");

    private static NativeIndex LoadIndex()
    {
        try
        {
            if (File.Exists(IndexFilePath))
            {
                var loaded = JsonSerializer.Deserialize<NativeIndex>(File.ReadAllText(IndexFilePath), IndexJsonOptions);
                if (loaded is { Version: IndexVersion })
                {
                    return loaded;
                }
            }
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
        }
        return new NativeIndex();
    }

    private static void SaveIndex(NativeIndex index)
    {
        try
        {
            var dir = Path.GetDirectoryName(IndexFilePath)!;
            Directory.CreateDirectory(dir);
            var temp = IndexFilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(index, IndexJsonOptions));
            File.Move(temp, IndexFilePath, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed record SummaryRecord(string? Title, string? ParentId, DateTimeOffset? LastModified);

    private sealed class NativeIndex
    {
        public int Version { get; set; } = IndexVersion;
        public Dictionary<string, DbRecord> Databases { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public string? LedgerStamp { get; set; }
        public LedgerData Ledger { get; set; } = new();
    }

    private sealed class DbRecord
    {
        public string SessionId { get; set; } = "";
        public string Stamp { get; set; } = "";
        public long? LatestMs { get; set; }
        public Dictionary<string, Dictionary<string, AgyBucket>> Days { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, Dictionary<int, AgyHourBucket>> Hours { get; set; } = new(StringComparer.Ordinal);
    }

    private sealed class AgyHourBucket
    {
        public long Tokens { get; set; }
        public double CostUSD { get; set; }
        public bool HasCost { get; set; }
    }

    private sealed class LedgerData
    {
        public Dictionary<string, LedgerConversation> Conversations { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, Dictionary<string, Dictionary<string, AgyBucket>>> Days { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, Dictionary<string, string>> DayAccounts { get; set; } = new(StringComparer.Ordinal);
    }

    private sealed class LedgerConversation
    {
        public string? Title { get; set; }
        public string? Account { get; set; }
        public long? LastModifiedMs { get; set; }
    }

    private sealed class AgyBucket
    {
        public long InputTokens { get; set; }
        public long OutputTokens { get; set; }
        public long ReasoningTokens { get; set; }
        public long CacheReadTokens { get; set; }
        public long CacheBasisTokens { get; set; }
        public long TotalTokens { get; set; }
        public double CostUSD { get; set; }
        public bool HasCost { get; set; }

        public void Add(AgyBucket other)
        {
            this.InputTokens += other.InputTokens;
            this.OutputTokens += other.OutputTokens;
            this.ReasoningTokens += other.ReasoningTokens;
            this.CacheReadTokens += other.CacheReadTokens;
            this.CacheBasisTokens += other.CacheBasisTokens;
            this.TotalTokens += other.TotalTokens;
            if (other.HasCost)
            {
                this.CostUSD += other.CostUSD;
                this.HasCost = true;
            }
        }
    }
}
