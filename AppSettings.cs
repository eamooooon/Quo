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
    /// "global" (inherit), "custom" (use Thresholds), or "off" (disabled for this provider).
    public string Mode { get; set; } = "global";
    public List<int> Thresholds { get; set; } = new() { 50, 20 };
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
    /// Remaining-percent thresholds (CodexBarCore `QuotaWarningThresholds.defaults`).
    public List<int> QuotaWarningThresholds { get; set; } = new() { 50, 20 };
    public Dictionary<string, ProviderQuotaWarningOverride> ProviderQuotaWarnings { get; set; } = new();

    public ProviderQuotaWarningOverride GetProviderQuotaWarning(string provider) =>
        this.ProviderQuotaWarnings.TryGetValue(provider, out var value)
            ? value
            : new ProviderQuotaWarningOverride { Mode = "global", Thresholds = new List<int>(this.QuotaWarningThresholds) };

    public void SetProviderQuotaWarning(string provider, string mode, List<int>? thresholds = null)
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
            Thresholds = thresholds ?? new List<int>(current.Thresholds.Count > 0 ? current.Thresholds : this.QuotaWarningThresholds),
        };
    }

    public List<int> EffectiveQuotaWarningThresholds(string provider)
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
                return ov.Thresholds.Where(t => t > 0 && t < 100).Distinct().OrderBy(t => t).ToList();
            }
        }
        return this.QuotaWarningThresholds.Where(t => t > 0 && t < 100).Distinct().OrderBy(t => t).ToList();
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
