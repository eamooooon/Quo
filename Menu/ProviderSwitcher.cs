using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using CodexBar.Windows.Platform;
using CodexBar.Windows.Presentation;

namespace CodexBar.Windows.Menu;

public sealed record SwitcherSegment(string Key, string Title, string? IconResourceName, Color Brand, double? RemainingPercent);

/// Merged-icon provider switcher: Win11 Fluent segmented bar with clean icon-only tabs (when icons are enabled),
/// subtle elevated selection pill, and a brand-colored quota strip along the bottom of every provider tab.
public static class ProviderSwitcher
{
    public const string OverviewKey = "__overview__";
    private const double Gap = 3;
    private const double IconTabHeight = 32;
    private const double TextTabHeight = 30;
    private const double IconSize = 17;

    public static FrameworkElement Build(
        IReadOnlyList<SwitcherSegment> segments,
        string selectedKey,
        bool showsIcons,
        Palette palette,
        Action<string> onSelect)
    {
        var columns = Math.Max(1, Math.Min(segments.Count, showsIcons ? 7 : 4));
        var rows = (int)Math.Ceiling(segments.Count / (double)columns);
        columns = (int)Math.Ceiling(segments.Count / (double)rows);

        var grid = new UniformGrid
        {
            Columns = columns,
            Rows = rows,
        };
        foreach (var segment in segments)
        {
            grid.Children.Add(Segment(segment, segment.Key == selectedKey, showsIcons, rows, palette, onSelect));
        }

        return new Border
        {
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(10, 10, 10, 4),
            Padding = new Thickness(3),
            Background = Palette.Brush(palette.IsDark
                ? Color.FromArgb(0x26, 0x00, 0x00, 0x00)
                : Color.FromArgb(0x0A, 0x00, 0x00, 0x00)),
            BorderBrush = Palette.Brush(palette.CardBorder),
            BorderThickness = new Thickness(1),
            Child = grid,
        };
    }

    private static FrameworkElement Segment(
        SwitcherSegment segment,
        bool selected,
        bool showsIcons,
        int rowCount,
        Palette palette,
        Action<string> onSelect)
    {
        var iconColor = selected ? palette.Primary : palette.Secondary;
        var selectedBg = palette.IsDark
            ? Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF);
        var selectedBorder = palette.IsDark
            ? Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0x1A, 0x00, 0x00, 0x00);

        var border = new Border
        {
            CornerRadius = new CornerRadius(4),
            Margin = new Thickness(Gap / 2, rowCount > 1 ? 2 : 0, Gap / 2, rowCount > 1 ? 2 : 0),
            Height = showsIcons ? IconTabHeight : TextTabHeight,
            Background = selected ? Palette.Brush(selectedBg) : Brushes.Transparent,
            BorderBrush = selected ? Palette.Brush(selectedBorder) : Brushes.Transparent,
            BorderThickness = new Thickness(1),
            ToolTip = segment.Title,
            Cursor = System.Windows.Input.Cursors.Hand,
        };
        var layout = new Grid();
        border.Child = layout;

        if (showsIcons)
        {
            FrameworkElement icon = segment.Key == OverviewKey
                ? OverviewIcon(iconColor)
                : new Image
                {
                    Source = segment.IconResourceName == null ? null : ProviderIcons.Template(segment.IconResourceName, iconColor),
                    Width = IconSize,
                    Height = IconSize,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };
            icon.Opacity = selected ? 1.0 : 0.78;
            layout.Children.Add(icon);
        }
        else
        {
            var title = MenuElements.Text(
                segment.Title,
                Typography.Small,
                iconColor,
                selected ? FontWeights.SemiBold : FontWeights.Normal);
            title.HorizontalAlignment = HorizontalAlignment.Center;
            title.VerticalAlignment = VerticalAlignment.Center;
            title.Margin = new Thickness(4, 0, 4, 0);
            layout.Children.Add(title);
        }

        if (!selected)
        {
            border.MouseEnter += (_, _) => border.Background = Palette.Brush(palette.NavHoverBackground);
            border.MouseLeave += (_, _) => border.Background = Brushes.Transparent;
        }
        border.MouseLeftButtonUp += (_, args) =>
        {
            args.Handled = true;
            onSelect(segment.Key);
        };
        return border;
    }

    /// Minimal 2x2 rounded bento dashboard icon drawn as crisp vector tiles.
    private static FrameworkElement OverviewIcon(Color color)
    {
        var brush = Palette.Brush(color);
        var canvas = new Canvas
        {
            Width = 14,
            Height = 14,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        void Tile(double x, double y, double w, double h)
        {
            var rect = new System.Windows.Shapes.Rectangle
            {
                Width = w,
                Height = h,
                RadiusX = 1.6,
                RadiusY = 1.6,
                Fill = brush,
            };
            Canvas.SetLeft(rect, x);
            Canvas.SetTop(rect, y);
            canvas.Children.Add(rect);
        }
        // Asymmetric bento layout (tall left-top, short right-top, short left-bottom, tall right-bottom)
        Tile(0, 0, 6, 7.5);
        Tile(8, 0, 6, 4.5);
        Tile(0, 9.5, 6, 4.5);
        Tile(8, 6.5, 6, 7.5);
        return canvas;
    }
}
