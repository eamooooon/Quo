using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using CodexBar.Windows.Menu;
using CodexBar.Windows.Platform;

namespace CodexBar.Windows.Settings;

/// Modern Windows 11 Fluent / Linear-inspired settings form builder.
public sealed class FormBuilder
{
    private readonly Palette palette;

    public FormBuilder(Palette palette)
    {
        this.palette = palette;
        this.Root = new StackPanel
        {
            Margin = new Thickness(32, 24, 32, 36),
            MaxWidth = 780,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
    }

    public StackPanel Root { get; }

    public void Title(string text, string? subtitle = null)
    {
        var title = MenuElements.Text(text, 24, this.palette.Primary, FontWeights.SemiBold);
        title.Margin = new Thickness(0, 0, 0, subtitle == null ? 18 : 4);
        this.Root.Children.Add(title);
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            var sub = MenuElements.Text(subtitle, Typography.Body, this.palette.Secondary, wrapping: TextWrapping.Wrap);
            sub.Margin = new Thickness(0, 0, 0, 18);
            this.Root.Children.Add(sub);
        }
    }

    public Section Section(string? header = null, string? footer = null)
    {
        if (header != null)
        {
            var label = MenuElements.Text(header, Typography.Footnote + 0.5, this.palette.Secondary, FontWeights.SemiBold);
            label.Margin = new Thickness(4, 2, 0, 8);
            this.Root.Children.Add(label);
        }
        var section = new Section(this.palette);
        this.Root.Children.Add(section.Container);
        if (footer != null)
        {
            var note = MenuElements.Text(footer, Typography.Footnote, this.palette.Tertiary, wrapping: TextWrapping.Wrap);
            note.Margin = new Thickness(4, 6, 4, 0);
            this.Root.Children.Add(note);
        }
        section.Container.Margin = new Thickness(0, 0, 0, footer == null ? 20 : 6);
        if (footer != null)
        {
            this.Root.Children.Add(new Border { Height = 14 });
        }
        return section;
    }

    public Section SectionWithHeader(FrameworkElement header, string? footer = null)
    {
        header.Margin = new Thickness(4, 2, 2, 8);
        this.Root.Children.Add(header);
        var section = new Section(this.palette);
        this.Root.Children.Add(section.Container);
        if (footer != null)
        {
            var note = MenuElements.Text(footer, Typography.Footnote, this.palette.Tertiary, wrapping: TextWrapping.Wrap);
            note.Margin = new Thickness(4, 6, 4, 0);
            this.Root.Children.Add(note);
        }
        section.Container.Margin = new Thickness(0, 0, 0, footer == null ? 20 : 6);
        if (footer != null)
        {
            this.Root.Children.Add(new Border { Height = 14 });
        }
        return section;
    }

    public void Add(UIElement element) => this.Root.Children.Add(element);

    /// Clean inline segmented pill control for 2-3 mutually exclusive choices.
    public static FrameworkElement BuildSegmented<T>(
        Palette palette,
        IEnumerable<(T Value, string Label)> options,
        T selected,
        Action<T> changed,
        bool enabled = true)
    {
        var items = options.ToList();
        var selectedBg = palette.IsDark
            ? Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0xF5, 0xFF, 0xFF, 0xFF);
        var selectedBorder = palette.IsDark
            ? Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0x18, 0x00, 0x00, 0x00);
        var trackBg = palette.IsDark
            ? Color.FromArgb(0x26, 0x00, 0x00, 0x00)
            : Color.FromArgb(0x0B, 0x00, 0x00, 0x00);

        var row = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (value, label) in items)
        {
            var isSelected = EqualityComparer<T>.Default.Equals(value, selected);
            var text = MenuElements.Text(
                label,
                Typography.Footnote + 0.5,
                isSelected ? palette.Primary : palette.Secondary,
                isSelected ? FontWeights.Medium : FontWeights.Normal);
            text.VerticalAlignment = VerticalAlignment.Center;
            text.HorizontalAlignment = HorizontalAlignment.Center;

            var seg = new Border
            {
                Height = 26,
                Padding = new Thickness(11, 0, 11, 0),
                CornerRadius = new CornerRadius(5),
                Background = isSelected ? Palette.Brush(selectedBg) : Brushes.Transparent,
                BorderBrush = isSelected ? Palette.Brush(selectedBorder) : Brushes.Transparent,
                BorderThickness = new Thickness(1),
                Child = text,
                Cursor = enabled && !isSelected ? Cursors.Hand : Cursors.Arrow,
            };
            if (!isSelected && enabled)
            {
                var captured = value;
                seg.MouseEnter += (_, _) => seg.Background = Palette.Brush(palette.NavHoverBackground);
                seg.MouseLeave += (_, _) => seg.Background = Brushes.Transparent;
                seg.MouseLeftButtonUp += (_, args) =>
                {
                    args.Handled = true;
                    changed(captured);
                };
            }
            row.Children.Add(seg);
        }

        return new Border
        {
            CornerRadius = new CornerRadius(7),
            Background = Palette.Brush(trackBg),
            BorderBrush = Palette.Brush(palette.CardBorder),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(2),
            Child = row,
            IsEnabled = enabled,
            Opacity = enabled ? 1.0 : 0.45,
            VerticalAlignment = VerticalAlignment.Center,
        };
    }

    /// Clean pill button (replaces clunky default WPF white-box Button).
    public static FrameworkElement BuildPillButton(
        Palette palette,
        string text,
        string? glyph,
        Action onClick,
        bool accent = false,
        bool ghost = false,
        bool danger = false,
        bool enabled = true)
    {
        var fg = accent
            ? Colors.White
            : (danger ? Color.FromRgb(0xDC, 0x35, 0x45) : (ghost ? palette.Secondary : palette.Primary));
        var hoverFg = accent ? Colors.White : (danger ? Color.FromRgb(0xC8, 0x23, 0x33) : palette.Primary);
        var bg = accent
            ? palette.Accent
            : (ghost ? Colors.Transparent : palette.CardBackground);
        var hoverBg = accent
            ? Color.FromArgb(0xDD, palette.Accent.R, palette.Accent.G, palette.Accent.B)
            : (danger ? Color.FromArgb(0x18, 0xDC, 0x35, 0x45) : palette.NavHoverBackground);
        var border = accent || ghost ? Colors.Transparent : palette.CardBorder;

        var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        TextBlock? iconEl = null;
        if (!string.IsNullOrEmpty(glyph))
        {
            iconEl = new TextBlock
            {
                Text = glyph,
                FontFamily = Typography.Symbols,
                FontSize = 12,
                Foreground = Palette.Brush(fg),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0),
            };
            content.Children.Add(iconEl);
        }
        var labelEl = MenuElements.Text(text, Typography.Footnote + 0.5, fg, accent ? FontWeights.Medium : FontWeights.Normal);
        labelEl.VerticalAlignment = VerticalAlignment.Center;
        content.Children.Add(labelEl);

        var btn = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 5, 12, 5),
            Background = Palette.Brush(bg),
            BorderBrush = Palette.Brush(border),
            BorderThickness = new Thickness(accent || ghost ? 0 : 1),
            Child = content,
            Cursor = enabled ? Cursors.Hand : Cursors.Arrow,
            IsEnabled = enabled,
            Opacity = enabled ? 1.0 : 0.45,
            VerticalAlignment = VerticalAlignment.Center,
        };
        btn.MouseEnter += (_, _) =>
        {
            if (!btn.IsEnabled) return;
            btn.Background = Palette.Brush(hoverBg);
            labelEl.Foreground = Palette.Brush(hoverFg);
            if (iconEl != null) iconEl.Foreground = Palette.Brush(hoverFg);
        };
        btn.MouseLeave += (_, _) =>
        {
            btn.Background = Palette.Brush(bg);
            labelEl.Foreground = Palette.Brush(fg);
            if (iconEl != null) iconEl.Foreground = Palette.Brush(fg);
        };
        btn.MouseLeftButtonUp += (_, args) =>
        {
            if (!btn.IsEnabled) return;
            args.Handled = true;
            onClick();
        };
        return btn;
    }

    /// Prefix-embedded numeric/text input (e.g. "¥ [ 5.00 ]") that commits on Enter or focus loss.
    public static FrameworkElement BuildPrefixedInput(
        Palette palette,
        string prefix,
        string initialValue,
        string placeholder,
        double width,
        Action<string> onCommit,
        bool enabled = true)
    {
        var box = new TextBox
        {
            Text = initialValue,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = Palette.Brush(palette.Primary),
            CaretBrush = Palette.Brush(palette.Primary),
            FontFamily = Typography.Family,
            FontSize = Typography.Body,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(0),
            IsEnabled = enabled,
        };
        var ph = MenuElements.Text(placeholder, Typography.Footnote, palette.Tertiary);
        ph.IsHitTestVisible = false;
        ph.VerticalAlignment = VerticalAlignment.Center;
        ph.Visibility = string.IsNullOrEmpty(initialValue) ? Visibility.Visible : Visibility.Collapsed;
        box.TextChanged += (_, _) => ph.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

        var inputGrid = new Grid();
        inputGrid.Children.Add(box);
        inputGrid.Children.Add(ph);

        var inner = new Grid();
        inner.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        inner.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var pre = MenuElements.Text(prefix, Typography.Footnote, palette.Secondary);
        pre.VerticalAlignment = VerticalAlignment.Center;
        pre.Margin = new Thickness(0, 0, 5, 0);
        inner.Children.Add(pre);
        Grid.SetColumn(inputGrid, 1);
        inner.Children.Add(inputGrid);

        var border = new Border
        {
            Width = width,
            Height = 28,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 0, 8, 0),
            Background = Palette.Brush(palette.IsDark ? Color.FromArgb(0x24, 0x00, 0x00, 0x00) : Color.FromArgb(0xE8, 0xFF, 0xFF, 0xFF)),
            BorderBrush = Palette.Brush(palette.CardBorder),
            BorderThickness = new Thickness(1),
            Child = inner,
            IsEnabled = enabled,
            Opacity = enabled ? 1.0 : 0.45,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var lastCommitted = initialValue;
        void Commit()
        {
            var val = box.Text.Trim();
            if (val != lastCommitted)
            {
                lastCommitted = val;
                onCommit(val);
            }
        }
        box.GotKeyboardFocus += (_, _) => border.BorderBrush = Palette.Brush(palette.Accent);
        box.LostKeyboardFocus += (_, _) =>
        {
            border.BorderBrush = Palette.Brush(palette.CardBorder);
            Commit();
        };
        box.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Enter)
            {
                Commit();
                Keyboard.ClearFocus();
                args.Handled = true;
            }
        };
        return border;
    }
}

public sealed class Section
{
    private readonly Palette palette;
    private readonly StackPanel rows = new();

    public Section(Palette palette)
    {
        this.palette = palette;
        this.Container = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = Palette.Brush(palette.CardBackground),
            BorderBrush = Palette.Brush(palette.CardBorder),
            BorderThickness = new Thickness(1),
            Child = this.rows,
        };
    }

    public Border Container { get; }

    private void AddRow(FrameworkElement row)
    {
        if (this.rows.Children.Count > 0)
        {
            this.rows.Children.Add(new Border
            {
                Height = 1,
                Background = Palette.Brush(this.palette.CardDivider),
                Margin = new Thickness(16, 0, 16, 0),
            });
        }
        this.rows.Children.Add(row);
    }

    public FrameworkElement Row(
        string title,
        string? subtitle,
        FrameworkElement? control,
        bool enabled = true,
        FrameworkElement? leadingIcon = null)
    {
        var grid = new Grid { Margin = new Thickness(16, 12, 16, 12), MinHeight = 28, IsEnabled = enabled, Opacity = enabled ? 1.0 : 0.45 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        if (leadingIcon != null)
        {
            leadingIcon.Margin = new Thickness(0, 0, 12, 0);
            leadingIcon.VerticalAlignment = VerticalAlignment.Center;
            grid.Children.Add(leadingIcon);
        }

        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(MenuElements.Text(title, Typography.Body, this.palette.Primary, wrapping: TextWrapping.Wrap));
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            var detail = MenuElements.Text(subtitle, Typography.Footnote, this.palette.Secondary, wrapping: TextWrapping.Wrap);
            detail.Margin = new Thickness(0, 2, 0, 0);
            labels.Children.Add(detail);
        }
        Grid.SetColumn(labels, 1);
        grid.Children.Add(labels);

        if (control != null)
        {
            control.Margin = new Thickness(18, 0, 0, 0);
            control.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(control, 2);
            grid.Children.Add(control);
        }
        this.AddRow(grid);
        return grid;
    }

    /// `LabeledContent` with a secondary value (`ProviderDetailInfoRow`).
    public FrameworkElement Info(string title, string value)
    {
        var text = MenuElements.Text(value, Typography.Body, this.palette.Secondary, wrapping: TextWrapping.Wrap, maxLines: 2);
        text.TextAlignment = TextAlignment.Right;
        text.MaxWidth = 380;
        text.ToolTip = value;
        return this.Row(title, null, text);
    }

    public ToggleSwitch Toggle(string title, string? subtitle, bool value, Action<bool> changed, bool enabled = true)
    {
        var toggle = new ToggleSwitch(value) { IsEnabled = enabled };
        toggle.Toggled += changed;
        this.Row(title, subtitle, toggle, enabled);
        return toggle;
    }

    public FrameworkElement Segmented<T>(
        string title,
        string? subtitle,
        IEnumerable<(T Value, string Label)> options,
        T selected,
        Action<T> changed,
        bool enabled = true)
    {
        var seg = FormBuilder.BuildSegmented(this.palette, options, selected, changed, enabled);
        this.Row(title, subtitle, seg, enabled);
        return seg;
    }

    public ComboBox Picker<T>(string title, string? subtitle, IEnumerable<(T Value, string Label)> options, T selected, Action<T> changed, bool enabled = true)
    {
        var items = options.ToList();
        var combo = new ComboBox { MinWidth = 176, Height = 30, FontFamily = Typography.Family, FontSize = Typography.Body, IsEnabled = enabled };
        foreach (var (_, label) in items)
        {
            combo.Items.Add(label);
        }
        combo.SelectedIndex = Math.Max(0, items.FindIndex(item => EqualityComparer<T>.Default.Equals(item.Value, selected)));
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedIndex >= 0)
            {
                changed(items[combo.SelectedIndex].Value);
            }
        };
        this.Row(title, subtitle, combo, enabled);
        return combo;
    }

    public void Text(string text, Color? color = null)
    {
        var block = MenuElements.Text(text, Typography.Footnote, color ?? this.palette.Secondary, wrapping: TextWrapping.Wrap);
        block.Margin = new Thickness(16, 12, 16, 12);
        this.AddRow(block);
    }

    public void Custom(FrameworkElement element)
    {
        element.Margin = new Thickness(16, 12, 16, 12);
        this.AddRow(element);
    }

    public FrameworkElement Button(string title, string? subtitle, string buttonTitle, Action action, bool enabled = true, string? glyph = null)
    {
        var btn = FormBuilder.BuildPillButton(this.palette, buttonTitle, glyph, action, enabled: enabled);
        this.Row(title, subtitle, btn, enabled);
        return btn;
    }
}
