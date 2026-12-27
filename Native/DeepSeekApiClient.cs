using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CodexBar.Windows.Data;

namespace CodexBar.Windows.Native;

/// Native C# DeepSeek client:
/// 1) Fetches live balance via `https://api.deepseek.com/user/balance` (API Key).
/// 2) Fetches daily usage/cost via `platform.deepseek.com` when an optional Platform Token is configured,
///    or falls back to tracking daily balance-decrease deltas locally (always showing ¥0.00 / 0 when idle).
public sealed class DeepSeekApiClient
{
    private const string BalanceUrl = "https://api.deepseek.com/user/balance";
    private const string UsageAmountByKeyUrl = "https://platform.deepseek.com/api/v0/usage/by_api_key/amount";
    private const string UsageCostByKeyUrl = "https://platform.deepseek.com/api/v0/usage/by_api_key/cost";

    private static readonly object SpendLock = new();
    private readonly NativeConfigStore configStore;

    public DeepSeekApiClient(NativeConfigStore configStore)
    {
        this.configStore = configStore;
    }

    public async Task<ProviderPayload> FetchAsync(
        AccountStore.ProviderAccount? account = null,
        CancellationToken ct = default,
        string providerId = "deepseek")
    {
        var apiKey = !string.IsNullOrWhiteSpace(account?.ApiKey) ? account!.ApiKey!.Trim() : ResolveApiKey(providerId);
        if (string.IsNullOrEmpty(apiKey))
        {
            return ErrorPayload(providerId, "Missing DeepSeek API key.");
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, BalanceUrl);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var resp = await NativeHttp.Shared.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                return ErrorPayload(providerId, $"DeepSeek API error: HTTP {(int)resp.StatusCode}");
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var isAvailable = NativeHttp.ReadBool(root, "is_available") ?? true;

            string currency = "CNY";
            double totalBalance = 0;
            double grantedBalance = 0;
            double toppedUpBalance = 0;

            if (root.TryGetProperty("balance_infos", out var infos) && infos.ValueKind == JsonValueKind.Array)
            {
                JsonElement? selected = null;
                foreach (var info in infos.EnumerateArray())
                {
                    if (selected == null)
                    {
                        selected = info;
                    }
                    var cur = NativeHttp.ReadString(info, "currency");
                    if (string.Equals(cur, "CNY", StringComparison.OrdinalIgnoreCase))
                    {
                        selected = info;
                        break;
                    }
                }
                if (selected is { } s)
                {
                    currency = NativeHttp.ReadString(s, "currency") ?? "CNY";
                    totalBalance = NativeHttp.ReadDouble(s, "total_balance") ?? 0;
                    grantedBalance = NativeHttp.ReadDouble(s, "granted_balance") ?? 0;
                    toppedUpBalance = NativeHttp.ReadDouble(s, "topped_up_balance") ?? 0;
                }
            }

            if (providerId == "deepseek")
            {
                RecordBalanceDelta(AccountSpendKey(account), currency, totalBalance);
            }

            var symbol = string.Equals(currency, "CNY", StringComparison.OrdinalIgnoreCase) ? "¥" : "$";
            string detail;
            double usedPercent;
            if (totalBalance <= 0)
            {
                detail = $"{symbol}0.00 — add credits at platform.deepseek.com";
                usedPercent = 100;
            }
            else if (!isAvailable)
            {
                detail = "Balance unavailable for API calls";
                usedPercent = 100;
            }
            else
            {
                detail = string.Format(
                    CultureInfo.InvariantCulture,
                    "{0}{1:F2} (Paid: {0}{2:F2} / Granted: {0}{3:F2})",
                    symbol, totalBalance, toppedUpBalance, grantedBalance);
                usedPercent = 0;
            }

            return new ProviderPayload
            {
                Provider = providerId,
                Source = "api",
                RateWindowLabels = new RateWindowLabels { Primary = "Balance" },
                Usage = new UsageSnapshot
                {
                    Primary = new RateWindow
                    {
                        UsedPercent = usedPercent,
                        ResetDescription = detail,
                    },
                    UpdatedAt = DateTimeOffset.UtcNow,
                    Identity = new ProviderIdentitySnapshot { ProviderID = providerId },
                },
            };
        }
        catch (Exception ex)
        {
            return ErrorPayload(providerId, $"DeepSeek network error: {NativeHttp.FormatException(ex)}");
        }
    }

    public CostPayload BuildLocalCostSnapshot(AccountStore.ProviderAccount? account = null) =>
        BuildBalanceDeltaCostPayload(AccountSpendKey(account));

    public async Task<CostPayload> FetchCostAsync(
        AccountStore.ProviderAccount? account = null,
        CancellationToken ct = default)
    {
        var platformToken = this.ResolvePlatformToken();
        if (!string.IsNullOrEmpty(platformToken))
        {
            try
            {
                var official = await FetchPlatformUsageAsync(platformToken, account, ct);
                if (official != null)
                {
                    return official;
                }
            }
            catch
            {
                // Fall back to local balance-delta tracker below.
            }
        }

        return BuildBalanceDeltaCostPayload(AccountSpendKey(account));
    }

    private string? ResolvePlatformToken()
    {
        var raw = this.configStore.GetPlatformToken("deepseek");
        if (string.IsNullOrEmpty(raw))
        {
            foreach (var env in new[] { "DEEPSEEK_PLATFORM_TOKEN", "DEEPSEEK_USER_TOKEN" })
            {
                var val = NativeHttp.CleanTrim(Environment.GetEnvironmentVariable(env));
                if (!string.IsNullOrEmpty(val))
                {
                    raw = val;
                    break;
                }
            }
        }
        return NormalizePlatformToken(raw);
    }

    private static string? NormalizePlatformToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }
        var tok = raw.Trim();
        if (tok.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(tok);
                var val = NativeHttp.ReadString(doc.RootElement, "value", "token");
                if (!string.IsNullOrEmpty(val))
                {
                    tok = val.Trim();
                }
            }
            catch
            {
            }
        }
        if (tok.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            tok = tok[7..].Trim();
        }
        return string.IsNullOrEmpty(tok) ? null : tok;
    }

    private static async Task<CostPayload?> FetchPlatformUsageAsync(
        string platformToken,
        AccountStore.ProviderAccount? account,
        CancellationToken ct)
    {
        var now = DateTimeOffset.Now;
        var todayLocal = now.Date;
        var startLocal = todayLocal.AddDays(-29);
        var endLocal = todayLocal.AddDays(1);
        var tzSec = (int)TimeZoneInfo.Local.GetUtcOffset(now).TotalSeconds;
        var startEpoch = new DateTimeOffset(startLocal, TimeZoneInfo.Local.GetUtcOffset(startLocal)).ToUnixTimeSeconds();
        var endEpoch = new DateTimeOffset(endLocal, TimeZoneInfo.Local.GetUtcOffset(endLocal)).ToUnixTimeSeconds();
        var query = $"?start={startEpoch}&end={endEpoch}&tz={tzSec}";

        async Task<JsonDocument?> GetAsync(string url)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url + query);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", platformToken);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            req.Headers.TryAddWithoutValidation("x-client-platform", "web");
            using var resp = await NativeHttp.Shared.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }
            return JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        }

        var amtTask = GetAsync(UsageAmountByKeyUrl);
        var costTask = GetAsync(UsageCostByKeyUrl);
        await Task.WhenAll(amtTask, costTask);

        using var amtDoc = await amtTask;
        using var costDoc = await costTask;
        if (amtDoc == null && costDoc == null)
        {
            return null;
        }

        static JsonElement? UnwrapBizData(JsonDocument? doc)
        {
            if (doc == null) return null;
            var cur = doc.RootElement;
            if (cur.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object) cur = d;
            if (cur.TryGetProperty("biz_data", out var bd) && bd.ValueKind == JsonValueKind.Object) cur = bd;
            return cur;
        }

        var amtBiz = UnwrapBizData(amtDoc);
        var costBiz = UnwrapBizData(costDoc);

        var dayTokens = new Dictionary<string, long>(StringComparer.Ordinal);
        var dayCacheRead = new Dictionary<string, long>(StringComparer.Ordinal);
        var dayCosts = new Dictionary<string, double>(StringComparer.Ordinal);
        var dayModels = new Dictionary<string, Dictionary<string, (long Tokens, double Cost)>>(StringComparer.Ordinal);
        var perKey = new Dictionary<string, (
            string KeyId,
            string KeyName,
            string? SensitiveId,
            bool IsHarness,
            Dictionary<string, long> DayTokens,
            Dictionary<string, long> DayCacheRead,
            Dictionary<string, double> DayCosts,
            Dictionary<string, Dictionary<string, (long Tokens, double Cost)>> DayModels)>(StringComparer.OrdinalIgnoreCase);
        string currency = "CNY";

        (string KeyId, string KeyName, string? SensitiveId, bool IsHarness) ExtractKeyMeta(JsonElement series)
        {
            if (series.TryGetProperty("api_key", out var ko) && ko.ValueKind == JsonValueKind.Object)
            {
                var tid = NativeHttp.ReadString(ko, "tracking_id");
                var name = NativeHttp.ReadString(ko, "name");
                var sid = NativeHttp.ReadString(ko, "sensitive_id");
                var keyType = NativeHttp.ReadString(ko, "key_type");
                var isHarness = string.Equals(keyType, "DSH", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(sid, "Managed by Harness", StringComparison.OrdinalIgnoreCase);
                var id = !string.IsNullOrEmpty(tid) ? tid : (!string.IsNullOrEmpty(name) ? name : "default");
                var display = !string.IsNullOrEmpty(name) ? name : (!string.IsNullOrEmpty(sid) ? sid : id);
                return (id, display, sid, isHarness);
            }
            return ("default", "Default", null, false);
        }

        (string KeyId, string KeyName, string? SensitiveId, bool IsHarness, Dictionary<string, long> DayTokens, Dictionary<string, long> DayCacheRead, Dictionary<string, double> DayCosts, Dictionary<string, Dictionary<string, (long Tokens, double Cost)>> DayModels) GetOrAddKey((string KeyId, string KeyName, string? SensitiveId, bool IsHarness) meta)
        {
            if (!perKey.TryGetValue(meta.KeyId, out var acc))
            {
                acc = (
                    meta.KeyId,
                    meta.KeyName,
                    meta.SensitiveId,
                    meta.IsHarness,
                    new Dictionary<string, long>(StringComparer.Ordinal),
                    new Dictionary<string, long>(StringComparer.Ordinal),
                    new Dictionary<string, double>(StringComparer.Ordinal),
                    new Dictionary<string, Dictionary<string, (long, double)>>(StringComparer.Ordinal));
                perKey[meta.KeyId] = acc;
            }
            return acc;
        }

        static double ReadFlexibleDouble(JsonElement el, string prop)
        {
            if (!el.TryGetProperty(prop, out var v)) return 0;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)) return d;
            if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)) return parsed;
            return 0;
        }

        static string? BucketDayKey(JsonElement bucket)
        {
            var ts = NativeHttp.ReadInt64(bucket, "time");
            if (ts is > 0)
            {
                return DateTimeOffset.FromUnixTimeSeconds(ts.Value).ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            }
            var dateStr = NativeHttp.ReadString(bucket, "date", "day");
            return !string.IsNullOrEmpty(dateStr) && dateStr.Length >= 10 ? dateStr[..10] : null;
        }

        // Parse `/usage/by_api_key/amount`: biz_data.series[].buckets[].usage
        if (amtBiz is { } amtRoot && amtRoot.TryGetProperty("series", out var amtSeries) && amtSeries.ValueKind == JsonValueKind.Array)
        {
            foreach (var series in amtSeries.EnumerateArray())
            {
                if (!series.TryGetProperty("buckets", out var buckets) || buckets.ValueKind != JsonValueKind.Array) continue;
                var model = NativeHttp.ReadString(series, "model") ?? "deepseek";
                var keyAcc = GetOrAddKey(ExtractKeyMeta(series));

                foreach (var bucket in buckets.EnumerateArray())
                {
                    var date = BucketDayKey(bucket);
                    if (date == null) continue;
                    long tokens = 0;
                    long cacheHit = 0;
                    if (bucket.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
                    {
                        cacheHit = NativeHttp.ReadInt64(u, "PROMPT_CACHE_HIT_TOKEN") ?? 0;
                        tokens += NativeHttp.ReadInt64(u, "PROMPT_CACHE_MISS_TOKEN") ?? 0;
                        tokens += cacheHit;
                        tokens += NativeHttp.ReadInt64(u, "RESPONSE_TOKEN") ?? 0;
                    }
                    if (tokens <= 0) continue;

                    dayTokens[date] = dayTokens.GetValueOrDefault(date) + tokens;
                    if (cacheHit > 0) dayCacheRead[date] = dayCacheRead.GetValueOrDefault(date) + cacheHit;
                    if (!dayModels.TryGetValue(date, out var dm))
                    {
                        dayModels[date] = dm = new Dictionary<string, (long, double)>(StringComparer.OrdinalIgnoreCase);
                    }
                    dm.TryGetValue(model, out var mAcc);
                    dm[model] = (mAcc.Tokens + tokens, mAcc.Cost);

                    keyAcc.DayTokens[date] = keyAcc.DayTokens.GetValueOrDefault(date) + tokens;
                    if (cacheHit > 0) keyAcc.DayCacheRead[date] = keyAcc.DayCacheRead.GetValueOrDefault(date) + cacheHit;
                    if (!keyAcc.DayModels.TryGetValue(date, out var kdm))
                    {
                        keyAcc.DayModels[date] = kdm = new Dictionary<string, (long, double)>(StringComparer.OrdinalIgnoreCase);
                    }
                    kdm.TryGetValue(model, out var kmAcc);
                    kdm[model] = (kmAcc.Tokens + tokens, kmAcc.Cost);
                }
            }
        }

        // Parse `/usage/by_api_key/cost`: biz_data.data[].series[].buckets[].cost
        if (costBiz is { } costRoot && costRoot.TryGetProperty("data", out var currencyGroups) && currencyGroups.ValueKind == JsonValueKind.Array)
        {
            JsonElement? chosenGroup = null;
            foreach (var grp in currencyGroups.EnumerateArray())
            {
                if (chosenGroup == null) chosenGroup = grp;
                if (string.Equals(NativeHttp.ReadString(grp, "currency"), "CNY", StringComparison.OrdinalIgnoreCase))
                {
                    chosenGroup = grp;
                    break;
                }
            }
            if (chosenGroup is { } g)
            {
                currency = NativeHttp.ReadString(g, "currency") ?? "CNY";
                if (g.TryGetProperty("series", out var costSeries) && costSeries.ValueKind == JsonValueKind.Array)
                {
                    foreach (var series in costSeries.EnumerateArray())
                    {
                        if (!series.TryGetProperty("buckets", out var buckets) || buckets.ValueKind != JsonValueKind.Array) continue;
                        var model = NativeHttp.ReadString(series, "model") ?? "deepseek";
                        var keyAcc = GetOrAddKey(ExtractKeyMeta(series));

                        foreach (var bucket in buckets.EnumerateArray())
                        {
                            var date = BucketDayKey(bucket);
                            if (date == null) continue;
                            var costVal = ReadFlexibleDouble(bucket, "cost");
                            if (costVal <= 0) continue;

                            dayCosts[date] = dayCosts.GetValueOrDefault(date) + costVal;
                            if (!dayModels.TryGetValue(date, out var dm))
                            {
                                dayModels[date] = dm = new Dictionary<string, (long, double)>(StringComparer.OrdinalIgnoreCase);
                            }
                            dm.TryGetValue(model, out var mAcc);
                            dm[model] = (mAcc.Tokens, mAcc.Cost + costVal);

                            keyAcc.DayCosts[date] = keyAcc.DayCosts.GetValueOrDefault(date) + costVal;
                            if (!keyAcc.DayModels.TryGetValue(date, out var kdm))
                            {
                                keyAcc.DayModels[date] = kdm = new Dictionary<string, (long, double)>(StringComparer.OrdinalIgnoreCase);
                            }
                            kdm.TryGetValue(model, out var kmAcc);
                            kdm[model] = (kmAcc.Tokens, kmAcc.Cost + costVal);
                        }
                    }
                }
            }
        }

        static List<CostDailyEntry> BuildDailyList(
            Dictionary<string, long> tokensByDay,
            Dictionary<string, long> cacheReadByDay,
            Dictionary<string, double> costsByDay,
            Dictionary<string, Dictionary<string, (long Tokens, double Cost)>> modelsByDay)
        {
            var days = tokensByDay.Keys.Union(costsByDay.Keys).OrderBy(k => k, StringComparer.Ordinal).ToList();
            return days.Select(d =>
            {
                List<CostModelBreakdown>? breakdowns = null;
                List<string>? modelsUsed = null;
                if (modelsByDay.TryGetValue(d, out var dm) && dm.Count > 0)
                {
                    breakdowns = dm
                        .OrderByDescending(kv => kv.Value.Cost)
                        .ThenByDescending(kv => kv.Value.Tokens)
                        .Select(kv => new CostModelBreakdown
                        {
                            ModelName = kv.Key,
                            TotalTokens = kv.Value.Tokens,
                            Cost = kv.Value.Cost,
                        })
                        .ToList();
                    modelsUsed = breakdowns.Select(b => b.ModelName).ToList();
                }
                var cacheRead = cacheReadByDay.GetValueOrDefault(d);
                return new CostDailyEntry
                {
                    Date = d,
                    CacheReadTokens = cacheRead > 0 ? cacheRead : null,
                    TotalTokens = tokensByDay.GetValueOrDefault(d),
                    TotalCost = costsByDay.GetValueOrDefault(d),
                    ModelsUsed = modelsUsed,
                    ModelBreakdowns = breakdowns,
                };
            }).ToList();
        }

        var todayKey = todayLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var daily = BuildDailyList(dayTokens, dayCacheRead, dayCosts, dayModels);
        var keyBreakdowns = perKey.Values
            .Select(k => new CostKeyBreakdown
            {
                KeyId = k.KeyId,
                KeyName = k.KeyName,
                SensitiveId = k.SensitiveId,
                IsHarness = k.IsHarness,
                TodayTokens = k.DayTokens.GetValueOrDefault(todayKey),
                TodayCost = k.DayCosts.GetValueOrDefault(todayKey),
                TotalTokens = k.DayTokens.Values.Sum(),
                TotalCost = k.DayCosts.Values.Sum(),
                Daily = BuildDailyList(k.DayTokens, k.DayCacheRead, k.DayCosts, k.DayModels),
            })
            .OrderByDescending(k => k.TotalCost)
            .ThenByDescending(k => k.TotalTokens)
            .ToList();

        return new CostPayload
        {
            Provider = "deepseek",
            Source = "platform-api",
            UpdatedAt = DateTimeOffset.Now,
            CurrencyCode = currency,
            SessionTokens = dayTokens.GetValueOrDefault(todayKey),
            SessionCostUSD = dayCosts.GetValueOrDefault(todayKey),
            HistoryDays = 30,
            Last30DaysTokens = dayTokens.Values.Sum(),
            Last30DaysCostUSD = dayCosts.Values.Sum(),
            Daily = daily,
            KeyBreakdowns = keyBreakdowns,
        };
    }

    // ── Local balance-delta spend tracker (default when no Platform Token, isolated per API key) ──

    private sealed class AccountSpendState
    {
        public string Currency { get; set; } = "CNY";
        public double? LastBalance { get; set; }
        public Dictionary<string, double> DailySpend { get; set; } = new(StringComparer.Ordinal);
    }

    private sealed class BalanceSpendFile
    {
        public int Version { get; set; } = 2;
        public string? Currency { get; set; }
        public double? LastBalance { get; set; }
        public Dictionary<string, double>? DailySpend { get; set; }
        public Dictionary<string, AccountSpendState> Accounts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static string AccountSpendKey(AccountStore.ProviderAccount? account) =>
        !string.IsNullOrWhiteSpace(account?.Id) ? account!.Id : "default";

    private static string SpendCachePath => Path.Combine(AppSettings.Directory, "cache", "deepseek-balance-spend.json");

    private static BalanceSpendFile LoadSpendFileUnlocked()
    {
        if (File.Exists(SpendCachePath))
        {
            try
            {
                return JsonSerializer.Deserialize<BalanceSpendFile>(File.ReadAllText(SpendCachePath), NativeHttp.JsonOptions)
                    ?? new BalanceSpendFile();
            }
            catch
            {
            }
        }
        return new BalanceSpendFile();
    }

    private static void SaveSpendFileUnlocked(BalanceSpendFile file)
    {
        try
        {
            var dir = Path.GetDirectoryName(SpendCachePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = SpendCachePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(file));
            File.Move(tmp, SpendCachePath, overwrite: true);
        }
        catch
        {
        }
    }

    private static AccountSpendState GetOrCreateStateUnlocked(BalanceSpendFile file, string accountKey)
    {
        if (file.Accounts.TryGetValue(accountKey, out var state))
        {
            return state;
        }
        // Migrate legacy v1 top-level balance state into the first active key.
        if (file.Version < 2 && (file.LastBalance.HasValue || (file.DailySpend != null && file.DailySpend.Count > 0)))
        {
            state = new AccountSpendState
            {
                Currency = string.IsNullOrEmpty(file.Currency) ? "CNY" : file.Currency,
                LastBalance = file.LastBalance,
                DailySpend = file.DailySpend ?? new Dictionary<string, double>(StringComparer.Ordinal),
            };
            file.Version = 2;
            file.Currency = null;
            file.LastBalance = null;
            file.DailySpend = null;
            file.Accounts[accountKey] = state;
            return state;
        }
        state = new AccountSpendState();
        file.Accounts[accountKey] = state;
        return state;
    }

    public static void RemoveSpendAccount(string accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId)) return;
        lock (SpendLock)
        {
            var file = LoadSpendFileUnlocked();
            if (file.Accounts.Remove(accountId))
            {
                SaveSpendFileUnlocked(file);
            }
        }
    }

    private static void RecordBalanceDelta(string accountKey, string currency, double currentBalance)
    {
        lock (SpendLock)
        {
            var file = LoadSpendFileUnlocked();
            var state = GetOrCreateStateUnlocked(file, accountKey);
            var todayKey = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (!string.Equals(state.Currency, currency, StringComparison.OrdinalIgnoreCase))
            {
                state.Currency = currency;
                state.LastBalance = currentBalance;
            }
            else if (state.LastBalance is { } prev && currentBalance < prev - 0.0001)
            {
                var delta = prev - currentBalance;
                state.DailySpend[todayKey] = state.DailySpend.GetValueOrDefault(todayKey) + delta;
                state.LastBalance = currentBalance;
            }
            else
            {
                state.LastBalance = currentBalance;
            }

            // Prune older than 180 days.
            var cutoff = DateTime.Now.Date.AddDays(-180).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            foreach (var k in state.DailySpend.Keys.Where(k => string.CompareOrdinal(k, cutoff) < 0).ToList())
            {
                state.DailySpend.Remove(k);
            }

            SaveSpendFileUnlocked(file);
        }
    }

    private static CostPayload BuildBalanceDeltaCostPayload(string accountKey)
    {
        AccountSpendState state;
        lock (SpendLock)
        {
            var file = LoadSpendFileUnlocked();
            state = GetOrCreateStateUnlocked(file, accountKey);
        }

        var today = DateTime.Now.Date;
        var todayKey = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var windowStartKey = today.AddDays(-29).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var daily = state.DailySpend
            .Where(kv => kv.Value > 0)
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new CostDailyEntry
            {
                Date = kv.Key,
                TotalTokens = 0,
                TotalCost = kv.Value,
            })
            .ToList();

        var last30Cost = state.DailySpend
            .Where(kv => string.CompareOrdinal(kv.Key, windowStartKey) >= 0)
            .Sum(kv => kv.Value);

        return new CostPayload
        {
            Provider = "deepseek",
            Source = "balance-delta",
            UpdatedAt = DateTimeOffset.Now,
            CurrencyCode = state.Currency,
            SessionTokens = 0,
            SessionCostUSD = state.DailySpend.GetValueOrDefault(todayKey),
            HistoryDays = 30,
            Last30DaysTokens = 0,
            Last30DaysCostUSD = last30Cost,
            Daily = daily,
        };
    }

    public static string? ResolveDefaultApiKey(NativeConfigStore configStore)
    {
        var fromConfig = configStore.GetApiKey("deepseek");
        if (!string.IsNullOrEmpty(fromConfig))
        {
            return fromConfig;
        }
        foreach (var envKey in new[] { "DEEPSEEK_API_KEY", "DEEPSEEK_KEY" })
        {
            var val = Environment.GetEnvironmentVariable(envKey);
            if (val != null)
            {
                return NativeHttp.CleanTrim(val);
            }
        }
        return ReadHarnessApiKey();
    }

    private string? ResolveApiKey(string providerId)
    {
        if (providerId == "dsh")
        {
            var harness = ReadHarnessApiKey();
            if (!string.IsNullOrEmpty(harness))
            {
                return harness;
            }
        }

        var fromConfig = this.configStore.GetApiKey(providerId) ?? this.configStore.GetApiKey("deepseek");
        if (!string.IsNullOrEmpty(fromConfig))
        {
            return fromConfig;
        }

        foreach (var envKey in new[] { "DEEPSEEK_API_KEY", "DEEPSEEK_KEY" })
        {
            var val = Environment.GetEnvironmentVariable(envKey);
            if (val != null)
            {
                return NativeHttp.CleanTrim(val);
            }
        }

        return ReadHarnessApiKey();
    }

    private static string? ReadHarnessApiKey()
    {
        var deepseekHome = NativeHttp.CleanTrim(Environment.GetEnvironmentVariable("DEEPSEEK_HOME"))
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".deepseek");

        var secretsPath = Path.Combine(deepseekHome, "secrets", "secrets.json");
        if (File.Exists(secretsPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(secretsPath));
                var root = doc.RootElement;
                if (root.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Object)
                {
                    var v = NativeHttp.ReadString(entries, "deepseek");
                    if (!string.IsNullOrEmpty(v))
                    {
                        return v;
                    }
                }
                var top = NativeHttp.ReadString(root, "deepseek", "api_key");
                if (!string.IsNullOrEmpty(top))
                {
                    return top;
                }
            }
            catch
            {
            }
        }

        var tomlPath = Path.Combine(deepseekHome, "config.toml");
        if (File.Exists(tomlPath))
        {
            try
            {
                string section = "";
                string? topProvider = null;
                string? topKey = null;
                string? dsKey = null;
                foreach (var rawLine in File.ReadLines(tomlPath))
                {
                    var idx = rawLine.IndexOf('#');
                    var line = (idx >= 0 ? rawLine[..idx] : rawLine).Trim();
                    if (line.Length == 0)
                    {
                        continue;
                    }
                    if (line.StartsWith('[') && line.EndsWith(']'))
                    {
                        section = line[1..^1].Trim().ToLowerInvariant();
                        continue;
                    }
                    var eq = line.IndexOf('=');
                    if (eq <= 0)
                    {
                        continue;
                    }
                    var key = line[..eq].Trim();
                    var val = NativeHttp.CleanTrim(line[(eq + 1)..]);
                    if (val == null)
                    {
                        continue;
                    }
                    if (section == "providers.deepseek" && key == "api_key")
                    {
                        dsKey = val;
                    }
                    else if (section.Length == 0 && key == "api_key")
                    {
                        topKey = val;
                    }
                    else if (section.Length == 0 && key == "provider")
                    {
                        topProvider = val.ToLowerInvariant();
                    }
                }
                if (dsKey != null)
                {
                    return dsKey;
                }
                if (topProvider == null || topProvider == "deepseek")
                {
                    return topKey;
                }
            }
            catch
            {
            }
        }

        return null;
    }

    private static ProviderPayload ErrorPayload(string providerId, string message) => new()
    {
        Provider = providerId,
        Source = "api",
        Error = new ProviderErrorPayload { Code = 1, Message = message },
    };
}
