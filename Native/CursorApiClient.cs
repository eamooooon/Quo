using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CodexBar.Windows.Data;
using Microsoft.Data.Sqlite;

namespace CodexBar.Windows.Native;

/// Native C# Cursor usage & daily incremental cost client.
/// Reads session cookie from config.json or decrypts Cursor Desktop's Windows SafeStorage (DPAPI + AES-256-GCM)
/// JWT directly from %APPDATA%\Cursor\User\globalStorage\state.vscdb.
public sealed class CursorApiClient
{
    private const string BaseUrl = "https://cursor.com";
    private const string UsageSummaryUrl = BaseUrl + "/api/usage-summary";
    private const string AuthMeUrl = BaseUrl + "/api/auth/me";
    private const string FilteredUsageEventsUrl = BaseUrl + "/api/dashboard/get-filtered-usage-events";

    private readonly NativeConfigStore configStore;

    public CursorApiClient(NativeConfigStore configStore)
    {
        this.configStore = configStore;
    }

    public async Task<ProviderPayload> FetchStatusAsync(AccountStore.ProviderAccount? account = null, CancellationToken ct = default)
    {
        string? cookieHeader;
        string? fallbackEmail = null;
        try
        {
            (cookieHeader, fallbackEmail) = ResolveCookieHeader(account);
        }
        catch (Exception ex)
        {
            return ErrorPayload(ex.Message);
        }

        if (string.IsNullOrEmpty(cookieHeader))
        {
            return ErrorPayload("No Cursor session found. Sign in to Cursor or configure a cookie in Settings.");
        }

        try
        {
            var summaryTask = GetJsonAsync(UsageSummaryUrl, cookieHeader, ct);
            var meTask = GetJsonSafeAsync(AuthMeUrl, cookieHeader, ct);
            await Task.WhenAll(new Task[] { summaryTask, meTask });

            using var summaryDoc = await summaryTask;
            using var meDoc = await meTask;

            var root = summaryDoc.RootElement;
            var membership = NativeHttp.ReadString(root, "membershipType");
            var cycleEndStr = NativeHttp.ReadString(root, "billingCycleEnd");
            DateTimeOffset? cycleEnd = !string.IsNullOrEmpty(cycleEndStr) && DateTimeOffset.TryParse(cycleEndStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedEnd)
                ? parsedEnd
                : null;

            double planUsedCents = 0;
            double planLimitCents = 0;
            double? totalPercentUsed = null;
            double? autoPercent = null;
            double? apiPercent = null;
            double onDemandUsedCents = 0;
            double? onDemandLimitCents = null;

            if (root.TryGetProperty("individualUsage", out var ind) && ind.ValueKind == JsonValueKind.Object)
            {
                if (ind.TryGetProperty("plan", out var plan) && plan.ValueKind == JsonValueKind.Object)
                {
                    planUsedCents = NativeHttp.ReadDouble(plan, "used") ?? 0;
                    planLimitCents = NativeHttp.ReadDouble(plan, "limit") ?? 0;
                    totalPercentUsed = NativeHttp.ReadDouble(plan, "totalPercentUsed");
                    autoPercent = NativeHttp.ReadDouble(plan, "autoPercentUsed");
                    apiPercent = NativeHttp.ReadDouble(plan, "apiPercentUsed");
                }
                if (planLimitCents <= 0 && ind.TryGetProperty("overall", out var overall) && overall.ValueKind == JsonValueKind.Object)
                {
                    planUsedCents = NativeHttp.ReadDouble(overall, "used") ?? planUsedCents;
                    planLimitCents = NativeHttp.ReadDouble(overall, "limit") ?? planLimitCents;
                }
                if (ind.TryGetProperty("onDemand", out var od) && od.ValueKind == JsonValueKind.Object)
                {
                    onDemandUsedCents = NativeHttp.ReadDouble(od, "used") ?? 0;
                    onDemandLimitCents = NativeHttp.ReadDouble(od, "limit");
                }
            }

            double planPercent = totalPercentUsed.HasValue
                ? Math.Clamp(totalPercentUsed.Value, 0, 100)
                : (autoPercent.HasValue && apiPercent.HasValue
                    ? Math.Clamp((autoPercent.Value + apiPercent.Value) / 2.0, 0, 100)
                    : (planLimitCents > 0 ? Math.Clamp(planUsedCents / planLimitCents * 100.0, 0, 100) : 0));

            string? email = meDoc != null ? NativeHttp.ReadString(meDoc.RootElement, "email") : null;
            email ??= fallbackEmail;

            var primary = new RateWindow
            {
                UsedPercent = planPercent,
                ResetsAt = cycleEnd,
                ResetDescription = cycleEnd.HasValue ? NativeHttp.FormatResetDescription(cycleEnd.Value) : null,
            };

            RateWindow? secondary = null;
            if (onDemandLimitCents is > 0)
            {
                secondary = new RateWindow
                {
                    UsedPercent = Math.Clamp(onDemandUsedCents / onDemandLimitCents.Value * 100.0, 0, 100),
                    ResetsAt = cycleEnd,
                    ResetDescription = cycleEnd.HasValue ? NativeHttp.FormatResetDescription(cycleEnd.Value) : null,
                };
            }

            ProviderCostSnapshot? providerCost = null;
            if (onDemandUsedCents > 0 || onDemandLimitCents is > 0)
            {
                providerCost = new ProviderCostSnapshot
                {
                    Used = onDemandUsedCents / 100.0,
                    Limit = (onDemandLimitCents ?? 0) / 100.0,
                    CurrencyCode = "USD",
                    Period = "Monthly",
                    ResetsAt = cycleEnd,
                };
            }

            return new ProviderPayload
            {
                Provider = "cursor",
                Account = email,
                Source = "web",
                RateWindowLabels = new RateWindowLabels
                {
                    Primary = "Plan",
                    Secondary = "On-Demand",
                },
                Usage = new UsageSnapshot
                {
                    Primary = primary,
                    Secondary = secondary,
                    ProviderCost = providerCost,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    AccountEmail = email,
                    LoginMethod = membership,
                    Identity = new ProviderIdentitySnapshot
                    {
                        ProviderID = "cursor",
                        AccountEmail = email,
                        LoginMethod = membership,
                    },
                },
            };
        }
        catch (Exception ex)
        {
            return ErrorPayload($"Cursor error: {ex.Message}");
        }
    }

    // ── Daily incremental cost cache ────────────────────────────────────────

    private sealed class DailyCostCacheFile
    {
        public int Version { get; set; } = 1;
        public Dictionary<string, CostDailyEntry> Days { get; set; } = new();
    }

    private static string CostCachePath => Path.Combine(AppSettings.Directory, "cache", "cursor-daily-cost-cache.json");

    public async Task<CostPayload> FetchCostAsync(AccountStore.ProviderAccount? account = null, CancellationToken ct = default)
    {
        string? cookieHeader;
        try
        {
            (cookieHeader, _) = ResolveCookieHeader(account);
        }
        catch (Exception ex)
        {
            return CostErrorPayload(ex.Message);
        }

        if (string.IsNullOrEmpty(cookieHeader))
        {
            return CostErrorPayload("No Cursor session found.");
        }

        var nowLocal = DateTime.Now;
        var today = nowLocal.Date;
        var windowStart = today.AddDays(-29);
        var todayKey = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var startKey = windowStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var cache = LoadCostCache();
        var missingPastDays = new List<DateTime>();
        for (var d = windowStart; d < today; d = d.AddDays(1))
        {
            var key = d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (!cache.Days.ContainsKey(key))
            {
                missingPastDays.Add(d);
            }
        }

        try
        {
            // Fetch contiguous range covering missing past days (if any) + always refresh today.
            var fetchStart = missingPastDays.Count > 0 ? missingPastDays[0] : today;
            var fetchEnd = today.AddDays(1);

            var events = await FetchEventsRangeAsync(cookieHeader, fetchStart, fetchEnd, ct);
            var byDay = AggregateEventsByDay(events);

            // Populate all fetched past days (including zero-usage days so we never refetch empty history).
            for (var d = fetchStart; d <= today; d = d.AddDays(1))
            {
                var key = d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                if (byDay.TryGetValue(key, out var entry))
                {
                    cache.Days[key] = entry;
                }
                else if (d < today)
                {
                    cache.Days[key] = new CostDailyEntry
                    {
                        Date = key,
                        InputTokens = 0,
                        OutputTokens = 0,
                        CacheReadTokens = 0,
                        CacheCreationTokens = 0,
                        TotalTokens = 0,
                        TotalCost = 0,
                    };
                }
            }

            // Prune entries older than 180 days.
            var cutoff = today.AddDays(-180).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            foreach (var k in cache.Days.Keys.Where(k => string.CompareOrdinal(k, cutoff) < 0).ToList())
            {
                cache.Days.Remove(k);
            }
            SaveCostCache(cache);
        }
        catch (Exception ex)
        {
            if (cache.Days.Count == 0)
            {
                return CostErrorPayload($"Cursor cost fetch failed: {ex.Message}");
            }
        }

        var dailyList = cache.Days.Values
            .Where(d => string.CompareOrdinal(d.Date, startKey) >= 0 && (d.TotalTokens ?? 0) > 0)
            .OrderBy(d => d.Date, StringComparer.Ordinal)
            .ToList();

        long last30Tokens = 0;
        double last30Cost = 0;
        bool hasCost = false;
        foreach (var d in dailyList)
        {
            last30Tokens += d.TotalTokens ?? 0;
            if (d.TotalCost.HasValue)
            {
                last30Cost += d.TotalCost.Value;
                hasCost = true;
            }
        }

        var todayEntry = dailyList.FirstOrDefault(d => d.Date == todayKey);
        return new CostPayload
        {
            Provider = "cursor",
            Source = "native-web",
            UpdatedAt = DateTimeOffset.Now,
            CurrencyCode = "USD",
            SessionTokens = todayEntry?.TotalTokens ?? 0,
            SessionCostUSD = todayEntry?.TotalCost ?? 0,
            HistoryDays = 30,
            Last30DaysTokens = last30Tokens,
            Last30DaysCostUSD = hasCost ? last30Cost : null,
            Daily = dailyList,
        };
    }

    private sealed record UsageEvent(long TimestampMs, string Model, long Input, long Output, long CacheRead, long CacheWrite, double? TotalCents);

    private static async Task<List<UsageEvent>> FetchEventsRangeAsync(
        string cookieHeader, DateTime startLocal, DateTime endLocal, CancellationToken ct)
    {
        var results = new List<UsageEvent>();
        var startMs = new DateTimeOffset(startLocal).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        var endMs = new DateTimeOffset(endLocal).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);

        const int pageSize = 1000;
        for (int page = 1; page <= 100; page++)
        {
            var payload = new { page, pageSize, startDate = startMs, endDate = endMs };
            using var req = new HttpRequestMessage(HttpMethod.Post, FilteredUsageEventsUrl)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
            };
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            req.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
            req.Headers.TryAddWithoutValidation("Origin", BaseUrl);

            using var resp = await NativeHttp.Shared.SendAsync(req, ct);
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
            {
                throw new InvalidOperationException("Cursor session expired. Sign in to Cursor again.");
            }
            if (!resp.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"HTTP {(int)resp.StatusCode}");
            }

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("usageEventsDisplay", out var arr) || arr.ValueKind != JsonValueKind.Array)
            {
                break;
            }
            int count = 0;
            foreach (var item in arr.EnumerateArray())
            {
                count++;
                var ts = NativeHttp.ReadInt64(item, "timestamp");
                if (ts is null or <= 0)
                {
                    continue;
                }
                if (!item.TryGetProperty("tokenUsage", out var tu) || tu.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                var inp = NativeHttp.ReadInt64(tu, "inputTokens") ?? 0;
                var outp = NativeHttp.ReadInt64(tu, "outputTokens") ?? 0;
                var cr = NativeHttp.ReadInt64(tu, "cacheReadTokens") ?? 0;
                var cw = NativeHttp.ReadInt64(tu, "cacheWriteTokens") ?? 0;
                if (inp + outp + cr + cw <= 0)
                {
                    continue;
                }
                var cents = NativeHttp.ReadDouble(tu, "totalCents");
                var model = NativeHttp.ReadString(item, "model") ?? "unknown";
                results.Add(new UsageEvent(ts.Value, model, inp, outp, cr, cw, cents));
            }
            if (count < pageSize)
            {
                break;
            }
        }
        return results;
    }

    private static Dictionary<string, CostDailyEntry> AggregateEventsByDay(List<UsageEvent> events)
    {
        var dayModels = new Dictionary<string, Dictionary<string, (long In, long Out, long Cr, long Cw, double Cost, bool HasCost)>>(StringComparer.Ordinal);
        foreach (var e in events)
        {
            var day = DateTimeOffset.FromUnixTimeMilliseconds(e.TimestampMs).LocalDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (!dayModels.TryGetValue(day, out var models))
            {
                dayModels[day] = models = new(StringComparer.Ordinal);
            }
            models.TryGetValue(e.Model, out var acc);
            acc.In += e.Input;
            acc.Out += e.Output;
            acc.Cr += e.CacheRead;
            acc.Cw += e.CacheWrite;
            if (e.TotalCents is >= 0)
            {
                acc.Cost += e.TotalCents.Value / 100.0;
                acc.HasCost = true;
            }
            models[e.Model] = acc;
        }

        var result = new Dictionary<string, CostDailyEntry>(StringComparer.Ordinal);
        foreach (var (day, models) in dayModels)
        {
            long inp = 0, outp = 0, cr = 0, cw = 0;
            double cost = 0;
            bool hasCost = false;
            var breakdowns = new List<CostModelBreakdown>();
            foreach (var (model, acc) in models)
            {
                inp += acc.In;
                outp += acc.Out;
                cr += acc.Cr;
                cw += acc.Cw;
                if (acc.HasCost)
                {
                    cost += acc.Cost;
                    hasCost = true;
                }
                breakdowns.Add(new CostModelBreakdown
                {
                    ModelName = model,
                    TotalTokens = acc.In + acc.Out + acc.Cr + acc.Cw,
                    Cost = acc.HasCost ? acc.Cost : null,
                });
            }
            breakdowns.Sort((a, b) => (b.TotalTokens ?? 0).CompareTo(a.TotalTokens ?? 0));
            result[day] = new CostDailyEntry
            {
                Date = day,
                InputTokens = inp,
                OutputTokens = outp,
                CacheReadTokens = cr,
                CacheCreationTokens = cw,
                TotalTokens = inp + outp + cr + cw,
                TotalCost = hasCost ? cost : null,
                ModelsUsed = models.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList(),
                ModelBreakdowns = breakdowns,
            };
        }
        return result;
    }

    private static DailyCostCacheFile LoadCostCache()
    {
        try
        {
            if (File.Exists(CostCachePath))
            {
                return JsonSerializer.Deserialize<DailyCostCacheFile>(File.ReadAllText(CostCachePath), NativeHttp.JsonOptions)
                    ?? new DailyCostCacheFile();
            }
        }
        catch
        {
        }
        return new DailyCostCacheFile();
    }

    private static void SaveCostCache(DailyCostCacheFile cache)
    {
        try
        {
            var dir = Path.GetDirectoryName(CostCachePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            var tmp = CostCachePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(cache));
            File.Move(tmp, CostCachePath, overwrite: true);
        }
        catch
        {
        }
    }

    // ── Auth & Windows SafeStorage (DPAPI + AES-256-GCM) ────────────────────

    private (string? CookieHeader, string? Email) ResolveCookieHeader(AccountStore.ProviderAccount? account = null)
    {
        if (!string.IsNullOrWhiteSpace(account?.CookieHeader))
        {
            return (account!.CookieHeader!.Trim(), account.Email);
        }
        var manual = this.configStore.GetCookieHeader("cursor");
        if (!string.IsNullOrEmpty(manual))
        {
            return (manual, null);
        }

        var dbPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Cursor", "User", "globalStorage", "state.vscdb");
        if (!File.Exists(dbPath))
        {
            return (null, null);
        }

        var rawToken = ReadSqliteKey(dbPath, "cursorAuth/accessToken");
        if (string.IsNullOrWhiteSpace(rawToken))
        {
            return (null, null);
        }

        var jwt = DecodeSafeStorageIfNeeded(rawToken.Trim(), dbPath);
        var sub = NativeHttp.ReadJwtString(jwt, "sub");
        var email = NativeHttp.ReadJwtString(jwt, "email");
        if (string.IsNullOrEmpty(sub))
        {
            return (null, email);
        }
        var userId = sub.Split('|', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        if (string.IsNullOrEmpty(userId))
        {
            return (null, email);
        }
        return ($"WorkosCursorSessionToken={userId}%3A%3A{jwt}", email);
    }

    private static string? ReadSqliteKey(string dbPath, string key)
    {
        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
        };
        using var conn = new SqliteConnection(csb.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM ItemTable WHERE key = $k LIMIT 1;";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    private static string DecodeSafeStorageIfNeeded(string stored, string dbPath)
    {
        const string family = "cursor-safe-storage:";
        const string prefix = "cursor-safe-storage:v1:";
        if (!stored.StartsWith(family, StringComparison.Ordinal))
        {
            return stored;
        }
        if (!stored.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Cursor login uses an unsupported encryption version.");
        }

        var encrypted = Convert.FromBase64String(stored[prefix.Length..]);
        if (encrypted.Length <= 3 + 12 + 16 || encrypted[0] != (byte)'v' || encrypted[1] != (byte)'1' || encrypted[2] != (byte)'0')
        {
            throw new InvalidOperationException("Cursor encrypted login could not be read.");
        }

        var localStatePath = Path.Combine(
            Directory.GetParent(Directory.GetParent(Directory.GetParent(dbPath)!.FullName)!.FullName)!.FullName,
            "Local State");
        using var lsDoc = JsonDocument.Parse(File.ReadAllText(localStatePath));
        var encKeyB64 = lsDoc.RootElement.GetProperty("os_crypt").GetProperty("encrypted_key").GetString()!;
        var wrapped = Convert.FromBase64String(encKeyB64);
        if (wrapped.Length <= 5 || Encoding.ASCII.GetString(wrapped, 0, 5) != "DPAPI")
        {
            throw new InvalidOperationException("Cursor Local State key is invalid.");
        }

        var key = DpapiUnprotect(wrapped[5..]);
        var nonce = encrypted.AsSpan(3, 12);
        var cipherLen = encrypted.Length - 3 - 12 - 16;
        var ciphertext = encrypted.AsSpan(15, cipherLen);
        var tag = encrypted.AsSpan(encrypted.Length - 16, 16);
        var plaintext = new byte[cipherLen];

        using (var aes = new AesGcm(key, 16))
        {
            aes.Decrypt(nonce, ciphertext, tag, plaintext);
        }
        return Encoding.UTF8.GetString(plaintext);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private static byte[] DpapiUnprotect(byte[] protectedBytes)
    {
        var input = new DATA_BLOB
        {
            cbData = protectedBytes.Length,
            pbData = Marshal.AllocHGlobal(protectedBytes.Length),
        };
        try
        {
            Marshal.Copy(protectedBytes, 0, input.pbData, protectedBytes.Length);
            const int CRYPTPROTECT_UI_FORBIDDEN = 0x1;
            if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out var output)
                || output.pbData == IntPtr.Zero)
            {
                throw new InvalidOperationException("DPAPI decryption failed for Cursor profile key.");
            }
            try
            {
                var result = new byte[output.cbData];
                Marshal.Copy(output.pbData, result, 0, output.cbData);
                return result;
            }
            finally
            {
                LocalFree(output.pbData);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(input.pbData);
        }
    }

    private static async Task<JsonDocument> GetJsonAsync(string url, string cookieHeader, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        req.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
        using var resp = await NativeHttp.Shared.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (resp.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new InvalidOperationException("Cursor session expired. Sign in to Cursor again.");
        }
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"HTTP {(int)resp.StatusCode}");
        }
        return JsonDocument.Parse(text);
    }

    private static async Task<JsonDocument?> GetJsonSafeAsync(string url, string cookieHeader, CancellationToken ct)
    {
        try
        {
            return await GetJsonAsync(url, cookieHeader, ct);
        }
        catch
        {
            return null;
        }
    }

    private static ProviderPayload ErrorPayload(string message) => new()
    {
        Provider = "cursor",
        Source = "web",
        Error = new ProviderErrorPayload { Code = 1, Message = message },
    };

    private static CostPayload CostErrorPayload(string message) => new()
    {
        Provider = "cursor",
        Source = "native-web",
        Error = new ProviderErrorPayload { Code = 1, Message = message },
    };
}
