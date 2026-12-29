using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using CodexBar.Windows.Platform;
using CodexBar.Windows.Presentation;

namespace CodexBar.Windows.Menu;

public sealed record SwitcherSegment(string Key, string Title, string? IconResourceName, Color Brand, double? RemainingPercent);

/// Merged-icon provider switcher: Win11 Fluent segmented bar with a spring-animated sliding selection pill.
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
        Action<string> onSelect,
        string? previousSelectedKey = null,
        bool animatePill = false)
    {
        var columns = Math.Max(1, Math.Min(segments.Count, showsIcons ? 7 : 4));
        var rows = (int)Math.Ceiling(segments.Count / (double)columns);
        columns = (int)Math.Ceiling(segments.Count / (double)rows);

        var selectedIndex = -1;
        var previousIndex = -1;
        for (var i = 0; i < segments.Count; i++)
        {
            if (segments[i].Key == selectedKey) selectedIndex = i;
            if (previousSelectedKey != null && segments[i].Key == previousSelectedKey) previousIndex = i;
        }

        var selectedBg = palette.IsDark
            ? Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF);
        var selectedBorder = palette.IsDark
            ? Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0x1A, 0x00, 0x00, 0x00);

        var pillTransform = new TranslateTransform();
        var pill = new Border
        {
            CornerRadius = new CornerRadius(4),
            Background = Palette.Brush(selectedBg),
            BorderBrush = Palette.Brush(selectedBorder),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            RenderTransform = pillTransform,
            Visibility = selectedIndex >= 0 ? Visibility.Visible : Visibility.Collapsed,
        };

        var grid = new UniformGrid
        {
            Columns = columns,
            Rows = rows,
        };
        var tabBorders = new List<Border>(segments.Count);
        FrameworkElement? selectedIconOrTitle = null;
        for (var i = 0; i < segments.Count; i++)
        {
            var isSelected = i == selectedIndex;
            var (tab, innerVisual) = Segment(segments[i], isSelected, showsIcons, rows, palette, onSelect);
            if (isSelected)
            {
                selectedIconOrTitle = innerVisual;
            }
            tabBorders.Add(tab);
            grid.Children.Add(tab);
        }

        var host = new Grid();
        host.Children.Add(pill);
        host.Children.Add(grid);

        void PlacePill(bool shouldAnimate)
        {
            if (selectedIndex < 0 || selectedIndex >= tabBorders.Count)
            {
                return;
            }
            var targetTab = tabBorders[selectedIndex];
            if (targetTab.ActualWidth <= 0 || targetTab.ActualHeight <= 0)
            {
                return;
            }
            var targetPos = targetTab.TranslatePoint(new Point(0, 0), host);
            pill.Width = targetTab.ActualWidth;
            pill.Height = targetTab.ActualHeight;

            if (shouldAnimate && previousIndex >= 0 && previousIndex != selectedIndex && previousIndex < tabBorders.Count)
            {
                var prevTab = tabBorders[previousIndex];
                var prevPos = prevTab.TranslatePoint(new Point(0, 0), host);
                pillTransform.BeginAnimation(
                    TranslateTransform.XProperty,
                    Motion.Spring(prevPos.X, targetPos.X, 290, amplitude: 0.24));
                pillTransform.BeginAnimation(
                    TranslateTransform.YProperty,
                    Motion.Spring(prevPos.Y, targetPos.Y, 260, amplitude: 0.24));
                if (selectedIconOrTitle != null)
                {
                    Motion.PlayIconPop(selectedIconOrTitle);
                }
            }
            else
            {
                pillTransform.BeginAnimation(TranslateTransform.XProperty, null);
                pillTransform.BeginAnimation(TranslateTransform.YProperty, null);
                pillTransform.X = targetPos.X;
                pillTransform.Y = targetPos.Y;
            }
        }

        var positioned = false;
        host.Loaded += (_, _) =>
        {
            if (positioned) return;
            positioned = true;
            PlacePill(animatePill);
        };
        host.SizeChanged += (_, _) =>
        {
            if (!positioned) return;
            PlacePill(shouldAnimate: false);
        };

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
            Child = host,
        };
    }

    private static (Border Tab, FrameworkElement Inner) Segment(
        SwitcherSegment segment,
        bool selected,
        bool showsIcons,
        int rowCount,
        Palette palette,
        Action<string> onSelect)
    {
        var iconColor = selected ? palette.Primary : palette.Secondary;

        var border = new Border
        {
            CornerRadius = new CornerRadius(4),
            Margin = new Thickness(Gap / 2, rowCount > 1 ? 2 : 0, Gap / 2, rowCount > 1 ? 2 : 0),
            Height = showsIcons ? IconTabHeight : TextTabHeight,
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(1),
            ToolTip = segment.Title,
            Cursor = System.Windows.Input.Cursors.Hand,
        };
        var layout = new Grid();
        border.Child = layout;

        FrameworkElement inner;
        if (showsIcons)
        {
            inner = segment.Key == OverviewKey
                ? OverviewIcon(iconColor)
                : new Image
                {
                    Source = segment.IconResourceName == null ? null : ProviderIcons.Template(segment.IconResourceName, iconColor),
                    Width = IconSize,
                    Height = IconSize,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };
            inner.Opacity = selected ? 1.0 : 0.78;
            layout.Children.Add(inner);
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
            inner = title;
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
        return (border, inner);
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
