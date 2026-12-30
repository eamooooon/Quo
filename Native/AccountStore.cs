using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodexBar.Windows.Native;

/// Multi-account credential store persisted at `%APPDATA%\CodexBar\accounts.json`.
/// Switching accounts in CodexBar only changes which account CodexBar views — it never overwrites `~/.codex/auth.json`.
public sealed class AccountStore
{
    private static readonly object FileLock = new();
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public sealed class ProviderAccount
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Provider { get; set; } = "";
        public string? Label { get; set; }
        public string? Email { get; set; }
        public string? AccountId { get; set; }
        public List<string>? AliasAccountIds { get; set; }
        public DateTimeOffset AddedAt { get; set; } = DateTimeOffset.UtcNow;

        // Provider-specific credential payloads
        public CodexAuthData? CodexAuth { get; set; }
        public AntigravityApiClient.OAuthCredentials? AntigravityCreds { get; set; }
        public string? ApiKey { get; set; }
        public string? CookieHeader { get; set; }

        [JsonIgnore]
        public string DisplayName
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(this.Label))
                {
                    return this.Label.Trim();
                }
                if (!string.IsNullOrWhiteSpace(this.Email))
                {
                    return this.Email.Trim();
                }
                if (!string.IsNullOrWhiteSpace(this.AccountId))
                {
                    return this.AccountId.Length > 12 ? this.AccountId[..12] : this.AccountId;
                }
                return this.Id.Length > 8 ? this.Id[..8] : this.Id;
            }
        }

        [JsonIgnore]
        public string? MaskedApiKey
        {
            get
            {
                var k = this.ApiKey?.Trim();
                if (string.IsNullOrEmpty(k))
                {
                    return null;
                }
                if (k.Length <= 8)
                {
                    return "••••" + k[^Math.Min(4, k.Length)..];
                }
                var prefix = k.StartsWith("sk-", StringComparison.OrdinalIgnoreCase) ? k[..3] : k[..3];
                return $"{prefix}••••{k[^4..]}";
            }
        }

        [JsonIgnore]
        public string ShortLabel
        {
            get
            {
                var name = this.DisplayName;
                var at = name.IndexOf('@');
                if (at > 0)
                {
                    name = name[..at];
                }
                return name.Length > 12 ? name[..11] + "…" : name;
            }
        }
    }

    public sealed class CodexAuthData
    {
        public string AccessToken { get; set; } = "";
        public string RefreshToken { get; set; } = "";
        public string? IdToken { get; set; }
        public string? AccountId { get; set; }
        public DateTimeOffset? LastRefresh { get; set; }
    }

    private sealed class AccountFile
    {
        public int Version { get; set; } = 1;
        public Dictionary<string, string> ActiveByProvider { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public List<ProviderAccount> Accounts { get; set; } = new();
    }

    private AccountFile data = new();

    public sealed class CodexSwitchPoint
    {
        public long AtMs { get; set; }
        public string AccountId { get; set; } = "";
    }

    private static readonly object TimelineLock = new();
    private static string TimelineFilePath => Path.Combine(AppSettings.Directory, "cache", "codex-account-timeline.json");

    public static IReadOnlyList<CodexSwitchPoint> LoadCodexSwitchTimeline()
    {
        lock (TimelineLock)
        {
            if (!File.Exists(TimelineFilePath))
            {
                return Array.Empty<CodexSwitchPoint>();
            }
            try
            {
                return JsonSerializer.Deserialize<List<CodexSwitchPoint>>(File.ReadAllText(TimelineFilePath), NativeHttp.JsonOptions)
                    ?? new List<CodexSwitchPoint>();
            }
            catch
            {
                return Array.Empty<CodexSwitchPoint>();
            }
        }
    }

    public static void RecordCodexActiveAccount(string? accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId))
        {
            return;
        }
        var trimmed = accountId.Trim();
        lock (TimelineLock)
        {
            var list = new List<CodexSwitchPoint>();
            if (File.Exists(TimelineFilePath))
            {
                try
                {
                    list = JsonSerializer.Deserialize<List<CodexSwitchPoint>>(File.ReadAllText(TimelineFilePath), NativeHttp.JsonOptions)
                        ?? new List<CodexSwitchPoint>();
                }
                catch
                {
                }
            }
            if (list.Count > 0 && string.Equals(list[^1].AccountId, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            list.Add(new CodexSwitchPoint
            {
                AtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                AccountId = trimmed,
            });
            if (list.Count > 500)
            {
                list.RemoveRange(0, list.Count - 500);
            }
            try
            {
                var dir = Path.GetDirectoryName(TimelineFilePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                var tmp = TimelineFilePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(list, WriteOptions));
                File.Move(tmp, TimelineFilePath, overwrite: true);
            }
            catch
            {
            }
        }
    }

    public static string FilePath => Path.Combine(AppSettings.Directory, "accounts.json");

    public AccountStore()
    {
        this.Load();
    }

    private void Load()
    {
        lock (FileLock)
        {
            if (File.Exists(FilePath))
            {
                try
                {
                    this.data = JsonSerializer.Deserialize<AccountFile>(File.ReadAllText(FilePath), NativeHttp.JsonOptions)
                        ?? new AccountFile();
                }
                catch
                {
                    this.data = new AccountFile();
                }
            }
        }
    }

    private void SaveUnlocked()
    {
        var dir = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this.data, WriteOptions));
        File.Move(tmp, FilePath, overwrite: true);
    }

    public IReadOnlyList<ProviderAccount> GetAccounts(string provider)
    {
        lock (FileLock)
        {
            return this.data.Accounts
                .Where(a => string.Equals(a.Provider, provider, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
    }

    public string? GetActiveAccountId(string provider)
    {
        lock (FileLock)
        {
            if (this.data.ActiveByProvider.TryGetValue(provider, out var id)
                && this.data.Accounts.Any(a => a.Id == id && string.Equals(a.Provider, provider, StringComparison.OrdinalIgnoreCase)))
            {
                return id;
            }
            var first = this.data.Accounts.FirstOrDefault(a => string.Equals(a.Provider, provider, StringComparison.OrdinalIgnoreCase));
            return first?.Id;
        }
    }

    public ProviderAccount? GetActiveAccount(string provider)
    {
        lock (FileLock)
        {
            var id = this.GetActiveAccountId(provider);
            return id == null ? null : this.data.Accounts.FirstOrDefault(a => a.Id == id);
        }
    }

    public bool SetActiveAccount(string provider, string accountId)
    {
        lock (FileLock)
        {
            var exists = this.data.Accounts.Any(a =>
                a.Id == accountId && string.Equals(a.Provider, provider, StringComparison.OrdinalIgnoreCase));
            if (!exists)
            {
                return false;
            }
            this.data.ActiveByProvider[provider] = accountId;
            this.SaveUnlocked();
            return true;
        }
    }

    public ProviderAccount UpsertAccount(ProviderAccount account, bool makeActive = true)
    {
        lock (FileLock)
        {
            ProviderAccount? existing = null;
            if (!string.IsNullOrEmpty(account.Email))
            {
                existing = this.data.Accounts.FirstOrDefault(a =>
                    string.Equals(a.Provider, account.Provider, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(a.Email, account.Email, StringComparison.OrdinalIgnoreCase));
            }
            if (existing == null && !string.IsNullOrEmpty(account.AccountId))
            {
                existing = this.data.Accounts.FirstOrDefault(a =>
                    string.Equals(a.Provider, account.Provider, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(a.AccountId, account.AccountId, StringComparison.OrdinalIgnoreCase));
            }
            if (existing == null && !string.IsNullOrEmpty(account.ApiKey))
            {
                existing = this.data.Accounts.FirstOrDefault(a =>
                    string.Equals(a.Provider, account.Provider, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(a.ApiKey, account.ApiKey, StringComparison.Ordinal));
            }
            if (existing == null)
            {
                existing = this.data.Accounts.FirstOrDefault(a => a.Id == account.Id);
            }

            if (existing != null)
            {
                if (!string.IsNullOrWhiteSpace(account.Label)) existing.Label = account.Label;
                if (!string.IsNullOrWhiteSpace(account.Email)) existing.Email = account.Email;
                if (!string.IsNullOrWhiteSpace(account.AccountId)) existing.AccountId = account.AccountId;
                if (account.CodexAuth != null) existing.CodexAuth = account.CodexAuth;
                if (account.AntigravityCreds != null) existing.AntigravityCreds = account.AntigravityCreds;
                if (account.ApiKey != null) existing.ApiKey = account.ApiKey;
                if (account.CookieHeader != null) existing.CookieHeader = account.CookieHeader;
                account = existing;
            }
            else
            {
                this.data.Accounts.Add(account);
            }

            if (makeActive || !this.data.ActiveByProvider.ContainsKey(account.Provider))
            {
                this.data.ActiveByProvider[account.Provider] = account.Id;
            }
            this.SaveUnlocked();
            return account;
        }
    }

    public void UpdateAccountCredentials(string accountId, Action<ProviderAccount> mutate)
    {
        lock (FileLock)
        {
            var target = this.data.Accounts.FirstOrDefault(a => a.Id == accountId);
            if (target == null)
            {
                return;
            }
            mutate(target);
            this.SaveUnlocked();
        }
    }

    public bool RenameAccount(string provider, string accountId, string newLabel)
    {
        lock (FileLock)
        {
            var target = this.data.Accounts.FirstOrDefault(a =>
                a.Id == accountId && string.Equals(a.Provider, provider, StringComparison.OrdinalIgnoreCase));
            if (target == null)
            {
                return false;
            }
            var trimmed = newLabel?.Trim();
            target.Label = string.IsNullOrEmpty(trimmed) ? null : trimmed;
            this.SaveUnlocked();
            return true;
        }
    }

    public bool ReorderAccounts(string provider, IReadOnlyList<string> orderedIds)
    {
        lock (FileLock)
        {
            var providerAccounts = this.data.Accounts
                .Where(a => string.Equals(a.Provider, provider, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (providerAccounts.Count < 2)
            {
                return false;
            }
            var byId = providerAccounts.ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);
            var reordered = new List<ProviderAccount>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var id in orderedIds)
            {
                if (seen.Add(id) && byId.TryGetValue(id, out var acc))
                {
                    reordered.Add(acc);
                }
            }
            foreach (var acc in providerAccounts)
            {
                if (seen.Add(acc.Id))
                {
                    reordered.Add(acc);
                }
            }
            // Replace provider's accounts in-place in their new order while preserving other providers.
            var others = this.data.Accounts
                .Where(a => !string.Equals(a.Provider, provider, StringComparison.OrdinalIgnoreCase))
                .ToList();
            others.AddRange(reordered);
            this.data.Accounts = others;
            this.SaveUnlocked();
            return true;
        }
    }

    public bool RemoveAccount(string provider, string accountId)
    {
        lock (FileLock)
        {
            var removed = this.data.Accounts.RemoveAll(a =>
                a.Id == accountId && string.Equals(a.Provider, provider, StringComparison.OrdinalIgnoreCase));
            if (removed == 0)
            {
                return false;
            }
            if (this.data.ActiveByProvider.TryGetValue(provider, out var activeId) && activeId == accountId)
            {
                var next = this.data.Accounts.FirstOrDefault(a => string.Equals(a.Provider, provider, StringComparison.OrdinalIgnoreCase));
                if (next != null)
                {
                    this.data.ActiveByProvider[provider] = next.Id;
                }
                else
                {
                    this.data.ActiveByProvider.Remove(provider);
                }
            }
            this.SaveUnlocked();
            return true;
        }
    }

    /// Imports existing single-account credentials from disk on first launch (or picks up a newly logged-in Codex CLI account).
    public void EnsureSeededFromDisk(NativeConfigStore configStore)
    {
        // 1. Codex: always check ~/.codex/auth.json; if it contains a new account not yet in AccountStore, silently record it.
        var cliCodex = CodexApiClient.ReadDiskAuth();
        if (cliCodex != null && !string.IsNullOrEmpty(cliCodex.AccessToken))
        {
            RecordCodexActiveAccount(cliCodex.AccountId);
            var email = NativeHttp.ReadJwtString(cliCodex.IdToken, "email")
                ?? NativeHttp.ReadJwtString(cliCodex.AccessToken, "email");
            var existing = this.GetAccounts("codex");
            var alreadyExists = existing.Any(a =>
                (!string.IsNullOrEmpty(cliCodex.AccountId) && string.Equals(a.AccountId, cliCodex.AccountId, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrEmpty(email) && string.Equals(a.Email, email, StringComparison.OrdinalIgnoreCase)));

            if (!alreadyExists)
            {
                this.UpsertAccount(new ProviderAccount
                {
                    Provider = "codex",
                    Email = email,
                    AccountId = cliCodex.AccountId,
                    CodexAuth = new CodexAuthData
                    {
                        AccessToken = cliCodex.AccessToken,
                        RefreshToken = cliCodex.RefreshToken,
                        IdToken = cliCodex.IdToken,
                        AccountId = cliCodex.AccountId,
                        LastRefresh = cliCodex.LastRefresh,
                    },
                }, makeActive: existing.Count == 0);
            }
        }

        // 2. Antigravity: seed from ~/.codexbar/antigravity/oauth_creds.json when no account is stored yet.
        if (this.GetAccounts("antigravity").Count == 0)
        {
            var creds = AntigravityApiClient.LoadCredentials();
            if (creds != null && !string.IsNullOrWhiteSpace(creds.AccessToken))
            {
                var email = NativeHttp.ReadJwtString(creds.IdToken, "email") ?? creds.Email;
                this.UpsertAccount(new ProviderAccount
                {
                    Provider = "antigravity",
                    Email = email,
                    AntigravityCreds = creds,
                }, makeActive: true);
            }
        }

        // 3. DeepSeek & other API-key providers: seed from config.json / env / ~/.deepseek when no account is stored yet.
        if (this.GetAccounts("deepseek").Count == 0)
        {
            var key = DeepSeekApiClient.ResolveDefaultApiKey(configStore);
            if (!string.IsNullOrEmpty(key))
            {
                this.UpsertAccount(new ProviderAccount
                {
                    Provider = "deepseek",
                    Label = "Default",
                    ApiKey = key,
                }, makeActive: true);
            }
        }
        foreach (var apiProvider in new[] { "openrouter", "kimi", "minimax", "zai", "copilot" })
        {
            if (this.GetAccounts(apiProvider).Count == 0)
            {
                var key = configStore.GetApiKey(apiProvider);
                if (!string.IsNullOrEmpty(key))
                {
                    this.UpsertAccount(new ProviderAccount
                    {
                        Provider = apiProvider,
                        Label = "Default",
                        ApiKey = key,
                    }, makeActive: true);
                }
            }
        }
    }

    /// Explicitly imports the current ~/.codex/auth.json account and makes it active.
    public ProviderAccount? ImportCurrentCodexCliAccount()
    {
        var cliCodex = CodexApiClient.ReadDiskAuth();
        if (cliCodex == null || string.IsNullOrEmpty(cliCodex.AccessToken))
        {
            return null;
        }
        var email = NativeHttp.ReadJwtString(cliCodex.IdToken, "email")
            ?? NativeHttp.ReadJwtString(cliCodex.AccessToken, "email");
        return this.UpsertAccount(new ProviderAccount
        {
            Provider = "codex",
            Email = email,
            AccountId = cliCodex.AccountId,
            CodexAuth = new CodexAuthData
            {
                AccessToken = cliCodex.AccessToken,
                RefreshToken = cliCodex.RefreshToken,
                IdToken = cliCodex.IdToken,
                AccountId = cliCodex.AccountId,
                LastRefresh = cliCodex.LastRefresh,
            },
        }, makeActive: true);
    }

    /// Saves the current `~/.codex/auth.json` credentials into AccountStore without changing the active viewed account.
    public ProviderAccount? SyncCurrentDiskCodexAccount()
    {
        var cliCodex = CodexApiClient.ReadDiskAuth();
        if (cliCodex == null || string.IsNullOrEmpty(cliCodex.AccessToken))
        {
            return null;
        }
        var email = NativeHttp.ReadJwtString(cliCodex.IdToken, "email")
            ?? NativeHttp.ReadJwtString(cliCodex.AccessToken, "email");
        return this.UpsertAccount(new ProviderAccount
        {
            Provider = "codex",
            Email = email,
            AccountId = cliCodex.AccountId,
            CodexAuth = new CodexAuthData
            {
                AccessToken = cliCodex.AccessToken,
                RefreshToken = cliCodex.RefreshToken,
                IdToken = cliCodex.IdToken,
                AccountId = cliCodex.AccountId,
                LastRefresh = cliCodex.LastRefresh,
            },
        }, makeActive: false);
    }

    /// Returns the AccountStore ID matching the account currently signed in at `~/.codex/auth.json`, if any.
    public string? GetDiskCodexAccountId()
    {
        var cliCodex = CodexApiClient.ReadDiskAuth();
        if (cliCodex == null || string.IsNullOrEmpty(cliCodex.AccessToken))
        {
            return null;
        }
        var email = NativeHttp.ReadJwtString(cliCodex.IdToken, "email")
            ?? NativeHttp.ReadJwtString(cliCodex.AccessToken, "email");
        lock (FileLock)
        {
            var codexAccounts = this.data.Accounts
                .Where(a => string.Equals(a.Provider, "codex", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (!string.IsNullOrEmpty(cliCodex.AccountId))
            {
                var byAcc = codexAccounts.FirstOrDefault(a =>
                    string.Equals(a.AccountId, cliCodex.AccountId, StringComparison.OrdinalIgnoreCase));
                if (byAcc != null) return byAcc.Id;
            }
            if (!string.IsNullOrEmpty(email))
            {
                var byEmail = codexAccounts.FirstOrDefault(a =>
                    string.Equals(a.Email, email, StringComparison.OrdinalIgnoreCase));
                if (byEmail != null) return byEmail.Id;
            }
            return null;
        }
    }

    /// Switches `~/.codex/auth.json` to the specified stored Codex account (backing up the current disk tokens first).
    public bool SwitchCodexCliLogin(string accountId, out string? error)
    {
        this.SyncCurrentDiskCodexAccount();
        ProviderAccount? target;
        lock (FileLock)
        {
            target = this.data.Accounts.FirstOrDefault(a =>
                a.Id == accountId && string.Equals(a.Provider, "codex", StringComparison.OrdinalIgnoreCase));
        }
        if (target?.CodexAuth == null || string.IsNullOrWhiteSpace(target.CodexAuth.AccessToken))
        {
            error = "Selected Codex account has no stored credentials.";
            return false;
        }
        if (!CodexApiClient.WriteDiskAuth(target.CodexAuth, out error))
        {
            return false;
        }
        RecordCodexActiveAccount(target.AccountId ?? target.CodexAuth.AccountId);
        this.SetActiveAccount("codex", target.Id);
        return true;
    }
}
