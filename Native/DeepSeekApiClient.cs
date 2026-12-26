using System;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CodexBar.Windows.Data;

namespace CodexBar.Windows.Native;

/// Native C# DeepSeek balance fetcher: resolves API key from config.json, environment variables, or ~/.deepseek
/// and calls https://api.deepseek.com/user/balance directly.
public sealed class DeepSeekApiClient
{
    private const string BalanceUrl = "https://api.deepseek.com/user/balance";
    private readonly NativeConfigStore configStore;

    public DeepSeekApiClient(NativeConfigStore configStore)
    {
        this.configStore = configStore;
    }

    public async Task<ProviderPayload> FetchAsync(AccountStore.ProviderAccount? account = null, CancellationToken ct = default)
    {
        var apiKey = !string.IsNullOrWhiteSpace(account?.ApiKey) ? account!.ApiKey!.Trim() : ResolveApiKey();
        if (string.IsNullOrEmpty(apiKey))
        {
            return ErrorPayload("Missing DeepSeek API key.");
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
                return ErrorPayload($"DeepSeek API error: HTTP {(int)resp.StatusCode}");
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var isAvailable = NativeHttp.ReadBool(root, "is_available") ?? true;

            string currency = "USD";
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
                    currency = NativeHttp.ReadString(s, "currency") ?? "USD";
                    totalBalance = NativeHttp.ReadDouble(s, "total_balance") ?? 0;
                    grantedBalance = NativeHttp.ReadDouble(s, "granted_balance") ?? 0;
                    toppedUpBalance = NativeHttp.ReadDouble(s, "topped_up_balance") ?? 0;
                }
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
                Provider = "deepseek",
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
                    Identity = new ProviderIdentitySnapshot { ProviderID = "deepseek" },
                },
            };
        }
        catch (Exception ex)
        {
            return ErrorPayload($"DeepSeek network error: {ex.Message}");
        }
    }

    private string? ResolveApiKey()
    {
        var fromConfig = this.configStore.GetApiKey("deepseek");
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

    private static ProviderPayload ErrorPayload(string message) => new()
    {
        Provider = "deepseek",
        Source = "api",
        Error = new ProviderErrorPayload { Code = 1, Message = message },
    };
}
