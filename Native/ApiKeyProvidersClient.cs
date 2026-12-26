using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CodexBar.Windows.Data;

namespace CodexBar.Windows.Native;

/// Native C# API-key provider fetchers for OpenRouter, Kimi, MiniMax, and z.ai (Zhipu GLM).
public sealed class ApiKeyProvidersClient
{
    private readonly NativeConfigStore configStore;

    public ApiKeyProvidersClient(NativeConfigStore configStore)
    {
        this.configStore = configStore;
    }

    private string? ResolveKey(string provider, AccountStore.ProviderAccount? account, params string[] envVars)
    {
        if (!string.IsNullOrWhiteSpace(account?.ApiKey))
        {
            return account!.ApiKey!.Trim();
        }
        var fromCfg = this.configStore.GetApiKey(provider);
        if (!string.IsNullOrEmpty(fromCfg))
        {
            return fromCfg;
        }
        foreach (var env in envVars)
        {
            var val = NativeHttp.CleanTrim(Environment.GetEnvironmentVariable(env));
            if (!string.IsNullOrEmpty(val))
            {
                return val;
            }
        }
        return null;
    }

    // ── OpenRouter ──────────────────────────────────────────────────────────

    public async Task<ProviderPayload> FetchOpenRouterAsync(AccountStore.ProviderAccount? account = null, CancellationToken ct = default)
    {
        var key = this.ResolveKey("openrouter", account, "OPENROUTER_API_KEY");
        if (string.IsNullOrEmpty(key))
        {
            return Err("openrouter", "Missing OpenRouter API key.");
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://openrouter.ai/api/v1/credits");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var resp = await NativeHttp.Shared.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                return Err("openrouter", $"OpenRouter API error: HTTP {(int)resp.StatusCode}");
            }

            using var doc = JsonDocument.Parse(body);
            var data = doc.RootElement.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object ? d : doc.RootElement;
            var totalCredits = NativeHttp.ReadDouble(data, "total_credits") ?? 0;
            var totalUsage = NativeHttp.ReadDouble(data, "total_usage") ?? 0;
            var remaining = Math.Max(0, totalCredits - totalUsage);
            var usedPct = totalCredits > 0 ? Math.Clamp(totalUsage / totalCredits * 100.0, 0, 100) : 0;

            return new ProviderPayload
            {
                Provider = "openrouter",
                Source = "api",
                RateWindowLabels = new RateWindowLabels { Primary = "Credits" },
                Credits = new CreditsSnapshot { Remaining = remaining, UpdatedAt = DateTimeOffset.UtcNow },
                Usage = new UsageSnapshot
                {
                    Primary = new RateWindow
                    {
                        UsedPercent = usedPct,
                        ResetDescription = string.Format(CultureInfo.InvariantCulture, "${0:F2} remaining (${1:F2} / ${2:F2})", remaining, totalUsage, totalCredits),
                    },
                    ProviderCost = new ProviderCostSnapshot
                    {
                        Used = totalUsage,
                        Limit = totalCredits,
                        Balance = remaining,
                        CurrencyCode = "USD",
                        Period = "Total account usage",
                    },
                    UpdatedAt = DateTimeOffset.UtcNow,
                    Identity = new ProviderIdentitySnapshot { ProviderID = "openrouter" },
                },
            };
        }
        catch (Exception ex)
        {
            return Err("openrouter", $"OpenRouter error: {NativeHttp.FormatException(ex)}");
        }
    }

    // ── Kimi (Coding Plan + Moonshot balance fallback) ──────────────────────

    public async Task<ProviderPayload> FetchKimiAsync(AccountStore.ProviderAccount? account = null, CancellationToken ct = default)
    {
        var key = this.ResolveKey("kimi", account, "KIMI_API_KEY", "MOONSHOT_API_KEY");
        if (string.IsNullOrEmpty(key))
        {
            return Err("kimi", "Missing Kimi API key.");
        }

        // Try Kimi Coding Plan endpoint first; fall back to Moonshot cash balance.
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.kimi.com/coding/v1/usages");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var resp = await NativeHttp.Shared.SendAsync(req, ct);
            if (resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                RateWindow? primary = null;
                RateWindow? secondary = null;
                if (root.TryGetProperty("limits", out var limits) && limits.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in limits.EnumerateArray())
                    {
                        if (item.TryGetProperty("detail", out var det) && det.ValueKind == JsonValueKind.Object)
                        {
                            primary = ParseQuotaDetail(det);
                            break;
                        }
                    }
                }
                if (root.TryGetProperty("usage", out var usageObj) && usageObj.ValueKind == JsonValueKind.Object)
                {
                    secondary = ParseQuotaDetail(usageObj);
                }
                if (primary != null || secondary != null)
                {
                    var plan = NativeHttp.ReadString(root, "planName", "plan_name");
                    return new ProviderPayload
                    {
                        Provider = "kimi",
                        Source = "api",
                        RateWindowLabels = new RateWindowLabels { Primary = "Session", Secondary = "Weekly" },
                        Usage = new UsageSnapshot
                        {
                            Primary = primary ?? secondary,
                            Secondary = primary != null ? secondary : null,
                            UpdatedAt = DateTimeOffset.UtcNow,
                            LoginMethod = plan,
                            Identity = new ProviderIdentitySnapshot { ProviderID = "kimi", LoginMethod = plan },
                        },
                    };
                }
            }
        }
        catch
        {
            // Fall through to Moonshot balance endpoint.
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.moonshot.cn/v1/users/me/balance");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var resp = await NativeHttp.Shared.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                return Err("kimi", $"Kimi API error: HTTP {(int)resp.StatusCode}");
            }
            using var doc = JsonDocument.Parse(body);
            var data = doc.RootElement.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object ? d : doc.RootElement;
            var available = NativeHttp.ReadDouble(data, "available_balance") ?? 0;
            var cash = NativeHttp.ReadDouble(data, "cash_balance") ?? 0;
            var voucher = NativeHttp.ReadDouble(data, "voucher_balance") ?? 0;
            return new ProviderPayload
            {
                Provider = "kimi",
                Source = "api",
                RateWindowLabels = new RateWindowLabels { Primary = "Balance" },
                Usage = new UsageSnapshot
                {
                    Primary = new RateWindow
                    {
                        UsedPercent = available <= 0 ? 100 : 0,
                        ResetDescription = string.Format(CultureInfo.InvariantCulture, "¥{0:F2} (Cash: ¥{1:F2} / Voucher: ¥{2:F2})", available, cash, voucher),
                    },
                    UpdatedAt = DateTimeOffset.UtcNow,
                    Identity = new ProviderIdentitySnapshot { ProviderID = "kimi" },
                },
            };
        }
        catch (Exception ex)
        {
            return Err("kimi", $"Kimi error: {NativeHttp.FormatException(ex)}");
        }
    }

    // ── MiniMax (Global + China Mainland coding/token plan) ─────────────────

    public async Task<ProviderPayload> FetchMiniMaxAsync(AccountStore.ProviderAccount? account = null, CancellationToken ct = default)
    {
        var key = this.ResolveKey("minimax", account, "MINIMAX_API_KEY");
        if (string.IsNullOrEmpty(key))
        {
            return Err("minimax", "Missing MiniMax API key.");
        }

        string[] endpoints =
        {
            "https://api.minimaxi.com/v1/api/openplatform/coding_plan/remains",
            "https://api.minimax.io/v1/api/openplatform/coding_plan/remains",
            "https://api.minimaxi.com/v1/token_plan/remains",
            "https://api.minimax.io/v1/token_plan/remains",
        };

        string? lastErr = null;
        foreach (var url in endpoints)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                req.Headers.TryAddWithoutValidation("MM-API-Source", "CodexBar");
                using var resp = await NativeHttp.Shared.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    lastErr = $"HTTP {(int)resp.StatusCode}";
                    continue;
                }
                var body = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (root.TryGetProperty("base_resp", out var br) && br.ValueKind == JsonValueKind.Object)
                {
                    var code = NativeHttp.ReadInt64(br, "status_code");
                    if (code is not null and not 0)
                    {
                        lastErr = NativeHttp.ReadString(br, "status_msg") ?? $"status_code {code}";
                        continue;
                    }
                }
                if (root.TryGetProperty("model_remains", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    RateWindow? worst = null;
                    foreach (var item in arr.EnumerateArray())
                    {
                        var total = NativeHttp.ReadDouble(item, "current_interval_total_count");
                        var remaining = NativeHttp.ReadDouble(item, "current_interval_usage_count");
                        if (total is > 0 && remaining.HasValue)
                        {
                            // MiniMax reports remaining count in `current_interval_usage_count`.
                            var usedPct = Math.Clamp((1.0 - remaining.Value / total.Value) * 100.0, 0, 100);
                            var endMs = NativeHttp.ReadInt64(item, "end_time");
                            DateTimeOffset? resetAt = endMs is > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(endMs.Value) : null;
                            var win = new RateWindow
                            {
                                UsedPercent = usedPct,
                                ResetsAt = resetAt,
                                ResetDescription = resetAt.HasValue ? NativeHttp.FormatResetDescription(resetAt.Value) : null,
                            };
                            if (worst == null || win.UsedPercent > worst.UsedPercent)
                            {
                                worst = win;
                            }
                        }
                    }
                    if (worst != null)
                    {
                        return new ProviderPayload
                        {
                            Provider = "minimax",
                            Source = "api",
                            RateWindowLabels = new RateWindowLabels { Primary = "Session" },
                            Usage = new UsageSnapshot
                            {
                                Primary = worst,
                                UpdatedAt = DateTimeOffset.UtcNow,
                                Identity = new ProviderIdentitySnapshot { ProviderID = "minimax" },
                            },
                        };
                    }
                }
            }
            catch (Exception ex)
            {
                lastErr = NativeHttp.FormatException(ex);
            }
        }
        return Err("minimax", $"MiniMax API error: {lastErr ?? "No quota data returned"}");
    }

    // ── z.ai / BigModel GLM Coding Plan ─────────────────────────────────────

    public async Task<ProviderPayload> FetchZaiAsync(AccountStore.ProviderAccount? account = null, CancellationToken ct = default)
    {
        var key = this.ResolveKey("zai", account, "Z_AI_API_KEY", "ZAI_API_KEY", "BIGMODEL_API_KEY");
        if (string.IsNullOrEmpty(key))
        {
            return Err("zai", "Missing z.ai API key.");
        }

        string[] endpoints =
        {
            "https://open.bigmodel.cn/api/monitor/usage/quota/limit",
            "https://api.z.ai/api/monitor/usage/quota/limit",
        };

        string? lastErr = null;
        foreach (var url in endpoints)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                using var resp = await NativeHttp.Shared.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    lastErr = $"HTTP {(int)resp.StatusCode}";
                    continue;
                }
                var body = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(body);
                var data = doc.RootElement.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object ? d : doc.RootElement;
                if (data.TryGetProperty("limits", out var limits) && limits.ValueKind == JsonValueKind.Array)
                {
                    RateWindow? session = null;
                    RateWindow? weekly = null;
                    foreach (var item in limits.EnumerateArray())
                    {
                        var pct = NativeHttp.ReadDouble(item, "percentage");
                        if (!pct.HasValue)
                        {
                            var used = NativeHttp.ReadDouble(item, "currentValue", "used");
                            var lim = NativeHttp.ReadDouble(item, "usage", "limit");
                            if (used.HasValue && lim is > 0)
                            {
                                pct = used.Value / lim.Value * 100.0;
                            }
                        }
                        if (!pct.HasValue)
                        {
                            continue;
                        }
                        var nextResetMs = NativeHttp.ReadInt64(item, "nextResetTime");
                        DateTimeOffset? resetAt = nextResetMs is > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(nextResetMs.Value) : null;
                        var win = new RateWindow
                        {
                            UsedPercent = Math.Clamp(pct.Value, 0, 100),
                            ResetsAt = resetAt,
                            ResetDescription = resetAt.HasValue ? NativeHttp.FormatResetDescription(resetAt.Value) : null,
                        };
                        var type = (NativeHttp.ReadString(item, "type") ?? "").ToUpperInvariant();
                        if (type.Contains("TOKENS") || session == null)
                        {
                            session = win;
                        }
                        else if (weekly == null)
                        {
                            weekly = win;
                        }
                    }
                    if (session != null || weekly != null)
                    {
                        return new ProviderPayload
                        {
                            Provider = "zai",
                            Source = "api",
                            RateWindowLabels = new RateWindowLabels { Primary = "Session", Secondary = "Weekly" },
                            Usage = new UsageSnapshot
                            {
                                Primary = session,
                                Secondary = weekly,
                                UpdatedAt = DateTimeOffset.UtcNow,
                                Identity = new ProviderIdentitySnapshot { ProviderID = "zai" },
                            },
                        };
                    }
                }
            }
            catch (Exception ex)
            {
                lastErr = NativeHttp.FormatException(ex);
            }
        }
        return Err("zai", $"z.ai API error: {lastErr ?? "No quota data returned"}");
    }

    private static RateWindow? ParseQuotaDetail(JsonElement obj)
    {
        var limit = NativeHttp.ReadDouble(obj, "limit");
        var used = NativeHttp.ReadDouble(obj, "used");
        var remaining = NativeHttp.ReadDouble(obj, "remaining");
        double? usedPct = null;
        if (limit is > 0)
        {
            if (used.HasValue) usedPct = used.Value / limit.Value * 100.0;
            else if (remaining.HasValue) usedPct = (1.0 - remaining.Value / limit.Value) * 100.0;
        }
        if (!usedPct.HasValue)
        {
            return null;
        }
        DateTimeOffset? resetAt = null;
        var resetStr = NativeHttp.ReadString(obj, "resetTime", "reset_time");
        if (!string.IsNullOrEmpty(resetStr) && DateTimeOffset.TryParse(resetStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
        {
            resetAt = parsed;
        }
        return new RateWindow
        {
            UsedPercent = Math.Clamp(usedPct.Value, 0, 100),
            ResetsAt = resetAt,
            ResetDescription = resetAt.HasValue ? NativeHttp.FormatResetDescription(resetAt.Value) : null,
        };
    }

    private static ProviderPayload Err(string provider, string message) => new()
    {
        Provider = provider,
        Source = "api",
        Error = new ProviderErrorPayload { Code = 1, Message = message },
    };
}
