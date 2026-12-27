using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using CodexBar.Windows.Data;

namespace CodexBar.Windows.Native;

/// Native C# scanner for DeepSeek Harness (`dsh`):
/// 1) Preview / DSH NEXT: `~/.dsh/storages/session_projcache/sessions/*.json`
/// 2) Legacy CLI: `~/.deepseek/sessions/*.json`
public sealed class DeepSeekLocalScanner
{
    public sealed record ScanResult(CostPayload Cost, CodexHistory History);

    public ScanResult Scan(CostKeyBreakdown? officialHarness = null)
    {
        var sessions = new List<CodexHistorySession>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dayAgg = new Dictionary<string, (long Tokens, double CostCny, Dictionary<string, (long Tokens, double CostCny)> Models)>(StringComparer.Ordinal);

        void AddSession(
            string id,
            string? title,
            string model,
            long tokens,
            long? cachedInputTokens,
            double costCny,
            DateTimeOffset ts)
        {
            if (tokens <= 0 || !seenIds.Add(id))
            {
                return;
            }
            var local = ts.ToLocalTime();
            var dayKey = local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            sessions.Add(new CodexHistorySession
            {
                Id = id,
                Title = title,
                Provider = "dsh",
                LatestActivity = ts,
                Days = new List<CodexHistoryDay>
                {
                    new()
                    {
                        Day = dayKey,
                        Tokens = tokens,
                        CostUSD = costCny,
                        CachedInputTokens = cachedInputTokens,
                        Models = new List<LocalUsageDayModel>
                        {
                            new()
                            {
                                Model = model,
                                TotalTokens = tokens,
                                EstimatedCostUSD = costCny,
                            },
                        },
                        Hours = new List<LocalUsageHour>
                        {
                            new()
                            {
                                Hour = local.Hour,
                                Tokens = tokens,
                                EstimatedCostUSD = costCny,
                            },
                        },
                    },
                },
            });

            if (!dayAgg.TryGetValue(dayKey, out var dAcc))
            {
                dAcc = (0, 0, new Dictionary<string, (long, double)>(StringComparer.OrdinalIgnoreCase));
            }
            dAcc.Tokens += tokens;
            dAcc.CostCny += costCny;
            dAcc.Models.TryGetValue(model, out var mAcc);
            mAcc.Tokens += tokens;
            mAcc.CostCny += costCny;
            dAcc.Models[model] = mAcc;
            dayAgg[dayKey] = dAcc;
        }

        // 1. DSH NEXT / Preview (`~/.dsh/storages/session_projcache/sessions/*.json`)
        var previewDir = ResolvePreviewSessionsDir();
        if (Directory.Exists(previewDir))
        {
            foreach (var file in Directory.EnumerateFiles(previewDir, "*.json", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(file));
                    if (!doc.RootElement.TryGetProperty("record", out var rec) || rec.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }
                    if (!rec.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    long uncachedIn = 0, output = 0, cacheRead = 0, cacheWrite = 0;
                    if (TryGetRowVal(rows, "tokenUsage", out var tu)
                        && tu.TryGetProperty("totals", out var totals)
                        && totals.ValueKind == JsonValueKind.Object)
                    {
                        uncachedIn = NativeHttp.ReadInt64(totals, "uncachedInputTokens") ?? 0;
                        output = NativeHttp.ReadInt64(totals, "outputTokens") ?? 0;
                        cacheRead = NativeHttp.ReadInt64(totals, "cacheReadTokens") ?? 0;
                        cacheWrite = NativeHttp.ReadInt64(totals, "cacheWriteTokens") ?? 0;
                    }

                    var totalTokens = uncachedIn + output + cacheRead + cacheWrite;
                    if (totalTokens <= 0)
                    {
                        continue;
                    }

                    var id = Path.GetFileNameWithoutExtension(file);
                    string? title = null;
                    if (TryGetRowVal(rows, "title", out var titleVal) && titleVal.ValueKind == JsonValueKind.String)
                    {
                        title = titleVal.GetString()?.Trim();
                    }
                    if (string.IsNullOrEmpty(title)
                        && TryGetRowVal(rows, "titleInput", out var ti)
                        && ti.TryGetProperty("first", out var first)
                        && first.ValueKind == JsonValueKind.Object)
                    {
                        title = NativeHttp.ReadString(first, "text");
                    }

                    var model = "deepseek";
                    if (TryGetRowVal(rows, "modelSelection", out var ms)
                        && ms.TryGetProperty("lastUsed", out var lastUsed)
                        && lastUsed.ValueKind == JsonValueKind.Object)
                    {
                        model = NativeHttp.ReadString(lastUsed, "model") ?? model;
                    }

                    long? epochMs = null;
                    if (TryGetRowVal(rows, "timeContext", out var tc))
                    {
                        epochMs = NativeHttp.ReadInt64(tc, "lastMessageTime", "lastInjectionTime");
                    }
                    if (epochMs is not > 0 && TryGetRowVal(rows, "sessionListMetadata", out var slm))
                    {
                        epochMs = NativeHttp.ReadInt64(slm, "lastPromptAt");
                    }
                    if (epochMs is not > 0 && rec.TryGetProperty("identity", out var ident) && ident.ValueKind == JsonValueKind.Object)
                    {
                        epochMs = NativeHttp.ReadInt64(ident, "createdAt");
                    }

                    var ts = epochMs is > 0
                        ? DateTimeOffset.FromUnixTimeMilliseconds(epochMs.Value)
                        : new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero);

                    var costCny = EstimateDeepSeekCostCny(model, uncachedIn, cacheRead, cacheWrite, output);
                    AddSession(id, title, model, totalTokens, cacheRead > 0 ? cacheRead : null, costCny, ts);
                }
                catch
                {
                }
            }
        }

        // 2. Legacy CLI (`~/.deepseek/sessions/*.json`)
        var sessionsDir = ResolveLegacySessionsDir();
        if (Directory.Exists(sessionsDir))
        {
            foreach (var file in Directory.EnumerateFiles(sessionsDir, "*.json", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(file));
                    if (!doc.RootElement.TryGetProperty("metadata", out var meta) || meta.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }
                    var id = NativeHttp.ReadString(meta, "id") ?? Path.GetFileNameWithoutExtension(file);
                    var title = NativeHttp.ReadString(meta, "title");
                    var model = NativeHttp.ReadString(meta, "model") ?? "deepseek";
                    var tokens = NativeHttp.ReadInt64(meta, "total_tokens") ?? 0;
                    if (tokens <= 0)
                    {
                        continue;
                    }

                    double costCny = 0;
                    if (meta.TryGetProperty("cost", out var costObj) && costObj.ValueKind == JsonValueKind.Object)
                    {
                        var sess = NativeHttp.ReadDouble(costObj, "session_cost_cny") ?? 0;
                        var sub = NativeHttp.ReadDouble(costObj, "subagent_cost_cny") ?? 0;
                        var hw = NativeHttp.ReadDouble(costObj, "displayed_cost_high_water_cny") ?? 0;
                        costCny = Math.Max(sess + sub, hw);
                    }
                    if (costCny <= 0 && tokens > 0)
                    {
                        // Conservative fallback estimate when legacy session leaves cost as 0.
                        costCny = tokens / 1_000_000.0 * 2.0;
                    }

                    var tsRaw = NativeHttp.ReadString(meta, "updated_at", "created_at");
                    DateTimeOffset ts;
                    if (!string.IsNullOrEmpty(tsRaw) && DateTimeOffset.TryParse(tsRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
                    {
                        ts = parsed;
                    }
                    else
                    {
                        ts = new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero);
                    }

                    AddSession(id, title, model, tokens, null, costCny, ts);
                }
                catch
                {
                }
            }
        }

        // Reconcile against official DeepSeek platform Harness (DSH) billing when Platform Token is configured.
        // Local projcache omits `web/deepseek-search-llm-request` and `session/title-llm-request` token usage
        // (those events in session.v4.jsonl.zstd only store the request body without response usage).
        // Attribute any daily official delta back to the real sessions on that day rather than creating a fake session.
        if (officialHarness?.Daily is { Count: > 0 } officialDays)
        {
            foreach (var off in officialDays)
            {
                var offTokens = off.TotalTokens ?? 0;
                var offCost = off.TotalCost ?? 0;
                if (offTokens <= 0 && offCost <= 0) continue;

                dayAgg.TryGetValue(off.Date, out var localAcc);
                var deltaTokens = Math.Max(0, offTokens - localAcc.Tokens);
                var deltaCost = Math.Max(0, offCost - localAcc.CostCny);
                if (deltaTokens <= 0 && deltaCost <= 0.0001) continue;

                var daySessions = sessions
                    .Select(s => (Session: s, Day: s.Days.FirstOrDefault(d => d.Day == off.Date)))
                    .Where(x => x.Day != null)
                    .ToList();

                if (daySessions.Count > 0)
                {
                    var totalLocalTokens = daySessions.Sum(x => Math.Max(1L, x.Day!.Tokens));
                    var totalLocalCache = daySessions.Sum(x => x.Day!.CachedInputTokens ?? 0L);
                    var deltaCache = Math.Max(0L, (off.CacheReadTokens ?? 0L) - totalLocalCache);
                    long remainingTokens = deltaTokens;
                    long remainingCache = deltaCache;
                    double remainingCost = deltaCost;
                    for (var i = 0; i < daySessions.Count; i++)
                    {
                        var item = daySessions[i];
                        var day = item.Day!;
                        long addTokens;
                        long addCache;
                        double addCost;
                        if (i == daySessions.Count - 1)
                        {
                            addTokens = remainingTokens;
                            addCache = remainingCache;
                            addCost = remainingCost;
                        }
                        else
                        {
                            var ratio = Math.Max(1L, day.Tokens) / (double)totalLocalTokens;
                            addTokens = (long)Math.Round(deltaTokens * ratio);
                            addCache = (long)Math.Round(deltaCache * ratio);
                            addCost = deltaCost * ratio;
                            remainingTokens -= addTokens;
                            remainingCache -= addCache;
                            remainingCost -= addCost;
                        }

                        day.Tokens += addTokens;
                        if (addCache > 0)
                        {
                            day.CachedInputTokens = (day.CachedInputTokens ?? 0) + addCache;
                        }
                        day.CostUSD = (day.CostUSD ?? 0) + addCost;
                        if (day.Models is { Count: > 0 })
                        {
                            day.Models[0].TotalTokens += addTokens;
                            day.Models[0].EstimatedCostUSD = (day.Models[0].EstimatedCostUSD ?? 0) + addCost;
                        }
                        if (day.Hours is { Count: > 0 })
                        {
                            day.Hours[0].Tokens += addTokens;
                            day.Hours[0].EstimatedCostUSD = (day.Hours[0].EstimatedCostUSD ?? 0) + addCost;
                        }
                    }

                    // Sync dayAgg so CostPayload matches the reconciled total.
                    if (!dayAgg.TryGetValue(off.Date, out var dAcc))
                    {
                        dAcc = (0, 0, new Dictionary<string, (long, double)>(StringComparer.OrdinalIgnoreCase));
                    }
                    dAcc.Tokens += deltaTokens;
                    dAcc.CostCny += deltaCost;
                    var topModel = off.ModelBreakdowns?.FirstOrDefault()?.ModelName
                        ?? dAcc.Models.Keys.FirstOrDefault()
                        ?? "deepseek-flash";
                    dAcc.Models.TryGetValue(topModel, out var mAcc);
                    dAcc.Models[topModel] = (mAcc.Tokens + deltaTokens, mAcc.CostCny + deltaCost);
                    dayAgg[off.Date] = dAcc;
                }
                else
                {
                    var topModel = off.ModelBreakdowns?.FirstOrDefault()?.ModelName ?? "deepseek-flash";
                    var parsedDay = DateTime.TryParseExact(off.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                        ? d
                        : DateTime.Now.Date;
                    var ts = new DateTimeOffset(parsedDay.AddHours(DateTime.Now.Date == parsedDay ? DateTime.Now.Hour : 12), TimeZoneInfo.Local.GetUtcOffset(parsedDay));
                    AddSession(
                        $"dsh-platform-delta-{off.Date}",
                        "其他 / 已删除会话",
                        topModel,
                        deltaTokens > 0 ? deltaTokens : 1,
                        null,
                        deltaCost,
                        ts);
                }
            }
        }

        var today = DateTime.Now.Date;
        var todayKey = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var windowStartKey = today.AddDays(-29).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var dailyEntries = new List<CostDailyEntry>();
        long last30Tokens = 0;
        double last30Cost = 0;
        long todayTokens = 0;
        double todayCost = 0;

        foreach (var dayKey in dayAgg.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            var d = dayAgg[dayKey];
            var breakdowns = d.Models
                .OrderByDescending(kv => kv.Value.Tokens)
                .Select(kv => new CostModelBreakdown
                {
                    ModelName = kv.Key,
                    TotalTokens = kv.Value.Tokens,
                    Cost = kv.Value.CostCny,
                })
                .ToList();

            dailyEntries.Add(new CostDailyEntry
            {
                Date = dayKey,
                TotalTokens = d.Tokens,
                TotalCost = d.CostCny,
                ModelsUsed = d.Models.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList(),
                ModelBreakdowns = breakdowns,
            });

            if (string.CompareOrdinal(dayKey, windowStartKey) >= 0)
            {
                last30Tokens += d.Tokens;
                last30Cost += d.CostCny;
            }
            if (dayKey == todayKey)
            {
                todayTokens = d.Tokens;
                todayCost = d.CostCny;
            }
        }

        var cost = new CostPayload
        {
            Provider = "dsh",
            Source = "native-local",
            UpdatedAt = DateTimeOffset.Now,
            CurrencyCode = "CNY",
            SessionTokens = todayTokens,
            SessionCostUSD = todayCost,
            HistoryDays = 30,
            Last30DaysTokens = last30Tokens,
            Last30DaysCostUSD = last30Cost,
            Daily = dailyEntries,
        };

        var history = new CodexHistory
        {
            CurrentAccountId = null,
            Sessions = sessions.OrderByDescending(s => s.LatestActivity ?? DateTimeOffset.MinValue).ToList(),
        };

        return new ScanResult(cost, history);
    }

    private static bool TryGetRowVal(JsonElement rows, string key, out JsonElement val)
    {
        if (rows.TryGetProperty(key, out var row)
            && row.ValueKind == JsonValueKind.Object
            && row.TryGetProperty("val", out val)
            && val.ValueKind != JsonValueKind.Null
            && val.ValueKind != JsonValueKind.Undefined)
        {
            return true;
        }
        val = default;
        return false;
    }

    /// DeepSeek API CNY pricing:
    /// - deepseek-flash: ¥1/1M uncached input, ¥0.1/1M cache hit, ¥1/1M cache write, ¥2.8/1M output (verified against platform.deepseek.com)
    /// - default / deepseek-chat: ¥2/1M uncached input, ¥0.2/1M cache hit, ¥2/1M cache write, ¥3/1M output
    private static double EstimateDeepSeekCostCny(string model, long uncachedIn, long cacheRead, long cacheWrite, long output)
    {
        if (model.Contains("flash", StringComparison.OrdinalIgnoreCase))
        {
            return (uncachedIn * 1.0 + cacheRead * 0.1 + cacheWrite * 1.0 + output * 2.8) / 1_000_000.0;
        }
        return (uncachedIn * 2.0 + cacheRead * 0.2 + cacheWrite * 2.0 + output * 3.0) / 1_000_000.0;
    }

    private static string ResolvePreviewSessionsDir()
    {
        var env = NativeHttp.CleanTrim(Environment.GetEnvironmentVariable("DSH_HOME"));
        var home = !string.IsNullOrEmpty(env)
            ? env
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh");
        return Path.Combine(home, "storages", "session_projcache", "sessions");
    }

    private static string ResolveLegacySessionsDir()
    {
        var env = NativeHttp.CleanTrim(Environment.GetEnvironmentVariable("DEEPSEEK_HOME"));
        var home = !string.IsNullOrEmpty(env)
            ? env
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".deepseek");
        return Path.Combine(home, "sessions");
    }
}
