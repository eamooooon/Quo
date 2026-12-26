using System;
using System.Windows.Media;
using Microsoft.Win32;

namespace CodexBar.Windows.Platform;

/// Windows appearance mapped onto the Mac semantic colors used by CodexBar (labelColor, secondaryLabelColor, ...).
public static class SystemTheme
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string DwmKey = @"Software\Microsoft\Windows\DWM";

    public static bool AppsUseDarkMode => ReadDword(PersonalizeKey, "AppsUseLightTheme") == 0;

    /// Controls taskbar / system tray appearance on Windows 10 & 11 (independent of app dark mode).
    public static bool SystemUsesLightTheme => ReadDword(PersonalizeKey, "SystemUsesLightTheme") == 1;

    /// Windows accent color from DWM (ABGR DWORD), falling back to Win11 Fluent blue.
    public static Color? SystemAccentColor
    {
        get
        {
            var raw = ReadDword(DwmKey, "AccentColor");
            if (raw == null)
            {
                return null;
            }
            var value = unchecked((uint)raw.Value);
            var r = (byte)(value & 0xFF);
            var g = (byte)((value >> 8) & 0xFF);
            var b = (byte)((value >> 16) & 0xFF);
            return Color.FromRgb(r, g, b);
        }
    }

    private static int? ReadDword(string keyPath, string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(keyPath);
        return key?.GetValue(name) is int value ? value : null;
    }
}

/// Semantic palette for the current appearance (Windows 11 Fluent Design tokens).
public sealed class Palette
{
    public bool IsDark { get; }
    public Color Primary { get; }
    public Color Secondary { get; }
    public Color Tertiary { get; }
    public Color Separator { get; }
    public Color ProgressTrack { get; }
    public Color Accent { get; }
    public Color AccentForeground { get; }
    public Color SelectionText { get; }
    public Color Error { get; }
    public Color Fill { get; }
    public Color WindowBackground { get; }
    public Color GroupBackground { get; }
    public Color SidebarBackground { get; }
    public Color NavSelectionBackground { get; }
    public Color NavHoverBackground { get; }
    public Color CardBackground { get; }
    public Color CardBorder { get; }
    public Color CardDivider { get; }
    public Color AccentText { get; }
    public Color MenuBackground { get; }
    public Color MenuBorder { get; }

    private Palette(bool dark)
    {
        this.IsDark = dark;
        var baseAccent = SystemTheme.SystemAccentColor ?? (dark ? Color.FromRgb(0x60, 0xCD, 0xFF) : Color.FromRgb(0x00, 0x67, 0xC0));
        this.Accent = dark ? EnsureLightAccent(baseAccent) : baseAccent;
        this.AccentText = this.Accent;
        this.AccentForeground = PerceivedLuminance(this.Accent) > 0.52 ? Color.FromRgb(0x00, 0x00, 0x00) : Colors.White;
        // Translucent tint over Win11 native Acrylic backdrop (or opaque fallback on older Windows).
        this.MenuBackground = WindowEffects.SupportsSystemBackdrop
            ? (dark ? Color.FromArgb(0xA6, 0x20, 0x20, 0x22) : Color.FromArgb(0xB0, 0xF8, 0xF8, 0xFA))
            : (dark ? Color.FromArgb(0xF0, 0x26, 0x26, 0x28) : Color.FromArgb(0xF2, 0xF6, 0xF6, 0xF7));
        this.MenuBorder = dark ? Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x1A, 0x00, 0x00, 0x00);
        this.SelectionText = this.AccentForeground;
        if (dark)
        {
            this.Primary = Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF);
            this.Secondary = Color.FromArgb(0xA6, 0xFF, 0xFF, 0xFF);
            this.Tertiary = Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF);
            this.Separator = Color.FromArgb(0x19, 0xFF, 0xFF, 0xFF);
            this.ProgressTrack = Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF);
            this.Error = Color.FromRgb(0xFF, 0x99, 0xA4);
            this.Fill = Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF);
            this.WindowBackground = Color.FromRgb(0x20, 0x20, 0x20);
            this.GroupBackground = Color.FromArgb(0x0D, 0xFF, 0xFF, 0xFF);
            this.SidebarBackground = Colors.Transparent;
            this.NavSelectionBackground = Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF);
            this.NavHoverBackground = Color.FromArgb(0x0B, 0xFF, 0xFF, 0xFF);
            this.CardBackground = Color.FromArgb(0x0D, 0xFF, 0xFF, 0xFF);
            this.CardBorder = Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF);
            this.CardDivider = Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF);
        }
        else
        {
            this.Primary = Color.FromArgb(0xE4, 0x00, 0x00, 0x00);
            this.Secondary = Color.FromArgb(0x9E, 0x00, 0x00, 0x00);
            this.Tertiary = Color.FromArgb(0x60, 0x00, 0x00, 0x00);
            this.Separator = Color.FromArgb(0x14, 0x00, 0x00, 0x00);
            this.ProgressTrack = Color.FromArgb(0x1F, 0x00, 0x00, 0x00);
            this.Error = Color.FromRgb(0xC4, 0x2B, 0x1C);
            this.Fill = Color.FromArgb(0x0B, 0x00, 0x00, 0x00);
            this.WindowBackground = Color.FromRgb(0xF3, 0xF3, 0xF3);
            this.GroupBackground = Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF);
            this.SidebarBackground = Colors.Transparent;
            this.NavSelectionBackground = Color.FromArgb(0x0D, 0x00, 0x00, 0x00);
            this.NavHoverBackground = Color.FromArgb(0x08, 0x00, 0x00, 0x00);
            this.CardBackground = Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF);
            this.CardBorder = Color.FromArgb(0x12, 0x00, 0x00, 0x00);
            this.CardDivider = Color.FromArgb(0x10, 0x00, 0x00, 0x00);
        }
    }

    private static double PerceivedLuminance(Color color) =>
        (0.299 * color.R + 0.587 * color.G + 0.114 * color.B) / 255.0;

    /// Lightens dark Windows accent colors slightly so they stay legible on dark Mica surfaces.
    private static Color EnsureLightAccent(Color color)
    {
        if (PerceivedLuminance(color) >= 0.48)
        {
            return color;
        }
        return Color.FromRgb(
            (byte)Math.Min(255, color.R + (255 - color.R) * 0.42),
            (byte)Math.Min(255, color.G + (255 - color.G) * 0.42),
            (byte)Math.Min(255, color.B + (255 - color.B) * 0.42));
    }

    public static Palette Current => new(SystemTheme.AppsUseDarkMode);

    public static SolidColorBrush Brush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}

/// Mac font roles (headline/body/subheadline/footnote/caption) in Windows DIPs.
public static class Typography
{
    public static readonly FontFamily Family = new("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI");
    public static readonly FontFamily Symbols = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    public const double Headline = 13.5;
    public const double Body = 13;
    public const double Subheadline = 11.5;
    public const double Footnote = 11;
    public const double Caption = 11;
    public const double Small = 11;
}
