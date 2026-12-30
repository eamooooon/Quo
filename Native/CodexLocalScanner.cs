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
using ZstdSharp;

namespace CodexBar.Windows.Native;

/// Pure C# incremental Codex rollout scanner covering all 4 historical layers:
/// 1) `~/.codex/backup-*/files/sessions` (static backups)
/// 2) `~/.codex/archived_sessions` & `~/.codex/sessions/**/*.jsonl.zst` (compressed archives via ZstdSharp)
/// 3) `~/.codex/sessions/**/*.jsonl` (live rollouts via 64-bit FileStream.Seek incremental resume)
/// 4) `~/.codex/state_5.sqlite` + `thread_history_1.sqlite` (estimated early threads with pruned rollouts)
public sealed class CodexLocalScanner
{
    private const int IndexVersion = 5;
    private static readonly byte[] PatternTokenCount = Encoding.UTF8.GetBytes("\"token_count\"");
    private static readonly byte[] PatternSessionMeta = Encoding.UTF8.GetBytes("\"session_meta\"");
    private static readonly byte[] PatternTurnContext = Encoding.UTF8.GetBytes("\"turn_context\"");
    private static readonly byte[] PatternThreadSettings = Encoding.UTF8.GetBytes("\"thread_settings_applied\"");

    private static readonly JsonSerializerOptions IndexJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public sealed record PlanAccountHint(string AccountId, long NotBeforeMs);
    public sealed record ResetFingerprintHint(string AccountId, long ResetAtSec, long NotBeforeMs);

    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly PricingCatalog pricing;
    private NativeIndex? index;
    private IReadOnlyList<AccountStore.CodexSwitchPoint> activeTimeline = Array.Empty<AccountStore.CodexSwitchPoint>();
    private IReadOnlyDictionary<string, PlanAccountHint>? activePlanToAccountMap;
    private IReadOnlyList<ResetFingerprintHint>? activeResetFingerprints;
    private HashSet<string>? activeKnownAccountIds;

    public CodexLocalScanner()
    {
        this.pricing = PricingCatalog.LoadDefault();
    }

    public sealed record ScanOutput(CostPayload Cost, CodexHistory History);

    public ScanOutput Scan(
        bool forceRescan = false,
        int historyDays = 30,
        IReadOnlyDictionary<string, PlanAccountHint>? planToAccountMap = null,
        IReadOnlyCollection<string>? knownAccountIds = null,
        IReadOnlyList<ResetFingerprintHint>? resetFingerprints = null)
    {
        this.gate.Wait();
        try
        {
            this.activeTimeline = AccountStore.LoadCodexSwitchTimeline();
            this.activePlanToAccountMap = planToAccountMap;
            this.activeResetFingerprints = resetFingerprints;
            this.activeKnownAccountIds = knownAccountIds is { Count: > 0 }
                ? new HashSet<string>(knownAccountIds, StringComparer.OrdinalIgnoreCase)
                : null;
            if (forceRescan || this.index == null)
            {
                this.index = forceRescan ? new NativeIndex() : LoadIndex();
            }

            var dirty = false;
            var activePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var (filePath, priority) in EnumerateAllRolloutFiles())
            {
                activePaths.Add(filePath);
                FileInfo info;
                try
                {
                    info = new FileInfo(filePath);
                    if (!info.Exists || info.Length == 0)
                    {
                        continue;
                    }
                }
                catch (IOException)
                {
                    continue;
                }

                var mtimeTicks = info.LastWriteTimeUtc.Ticks;
                var size = info.Length;
                if (this.index.Files.TryGetValue(filePath, out var cached)
                    && cached.Size == size
                    && cached.LastWriteUtcTicks == mtimeTicks
                    && cached.Priority == priority)
                {
                    continue;
                }

                var isZst = filePath.EndsWith(".zst", StringComparison.OrdinalIgnoreCase);
                if (cached == null || isZst || size < cached.LastByteOffset)
                {
                    cached = new FileRecord { Path = filePath, Priority = priority };
                    this.index.Files[filePath] = cached;
                }
                else
                {
                    cached.Priority = priority;
                }

                var ok = isZst
                    ? this.ScanCompressedZst(filePath, cached, size, mtimeTicks)
                    : this.ScanIncremental(filePath, cached, size, mtimeTicks);
                if (ok)
                {
                    dirty = true;
                }
            }

            foreach (var stale in this.index.Files.Keys.Where(k => !activePaths.Contains(k)).ToList())
            {
                this.index.Files.Remove(stale);
                dirty = true;
            }

            if (this.RefreshSqliteThreadsIfNeeded(this.index))
            {
                dirty = true;
            }

            if (dirty)
            {
                SaveIndex(this.index);
            }

            var titles = LoadSessionTitles();
            var currentAccountId = ReadCurrentAccountId();
            var mergedFiles = DeduplicateByPriority(this.index.Files.Values);
            var cost = BuildCostPayload(mergedFiles, historyDays);
            var history = BuildHistory(mergedFiles, this.index.Threads, titles, currentAccountId);
            return new ScanOutput(cost, history);
        }
        finally
        {
            this.gate.Release();
        }
    }

    /// Priority: 0 = backup, 1 = archived / .jsonl.zst, 2 = live .jsonl.
    private static IEnumerable<(string Path, int Priority)> EnumerateAllRolloutFiles()
    {
        var home = CodexHome();
        if (!Directory.Exists(home))
        {
            yield break;
        }

        foreach (var dir in Directory.EnumerateDirectories(home, "backup-*"))
        {
            var backupSessions = Path.Combine(dir, "files", "sessions");
            if (!Directory.Exists(backupSessions))
            {
                continue;
            }
            foreach (var file in SafeEnumerateFiles(backupSessions, "*.jsonl*"))
            {
                if (IsRolloutFile(file))
                {
                    yield return (file, 0);
                }
            }
        }

        var archived = Path.Combine(home, "archived_sessions");
        if (Directory.Exists(archived))
        {
            foreach (var file in SafeEnumerateFiles(archived, "*.jsonl*"))
            {
                if (IsRolloutFile(file))
                {
                    yield return (file, 1);
                }
            }
        }

        var sessions = Path.Combine(home, "sessions");
        if (Directory.Exists(sessions))
        {
            foreach (var file in SafeEnumerateFiles(sessions, "*.jsonl.zst"))
            {
                yield return (file, 1);
            }
            foreach (var file in SafeEnumerateFiles(sessions, "*.jsonl"))
            {
                yield return (file, 2);
            }
        }
    }

    private static bool IsRolloutFile(string path) =>
        path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".jsonl.zst", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> SafeEnumerateFiles(string root, string pattern)
    {
        try
        {
            return Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories).ToList();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<string>();
        }
    }

    /// When the same rollout exists both as a backup/archive (.jsonl.zst) and a live .jsonl,
    /// keep only the highest-priority copy for that file stem so tokens are never double-counted.
    private static List<FileRecord> DeduplicateByPriority(IEnumerable<FileRecord> all)
    {
        var byStem = new Dictionary<string, FileRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var rec in all)
        {
            if (rec.Days.Count == 0)
            {
                continue;
            }
            var name = Path.GetFileName(rec.Path);
            if (name.EndsWith(".jsonl.zst", StringComparison.OrdinalIgnoreCase))
            {
                name = name[..^10];
            }
            else if (name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
            {
                name = name[..^6];
            }
            if (!byStem.TryGetValue(name, out var existing) || rec.Priority > existing.Priority)
            {
                byStem[name] = rec;
            }
        }
        return byStem.Values.ToList();
    }

    private bool ScanCompressedZst(string filePath, FileRecord record, long fileSize, long mtimeTicks)
    {
        try
        {
            record.Reset();
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 128 * 1024);
            using var zstd = new DecompressionStream(fs);
            this.ScanStream(zstd, record, startOffset: 0);
            record.Size = fileSize;
            record.LastWriteUtcTicks = mtimeTicks;
            record.LastByteOffset = fileSize;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ZstdException)
        {
            return false;
        }
    }

    private bool ScanIncremental(string filePath, FileRecord record, long fileSize, long mtimeTicks)
    {
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 256 * 1024);
            var startOffset = record.LastByteOffset;
            if (startOffset > 0 && startOffset <= stream.Length)
            {
                stream.Seek(startOffset, SeekOrigin.Begin);
            }
            else
            {
                startOffset = 0;
                record.Reset();
            }

            var committedOffset = this.ScanStream(stream, record, startOffset);
            record.LastByteOffset = committedOffset;
            record.Size = fileSize;
            record.LastWriteUtcTicks = mtimeTicks;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private long ScanStream(Stream stream, FileRecord record, long startOffset)
    {
        var buffer = new byte[256 * 1024];
        var lineBuffer = new MemoryStream(8192);
        var lineStartOffset = startOffset;
        var committedOffset = startOffset;

        int bytesRead;
        while ((bytesRead = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            var segmentStart = 0;
            while (segmentStart < bytesRead)
            {
                var nlOffset = Array.IndexOf(buffer, (byte)'\n', segmentStart, bytesRead - segmentStart);
                if (nlOffset < 0)
                {
                    lineBuffer.Write(buffer, segmentStart, bytesRead - segmentStart);
                    break;
                }

                var segmentLen = nlOffset - segmentStart;
                if (lineBuffer.Length == 0)
                {
                    this.ProcessLineBytes(buffer.AsSpan(segmentStart, segmentLen), record);
                }
                else
                {
                    lineBuffer.Write(buffer, segmentStart, segmentLen);
                    this.ProcessLineBytes(lineBuffer.GetBuffer().AsSpan(0, (int)lineBuffer.Length), record);
                    lineBuffer.SetLength(0);
                }

                committedOffset = lineStartOffset + segmentLen + 1;
                lineStartOffset = committedOffset;
                segmentStart = nlOffset + 1;
            }
            if (lineBuffer.Length > 0)
            {
                lineStartOffset = committedOffset + lineBuffer.Length;
            }
        }

        if (lineBuffer.Length > 0)
        {
            var tailSpan = lineBuffer.GetBuffer().AsSpan(0, (int)lineBuffer.Length);
            if (LooksCompleteJsonObject(tailSpan))
            {
                this.ProcessLineBytes(tailSpan, record);
                committedOffset += lineBuffer.Length;
            }
        }
        return committedOffset;
    }

    private static bool LooksCompleteJsonObject(ReadOnlySpan<byte> span)
    {
        var trimmed = span.Trim((byte)' ');
        return trimmed.Length >= 2 && trimmed[0] == (byte)'{' && trimmed[^1] == (byte)'}';
    }

    private void ProcessLineBytes(ReadOnlySpan<byte> line, FileRecord record)
    {
        if (line.Length < 16)
        {
            return;
        }
        // Fast ASCII pre-filter: skip 99% of rollout lines (tool calls, diffs, large file outputs) without JSON parsing.
        var isTokenCount = line.IndexOf(PatternTokenCount) >= 0;
        var isSessionMeta = !isTokenCount && line.IndexOf(PatternSessionMeta) >= 0;
        var isTurnContext = !isTokenCount && !isSessionMeta && line.IndexOf(PatternTurnContext) >= 0;
        var isThreadSettings = !isTokenCount && !isSessionMeta && !isTurnContext && line.IndexOf(PatternThreadSettings) >= 0;
        if (!isTokenCount && !isSessionMeta && !isTurnContext && !isThreadSettings)
        {
            return;
        }

        try
        {
            var reader = new Utf8JsonReader(line);
            using var doc = JsonDocument.ParseValue(ref reader);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return;
            }
            var type = GetString(root, "type");
            if (type == null || !root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
            {
                return;
            }
            var timestampStr = GetString(root, "timestamp");

            if (type == "session_meta")
            {
                this.HandleSessionMeta(payload, timestampStr, record);
            }
            else if (type == "turn_context")
            {
                var model = GetString(payload, "model");
                if (!string.IsNullOrWhiteSpace(model))
                {
                    record.CurrentModel = model;
                }
            }
            else if (type == "event_msg")
            {
                var evType = GetString(payload, "type");
                if (evType == "thread_settings_applied")
                {
                    if (payload.TryGetProperty("thread_settings", out var settings) && settings.ValueKind == JsonValueKind.Object)
                    {
                        var model = GetString(settings, "model");
                        if (!string.IsNullOrWhiteSpace(model))
                        {
                            record.CurrentModel = model;
                        }
                        var provider = GetString(settings, "model_provider_id");
                        if (!string.IsNullOrWhiteSpace(provider) && string.IsNullOrWhiteSpace(record.Provider))
                        {
                            record.Provider = provider;
                        }
                    }
                }
                else if (evType == "token_count")
                {
                    this.HandleTokenCount(payload, timestampStr, record);
                }
            }
        }
        catch (JsonException)
        {
        }
    }

    private void HandleSessionMeta(JsonElement payload, string? rootTimestamp, FileRecord record)
    {
        // Only capture the first (leaf) session_meta; copied parent session_meta lines may appear later.
        if (record.HasSessionMeta)
        {
            return;
        }
        record.HasSessionMeta = true;
        record.SessionId = GetString(payload, "id") ?? GetString(payload, "session_id") ?? record.SessionId;
        record.ParentSessionId = GetString(payload, "parent_thread_id") ?? record.ParentSessionId;
        record.ForkedFromId = GetString(payload, "forked_from_id") ?? record.ForkedFromId;
        record.Provider = GetString(payload, "model_provider") ?? record.Provider;
        record.AccountId = GetString(payload, "creator_account_id") ?? record.AccountId;

        var metaTs = GetString(payload, "timestamp") ?? rootTimestamp;
        if (!string.IsNullOrWhiteSpace(record.ForkedFromId) && TryParseUtcMs(metaTs, out var forkMs))
        {
            record.ForkTimestampMs = forkMs;
        }
    }

    private void HandleTokenCount(JsonElement payload, string? timestampStr, FileRecord record)
    {
        if (!TryParseTimestamp(timestampStr, out var dto))
        {
            return;
        }
        var tsMs = dto.ToUnixTimeMilliseconds();
        if (record.ForkTimestampMs is { } forkMs && tsMs <= forkMs)
        {
            // Skip copied-prefix events inherited from a forked parent session.
            return;
        }

        if (!payload.TryGetProperty("info", out var info) || info.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        // Deduplicate repeated heartbeat snapshots where `total_token_usage` has not advanced.
        var hasTotal = info.TryGetProperty("total_token_usage", out var totalObj) && totalObj.ValueKind == JsonValueKind.Object;
        long totalIn = 0, totalCached = 0, totalOut = 0;
        if (hasTotal)
        {
            totalIn = GetLong(totalObj, "input_tokens");
            totalCached = GetLong(totalObj, "cached_input_tokens");
            totalOut = GetLong(totalObj, "output_tokens");
            if (record.HasLastTotals
                && record.LastTotalInput == totalIn
                && record.LastTotalCached == totalCached
                && record.LastTotalOutput == totalOut)
            {
                return;
            }
        }

        long deltaIn = 0, deltaCached = 0, deltaOut = 0, deltaCacheWrite = 0;
        if (info.TryGetProperty("last_token_usage", out var lastObj) && lastObj.ValueKind == JsonValueKind.Object)
        {
            deltaIn = GetLong(lastObj, "input_tokens");
            deltaCached = GetLong(lastObj, "cached_input_tokens");
            deltaOut = GetLong(lastObj, "output_tokens");
            deltaCacheWrite = GetLong(lastObj, "cache_write_input_tokens");
        }
        else if (hasTotal && record.HasLastTotals)
        {
            deltaIn = Math.Max(0, totalIn - record.LastTotalInput);
            deltaCached = Math.Max(0, totalCached - record.LastTotalCached);
            deltaOut = Math.Max(0, totalOut - record.LastTotalOutput);
        }

        if (hasTotal)
        {
            record.HasLastTotals = true;
            record.LastTotalInput = totalIn;
            record.LastTotalCached = totalCached;
            record.LastTotalOutput = totalOut;
        }

        if (deltaIn <= 0 && deltaOut <= 0)
        {
            return;
        }

        var model = GetString(info, "model")
            ?? GetString(payload, "model")
            ?? record.CurrentModel
            ?? "unknown";

        var localTime = dto.ToLocalTime();
        var dayKey = localTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (record.LatestActivityMs == null || tsMs > record.LatestActivityMs.Value)
        {
            record.LatestActivityMs = tsMs;
        }

        // Attribute each token_count event to the actual active account at that moment
        // (supports continuing an existing session after switching Codex accounts, even offline between same-tier accounts):
        // 1) Server-returned `rate_limits.primary/secondary.resets_at` unique fingerprint (±30s tolerance);
        // 2) Quo's persisted account-switch timeline when covering tsMs;
        // 3) Live `rate_limits.plan_type` when uniquely mapped to a known Codex account (post-added);
        // 4) Fallback to session's `creator_account_id`.
        string? eventAccountId = null;
        var hasRateLimits = payload.TryGetProperty("rate_limits", out var rlObj) && rlObj.ValueKind == JsonValueKind.Object;
        var isKnownCreator = !string.IsNullOrEmpty(record.AccountId)
            && (this.activeKnownAccountIds == null || this.activeKnownAccountIds.Contains(record.AccountId!));

        if (hasRateLimits && isKnownCreator && this.activeResetFingerprints is { Count: > 0 } fpList)
        {
            long? primaryReset = rlObj.TryGetProperty("primary", out var pObj) && pObj.ValueKind == JsonValueKind.Object
                ? GetNullableLong(pObj, "resets_at")
                : null;
            long? secondaryReset = rlObj.TryGetProperty("secondary", out var sObj) && sObj.ValueKind == JsonValueKind.Object
                ? GetNullableLong(sObj, "resets_at")
                : null;
            eventAccountId = MatchResetFingerprint(fpList, primaryReset, secondaryReset, tsMs);
        }

        if (string.IsNullOrEmpty(eventAccountId) && this.activeTimeline.Count > 0 && tsMs >= this.activeTimeline[0].AtMs)
        {
            for (var i = this.activeTimeline.Count - 1; i >= 0; i--)
            {
                if (this.activeTimeline[i].AtMs <= tsMs)
                {
                    eventAccountId = this.activeTimeline[i].AccountId;
                    break;
                }
            }
        }
        if (string.IsNullOrEmpty(eventAccountId)
            && this.activePlanToAccountMap is { Count: > 0 } planMap
            && isKnownCreator
            && hasRateLimits)
        {
            var rawPlan = GetString(rlObj, "plan_type");
            var normPlan = CodexApiClient.FormatPlanType(rawPlan);
            if (!string.IsNullOrEmpty(normPlan)
                && planMap.TryGetValue(normPlan, out var hint)
                && tsMs >= hint.NotBeforeMs)
            {
                eventAccountId = hint.AccountId;
            }
        }
        eventAccountId ??= record.AccountId;
        var bucketKey = string.IsNullOrEmpty(eventAccountId) ? dayKey : $"{dayKey}|{eventAccountId}";

        var cost = this.pricing.EstimateCodexCostUSD(model, deltaIn, deltaCached, deltaOut, deltaCacheWrite);
        if (!record.Days.TryGetValue(bucketKey, out var byModel))
        {
            record.Days[bucketKey] = byModel = new Dictionary<string, ModelBucket>(StringComparer.OrdinalIgnoreCase);
        }
        if (!byModel.TryGetValue(model, out var bucket))
        {
            byModel[model] = bucket = new ModelBucket();
        }
        bucket.InputTokens += deltaIn;
        bucket.CachedInputTokens += Math.Clamp(deltaCached, 0, deltaIn);
        bucket.OutputTokens += deltaOut;
        bucket.CacheWriteTokens += deltaCacheWrite;
        if (cost.HasValue)
        {
            bucket.CostUSD += cost.Value;
            bucket.HasCost = true;
        }

        if (!record.Hours.TryGetValue(bucketKey, out var byHour))
        {
            record.Hours[bucketKey] = byHour = new Dictionary<int, HourBucket>();
        }
        var hour = localTime.Hour;
        if (!byHour.TryGetValue(hour, out var hb))
        {
            byHour[hour] = hb = new HourBucket();
        }
        hb.Tokens += deltaIn + deltaOut;
        if (cost.HasValue)
        {
            hb.CostUSD += cost.Value;
            hb.HasCost = true;
        }
    }

    private static string? MatchResetFingerprint(
        IReadOnlyList<ResetFingerprintHint> fingerprints,
        long? primaryResetSec,
        long? secondaryResetSec,
        long tsMs)
    {
        string? matched = null;
        void Check(long? resetSec)
        {
            if (!resetSec.HasValue || resetSec.Value <= 0)
            {
                return;
            }
            foreach (var fp in fingerprints)
            {
                if (tsMs < fp.NotBeforeMs)
                {
                    continue;
                }
                if (Math.Abs(fp.ResetAtSec - resetSec.Value) <= 30)
                {
                    if (matched == null)
                    {
                        matched = fp.AccountId;
                    }
                    else if (!string.Equals(matched, fp.AccountId, StringComparison.OrdinalIgnoreCase))
                    {
                        // Ambiguous match across two accounts; abort.
                        matched = "";
                    }
                }
            }
        }
        Check(secondaryResetSec);
        Check(primaryResetSec);
        return string.IsNullOrEmpty(matched) ? null : matched;
    }

    private static long? GetNullableLong(JsonElement obj, string name)
    {
        if (obj.TryGetProperty(name, out var val))
        {
            if (val.ValueKind == JsonValueKind.Number && val.TryGetInt64(out var n))
            {
                return n;
            }
            if (val.ValueKind == JsonValueKind.String && long.TryParse(val.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }
        }
        return null;
    }

    private static (string Day, string? AccountId) SplitBucketKey(string key)
    {
        var sep = key.IndexOf('|');
        return sep < 0 ? (key, null) : (key[..sep], sep + 1 < key.Length ? key[(sep + 1)..] : null);
    }

    private static CostPayload BuildCostPayload(List<FileRecord> files, int historyDays)
    {
        var today = DateTime.Today;
        var todayKey = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var sinceKey = today.AddDays(-(Math.Max(historyDays, 1) - 1)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var dailyMap = new Dictionary<string, Dictionary<string, ModelBucket>>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            foreach (var (rawKey, byModel) in file.Days)
            {
                var (dayKey, _) = SplitBucketKey(rawKey);
                if (string.CompareOrdinal(dayKey, sinceKey) < 0 || string.CompareOrdinal(dayKey, todayKey) > 0)
                {
                    continue;
                }
                if (!dailyMap.TryGetValue(dayKey, out var aggByModel))
                {
                    dailyMap[dayKey] = aggByModel = new Dictionary<string, ModelBucket>(StringComparer.OrdinalIgnoreCase);
                }
                foreach (var (model, bucket) in byModel)
                {
                    if (!aggByModel.TryGetValue(model, out var target))
                    {
                        aggByModel[model] = target = new ModelBucket();
                    }
                    target.Add(bucket);
                }
            }
        }

        var dailyEntries = new List<CostDailyEntry>();
        long totalTokens30d = 0;
        double totalCost30d = 0;
        var sawAnyCost = false;
        long? todayTokens = null;
        double? todayCost = null;

        foreach (var dayKey in dailyMap.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            var byModel = dailyMap[dayKey];
            long dayIn = 0, dayOut = 0, dayCacheRead = 0, dayCacheWrite = 0;
            double dayCost = 0;
            var daySawCost = false;
            var breakdowns = new List<CostModelBreakdown>();

            foreach (var (model, b) in byModel.OrderByDescending(kv => kv.Value.CostUSD).ThenByDescending(kv => kv.Value.TotalTokens))
            {
                dayIn += b.InputTokens;
                dayOut += b.OutputTokens;
                dayCacheRead += b.CachedInputTokens;
                dayCacheWrite += b.CacheWriteTokens;
                if (b.HasCost)
                {
                    dayCost += b.CostUSD;
                    daySawCost = true;
                }
                breakdowns.Add(new CostModelBreakdown
                {
                    ModelName = model,
                    TotalTokens = b.TotalTokens,
                    Cost = b.HasCost ? b.CostUSD : null,
                });
            }

            var dayTotal = dayIn + dayOut;
            totalTokens30d += dayTotal;
            if (daySawCost)
            {
                totalCost30d += dayCost;
                sawAnyCost = true;
            }
            if (dayKey == todayKey)
            {
                todayTokens = dayTotal;
                todayCost = daySawCost ? dayCost : null;
            }

            dailyEntries.Add(new CostDailyEntry
            {
                Date = dayKey,
                InputTokens = dayIn,
                OutputTokens = dayOut,
                CacheReadTokens = dayCacheRead,
                CacheCreationTokens = dayCacheWrite > 0 ? dayCacheWrite : null,
                TotalTokens = dayTotal,
                TotalCost = daySawCost ? dayCost : null,
                ModelsUsed = breakdowns.Select(m => m.ModelName).ToList(),
                ModelBreakdowns = breakdowns,
            });
        }

        return new CostPayload
        {
            Provider = "codex",
            Source = "native-local",
            UpdatedAt = DateTimeOffset.Now,
            CurrencyCode = "USD",
            HistoryDays = historyDays,
            SessionTokens = todayTokens,
            SessionCostUSD = todayCost,
            Last30DaysTokens = totalTokens30d,
            Last30DaysCostUSD = sawAnyCost ? totalCost30d : null,
            Daily = dailyEntries,
        };
    }

    private static CodexHistory BuildHistory(
        List<FileRecord> files,
        List<SqliteThreadRecord> threads,
        Dictionary<string, string> titles,
        string? currentAccountId)
    {
        var threadById = threads.GroupBy(t => t.Id).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        // Group exact rollout files by SessionId so multi-file sessions merge cleanly.
        var bySession = new Dictionary<string, (FileRecord Meta, Dictionary<string, Dictionary<string, ModelBucket>> Days, Dictionary<string, Dictionary<int, HourBucket>> Hours, long? LatestMs)>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            if (file.Days.Count == 0)
            {
                continue;
            }
            var sid = string.IsNullOrWhiteSpace(file.SessionId) ? Path.GetFileNameWithoutExtension(file.Path) : file.SessionId!;
            if (!bySession.TryGetValue(sid, out var acc))
            {
                acc = (file, new Dictionary<string, Dictionary<string, ModelBucket>>(StringComparer.Ordinal), new Dictionary<string, Dictionary<int, HourBucket>>(StringComparer.Ordinal), file.LatestActivityMs);
            }
            else if (file.LatestActivityMs is { } ms && (acc.LatestMs == null || ms > acc.LatestMs.Value))
            {
                acc.LatestMs = ms;
            }

            foreach (var (dayKey, byModel) in file.Days)
            {
                if (!acc.Days.TryGetValue(dayKey, out var aggByModel))
                {
                    acc.Days[dayKey] = aggByModel = new Dictionary<string, ModelBucket>(StringComparer.OrdinalIgnoreCase);
                }
                foreach (var (model, b) in byModel)
                {
                    if (!aggByModel.TryGetValue(model, out var target))
                    {
                        aggByModel[model] = target = new ModelBucket();
                    }
                    target.Add(b);
                }
            }
            foreach (var (dayKey, byHour) in file.Hours)
            {
                if (!acc.Hours.TryGetValue(dayKey, out var aggByHour))
                {
                    acc.Hours[dayKey] = aggByHour = new Dictionary<int, HourBucket>();
                }
                foreach (var (hr, hb) in byHour)
                {
                    if (!aggByHour.TryGetValue(hr, out var target))
                    {
                        aggByHour[hr] = target = new HourBucket();
                    }
                    target.Add(hb);
                }
            }
            bySession[sid] = acc;
        }

        var sessions = new List<CodexHistorySession>(bySession.Count + threads.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (sid, item) in bySession)
        {
            seen.Add(sid);
            threadById.TryGetValue(sid, out var thread);
            var days = new List<CodexHistoryDay>(item.Days.Count);
            foreach (var rawKey in item.Days.Keys.OrderBy(k => k, StringComparer.Ordinal))
            {
                var (dayKey, bucketAccountId) = SplitBucketKey(rawKey);
                var byModel = item.Days[rawKey];
                long dayTokens = 0;
                long dayCached = 0;
                double dayCost = 0;
                var dayHasCost = false;
                var models = new List<LocalUsageDayModel>(byModel.Count);

                foreach (var (model, b) in byModel.OrderByDescending(kv => kv.Value.CostUSD).ThenByDescending(kv => kv.Value.TotalTokens))
                {
                    dayTokens += b.TotalTokens;
                    dayCached += b.CachedInputTokens;
                    if (b.HasCost)
                    {
                        dayCost += b.CostUSD;
                        dayHasCost = true;
                    }
                    models.Add(new LocalUsageDayModel
                    {
                        Model = model,
                        TotalTokens = b.TotalTokens,
                        InputTokens = b.InputTokens,
                        CachedInputTokens = b.CachedInputTokens,
                        EstimatedCostUSD = b.HasCost ? b.CostUSD : null,
                    });
                }

                List<LocalUsageHour>? dayHours = null;
                if (item.Hours.TryGetValue(rawKey, out var hMap) && hMap.Count > 0)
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

                days.Add(new CodexHistoryDay
                {
                    Day = dayKey,
                    AccountId = bucketAccountId,
                    Tokens = dayTokens,
                    CachedInputTokens = dayCached,
                    CostUSD = dayHasCost ? dayCost : null,
                    Models = models,
                    Hours = dayHours,
                });
            }

            titles.TryGetValue(sid, out var title);
            var latestMs = item.LatestMs ?? thread?.UpdatedAtMs;
            sessions.Add(new CodexHistorySession
            {
                Id = sid,
                Title = title ?? thread?.Title,
                Provider = item.Meta.Provider ?? thread?.Provider,
                AccountId = item.Meta.AccountId ?? thread?.AccountId,
                ParentSessionId = item.Meta.ParentSessionId ?? thread?.ParentSessionId,
                LatestActivity = latestMs.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(latestMs.Value) : null,
                Estimated = false,
                Days = days,
            });
        }

        // Add estimated early threads whose rollout files were pruned by Codex.
        foreach (var thread in threads)
        {
            if (seen.Contains(thread.Id) || thread.TokensUsed <= 0 || thread.EstimatedDays.Count == 0)
            {
                continue;
            }
            titles.TryGetValue(thread.Id, out var title);
            sessions.Add(new CodexHistorySession
            {
                Id = thread.Id,
                Title = title ?? thread.Title,
                Provider = thread.Provider,
                AccountId = thread.AccountId,
                ParentSessionId = thread.ParentSessionId,
                LatestActivity = thread.UpdatedAtMs.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(thread.UpdatedAtMs.Value) : null,
                Estimated = true,
                Days = thread.EstimatedDays.Select(d => new CodexHistoryDay
                {
                    Day = d.Day,
                    Tokens = d.Tokens,
                }).ToList(),
            });
        }

        return new CodexHistory
        {
            CurrentAccountId = currentAccountId,
            Sessions = sessions,
        };
    }

    private bool RefreshSqliteThreadsIfNeeded(NativeIndex index)
    {
        var home = CodexHome();
        var stateDb = FindStateDatabase(home);
        if (stateDb == null)
        {
            return false;
        }
        var turnsDb = Path.Combine(home, "thread_history_1.sqlite");
        var stateStamp = FileStampString(stateDb);
        var turnsStamp = File.Exists(turnsDb) ? FileStampString(turnsDb) : "";
        var combinedStamp = $"{stateStamp}|{turnsStamp}";
        if (string.Equals(index.SqliteStamp, combinedStamp, StringComparison.Ordinal) && index.Threads.Count > 0)
        {
            return false;
        }

        var turnDays = ReadTurnDays(turnsDb);
        var threads = ReadThreads(stateDb, turnDays);
        index.Threads = threads;
        index.SqliteStamp = combinedStamp;
        return true;
    }

    private static string? FindStateDatabase(string home)
    {
        var direct = Path.Combine(home, "state_5.sqlite");
        if (File.Exists(direct))
        {
            return direct;
        }
        try
        {
            return Directory.EnumerateFiles(home, "state_*.sqlite")
                .OrderByDescending(p => p, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        }
        catch (IOException)
        {
            return null;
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

    private static Dictionary<string, Dictionary<string, int>> ReadTurnDays(string dbPath)
    {
        var result = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        if (!File.Exists(dbPath))
        {
            return result;
        }
        try
        {
            using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Cache=Shared");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT thread_id, started_at FROM thread_turns WHERE started_at IS NOT NULL";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (reader.IsDBNull(0) || reader.IsDBNull(1))
                {
                    continue;
                }
                var tid = reader.GetString(0).Trim();
                if (tid.Length == 0)
                {
                    continue;
                }
                var startedSec = reader.GetInt64(1);
                var dayKey = DateTimeOffset.FromUnixTimeSeconds(startedSec).ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                if (!result.TryGetValue(tid, out var byDay))
                {
                    result[tid] = byDay = new Dictionary<string, int>(StringComparer.Ordinal);
                }
                byDay[dayKey] = byDay.TryGetValue(dayKey, out var c) ? c + 1 : 1;
            }
        }
        catch (Exception error) when (error is SqliteException or IOException)
        {
        }
        return result;
    }

    private static List<SqliteThreadRecord> ReadThreads(string dbPath, Dictionary<string, Dictionary<string, int>> turnDays)
    {
        var list = new List<SqliteThreadRecord>();
        try
        {
            using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Cache=Shared");
            conn.Open();
            var queries = new[]
            {
                "SELECT id, tokens_used, model_provider, creator_account_id, created_at_ms, updated_at_ms, title FROM threads",
                "SELECT id, tokens_used, model_provider, creator_account_id, created_at_ms, updated_at_ms, NULL FROM threads",
                "SELECT id, tokens_used, model_provider, NULL, created_at_ms, updated_at_ms, NULL FROM threads",
            };
            foreach (var sql in queries)
            {
                try
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = sql;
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
                        var tokensUsed = reader.IsDBNull(1) ? 0L : reader.GetInt64(1);
                        var provider = reader.IsDBNull(2) ? null : NullIfEmpty(reader.GetString(2));
                        var accountId = reader.IsDBNull(3) ? null : NullIfEmpty(reader.GetString(3));
                        var createdMs = reader.IsDBNull(4) ? (long?)null : reader.GetInt64(4);
                        var updatedMs = reader.IsDBNull(5) ? (long?)null : reader.GetInt64(5);
                        var title = reader.IsDBNull(6) ? null : NullIfEmpty(reader.GetString(6));
                        turnDays.TryGetValue(id, out var weights);
                        var estDays = tokensUsed > 0 ? SpreadEstimatedDays(tokensUsed, createdMs, updatedMs, weights) : new List<EstimatedDayRecord>();
                        list.Add(new SqliteThreadRecord
                        {
                            Id = id,
                            Title = title,
                            Provider = provider,
                            AccountId = accountId,
                            TokensUsed = tokensUsed,
                            UpdatedAtMs = updatedMs ?? createdMs,
                            EstimatedDays = estDays,
                        });
                    }
                    break;
                }
                catch (SqliteException)
                {
                }
            }
        }
        catch (Exception error) when (error is SqliteException or IOException)
        {
        }
        return list;
    }

    private static List<EstimatedDayRecord> SpreadEstimatedDays(long tokensUsed, long? createdMs, long? updatedMs, Dictionary<string, int>? turnWeights)
    {
        var weights = turnWeights != null && turnWeights.Count > 0
            ? new Dictionary<string, int>(turnWeights, StringComparer.Ordinal)
            : new Dictionary<string, int>(StringComparer.Ordinal);
        if (weights.Count == 0)
        {
            var startDt = DateTimeOffset.FromUnixTimeMilliseconds(createdMs ?? updatedMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).ToLocalTime().Date;
            var endDt = DateTimeOffset.FromUnixTimeMilliseconds(updatedMs ?? createdMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).ToLocalTime().Date;
            if (endDt < startDt)
            {
                endDt = startDt;
            }
            for (var d = startDt; d <= endDt && weights.Count < 366; d = d.AddDays(1))
            {
                weights[d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)] = 1;
            }
        }
        var totalWeight = weights.Values.Sum();
        if (totalWeight <= 0)
        {
            return new List<EstimatedDayRecord>();
        }
        var keys = weights.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
        var remaining = tokensUsed;
        var days = new List<EstimatedDayRecord>(keys.Count);
        for (var i = 0; i < keys.Count; i++)
        {
            var share = i == keys.Count - 1 ? remaining : tokensUsed * weights[keys[i]] / totalWeight;
            remaining -= share;
            if (share > 0)
            {
                days.Add(new EstimatedDayRecord { Day = keys[i], Tokens = share });
            }
        }
        return days;
    }

    private static string? NullIfEmpty(string? s)
    {
        var t = s?.Trim();
        return string.IsNullOrEmpty(t) ? null : t;
    }

    private static string CodexHome()
    {
        var env = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (!string.IsNullOrWhiteSpace(env))
        {
            return env.Trim();
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
    }

    private static string CodexSessionsRoot() => Path.Combine(CodexHome(), "sessions");

    private static string IndexFilePath => Path.Combine(AppSettings.Directory, "cache", "codex-native-index.json");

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

    private static Dictionary<string, string> LoadSessionTitles()
    {
        var titles = new Dictionary<string, string>(StringComparer.Ordinal);
        var path = Path.Combine(CodexHome(), "session_index.jsonl");
        if (!File.Exists(path))
        {
            return titles;
        }
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if (line.Length < 10)
                {
                    continue;
                }
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    var id = GetString(root, "id");
                    var name = GetString(root, "thread_name") ?? GetString(root, "name") ?? GetString(root, "title");
                    if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(name))
                    {
                        titles[id] = name;
                    }
                }
                catch (JsonException)
                {
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
        return titles;
    }

    private static string? ReadCurrentAccountId()
    {
        var path = Path.Combine(CodexHome(), "auth.json");
        if (!File.Exists(path))
        {
            return null;
        }
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.TryGetProperty("tokens", out var tokens) && tokens.ValueKind == JsonValueKind.Object)
            {
                return GetString(tokens, "account_id");
            }
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
        }
        return null;
    }

    private static string? GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;

    private static long GetLong(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var val) ? val : 0;

    private static bool TryParseTimestamp(string? raw, out DateTimeOffset dto)
    {
        if (!string.IsNullOrWhiteSpace(raw)
            && DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out dto))
        {
            return true;
        }
        dto = default;
        return false;
    }

    private static bool TryParseUtcMs(string? raw, out long ms)
    {
        if (TryParseTimestamp(raw, out var dto))
        {
            ms = dto.ToUnixTimeMilliseconds();
            return true;
        }
        ms = 0;
        return false;
    }

    private sealed class NativeIndex
    {
        public int Version { get; set; } = IndexVersion;
        public Dictionary<string, FileRecord> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public string? SqliteStamp { get; set; }
        public List<SqliteThreadRecord> Threads { get; set; } = new();
    }

    private sealed class SqliteThreadRecord
    {
        public string Id { get; set; } = "";
        public string? Title { get; set; }
        public string? Provider { get; set; }
        public string? AccountId { get; set; }
        public string? ParentSessionId { get; set; }
        public long TokensUsed { get; set; }
        public long? UpdatedAtMs { get; set; }
        public List<EstimatedDayRecord> EstimatedDays { get; set; } = new();
    }

    private sealed class EstimatedDayRecord
    {
        public string Day { get; set; } = "";
        public long Tokens { get; set; }
    }

    private sealed class FileRecord
    {
        public string Path { get; set; } = "";
        public int Priority { get; set; }
        public long Size { get; set; }
        public long LastWriteUtcTicks { get; set; }
        public long LastByteOffset { get; set; }
        public bool HasSessionMeta { get; set; }
        public string? SessionId { get; set; }
        public string? ParentSessionId { get; set; }
        public string? ForkedFromId { get; set; }
        public long? ForkTimestampMs { get; set; }
        public string? Provider { get; set; }
        public string? AccountId { get; set; }
        public string? CurrentModel { get; set; }
        public bool HasLastTotals { get; set; }
        public long LastTotalInput { get; set; }
        public long LastTotalCached { get; set; }
        public long LastTotalOutput { get; set; }
        public long? LatestActivityMs { get; set; }
        public Dictionary<string, Dictionary<string, ModelBucket>> Days { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, Dictionary<int, HourBucket>> Hours { get; set; } = new(StringComparer.Ordinal);

        public void Reset()
        {
            this.LastByteOffset = 0;
            this.HasSessionMeta = false;
            this.HasLastTotals = false;
            this.LastTotalInput = 0;
            this.LastTotalCached = 0;
            this.LastTotalOutput = 0;
            this.LatestActivityMs = null;
            this.Days.Clear();
            this.Hours.Clear();
        }
    }

    private sealed class HourBucket
    {
        public long Tokens { get; set; }
        public double CostUSD { get; set; }
        public bool HasCost { get; set; }

        public void Add(HourBucket other)
        {
            this.Tokens += other.Tokens;
            if (other.HasCost)
            {
                this.CostUSD += other.CostUSD;
                this.HasCost = true;
            }
        }
    }

    private sealed class ModelBucket
    {
        public long InputTokens { get; set; }
        public long CachedInputTokens { get; set; }
        public long OutputTokens { get; set; }
        public long CacheWriteTokens { get; set; }
        public double CostUSD { get; set; }
        public bool HasCost { get; set; }

        public long TotalTokens => this.InputTokens + this.OutputTokens;

        public void Add(ModelBucket other)
        {
            this.InputTokens += other.InputTokens;
            this.CachedInputTokens += other.CachedInputTokens;
            this.OutputTokens += other.OutputTokens;
            this.CacheWriteTokens += other.CacheWriteTokens;
            if (other.HasCost)
            {
                this.CostUSD += other.CostUSD;
                this.HasCost = true;
            }
        }
    }
}
