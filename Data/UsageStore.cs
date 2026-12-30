using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using CodexBar.Windows.Native;

namespace CodexBar.Windows.Data;

/// Owns provider state for the tray/menu, refreshed natively in-process. Failed refreshes keep the previous
/// snapshot and mark it stale, matching the Mac `UsageStore` behavior.
public sealed class UsageStore
{
    private static readonly TimeSpan UsageTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan CostTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan CostCacheLifetime = TimeSpan.FromMinutes(5);

    private readonly AppSettings settings;
    private readonly Dispatcher dispatcher;
    private readonly NativeConfigStore configStore = new();
    private readonly AccountStore accounts = new();
    private readonly CodexApiClient codexApi = new();
    private readonly AntigravityApiClient antigravityApi = new();
    private readonly CursorApiClient cursorApi;
    private readonly DeepSeekApiClient deepSeekApi;
    private readonly ApiKeyProvidersClient apiKeyProviders;
    private readonly OAuthProvidersClient oauthProviders;
    private readonly CodexLocalScanner codexScanner = new();
    private readonly AntigravityLocalScanner antigravityScanner = new();
    private readonly DeepSeekLocalScanner deepSeekScanner = new();
    private readonly AiHotResetClient resetNews = new();
    private readonly Dictionary<string, ProviderPayload> accountPayloads = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim usageGate = new(1, 1);
    private readonly SemaphoreSlim costGate = new(1, 1);
    private readonly SemaphoreSlim resetNewsGate = new(1, 1);
    private DispatcherTimer? timer;
    private DispatcherTimer? resetWatchTimer;
    private bool powerHookRegistered;

    public UsageStore(AppSettings settings, Dispatcher dispatcher)
    {
        this.settings = settings;
        this.dispatcher = dispatcher;
        this.cursorApi = new CursorApiClient(this.configStore);
        this.deepSeekApi = new DeepSeekApiClient(this.configStore);
        this.apiKeyProviders = new ApiKeyProvidersClient(this.configStore);
        this.oauthProviders = new OAuthProvidersClient(this.configStore);
        this.accounts.EnsureSeededFromDisk(this.configStore);
        this.LoadDiskCache();
        this.RegisterPowerResumeHook();
    }

    private void RegisterPowerResumeHook()
    {
        if (this.powerHookRegistered)
        {
            return;
        }
        this.powerHookRegistered = true;
        Microsoft.Win32.SystemEvents.PowerModeChanged += (_, args) =>
        {
            if (args.Mode == Microsoft.Win32.PowerModes.Resume)
            {
                // Re-arm periodic timer and trigger a refresh shortly after waking from sleep.
                this.dispatcher.BeginInvoke(() =>
                {
                    this.StartTimer();
                    _ = this.RefreshAsync();
                });
            }
        };
    }

    public event Action? Changed;

    public event Action<IReadOnlyList<AiHotResetClient.ResetEvent>>? ResetNewsDiscovered;

    public bool IsRefreshingResetNews { get; private set; }

    public AiHotResetClient.ProviderFeed? ResetFeed(string provider) => this.resetNews.GetFeed(provider);

    public AiHotResetClient.ResetEvent? ActiveResetBanner(string provider) =>
        this.settings.ResetWatchEnabled ? this.resetNews.GetActiveBannerEvent(provider) : null;

    public void StartResetWatchTimer()
    {
        this.resetWatchTimer?.Stop();
        this.resetWatchTimer = null;
        if (!this.settings.ResetWatchEnabled || this.settings.ResetWatchIntervalMinutes <= 0)
        {
            return;
        }
        var mins = Math.Clamp(this.settings.ResetWatchIntervalMinutes, 5, 120);
        this.resetWatchTimer = new DispatcherTimer(DispatcherPriority.Background, this.dispatcher)
        {
            Interval = TimeSpan.FromMinutes(mins),
        };
        this.resetWatchTimer.Tick += async (_, _) =>
        {
            try
            {
                await this.RefreshResetNewsAsync();
            }
            catch (Exception ex)
            {
                App.Log(ex);
            }
        };
        this.resetWatchTimer.Start();
    }

    public async Task RefreshResetNewsAsync()
    {
        if (!await this.resetNewsGate.WaitAsync(0))
        {
            return;
        }
        try
        {
            this.IsRefreshingResetNews = true;
            this.NotifyChanged();
            var enabled = this.EnabledProviders().Select(e => e.Provider).ToList();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var newlyFound = await this.resetNews.RefreshAsync(enabled, cts.Token);
            if (newlyFound.Count > 0)
            {
                if (this.dispatcher.CheckAccess())
                {
                    this.ResetNewsDiscovered?.Invoke(newlyFound);
                }
                else
                {
                    _ = this.dispatcher.BeginInvoke(() => this.ResetNewsDiscovered?.Invoke(newlyFound));
                }
            }
        }
        catch (Exception ex)
        {
            App.Log(ex);
        }
        finally
        {
            this.IsRefreshingResetNews = false;
            this.resetNewsGate.Release();
            this.NotifyChanged();
        }
    }

    public IReadOnlyList<ProviderCatalogEntry> Catalog { get; private set; } = Array.Empty<ProviderCatalogEntry>();

    public Dictionary<string, ProviderPayload> Payloads { get; } = new();

    public Dictionary<string, CostPayload> Costs { get; } = new();

    public Dictionary<string, string> Errors { get; } = new();

    public HashSet<string> StaleProviders { get; } = new();

    public string? CatalogError { get; private set; }

    public string? CostError { get; private set; }

    public DateTimeOffset? LastRefresh { get; private set; }

    public DateTimeOffset? LastCostRefresh { get; private set; }

    public bool IsRefreshing { get; private set; }

    public bool IsRefreshingCost { get; private set; }

    public bool IsRefreshingAllAccounts { get; private set; }

    public IReadOnlyList<ProviderCatalogEntry> EnabledProviders() =>
        this.Catalog.Where(entry => entry.Enabled).ToList();

    public ProviderCatalogEntry? Entry(string provider) =>
        this.Catalog.FirstOrDefault(entry => entry.Provider == provider);

    public ProviderPayload? Payload(string provider) =>
        this.Payloads.TryGetValue(provider, out var payload) ? payload : null;

    public CostPayload? Cost(string provider) =>
        this.Costs.TryGetValue(provider, out var cost) ? cost : null;

    public string SelectedDeepSeekKeyId { get; private set; } = "all";

    public void SelectDeepSeekKey(string keyId)
    {
        var normalized = string.IsNullOrWhiteSpace(keyId) ? "all" : keyId;
        if (string.Equals(this.SelectedDeepSeekKeyId, normalized, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        this.SelectedDeepSeekKeyId = normalized;
        if (normalized.StartsWith("acc:", StringComparison.OrdinalIgnoreCase))
        {
            var accId = normalized[4..];
            if (this.accounts.SetActiveAccount("deepseek", accId))
            {
                _ = this.RefreshSingleProviderAsync("deepseek");
            }
        }
        this.NotifyChanged();
    }

    public CostPayload? EffectiveCost(string provider)
    {
        var cost = this.Cost(provider);
        if (cost == null || provider != "deepseek" || string.Equals(this.SelectedDeepSeekKeyId, "all", StringComparison.OrdinalIgnoreCase))
        {
            return cost;
        }
        if (this.SelectedDeepSeekKeyId.StartsWith("acc:", StringComparison.OrdinalIgnoreCase))
        {
            var accId = this.SelectedDeepSeekKeyId[4..];
            var acc = this.accounts.GetAccounts("deepseek").FirstOrDefault(a => string.Equals(a.Id, accId, StringComparison.OrdinalIgnoreCase));
            if (acc != null && cost.KeyBreakdowns is { Count: > 0 } && acc.ApiKey is { Length: >= 4 } rawKey)
            {
                var suffix = rawKey.Trim()[^4..];
                var matched = cost.KeyBreakdowns.FirstOrDefault(k =>
                    !string.IsNullOrEmpty(k.SensitiveId) && k.SensitiveId.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
                if (matched != null)
                {
                    return ProjectKeyCost(cost, matched);
                }
            }
            if (!this.HasDeepSeekPlatformToken)
            {
                return this.deepSeekApi.BuildLocalCostSnapshot(acc);
            }
            // Platform token is active, and this local key has zero usage in the 30d window.
            return new CostPayload
            {
                Provider = cost.Provider,
                Source = cost.Source,
                UpdatedAt = cost.UpdatedAt,
                CurrencyCode = cost.CurrencyCode,
                SessionTokens = 0,
                SessionCostUSD = 0,
                HistoryDays = cost.HistoryDays,
                HistoryLabel = cost.HistoryLabel,
                Last30DaysTokens = 0,
                Last30DaysCostUSD = 0,
                Daily = new List<CostDailyEntry>(),
                KeyBreakdowns = cost.KeyBreakdowns,
            };
        }
        var key = cost.KeyBreakdowns?.FirstOrDefault(k => string.Equals(k.KeyId, this.SelectedDeepSeekKeyId, StringComparison.OrdinalIgnoreCase));
        return key == null ? cost : ProjectKeyCost(cost, key);
    }

    private static CostPayload ProjectKeyCost(CostPayload cost, CostKeyBreakdown key) => new()
    {
        Provider = cost.Provider,
        Source = cost.Source,
        UpdatedAt = cost.UpdatedAt,
        CurrencyCode = cost.CurrencyCode,
        SessionTokens = key.TodayTokens,
        SessionCostUSD = key.TodayCost,
        HistoryDays = cost.HistoryDays,
        HistoryLabel = cost.HistoryLabel,
        Last30DaysTokens = key.TotalTokens,
        Last30DaysCostUSD = key.TotalCost,
        Daily = key.Daily,
        KeyBreakdowns = cost.KeyBreakdowns,
    };

    public string? Error(string provider) => this.Errors.TryGetValue(provider, out var error) ? error : null;

    public bool IsStale(string provider) => this.StaleProviders.Contains(provider);

    public void StartTimer()
    {
        this.timer?.Stop();
        var interval = this.settings.RefreshInterval;
        if (interval == null)
        {
            this.timer = null;
            return;
        }
        this.timer = new DispatcherTimer(DispatcherPriority.Normal, this.dispatcher) { Interval = interval.Value };
        this.timer.Tick += async (_, _) =>
        {
            try
            {
                await this.RefreshAsync();
            }
            catch (Exception error)
            {
                App.Log(error);
            }
        };
        this.timer.Start();
    }

    public Task LoadCatalogAsync()
    {
        try
        {
            this.Catalog = this.configStore.BuildCatalog();
            this.CatalogError = null;
        }
        catch (Exception error)
        {
            this.CatalogError = error.Message;
        }
        this.NotifyChanged();
        return Task.CompletedTask;
    }

    private static readonly TimeSpan TransientRetryDelay = TimeSpan.FromSeconds(20);
    private DispatcherTimer? retryTimer;

    /// Windows Foundation reports transport failures as bare NSURLErrorDomain codes; keep them readable.
    public static string FriendlyError(string message)
    {
        // A proxy or CDN challenge answers with an HTML page; show the status line, not the markup.
        var html = System.Text.RegularExpressions.Regex.Match(message, @"^(.*?\b\d{3})\b[^<]*<\s*(!doctype|html)", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline);
        if (html.Success)
        {
            return $"{html.Groups[1].Value.Trim().TrimEnd(':')}: {Localization.L("windows_error_html")}";
        }
        var match = System.Text.RegularExpressions.Regex.Match(message, @"NSURLErrorDomain error (-?\d+)");
        if (!match.Success)
        {
            if (message.Contains("schannel", StringComparison.OrdinalIgnoreCase)
                || message.Contains("SSL connection", StringComparison.OrdinalIgnoreCase))
            {
                return Localization.L("windows_error_tls");
            }
            return message;
        }
        var key = match.Groups[1].Value switch
        {
            "-1001" => "windows_error_timeout",
            "-1003" or "-1004" or "-1005" or "-1009" => "windows_error_offline",
            "-1200" or "-1202" or "-1206" => "windows_error_tls",
            _ => null,
        };
        if (key == null)
        {
            return message;
        }
        var operationIndex = message.IndexOf("The operation", StringComparison.Ordinal);
        var prefix = operationIndex > 0 ? message[..operationIndex].Trim() : "";
        return string.IsNullOrEmpty(prefix) ? Localization.L(key) : $"{prefix.TrimEnd(':')}: {Localization.L(key)}";
    }

    private static bool IsTransient(string message) =>
        System.Text.RegularExpressions.Regex.IsMatch(message, @"NSURLErrorDomain error -1(00[1-9]|20\d)|schannel|SSL connection|timed out|<\s*(!doctype|html)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// One quick retry after transient network failures; the regular interval still applies afterwards.
    private void ScheduleTransientRetry()
    {
        if (this.retryTimer != null)
        {
            return;
        }
        this.retryTimer = new DispatcherTimer(TransientRetryDelay, DispatcherPriority.Background, async (_, _) =>
        {
            this.retryTimer?.Stop();
            this.retryTimer = null;
            await this.RefreshAsync(includeCost: false, isRetry: true);
        }, this.dispatcher);
        this.retryTimer.Start();
    }

    public async Task RefreshAsync(bool includeCost = true, bool isRetry = false)
    {
        if (!await this.usageGate.WaitAsync(0))
        {
            return;
        }
        var transientFailure = false;
        try
        {
            this.IsRefreshing = true;
            this.NotifyChanged();
            if (this.Catalog.Count == 0)
            {
                await this.LoadCatalogAsync();
            }
            if (this.EnabledProviders().Count > 0)
            {
                await this.FetchUsageAsync();
            }
            this.LastRefresh = DateTimeOffset.Now;
            transientFailure = this.Errors.Values.Any(IsTransient);
            foreach (var key in this.Errors.Keys.ToList())
            {
                this.Errors[key] = FriendlyError(this.Errors[key]);
            }
        }
        catch (Exception error)
        {
            App.Log(error);
            this.MarkAllStale(FriendlyError(error.Message));
        }
        finally
        {
            this.IsRefreshing = false;
            this.usageGate.Release();
            this.NotifyChanged();
        }
        if (transientFailure && !isRetry)
        {
            this.ScheduleTransientRetry();
        }
        if (includeCost)
        {
            _ = this.RefreshCostAsync(force: false);
        }
    }

    /// Fetches enabled providers concurrently in-process via native C# clients.
    private async Task FetchUsageAsync()
    {
        this.accounts.EnsureSeededFromDisk(this.configStore);
        var enabled = this.EnabledProviders();
        var tasks = enabled.Select(entry => this.FetchNativeUsageSingleAsync(entry.Provider)).ToList();

        var results = await Task.WhenAll(tasks);
        foreach (var (payload, accountId) in results)
        {
            this.ApplyUsagePayload(payload, accountId);
        }
        this.SaveStateSnapshot();
    }

    private async Task<(ProviderPayload Payload, string? AccountId)> FetchNativeUsageSingleAsync(string provider)
    {
        var active = this.accounts.GetActiveAccount(provider);
        var payload = await this.FetchNativeUsageForAccountAsync(provider, active);
        return (payload, active?.Id);
    }

    private async Task<ProviderPayload> FetchNativeUsageForAccountAsync(string provider, AccountStore.ProviderAccount? account)
    {
        using var cts = new CancellationTokenSource(UsageTimeout);
        return provider switch
        {
            "codex" => await this.codexApi.FetchAsync(account, this.accounts, cts.Token),
            "antigravity" => await this.antigravityApi.FetchAsync(account, this.accounts, cts.Token),
            "cursor" => await this.cursorApi.FetchStatusAsync(account, cts.Token),
            "deepseek" => await this.deepSeekApi.FetchAsync(account, cts.Token, "deepseek"),
            "dsh" => await this.deepSeekApi.FetchAsync(account, cts.Token, "dsh"),
            "claude" => await this.oauthProviders.FetchClaudeAsync(cts.Token),
            "gemini" => await this.oauthProviders.FetchGeminiAsync(cts.Token),
            "copilot" => await this.oauthProviders.FetchCopilotAsync(account, cts.Token),
            "openrouter" => await this.apiKeyProviders.FetchOpenRouterAsync(account, cts.Token),
            "kimi" => await this.apiKeyProviders.FetchKimiAsync(account, cts.Token),
            "minimax" => await this.apiKeyProviders.FetchMiniMaxAsync(account, cts.Token),
            "zai" => await this.apiKeyProviders.FetchZaiAsync(account, cts.Token),
            _ => new ProviderPayload
            {
                Provider = provider,
                Error = new ProviderErrorPayload { Code = 1, Message = $"Provider '{provider}' is not yet supported in native mode." },
            },
        };
    }

    public ProviderPayload? PayloadForAccount(string provider, string accountId)
    {
        if (this.accountPayloads.TryGetValue($"{provider}:{accountId}", out var payload))
        {
            return payload;
        }
        if (string.Equals(this.accounts.GetActiveAccountId(provider), accountId, StringComparison.OrdinalIgnoreCase))
        {
            return this.Payload(provider);
        }
        return null;
    }

    public async Task RefreshAccountAsync(string provider, string accountId)
    {
        var acc = this.accounts.GetAccounts(provider).FirstOrDefault(a => string.Equals(a.Id, accountId, StringComparison.OrdinalIgnoreCase));
        if (acc == null)
        {
            return;
        }
        try
        {
            var payload = await this.FetchNativeUsageForAccountAsync(provider, acc);
            this.accountPayloads[$"{provider}:{acc.Id}"] = payload;
            if (string.Equals(this.accounts.GetActiveAccountId(provider), acc.Id, StringComparison.OrdinalIgnoreCase))
            {
                this.ApplyUsagePayload(payload, acc.Id);
            }
            this.SaveStateSnapshot();
            this.NotifyChanged();
        }
        catch (Exception ex)
        {
            App.Log(ex);
        }
    }

    public async Task RefreshAllAccountsAsync()
    {
        if (this.IsRefreshingAllAccounts)
        {
            return;
        }
        this.IsRefreshingAllAccounts = true;
        this.NotifyChanged();
        try
        {
            this.accounts.EnsureSeededFromDisk(this.configStore);
            var tasks = new List<Task<(string Provider, string AccountId, ProviderPayload Payload)>>();
            foreach (var entry in this.Catalog)
            {
                var accs = this.accounts.GetAccounts(entry.Provider);
                foreach (var acc in accs)
                {
                    var p = entry.Provider;
                    var a = acc;
                    tasks.Add(Task.Run(async () => (p, a.Id, await this.FetchNativeUsageForAccountAsync(p, a))));
                }
            }
            if (tasks.Count > 0)
            {
                var results = await Task.WhenAll(tasks);
                foreach (var (provider, accountId, payload) in results)
                {
                    this.accountPayloads[$"{provider}:{accountId}"] = payload;
                    if (string.Equals(this.accounts.GetActiveAccountId(provider), accountId, StringComparison.OrdinalIgnoreCase))
                    {
                        this.ApplyUsagePayload(payload, accountId);
                    }
                }
                this.SaveStateSnapshot();
            }
        }
        catch (Exception ex)
        {
            App.Log(ex);
        }
        finally
        {
            this.IsRefreshingAllAccounts = false;
            this.NotifyChanged();
        }
    }

    private void ApplyUsagePayload(ProviderPayload payload, string? accountId = null)
    {
        if (payload.Provider == "cli")
        {
            if (payload.Error != null)
            {
                this.MarkAllStale(payload.Error.Message);
            }
            return;
        }
        if (payload.Error != null && payload.Usage == null)
        {
            this.Errors[payload.Provider] = payload.Error.Message;
            if (this.Payloads.TryGetValue(payload.Provider, out var previous))
            {
                previous.Error = payload.Error;
                this.StaleProviders.Add(payload.Provider);
            }
            else
            {
                this.Payloads[payload.Provider] = payload;
            }
            return;
        }
        this.Payloads[payload.Provider] = payload;
        ResetHistoryStore.RecordFromPayload(payload, payload.Account ?? payload.Usage?.AccountEmail ?? payload.Usage?.Identity?.AccountEmail);
        if (!string.IsNullOrEmpty(accountId))
        {
            this.accountPayloads[$"{payload.Provider}:{accountId}"] = payload;
        }
        if (payload.Provider == "deepseek" && !this.Costs.ContainsKey("deepseek"))
        {
            var active = this.accounts.GetActiveAccount("deepseek");
            this.Costs["deepseek"] = this.deepSeekApi.BuildLocalCostSnapshot(active);
        }
        this.Errors.Remove(payload.Provider);
        this.StaleProviders.Remove(payload.Provider);
    }

    // ── Multi-account management ────────────────────────────────────────────

    public IReadOnlyList<AccountStore.ProviderAccount> Accounts(string provider) =>
        this.accounts.GetAccounts(provider);

    public string? ActiveAccountId(string provider) =>
        this.accounts.GetActiveAccountId(provider);

    public void SelectAccount(string provider, string accountId)
    {
        if (!this.accounts.SetActiveAccount(provider, accountId))
        {
            return;
        }
        if (this.accountPayloads.TryGetValue($"{provider}:{accountId}", out var cached))
        {
            this.Payloads[provider] = cached;
            this.Errors.Remove(provider);
            this.StaleProviders.Remove(provider);
        }
        else
        {
            this.Payloads.Remove(provider);
            this.Errors.Remove(provider);
            this.StaleProviders.Remove(provider);
        }
        this.NotifyChanged();
        _ = this.RefreshSingleProviderAsync(provider);
    }

    public async Task RefreshSingleProviderAsync(string provider)
    {
        try
        {
            var (payload, accountId) = await this.FetchNativeUsageSingleAsync(provider);
            if (accountId == null || accountId == this.accounts.GetActiveAccountId(provider))
            {
                this.ApplyUsagePayload(payload, accountId);
                if (provider == "deepseek")
                {
                    using var cts = new CancellationTokenSource(CostTimeout);
                    this.Costs["deepseek"] = await this.deepSeekApi.FetchCostAsync(this.accounts.GetActiveAccount("deepseek"), cts.Token);
                }
                this.SaveStateSnapshot();
                this.NotifyChanged();
            }
        }
        catch (Exception ex)
        {
            App.Log(ex);
        }
    }

    public AccountStore.ProviderAccount? ImportCodexCliAccount()
    {
        var acc = this.accounts.ImportCurrentCodexCliAccount();
        if (acc != null)
        {
            this.Payloads.Remove("codex");
            this.NotifyChanged();
            _ = this.RefreshSingleProviderAsync("codex");
        }
        return acc;
    }

    public void SyncDiskCodexBeforeLogin() => this.accounts.SyncCurrentDiskCodexAccount();

    public string? DiskCodexAccountId() => this.accounts.GetDiskCodexAccountId();

    public bool SwitchCodexCliLogin(string accountId, out string? error, bool restartDesktopApp = true)
    {
        if (!this.accounts.SwitchCodexCliLogin(accountId, out error))
        {
            return false;
        }
        if (this.accountPayloads.TryGetValue($"codex:{accountId}", out var cached))
        {
            this.Payloads["codex"] = cached;
            this.Errors.Remove("codex");
            this.StaleProviders.Remove("codex");
        }
        this.NotifyChanged();
        _ = this.RefreshSingleProviderAsync("codex");
        if (this.histories.TryGetValue("codex", out var codexHist))
        {
            codexHist.LoadedAt = null;
            codexHist.Scoped = null;
        }
        _ = this.LoadLocalUsageAsync("codex", force: true);
        if (restartDesktopApp)
        {
            _ = CodexApiClient.RestartCodexDesktopIfRunningAsync();
        }
        return true;
    }

    public AccountStore.ProviderAccount AddApiKeyAccount(string provider, string? label, string apiKey)
    {
        var acc = this.accounts.UpsertAccount(new AccountStore.ProviderAccount
        {
            Provider = provider,
            Label = string.IsNullOrWhiteSpace(label) ? $"Key {this.accounts.GetAccounts(provider).Count + 1}" : label.Trim(),
            ApiKey = apiKey.Trim(),
        }, makeActive: true);
        if (this.Entry(provider) is { Enabled: false } entry)
        {
            this.configStore.SetProviderEnabled(provider, true);
            entry.Enabled = true;
        }
        this.Payloads.Remove(provider);
        this.NotifyChanged();
        _ = this.RefreshSingleProviderAsync(provider);
        return acc;
    }

    public AccountStore.ProviderAccount AddCookieAccount(string provider, string? label, string cookieHeader)
    {
        var acc = this.accounts.UpsertAccount(new AccountStore.ProviderAccount
        {
            Provider = provider,
            Label = string.IsNullOrWhiteSpace(label) ? $"Account {this.accounts.GetAccounts(provider).Count + 1}" : label.Trim(),
            CookieHeader = cookieHeader.Trim(),
        }, makeActive: true);
        this.Payloads.Remove(provider);
        this.NotifyChanged();
        _ = this.RefreshSingleProviderAsync(provider);
        return acc;
    }

    public bool ReorderAccounts(string provider, IReadOnlyList<string> orderedIds)
    {
        var ok = this.accounts.ReorderAccounts(provider, orderedIds);
        if (ok)
        {
            this.NotifyChanged();
        }
        return ok;
    }

    public bool RenameAccount(string provider, string accountId, string newLabel)
    {
        var ok = this.accounts.RenameAccount(provider, accountId, newLabel);
        if (ok)
        {
            this.NotifyChanged();
        }
        return ok;
    }

    public bool RemoveAccount(string provider, string accountId)
    {
        var removed = this.accounts.RemoveAccount(provider, accountId);
        if (!removed)
        {
            return false;
        }
        if (provider == "deepseek")
        {
            DeepSeekApiClient.RemoveSpendAccount(accountId);
        }
        this.accountPayloads.Remove($"{provider}:{accountId}");
        var nextActive = this.accounts.GetActiveAccountId(provider);
        if (nextActive != null && this.accountPayloads.TryGetValue($"{provider}:{nextActive}", out var cached))
        {
            this.Payloads[provider] = cached;
        }
        else
        {
            this.Payloads.Remove(provider);
        }
        if (nextActive == null)
        {
            if (provider == "deepseek")
            {
                this.Costs.Remove("deepseek");
            }
            if (this.Entry(provider)?.SupportsAPIKey == true)
            {
                this.configStore.SetApiKey(provider, "");
            }
        }
        this.Errors.Remove(provider);
        this.StaleProviders.Remove(provider);
        this.NotifyChanged();
        if (nextActive != null)
        {
            _ = this.RefreshSingleProviderAsync(provider);
        }
        return true;
    }

    private void MarkAllStale(string message)
    {
        foreach (var entry in this.EnabledProviders())
        {
            this.Errors[entry.Provider] = message;
            if (this.Payloads.ContainsKey(entry.Provider))
            {
                this.StaleProviders.Add(entry.Provider);
            }
        }
    }

    public async Task RefreshCostAsync(bool force)
    {
        if (!this.settings.TokenCostUsageEnabled)
        {
            return;
        }
        if (!force && this.LastCostRefresh is { } last && DateTimeOffset.Now - last < CostCacheLifetime)
        {
            return;
        }
        if (!await this.costGate.WaitAsync(0))
        {
            return;
        }
        try
        {
            var providers = this.EnabledProviders().Where(entry => entry.SupportsTokenCost).ToList();
            if (providers.Count == 0)
            {
                return;
            }
            this.IsRefreshingCost = true;
            this.NotifyChanged();

            // Phase 1 & 2 native C# paths: scan Codex & Antigravity locally in-process (zero CLI overhead).
            if (providers.Any(entry => entry.Provider == "codex"))
            {
                var (planMap, knownIds, resetFps) = this.BuildCodexPlanAttributionContext();
                var nativeCodex = await Task.Run(() => this.codexScanner.Scan(
                    planToAccountMap: planMap,
                    knownAccountIds: knownIds,
                    resetFingerprints: resetFps));
                this.Costs["codex"] = nativeCodex.Cost;
                var state = this.HistoryFor("codex");
                state.History = nativeCodex.History;
                state.LoadedAt = DateTimeOffset.Now;
                this.SaveHistorySnapshot("codex", nativeCodex.History);
                this.NotifyChanged();
            }
            if (providers.Any(entry => entry.Provider == "antigravity"))
            {
                var nativeAgy = await Task.Run(() => this.antigravityScanner.Scan());
                this.Costs["antigravity"] = nativeAgy.Cost;
                var state = this.HistoryFor("antigravity");
                state.History = nativeAgy.History;
                state.LoadedAt = DateTimeOffset.Now;
                this.SaveHistorySnapshot("antigravity", nativeAgy.History);
                this.NotifyChanged();
            }
            if (providers.Any(entry => entry.Provider == "deepseek"))
            {
                using var cts = new CancellationTokenSource(CostTimeout);
                var dsCost = await this.deepSeekApi.FetchCostAsync(this.accounts.GetActiveAccount("deepseek"), cts.Token);
                this.Costs["deepseek"] = dsCost;
                this.NotifyChanged();
            }
            if (providers.Any(entry => entry.Provider == "dsh"))
            {
                var officialHarness = this.Costs.TryGetValue("deepseek", out var ds)
                    ? ds.KeyBreakdowns?.FirstOrDefault(k => k.IsHarness)
                    : null;
                var nativeDsh = await Task.Run(() => this.deepSeekScanner.Scan(officialHarness));
                this.Costs["dsh"] = nativeDsh.Cost;
                var state = this.HistoryFor("dsh");
                state.History = nativeDsh.History;
                state.LoadedAt = DateTimeOffset.Now;
                this.SaveHistorySnapshot("dsh", nativeDsh.History);
                this.NotifyChanged();
            }

            if (providers.Any(entry => entry.Provider == "cursor"))
            {
                using var cts = new CancellationTokenSource(CostTimeout);
                var nativeCursor = await this.cursorApi.FetchCostAsync(this.accounts.GetActiveAccount("cursor"), cts.Token);
                this.Costs["cursor"] = nativeCursor;
                this.NotifyChanged();
            }

            this.CostError = null;
            this.LastCostRefresh = DateTimeOffset.Now;
            this.SaveStateSnapshot();
        }
        catch (Exception error)
        {
            App.Log(error);
            this.CostError = error.Message;
        }
        finally
        {
            this.IsRefreshingCost = false;
            this.costGate.Release();
            this.NotifyChanged();
        }
    }

    /// Returns null on success, otherwise the error message.
    public string? ReorderProviders(IReadOnlyList<string> orderedIds)
    {
        var error = this.configStore.ReorderProviders(orderedIds);
        if (error != null)
        {
            return error;
        }
        this.Catalog = this.configStore.BuildCatalog();
        this.NotifyChanged();
        return null;
    }

    public Task<string?> SetProviderEnabledAsync(ProviderCatalogEntry entry, bool enabled)
    {
        var error = this.configStore.SetProviderEnabled(entry.Provider, enabled);
        if (error != null)
        {
            return Task.FromResult<string?>(error);
        }
        entry.Enabled = enabled;
        if (!enabled)
        {
            this.Payloads.Remove(entry.Provider);
            this.Errors.Remove(entry.Provider);
            this.StaleProviders.Remove(entry.Provider);
        }
        this.NotifyChanged();
        return Task.FromResult<string?>(null);
    }

    public Task<string?> SetApiKeyAsync(ProviderCatalogEntry entry, string apiKey)
    {
        var error = this.configStore.SetApiKey(entry.Provider, apiKey);
        if (error != null)
        {
            return Task.FromResult<string?>(error);
        }
        entry.ApiKeyConfigured = !string.IsNullOrWhiteSpace(apiKey);
        if (entry.ApiKeyConfigured)
        {
            entry.Enabled = true;
        }
        this.NotifyChanged();
        return Task.FromResult<string?>(null);
    }

    /// `hex` null restores the shipped brand color. Returns null on success, otherwise the error message.
    public Task<string?> SetAccentColorAsync(ProviderCatalogEntry entry, string? hex)
    {
        var error = this.configStore.SetAccentColor(entry.Provider, hex);
        if (error != null)
        {
            return Task.FromResult<string?>(error);
        }
        entry.Color = hex ?? entry.DefaultColor ?? entry.Color;
        entry.AccentColorOverridden = hex != null;
        this.NotifyChanged();
        return Task.FromResult<string?>(null);
    }

    public bool IsAntigravityLoginRunning { get; private set; }
    public string? PendingAntigravityLoginUrl { get; private set; }

    /// Google loopback login for Antigravity; refreshes on success so the OAuth strategy takes over.
    public async Task<AntigravityLogin.Result> AntigravityLoginAsync()
    {
        this.IsAntigravityLoginRunning = true;
        this.PendingAntigravityLoginUrl = null;
        this.NotifyChanged();
        try
        {
            var result = await AntigravityLogin.RunAsync(TimeSpan.FromMinutes(2), url =>
            {
                this.PendingAntigravityLoginUrl = url;
                this.NotifyChanged();
            });
            if (result.Success && result.Credentials != null)
            {
                this.accounts.UpsertAccount(new AccountStore.ProviderAccount
                {
                    Provider = "antigravity",
                    Email = result.Email ?? result.Credentials.Email,
                    AntigravityCreds = result.Credentials,
                }, makeActive: true);
                this.Payloads.Remove("antigravity");
                this.NotifyChanged();
                _ = this.RefreshSingleProviderAsync("antigravity");
            }
            return result;
        }
        finally
        {
            this.IsAntigravityLoginRunning = false;
            this.PendingAntigravityLoginUrl = null;
            this.NotifyChanged();
        }
    }

    public bool HasDeepSeekPlatformToken => !string.IsNullOrEmpty(this.configStore.GetPlatformToken("deepseek"));

    public Task<string?> SetDeepSeekPlatformTokenAsync(string? token)
    {
        var error = this.configStore.SetPlatformToken("deepseek", token);
        if (error != null)
        {
            return Task.FromResult<string?>(error);
        }
        this.NotifyChanged();
        return Task.FromResult<string?>(null);
    }

    /// Providers whose local scanner emits per-session history.
    public static bool HasSessionHistory(string provider) => provider is "codex" or "antigravity" or "dsh";

    private sealed class HistoryState
    {
        public CodexHistory? History;
        public DateTimeOffset? LoadedAt;
        public Task<LocalUsageSnapshot?>? Task;
        public (CodexHistory History, string Scope, string? AccountKey, LocalUsageSnapshot Snapshot)? Scoped;
    }

    private readonly Dictionary<string, HistoryState> histories = new();

    private HistoryState HistoryFor(string provider)
    {
        if (!this.histories.TryGetValue(provider, out var state))
        {
            this.histories[provider] = state = new HistoryState();
        }
        return state;
    }

    /// Per-session usage for the selected scope (`AppSettings.CodexUsageScope`, shared by every provider).
    public LocalUsageSnapshot? LocalUsageFor(string provider)
    {
        if (!HasSessionHistory(provider) || this.HistoryFor(provider) is not { History: { } history } state)
        {
            return null;
        }
        var scope = this.settings.CodexUsageScope == CodexHistoryScope.All ? CodexHistoryScope.All : CodexHistoryScope.Current;
        var active = this.accounts.GetActiveAccount(provider);
        var activeKey = provider == "codex"
            ? (active?.AccountId ?? history.CurrentAccountId)
            : (active?.Email ?? history.CurrentAccountId);

        var providerAccounts = this.accounts.GetAccounts(provider);
        var isPrimaryAccount = providerAccounts.Count < 2
            || (active != null && string.Equals(providerAccounts[0].Id, active.Id, StringComparison.OrdinalIgnoreCase));
        var aliases = active?.AliasAccountIds;
        if (state.Scoped is not { } cached
            || !ReferenceEquals(cached.History, history)
            || cached.Scope != scope
            || !string.Equals(cached.AccountKey, activeKey, StringComparison.OrdinalIgnoreCase))
        {
            var effectiveHistory = string.Equals(history.CurrentAccountId, activeKey, StringComparison.OrdinalIgnoreCase)
                ? history
                : new CodexHistory { CurrentAccountId = activeKey, Sessions = history.Sessions };
            cached = (history, scope, activeKey, CodexHistoryScope.Snapshot(effectiveHistory, scope, isPrimaryAccount, aliases));
            state.Scoped = cached;
        }
        return cached.Snapshot;
    }

    /// Computes local session usage for either "all" (`accountId == null`) or a specific account in Settings.
    public LocalUsageSnapshot? LocalUsageForAccount(string provider, string? accountId)
    {
        if (!HasSessionHistory(provider) || this.HistoryFor(provider) is not { History: { } history })
        {
            return null;
        }
        if (string.IsNullOrEmpty(accountId))
        {
            return CodexHistoryScope.Snapshot(history, CodexHistoryScope.All, includeUnattributedInCurrent: true);
        }
        var providerAccounts = this.accounts.GetAccounts(provider);
        var target = providerAccounts.FirstOrDefault(a => string.Equals(a.Id, accountId, StringComparison.OrdinalIgnoreCase));
        if (target == null)
        {
            return CodexHistoryScope.Snapshot(history, CodexHistoryScope.All, includeUnattributedInCurrent: true);
        }
        var targetKey = provider == "codex"
            ? (target.AccountId ?? history.CurrentAccountId)
            : (target.Email ?? history.CurrentAccountId);
        var isPrimary = providerAccounts.Count < 2
            || string.Equals(providerAccounts[0].Id, target.Id, StringComparison.OrdinalIgnoreCase);
        var effectiveHistory = string.Equals(history.CurrentAccountId, targetKey, StringComparison.OrdinalIgnoreCase)
            ? history
            : new CodexHistory { CurrentAccountId = targetKey, Sessions = history.Sessions };
        return CodexHistoryScope.Snapshot(effectiveHistory, CodexHistoryScope.Current, isPrimary, target.AliasAccountIds);
    }

    public bool IsLoadingLocalUsage(string provider) =>
        this.histories.TryGetValue(provider, out var state) && state.Task != null;

    public void SetCodexUsageScope(string scope)
    {
        this.settings.CodexUsageScope = scope;
        this.settings.Save();
        this.NotifyChanged();
    }

    /// Session history, cached for five minutes like the cost scan.
    public Task<LocalUsageSnapshot?> LoadLocalUsageAsync(string provider, bool force = false)
    {
        if (!HasSessionHistory(provider))
        {
            return Task.FromResult<LocalUsageSnapshot?>(null);
        }
        var state = this.HistoryFor(provider);
        if (!force && state.History != null && state.LoadedAt is { } loaded && DateTimeOffset.Now - loaded < CostCacheLifetime)
        {
            return Task.FromResult(this.LocalUsageFor(provider));
        }
        return state.Task ??= this.FetchLocalUsageAsync(provider, state, force);
    }

    /// Builds unique `NormalizedPlan` and `ResetsAt` fingerprint maps across stored Codex accounts so events inside
    /// a cross-account session can be accurately attributed even offline between same-tier accounts.
    private (Dictionary<string, CodexLocalScanner.PlanAccountHint> PlanMap, List<string> KnownAccountIds, List<CodexLocalScanner.ResetFingerprintHint> ResetFingerprints) BuildCodexPlanAttributionContext()
    {
        var byPlan = new Dictionary<string, List<CodexLocalScanner.PlanAccountHint>>(StringComparer.OrdinalIgnoreCase);
        var rawResets = new List<CodexLocalScanner.ResetFingerprintHint>();
        var knownIds = new List<string>();
        foreach (var acc in this.accounts.GetAccounts("codex"))
        {
            if (string.IsNullOrWhiteSpace(acc.AccountId))
            {
                continue;
            }
            knownIds.Add(acc.AccountId!);
            var payload = this.PayloadForAccount("codex", acc.Id);
            // Allow matching only from the day this account was added (minus 12h margin for pre-import usage on the same day).
            var notBeforeMs = acc.AddedAt.AddHours(-12).ToUnixTimeMilliseconds();

            if (payload?.Usage?.Primary?.ResetsAt is { } pReset)
            {
                rawResets.Add(new CodexLocalScanner.ResetFingerprintHint(acc.AccountId!, pReset.ToUnixTimeSeconds(), notBeforeMs));
            }
            if (payload?.Usage?.Secondary?.ResetsAt is { } sReset)
            {
                rawResets.Add(new CodexLocalScanner.ResetFingerprintHint(acc.AccountId!, sReset.ToUnixTimeSeconds(), notBeforeMs));
            }

            var rawPlan = payload?.Usage?.LoginMethod ?? payload?.Usage?.Identity?.LoginMethod;
            var norm = CodexApiClient.FormatPlanType(rawPlan);
            if (string.IsNullOrEmpty(norm))
            {
                continue;
            }
            if (!byPlan.TryGetValue(norm, out var list))
            {
                byPlan[norm] = list = new List<CodexLocalScanner.PlanAccountHint>();
            }
            if (!list.Any(h => string.Equals(h.AccountId, acc.AccountId, StringComparison.OrdinalIgnoreCase)))
            {
                list.Add(new CodexLocalScanner.PlanAccountHint(acc.AccountId!, notBeforeMs));
            }
        }

        // Keep only reset timestamps that do not collide (within 120s) with another Codex account.
        var uniqueResets = rawResets
            .Where(fp => !rawResets.Any(other =>
                !string.Equals(other.AccountId, fp.AccountId, StringComparison.OrdinalIgnoreCase)
                && Math.Abs(other.ResetAtSec - fp.ResetAtSec) <= 120))
            .ToList();

        var unique = new Dictionary<string, CodexLocalScanner.PlanAccountHint>(StringComparer.OrdinalIgnoreCase);
        foreach (var (plan, hints) in byPlan)
        {
            if (hints.Count == 1)
            {
                unique[plan] = hints[0];
            }
        }
        return (unique, knownIds, uniqueResets);
    }

    private async Task<LocalUsageSnapshot?> FetchLocalUsageAsync(string provider, HistoryState state, bool force)
    {
        try
        {
            if (provider == "codex")
            {
                var (planMap, knownIds, resetFps) = this.BuildCodexPlanAttributionContext();
                var nativeCodex = await Task.Run(() => this.codexScanner.Scan(
                    planToAccountMap: planMap,
                    knownAccountIds: knownIds,
                    resetFingerprints: resetFps));
                this.Costs["codex"] = nativeCodex.Cost;
                state.History = nativeCodex.History;
                state.LoadedAt = DateTimeOffset.Now;
                this.SaveHistorySnapshot(provider, state.History);
                this.SaveStateSnapshot();
                this.NotifyChanged();
                return this.LocalUsageFor(provider);
            }
            if (provider == "antigravity")
            {
                var nativeAgy = await Task.Run(() => this.antigravityScanner.Scan());
                this.Costs["antigravity"] = nativeAgy.Cost;
                state.History = nativeAgy.History;
                state.LoadedAt = DateTimeOffset.Now;
                this.SaveHistorySnapshot(provider, state.History);
                this.SaveStateSnapshot();
                this.NotifyChanged();
                return this.LocalUsageFor(provider);
            }
            if (provider == "dsh")
            {
                var nativeDsh = await Task.Run(() => this.deepSeekScanner.Scan());
                this.Costs["dsh"] = nativeDsh.Cost;
                state.History = nativeDsh.History;
                state.LoadedAt = DateTimeOffset.Now;
                this.SaveHistorySnapshot(provider, state.History);
                this.SaveStateSnapshot();
                this.NotifyChanged();
                return this.LocalUsageFor(provider);
            }
            return null;
        }
        catch (Exception error)
        {
            App.Log(error);
        }
        finally
        {
            state.Task = null;
        }
        return this.LocalUsageFor(provider);
    }

    public async Task<string?> SetCookieHeaderAsync(ProviderCatalogEntry entry, string cookieHeader)
    {
        var error = this.configStore.SetCookieHeader(entry.Provider, cookieHeader);
        if (error != null)
        {
            return error;
        }
        entry.ManualCookieConfigured = !string.IsNullOrWhiteSpace(cookieHeader);
        if (entry.ManualCookieConfigured)
        {
            entry.Enabled = true;
        }
        await this.LoadCatalogAsync();
        return null;
    }

    private static string CacheDirectory => Path.Combine(AppSettings.Directory, "cache");

    private static string StateSnapshotPath => Path.Combine(CacheDirectory, "state-snapshot.json");

    private static string HistorySnapshotPath(string provider) => Path.Combine(CacheDirectory, $"history-{provider}.json");

    private static readonly JsonSerializerOptions CacheJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private sealed class DiskStateSnapshot
    {
        public int Version { get; set; } = 1;
        public List<ProviderCatalogEntry>? Catalog { get; set; }
        public Dictionary<string, ProviderPayload>? Payloads { get; set; }
        public Dictionary<string, ProviderPayload>? AccountPayloads { get; set; }
        public Dictionary<string, CostPayload>? Costs { get; set; }
        public DateTimeOffset? LastRefresh { get; set; }
    }

    /// Restores the last known usage, costs and history grids so restarts show historical data immediately
    /// while today's incremental refresh runs in the background.
    private void LoadDiskCache()
    {
        try
        {
            if (File.Exists(StateSnapshotPath))
            {
                var snapshot = JsonSerializer.Deserialize<DiskStateSnapshot>(File.ReadAllText(StateSnapshotPath), CacheJsonOptions);
                if (snapshot is { Version: 1 })
                {
                    if (snapshot.Catalog is { Count: > 0 })
                    {
                        this.Catalog = snapshot.Catalog;
                    }
                    if (snapshot.Payloads != null)
                    {
                        foreach (var (k, v) in snapshot.Payloads)
                        {
                            this.Payloads[k] = v;
                        }
                    }
                    if (snapshot.AccountPayloads != null)
                    {
                        foreach (var (k, v) in snapshot.AccountPayloads)
                        {
                            this.accountPayloads[k] = v;
                        }
                    }
                    if (snapshot.Costs != null)
                    {
                        foreach (var (k, v) in snapshot.Costs)
                        {
                            this.Costs[k] = v;
                        }
                    }
                    this.LastRefresh = snapshot.LastRefresh;
                }
            }
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
        }

        foreach (var provider in new[] { "codex", "antigravity" })
        {
            try
            {
                var path = HistorySnapshotPath(provider);
                if (!File.Exists(path))
                {
                    continue;
                }
                var history = JsonSerializer.Deserialize<CodexHistory>(File.ReadAllText(path), CacheJsonOptions);
                if (history != null)
                {
                    var state = this.HistoryFor(provider);
                    state.History = history;
                }
            }
            catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
            {
            }
        }
    }

    private void SaveStateSnapshot()
    {
        try
        {
            var snapshot = new DiskStateSnapshot
            {
                Version = 1,
                Catalog = this.Catalog.ToList(),
                Payloads = new Dictionary<string, ProviderPayload>(this.Payloads),
                AccountPayloads = new Dictionary<string, ProviderPayload>(this.accountPayloads),
                Costs = new Dictionary<string, CostPayload>(this.Costs),
                LastRefresh = this.LastRefresh,
            };
            var json = JsonSerializer.Serialize(snapshot, CacheJsonOptions);
            WriteAtomic(StateSnapshotPath, json);
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
        }
    }

    private void SaveHistorySnapshot(string provider, CodexHistory history)
    {
        try
        {
            var json = JsonSerializer.Serialize(history, CacheJsonOptions);
            WriteAtomic(HistorySnapshotPath(provider), json);
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
        }
    }

    private static void WriteAtomic(string path, string content)
    {
        Directory.CreateDirectory(CacheDirectory);
        var temp = path + ".tmp";
        File.WriteAllText(temp, content);
        File.Move(temp, path, overwrite: true);
    }

    private void NotifyChanged()
    {
        if (this.dispatcher.CheckAccess())
        {
            this.Changed?.Invoke();
        }
        else
        {
            this.dispatcher.BeginInvoke(() => this.Changed?.Invoke());
        }
    }
}
