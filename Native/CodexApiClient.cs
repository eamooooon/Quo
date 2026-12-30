using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using CodexBar.Windows.Data;

namespace CodexBar.Windows.Native;

/// Native C# Codex OAuth usage fetcher: reads ~/.codex/auth.json, refreshes expired tokens via auth.openai.com,
/// and fetches wham/usage + wham/rate-limit-reset-credits directly over .NET HttpClient.
public sealed class CodexApiClient
{
    private const string DefaultChatGptBaseUrl = "https://chatgpt.com/backend-api";
    private const string RefreshEndpoint = "https://auth.openai.com/oauth/token";
    private const string RefreshClientId = "app_EMoamEEZ73f0CkXaXp7hrann";
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromDays(7);

    private static string? cachedCodexVersion;

    public sealed class CodexAuth
    {
        public string Path { get; set; } = "";
        public string AccessToken { get; set; } = "";
        public string RefreshToken { get; set; } = "";
        public string? IdToken { get; set; }
        public string? AccountId { get; set; }
        public DateTimeOffset? LastRefresh { get; set; }
    }

    /// Checks whether the official Codex desktop app is currently running.
    public static bool IsCodexDesktopRunning()
    {
        foreach (var proc in Process.GetProcessesByName("codex"))
        {
            try
            {
                var path = proc.MainModule?.FileName;
                if (!string.IsNullOrEmpty(path) && path.Contains("OpenAI.Codex", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            catch
            {
            }
            finally
            {
                proc.Dispose();
            }
        }
        return false;
    }

    /// Restarts the official Codex desktop app if it is currently running so the new `~/.codex/auth.json` takes effect immediately.
    public static async Task RestartCodexDesktopIfRunningAsync()
    {
        var targets = new List<Process>();
        string? fallbackExe = null;
        string? detectedPfn = null;
        foreach (var proc in Process.GetProcessesByName("codex"))
        {
            try
            {
                var path = proc.MainModule?.FileName;
                if (!string.IsNullOrEmpty(path) && path.Contains("OpenAI.Codex", StringComparison.OrdinalIgnoreCase))
                {
                    targets.Add(proc);
                    fallbackExe ??= path;
                    if (detectedPfn == null)
                    {
                        // Extract MSIX PackageFamilyName from ...\WindowsApps\OpenAI.Codex_26.x_x64__2p2nqsd0c76g0\...
                        var idx = path.IndexOf("OpenAI.Codex_", StringComparison.OrdinalIgnoreCase);
                        if (idx >= 0)
                        {
                            var rest = path[idx..];
                            var sep = rest.IndexOf(Path.DirectorySeparatorChar);
                            var pkgFull = sep > 0 ? rest[..sep] : rest;
                            var pubIdx = pkgFull.LastIndexOf("__", StringComparison.Ordinal);
                            if (pubIdx > 0)
                            {
                                detectedPfn = "OpenAI.Codex_" + pkgFull[(pubIdx + 2)..];
                            }
                        }
                    }
                    continue;
                }
            }
            catch
            {
            }
            proc.Dispose();
        }

        if (targets.Count == 0)
        {
            return;
        }

        foreach (var proc in targets)
        {
            try
            {
                proc.CloseMainWindow();
            }
            catch
            {
            }
        }

        await Task.Delay(900);

        foreach (var proc in targets)
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }
            finally
            {
                proc.Dispose();
            }
        }

        await Task.Delay(350);

        var pfn = detectedPfn ?? "OpenAI.Codex_2p2nqsd0c76g0";
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"shell:AppsFolder\\{pfn}!App")
            {
                UseShellExecute = true,
            });
        }
        catch
        {
            if (!string.IsNullOrEmpty(fallbackExe) && File.Exists(fallbackExe))
            {
                try
                {
                    Process.Start(new ProcessStartInfo(fallbackExe) { UseShellExecute = true });
                }
                catch
                {
                }
            }
        }
    }

    public static string? FormatPlanType(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }
        return raw.Trim().ToLowerInvariant() switch
        {
            "prolite" or "pro_lite" or "pro-lite" or "pro100" or "pro_100" or "pro-100" => "Pro 100",
            "pro" or "pro200" or "pro_200" or "pro-200" => "Pro 200",
            "pro500" or "pro_500" or "pro-500" or "promax" or "pro_max" or "pro-max" => "Pro 500",
            "plus" => "Plus",
            "team" => "Team",
            "enterprise" => "Enterprise",
            "free" => "Free",
            _ => raw.Trim(),
        };
    }

    public static CodexAuth? ReadDiskAuth() => LoadAuth();

    /// Atomically writes an account's OAuth tokens into `~/.codex/auth.json`, preserving unrelated keys (e.g. OPENAI_API_KEY).
    public static bool WriteDiskAuth(AccountStore.CodexAuthData auth, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(auth.AccessToken))
        {
            error = "Selected account has no Codex OAuth token.";
            return false;
        }
        try
        {
            var dir = ResolveCodexHome();
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "auth.json");
            JsonObject root;
            if (File.Exists(path))
            {
                root = JsonNode.Parse(File.ReadAllText(path))?.AsObject() ?? new JsonObject();
            }
            else
            {
                root = new JsonObject { ["auth_mode"] = "chatgpt" };
            }
            var tokens = root["tokens"] as JsonObject ?? new JsonObject();
            tokens["access_token"] = auth.AccessToken;
            tokens["refresh_token"] = auth.RefreshToken ?? "";
            if (!string.IsNullOrEmpty(auth.IdToken))
            {
                tokens["id_token"] = auth.IdToken;
            }
            else
            {
                tokens.Remove("id_token");
            }
            if (!string.IsNullOrEmpty(auth.AccountId))
            {
                tokens["account_id"] = auth.AccountId;
            }
            else
            {
                tokens.Remove("account_id");
            }
            root["tokens"] = tokens;
            root["last_refresh"] = (auth.LastRefresh ?? DateTimeOffset.UtcNow).ToUniversalTime().ToString("O");

            var tmp = path + ".tmp";
            File.WriteAllText(tmp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public async Task<ProviderPayload> FetchAsync(
        AccountStore.ProviderAccount? account = null,
        AccountStore? accountStore = null,
        CancellationToken ct = default)
    {
        var fromAccount = account?.CodexAuth != null;
        var auth = fromAccount
            ? new CodexAuth
            {
                Path = "",
                AccessToken = account!.CodexAuth!.AccessToken,
                RefreshToken = account.CodexAuth.RefreshToken,
                IdToken = account.CodexAuth.IdToken,
                AccountId = account.CodexAuth.AccountId ?? account.AccountId,
                LastRefresh = account.CodexAuth.LastRefresh,
            }
            : LoadAuth();
        if (auth == null || string.IsNullOrEmpty(auth.AccessToken))
        {
            return ErrorPayload("Codex OAuth credentials not found. Run `codex login` to sign in.");
        }

        if (ShouldRefresh(auth) && !string.IsNullOrEmpty(auth.RefreshToken))
        {
            try
            {
                auth = await RefreshAsync(auth, fromAccount ? account : null, fromAccount ? accountStore : null, ct);
            }
            catch
            {
                // Proceed with existing access token; if 401 occurs below we'll report it clearly.
            }
        }

        var baseUrl = ResolveChatGptBaseUrl();
        var usageUrl = baseUrl.Contains("/backend-api", StringComparison.OrdinalIgnoreCase)
            ? baseUrl + "/wham/usage"
            : baseUrl + "/api/codex/usage";

        HttpResponseMessage usageResp;
        try
        {
            usageResp = await SendAuthedGetAsync(usageUrl, auth, extraHeaders: null, ct);
            if (usageResp.StatusCode == HttpStatusCode.Unauthorized && !string.IsNullOrEmpty(auth.RefreshToken))
            {
                usageResp.Dispose();
                auth = await RefreshAsync(auth, fromAccount ? account : null, fromAccount ? accountStore : null, ct);
                usageResp = await SendAuthedGetAsync(usageUrl, auth, extraHeaders: null, ct);
            }
        }
        catch (Exception ex)
        {
            return ErrorPayload($"Codex network error: {NativeHttp.FormatException(ex)}");
        }

        using (usageResp)
        {
            var body = await usageResp.Content.ReadAsStringAsync(ct);
            if (usageResp.StatusCode == HttpStatusCode.Unauthorized)
            {
                return ErrorPayload("Codex OAuth token expired or invalid. Run `codex login` to re-authenticate.");
            }
            if (!usageResp.IsSuccessStatusCode)
            {
                return ErrorPayload($"Codex API error {(int)usageResp.StatusCode}");
            }

            var resetCreditsTask = FetchResetCreditsSafeAsync(baseUrl, auth, ct);
            var version = GetCodexVersionCached();

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            var planType = FormatPlanType(NativeHttp.ReadString(root, "plan_type"));
            var email = NativeHttp.ReadJwtString(auth.IdToken, "email")
                ?? NativeHttp.ReadJwtString(auth.AccessToken, "email");

            RateWindow? primary = null;
            RateWindow? secondary = null;
            if (root.TryGetProperty("rate_limit", out var rl) && rl.ValueKind == JsonValueKind.Object)
            {
                if (rl.TryGetProperty("primary_window", out var pw) && pw.ValueKind == JsonValueKind.Object)
                {
                    primary = ParseWindow(pw);
                }
                if (rl.TryGetProperty("secondary_window", out var sw) && sw.ValueKind == JsonValueKind.Object)
                {
                    secondary = ParseWindow(sw);
                }
            }
            // Plans like Prolite only expose a single 7-day weekly limit under primary_window:
            // normalize it into Secondary so labels, weekly alerts, and tray "Codex · Weekly" bars all match.
            if (primary != null && secondary == null && primary.WindowMinutes is >= 7200)
            {
                secondary = primary;
                primary = null;
            }

            CreditsSnapshot? credits = null;
            if (root.TryGetProperty("credits", out var cr) && cr.ValueKind == JsonValueKind.Object)
            {
                var balance = NativeHttp.ReadDouble(cr, "balance");
                var hasCredits = NativeHttp.ReadBool(cr, "has_credits") ?? false;
                if (balance.HasValue && (hasCredits || balance.Value > 0))
                {
                    credits = new CreditsSnapshot
                    {
                        Remaining = balance.Value,
                        UpdatedAt = DateTimeOffset.UtcNow,
                    };
                }
            }

            var resetCredits = await resetCreditsTask;

            var usage = new UsageSnapshot
            {
                Primary = primary,
                Secondary = secondary,
                CodexResetCredits = resetCredits,
                UpdatedAt = DateTimeOffset.UtcNow,
                AccountEmail = email,
                LoginMethod = planType,
                Identity = new ProviderIdentitySnapshot
                {
                    ProviderID = "codex",
                    AccountEmail = email,
                    LoginMethod = planType,
                },
            };

            return new ProviderPayload
            {
                Provider = "codex",
                Account = email,
                Version = version,
                Source = "oauth",
                Usage = usage,
                Credits = credits,
                RateWindowLabels = new RateWindowLabels
                {
                    Primary = "windows_quota_5h",
                    Secondary = "Weekly",
                },
            };
        }
    }

    private static RateWindow ParseWindow(JsonElement w)
    {
        var used = NativeHttp.ReadDouble(w, "used_percent") ?? 0;
        var resetEpoch = NativeHttp.ReadInt64(w, "reset_at");
        var windowSeconds = NativeHttp.ReadInt64(w, "limit_window_seconds");
        DateTimeOffset? resetsAt = resetEpoch is > 0 ? DateTimeOffset.FromUnixTimeSeconds(resetEpoch.Value) : null;
        return new RateWindow
        {
            UsedPercent = Math.Clamp(used, 0, 100),
            WindowMinutes = windowSeconds is > 0 ? (int)Math.Round(windowSeconds.Value / 60.0) : null,
            ResetsAt = resetsAt,
            ResetDescription = resetsAt.HasValue ? NativeHttp.FormatResetDescription(resetsAt.Value) : null,
        };
    }

    private static PacePayload? ComputePace(RateWindow? window)
    {
        if (window == null || !window.ResetsAt.HasValue || !window.WindowMinutes.HasValue || window.WindowMinutes.Value <= 0)
        {
            return null;
        }
        var durationSec = window.WindowMinutes.Value * 60.0;
        var remainingSec = (window.ResetsAt.Value - DateTimeOffset.UtcNow).TotalSeconds;
        if (remainingSec <= 0 || remainingSec >= durationSec)
        {
            return null;
        }
        var elapsedFraction = Math.Clamp((durationSec - remainingSec) / durationSec, 0.0, 1.0);
        if (elapsedFraction < 0.01)
        {
            return null;
        }
        var expectedUsed = elapsedFraction * 100.0;
        var delta = window.UsedPercent - expectedUsed;
        var ratePerSec = window.UsedPercent / (durationSec - remainingSec);
        double? etaSec = ratePerSec > 0 ? Math.Max(0, (100.0 - window.UsedPercent) / ratePerSec) : null;
        var willLast = !etaSec.HasValue || etaSec.Value >= remainingSec;
        var stage = delta switch
        {
            <= -15 => "farBehind",
            <= -5 => "behind",
            < 5 => "onTrack",
            < 15 => "ahead",
            _ => "farAhead",
        };
        return new PacePayload
        {
            Stage = stage,
            DeltaPercent = delta,
            ExpectedUsedPercent = expectedUsed,
            WillLastToReset = willLast,
            EtaSeconds = etaSec,
        };
    }

    private static async Task<CodexResetCreditsSnapshot?> FetchResetCreditsSafeAsync(
        string baseUrl, CodexAuth auth, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            var headers = new Dictionary<string, string>
            {
                ["OpenAI-Beta"] = "codex-1",
                ["originator"] = "Codex Desktop",
            };
            using var resp = await SendAuthedGetAsync(baseUrl + "/wham/rate-limit-reset-credits", auth, headers, cts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }
            var json = await resp.Content.ReadAsStringAsync(cts.Token);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var available = (int)(NativeHttp.ReadInt64(root, "available_count") ?? 0);
            var list = new List<CodexResetCredit>();
            if (root.TryGetProperty("credits", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    DateTimeOffset? exp = null;
                    var expStr = NativeHttp.ReadString(item, "expires_at");
                    if (!string.IsNullOrEmpty(expStr) && DateTimeOffset.TryParse(expStr, out var parsed))
                    {
                        exp = parsed;
                    }
                    DateTimeOffset? redeemed = null;
                    var redStr = NativeHttp.ReadString(item, "redeemed_at");
                    if (!string.IsNullOrEmpty(redStr) && DateTimeOffset.TryParse(redStr, out var parsedRed))
                    {
                        redeemed = parsedRed;
                    }
                    list.Add(new CodexResetCredit
                    {
                        Id = NativeHttp.ReadString(item, "id") ?? "",
                        Status = NativeHttp.ReadString(item, "status"),
                        Title = NativeHttp.ReadString(item, "title"),
                        ExpiresAt = exp,
                        RedeemedAt = redeemed,
                    });
                }
            }
            return new CodexResetCreditsSnapshot
            {
                AvailableCount = available,
                Credits = list,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
        }
        catch
        {
            return null;
        }
    }

    private static async Task<HttpResponseMessage> SendAuthedGetAsync(
        string url, CodexAuth auth, Dictionary<string, string>? extraHeaders, CancellationToken ct)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.UserAgent.ParseAdd("CodexBar");
        if (!string.IsNullOrEmpty(auth.AccountId))
        {
            req.Headers.TryAddWithoutValidation("ChatGPT-Account-Id", auth.AccountId);
        }
        if (extraHeaders != null)
        {
            foreach (var (k, v) in extraHeaders)
            {
                req.Headers.TryAddWithoutValidation(k, v);
            }
        }
        return await NativeHttp.Shared.SendAsync(req, ct);
    }

    private static bool ShouldRefresh(CodexAuth auth)
    {
        if (auth.LastRefresh.HasValue && DateTimeOffset.UtcNow - auth.LastRefresh.Value > RefreshInterval)
        {
            return true;
        }
        using var doc = NativeHttp.DecodeJwtPayload(auth.AccessToken);
        var exp = doc != null ? NativeHttp.ReadInt64(doc.RootElement, "exp") : null;
        if (exp.HasValue)
        {
            var expiresAt = DateTimeOffset.FromUnixTimeSeconds(exp.Value);
            return expiresAt <= DateTimeOffset.UtcNow.AddMinutes(2);
        }
        return false;
    }

    private static async Task<CodexAuth> RefreshAsync(
        CodexAuth auth,
        AccountStore.ProviderAccount? account,
        AccountStore? accountStore,
        CancellationToken ct)
    {
        var payload = new Dictionary<string, string>
        {
            ["client_id"] = RefreshClientId,
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = auth.RefreshToken,
            ["scope"] = "openid profile email",
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, RefreshEndpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };
        using var resp = await NativeHttp.Shared.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Token refresh failed (HTTP {(int)resp.StatusCode})");
        }
        var body = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var updated = new CodexAuth
        {
            Path = auth.Path,
            AccessToken = NativeHttp.ReadString(root, "access_token") ?? auth.AccessToken,
            RefreshToken = NativeHttp.ReadString(root, "refresh_token") ?? auth.RefreshToken,
            IdToken = NativeHttp.ReadString(root, "id_token") ?? auth.IdToken,
            AccountId = auth.AccountId,
            LastRefresh = DateTimeOffset.UtcNow,
        };
        if (account != null && accountStore != null)
        {
            // Persist refreshed tokens to AccountStore only — never overwrite ~/.codex/auth.json.
            accountStore.UpdateAccountCredentials(account.Id, target =>
            {
                target.CodexAuth = new AccountStore.CodexAuthData
                {
                    AccessToken = updated.AccessToken,
                    RefreshToken = updated.RefreshToken,
                    IdToken = updated.IdToken,
                    AccountId = updated.AccountId,
                    LastRefresh = updated.LastRefresh,
                };
            });
        }
        else
        {
            SaveAuthTokens(updated);
        }
        return updated;
    }

    private static CodexAuth? LoadAuth()
    {
        var path = Path.Combine(ResolveCodexHome(), "auth.json");
        if (!File.Exists(path))
        {
            return null;
        }
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (!root.TryGetProperty("tokens", out var tokens) || tokens.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            var access = NativeHttp.ReadString(tokens, "access_token");
            if (string.IsNullOrEmpty(access))
            {
                return null;
            }
            DateTimeOffset? lastRefresh = null;
            var lr = NativeHttp.ReadString(root, "last_refresh");
            if (!string.IsNullOrEmpty(lr) && DateTimeOffset.TryParse(lr, out var parsed))
            {
                lastRefresh = parsed;
            }
            return new CodexAuth
            {
                Path = path,
                AccessToken = access,
                RefreshToken = NativeHttp.ReadString(tokens, "refresh_token") ?? "",
                IdToken = NativeHttp.ReadString(tokens, "id_token"),
                AccountId = NativeHttp.ReadString(tokens, "account_id"),
                LastRefresh = lastRefresh,
            };
        }
        catch
        {
            return null;
        }
    }

    private static void SaveAuthTokens(CodexAuth auth)
    {
        try
        {
            if (!File.Exists(auth.Path))
            {
                return;
            }
            var root = JsonNode.Parse(File.ReadAllText(auth.Path))?.AsObject();
            if (root == null)
            {
                return;
            }
            var tokens = root["tokens"] as JsonObject ?? new JsonObject();
            tokens["access_token"] = auth.AccessToken;
            tokens["refresh_token"] = auth.RefreshToken;
            if (!string.IsNullOrEmpty(auth.IdToken))
            {
                tokens["id_token"] = auth.IdToken;
            }
            root["tokens"] = tokens;
            root["last_refresh"] = DateTimeOffset.UtcNow.ToString("O");
            var tmp = auth.Path + ".tmp";
            File.WriteAllText(tmp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, auth.Path, overwrite: true);
        }
        catch
        {
            // Non-fatal if auth.json is locked by codex CLI.
        }
    }

    private static string ResolveCodexHome()
    {
        var env = Environment.GetEnvironmentVariable("CODEX_HOME")?.Trim();
        if (!string.IsNullOrEmpty(env))
        {
            return env;
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
    }

    private static string ResolveChatGptBaseUrl()
    {
        var configPath = Path.Combine(ResolveCodexHome(), "config.toml");
        var raw = DefaultChatGptBaseUrl;
        if (File.Exists(configPath))
        {
            try
            {
                foreach (var rawLine in File.ReadLines(configPath))
                {
                    var idx = rawLine.IndexOf('#');
                    var line = (idx >= 0 ? rawLine[..idx] : rawLine).Trim();
                    var eq = line.IndexOf('=');
                    if (eq <= 0)
                    {
                        continue;
                    }
                    var key = line[..eq].Trim();
                    if (!string.Equals(key, "chatgpt_base_url", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    var val = NativeHttp.CleanTrim(line[(eq + 1)..]);
                    if (!string.IsNullOrEmpty(val))
                    {
                        raw = val;
                        break;
                    }
                }
            }
            catch
            {
            }
        }
        raw = raw.TrimEnd('/');
        if ((raw.StartsWith("https://chatgpt.com", StringComparison.OrdinalIgnoreCase)
            || raw.StartsWith("https://chat.openai.com", StringComparison.OrdinalIgnoreCase))
            && !raw.Contains("/backend-api", StringComparison.OrdinalIgnoreCase))
        {
            raw += "/backend-api";
        }
        return raw;
    }

    private static string? GetCodexVersionCached()
    {
        if (cachedCodexVersion != null)
        {
            return cachedCodexVersion.Length == 0 ? null : cachedCodexVersion;
        }
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "codex",
                Arguments = "--version",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (p != null && p.WaitForExit(1500))
            {
                var line = p.StandardOutput.ReadToEnd().Trim();
                var m = System.Text.RegularExpressions.Regex.Match(line, @"\d+\.\d+\.\d+");
                cachedCodexVersion = m.Success ? m.Value : "";
                return cachedCodexVersion.Length == 0 ? null : cachedCodexVersion;
            }
        }
        catch
        {
        }
        cachedCodexVersion = "";
        return null;
    }

    private static ProviderPayload ErrorPayload(string message) => new()
    {
        Provider = "codex",
        Source = "oauth",
        Error = new ProviderErrorPayload { Code = 1, Message = message },
    };
}
