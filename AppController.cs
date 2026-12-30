using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using CodexBar.Windows.Data;
using CodexBar.Windows.Menu;
using CodexBar.Windows.Platform;
using CodexBar.Windows.Presentation;
using CodexBar.Windows.Settings;
using CodexBar.Windows.Tray;
using static CodexBar.Windows.Localization;

namespace CodexBar.Windows;

/// Owns the status items (tray icons), the menu and the settings window — the Windows `StatusItemController`.
public sealed class AppController : IDisposable
{
    public const string MergedIconKey = "__merged__";

    private readonly Dictionary<string, NotifyIcon> icons = new();
    private readonly Dictionary<string, int> alertedThresholds = new();
    private readonly Dispatcher dispatcher;
    private readonly ActiveAppWatcher activeAppWatcher;
    private MenuWindow? menu;
    private SettingsWindow? settingsWindow;
    private DispatcherTimer? relativeTimeTimer;

    public AppController(Dispatcher dispatcher)
    {
        this.dispatcher = dispatcher;
        this.Settings = AppSettings.Load();
        WindowEffects.PanelOpacityPercent = this.Settings.PanelOpacityPercent;
        Localization.Load(this.Settings.AppLanguage);
        this.Store = new UsageStore(this.Settings, dispatcher);
        this.Store.Changed += this.OnStoreChanged;
        this.Settings.Changed += this.OnSettingsChanged;
        this.activeAppWatcher = new ActiveAppWatcher(dispatcher);
        this.activeAppWatcher.ProviderDetected += _ =>
        {
            if (this.Settings.EffectiveTrayIconMode == TrayIconMode.ActiveApp)
            {
                this.UpdateTrayIcons();
            }
        };
    }

    public AppSettings Settings { get; }

    public UsageStore Store { get; }

    public static string Version =>
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            .Split('+')[0] ?? "0.0";

    /// Provider shown in the merged menu; persisted like `selectedMenuProvider` on the Mac.
    public string? SelectedProvider
    {
        get
        {
            var enabled = this.Store.EnabledProviders();
            var stored = this.Settings.SelectedMenuProvider;
            return enabled.Any(entry => entry.Provider == stored) ? stored : enabled.FirstOrDefault()?.Provider;
        }
        set
        {
            if (this.Settings.SelectedMenuProvider == value && !this.Settings.MergedMenuLastSelectedWasOverview)
            {
                return;
            }
            this.Settings.SelectedMenuProvider = value;
            this.Settings.MergedMenuLastSelectedWasOverview = false;
            _ = System.Threading.Tasks.Task.Run(() => this.Settings.Save());
        }
    }

    public bool OverviewSelected
    {
        get => this.Settings.MergedMenuLastSelectedWasOverview && this.Store.EnabledProviders().Count > 1;
        set
        {
            if (this.Settings.MergedMenuLastSelectedWasOverview == value)
            {
                return;
            }
            this.Settings.MergedMenuLastSelectedWasOverview = value;
            _ = System.Threading.Tasks.Task.Run(() => this.Settings.Save());
        }
    }

    public async void Start()
    {
        this.SyncActiveAppWatcher();
        this.UpdateTrayIcons();
        StartupRegistration.Apply(this.Settings.LaunchAtLogin);
        this.relativeTimeTimer = new DispatcherTimer(TimeSpan.FromSeconds(30), DispatcherPriority.Background, (_, _) =>
        {
            this.menu?.RebuildIfVisible();
        }, this.dispatcher);
        await this.Store.LoadCatalogAsync();
        this.UpdateTrayIcons();
        this.Store.StartTimer();
        this.Store.ResetNewsDiscovered += this.OnResetNewsDiscovered;
        this.Store.StartResetWatchTimer();
        if (this.Settings.ResetWatchEnabled)
        {
            _ = this.Store.RefreshResetNewsAsync();
        }
        // Pre-warm MenuWindow off-screen (HWND + D3D + DWM Acrylic + icons) so the first tray click opens instantly.
        _ = this.dispatcher.BeginInvoke(() =>
        {
            this.menu ??= new MenuWindow(this);
            this.menu.Warmup();
        }, DispatcherPriority.Background);
        await this.Store.RefreshAsync();
    }

    private void OnResetNewsDiscovered(IReadOnlyList<CodexBar.Windows.Native.AiHotResetClient.ResetEvent> events)
    {
        if (!this.Settings.ResetWatchEnabled || !this.Settings.ResetWatchNotifyEnabled)
        {
            return;
        }
        foreach (var ev in events.Take(3))
        {
            var entry = this.Store.Entry(ev.Provider);
            var providerName = entry?.DisplayName ?? ev.Provider;
            var title = Localization.L("windows_reset_watch_toast_title", providerName);
            var body = !string.IsNullOrWhiteSpace(ev.EstimateLabel)
                ? $"{ev.Title} · {ev.EstimateLabel}"
                : (!string.IsNullOrWhiteSpace(ev.PostText) ? $"{ev.Title} · {ev.PostText}" : ev.Title);
            var icon = this.icons.TryGetValue(ev.Provider, out var specific)
                ? specific
                : this.icons.Values.FirstOrDefault();
            ToastNotifications.Show(title, body, () => icon?.ShowBalloon(title, body, warning: false));
        }
    }

    private void OnStoreChanged()
    {
        this.UpdateTrayIcons();
        this.CheckQuotaWarnings();
        this.menu?.RebuildIfVisible();
        this.settingsWindow?.OnStoreChanged();
    }

    private void OnSettingsChanged()
    {
        if (!this.Settings.QuotaWarningNotificationsEnabled)
        {
            this.alertedThresholds.Clear();
        }
        this.SyncActiveAppWatcher();
        this.UpdateTrayIcons();
        this.menu?.RebuildIfVisible();
    }

    private void SyncActiveAppWatcher()
    {
        if (this.Settings.EffectiveTrayIconMode == TrayIconMode.ActiveApp)
        {
            this.activeAppWatcher.Start();
        }
        else
        {
            this.activeAppWatcher.Stop();
        }
    }

    public void SendTestNotification()
    {
        var icon = this.icons.Values.FirstOrDefault();
        if (icon == null)
        {
            this.UpdateTrayIcons();
            icon = this.icons.Values.FirstOrDefault();
        }
        var body = L("windows_test_notification_body");
        ToastNotifications.Show("Quo", body, () => icon?.ShowBalloon("Quo", body, warning: false));
    }

    private readonly Dictionary<string, string> alertedAmountKeys = new();

    private void CheckQuotaWarnings()
    {
        if (!this.Settings.QuotaWarningNotificationsEnabled)
        {
            return;
        }
        foreach (var entry in this.Store.EnabledProviders())
        {
            var payload = this.Store.Payload(entry.Provider);
            var usage = payload?.Usage;
            if (usage == null || this.Store.IsStale(entry.Provider))
            {
                continue;
            }

            if (entry.BalanceOnly)
            {
                this.CheckBalanceAndSpendWarnings(entry, usage);
                continue;
            }

            var sessionThresholds = this.Settings.EffectiveQuotaWarningThresholds(entry.Provider, isWeekly: false);
            var weeklyThresholds = this.Settings.EffectiveQuotaWarningThresholds(entry.Provider, isWeekly: true);

            if (entry.Provider == "antigravity" && usage.ExtraRateWindows is { Count: > 0 } extras)
            {
                var hideClaude = !this.Settings.ShowAntigravityClaudeQuota;
                foreach (var extra in extras)
                {
                    if (extra.Window == null || !extra.UsageKnown)
                    {
                        continue;
                    }
                    if (hideClaude && (extra.Id.Contains("claude", StringComparison.OrdinalIgnoreCase)
                        || extra.Id.Contains("3p", StringComparison.OrdinalIgnoreCase)
                        || extra.Title.Contains("claude", StringComparison.OrdinalIgnoreCase)
                        || extra.Title.Contains("gpt", StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }
                    var isWeekly = extra.Window.WindowMinutes is >= 7200
                        || extra.Title.Contains("weekly", StringComparison.OrdinalIgnoreCase);
                    var th = isWeekly ? weeklyThresholds : sessionThresholds;
                    if (th.Count == 0)
                    {
                        this.alertedThresholds.Remove($"{entry.Provider}:{extra.Id}");
                        continue;
                    }
                    this.CheckWindowQuota(entry, extra.Id, extra.Title, extra.Window, th);
                }
                continue;
            }

            if (sessionThresholds.Count == 0)
            {
                this.alertedThresholds.Remove($"{entry.Provider}:primary");
            }
            else
            {
                this.CheckWindowQuota(entry, "primary", payload?.RateWindowLabels?.Primary ?? entry.SessionLabel, usage.Primary, sessionThresholds);
            }

            if (weeklyThresholds.Count == 0)
            {
                this.alertedThresholds.Remove($"{entry.Provider}:secondary");
            }
            else
            {
                this.CheckWindowQuota(entry, "secondary", payload?.RateWindowLabels?.Secondary ?? entry.WeeklyLabel, usage.Secondary, weeklyThresholds);
            }
        }
    }

    private void CheckBalanceAndSpendWarnings(ProviderCatalogEntry entry, UsageSnapshot usage)
    {
        var minBalOpt = this.Settings.EffectiveLowBalanceThreshold(entry.Provider);
        var maxSpendOpt = this.Settings.EffectiveDailySpendThreshold(entry.Provider);
        if (minBalOpt == null && maxSpendOpt == null)
        {
            this.alertedAmountKeys.Remove($"{entry.Provider}:balance");
            this.alertedAmountKeys.Remove($"{entry.Provider}:spend");
            return;
        }

        var cost = this.Store.Cost(entry.Provider);
        var currency = cost?.CurrencyCode ?? "CNY";

        // 1. Low balance alert
        if (minBalOpt is { } minBal && minBal > 0
            && TryExtractBalanceAmount(usage.Primary?.ResetDescription, out var currentBal))
        {
            var balKey = $"{entry.Provider}:balance";
            var token = $"{minBal:F2}";
            if (currentBal <= minBal)
            {
                if (!this.alertedAmountKeys.TryGetValue(balKey, out var prev) || prev != token)
                {
                    this.alertedAmountKeys[balKey] = token;
                    var icon = this.icons.TryGetValue(entry.Provider, out var specific)
                        ? specific
                        : this.icons.Values.FirstOrDefault();
                    var title = L("windows_balance_alert_title", entry.DisplayName);
                    var body = L("windows_balance_alert_body", UsageFormatter.CurrencyString(currentBal, currency), UsageFormatter.CurrencyString(minBal, currency));
                    ToastNotifications.Show(title, body, () => icon?.ShowBalloon(title, body, warning: true));
                }
            }
            else
            {
                this.alertedAmountKeys.Remove(balKey);
            }
        }

        // 2. Daily spend alert
        if (maxSpendOpt is { } maxSpend && maxSpend > 0
            && cost?.SessionCostUSD is { } todaySpend)
        {
            var spendKey = $"{entry.Provider}:spend";
            var todayToken = $"{DateTime.Now:yyyy-MM-dd}:{maxSpend:F2}";
            if (todaySpend >= maxSpend)
            {
                if (!this.alertedAmountKeys.TryGetValue(spendKey, out var prev) || prev != todayToken)
                {
                    this.alertedAmountKeys[spendKey] = todayToken;
                    var icon = this.icons.TryGetValue(entry.Provider, out var specific)
                        ? specific
                        : this.icons.Values.FirstOrDefault();
                    var title = L("windows_spend_alert_title", entry.DisplayName);
                    var body = L("windows_spend_alert_body", UsageFormatter.CurrencyString(todaySpend, currency), UsageFormatter.CurrencyString(maxSpend, currency));
                    ToastNotifications.Show(title, body, () => icon?.ShowBalloon(title, body, warning: true));
                }
            }
            else
            {
                this.alertedAmountKeys.Remove(spendKey);
            }
        }
    }

    private static bool TryExtractBalanceAmount(string? text, out double amount)
    {
        amount = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }
        var m = System.Text.RegularExpressions.Regex.Match(text, @"[¥$]\s*([0-9]+(?:\.[0-9]+)?)");
        return m.Success && double.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out amount);
    }

    private void CheckWindowQuota(ProviderCatalogEntry entry, string slot, string label, RateWindow? window, List<int> sortedThresholds)
    {
        var key = $"{entry.Provider}:{slot}";
        if (window == null)
        {
            return;
        }
        var remaining = (int)Math.Round(window.RemainingPercent);
        // Find the lowest threshold currently breached (sortedThresholds is ascending).
        var breached = sortedThresholds.FirstOrDefault(t => remaining <= t);
        if (breached == 0)
        {
            // Recovered above all thresholds (e.g. after quota reset): re-arm alerts.
            this.alertedThresholds.Remove(key);
            return;
        }
        if (this.alertedThresholds.TryGetValue(key, out var lastAlerted) && lastAlerted <= breached)
        {
            return;
        }
        this.alertedThresholds[key] = breached;
        var icon = this.icons.TryGetValue(entry.Provider, out var specific)
            ? specific
            : this.icons.Values.FirstOrDefault();
        var title = L("windows_quota_alert_title", entry.DisplayName);
        var body = L("windows_quota_alert_body", L(label), remaining, breached);
        ToastNotifications.Show(title, body, () => icon?.ShowBalloon(title, body, warning: true));
    }

    public void ApplyLanguage()
    {
        Localization.Load(this.Settings.AppLanguage);
        this.menu?.Close();
        this.menu = null;
        this.UpdateTrayIcons();
    }

    public void ApplyRefreshInterval() => this.Store.StartTimer();

    public void ApplyResetWatchSchedule()
    {
        this.Store.StartResetWatchTimer();
        if (this.Settings.ResetWatchEnabled)
        {
            _ = this.Store.RefreshResetNewsAsync();
        }
    }

    public bool ShouldMergeIcons => this.Settings.MergeIcons && this.Store.EnabledProviders().Count > 1;

    // MARK: - Tray icons

    public void UpdateTrayIcons()
    {
        var enabled = this.Store.EnabledProviders();
        var wanted = new List<(string Key, ProviderCatalogEntry? Entry)>();
        if (enabled.Count == 0)
        {
            wanted.Add((MergedIconKey, null));
        }
        else if (this.ShouldMergeIcons)
        {
            wanted.Add((MergedIconKey, this.IconProvider(enabled)));
        }
        else
        {
            wanted.AddRange(enabled.Select(entry => (entry.Provider, (ProviderCatalogEntry?)entry)));
        }

        foreach (var key in this.icons.Keys.Except(wanted.Select(item => item.Key)).ToList())
        {
            this.icons[key].Dispose();
            this.icons.Remove(key);
        }
        foreach (var (key, entry) in wanted)
        {
            if (!this.icons.TryGetValue(key, out var icon))
            {
                icon = new NotifyIcon { ProviderKey = key };
                icon.Activated += () => this.OpenMenu(icon);
                icon.DisplaySettingsChanged += () => this.dispatcher.BeginInvoke(this.UpdateTrayIcons);
                this.icons[key] = icon;
            }
            this.RenderIcon(icon, entry);
        }
    }

    /// Merged icon follows the configured TrayIconMode (SelectedProvider, ActiveApp, HighestUsage, or CustomBars).
    private ProviderCatalogEntry IconProvider(IReadOnlyList<ProviderCatalogEntry> enabled)
    {
        var mode = this.Settings.EffectiveTrayIconMode;
        if (mode == TrayIconMode.ActiveApp && this.activeAppWatcher.LastMatchedProvider is { } active)
        {
            var matched = enabled.FirstOrDefault(entry => string.Equals(entry.Provider, active, StringComparison.OrdinalIgnoreCase));
            if (matched != null)
            {
                return matched;
            }
        }
        if (mode == TrayIconMode.HighestUsage)
        {
            var highest = enabled
                .Select(entry => (entry, used: this.MaxUsedPercent(entry)))
                .OrderByDescending(item => item.used)
                .First();
            if (highest.used >= 0)
            {
                return highest.entry;
            }
        }
        var selected = this.SelectedProvider;
        return enabled.FirstOrDefault(entry => entry.Provider == selected) ?? enabled[0];
    }

    private double MaxUsedPercent(ProviderCatalogEntry entry)
    {
        var (top, bottom) = this.PrimaryAndSecondaryWindows(entry);
        var values = new[] { top?.UsedPercent, bottom?.UsedPercent }.Where(v => v.HasValue).Select(v => v!.Value).ToList();
        return values.Count > 0 ? values.Max() : -1;
    }

    private (RateWindow? Top, RateWindow? Bottom) PrimaryAndSecondaryWindows(ProviderCatalogEntry entry)
    {
        var usage = this.Store.Payload(entry.Provider)?.Usage;
        if (usage == null)
        {
            return (null, null);
        }
        if (usage.Primary != null || usage.Secondary != null)
        {
            return (usage.Primary, usage.Secondary);
        }
        var extras = usage.ExtraRateWindows?.Where(e => e.Window != null && e.UsageKnown).ToList();
        if (extras is { Count: > 0 })
        {
            return (extras[0].Window, extras.Count > 1 ? extras[1].Window : null);
        }
        return (null, null);
    }

    public List<(string Key, string Label)> AvailableTrayMetrics()
    {
        var list = new List<(string Key, string Label)>
        {
            ("none", L("windows_tray_bar_none")),
        };
        foreach (var entry in this.Store.EnabledProviders())
        {
            var payload = this.Store.Payload(entry.Provider);
            var usage = payload?.Usage;
            var extras = usage?.ExtraRateWindows?.Where(e => e.Window != null && e.UsageKnown).ToList();
            if (entry.Provider == "antigravity" && extras is { Count: > 0 })
            {
                foreach (var extra in extras)
                {
                    if (!this.Settings.ShowAntigravityClaudeQuota
                        && (extra.Id.Contains("claude", StringComparison.OrdinalIgnoreCase)
                            || extra.Title.Contains("claude", StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }
                    list.Add(($"{entry.Provider}:extra:{extra.Id}", $"{entry.DisplayName} · {FormatTrayExtraTitle(extra.Title)}"));
                }
                continue;
            }
            if (!entry.BalanceOnly)
            {
                var pLabel = L(payload?.RateWindowLabels?.Primary ?? entry.SessionLabel);
                list.Add(($"{entry.Provider}:primary", $"{entry.DisplayName} · {pLabel}"));
                if (usage?.Secondary != null || usage == null)
                {
                    var sLabel = L(payload?.RateWindowLabels?.Secondary ?? entry.WeeklyLabel);
                    list.Add(($"{entry.Provider}:secondary", $"{entry.DisplayName} · {sLabel}"));
                }
            }
        }
        return list;
    }

    private static string FormatTrayExtraTitle(string title) => title
        .Replace("5-hour", L("windows_quota_5h"), StringComparison.OrdinalIgnoreCase)
        .Replace("weekly", L("windows_quota_weekly"), StringComparison.OrdinalIgnoreCase);

    private (bool Show, RateWindow? Window, string? Label, bool Stale) ResolveCustomMetric(string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || key == "none")
        {
            return (false, null, null, false);
        }
        var parts = key.Split(':', 3);
        if (parts.Length < 2)
        {
            return (false, null, null, false);
        }
        var provider = parts[0];
        var slot = parts[1];
        var entry = this.Store.Entry(provider);
        if (entry == null)
        {
            return (true, null, provider, true);
        }
        var payload = this.Store.Payload(provider);
        var usage = payload?.Usage;
        var stale = this.Store.IsStale(provider) || (usage == null && this.Store.Error(provider) != null);
        if (slot == "primary")
        {
            var label = $"{entry.DisplayName} {L(payload?.RateWindowLabels?.Primary ?? entry.SessionLabel)}";
            return (true, usage?.Primary, label, stale);
        }
        if (slot == "secondary")
        {
            var label = $"{entry.DisplayName} {L(payload?.RateWindowLabels?.Secondary ?? entry.WeeklyLabel)}";
            return (true, usage?.Secondary, label, stale);
        }
        if (slot == "extra" && parts.Length == 3)
        {
            var extraId = parts[2];
            var extra = usage?.ExtraRateWindows?.FirstOrDefault(e => e.Id == extraId);
            var label = extra != null ? $"{entry.DisplayName} {FormatTrayExtraTitle(extra.Title)}" : entry.DisplayName;
            return (true, extra?.Window, label, stale);
        }
        return (false, null, null, false);
    }

    private void RenderIcon(NotifyIcon icon, ProviderCatalogEntry? entry)
    {
        var dpi = NativeMethods.GetDpiForSystem();
        var size = NativeMethods.GetSystemMetricsForDpi(NativeMethods.SM_CXSMICON, dpi);
        if (size <= 0)
        {
            size = 16;
        }
        if (icon.ProviderKey == MergedIconKey && this.Settings.EffectiveTrayIconMode == TrayIconMode.CustomBars)
        {
            var top = this.ResolveCustomMetric(this.Settings.TrayTopBarMetric);
            var bottom = this.ResolveCustomMetric(this.Settings.TrayBottomBarMetric);
            var anyStale = (top.Show && (top.Stale || top.Window == null)) || (bottom.Show && (bottom.Stale || bottom.Window == null));
            var customHandle = TrayIconRenderer.CreateCustomIcon(
                top.Window?.RemainingPercent,
                top.Show,
                bottom.Window?.RemainingPercent,
                bottom.Show,
                anyStale,
                size);
            var parts = new List<string>();
            if (top.Show && top.Label != null && top.Window != null)
            {
                parts.Add($"{top.Label} {UsageFormatter.UsageLine(top.Window.RemainingPercent, top.Window.UsedPercent, this.Settings.UsageBarsShowUsed)}");
            }
            if (bottom.Show && bottom.Label != null && bottom.Window != null)
            {
                parts.Add($"{bottom.Label} {UsageFormatter.UsageLine(bottom.Window.RemainingPercent, bottom.Window.UsedPercent, this.Settings.UsageBarsShowUsed)}");
            }
            var tip = parts.Count > 0 ? string.Join("\n", parts) : "Quo";
            icon.Update(customHandle, tip);
            return;
        }

        var (primaryWindow, secondaryWindow) = entry == null ? (null, null) : this.PrimaryAndSecondaryWindows(entry);
        var credits = entry == null ? null : this.Store.Payload(entry.Provider)?.Credits;
        var stale = entry != null && (this.Store.IsStale(entry.Provider) || (primaryWindow == null && secondaryWindow == null && this.Store.Error(entry.Provider) != null));
        var handle = TrayIconRenderer.CreateIcon(
            primaryWindow?.RemainingPercent,
            secondaryWindow?.RemainingPercent,
            credits?.Remaining,
            stale || (primaryWindow == null && secondaryWindow == null),
            size);
        icon.Update(handle, this.Tooltip(entry));
    }

    private string Tooltip(ProviderCatalogEntry? entry)
    {
        if (entry == null)
        {
            return "Quo";
        }
        var payload = this.Store.Payload(entry.Provider);
        var usage = payload?.Usage;
        var lines = new List<string>();
        if (usage?.Primary is { } primary)
        {
            lines.Add($"{entry.DisplayName} {L(payload?.RateWindowLabels?.Primary ?? entry.SessionLabel)} " +
                UsageFormatter.UsageLine(primary.RemainingPercent, primary.UsedPercent, this.Settings.UsageBarsShowUsed));
        }
        if (usage?.Secondary is { } secondary)
        {
            lines.Add($"{entry.DisplayName} {L(payload?.RateWindowLabels?.Secondary ?? entry.WeeklyLabel)} " +
                UsageFormatter.UsageLine(secondary.RemainingPercent, secondary.UsedPercent, this.Settings.UsageBarsShowUsed));
        }
        if (lines.Count == 0 && usage?.ExtraRateWindows is { Count: > 0 } extras)
        {
            foreach (var extra in extras.Where(e => e.Window != null && e.UsageKnown).Take(2))
            {
                lines.Add($"{entry.DisplayName} {FormatTrayExtraTitle(extra.Title)} " +
                    UsageFormatter.UsageLine(extra.Window!.RemainingPercent, extra.Window.UsedPercent, this.Settings.UsageBarsShowUsed));
            }
        }
        var text = lines.Count > 0 ? string.Join("\n", lines) : entry.DisplayName;
        if (this.Store.IsStale(entry.Provider))
        {
            text += " " + L("windows_tray_tooltip_stale");
        }
        return text;
    }

    // MARK: - Menu

    public void OpenMenuFromCommandLine()
    {
        var icon = this.icons.Values.FirstOrDefault();
        if (icon != null)
        {
            this.OpenMenu(icon);
        }
    }

    private void OpenMenu(NotifyIcon icon)
    {
        this.menu ??= new MenuWindow(this);
        if (this.menu.IsVisible && this.menu.SourceKey == icon.ProviderKey)
        {
            this.menu.Hide();
            return;
        }
        if (this.Settings.RefreshAllProvidersOnMenuOpen)
        {
            _ = this.Store.RefreshAsync();
        }
        this.menu.ShowFor(icon.ProviderKey, icon.IconRect());
    }

    public CardModel BuildCard(ProviderCatalogEntry entry, Palette palette) => CardModelBuilder.Build(new CardModelBuilder.Input(
        entry,
        this.Store.Payload(entry.Provider),
        this.Store.EffectiveCost(entry.Provider),
        this.Store.Error(entry.Provider),
        this.Store.IsRefreshing,
        this.Store.IsStale(entry.Provider),
        this.Store.IsRefreshingCost,
        this.Settings,
        palette.Primary,
        DateTimeOffset.Now,
        this.Store.LocalUsageFor(entry.Provider)?.Daily,
        this.Store.SelectedDeepSeekKeyId,
        this.Store.Accounts(entry.Provider),
        this.Store.ActiveResetBanner(entry.Provider)));

    // MARK: - Actions

    public void Refresh()
    {
        _ = this.Store.RefreshAsync(includeCost: false);
        _ = this.Store.RefreshCostAsync(force: true);
    }

    public static void OpenUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
        }
    }

    /// Sign-in runs in the provider's own CLI, like the Linux desktop; CodexBar never sees credentials.
    /// Antigravity is the exception: its Google OAuth login runs inside CodexBar, as on macOS.
    public static string? LoginCommand(string provider) => provider switch
    {
        "codex" => "codex login",
        "claude" => "claude auth login",
        "gemini" => "gemini",
        "antigravity" => "Google OAuth",
        _ => null,
    };

    public void RunLogin(ProviderCatalogEntry entry, bool codexDeviceAuth = false)
    {
        if (entry.Provider == "antigravity")
        {
            _ = this.RunAntigravityLoginAsync();
            return;
        }
        if (entry.Provider == "codex")
        {
            this.Store.SyncDiskCodexBeforeLogin();
        }
        var command = entry.Provider == "codex" && codexDeviceAuth
            ? "codex login --device-auth"
            : LoginCommand(entry.Provider);
        if (command == null)
        {
            this.OpenSettings(entry.Provider);
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo("cmd.exe", $"/k {command}") { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
    }

    private async Task RunAntigravityLoginAsync()
    {
        if (this.Store.IsAntigravityLoginRunning)
        {
            return;
        }
        var result = await this.Store.AntigravityLoginAsync();
        if (!result.Success && result.Error != null)
        {
            MessageBox.Show(result.Error, Localization.L("Antigravity login failed"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    public void OpenSettings(string? pane = null)
    {
        this.menu?.Hide();
        if (this.settingsWindow == null)
        {
            this.settingsWindow = new SettingsWindow(this);
            this.settingsWindow.Closed += (_, _) => this.settingsWindow = null;
        }
        this.settingsWindow.Select(pane);
        this.settingsWindow.Show();
        if (this.settingsWindow.WindowState == WindowState.Minimized)
        {
            this.settingsWindow.WindowState = WindowState.Normal;
        }
        this.settingsWindow.Activate();
    }

    public void Quit() => Application.Current.Shutdown();

    public void Dispose()
    {
        foreach (var icon in this.icons.Values)
        {
            icon.Dispose();
        }
        this.icons.Clear();
        this.activeAppWatcher.Dispose();
        this.relativeTimeTimer?.Stop();
    }
}
