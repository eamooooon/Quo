using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CodexBar.Windows.Menu;
using CodexBar.Windows.Platform;

namespace CodexBar.Windows.Settings;

/// Windows 11 Fluent Settings card form builder.
public sealed class FormBuilder
{
    private readonly Palette palette;

    public FormBuilder(Palette palette)
    {
        this.palette = palette;
        this.Root = new StackPanel
        {
            Margin = new Thickness(32, 24, 32, 32),
            MaxWidth = 760,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
    }

    public StackPanel Root { get; }

    public void Title(string text, string? subtitle = null)
    {
        var title = MenuElements.Text(text, 24, this.palette.Primary, FontWeights.SemiBold);
        title.Margin = new Thickness(0, 0, 0, subtitle == null ? 20 : 4);
        this.Root.Children.Add(title);
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            var sub = MenuElements.Text(subtitle, Typography.Body, this.palette.Secondary, wrapping: TextWrapping.Wrap);
            sub.Margin = new Thickness(0, 0, 0, 20);
            this.Root.Children.Add(sub);
        }
    }

    public Section Section(string? header = null, string? footer = null)
    {
        if (header != null)
        {
            var label = MenuElements.Text(header, Typography.Body, this.palette.Primary, FontWeights.SemiBold);
            label.Margin = new Thickness(2, 4, 0, 8);
            this.Root.Children.Add(label);
        }
        var section = new Section(this.palette);
        this.Root.Children.Add(section.Container);
        if (footer != null)
        {
            var note = MenuElements.Text(footer, Typography.Footnote, this.palette.Secondary, wrapping: TextWrapping.Wrap);
            note.Margin = new Thickness(2, 6, 2, 0);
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
        header.Margin = new Thickness(2, 4, 2, 8);
        this.Root.Children.Add(header);
        var section = new Section(this.palette);
        this.Root.Children.Add(section.Container);
        if (footer != null)
        {
            var note = MenuElements.Text(footer, Typography.Footnote, this.palette.Secondary, wrapping: TextWrapping.Wrap);
            note.Margin = new Thickness(2, 6, 2, 0);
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
            CornerRadius = new CornerRadius(8),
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

    public FrameworkElement Row(string title, string? subtitle, FrameworkElement? control, bool enabled = true)
    {
        var grid = new Grid { Margin = new Thickness(16, 12, 16, 12), MinHeight = 28, IsEnabled = enabled, Opacity = enabled ? 1.0 : 0.45 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(MenuElements.Text(title, Typography.Body, this.palette.Primary, wrapping: TextWrapping.Wrap));
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            var detail = MenuElements.Text(subtitle, Typography.Footnote, this.palette.Secondary, wrapping: TextWrapping.Wrap);
            detail.Margin = new Thickness(0, 2, 0, 0);
            labels.Children.Add(detail);
        }
        grid.Children.Add(labels);
        if (control != null)
        {
            control.Margin = new Thickness(20, 0, 0, 0);
            control.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(control, 1);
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

    public ComboBox Picker<T>(string title, string? subtitle, IEnumerable<(T Value, string Label)> options, T selected, Action<T> changed, bool enabled = true)
    {
        var items = options.ToList();
        var combo = new ComboBox { MinWidth = 160, FontFamily = Typography.Family, FontSize = Typography.Body, IsEnabled = enabled };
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

    public Button Button(string title, string? subtitle, string buttonTitle, Action action, bool enabled = true)
    {
        var button = new Button
        {
            Content = buttonTitle,
            Padding = new Thickness(14, 5, 14, 5),
            FontFamily = Typography.Family,
            FontSize = Typography.Body,
            IsEnabled = enabled,
        };
        button.Click += (_, _) => action();
        this.Row(title, subtitle, button, enabled);
        return button;
    }
}
