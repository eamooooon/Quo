using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using CodexBar.Windows.Data;

namespace CodexBar.Windows.Native;

/// Native C# scanner for DeepSeek Harness (`dsh`) local session JSONs under `~/.deepseek/sessions/*.json`.
public sealed class DeepSeekLocalScanner
{
    public sealed record ScanResult(CostPayload Cost, CodexHistory History);

    public ScanResult Scan()
    {
        var sessionsDir = ResolveSessionsDir();
        var sessions = new List<CodexHistorySession>();
        var dayAgg = new Dictionary<string, (long Tokens, double CostCny, Dictionary<string, (long Tokens, double CostCny)> Models)>(StringComparer.Ordinal);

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

                    var local = ts.ToLocalTime();
                    var dayKey = local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

                    sessions.Add(new CodexHistorySession
                    {
                        Id = id,
                        Title = title,
                        Provider = "deepseek",
                        LatestActivity = ts,
                        Days = new List<CodexHistoryDay>
                        {
                            new()
                            {
                                Day = dayKey,
                                Tokens = tokens,
                                CostUSD = costCny,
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
                catch
                {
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
            Provider = "deepseek",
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

    private static string ResolveSessionsDir()
    {
        var env = NativeHttp.CleanTrim(Environment.GetEnvironmentVariable("DEEPSEEK_HOME"));
        var home = !string.IsNullOrEmpty(env)
            ? env
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".deepseek");
        return Path.Combine(home, "sessions");
    }
}
