using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CodexBar.Windows.Data;

namespace CodexBar.Windows.Native;

/// Native C# Antigravity OAuth & remote quota client.
/// Reads/writes ~/.codexbar/antigravity/oauth_creds.json, refreshes Google OAuth tokens,
/// queries cloudcode-pa / daily-cloudcode-pa quota summary, and handles loopback OAuth login.
public sealed class AntigravityApiClient
{
    private const string AuthUrl = "https://accounts.google.com/o/oauth2/v2/auth";
    private const string TokenUrl = "https://oauth2.googleapis.com/token";
    private const string UserInfoUrl = "https://www.googleapis.com/oauth2/v2/userinfo";
    private const string LoadCodeAssistUrl = "https://cloudcode-pa.googleapis.com/v1internal:loadCodeAssist";
    private const string QuotaSummaryUrl = "https://daily-cloudcode-pa.googleapis.com/v1internal:retrieveUserQuotaSummary";
    private const string FetchModelsUrl = "https://cloudcode-pa.googleapis.com/v1internal:fetchAvailableModels";
    private const string Scopes = "https://www.googleapis.com/auth/cloud-platform https://www.googleapis.com/auth/userinfo.email";

    private static readonly string UserAgent =
        $"antigravity/hub/2.38.0 windows/{(RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "amd64")}";

    private static readonly object CredLock = new();
    private static readonly JsonSerializerOptions CredWriteOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public sealed record OAuthClient(string ClientId, string ClientSecret);

    public sealed class OAuthCredentials
    {
        [JsonPropertyName("access_token")]
        public string? AccessToken { get; set; }

        [JsonPropertyName("refresh_token")]
        public string? RefreshToken { get; set; }

        [JsonPropertyName("expiry_date")]
        public double? ExpiryDateMs { get; set; }

        [JsonPropertyName("id_token")]
        public string? IdToken { get; set; }

        [JsonPropertyName("email")]
        public string? Email { get; set; }

        [JsonPropertyName("project_id")]
        public string? ProjectId { get; set; }

        [JsonPropertyName("client_id")]
        public string? ClientId { get; set; }

        [JsonPropertyName("client_secret")]
        public string? ClientSecret { get; set; }

        [JsonIgnore]
        public DateTimeOffset? ExpiryDate =>
            this.ExpiryDateMs is { } ms and > 0 ? DateTimeOffset.FromUnixTimeMilliseconds((long)ms) : null;
    }

    public static string DefaultCredsPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codexbar", "antigravity", "oauth_creds.json");

    public async Task<ProviderPayload> FetchAsync(
        AccountStore.ProviderAccount? account = null,
        AccountStore? accountStore = null,
        CancellationToken ct = default)
    {
        var fromAccount = account?.AntigravityCreds != null;
        var creds = fromAccount ? account!.AntigravityCreds : LoadCredentials();
        if (creds == null || string.IsNullOrWhiteSpace(creds.AccessToken))
        {
            return ErrorPayload("Antigravity Google auth not found. Use Antigravity login to authenticate.");
        }

        void Persist(OAuthCredentials updated)
        {
            if (fromAccount && account != null && accountStore != null)
            {
                accountStore.UpdateAccountCredentials(account.Id, target => target.AntigravityCreds = updated);
            }
            else
            {
                SaveCredentials(updated);
            }
        }

        try
        {
            if (ShouldRefresh(creds))
            {
                if (string.IsNullOrWhiteSpace(creds.RefreshToken))
                {
                    return ErrorPayload("Antigravity Google auth expired. Please sign in again.");
                }
                creds = await RefreshTokenAsync(creds, Persist, ct);
            }

            var accessToken = creds.AccessToken!;
            var email = NativeHttp.ReadJwtString(creds.IdToken, "email") ?? creds.Email;

            // Step 1: loadCodeAssist for projectId and plan name.
            string? projectId = NativeHttp.CleanTrim(creds.ProjectId);
            string? plan = null;
            using (var codeAssist = await PostJsonAsync(
                LoadCodeAssistUrl,
                accessToken,
                new
                {
                    metadata = new
                    {
                        ideType = "ANTIGRAVITY",
                        platform = "PLATFORM_UNSPECIFIED",
                        pluginType = "GEMINI",
                    },
                },
                TimeSpan.FromSeconds(10),
                ct))
            {
                if (codeAssist != null)
                {
                    var root = codeAssist.RootElement;
                    if (string.IsNullOrEmpty(projectId))
                    {
                        projectId = ExtractProjectId(root);
                        if (!string.IsNullOrEmpty(projectId))
                        {
                            creds.ProjectId = projectId;
                            Persist(creds);
                        }
                    }
                    plan = ExtractPlanName(root);
                }
            }

            // Step 2: retrieveUserQuotaSummary (preferred).
            var bodyObj = string.IsNullOrEmpty(projectId)
                ? (object)new Dictionary<string, object>()
                : new Dictionary<string, object> { ["project"] = projectId };

            try
            {
                using var summaryDoc = await PostJsonAsync(QuotaSummaryUrl, accessToken, bodyObj, TimeSpan.FromSeconds(8), ct);
                if (summaryDoc != null)
                {
                    var snapshot = ParseQuotaSummary(summaryDoc.RootElement, email, plan);
                    if (snapshot != null)
                    {
                        return BuildPayload(snapshot, email);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Fall back to fetchAvailableModels below.
            }

            // Step 3: fallback to fetchAvailableModels.
            using var modelsDoc = await PostJsonAsync(FetchModelsUrl, accessToken, bodyObj, TimeSpan.FromSeconds(10), ct);
            if (modelsDoc != null)
            {
                var snapshot = ParseAvailableModels(modelsDoc.RootElement, email, plan);
                if (snapshot != null)
                {
                    return BuildPayload(snapshot, email);
                }
            }

            return ErrorPayload("Could not parse Antigravity remote usage.");
        }
        catch (HttpRequestException ex)
        {
            return ErrorPayload($"Antigravity network error: {ex.Message}");
        }
        catch (Exception ex)
        {
            return ErrorPayload(ex.Message);
        }
    }

    public static string? BuildAuthorizeUrl(string redirectUri, string state, out string? error)
    {
        var client = ResolveOAuthClient();
        if (client == null)
        {
            error = "Antigravity OAuth client is not configured. Install Antigravity or set ANTIGRAVITY_OAUTH_CLIENT_ID and ANTIGRAVITY_OAUTH_CLIENT_SECRET.";
            return null;
        }
        error = null;
        var query = string.Join("&", new[]
        {
            $"client_id={Uri.EscapeDataString(client.ClientId)}",
            $"redirect_uri={Uri.EscapeDataString(redirectUri)}",
            "response_type=code",
            $"scope={Uri.EscapeDataString(Scopes)}",
            "access_type=offline",
            "prompt=select_account%20consent",
            $"state={Uri.EscapeDataString(state)}",
        });
        return $"{AuthUrl}?{query}";
    }

    public static async Task<(bool Success, string? Email, OAuthCredentials? Credentials, string? Error)> ExchangeCodeAsync(
        string code, string redirectUri, CancellationToken ct = default)
    {
        var client = ResolveOAuthClient();
        if (client == null)
        {
            return (false, null, null, "Antigravity OAuth client is not configured.");
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, TokenUrl)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["code"] = code,
                    ["client_id"] = client.ClientId,
                    ["client_secret"] = client.ClientSecret,
                    ["redirect_uri"] = redirectUri,
                    ["grant_type"] = "authorization_code",
                }),
            };
            using var resp = await NativeHttp.Shared.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                return (false, null, null, $"Google token exchange failed (HTTP {(int)resp.StatusCode})");
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var accessToken = NativeHttp.ReadString(root, "access_token");
            if (string.IsNullOrEmpty(accessToken))
            {
                return (false, null, null, "Google token exchange returned no access_token.");
            }
            var refreshToken = NativeHttp.ReadString(root, "refresh_token");
            var idToken = NativeHttp.ReadString(root, "id_token");
            var expiresIn = NativeHttp.ReadDouble(root, "expires_in") ?? 3600;
            var email = NativeHttp.ReadJwtString(idToken, "email") ?? await FetchUserEmailAsync(accessToken, ct);

            var creds = new OAuthCredentials
            {
                AccessToken = accessToken,
                RefreshToken = refreshToken,
                ExpiryDateMs = DateTimeOffset.UtcNow.AddSeconds(expiresIn).ToUnixTimeMilliseconds(),
                IdToken = idToken,
                Email = email,
                ClientId = client.ClientId,
                ClientSecret = client.ClientSecret,
            };
            SaveCredentials(creds);
            return (true, email, creds, null);
        }
        catch (Exception ex)
        {
            return (false, null, null, ex.Message);
        }
    }

    private static async Task<string?> FetchUserEmailAsync(string accessToken, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, UserInfoUrl);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            using var resp = await NativeHttp.Shared.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            return NativeHttp.ReadString(doc.RootElement, "email");
        }
        catch
        {
            return null;
        }
    }

    private static bool ShouldRefresh(OAuthCredentials creds) =>
        creds.ExpiryDate is { } exp && (exp - DateTimeOffset.UtcNow).TotalSeconds <= 60;

    private static async Task<OAuthCredentials> RefreshTokenAsync(
        OAuthCredentials creds, Action<OAuthCredentials> persist, CancellationToken ct)
    {
        var client = (!string.IsNullOrEmpty(creds.ClientId) && !string.IsNullOrEmpty(creds.ClientSecret))
            ? new OAuthClient(creds.ClientId, creds.ClientSecret)
            : ResolveOAuthClient();
        if (client == null)
        {
            throw new InvalidOperationException("Antigravity OAuth client not found to refresh token.");
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, TokenUrl)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = client.ClientId,
                ["client_secret"] = client.ClientSecret,
                ["refresh_token"] = creds.RefreshToken!,
                ["grant_type"] = "refresh_token",
            }),
        };
        using var resp = await NativeHttp.Shared.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Antigravity token refresh failed (HTTP {(int)resp.StatusCode}). Please sign in again.");
        }

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var newAccess = NativeHttp.ReadString(root, "access_token");
        if (string.IsNullOrEmpty(newAccess))
        {
            throw new InvalidOperationException("Antigravity token refresh returned no access_token.");
        }
        var expiresIn = NativeHttp.ReadDouble(root, "expires_in") ?? 3600;
        creds.AccessToken = newAccess;
        creds.ExpiryDateMs = DateTimeOffset.UtcNow.AddSeconds(expiresIn).ToUnixTimeMilliseconds();
        var newId = NativeHttp.ReadString(root, "id_token");
        if (!string.IsNullOrEmpty(newId))
        {
            creds.IdToken = newId;
        }
        creds.ClientId ??= client.ClientId;
        creds.ClientSecret ??= client.ClientSecret;
        persist(creds);
        return creds;
    }

    private static async Task<JsonDocument?> PostJsonAsync(
        string url, string accessToken, object payload, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);

        using var resp = await NativeHttp.Shared.SendAsync(req, cts.Token);
        var text = await resp.Content.ReadAsStringAsync(cts.Token);
        if (resp.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new InvalidOperationException("Antigravity Google auth expired. Please sign in again.");
        }
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Antigravity remote API error: HTTP {(int)resp.StatusCode}");
        }
        return JsonDocument.Parse(text);
    }

    private static string? ExtractProjectId(JsonElement root)
    {
        if (root.TryGetProperty("cloudaicompanionProject", out var proj))
        {
            if (proj.ValueKind == JsonValueKind.String)
            {
                return NativeHttp.CleanTrim(proj.GetString());
            }
            if (proj.ValueKind == JsonValueKind.Object)
            {
                return NativeHttp.ReadString(proj, "id", "projectId");
            }
        }
        return NativeHttp.ReadString(root, "projectId", "project_id");
    }

    private static string? ExtractPlanName(JsonElement root)
    {
        if (root.TryGetProperty("paidTier", out var paid) && paid.ValueKind == JsonValueKind.Object)
        {
            var name = NativeHttp.ReadString(paid, "name", "id");
            if (!string.IsNullOrEmpty(name))
            {
                return NormalizePlan(name);
            }
        }
        if (root.TryGetProperty("currentTier", out var cur) && cur.ValueKind == JsonValueKind.Object)
        {
            var name = NativeHttp.ReadString(cur, "name", "id");
            if (!string.IsNullOrEmpty(name))
            {
                return NormalizePlan(name);
            }
        }
        return null;
    }

    private static string NormalizePlan(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "g1-pro-tier" => "Google AI Pro",
        "g1-ultra-tier" => "Google AI Ultra",
        "standard-tier" => "Standard",
        "free-tier" => "Free",
        _ => raw.Trim(),
    };

    private static UsageSnapshot? ParseQuotaSummary(JsonElement root, string? email, string? plan)
    {
        JsonElement payload = root;
        if (root.TryGetProperty("response", out var r) && r.ValueKind == JsonValueKind.Object)
        {
            payload = r;
        }
        else if (root.TryGetProperty("summary", out var s) && s.ValueKind == JsonValueKind.Object)
        {
            payload = s;
        }

        if (!payload.TryGetProperty("groups", out var groupsEl) || groupsEl.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var rawGroups = new List<(string GroupTitle, int GroupRank, List<(string Id, string Title, int Rank, double? Remaining, DateTimeOffset? ResetAt, string? ResetDesc, int? WindowMinutes, bool Disabled)> Buckets)>();

        foreach (var g in groupsEl.EnumerateArray())
        {
            var groupName = NativeHttp.ReadString(g, "displayName", "name") ?? "Quota";
            var groupLower = groupName.ToLowerInvariant();
            string shortGroup = groupLower.Contains("gemini") ? "Gemini"
                : (groupLower.Contains("claude") || groupLower.Contains("gpt") ? "Claude/GPT" : groupName);
            int groupRank = groupLower.Contains("gemini") ? 0 : (groupLower.Contains("claude") || groupLower.Contains("gpt") ? 1 : 2);

            if (!g.TryGetProperty("buckets", out var bucketsEl) || bucketsEl.ValueKind != JsonValueKind.Array)
            {
                continue;
            }
            var buckets = new List<(string Id, string Title, int Rank, double? Remaining, DateTimeOffset? ResetAt, string? ResetDesc, int? WindowMinutes, bool Disabled)>();
            foreach (var b in bucketsEl.EnumerateArray())
            {
                var id = NativeHttp.ReadString(b, "bucketId", "id");
                if (string.IsNullOrEmpty(id))
                {
                    continue;
                }
                var bName = NativeHttp.ReadString(b, "displayName", "name") ?? id;
                var disabled = NativeHttp.ReadBool(b, "disabled") ?? false;
                double? rem = NativeHttp.ReadDouble(b, "remainingFraction");
                if (!rem.HasValue && b.TryGetProperty("remaining", out var remObj) && remObj.ValueKind == JsonValueKind.Object)
                {
                    rem = NativeHttp.ReadDouble(remObj, "remainingFraction");
                    if (!rem.HasValue && string.Equals(NativeHttp.ReadString(remObj, "case"), "remainingFraction", StringComparison.Ordinal))
                    {
                        rem = NativeHttp.ReadDouble(remObj, "value");
                    }
                }
                DateTimeOffset? resetAt = null;
                var resetStr = NativeHttp.ReadString(b, "resetTime");
                if (!string.IsNullOrEmpty(resetStr) && DateTimeOffset.TryParse(resetStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedReset))
                {
                    resetAt = parsedReset;
                }
                var windowTag = (NativeHttp.ReadString(b, "window") ?? bName).ToLowerInvariant();
                int? windowMin = windowTag.Contains("5") || windowTag.Contains("hour") ? 300
                    : (windowTag.Contains("week") || windowTag.Contains("7") ? 10080 : null);
                string suffix = windowMin == 300 ? "5-hour" : (windowMin == 10080 ? "weekly" : bName);
                int bRank = windowMin == 300 ? 0 : (windowMin == 10080 ? 1 : 2);
                var title = $"{shortGroup} {suffix}";
                var desc = resetAt.HasValue ? NativeHttp.FormatResetDescription(resetAt.Value) : NativeHttp.ReadString(b, "description");
                buckets.Add((id, title, bRank, rem, resetAt, desc, windowMin, disabled));
            }
            if (buckets.Count > 0)
            {
                rawGroups.Add((shortGroup, groupRank, buckets));
            }
        }

        if (rawGroups.Count == 0)
        {
            return null;
        }

        var extraWindows = new List<NamedRateWindow>();
        foreach (var grp in rawGroups.OrderBy(x => x.GroupRank))
        {
            foreach (var b in grp.Buckets.OrderBy(x => x.Rank))
            {
                if (b.Disabled)
                {
                    continue;
                }
                var known = b.Remaining.HasValue;
                var usedPct = known ? Math.Clamp((1.0 - b.Remaining!.Value) * 100.0, 0, 100) : 0;
                extraWindows.Add(new NamedRateWindow
                {
                    Id = "antigravity-quota-summary-" + b.Id,
                    Title = b.Title,
                    UsageKnown = known,
                    Window = new RateWindow
                    {
                        UsedPercent = usedPct,
                        WindowMinutes = b.WindowMinutes,
                        ResetsAt = b.ResetAt,
                        ResetDescription = b.ResetDesc,
                    },
                });
            }
        }

        if (extraWindows.Count == 0 || !extraWindows.Any(w => w.UsageKnown))
        {
            return null;
        }

        var primary = extraWindows
            .Where(w => w.UsageKnown && w.Title.Contains("gemini", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(w => w.Window!.UsedPercent)
            .FirstOrDefault()?.Window;

        var secondary = extraWindows
            .Where(w => w.UsageKnown && (w.Title.Contains("claude", StringComparison.OrdinalIgnoreCase) || w.Title.Contains("gpt", StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(w => w.Window!.UsedPercent)
            .FirstOrDefault()?.Window;

        return new UsageSnapshot
        {
            Primary = primary,
            Secondary = secondary,
            ExtraRateWindows = extraWindows,
            UpdatedAt = DateTimeOffset.UtcNow,
            AccountEmail = email,
            LoginMethod = plan,
            Identity = new ProviderIdentitySnapshot
            {
                ProviderID = "antigravity",
                AccountEmail = email,
                LoginMethod = plan,
            },
        };
    }

    private static UsageSnapshot? ParseAvailableModels(JsonElement root, string? email, string? plan)
    {
        if (!root.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        RateWindow? geminiWorst = null;
        RateWindow? claudeWorst = null;

        foreach (var prop in models.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            if (!prop.Value.TryGetProperty("quotaInfo", out var qi) || qi.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            var rem = NativeHttp.ReadDouble(qi, "remainingFraction");
            if (!rem.HasValue)
            {
                continue;
            }
            DateTimeOffset? resetAt = null;
            var resetStr = NativeHttp.ReadString(qi, "resetTime");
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
            var idLower = prop.Name.ToLowerInvariant();
            if (idLower.Contains("gemini"))
            {
                if (geminiWorst == null || win.UsedPercent > geminiWorst.UsedPercent)
                {
                    geminiWorst = win;
                }
            }
            else if (idLower.Contains("claude") || idLower.Contains("gpt"))
            {
                if (claudeWorst == null || win.UsedPercent > claudeWorst.UsedPercent)
                {
                    claudeWorst = win;
                }
            }
        }

        if (geminiWorst == null && claudeWorst == null)
        {
            return null;
        }

        return new UsageSnapshot
        {
            Primary = geminiWorst,
            Secondary = claudeWorst,
            UpdatedAt = DateTimeOffset.UtcNow,
            AccountEmail = email,
            LoginMethod = plan,
            Identity = new ProviderIdentitySnapshot
            {
                ProviderID = "antigravity",
                AccountEmail = email,
                LoginMethod = plan,
            },
        };
    }

    private static ProviderPayload BuildPayload(UsageSnapshot usage, string? email) => new()
    {
        Provider = "antigravity",
        Account = email,
        Source = "oauth",
        Usage = usage,
        RateWindowLabels = new RateWindowLabels
        {
            Primary = "Gemini Models",
            Secondary = "Claude and GPT",
        },
    };

    public static OAuthCredentials? LoadCredentials()
    {
        var envJson = Environment.GetEnvironmentVariable("ANTIGRAVITY_OAUTH_CREDENTIALS_JSON");
        if (!string.IsNullOrWhiteSpace(envJson))
        {
            try
            {
                return JsonSerializer.Deserialize<OAuthCredentials>(envJson, NativeHttp.JsonOptions);
            }
            catch
            {
            }
        }

        lock (CredLock)
        {
            var path = DefaultCredsPath;
            if (!File.Exists(path))
            {
                return null;
            }
            try
            {
                return JsonSerializer.Deserialize<OAuthCredentials>(File.ReadAllText(path), NativeHttp.JsonOptions);
            }
            catch
            {
                return null;
            }
        }
    }

    public static void SaveCredentials(OAuthCredentials creds)
    {
        lock (CredLock)
        {
            var path = DefaultCredsPath;
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(creds, CredWriteOptions));
            File.Move(tmp, path, overwrite: true);
        }
    }

    public static OAuthClient? ResolveOAuthClient()
    {
        var envId = NativeHttp.CleanTrim(Environment.GetEnvironmentVariable("ANTIGRAVITY_OAUTH_CLIENT_ID"));
        var envSecret = NativeHttp.CleanTrim(Environment.GetEnvironmentVariable("ANTIGRAVITY_OAUTH_CLIENT_SECRET"));
        if (!string.IsNullOrEmpty(envId) && !string.IsNullOrEmpty(envSecret))
        {
            return new OAuthClient(envId, envSecret);
        }

        // Reuse previously verified desktop OAuth client saved in credentials if available.
        var saved = LoadCredentials();
        if (!string.IsNullOrWhiteSpace(saved?.ClientId) && !string.IsNullOrWhiteSpace(saved.ClientSecret))
        {
            return new OAuthClient(saved.ClientId.Trim(), saved.ClientSecret.Trim());
        }

        foreach (var path in CandidateInstallArtifactPaths())
        {
            if (!File.Exists(path))
            {
                continue;
            }
            try
            {
                var bytes = File.ReadAllBytes(path);
                var client = ExtractClientFromBytes(bytes);
                if (client != null)
                {
                    return client;
                }
            }
            catch
            {
            }
        }
        return null;
    }

    private static IEnumerable<string> CandidateInstallArtifactPaths()
    {
        var roots = new List<string>();
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(localAppData))
        {
            roots.Add(Path.Combine(localAppData, "Programs", "antigravity"));
        }
        foreach (var envKey in new[] { "ProgramFiles", "ProgramW6432" })
        {
            var pf = Environment.GetEnvironmentVariable(envKey);
            if (!string.IsNullOrEmpty(pf))
            {
                roots.Add(Path.Combine(pf, "Antigravity"));
            }
        }

        string[] rels =
        {
            Path.Combine("resources", "app", "out", "main.js"),
            Path.Combine("resources", "bin", "language_server.exe"),
            Path.Combine("resources", "app", "extensions", "antigravity", "bin", "language_server_windows_x64.exe"),
        };

        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var rel in rels)
            {
                yield return Path.Combine(root, rel);
            }
        }
    }

    private static OAuthClient? ExtractClientFromBytes(byte[] bytes)
    {
        // Fast ASCII scan for Google OAuth client ID and GOCSPX secret.
        var text = Encoding.Latin1.GetString(bytes);
        var markerIdx = text.IndexOf("oauthClient.js", StringComparison.Ordinal);
        if (markerIdx >= 0)
        {
            var slice = text.Substring(markerIdx, Math.Min(4000, text.Length - markerIdx));
            var mId = Regex.Match(slice, @"[0-9]+-[A-Za-z0-9_-]+\.apps\.googleusercontent\.com");
            var mSec = Regex.Match(slice, @"GOCSPX-[A-Za-z0-9_-]{28}");
            if (mId.Success && mSec.Success)
            {
                return new OAuthClient(mId.Value, mSec.Value);
            }
        }

        var ids = Regex.Matches(text, @"[0-9]+-[A-Za-z0-9_-]+\.apps\.googleusercontent\.com")
            .Select(m => m.Value).Distinct().ToList();
        var secrets = Regex.Matches(text, @"GOCSPX-[A-Za-z0-9_-]{28}")
            .Select(m => m.Value).Distinct().ToList();
        if (ids.Count == 0 || secrets.Count == 0)
        {
            return null;
        }
        if (secrets.Count == 1 && ids.Count > 1)
        {
            return new OAuthClient(ids[^1], secrets[0]);
        }
        if (secrets.Count == ids.Count && secrets.Count > 1)
        {
            // Antigravity's desktop loopback client is the final pair in language_server.exe (1071006060591-*).
            var desktopIdx = ids.FindIndex(id => id.StartsWith("1071006060591-", StringComparison.Ordinal));
            var idx = desktopIdx >= 0 ? desktopIdx : ids.Count - 1;
            return new OAuthClient(ids[idx], secrets[idx]);
        }
        return new OAuthClient(ids[^1], secrets[^1]);
    }

    private static ProviderPayload ErrorPayload(string message) => new()
    {
        Provider = "antigravity",
        Source = "oauth",
        Error = new ProviderErrorPayload { Code = 1, Message = message },
    };
}
