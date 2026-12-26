using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CodexBar.Windows.Data;

namespace CodexBar.Windows.Native;

/// Native C# OAuth / local-credential clients for Claude Code, Gemini CLI, and GitHub Copilot.
public sealed class OAuthProvidersClient
{
    private readonly NativeConfigStore configStore;

    public OAuthProvidersClient(NativeConfigStore configStore)
    {
        this.configStore = configStore;
    }

    // ── Claude Code OAuth (~/.claude/.credentials.json) ─────────────────────

    public async Task<ProviderPayload> FetchClaudeAsync(CancellationToken ct = default)
    {
        var token = LoadClaudeAccessToken();
        if (string.IsNullOrEmpty(token))
        {
            return Err("claude", "oauth", "Claude OAuth credentials not found. Run `claude login` to sign in.");
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.anthropic.com/api/oauth/usage");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            req.Headers.TryAddWithoutValidation("anthropic-beta", "oauth-2025-04-20");
            req.Headers.TryAddWithoutValidation("User-Agent", "claude-code/2.1.0");

            using var resp = await NativeHttp.Shared.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
            {
                return Err("claude", "oauth", "Claude OAuth token expired. Run `claude` to re-authenticate.");
            }
            if (resp.StatusCode == HttpStatusCode.TooManyRequests)
            {
                return Err("claude", "oauth", "Claude OAuth usage endpoint is rate limited. Try refreshing later.");
            }
            if (!resp.IsSuccessStatusCode)
            {
                return Err("claude", "oauth", $"Claude API error: HTTP {(int)resp.StatusCode}");
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            RateWindow? ParseClaudeWindow(string prop, int? minutes)
            {
                if (!root.TryGetProperty(prop, out var obj) || obj.ValueKind != JsonValueKind.Object)
                {
                    return null;
                }
                var util = NativeHttp.ReadDouble(obj, "utilization");
                if (!util.HasValue)
                {
                    return null;
                }
                DateTimeOffset? resetAt = null;
                var resetStr = NativeHttp.ReadString(obj, "resets_at");
                if (!string.IsNullOrEmpty(resetStr) && DateTimeOffset.TryParse(resetStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
                {
                    resetAt = parsed;
                }
                return new RateWindow
                {
                    UsedPercent = Math.Clamp(util.Value, 0, 100),
                    WindowMinutes = minutes,
                    ResetsAt = resetAt,
                    ResetDescription = resetAt.HasValue ? NativeHttp.FormatResetDescription(resetAt.Value) : null,
                };
            }

            var primary = ParseClaudeWindow("five_hour", 300);
            var secondary = ParseClaudeWindow("seven_day", 10080);
            var tertiary = ParseClaudeWindow("seven_day_sonnet", 10080) ?? ParseClaudeWindow("seven_day_opus", 10080);

            return new ProviderPayload
            {
                Provider = "claude",
                Source = "oauth",
                RateWindowLabels = new RateWindowLabels { Primary = "Session", Secondary = "Weekly", Tertiary = "Sonnet" },
                Usage = new UsageSnapshot
                {
                    Primary = primary,
                    Secondary = secondary,
                    Tertiary = tertiary,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    Identity = new ProviderIdentitySnapshot { ProviderID = "claude" },
                },
            };
        }
        catch (Exception ex)
        {
            return Err("claude", "oauth", $"Claude error: {NativeHttp.FormatException(ex)}");
        }
    }

    private static string? LoadClaudeAccessToken()
    {
        var env = NativeHttp.CleanTrim(Environment.GetEnvironmentVariable("CLAUDE_CODE_OAUTH_TOKEN"));
        if (!string.IsNullOrEmpty(env))
        {
            return env;
        }
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] paths =
        {
            Path.Combine(home, ".claude", ".credentials.json"),
            Path.Combine(home, ".claude", "credentials.json"),
        };
        foreach (var path in paths)
        {
            if (!File.Exists(path))
            {
                continue;
            }
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                var root = doc.RootElement;
                if (root.TryGetProperty("claudeAiOauth", out var oauth) && oauth.ValueKind == JsonValueKind.Object)
                {
                    var tok = NativeHttp.ReadString(oauth, "accessToken", "access_token");
                    if (!string.IsNullOrEmpty(tok))
                    {
                        return tok;
                    }
                }
                var direct = NativeHttp.ReadString(root, "accessToken", "access_token");
                if (!string.IsNullOrEmpty(direct))
                {
                    return direct;
                }
            }
            catch
            {
            }
        }
        return null;
    }

    // ── Gemini CLI OAuth (~/.gemini/oauth_creds.json) ───────────────────────

    public async Task<ProviderPayload> FetchGeminiAsync(CancellationToken ct = default)
    {
        var credsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "oauth_creds.json");
        if (!File.Exists(credsPath))
        {
            return Err("gemini", "oauth", "Gemini CLI credentials not found. Run `gemini` to sign in.");
        }

        try
        {
            using var credsDoc = JsonDocument.Parse(File.ReadAllText(credsPath));
            var accessToken = NativeHttp.ReadString(credsDoc.RootElement, "access_token", "accessToken");
            var idToken = NativeHttp.ReadString(credsDoc.RootElement, "id_token", "idToken");
            var email = NativeHttp.ReadJwtString(idToken, "email");
            if (string.IsNullOrEmpty(accessToken))
            {
                return Err("gemini", "oauth", "Gemini CLI access token missing. Run `gemini` to sign in.");
            }

            // Step 1: loadCodeAssist for projectId.
            string? projectId = null;
            using (var caReq = new HttpRequestMessage(HttpMethod.Post, "https://cloudcode-pa.googleapis.com/v1internal:loadCodeAssist")
            {
                Content = new StringContent("{\"metadata\":{\"ideType\":\"IDE_UNSPECIFIED\",\"platform\":\"PLATFORM_UNSPECIFIED\",\"pluginType\":\"GEMINI\"}}", Encoding.UTF8, "application/json"),
            })
            {
                caReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                using var caResp = await NativeHttp.Shared.SendAsync(caReq, ct);
                if (caResp.IsSuccessStatusCode)
                {
                    using var caDoc = JsonDocument.Parse(await caResp.Content.ReadAsStringAsync(ct));
                    if (caDoc.RootElement.TryGetProperty("cloudaicompanionProject", out var p))
                    {
                        projectId = p.ValueKind == JsonValueKind.String ? NativeHttp.CleanTrim(p.GetString()) : NativeHttp.ReadString(p, "id");
                    }
                }
            }

            var bodyJson = string.IsNullOrEmpty(projectId) ? "{}" : JsonSerializer.Serialize(new { project = projectId });
            using var qReq = new HttpRequestMessage(HttpMethod.Post, "https://cloudcode-pa.googleapis.com/v1internal:retrieveUserQuota")
            {
                Content = new StringContent(bodyJson, Encoding.UTF8, "application/json"),
            };
            qReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            using var qResp = await NativeHttp.Shared.SendAsync(qReq, ct);
            var qBody = await qResp.Content.ReadAsStringAsync(ct);
            if (qResp.StatusCode == HttpStatusCode.Unauthorized)
            {
                return Err("gemini", "oauth", "Gemini CLI token expired. Run `gemini` to refresh login.");
            }
            if (!qResp.IsSuccessStatusCode)
            {
                return Err("gemini", "oauth", $"Gemini API error: HTTP {(int)qResp.StatusCode}");
            }

            using var qDoc = JsonDocument.Parse(qBody);
            RateWindow? proWorst = null;
            RateWindow? flashWorst = null;
            if (qDoc.RootElement.TryGetProperty("buckets", out var buckets) && buckets.ValueKind == JsonValueKind.Array)
            {
                foreach (var b in buckets.EnumerateArray())
                {
                    var rem = NativeHttp.ReadDouble(b, "remainingFraction");
                    if (!rem.HasValue)
                    {
                        continue;
                    }
                    DateTimeOffset? resetAt = null;
                    var resetStr = NativeHttp.ReadString(b, "resetTime");
                    if (!string.IsNullOrEmpty(resetStr) && DateTimeOffset.TryParse(resetStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
                    {
                        resetAt = parsed;
                    }
                    var win = new RateWindow
                    {
                        UsedPercent = Math.Clamp((1.0 - rem.Value) * 100.0, 0, 100),
                        ResetsAt = resetAt,
                        ResetDescription = resetAt.HasValue ? NativeHttp.FormatResetDescription(resetAt.Value) : null,
                    };
                    var modelId = (NativeHttp.ReadString(b, "modelId") ?? "").ToLowerInvariant();
                    if (modelId.Contains("flash"))
                    {
                        if (flashWorst == null || win.UsedPercent > flashWorst.UsedPercent) flashWorst = win;
                    }
                    else
                    {
                        if (proWorst == null || win.UsedPercent > proWorst.UsedPercent) proWorst = win;
                    }
                }
            }

            return new ProviderPayload
            {
                Provider = "gemini",
                Account = email,
                Source = "oauth",
                RateWindowLabels = new RateWindowLabels { Primary = "Pro", Secondary = "Flash" },
                Usage = new UsageSnapshot
                {
                    Primary = proWorst,
                    Secondary = flashWorst,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    AccountEmail = email,
                    Identity = new ProviderIdentitySnapshot { ProviderID = "gemini", AccountEmail = email },
                },
            };
        }
        catch (Exception ex)
        {
            return Err("gemini", "oauth", $"Gemini error: {NativeHttp.FormatException(ex)}");
        }
    }

    // ── GitHub Copilot (local VS Code / Copilot token or API token) ─────────

    public async Task<ProviderPayload> FetchCopilotAsync(AccountStore.ProviderAccount? account = null, CancellationToken ct = default)
    {
        var token = ResolveCopilotToken(account);
        if (string.IsNullOrEmpty(token))
        {
            return Err("copilot", "api", "GitHub Copilot token not found. Sign in to GitHub Copilot in VS Code or set a token in Settings.");
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/copilot_internal/user");
            req.Headers.TryAddWithoutValidation("Authorization", $"token {token}");
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            req.Headers.TryAddWithoutValidation("Editor-Version", "vscode/1.96.2");
            req.Headers.TryAddWithoutValidation("Editor-Plugin-Version", "copilot-chat/0.26.7");
            req.Headers.TryAddWithoutValidation("User-Agent", "GitHubCopilotChat/0.26.7");
            req.Headers.TryAddWithoutValidation("X-Github-Api-Version", "2025-04-01");

            using var resp = await NativeHttp.Shared.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return Err("copilot", "api", "GitHub Copilot token expired or unauthorized.");
            }
            if (!resp.IsSuccessStatusCode)
            {
                return Err("copilot", "api", $"Copilot API error: HTTP {(int)resp.StatusCode}");
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var plan = NativeHttp.ReadString(root, "copilot_plan");
            DateTimeOffset? resetAt = null;
            var resetStr = NativeHttp.ReadString(root, "quota_reset_date");
            if (!string.IsNullOrEmpty(resetStr) && DateTimeOffset.TryParse(resetStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
            {
                resetAt = parsed;
            }

            RateWindow? ParseSnapshot(JsonElement snapshots, string name)
            {
                if (!snapshots.TryGetProperty(name, out var snap) || snap.ValueKind != JsonValueKind.Object)
                {
                    return null;
                }
                if (NativeHttp.ReadBool(snap, "unlimited") == true)
                {
                    return null;
                }
                var remPct = NativeHttp.ReadDouble(snap, "percent_remaining");
                if (!remPct.HasValue)
                {
                    return null;
                }
                return new RateWindow
                {
                    UsedPercent = Math.Clamp(100.0 - remPct.Value, 0, 100),
                    ResetsAt = resetAt,
                    ResetDescription = resetAt.HasValue ? NativeHttp.FormatResetDescription(resetAt.Value) : null,
                };
            }

            RateWindow? primary = null;
            RateWindow? secondary = null;
            if (root.TryGetProperty("quota_snapshots", out var snaps) && snaps.ValueKind == JsonValueKind.Object)
            {
                primary = ParseSnapshot(snaps, "premium_interactions");
                secondary = ParseSnapshot(snaps, "chat");
            }

            return new ProviderPayload
            {
                Provider = "copilot",
                Source = "api",
                RateWindowLabels = new RateWindowLabels { Primary = "Premium", Secondary = "Chat" },
                Usage = new UsageSnapshot
                {
                    Primary = primary,
                    Secondary = secondary,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    LoginMethod = plan,
                    Identity = new ProviderIdentitySnapshot { ProviderID = "copilot", LoginMethod = plan },
                },
            };
        }
        catch (Exception ex)
        {
            return Err("copilot", "api", $"Copilot error: {NativeHttp.FormatException(ex)}");
        }
    }

    private string? ResolveCopilotToken(AccountStore.ProviderAccount? account)
    {
        if (!string.IsNullOrWhiteSpace(account?.ApiKey))
        {
            return account!.ApiKey!.Trim();
        }
        var fromCfg = this.configStore.GetApiKey("copilot");
        if (!string.IsNullOrEmpty(fromCfg))
        {
            return fromCfg;
        }
        foreach (var env in new[] { "COPILOT_API_TOKEN", "GITHUB_TOKEN" })
        {
            var val = NativeHttp.CleanTrim(Environment.GetEnvironmentVariable(env));
            if (!string.IsNullOrEmpty(val))
            {
                return val;
            }
        }

        // Read local github-copilot hosts.json / apps.json if installed.
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] paths =
        {
            Path.Combine(localApp, "github-copilot", "apps.json"),
            Path.Combine(localApp, "github-copilot", "hosts.json"),
        };
        foreach (var path in paths)
        {
            if (!File.Exists(path))
            {
                continue;
            }
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        if (prop.Value.ValueKind == JsonValueKind.Object)
                        {
                            var tok = NativeHttp.ReadString(prop.Value, "oauth_token");
                            if (!string.IsNullOrEmpty(tok))
                            {
                                return tok;
                            }
                        }
                    }
                }
            }
            catch
            {
            }
        }
        return null;
    }

    private static ProviderPayload Err(string provider, string source, string message) => new()
    {
        Provider = provider,
        Source = source,
        Error = new ProviderErrorPayload { Code = 1, Message = message },
    };
}
