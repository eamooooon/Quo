using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodexBar.Windows;

public enum RefreshFrequency
{
    Manual,
    OneMinute,
    TwoMinutes,
    FiveMinutes,
    FifteenMinutes,
    ThirtyMinutes,
}

public enum MenuBarDisplayMode
{
    Percent,
    Pace,
    Both,
}

public enum TrayIconMode
{
    /// Follow the provider currently selected in the CodexBar flyout.
    SelectedProvider,
    /// Automatically follow the active foreground application (Cursor, Antigravity, Codex, etc.).
    ActiveApp,
    /// Automatically show the provider with the highest usage.
    HighestUsage,
    /// Independently pick any provider's quota window for the top and bottom bars.
    CustomBars,
}

public sealed class ProviderQuotaWarningOverride
{
    /// "global" (inherit), "custom" (use provider-specific thresholds/amounts), or "off" (disabled for this provider).
    public string Mode { get; set; } = "global";
    /// 5-hour / session remaining-percent thresholds (empty = off).
    public List<int> Thresholds { get; set; } = new() { 50, 20 };
    /// Weekly remaining-percent thresholds (null = inherit Thresholds for backward compatibility, empty = off).
    public List<int>? WeeklyThresholds { get; set; }
    /// Balance-based providers (DeepSeek / dsh): alert when remaining balance drops at or below this amount.
    public double? LowBalanceThreshold { get; set; }
    /// Balance-based providers (DeepSeek / dsh): alert when today's spend reaches or exceeds this amount.
    public double? DailySpendThreshold { get; set; }
}

/// Desktop preferences. Keys and defaults mirror the Mac `SettingsStore` (Sources/CodexBar/SettingsStore.swift);
/// provider enablement and credentials stay in the CLI's ~/.codexbar/config.json.
public sealed class AppSettings
{
    public string AppLanguage { get; set; } = "system";
    /// Codex usage statistics: "current" (signed-in account) or "all" (other accounts, relays, unattributed).
    public string CodexUsageScope { get; set; } = "current";
    public bool LaunchAtLogin { get; set; }
    public RefreshFrequency RefreshFrequency { get; set; } = RefreshFrequency.FiveMinutes;
    public bool RefreshAllProvidersOnMenuOpen { get; set; }
    public bool StatusChecksEnabled { get; set; } = true;
    public bool UsageBarsShowUsed { get; set; }
    public bool ResetTimesShowAbsolute { get; set; }
    public bool PaceVisible { get; set; } = true;
    public bool QuotaWarningMarkersVisible { get; set; } = true;
    public bool ShowOptionalCreditsAndExtraUsage { get; set; } = true;
    public bool ShowAntigravityClaudeQuota { get; set; } = true;
    public int PanelOpacityPercent { get; set; } = 30;
    public bool ProviderChangelogLinksEnabled { get; set; }
    public bool HidePersonalInfo { get; set; }
    public bool MergeIcons { get; set; } = true;
    public bool SwitcherShowsIcons { get; set; } = true;
    public bool MenuBarShowsBrandIconWithPercent { get; set; }
    public bool MenuBarShowsHighestUsage { get; set; }
    public TrayIconMode? TrayIconMode { get; set; }
    /// Encoded as "{provider}:{slot}" (e.g. "codex:primary", "antigravity:extra:antigravity-quota-summary-gemini-5h") or "none".
    public string? TrayTopBarMetric { get; set; }
    public string? TrayBottomBarMetric { get; set; }
    public MenuBarDisplayMode MenuBarDisplayMode { get; set; } = MenuBarDisplayMode.Percent;

    [JsonIgnore]
    public TrayIconMode EffectiveTrayIconMode =>
        this.TrayIconMode ?? (this.MenuBarShowsHighestUsage ? Windows.TrayIconMode.HighestUsage : Windows.TrayIconMode.SelectedProvider);
    public bool TokenCostUsageEnabled { get; set; } = true;
    public bool QuotaWarningNotificationsEnabled { get; set; }
    /// AIHOT reset-tracking monitor (polls only enabled supported providers: codex/antigravity/claude/minimax).
    public bool ResetWatchEnabled { get; set; } = true;
    public bool ResetWatchNotifyEnabled { get; set; } = true;
    /// Polling interval in minutes (0 = manual only).
    public int ResetWatchIntervalMinutes { get; set; } = 15;
    /// 5-hour / session remaining-percent thresholds (empty = off).
    public List<int> QuotaWarningThresholds { get; set; } = new() { 50, 20 };
    /// Weekly remaining-percent thresholds (null = mirror QuotaWarningThresholds for backward compatibility, empty = off).
    public List<int>? WeeklyQuotaWarningThresholds { get; set; }
    /// Global balance/spend alert thresholds for balance-based API providers (e.g. DeepSeek, dsh).
    public double? GlobalLowBalanceThreshold { get; set; }
    public double? GlobalDailySpendThreshold { get; set; }
    public Dictionary<string, ProviderQuotaWarningOverride> ProviderQuotaWarnings { get; set; } = new();

    public List<int> EffectiveGlobalWeeklyThresholds() =>
        this.WeeklyQuotaWarningThresholds ?? new List<int>(this.QuotaWarningThresholds);

    public ProviderQuotaWarningOverride GetProviderQuotaWarning(string provider)
    {
        if (this.ProviderQuotaWarnings.TryGetValue(provider, out var value))
        {
            return value;
        }
        return new ProviderQuotaWarningOverride
        {
            Mode = "global",
            Thresholds = new List<int>(this.QuotaWarningThresholds),
            WeeklyThresholds = new List<int>(this.EffectiveGlobalWeeklyThresholds()),
        };
    }

    public void SetProviderQuotaWarning(
        string provider,
        string mode,
        List<int>? thresholds = null,
        List<int>? weeklyThresholds = null,
        double? lowBalanceThreshold = null,
        double? dailySpendThreshold = null,
        bool updateAmounts = false)
    {
        if (mode == "global")
        {
            this.ProviderQuotaWarnings.Remove(provider);
            return;
        }
        var current = this.GetProviderQuotaWarning(provider);
        this.ProviderQuotaWarnings[provider] = new ProviderQuotaWarningOverride
        {
            Mode = mode,
            Thresholds = thresholds ?? new List<int>(current.Thresholds),
            WeeklyThresholds = weeklyThresholds ?? (current.WeeklyThresholds != null ? new List<int>(current.WeeklyThresholds) : new List<int>(this.EffectiveGlobalWeeklyThresholds())),
            LowBalanceThreshold = updateAmounts ? lowBalanceThreshold : current.LowBalanceThreshold,
            DailySpendThreshold = updateAmounts ? dailySpendThreshold : current.DailySpendThreshold,
        };
    }

    public List<int> EffectiveQuotaWarningThresholds(string provider, bool isWeekly = false)
    {
        if (!this.QuotaWarningNotificationsEnabled)
        {
            return new List<int>();
        }
        if (this.ProviderQuotaWarnings.TryGetValue(provider, out var ov))
        {
            if (ov.Mode == "off")
            {
                return new List<int>();
            }
            if (ov.Mode == "custom")
            {
                var src = isWeekly ? (ov.WeeklyThresholds ?? ov.Thresholds) : ov.Thresholds;
                return src.Where(t => t > 0 && t < 100).Distinct().OrderBy(t => t).ToList();
            }
        }
        var globalSrc = isWeekly ? this.EffectiveGlobalWeeklyThresholds() : this.QuotaWarningThresholds;
        return globalSrc.Where(t => t > 0 && t < 100).Distinct().OrderBy(t => t).ToList();
    }

    public double? EffectiveLowBalanceThreshold(string provider)
    {
        if (!this.QuotaWarningNotificationsEnabled)
        {
            return null;
        }
        if (this.ProviderQuotaWarnings.TryGetValue(provider, out var ov))
        {
            if (ov.Mode == "off") return null;
            if (ov.Mode == "custom") return ov.LowBalanceThreshold is > 0 ? ov.LowBalanceThreshold : null;
        }
        return this.GlobalLowBalanceThreshold is > 0 ? this.GlobalLowBalanceThreshold : null;
    }

    public double? EffectiveDailySpendThreshold(string provider)
    {
        if (!this.QuotaWarningNotificationsEnabled)
        {
            return null;
        }
        if (this.ProviderQuotaWarnings.TryGetValue(provider, out var ov))
        {
            if (ov.Mode == "off") return null;
            if (ov.Mode == "custom") return ov.DailySpendThreshold is > 0 ? ov.DailySpendThreshold : null;
        }
        return this.GlobalDailySpendThreshold is > 0 ? this.GlobalDailySpendThreshold : null;
    }
    public string? SelectedMenuProvider { get; set; }
    public bool MergedMenuLastSelectedWasOverview { get; set; }
    public bool ProvidersSortedAlphabetically { get; set; }
    public string PreferredCurrencyCode { get; set; } = "auto";
    public string? CliPath { get; set; }

    [JsonIgnore]
    public TimeSpan? RefreshInterval => this.RefreshFrequency switch
    {
        RefreshFrequency.Manual => null,
        RefreshFrequency.OneMinute => TimeSpan.FromMinutes(1),
        RefreshFrequency.TwoMinutes => TimeSpan.FromMinutes(2),
        RefreshFrequency.FiveMinutes => TimeSpan.FromMinutes(5),
        RefreshFrequency.FifteenMinutes => TimeSpan.FromMinutes(15),
        RefreshFrequency.ThirtyMinutes => TimeSpan.FromMinutes(30),
        _ => TimeSpan.FromMinutes(5),
    };

    public static string Directory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CodexBar");

    public static string FilePath => Path.Combine(Directory, "windows-settings.json");

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public event Action? Changed;

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Options);
                if (loaded != null)
                {
                    return loaded;
                }
            }
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            // Unreadable settings must not be overwritten; run with defaults and keep the file for inspection.
            var settings = new AppSettings { readOnly = true };
            return settings;
        }
        return new AppSettings();
    }

    private bool readOnly;

    public void Save()
    {
        if (!this.readOnly)
        {
            System.IO.Directory.CreateDirectory(Directory);
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, Options));
            File.Move(temp, FilePath, overwrite: true);
        }
        this.Changed?.Invoke();
    }
}
