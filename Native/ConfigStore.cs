using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodexBar.Windows.Data;

namespace CodexBar.Windows.Native;

/// Native reader/writer for CodexBar's shared `config.json` (~/.config/codexbar/config.json or ~/.codexbar/config.json).
/// Preserves all unknown JSON fields so existing configurations remain 100% compatible.
public sealed class NativeConfigStore
{
    private static readonly object FileLock = new();

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
    };

    public static string ResolveConfigPath()
    {
        var envOverride = Environment.GetEnvironmentVariable("CODEXBAR_CONFIG")?.Trim();
        if (!string.IsNullOrEmpty(envOverride))
        {
            return ExpandHome(envOverride);
        }

        var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME")?.Trim();
        if (!string.IsNullOrEmpty(xdg) && Path.IsPathRooted(ExpandHome(xdg)))
        {
            return Path.Combine(ExpandHome(xdg), "codexbar", "config.json");
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var xdgDefault = Path.Combine(home, ".config", "codexbar", "config.json");
        if (File.Exists(xdgDefault))
        {
            return xdgDefault;
        }

        var legacy = Path.Combine(home, ".codexbar", "config.json");
        if (File.Exists(legacy))
        {
            return legacy;
        }

        return xdgDefault;
    }

    private static string ExpandHome(string path)
    {
        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..]);
        }
        return path;
    }

    public List<ProviderCatalogEntry> BuildCatalog()
    {
        var overrides = ReadProviderConfigs();
        var entries = new List<ProviderCatalogEntry>();

        // Preserve config.json ordering for known providers, then append any defaults not yet in config.json.
        var known = DefaultCatalogDefinitions();
        var byId = known.ToDictionary(e => e.Provider, StringComparer.OrdinalIgnoreCase);
        var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (id, cfg) in overrides)
        {
            if (byId.TryGetValue(id, out var template))
            {
                entries.Add(ApplyConfig(template, cfg));
                added.Add(id);
            }
        }

        foreach (var template in known)
        {
            if (added.Add(template.Provider))
            {
                overrides.TryGetValue(template.Provider, out var cfg);
                entries.Add(ApplyConfig(template, cfg));
            }
        }

        return entries;
    }

    public string? GetApiKey(string providerId)
    {
        var overrides = ReadProviderConfigs();
        return overrides.TryGetValue(providerId, out var cfg) ? NativeHttp.CleanTrim(cfg.ApiKey) : null;
    }

    public string? GetCookieHeader(string providerId)
    {
        var overrides = ReadProviderConfigs();
        return overrides.TryGetValue(providerId, out var cfg) ? NativeHttp.CleanTrim(cfg.CookieHeader) : null;
    }

    public string? GetPlatformToken(string providerId)
    {
        var overrides = ReadProviderConfigs();
        return overrides.TryGetValue(providerId, out var cfg) ? NativeHttp.CleanTrim(cfg.PlatformToken) : null;
    }

    public string? SetPlatformToken(string providerId, string? token)
    {
        try
        {
            var cleaned = token?.Trim();
            MutateProvider(providerId, node =>
            {
                if (string.IsNullOrEmpty(cleaned))
                {
                    node.Remove("platformToken");
                }
                else
                {
                    node["platformToken"] = cleaned;
                }
            });
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    public string? SetProviderEnabled(string providerId, bool enabled)
    {
        try
        {
            MutateProvider(providerId, node => node["enabled"] = enabled);
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    public string? ReorderProviders(IReadOnlyList<string> orderedIds)
    {
        try
        {
            var path = ResolveConfigPath();
            lock (FileLock)
            {
                JsonObject root;
                if (File.Exists(path))
                {
                    root = JsonNode.Parse(File.ReadAllText(path))?.AsObject() ?? new JsonObject();
                }
                else
                {
                    root = new JsonObject { ["version"] = 1 };
                }

                var existing = root["providers"] as JsonArray ?? new JsonArray();
                var byId = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
                var existingOrder = new List<string>();
                foreach (var item in existing)
                {
                    if (item is JsonObject obj && obj["id"]?.GetValue<string>() is { Length: > 0 } id)
                    {
                        byId[id] = (JsonObject)obj.DeepClone();
                        existingOrder.Add(id);
                    }
                }

                var next = new JsonArray();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var id in orderedIds)
                {
                    if (!seen.Add(id))
                    {
                        continue;
                    }
                    if (byId.TryGetValue(id, out var node))
                    {
                        next.Add(node);
                    }
                    else
                    {
                        next.Add(new JsonObject { ["id"] = id, ["enabled"] = true });
                    }
                }
                foreach (var id in existingOrder)
                {
                    if (seen.Add(id) && byId.TryGetValue(id, out var node))
                    {
                        next.Add(node);
                    }
                }

                root["providers"] = next;
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, root.ToJsonString(WriteOptions));
                File.Move(tmp, path, overwrite: true);
            }
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    public string? SetApiKey(string providerId, string apiKey)
    {
        try
        {
            var cleaned = apiKey.Trim();
            MutateProvider(providerId, node =>
            {
                if (string.IsNullOrEmpty(cleaned))
                {
                    node.Remove("apiKey");
                }
                else
                {
                    node["apiKey"] = cleaned;
                    node["enabled"] = true;
                }
            });
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    public string? SetCookieHeader(string providerId, string cookieHeader)
    {
        try
        {
            var cleaned = cookieHeader.Trim();
            MutateProvider(providerId, node =>
            {
                if (string.IsNullOrEmpty(cleaned))
                {
                    node.Remove("cookieHeader");
                }
                else
                {
                    node["cookieHeader"] = cleaned;
                    node["cookieSource"] = "manual";
                    node["enabled"] = true;
                }
            });
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    public string? SetAccentColor(string providerId, string? hex)
    {
        try
        {
            MutateProvider(providerId, node =>
            {
                if (string.IsNullOrWhiteSpace(hex))
                {
                    node.Remove("accentColor");
                }
                else
                {
                    node["accentColor"] = hex.Trim();
                }
            });
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    private sealed class ProviderConfigSlice
    {
        public bool? Enabled { get; set; }
        public string? ApiKey { get; set; }
        public string? CookieHeader { get; set; }
        public string? PlatformToken { get; set; }
        public string? AccentColor { get; set; }
    }

    private static Dictionary<string, ProviderConfigSlice> ReadProviderConfigs()
    {
        var result = new Dictionary<string, ProviderConfigSlice>(StringComparer.OrdinalIgnoreCase);
        var path = ResolveConfigPath();
        lock (FileLock)
        {
            if (!File.Exists(path))
            {
                return result;
            }
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (!doc.RootElement.TryGetProperty("providers", out var arr) || arr.ValueKind != JsonValueKind.Array)
                {
                    return result;
                }
                foreach (var item in arr.EnumerateArray())
                {
                    var id = NativeHttp.ReadString(item, "id");
                    if (string.IsNullOrEmpty(id))
                    {
                        continue;
                    }
                    result[id] = new ProviderConfigSlice
                    {
                        Enabled = NativeHttp.ReadBool(item, "enabled"),
                        ApiKey = NativeHttp.ReadString(item, "apiKey"),
                        CookieHeader = NativeHttp.ReadString(item, "cookieHeader"),
                        PlatformToken = NativeHttp.ReadString(item, "platformToken"),
                        AccentColor = NativeHttp.ReadString(item, "accentColor"),
                    };
                }
            }
            catch
            {
                // Keep defaults on malformed config.
            }
        }
        return result;
    }

    private static void MutateProvider(string providerId, Action<JsonObject> mutate)
    {
        var path = ResolveConfigPath();
        lock (FileLock)
        {
            JsonObject root;
            if (File.Exists(path))
            {
                root = JsonNode.Parse(File.ReadAllText(path))?.AsObject() ?? new JsonObject();
            }
            else
            {
                root = new JsonObject { ["version"] = 1 };
            }

            var providers = root["providers"] as JsonArray;
            if (providers == null)
            {
                providers = new JsonArray();
                root["providers"] = providers;
            }

            JsonObject? target = null;
            foreach (var item in providers)
            {
                if (item is JsonObject obj && string.Equals(obj["id"]?.GetValue<string>(), providerId, StringComparison.OrdinalIgnoreCase))
                {
                    target = obj;
                    break;
                }
            }

            if (target == null)
            {
                target = new JsonObject { ["id"] = providerId };
                providers.Add(target);
            }

            mutate(target);

            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, root.ToJsonString(WriteOptions));
            File.Move(tmp, path, overwrite: true);
        }
    }

    private static ProviderCatalogEntry ApplyConfig(ProviderCatalogEntry template, ProviderConfigSlice? cfg)
    {
        var accent = NativeHttp.CleanTrim(cfg?.AccentColor);
        return new ProviderCatalogEntry
        {
            Provider = template.Provider,
            CliName = template.CliName,
            DisplayName = template.DisplayName,
            ShortDisplayName = template.ShortDisplayName,
            Enabled = cfg?.Enabled ?? template.DefaultEnabled,
            DefaultEnabled = template.DefaultEnabled,
            Color = accent ?? template.Color,
            DefaultColor = template.DefaultColor ?? template.Color,
            AccentColorOverridden = accent != null,
            ProgressUsesBrandColor = template.ProgressUsesBrandColor,
            IconResourceName = template.IconResourceName,
            SessionLabel = template.SessionLabel,
            WeeklyLabel = template.WeeklyLabel,
            OpusLabel = template.OpusLabel,
            SupportsOpus = template.SupportsOpus,
            SupportsCredits = template.SupportsCredits,
            BalanceOnly = template.BalanceOnly,
            SupportsTokenCost = template.SupportsTokenCost,
            SupportsAPIKey = template.SupportsAPIKey,
            ApiKeyConfigured = !string.IsNullOrEmpty(cfg?.ApiKey),
            WebSourceBlocked = template.WebSourceBlocked,
            ManualCookieSupported = template.ManualCookieSupported,
            ManualCookieConfigured = !string.IsNullOrEmpty(cfg?.CookieHeader),
            UsesAccountFallback = template.UsesAccountFallback,
            DashboardURL = template.DashboardURL,
            SubscriptionDashboardURL = template.SubscriptionDashboardURL,
            StatusPageURL = template.StatusPageURL,
            StatusLinkURL = template.StatusLinkURL,
            ChangelogURL = template.ChangelogURL,
        };
    }

    private static List<ProviderCatalogEntry> DefaultCatalogDefinitions() => new()
    {
        new ProviderCatalogEntry
        {
            Provider = "codex",
            CliName = "codex",
            DisplayName = "Codex",
            ShortDisplayName = "Codex",
            DefaultEnabled = true,
            Color = "#49A3B0",
            DefaultColor = "#49A3B0",
            IconResourceName = "ProviderIcon-codex",
            SessionLabel = "windows_quota_5h",
            WeeklyLabel = "Weekly",
            SupportsCredits = true,
            SupportsTokenCost = true,
            UsesAccountFallback = true,
            DashboardURL = "https://chatgpt.com/codex/settings/usage",
            StatusPageURL = "https://status.openai.com/",
            ChangelogURL = "https://github.com/openai/codex/releases",
        },
        new ProviderCatalogEntry
        {
            Provider = "antigravity",
            CliName = "antigravity",
            DisplayName = "Antigravity",
            ShortDisplayName = "Anti",
            Color = "#60BA7E",
            DefaultColor = "#60BA7E",
            IconResourceName = "ProviderIcon-antigravity",
            SessionLabel = "Gemini Models",
            WeeklyLabel = "Claude and GPT",
            SupportsTokenCost = true,
            StatusLinkURL = "https://www.google.com/appsstatus/dashboard/products/npdyhgECDJ6tB66MxXyo/history",
        },
        new ProviderCatalogEntry
        {
            Provider = "cursor",
            CliName = "cursor",
            DisplayName = "Cursor",
            ShortDisplayName = "Cursor",
            Color = "#00BFA5",
            DefaultColor = "#00BFA5",
            IconResourceName = "ProviderIcon-cursor",
            SessionLabel = "Plan",
            WeeklyLabel = "On-Demand",
            SupportsTokenCost = true,
            ManualCookieSupported = true,
            DashboardURL = "https://cursor.com/dashboard?tab=usage",
            StatusPageURL = "https://status.cursor.com/",
        },
        new ProviderCatalogEntry
        {
            Provider = "deepseek",
            CliName = "deepseek",
            DisplayName = "DeepSeek",
            ShortDisplayName = "DeepSeek",
            Color = "#527DF0",
            DefaultColor = "#527DF0",
            IconResourceName = "ProviderIcon-deepseek",
            SessionLabel = "Balance",
            WeeklyLabel = "Balance",
            BalanceOnly = true,
            SupportsTokenCost = true,
            SupportsAPIKey = true,
            DashboardURL = "https://platform.deepseek.com/usage",
            StatusLinkURL = "https://status.deepseek.com",
        },
        new ProviderCatalogEntry
        {
            Provider = "dsh",
            CliName = "dsh",
            DisplayName = "DeepSeek Harness",
            ShortDisplayName = "dsh",
            Color = "#4F6DF5",
            DefaultColor = "#4F6DF5",
            IconResourceName = "ProviderIcon-deepseek",
            SessionLabel = "Balance",
            WeeklyLabel = "Balance",
            BalanceOnly = true,
            SupportsTokenCost = true,
            DashboardURL = "https://platform.deepseek.com/usage",
        },
        new ProviderCatalogEntry
        {
            Provider = "claude",
            CliName = "claude",
            DisplayName = "Claude",
            ShortDisplayName = "Claude",
            Color = "#D97757",
            DefaultColor = "#D97757",
            IconResourceName = "ProviderIcon-claude",
            SessionLabel = "Session",
            WeeklyLabel = "Weekly",
            OpusLabel = "Sonnet",
            SupportsOpus = true,
            SupportsTokenCost = true,
            ManualCookieSupported = true,
            DashboardURL = "https://claude.ai/settings/usage",
            StatusPageURL = "https://status.anthropic.com/",
        },
        new ProviderCatalogEntry
        {
            Provider = "gemini",
            CliName = "gemini",
            DisplayName = "Gemini",
            ShortDisplayName = "Gemini",
            Color = "#AB87EA",
            DefaultColor = "#AB87EA",
            IconResourceName = "ProviderIcon-gemini",
            SessionLabel = "Pro",
            WeeklyLabel = "Flash",
            DashboardURL = "https://aistudio.google.com/",
        },
        new ProviderCatalogEntry
        {
            Provider = "copilot",
            CliName = "copilot",
            DisplayName = "Copilot",
            ShortDisplayName = "Copilot",
            Color = "#A855F7",
            DefaultColor = "#A855F7",
            IconResourceName = "ProviderIcon-copilot",
            SessionLabel = "Premium",
            WeeklyLabel = "Chat",
            SupportsAPIKey = true,
            DashboardURL = "https://github.com/settings/copilot",
            StatusPageURL = "https://www.githubstatus.com/",
        },
        new ProviderCatalogEntry
        {
            Provider = "openrouter",
            CliName = "openrouter",
            DisplayName = "OpenRouter",
            ShortDisplayName = "OpenRouter",
            Color = "#6467F2",
            DefaultColor = "#6467F2",
            IconResourceName = "ProviderIcon-openrouter",
            SessionLabel = "Credits",
            WeeklyLabel = "Limit",
            SupportsAPIKey = true,
            DashboardURL = "https://openrouter.ai/activity",
        },
        new ProviderCatalogEntry
        {
            Provider = "kimi",
            CliName = "kimi",
            DisplayName = "Kimi",
            ShortDisplayName = "Kimi",
            Color = "#3B82F6",
            DefaultColor = "#3B82F6",
            IconResourceName = "ProviderIcon-kimi",
            SessionLabel = "Session",
            WeeklyLabel = "Weekly",
            SupportsAPIKey = true,
            DashboardURL = "https://platform.moonshot.cn/console/account",
        },
        new ProviderCatalogEntry
        {
            Provider = "minimax",
            CliName = "minimax",
            DisplayName = "MiniMax",
            ShortDisplayName = "MiniMax",
            Color = "#F97316",
            DefaultColor = "#F97316",
            IconResourceName = "ProviderIcon-minimax",
            SessionLabel = "Session",
            WeeklyLabel = "Weekly",
            SupportsAPIKey = true,
        },
        new ProviderCatalogEntry
        {
            Provider = "zai",
            CliName = "zai",
            DisplayName = "z.ai",
            ShortDisplayName = "z.ai",
            Color = "#EC4899",
            DefaultColor = "#EC4899",
            IconResourceName = "ProviderIcon-zai",
            SessionLabel = "Session",
            WeeklyLabel = "Weekly",
            SupportsAPIKey = true,
        },
    };
}
