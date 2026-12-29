using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CodexBar.Windows.Data;
using CodexBar.Windows.Menu;
using CodexBar.Windows.Platform;
using CodexBar.Windows.Presentation;
using static CodexBar.Windows.Localization;

namespace CodexBar.Windows.Settings;

/// Windows 11 Fluent Settings window: NavigationView-style sidebar with app panes on top,
/// enabled providers pinned below, and collapsed mainstream/all providers on demand.
public sealed class SettingsWindow : Window
{
    private const double SidebarWidth = 256;

    /// Curated mainstream providers that work well on Windows (shown when expanding "Add providers").
    private static readonly string[] MainstreamOrder =
    {
        "codex", "cursor", "antigravity", "claude", "copilot", "gemini",
        "openai", "deepseek", "openrouter", "xai", "grok",
        "zai", "moonshot", "kimi", "minimax", "doubao", "ollama",
    };

    private static readonly Dictionary<string, int> MainstreamRank = MainstreamOrder
        .Select((id, index) => (id, index))
        .ToDictionary(item => item.id, item => item.index, StringComparer.OrdinalIgnoreCase);

    private sealed record Pane(string Key, string Title, string Glyph);

    private readonly AppController controller;
    private readonly StackPanel sidebarRows = new();
    private readonly ScrollViewer detail = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
    private readonly TextBox search = new();
    private readonly FrameworkElement searchField;
    private string selection = "general";
    private bool inactiveExpanded;
    private bool showAllProviders;
    private Palette palette = Palette.Current;
    private Point? sidebarDragOrigin;
    private string? sidebarDragProvider;
    private bool sidebarDragInProgress;
    private string? editingAccountId;
    private string? inlineAddProvider;
    private Point? accountDragOrigin;
    private string? accountDragKey;
    private bool accountDragInProgress;

    public SettingsWindow(AppController controller)
    {
        this.controller = controller;
        this.Title = $"Quo {L("Settings...").TrimEnd('.', '…')}";
        this.Width = 920;
        this.Height = 640;
        this.MinWidth = 820;
        this.MinHeight = 540;
        this.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        this.FontFamily = Typography.Family;
        this.Background = WindowEffects.SupportsSystemBackdrop
            ? Brushes.Transparent
            : Palette.Brush(this.palette.WindowBackground);
        try
        {
            this.Icon = BitmapFrame.Create(new Uri("pack://application:,,,/Assets/Quo.ico"));
        }
        catch (IOException)
        {
        }

        this.searchField = this.SearchField();

        var root = new Grid();
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(SidebarWidth) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var sidebar = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = this.sidebarRows,
            Focusable = false,
            Padding = new Thickness(0, 8, 0, 12),
            Background = Brushes.Transparent,
        };
        root.Children.Add(sidebar);

        var detailHost = new Border
        {
            BorderBrush = Palette.Brush(this.palette.CardDivider),
            BorderThickness = new Thickness(1, 0, 0, 0),
            Background = Palette.Brush(this.palette.IsDark
                ? Color.FromArgb(0x28, 0x18, 0x18, 0x18)
                : Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF)),
            Child = this.detail,
        };
        Grid.SetColumn(detailHost, 1);
        root.Children.Add(detailHost);
        this.Content = root;

        this.SourceInitialized += (_, _) => WindowEffects.ApplyMica(this, this.palette.IsDark);
        this.KeyDown += (_, args) =>
        {
            if (args.Key == Key.W && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            {
                this.Close();
            }
        };
        this.RebuildSidebar();
        this.ShowPane();
    }

    private IEnumerable<Pane> AppPanes() => new[]
    {
        new Pane("general", L("tab_general"), "\uE713"),
        new Pane("usageSpend", L("tab_usage_spend"), "\uE9D2"),
        new Pane("accounts", L("windows_tab_accounts"), "\uE77B"),
        new Pane("notifications", L("tab_notifications"), "\uEA8F"),
        new Pane("trayAndMenu", L("windows_tab_tray_and_menu"), "\uE7F4"),
        new Pane("advanced", L("tab_advanced"), "\uE9E9"),
        new Pane("about", L("tab_about"), "\uE946"),
    };

    public void Select(string? pane)
    {
        if (pane != null)
        {
            this.selection = pane switch
            {
                "menuBar" or "menu" => "trayAndMenu",
                _ when !pane.StartsWith("provider:", StringComparison.Ordinal)
                    && this.controller.Store.Entry(pane) != null => "provider:" + pane,
                _ => pane,
            };
            if (this.selection.StartsWith("provider:", StringComparison.Ordinal))
            {
                var id = this.selection[9..];
                if (this.controller.Store.Entry(id) is { Enabled: false })
                {
                    this.inactiveExpanded = true;
                    if (!IsMainstream(id))
                    {
                        this.showAllProviders = true;
                    }
                }
            }
        }
        this.RebuildSidebar();
        this.ShowPane();
    }

    public void OnStoreChanged()
    {
        this.RebuildSidebar();
        // Never wipe active text inputs, inline rename boxes, or inline add-account forms during background refreshes.
        if (this.editingAccountId != null || this.inlineAddProvider != null || Keyboard.FocusedElement is TextBox or PasswordBox)
        {
            return;
        }
        if (this.selection.StartsWith("provider:", StringComparison.Ordinal)
            || this.selection is "usageSpend" or "accounts")
        {
            this.ShowPane();
        }
    }

    // MARK: - Sidebar

    private static bool IsMainstream(string provider) => MainstreamRank.ContainsKey(provider);

    private void RebuildSidebar()
    {
        this.palette = Palette.Current;
        if (this.searchField.Parent is Panel oldParent)
        {
            oldParent.Children.Remove(this.searchField);
        }
        this.sidebarRows.Children.Clear();

        foreach (var pane in this.AppPanes())
        {
            this.sidebarRows.Children.Add(this.NavRow(pane.Key, pane.Title, pane.Glyph));
        }

        this.sidebarRows.Children.Add(new Border
        {
            Height = 1,
            Background = Palette.Brush(this.palette.CardDivider),
            Margin = new Thickness(16, 12, 16, 10),
        });

        var catalog = this.controller.Store.Catalog.ToList();
        // Preserve config.json ordering so drag-to-reorder stays in sync with the main panel switcher.
        var enabled = catalog
            .Where(entry => entry.Enabled)
            .ToList();
        var disabledAll = catalog.Where(entry => !entry.Enabled).ToList();
        var disabledMainstream = disabledAll
            .Where(entry => IsMainstream(entry.Provider))
            .OrderBy(entry => MainstreamRank[entry.Provider])
            .ToList();

        var header = new DockPanel { Margin = new Thickness(16, 2, 16, 6) };
        var count = MenuElements.Text(L("providers_on_count", enabled.Count), Typography.Footnote, this.palette.Tertiary);
        DockPanel.SetDock(count, Dock.Right);
        header.Children.Add(count);
        header.Children.Add(MenuElements.Text(L("tab_providers"), Typography.Footnote, this.palette.Secondary, FontWeights.SemiBold));
        this.sidebarRows.Children.Add(header);

        foreach (var entry in enabled)
        {
            this.sidebarRows.Children.Add(this.ProviderSidebarRow(entry));
        }

        if (disabledAll.Count > 0)
        {
            this.sidebarRows.Children.Add(this.AddProvidersExpander(disabledMainstream.Count));
            if (this.inactiveExpanded)
            {
                this.searchField.Margin = new Thickness(12, 4, 12, 6);
                this.sidebarRows.Children.Add(this.searchField);

                var query = this.search.Text.Trim();
                List<ProviderCatalogEntry> inactiveList;
                if (query.Length > 0)
                {
                    inactiveList = disabledAll
                        .Where(entry => entry.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
                            || entry.Provider.Contains(query, StringComparison.OrdinalIgnoreCase))
                        .OrderBy(entry => MainstreamRank.TryGetValue(entry.Provider, out var rank) ? rank : int.MaxValue)
                        .ThenBy(entry => entry.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                        .ToList();
                }
                else if (this.showAllProviders)
                {
                    inactiveList = disabledAll
                        .OrderBy(entry => MainstreamRank.TryGetValue(entry.Provider, out var rank) ? rank : int.MaxValue)
                        .ThenBy(entry => entry.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                        .ToList();
                }
                else
                {
                    inactiveList = disabledMainstream;
                }

                foreach (var entry in inactiveList)
                {
                    this.sidebarRows.Children.Add(this.ProviderSidebarRow(entry));
                }

                if (inactiveList.Count == 0)
                {
                    var none = MenuElements.Text(L("No matching providers"), Typography.Footnote, this.palette.Secondary);
                    none.Margin = new Thickness(18, 4, 12, 4);
                    this.sidebarRows.Children.Add(none);
                }

                if (query.Length == 0 && disabledAll.Count > disabledMainstream.Count)
                {
                    var toggleAllLabel = this.showAllProviders
                        ? L("windows_show_mainstream_only")
                        : L("windows_show_all_providers", disabledAll.Count);
                    var toggleAll = new Border
                    {
                        CornerRadius = new CornerRadius(5),
                        Margin = new Thickness(10, 4, 10, 2),
                        Padding = new Thickness(10, 6, 10, 6),
                        Background = Brushes.Transparent,
                        Cursor = Cursors.Hand,
                        Child = MenuElements.Text(toggleAllLabel, Typography.Footnote, this.palette.AccentText),
                    };
                    toggleAll.MouseEnter += (_, _) => toggleAll.Background = Palette.Brush(this.palette.NavHoverBackground);
                    toggleAll.MouseLeave += (_, _) => toggleAll.Background = Brushes.Transparent;
                    toggleAll.MouseLeftButtonUp += (_, _) =>
                    {
                        this.showAllProviders = !this.showAllProviders;
                        this.RebuildSidebar();
                    };
                    this.sidebarRows.Children.Add(toggleAll);
                }
            }
        }

        if (this.controller.Store.CatalogError is { } error && catalog.Count == 0)
        {
            var text = MenuElements.Text(error, Typography.Footnote, this.palette.Error, wrapping: TextWrapping.Wrap);
            text.Margin = new Thickness(16, 4, 12, 0);
            this.sidebarRows.Children.Add(text);
        }
    }

    private FrameworkElement AddProvidersExpander(int mainstreamCount)
    {
        var grid = new Grid { Height = 32 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var chevron = MenuElements.Text(this.inactiveExpanded ? "\uE70D" : "\uE76C", 10, this.palette.Secondary);
        chevron.FontFamily = Typography.Symbols;
        chevron.VerticalAlignment = VerticalAlignment.Center;
        chevron.Margin = new Thickness(12, 0, 8, 0);
        grid.Children.Add(chevron);

        var label = MenuElements.Text(L("windows_add_providers"), Typography.Body, this.palette.Secondary);
        label.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);

        if (!this.inactiveExpanded && mainstreamCount > 0)
        {
            var badge = MenuElements.Text($"+{mainstreamCount}", Typography.Footnote, this.palette.Tertiary);
            badge.VerticalAlignment = VerticalAlignment.Center;
            badge.Margin = new Thickness(6, 0, 10, 0);
            Grid.SetColumn(badge, 2);
            grid.Children.Add(badge);
        }

        var row = new Border
        {
            CornerRadius = new CornerRadius(5),
            Margin = new Thickness(8, 6, 8, 1),
            Background = Brushes.Transparent,
            Child = grid,
            Cursor = Cursors.Hand,
        };
        row.MouseEnter += (_, _) => row.Background = Palette.Brush(this.palette.NavHoverBackground);
        row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
        row.MouseLeftButtonUp += (_, _) =>
        {
            this.inactiveExpanded = !this.inactiveExpanded;
            if (!this.inactiveExpanded)
            {
                this.search.Clear();
            }
            this.RebuildSidebar();
        };
        return row;
    }

    private FrameworkElement SearchField()
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var glass = MenuElements.Text("\uE721", 12, this.palette.Secondary);
        glass.FontFamily = Typography.Symbols;
        glass.VerticalAlignment = VerticalAlignment.Center;
        glass.Margin = new Thickness(0, 0, 6, 0);
        grid.Children.Add(glass);

        this.search.BorderThickness = new Thickness(0);
        this.search.Background = Brushes.Transparent;
        this.search.Foreground = Palette.Brush(this.palette.Primary);
        this.search.CaretBrush = Palette.Brush(this.palette.Primary);
        this.search.FontFamily = Typography.Family;
        this.search.FontSize = Typography.Body;
        this.search.Padding = new Thickness(0);
        this.search.VerticalContentAlignment = VerticalAlignment.Center;
        var placeholder = MenuElements.Text(L("Search providers"), Typography.Footnote + 1, this.palette.Tertiary);
        placeholder.IsHitTestVisible = false;
        placeholder.VerticalAlignment = VerticalAlignment.Center;
        placeholder.Margin = new Thickness(2, 0, 0, 0);
        var input = new Grid();
        input.Children.Add(this.search);
        input.Children.Add(placeholder);
        Grid.SetColumn(input, 1);
        grid.Children.Add(input);

        var clear = MenuElements.Text("\uE711", 10, this.palette.Secondary);
        clear.FontFamily = Typography.Symbols;
        clear.VerticalAlignment = VerticalAlignment.Center;
        clear.Margin = new Thickness(6, 0, 0, 0);
        clear.Cursor = Cursors.Hand;
        clear.ToolTip = L("Clear");
        clear.Visibility = Visibility.Collapsed;
        clear.MouseLeftButtonUp += (_, _) => this.search.Clear();
        Grid.SetColumn(clear, 2);
        grid.Children.Add(clear);

        this.search.TextChanged += (_, _) =>
        {
            var empty = this.search.Text.Length == 0;
            placeholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            clear.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            this.RebuildSidebar();
        };
        return new Border
        {
            CornerRadius = new CornerRadius(5),
            Height = 30,
            Padding = new Thickness(8, 0, 8, 0),
            Background = Palette.Brush(this.palette.CardBackground),
            BorderBrush = Palette.Brush(this.palette.CardBorder),
            BorderThickness = new Thickness(1),
            Child = grid,
            Cursor = Cursors.IBeam,
        };
    }

    private FrameworkElement NavRow(string key, string title, string glyph)
    {
        var selected = this.selection == key;
        var icon = new TextBlock
        {
            Text = glyph,
            FontFamily = Typography.Symbols,
            FontSize = 15,
            Foreground = Palette.Brush(selected ? this.palette.AccentText : this.palette.Secondary),
            Width = 20,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        return this.SidebarRow(key, title, icon, null);
    }

    private FrameworkElement ProviderSidebarRow(ProviderCatalogEntry entry)
    {
        var key = "provider:" + entry.Provider;
        var selected = this.selection == key;
        var foreground = selected || entry.Enabled ? this.palette.Primary : this.palette.Secondary;
        var icon = new Image
        {
            Source = ProviderIcons.Template(entry.IconResourceName, foreground),
            Width = 16,
            Height = 16,
        };
        var iconHost = new Border { Width = 20, Height = 20, Child = icon };
        FrameworkElement? dot = null;
        if (entry.Enabled && this.S.StatusChecksEnabled)
        {
            dot = new System.Windows.Shapes.Ellipse
            {
                Width = 6,
                Height = 6,
                Fill = Palette.Brush(StatusDotColor(this.controller.Store.Payload(entry.Provider)?.Status?.Indicator ?? "none")),
            };
        }
        var row = (Border)this.SidebarRow(key, entry.DisplayName, iconHost, dot, foreground);
        row.Opacity = entry.Enabled || selected ? 1 : 0.72;
        var menu = new ContextMenu();
        var toggle = new MenuItem { Header = L(entry.Enabled ? "Disable" : "Enable") };
        toggle.Click += async (_, _) => await this.SetProviderEnabled(entry, !entry.Enabled);
        menu.Items.Add(toggle);
        row.ContextMenu = menu;

        if (entry.Enabled)
        {
            const string DragFormat = "QuoProviderReorder";
            row.ToolTip = L("windows_drag_to_reorder");
            row.AllowDrop = true;
            row.PreviewMouseLeftButtonDown += (_, args) =>
            {
                this.sidebarDragOrigin = args.GetPosition(this);
                this.sidebarDragProvider = entry.Provider;
            };
            row.PreviewMouseMove += (_, args) =>
            {
                if (args.LeftButton != MouseButtonState.Pressed
                    || this.sidebarDragInProgress
                    || this.sidebarDragOrigin is not { } origin
                    || this.sidebarDragProvider != entry.Provider)
                {
                    return;
                }
                var current = args.GetPosition(this);
                if (Math.Abs(current.Y - origin.Y) < 6 && Math.Abs(current.X - origin.X) < 6)
                {
                    return;
                }
                this.sidebarDragInProgress = true;
                try
                {
                    var data = new DataObject(DragFormat, entry.Provider);
                    DragDrop.DoDragDrop(row, data, DragDropEffects.Move);
                }
                finally
                {
                    this.sidebarDragInProgress = false;
                    this.sidebarDragOrigin = null;
                    this.sidebarDragProvider = null;
                }
            };
            row.DragOver += (_, args) =>
            {
                if (!args.Data.GetDataPresent(DragFormat))
                {
                    args.Effects = DragDropEffects.None;
                    args.Handled = true;
                    return;
                }
                var sourceId = args.Data.GetData(DragFormat) as string;
                if (string.IsNullOrEmpty(sourceId) || string.Equals(sourceId, entry.Provider, StringComparison.OrdinalIgnoreCase))
                {
                    args.Effects = DragDropEffects.None;
                    row.BorderThickness = new Thickness(0);
                    args.Handled = true;
                    return;
                }
                args.Effects = DragDropEffects.Move;
                var pos = args.GetPosition(row);
                var insertBefore = pos.Y < row.ActualHeight / 2;
                row.BorderBrush = Palette.Brush(this.palette.Accent);
                row.BorderThickness = insertBefore ? new Thickness(0, 2, 0, 0) : new Thickness(0, 0, 0, 2);
                args.Handled = true;
            };
            row.DragLeave += (_, _) =>
            {
                row.BorderThickness = new Thickness(0);
            };
            row.Drop += (_, args) =>
            {
                row.BorderThickness = new Thickness(0);
                if (!args.Data.GetDataPresent(DragFormat))
                {
                    return;
                }
                var sourceId = args.Data.GetData(DragFormat) as string;
                if (string.IsNullOrEmpty(sourceId) || string.Equals(sourceId, entry.Provider, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                var insertBefore = args.GetPosition(row).Y < row.ActualHeight / 2;
                var enabledIds = this.controller.Store.EnabledProviders().Select(p => p.Provider).ToList();
                var fromIdx = enabledIds.FindIndex(id => string.Equals(id, sourceId, StringComparison.OrdinalIgnoreCase));
                if (fromIdx < 0)
                {
                    return;
                }
                var moving = enabledIds[fromIdx];
                enabledIds.RemoveAt(fromIdx);
                var targetIdx = enabledIds.FindIndex(id => string.Equals(id, entry.Provider, StringComparison.OrdinalIgnoreCase));
                if (targetIdx < 0)
                {
                    return;
                }
                enabledIds.Insert(insertBefore ? targetIdx : targetIdx + 1, moving);
                this.controller.Store.ReorderProviders(enabledIds);
                this.RebuildSidebar();
                args.Handled = true;
            };
        }

        return row;
    }

    private static Color StatusDotColor(string? indicator) => indicator switch
    {
        "none" => Color.FromRgb(0x34, 0xC7, 0x59),
        "minor" => Color.FromRgb(0xFF, 0xCC, 0x00),
        "major" => Color.FromRgb(0xFF, 0x95, 0x00),
        "critical" => Color.FromRgb(0xFF, 0x3B, 0x30),
        _ => Color.FromRgb(0x8E, 0x8E, 0x93),
    };

    /// Win11 NavigationView item: subtle rounded fill + 3px left accent pill when selected.
    private FrameworkElement SidebarRow(string key, string title, FrameworkElement icon, FrameworkElement? trailing, Color? textColor = null)
    {
        var selected = this.selection == key;
        var grid = new Grid { Height = 36 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        if (selected)
        {
            var pill = new Border
            {
                Width = 3,
                Height = 16,
                CornerRadius = new CornerRadius(1.5),
                Background = Palette.Brush(this.palette.Accent),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
            };
            grid.Children.Add(pill);
        }

        icon.Margin = new Thickness(6, 0, 10, 0);
        icon.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(icon, 1);
        grid.Children.Add(icon);

        var label = MenuElements.Text(
            title,
            Typography.Body,
            textColor ?? this.palette.Primary,
            selected ? FontWeights.SemiBold : FontWeights.Normal);
        label.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(label, 2);
        grid.Children.Add(label);

        if (trailing != null)
        {
            trailing.Margin = new Thickness(6, 0, 10, 0);
            trailing.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(trailing, 3);
            grid.Children.Add(trailing);
        }

        var row = new Border
        {
            CornerRadius = new CornerRadius(5),
            Margin = new Thickness(8, 1, 8, 1),
            Background = selected ? Palette.Brush(this.palette.NavSelectionBackground) : Brushes.Transparent,
            Child = grid,
            Cursor = Cursors.Hand,
        };
        if (!selected)
        {
            row.MouseEnter += (_, _) => row.Background = Palette.Brush(this.palette.NavHoverBackground);
            row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
        }
        row.MouseLeftButtonUp += (_, args) =>
        {
            if (args.OriginalSource is DependencyObject source && trailing != null && IsDescendant(source, trailing))
            {
                return;
            }
            this.selection = key;
            this.RebuildSidebar();
            this.ShowPane();
        };
        return row;
    }

    private static bool IsDescendant(DependencyObject node, DependencyObject ancestor)
    {
        for (var current = node; current != null; current = VisualTreeHelper.GetParent(current))
        {
            if (current == ancestor)
            {
                return true;
            }
        }
        return false;
    }

    // MARK: - Panes

    private void ShowPane()
    {
        this.palette = Palette.Current;
        var form = new FormBuilder(this.palette);
        switch (this.selection)
        {
            case "general": this.General(form); break;
            case "usageSpend": this.UsageSpend(form); break;
            case "accounts": this.AccountsOverview(form); break;
            case "notifications": this.Notifications(form); break;
            case "trayAndMenu":
            case "menuBar":
            case "menu":
                this.TrayAndMenu(form);
                break;
            case "advanced": this.Advanced(form); break;
            case "about": this.About(form); break;
            default:
                var provider = this.selection.StartsWith("provider:", StringComparison.Ordinal) ? this.selection[9..] : null;
                var entry = this.controller.Store.Catalog.FirstOrDefault(item => item.Provider == provider);
                if (entry != null)
                {
                    this.ProviderPane(form, entry);
                }
                else
                {
                    this.General(form);
                }
                break;
        }
        this.detail.Content = form.Root;
    }

    private AppSettings S => this.controller.Settings;

    private void Save() => this.S.Save();

    private void General(FormBuilder form)
    {
        form.Title(L("tab_general"));
        var system = form.Section(L("section_system"));
        var languages = new List<(string, string)> { ("system", L("language_system")) };
        languages.AddRange(Localization.AvailableLanguages().Select(code => (code, Localization.DisplayName(code))));
        system.Picker(L("language_title"), L("language_subtitle"), languages, this.S.AppLanguage, value =>
        {
            this.S.AppLanguage = value;
            this.Save();
            this.controller.ApplyLanguage();
            this.Title = $"Quo {L("Settings...").TrimEnd('.', '…')}";
            this.RebuildSidebar();
            this.ShowPane();
        });
        system.Toggle(L("start_at_login_title"), null, this.S.LaunchAtLogin, on =>
        {
            this.S.LaunchAtLogin = on;
            this.Save();
            StartupRegistration.Apply(on);
        });

        var refreshing = form.Section(
            L("section_refreshing"),
            this.S.RefreshFrequency == RefreshFrequency.Manual ? L("manual_refresh_hint") : null);
        refreshing.Picker(L("refresh_interval_title"), null, new[]
        {
            (RefreshFrequency.Manual, L("refresh_manual")),
            (RefreshFrequency.OneMinute, L("refresh_1min")),
            (RefreshFrequency.TwoMinutes, L("refresh_2min")),
            (RefreshFrequency.FiveMinutes, L("refresh_5min")),
            (RefreshFrequency.FifteenMinutes, L("refresh_15min")),
            (RefreshFrequency.ThirtyMinutes, L("refresh_30min")),
        }, this.S.RefreshFrequency, value =>
        {
            this.S.RefreshFrequency = value;
            this.Save();
            this.controller.ApplyRefreshInterval();
            this.ShowPane();
        });
        refreshing.Toggle(L("refresh_on_open_title"), null, this.S.RefreshAllProvidersOnMenuOpen, on =>
        {
            this.S.RefreshAllProvidersOnMenuOpen = on;
            this.Save();
        });
        refreshing.Toggle(L("check_provider_status_title"), L("check_provider_status_subtitle"), this.S.StatusChecksEnabled, on =>
        {
            this.S.StatusChecksEnabled = on;
            this.Save();
        });

        var footer = new DockPanel { Margin = new Thickness(4, 4, 4, 0) };
        var quit = new Button { Content = L("quit_app"), Padding = new Thickness(12, 3, 12, 3) };
        quit.Click += (_, _) => this.controller.Quit();
        DockPanel.SetDock(quit, Dock.Right);
        footer.Children.Add(quit);
        footer.Children.Add(MenuElements.Text(L("version_format", AppController.Version), Typography.Footnote, this.palette.Secondary));
        form.Add(footer);
    }

    private void UsageSpend(FormBuilder form)
    {
        form.Title(L("tab_usage_spend"));
        var section = form.Section(L("section_cost_summary"), L("cost_data_explanation"));
        section.Toggle(L("cost_summary_title"), L("show_cost_summary_subtitle"), this.S.TokenCostUsageEnabled, on =>
        {
            this.S.TokenCostUsageEnabled = on;
            this.Save();
            if (on)
            {
                _ = this.controller.Store.RefreshCostAsync(force: true);
            }
        });
        if (!this.S.TokenCostUsageEnabled)
        {
            return;
        }
        var status = form.Section();
        var store = this.controller.Store;
        foreach (var entry in store.EnabledProviders().Where(item => item.SupportsTokenCost))
        {
            string line;
            if (store.IsRefreshingCost)
            {
                line = L("cost_status_fetching", entry.DisplayName, "…");
            }
            else if (store.Cost(entry.Provider) is { } cost && cost.Error == null)
            {
                var updated = cost.UpdatedAt.HasValue ? UsageFormatter.UpdatedString(cost.UpdatedAt.Value, DateTimeOffset.Now) : "—";
                var window = cost.HistoryDays.HasValue ? L("Last %d days", cost.HistoryDays.Value) : L("Last 30 days");
                var spend = cost.Last30DaysCostUSD.HasValue ? UsageFormatter.CurrencyString(cost.Last30DaysCostUSD.Value, cost.CurrencyCode ?? "USD") : "—";
                line = L("cost_status_snapshot", entry.DisplayName, updated, window, spend);
            }
            else if (store.Cost(entry.Provider)?.Error is { } error)
            {
                line = L("cost_status_error", entry.DisplayName, error.Message);
            }
            else if (store.CostError is { } costError)
            {
                line = L("cost_status_error", entry.DisplayName, costError);
            }
            else
            {
                line = L("cost_status_no_data", entry.DisplayName);
            }
            status.Text(line);
        }
        var refresh = new Button { Content = L("Refresh"), Padding = new Thickness(12, 3, 12, 3), HorizontalAlignment = HorizontalAlignment.Left };
        refresh.Click += (_, _) => _ = this.controller.Store.RefreshCostAsync(force: true);
        refresh.Margin = new Thickness(0, 0, 0, 18);
        form.Add(refresh);

        foreach (var entry in store.EnabledProviders().Where(item => item.SupportsTokenCost))
        {
            if (UsageStore.HasSessionHistory(entry.Provider) && store.LocalUsageFor(entry.Provider) == null && !store.IsLoadingLocalUsage(entry.Provider))
            {
                _ = store.LoadLocalUsageAsync(entry.Provider);
            }
            if (store.Cost(entry.Provider) is not { } cost || cost.Daily.Count == 0)
            {
                continue;
            }
            this.SpendDashboard(form, entry, cost);
        }
    }

    /// Per-provider spend dashboard: KPIs, GitHub-style daily token activity grid, and model mix.
    private void SpendDashboard(FormBuilder form, ProviderCatalogEntry entry, CostPayload cost)
    {
        var currency = cost.CurrencyCode ?? "USD";
        var windowLabel = cost.HistoryLabel != null ? L(cost.HistoryLabel) : L("Last %d days", cost.HistoryDays ?? 30);
        var brandColor = CardModelBuilder.BrandColor(entry);
        var section = form.Section(entry.DisplayName);

        var kpis = new UniformGrid { Columns = 3 };
        FrameworkElement Kpi(string title, string value, string? detail)
        {
            var panel = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
            panel.Children.Add(MenuElements.Text(title, Typography.Footnote, this.palette.Secondary));
            panel.Children.Add(MenuElements.Text(value, 18, this.palette.Primary, FontWeights.SemiBold));
            if (detail != null)
            {
                panel.Children.Add(MenuElements.Text(detail, Typography.Footnote, this.palette.Secondary));
            }
            return panel;
        }
        kpis.Children.Add(Kpi(L("Today"),
            cost.SessionCostUSD.HasValue ? UsageFormatter.CurrencyString(cost.SessionCostUSD.Value, currency) : "—",
            cost.SessionTokens.HasValue ? L("%@ tokens", UsageFormatter.TokenCountString(cost.SessionTokens.Value)) : null));
        kpis.Children.Add(Kpi(windowLabel,
            cost.Last30DaysCostUSD.HasValue ? UsageFormatter.CurrencyString(cost.Last30DaysCostUSD.Value, currency) : "—",
            cost.Last30DaysTokens.HasValue ? L("%@ tokens", UsageFormatter.TokenCountString(cost.Last30DaysTokens.Value)) : null));
        var activeDays = cost.Daily.Count(day => (day.TotalTokens ?? 0) > 0 || (day.TotalCost ?? 0) > 0);
        var average = activeDays > 0 && cost.Last30DaysCostUSD.HasValue ? cost.Last30DaysCostUSD.Value / activeDays : (double?)null;
        kpis.Children.Add(Kpi(L("Avg / active day"),
            average.HasValue ? UsageFormatter.CurrencyString(average.Value, currency) : "—",
            L("%d active days", activeDays)));
        section.Custom(kpis);

        var activity = this.BuildActivityDays(entry.Provider, cost);
        if (activity.Any(day => day.Tokens > 0))
        {
            section.Custom(this.BuildSpendActivityGrid(activity, brandColor, currency));
        }

        var models = cost.Daily
            .SelectMany(day => day.ModelBreakdowns ?? new List<CostModelBreakdown>())
            .GroupBy(model => CostHistoryView.ModelDisplayName(model.ModelName))
            .Select(group => (Name: group.Key, Cost: group.Sum(model => model.Cost ?? 0), Tokens: group.Sum(model => model.TotalTokens ?? 0)))
            .OrderByDescending(model => model.Cost)
            .ThenByDescending(model => model.Tokens)
            .ToList();
        if (models.Count == 0)
        {
            return;
        }
        var totalCost = models.Sum(model => model.Cost);
        var table = new StackPanel();
        table.Children.Add(MenuElements.Text($"{L("Models")} ({windowLabel})", Typography.Footnote, this.palette.Secondary, FontWeights.SemiBold));
        foreach (var model in models)
        {
            var row = new Grid { Margin = new Thickness(0, 6, 0, 0) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
            var share = totalCost > 0 ? model.Cost / totalCost * 100 : 0;
            var nameStack = new StackPanel();
            nameStack.Children.Add(MenuElements.Text(model.Name, Typography.Body, this.palette.Primary));
            nameStack.Children.Add(new UsageProgressBar
            {
                Percent = share,
                Tint = CardModelBuilder.BrandColor(entry),
                Track = this.palette.ProgressTrack,
                Margin = new Thickness(0, 4, 24, 0),
                Height = 4,
            });
            row.Children.Add(nameStack);
            var tokens = MenuElements.Text(L("%@ tokens", UsageFormatter.TokenCountString(model.Tokens)), Typography.Footnote, this.palette.Secondary);
            tokens.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetColumn(tokens, 1);
            row.Children.Add(tokens);
            var costText = MenuElements.Text(UsageFormatter.CurrencyString(model.Cost, currency), Typography.Body, this.palette.Primary, FontWeights.Medium);
            costText.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetColumn(costText, 2);
            row.Children.Add(costText);
            table.Children.Add(row);
        }
        section.Custom(table);

        if (cost.KeyBreakdowns is { Count: > 0 } keyList)
        {
            var keyTotalCost = keyList.Sum(k => k.TotalCost);
            var keyTotalTokens = keyList.Sum(k => k.TotalTokens);
            var keyTable = new StackPanel();
            keyTable.Children.Add(MenuElements.Text($"API Key ({windowLabel})", Typography.Footnote, this.palette.Secondary, FontWeights.SemiBold));
            foreach (var item in keyList)
            {
                var row = new Grid { Margin = new Thickness(0, 6, 0, 0) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
                var share = keyTotalCost > 0
                    ? item.TotalCost / keyTotalCost * 100
                    : (keyTotalTokens > 0 ? item.TotalTokens / (double)keyTotalTokens * 100 : 0);
                var nameStack = new StackPanel();
                var label = !string.IsNullOrEmpty(item.SensitiveId) && !string.Equals(item.SensitiveId, item.KeyName, StringComparison.OrdinalIgnoreCase)
                    ? $"{item.KeyName} · {item.SensitiveId}"
                    : item.KeyName;
                nameStack.Children.Add(MenuElements.Text(label, Typography.Body, this.palette.Primary));
                nameStack.Children.Add(new UsageProgressBar
                {
                    Percent = share,
                    Tint = CardModelBuilder.BrandColor(entry),
                    Track = this.palette.ProgressTrack,
                    Margin = new Thickness(0, 4, 24, 0),
                    Height = 4,
                });
                row.Children.Add(nameStack);
                var tokens = MenuElements.Text(L("%@ tokens", UsageFormatter.TokenCountString(item.TotalTokens)), Typography.Footnote, this.palette.Secondary);
                tokens.HorizontalAlignment = HorizontalAlignment.Right;
                Grid.SetColumn(tokens, 1);
                row.Children.Add(tokens);
                var costText = MenuElements.Text(UsageFormatter.CurrencyString(item.TotalCost, currency), Typography.Body, this.palette.Primary, FontWeights.Medium);
                costText.HorizontalAlignment = HorizontalAlignment.Right;
                Grid.SetColumn(costText, 2);
                row.Children.Add(costText);
                keyTable.Children.Add(row);
            }
            section.Custom(keyTable);
        }
    }

    private List<InlineDashboardModel.ActivityDay> BuildActivityDays(string provider, CostPayload cost)
    {
        var days = new Dictionary<DateTime, InlineDashboardModel.ActivityDay>();
        foreach (var entry in cost.Daily)
        {
            if (DateTime.TryParseExact(entry.Date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var date))
            {
                days[date.Date] = new InlineDashboardModel.ActivityDay(date.Date, entry.TotalTokens ?? 0, entry.TotalCost);
            }
        }
        if (this.controller.Store.LocalUsageFor(provider)?.Daily is { } localDays)
        {
            foreach (var entry in localDays)
            {
                if (DateTime.TryParseExact(entry.Day, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var date))
                {
                    days[date.Date] = new InlineDashboardModel.ActivityDay(date.Date, entry.TotalTokens, entry.EstimatedCostUSD, entry.Estimated);
                }
            }
        }
        return days.Values.OrderBy(day => day.Date).ToList();
    }

    private FrameworkElement BuildSpendActivityGrid(IReadOnlyList<InlineDashboardModel.ActivityDay> activity, Color barColor, string currency)
    {
        var panel = new StackPanel();
        var header = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.Children.Add(MenuElements.Text(L("windows_daily_tokens"), Typography.Footnote, this.palette.Secondary, FontWeights.SemiBold));
        var summary = MenuElements.Text(" ", Typography.Footnote, this.palette.Secondary);
        summary.HorizontalAlignment = HorizontalAlignment.Right;
        summary.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(summary, 1);
        header.Children.Add(summary);
        panel.Children.Add(header);

        var grid = new TokenActivityGrid(activity, barColor, this.palette);
        string Total()
        {
            var start = grid.FirstVisibleDay();
            var end = grid.LastVisibleDay();
            return $"{start.Month}.{start.Day}–{end.Month}.{end.Day} · {L("windows_tokens", UsageFormatter.TokenCountString(grid.VisibleTokens))}";
        }
        grid.SizeChanged += (_, _) => summary.Text = Total();
        grid.RangeChanged += () => summary.Text = Total();
        grid.HoverChanged += day =>
        {
            if (day == null)
            {
                summary.Text = Total();
                return;
            }
            var costText = day.Cost is { } value ? UsageFormatter.CurrencyString(value, currency) : "—";
            var tokensText = L("windows_tokens", UsageFormatter.TokenCountString(day.Tokens));
            summary.Text = day.Estimated
                ? $"{day.Date.Year}.{day.Date.Month}.{day.Date.Day} · {tokensText} · {L("windows_estimated")}"
                : $"{day.Date.Year}.{day.Date.Month}.{day.Date.Day} · {costText} · {tokensText}";
        };
        panel.Children.Add(grid);
        return panel;
    }

    private static (string Key, string Label)[] ThresholdPresets() => new[]
    {
        ("", L("windows_alert_none")),
        ("50,20", "50%, 20%"),
        ("50,25,10", "50%, 25%, 10%"),
        ("25,10", "25%, 10%"),
        ("20", "20%"),
        ("10", "10%"),
    };

    private static List<int> ParseThresholds(string key) =>
        string.IsNullOrWhiteSpace(key)
            ? new List<int>()
            : key.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToList();

    private static string ThresholdSummary(IEnumerable<int> thresholds)
    {
        var list = thresholds.ToList();
        return list.Count == 0 ? L("windows_alert_none") : string.Join(", ", list.Select(t => $"{t}%"));
    }

    private void Notifications(FormBuilder form)
    {
        form.Title(L("tab_notifications"));
        var alerts = form.Section(L("section_alerts"));
        alerts.Toggle(L("threshold_warnings_title"), L("quota_warning_notifications_subtitle"), this.S.QuotaWarningNotificationsEnabled, on =>
        {
            this.S.QuotaWarningNotificationsEnabled = on;
            this.Save();
            this.ShowPane();
        });
        var presets = ThresholdPresets();
        alerts.Picker(L("windows_alert_5h_title"), null, presets, string.Join(",", this.S.QuotaWarningThresholds), value =>
        {
            this.S.QuotaWarningThresholds = ParseThresholds(value);
            this.Save();
            this.ShowPane();
        }, enabled: this.S.QuotaWarningNotificationsEnabled);
        alerts.Picker(L("windows_alert_weekly_title"), null, presets, string.Join(",", this.S.EffectiveGlobalWeeklyThresholds()), value =>
        {
            this.S.WeeklyQuotaWarningThresholds = ParseThresholds(value);
            this.Save();
            this.ShowPane();
        }, enabled: this.S.QuotaWarningNotificationsEnabled);

        // Global amount alert for balance-based API providers (DeepSeek / dsh).
        var globalAmountRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var gBalLabel = MenuElements.Text(L("windows_alert_low_balance"), Typography.Footnote, this.palette.Secondary);
        gBalLabel.VerticalAlignment = VerticalAlignment.Center;
        gBalLabel.Margin = new Thickness(0, 0, 4, 0);
        var gBalBox = new TextBox
        {
            Width = 56,
            Text = this.S.GlobalLowBalanceThreshold is > 0 ? this.S.GlobalLowBalanceThreshold.Value.ToString("0.##") : "",
            VerticalContentAlignment = VerticalAlignment.Center,
            IsEnabled = this.S.QuotaWarningNotificationsEnabled,
        };
        var gSpendLabel = MenuElements.Text(L("windows_alert_daily_spend"), Typography.Footnote, this.palette.Secondary);
        gSpendLabel.VerticalAlignment = VerticalAlignment.Center;
        gSpendLabel.Margin = new Thickness(10, 0, 4, 0);
        var gSpendBox = new TextBox
        {
            Width = 56,
            Text = this.S.GlobalDailySpendThreshold is > 0 ? this.S.GlobalDailySpendThreshold.Value.ToString("0.##") : "",
            VerticalContentAlignment = VerticalAlignment.Center,
            IsEnabled = this.S.QuotaWarningNotificationsEnabled,
        };
        var gSaveBtn = new Button
        {
            Content = L("windows_api_key_save"),
            Padding = new Thickness(8, 3, 8, 3),
            Margin = new Thickness(8, 0, 0, 0),
            IsEnabled = this.S.QuotaWarningNotificationsEnabled,
        };
        gSaveBtn.Click += (_, _) =>
        {
            this.S.GlobalLowBalanceThreshold = double.TryParse(gBalBox.Text.Trim(), out var b) && b > 0 ? b : null;
            this.S.GlobalDailySpendThreshold = double.TryParse(gSpendBox.Text.Trim(), out var s) && s > 0 ? s : null;
            this.Save();
            this.ShowPane();
        };
        globalAmountRow.Children.Add(gBalLabel);
        globalAmountRow.Children.Add(gBalBox);
        globalAmountRow.Children.Add(gSpendLabel);
        globalAmountRow.Children.Add(gSpendBox);
        globalAmountRow.Children.Add(gSaveBtn);
        alerts.Row(L("windows_alert_amount_global_title"), L("windows_alert_amount_global_subtitle"), globalAmountRow, enabled: this.S.QuotaWarningNotificationsEnabled);

        alerts.Button(
            L("windows_test_notification_title"),
            L("windows_test_notification_subtitle"),
            L("windows_test_notification_button"),
            () => this.controller.SendTestNotification(),
            enabled: this.S.QuotaWarningNotificationsEnabled);

        var enabledProviders = this.controller.Store.EnabledProviders();
        if (enabledProviders.Count > 0)
        {
            var perProvider = form.Section(L("windows_section_provider_alerts"), L("windows_provider_alert_footer"));
            foreach (var entry in enabledProviders)
            {
                this.AddProviderAlertRow(perProvider, entry, entry.DisplayName);
            }
        }
    }

    private void AddProviderAlertRow(Section section, ProviderCatalogEntry entry, string rowTitle)
    {
        var ov = this.S.GetProviderQuotaWarning(entry.Provider);
        var controls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        if (entry.BalanceOnly)
        {
            var modeCombo = new ComboBox
            {
                MinWidth = 96,
                FontFamily = Typography.Family,
                FontSize = Typography.Body,
                IsEnabled = this.S.QuotaWarningNotificationsEnabled,
            };
            var modes = new[]
            {
                ("global", L("windows_alert_mode_global")),
                ("custom", L("windows_alert_mode_custom")),
                ("off", L("windows_alert_mode_off")),
            };
            foreach (var (_, label) in modes) modeCombo.Items.Add(label);
            modeCombo.SelectedIndex = Math.Max(0, Array.FindIndex(modes, item => item.Item1 == ov.Mode));
            modeCombo.SelectionChanged += (_, _) =>
            {
                if (modeCombo.SelectedIndex < 0) return;
                this.S.SetProviderQuotaWarning(entry.Provider, modes[modeCombo.SelectedIndex].Item1);
                this.Save();
                this.ShowPane();
            };
            controls.Children.Add(modeCombo);

            if (ov.Mode == "custom")
            {
                var balLabel = MenuElements.Text(L("windows_alert_low_balance"), Typography.Footnote, this.palette.Secondary);
                balLabel.VerticalAlignment = VerticalAlignment.Center;
                balLabel.Margin = new Thickness(8, 0, 4, 0);
                var balBox = new TextBox
                {
                    Width = 54,
                    Text = ov.LowBalanceThreshold is > 0 ? ov.LowBalanceThreshold.Value.ToString("0.##") : "",
                    VerticalContentAlignment = VerticalAlignment.Center,
                    IsEnabled = this.S.QuotaWarningNotificationsEnabled,
                };
                var spendLabel = MenuElements.Text(L("windows_alert_daily_spend"), Typography.Footnote, this.palette.Secondary);
                spendLabel.VerticalAlignment = VerticalAlignment.Center;
                spendLabel.Margin = new Thickness(8, 0, 4, 0);
                var spendBox = new TextBox
                {
                    Width = 54,
                    Text = ov.DailySpendThreshold is > 0 ? ov.DailySpendThreshold.Value.ToString("0.##") : "",
                    VerticalContentAlignment = VerticalAlignment.Center,
                    IsEnabled = this.S.QuotaWarningNotificationsEnabled,
                };
                var saveBtn = new Button
                {
                    Content = L("windows_api_key_save"),
                    Padding = new Thickness(8, 3, 8, 3),
                    Margin = new Thickness(6, 0, 0, 0),
                    IsEnabled = this.S.QuotaWarningNotificationsEnabled,
                };
                saveBtn.Click += (_, _) =>
                {
                    double? lowBal = double.TryParse(balBox.Text.Trim(), out var b) && b > 0 ? b : null;
                    double? maxSpend = double.TryParse(spendBox.Text.Trim(), out var s) && s > 0 ? s : null;
                    this.S.SetProviderQuotaWarning(entry.Provider, "custom", lowBalanceThreshold: lowBal, dailySpendThreshold: maxSpend, updateAmounts: true);
                    this.Save();
                    this.ShowPane();
                };
                controls.Children.Add(balLabel);
                controls.Children.Add(balBox);
                controls.Children.Add(spendLabel);
                controls.Children.Add(spendBox);
                controls.Children.Add(saveBtn);
            }

            static string AmountSummary(double? lowBal, double? dailySpend)
            {
                var parts = new List<string>();
                if (lowBal is > 0) parts.Add($"{L("windows_alert_low_balance")} ¥{lowBal.Value:0.##}");
                if (dailySpend is > 0) parts.Add($"{L("windows_alert_daily_spend")} ¥{dailySpend.Value:0.##}");
                return parts.Count > 0 ? string.Join(" · ", parts) : L("windows_alert_amount_unset");
            }

            var balSub = ov.Mode switch
            {
                "off" => L("windows_alert_mode_off"),
                "custom" => AmountSummary(ov.LowBalanceThreshold, ov.DailySpendThreshold),
                _ => $"{L("windows_alert_mode_global")} ({AmountSummary(this.S.GlobalLowBalanceThreshold, this.S.GlobalDailySpendThreshold)})",
            };
            section.Row(rowTitle, balSub, controls, enabled: this.S.QuotaWarningNotificationsEnabled);
            return;
        }

        var quotaModeCombo = new ComboBox
        {
            MinWidth = 96,
            FontFamily = Typography.Family,
            FontSize = Typography.Body,
            IsEnabled = this.S.QuotaWarningNotificationsEnabled,
        };
        var quotaModes = new[]
        {
            ("global", L("windows_alert_mode_global")),
            ("custom", L("windows_alert_mode_custom")),
            ("off", L("windows_alert_mode_off")),
        };
        foreach (var (_, label) in quotaModes)
        {
            quotaModeCombo.Items.Add(label);
        }
        quotaModeCombo.SelectedIndex = Math.Max(0, Array.FindIndex(quotaModes, item => item.Item1 == ov.Mode));
        quotaModeCombo.SelectionChanged += (_, _) =>
        {
            if (quotaModeCombo.SelectedIndex < 0)
            {
                return;
            }
            this.S.SetProviderQuotaWarning(entry.Provider, quotaModes[quotaModeCombo.SelectedIndex].Item1);
            this.Save();
            this.ShowPane();
        };
        controls.Children.Add(quotaModeCombo);

        var presets = ThresholdPresets();
        if (ov.Mode == "custom")
        {
            var lbl5h = MenuElements.Text(L("windows_alert_5h_short"), Typography.Footnote, this.palette.Secondary);
            lbl5h.VerticalAlignment = VerticalAlignment.Center;
            lbl5h.Margin = new Thickness(8, 0, 4, 0);
            var combo5h = new ComboBox
            {
                MinWidth = 96,
                FontFamily = Typography.Family,
                FontSize = Typography.Body,
                IsEnabled = this.S.QuotaWarningNotificationsEnabled,
            };
            foreach (var (_, label) in presets) combo5h.Items.Add(label);
            var key5h = string.Join(",", ov.Thresholds);
            combo5h.SelectedIndex = Math.Max(0, Array.FindIndex(presets, item => item.Key == key5h));
            combo5h.SelectionChanged += (_, _) =>
            {
                if (combo5h.SelectedIndex < 0) return;
                this.S.SetProviderQuotaWarning(entry.Provider, "custom", thresholds: ParseThresholds(presets[combo5h.SelectedIndex].Key));
                this.Save();
                this.ShowPane();
            };

            var lblWk = MenuElements.Text(L("windows_alert_weekly_short"), Typography.Footnote, this.palette.Secondary);
            lblWk.VerticalAlignment = VerticalAlignment.Center;
            lblWk.Margin = new Thickness(8, 0, 4, 0);
            var comboWk = new ComboBox
            {
                MinWidth = 96,
                FontFamily = Typography.Family,
                FontSize = Typography.Body,
                IsEnabled = this.S.QuotaWarningNotificationsEnabled,
            };
            foreach (var (_, label) in presets) comboWk.Items.Add(label);
            var wkList = ov.WeeklyThresholds ?? ov.Thresholds;
            var keyWk = string.Join(",", wkList);
            comboWk.SelectedIndex = Math.Max(0, Array.FindIndex(presets, item => item.Key == keyWk));
            comboWk.SelectionChanged += (_, _) =>
            {
                if (comboWk.SelectedIndex < 0) return;
                this.S.SetProviderQuotaWarning(entry.Provider, "custom", weeklyThresholds: ParseThresholds(presets[comboWk.SelectedIndex].Key));
                this.Save();
                this.ShowPane();
            };

            controls.Children.Add(lbl5h);
            controls.Children.Add(combo5h);
            controls.Children.Add(lblWk);
            controls.Children.Add(comboWk);
        }

        var global5h = ThresholdSummary(this.S.QuotaWarningThresholds);
        var globalWk = ThresholdSummary(this.S.EffectiveGlobalWeeklyThresholds());
        var customWk = ThresholdSummary(ov.WeeklyThresholds ?? ov.Thresholds);
        var subtitle = ov.Mode switch
        {
            "off" => L("windows_alert_mode_off"),
            "custom" => $"{L("windows_alert_5h_short")}: {ThresholdSummary(ov.Thresholds)} · {L("windows_alert_weekly_short")}: {customWk}",
            _ => $"{L("windows_alert_mode_global")} ({L("windows_alert_5h_short")}: {global5h} · {L("windows_alert_weekly_short")}: {globalWk})",
        };
        section.Row(rowTitle, subtitle, controls, enabled: this.S.QuotaWarningNotificationsEnabled);
    }

    private void TrayAndMenu(FormBuilder form)
    {
        form.Title(L("windows_tab_tray_and_menu"));
        var tray = form.Section(L("windows_section_tray"));
        tray.Toggle(L("merge_icons_title"), L("merge_icons_subtitle"), this.S.MergeIcons, on =>
        {
            this.S.MergeIcons = on;
            this.Save();
            this.ShowPane();
        });
        var currentMode = this.S.EffectiveTrayIconMode;
        tray.Picker(L("windows_tray_icon_mode_title"), L("windows_tray_icon_mode_subtitle"), new[]
        {
            (TrayIconMode.SelectedProvider, L("windows_tray_mode_selected")),
            (TrayIconMode.ActiveApp, L("windows_tray_mode_active_app")),
            (TrayIconMode.HighestUsage, L("windows_tray_mode_highest")),
            (TrayIconMode.CustomBars, L("windows_tray_mode_custom")),
        }, currentMode, value =>
        {
            this.S.TrayIconMode = value;
            this.S.MenuBarShowsHighestUsage = value == TrayIconMode.HighestUsage;
            if (value == TrayIconMode.CustomBars)
            {
                var metrics = this.controller.AvailableTrayMetrics();
                if (string.IsNullOrWhiteSpace(this.S.TrayTopBarMetric) && metrics.Count > 1)
                {
                    this.S.TrayTopBarMetric = metrics[1].Key;
                }
                if (string.IsNullOrWhiteSpace(this.S.TrayBottomBarMetric))
                {
                    this.S.TrayBottomBarMetric = metrics.Count > 2 ? metrics[2].Key : "none";
                }
            }
            this.Save();
            this.ShowPane();
        }, enabled: this.S.MergeIcons);

        if (currentMode == TrayIconMode.CustomBars)
        {
            var metrics = this.controller.AvailableTrayMetrics();
            var topSelected = metrics.Any(m => m.Key == this.S.TrayTopBarMetric)
                ? this.S.TrayTopBarMetric!
                : (metrics.Count > 1 ? metrics[1].Key : "none");
            var bottomSelected = metrics.Any(m => m.Key == this.S.TrayBottomBarMetric)
                ? this.S.TrayBottomBarMetric!
                : (metrics.Count > 2 ? metrics[2].Key : "none");

            tray.Picker(L("windows_tray_top_bar_title"), null, metrics, topSelected, value =>
            {
                this.S.TrayTopBarMetric = value;
                this.Save();
            }, enabled: this.S.MergeIcons);
            tray.Picker(L("windows_tray_bottom_bar_title"), null, metrics, bottomSelected, value =>
            {
                this.S.TrayBottomBarMetric = value;
                this.Save();
            }, enabled: this.S.MergeIcons);
        }

        var opacityRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var opacityLabel = new TextBlock
        {
            Text = $"{Math.Clamp(this.S.PanelOpacityPercent, 10, 95)}%",
            Width = 36,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
            Foreground = Palette.Brush(this.palette.Secondary),
            FontFamily = Typography.Family,
            FontSize = Typography.Body,
        };
        var opacitySlider = new Slider
        {
            Minimum = 10,
            Maximum = 95,
            TickFrequency = 5,
            IsSnapToTickEnabled = false,
            Value = Math.Clamp(this.S.PanelOpacityPercent, 10, 95),
            Width = 140,
            VerticalAlignment = VerticalAlignment.Center,
        };
        opacitySlider.ValueChanged += (_, args) =>
        {
            var pct = (int)Math.Round(args.NewValue);
            opacityLabel.Text = $"{pct}%";
            if (this.S.PanelOpacityPercent != pct)
            {
                this.S.PanelOpacityPercent = pct;
                WindowEffects.PanelOpacityPercent = pct;
                this.Save();
            }
        };
        opacityRow.Children.Add(opacityLabel);
        opacityRow.Children.Add(opacitySlider);
        tray.Row(L("windows_panel_opacity_title"), L("windows_panel_opacity_subtitle"), opacityRow);

        var usage = form.Section(L("section_usage"));
        usage.Picker(L("usage_bars_fill_title"), null, new[]
        {
            (false, L("usage_bars_fill_remaining")),
            (true, L("usage_bars_fill_used")),
        }, this.S.UsageBarsShowUsed, value =>
        {
            this.S.UsageBarsShowUsed = value;
            this.Save();
        });
        usage.Toggle(L("show_quota_warning_markers_title"), L("show_quota_warning_markers_subtitle"), this.S.QuotaWarningMarkersVisible, on =>
        {
            this.S.QuotaWarningMarkersVisible = on;
            this.Save();
        });
        usage.Toggle(L("show_pace_title"), L("show_pace_subtitle"), this.S.PaceVisible, on =>
        {
            this.S.PaceVisible = on;
            this.Save();
        });
        usage.Picker(L("reset_times_title"), null, new[]
        {
            (false, L("reset_times_countdown")),
            (true, L("reset_times_clock")),
        }, this.S.ResetTimesShowAbsolute, value =>
        {
            this.S.ResetTimesShowAbsolute = value;
            this.Save();
        });

        var content = form.Section(L("section_content"));
        content.Picker(L("switcher_rows_title"), L("Show provider icons in the switcher (otherwise show a weekly progress line)."), new[]
        {
            (true, L("switcher_rows_icons")),
            (false, L("switcher_rows_progress")),
        }, this.S.SwitcherShowsIcons, value =>
        {
            this.S.SwitcherShowsIcons = value;
            this.Save();
        });
        content.Toggle(L("show_provider_changelog_links_title"), null, this.S.ProviderChangelogLinksEnabled, on =>
        {
            this.S.ProviderChangelogLinksEnabled = on;
            this.Save();
        });
        content.Toggle(L("show_credits_extra_usage_title"), L("show_credits_extra_usage_subtitle"), this.S.ShowOptionalCreditsAndExtraUsage, on =>
        {
            this.S.ShowOptionalCreditsAndExtraUsage = on;
            this.Save();
        });
    }

    private void Advanced(FormBuilder form)
    {
        form.Title(L("tab_advanced"));
        var configSection = form.Section(L("section_command_line"));
        configSection.Button(L("windows_open_config"), CodexBar.Windows.Native.NativeConfigStore.ResolveConfigPath(), L("windows_open_config"), () =>
        {
            var target = CodexBar.Windows.Native.NativeConfigStore.ResolveConfigPath();
            if (File.Exists(target))
            {
                Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
            }
            else
            {
                var dir = Path.GetDirectoryName(target)!;
                Directory.CreateDirectory(dir);
                Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
            }
        });

        var privacy = form.Section(L("section_privacy"));
        privacy.Toggle(L("hide_personal_info_title"), L("hide_personal_info_subtitle"), this.S.HidePersonalInfo, on =>
        {
            this.S.HidePersonalInfo = on;
            this.Save();
        });
    }

    private void About(FormBuilder form)
    {
        var header = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 24, 0, 20) };
        try
        {
            var img = new Image
            {
                Source = BitmapFrame.Create(new Uri("pack://application:,,,/Assets/Quo.png")),
                Width = 96,
                Height = 96,
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            header.Children.Add(img);
        }
        catch (IOException)
        {
        }
        var name = MenuElements.Text("Quo", 22, this.palette.Primary, FontWeights.SemiBold);
        name.HorizontalAlignment = HorizontalAlignment.Center;
        name.Margin = new Thickness(0, 10, 0, 4);
        header.Children.Add(name);
        var version = MenuElements.Text(L("version_format", AppController.Version), Typography.Footnote, this.palette.Secondary);
        version.HorizontalAlignment = HorizontalAlignment.Center;
        header.Children.Add(version);
        form.Add(header);

        var links = form.Section(L("section_links"));
        links.Button(L("link_github"), "github.com/eamooooon/Quo", L("link_github"), () => AppController.OpenUrl("https://github.com/eamooooon/Quo"));
    }

    /// Port of `ProviderDetailView` (PreferencesProviderDetailView.swift): header with info rows, the inline usage
    /// section, the last fetch error, then connection fields and accounts.
    private void ProviderPane(FormBuilder form, ProviderCatalogEntry entry)
    {
        var store = this.controller.Store;
        var payload = store.Payload(entry.Provider);
        var model = this.controller.BuildCard(entry, this.palette);

        var head = form.Section();
        head.Custom(this.ProviderHeaderRow(entry, payload));
        head.Info(L("Source"), string.IsNullOrWhiteSpace(payload?.Source) ? "—" : payload!.Source);
        if (!string.IsNullOrWhiteSpace(payload?.Version))
        {
            head.Info(L("Version"), payload!.Version!);
        }
        head.Info(L("Updated"), this.UpdatedText(entry, payload));
        if (payload?.Status is { } status && status.Indicator != "unknown")
        {
            head.Info(L("Status"), !string.IsNullOrWhiteSpace(status.Description) ? status.Description!.Trim() : StatusLabel(status.Indicator));
        }
        if (!string.IsNullOrWhiteSpace(model.Email))
        {
            head.Info(L("Account"), model.Email);
        }
        if (!string.IsNullOrWhiteSpace(model.PlanText))
        {
            head.Info(L("Plan"), model.PlanText!);
        }

        this.UsageSection(form, entry, model);

        if (store.Error(entry.Provider) is { } fetchError)
        {
            var errorSection = form.Section();
            errorSection.Custom(this.ErrorView(entry, fetchError));
        }

        var cookieEditable = entry.ManualCookieSupported || entry.ManualCookieConfigured;
        if (cookieEditable)
        {
            var cookieSection = form.Section(L("provider_section_connection"), L("windows_cookie_header_hint"));
            var cookieBox = new PasswordBox { MinWidth = 220 };
            var saveCookie = new Button { Content = L("windows_api_key_save"), Padding = new Thickness(12, 3, 12, 3), Margin = new Thickness(8, 0, 0, 0) };
            var cookieRow = new StackPanel { Orientation = Orientation.Horizontal };
            cookieRow.Children.Add(cookieBox);
            cookieRow.Children.Add(saveCookie);
            cookieSection.Row(L("windows_cookie_header_title"), entry.ManualCookieConfigured ? L("windows_api_key_configured") : null, cookieRow);
            saveCookie.Click += async (_, _) =>
            {
                var header = cookieBox.Password.Trim();
                if (header.Length == 0)
                {
                    return;
                }
                saveCookie.IsEnabled = false;
                var error = await store.SetCookieHeaderAsync(entry, header);
                saveCookie.IsEnabled = true;
                cookieBox.Clear();
                if (error != null)
                {
                    MessageBox.Show(this, error, entry.DisplayName, MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                this.RebuildSidebar();
                this.ShowPane();
                _ = store.RefreshAsync();
            };
        }
        else if (entry.WebSourceBlocked && !entry.SupportsAPIKey)
        {
            form.Section().Text(L("windows_no_cookie_note"), this.palette.Secondary);
        }

        if (entry.Provider == "antigravity")
        {
            var display = form.Section(L("windows_antigravity_section_display"));
            display.Toggle(
                L("windows_antigravity_show_claude_title"),
                L("windows_antigravity_show_claude_subtitle"),
                this.S.ShowAntigravityClaudeQuota,
                on =>
                {
                    this.S.ShowAntigravityClaudeQuota = on;
                    this.Save();
                    this.ShowPane();
                });
        }

        this.AccountsSection(form, entry);

        var alertsSection = form.Section(L("quota_warnings_title"));
        this.AddProviderAlertRow(alertsSection, entry, L("windows_alert_mode_title"));

        this.AccentColorSection(form, entry);
    }

    /// Minimal ghost icon button (28x28, transparent at rest, subtle hover fill, soft red on danger hover).
    private FrameworkElement GhostIconButton(string glyph, string tooltip, Action onClick, bool danger = false, bool enabled = true)
    {
        var baseColor = this.palette.Secondary;
        var hoverColor = danger ? Color.FromRgb(0xE0, 0x3E, 0x3E) : this.palette.Primary;
        var hoverBg = danger
            ? Color.FromArgb(0x1E, 0xE0, 0x3E, 0x3E)
            : this.palette.NavHoverBackground;

        var icon = new TextBlock
        {
            Text = glyph,
            FontFamily = Typography.Symbols,
            FontSize = 13,
            Foreground = Palette.Brush(baseColor),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var btn = new Border
        {
            Width = 28,
            Height = 28,
            CornerRadius = new CornerRadius(6),
            Background = Brushes.Transparent,
            Child = icon,
            ToolTip = tooltip,
            Cursor = enabled ? Cursors.Hand : Cursors.Arrow,
            IsEnabled = enabled,
            Opacity = enabled ? 1.0 : 0.4,
        };
        btn.MouseEnter += (_, _) =>
        {
            if (!btn.IsEnabled) return;
            btn.Background = Palette.Brush(hoverBg);
            icon.Foreground = Palette.Brush(hoverColor);
        };
        btn.MouseLeave += (_, _) =>
        {
            btn.Background = Brushes.Transparent;
            icon.Foreground = Palette.Brush(baseColor);
        };
        btn.MouseLeftButtonUp += (_, args) =>
        {
            if (!btn.IsEnabled) return;
            args.Handled = true;
            onClick();
        };
        return btn;
    }

    /// Clean Fluent pill button (accent / subtle bordered / ghost) replacing clunky default WPF Buttons.
    private FrameworkElement PillActionButton(
        string text,
        string? glyph,
        Action onClick,
        bool accent = false,
        bool ghost = false,
        bool enabled = true)
    {
        var fg = accent ? Colors.White : (ghost ? this.palette.Secondary : this.palette.Primary);
        var hoverFg = accent ? Colors.White : this.palette.Primary;
        var bg = accent
            ? this.palette.Accent
            : (ghost ? Colors.Transparent : this.palette.CardBackground);
        var hoverBg = accent
            ? Color.FromArgb(0xDD, this.palette.Accent.R, this.palette.Accent.G, this.palette.Accent.B)
            : this.palette.NavHoverBackground;
        var border = accent || ghost ? Colors.Transparent : this.palette.CardBorder;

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
            Padding = new Thickness(10, 5, 10, 5),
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

    private static bool SupportsMultiAccounts(ProviderCatalogEntry entry) =>
        entry.Provider is "antigravity" or "codex"
        || entry.SupportsAPIKey
        || entry.ManualCookieSupported
        || AppController.LoginCommand(entry.Provider) != null;

    /// Dedicated "Accounts" tab: lists every added account across providers with live quotas, inline add, and drag-to-reorder.
    private void AccountsOverview(FormBuilder form)
    {
        var store = this.controller.Store;
        var providerGroups = store.Catalog
            .Select(entry => (Entry: entry, Accounts: store.Accounts(entry.Provider)))
            .Where(item => item.Accounts.Count > 0
                || (item.Entry.Enabled && SupportsMultiAccounts(item.Entry))
                || (item.Entry.Provider == "deepseek" && store.Cost("deepseek")?.KeyBreakdowns is { Count: > 0 }))
            .ToList();

        var totalAccounts = providerGroups.Sum(item => item.Accounts.Count);
        var activeProviders = providerGroups.Count(item => item.Accounts.Count > 0);

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 18) };
        var refreshAllBtn = this.PillActionButton(
            store.IsRefreshingAllAccounts ? $"{L("Refreshing")}…" : L("windows_accounts_refresh_all"),
            "\uE72C",
            async () =>
            {
                await store.RefreshAllAccountsAsync();
                this.ShowPane();
            },
            accent: false,
            ghost: false,
            enabled: !store.IsRefreshingAllAccounts);
        DockPanel.SetDock(refreshAllBtn, Dock.Right);
        header.Children.Add(refreshAllBtn);

        var titleStack = new StackPanel();
        titleStack.Children.Add(MenuElements.Text(L("windows_tab_accounts"), 24, this.palette.Primary, FontWeights.SemiBold));
        if (totalAccounts > 0)
        {
            var sub = MenuElements.Text(
                L("windows_accounts_total_summary", totalAccounts, activeProviders),
                Typography.Footnote,
                this.palette.Secondary);
            sub.Margin = new Thickness(0, 3, 0, 0);
            titleStack.Children.Add(sub);
        }
        header.Children.Add(titleStack);
        form.Add(header);

        if (providerGroups.Count == 0)
        {
            form.Section().Text(L("windows_accounts_none_yet"), this.palette.Secondary);
            return;
        }

        foreach (var (entry, accs) in providerGroups)
        {
            var groupHeader = new DockPanel();
            var entryId = entry.Provider;
            var isAddingHere = string.Equals(this.inlineAddProvider, entryId, StringComparison.OrdinalIgnoreCase);

            var addAction = this.PillActionButton(
                entry.Provider == "antigravity" && store.IsAntigravityLoginRunning
                    ? L("windows_antigravity_login_waiting")
                    : (isAddingHere ? L("windows_account_cancel") : L("windows_account_add")),
                isAddingHere ? "\uE711" : "\uE710",
                () =>
                {
                    if (entry.Provider == "antigravity")
                    {
                        this.controller.RunLogin(entry);
                        return;
                    }
                    this.inlineAddProvider = isAddingHere ? null : entryId;
                    this.ShowPane();
                },
                ghost: true,
                enabled: !(entry.Provider == "antigravity" && store.IsAntigravityLoginRunning));
            DockPanel.SetDock(addAction, Dock.Right);
            groupHeader.Children.Add(addAction);

            var groupLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            groupLeft.Children.Add(new Image
            {
                Source = ProviderIcons.Template(entry.IconResourceName, this.palette.Primary),
                Width = 15,
                Height = 15,
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
            });
            groupLeft.Children.Add(MenuElements.Text(entry.DisplayName, Typography.Body, this.palette.Primary, FontWeights.SemiBold));
            if (accs.Count > 0)
            {
                var countBadge = MenuElements.Text($"{accs.Count}", Typography.Caption - 1, this.palette.Tertiary);
                countBadge.Margin = new Thickness(7, 1, 0, 0);
                countBadge.VerticalAlignment = VerticalAlignment.Center;
                groupLeft.Children.Add(countBadge);
            }
            groupHeader.Children.Add(groupLeft);

            var section = form.SectionWithHeader(groupHeader);
            var activeId = store.ActiveAccountId(entry.Provider);
            var dsCost = entry.Provider == "deepseek" ? store.Cost("deepseek") : null;
            var platformKeys = dsCost?.KeyBreakdowns;
            var platformCurrency = dsCost?.CurrencyCode ?? "CNY";
            var matchedPlatformIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (accs.Count == 0 && (platformKeys == null || platformKeys.Count == 0) && !isAddingHere)
            {
                section.Text(entry.SupportsAPIKey ? L("windows_api_key_empty") : L("windows_account_empty"), this.palette.Tertiary);
            }
            else
            {
                var canDrag = accs.Count >= 2;
                foreach (var acc in accs)
                {
                    var isActive = acc.Id == activeId;
                    string? extraInfo = null;
                    if (platformKeys != null && acc.ApiKey is { Length: >= 4 } rawKey)
                    {
                        var suffix = rawKey.Trim()[^4..];
                        var matched = platformKeys.FirstOrDefault(k =>
                            !string.IsNullOrEmpty(k.SensitiveId) && k.SensitiveId.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
                        if (matched != null)
                        {
                            matchedPlatformIds.Add(matched.KeyId);
                            extraInfo = $"{UsageFormatter.TokenCountString(matched.TotalTokens)} token · {UsageFormatter.CurrencyString(matched.TotalCost, platformCurrency)}";
                        }
                    }
                    section.Custom(this.BuildAccountCard(entry, acc, isActive, showQuotaBars: true, extraMeta: extraInfo, allowDrag: canDrag));
                }

                if (platformKeys != null)
                {
                    foreach (var pk in platformKeys)
                    {
                        if (matchedPlatformIds.Contains(pk.KeyId))
                        {
                            continue;
                        }
                        var isViewing = string.Equals(store.SelectedDeepSeekKeyId, pk.KeyId, StringComparison.OrdinalIgnoreCase);
                        var keyId = pk.KeyId;
                        var viewBtn = this.PillActionButton(
                            isViewing ? L("windows_scope_all") : L("windows_key_view"),
                            null,
                            () =>
                            {
                                store.SelectDeepSeekKey(isViewing ? "all" : keyId);
                                this.ShowPane();
                            },
                            ghost: !isViewing);

                        var pkParts = new List<string> { isViewing ? L("windows_key_viewing") : L("windows_platform_synced") };
                        if (!string.IsNullOrEmpty(pk.SensitiveId)) pkParts.Add(pk.SensitiveId!);
                        pkParts.Add($"{UsageFormatter.TokenCountString(pk.TotalTokens)} token");
                        pkParts.Add(UsageFormatter.CurrencyString(pk.TotalCost, platformCurrency));
                        section.Row(pk.KeyName, string.Join(" · ", pkParts), viewBtn);
                    }
                }
            }

            if (isAddingHere)
            {
                this.AppendInlineAddRow(section, entry, closeOnDone: true);
            }
        }
    }

    /// Reusable inline add-account row used in both the Accounts overview page and individual provider panes.
    private void AppendInlineAddRow(Section section, ProviderCatalogEntry entry, bool closeOnDone)
    {
        var store = this.controller.Store;
        if (entry.Provider == "codex")
        {
            var actions = new StackPanel { Orientation = Orientation.Horizontal };
            var loginBtn = this.PillActionButton(L("windows_account_add"), "\uE756", () => this.controller.RunLogin(entry), accent: true);
            loginBtn.Margin = new Thickness(0, 0, 8, 0);
            var importBtn = this.PillActionButton(L("windows_account_import_codex"), "\uE896", () =>
            {
                var imported = store.ImportCodexCliAccount();
                if (imported != null)
                {
                    if (closeOnDone) this.inlineAddProvider = null;
                    MessageBox.Show(this, L("windows_account_codex_imported", imported.DisplayName), entry.DisplayName, MessageBoxButton.OK, MessageBoxImage.Information);
                }
                else
                {
                    MessageBox.Show(this, L("windows_account_codex_not_found"), entry.DisplayName, MessageBoxButton.OK, MessageBoxImage.Information);
                }
                this.ShowPane();
            });
            actions.Children.Add(loginBtn);
            actions.Children.Add(importBtn);
            section.Row(L("windows_account_add"), L("windows_codex_add_hint"), actions);
        }
        else if (entry.SupportsAPIKey)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var labelBox = new TextBox { Width = 112, Height = 28, VerticalContentAlignment = VerticalAlignment.Center };
            var labelPlaceholder = MenuElements.Text(L("windows_account_label_placeholder"), Typography.Footnote, this.palette.Tertiary);
            labelPlaceholder.IsHitTestVisible = false;
            labelPlaceholder.VerticalAlignment = VerticalAlignment.Center;
            labelPlaceholder.Margin = new Thickness(8, 0, 4, 0);
            labelBox.TextChanged += (_, _) =>
                labelPlaceholder.Visibility = labelBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            var labelHost = new Grid { Margin = new Thickness(0, 0, 6, 0) };
            labelHost.Children.Add(labelBox);
            labelHost.Children.Add(labelPlaceholder);

            var keyBox = new PasswordBox { Width = 165, Height = 28, VerticalContentAlignment = VerticalAlignment.Center };
            var keyPlaceholder = MenuElements.Text(L("windows_api_key_placeholder"), Typography.Footnote, this.palette.Tertiary);
            keyPlaceholder.IsHitTestVisible = false;
            keyPlaceholder.VerticalAlignment = VerticalAlignment.Center;
            keyPlaceholder.Margin = new Thickness(8, 0, 4, 0);
            keyBox.PasswordChanged += (_, _) =>
                keyPlaceholder.Visibility = keyBox.Password.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            var keyHost = new Grid { Margin = new Thickness(0, 0, 8, 0) };
            keyHost.Children.Add(keyBox);
            keyHost.Children.Add(keyPlaceholder);

            void SubmitApiKey()
            {
                if (string.IsNullOrWhiteSpace(keyBox.Password))
                {
                    MessageBox.Show(this, L("windows_account_key_required"), entry.DisplayName, MessageBoxButton.OK, MessageBoxImage.Information);
                    keyBox.Focus();
                    return;
                }
                store.AddApiKeyAccount(entry.Provider, labelBox.Text, keyBox.Password);
                labelBox.Clear();
                keyBox.Clear();
                if (closeOnDone) this.inlineAddProvider = null;
                this.RebuildSidebar();
                this.ShowPane();
            }
            keyBox.KeyDown += (_, args) =>
            {
                if (args.Key == Key.Enter)
                {
                    SubmitApiKey();
                    args.Handled = true;
                }
            };
            row.Children.Add(labelHost);
            row.Children.Add(keyHost);
            row.Children.Add(this.PillActionButton(L("windows_api_key_add"), "\uE710", SubmitApiKey, accent: true));
            section.Row(L("windows_api_key_add"), null, row);
        }
        else if (entry.ManualCookieSupported)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var labelBox = new TextBox { Width = 112, Height = 28, VerticalContentAlignment = VerticalAlignment.Center };
            var labelPlaceholder = MenuElements.Text(L("windows_account_label_placeholder"), Typography.Footnote, this.palette.Tertiary);
            labelPlaceholder.IsHitTestVisible = false;
            labelPlaceholder.VerticalAlignment = VerticalAlignment.Center;
            labelPlaceholder.Margin = new Thickness(8, 0, 4, 0);
            labelBox.TextChanged += (_, _) =>
                labelPlaceholder.Visibility = labelBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            var labelHost = new Grid { Margin = new Thickness(0, 0, 6, 0) };
            labelHost.Children.Add(labelBox);
            labelHost.Children.Add(labelPlaceholder);

            var cookieBox = new PasswordBox { Width = 165, Height = 28, VerticalContentAlignment = VerticalAlignment.Center };
            var cookiePlaceholder = MenuElements.Text("Cookie", Typography.Footnote, this.palette.Tertiary);
            cookiePlaceholder.IsHitTestVisible = false;
            cookiePlaceholder.VerticalAlignment = VerticalAlignment.Center;
            cookiePlaceholder.Margin = new Thickness(8, 0, 4, 0);
            cookieBox.PasswordChanged += (_, _) =>
                cookiePlaceholder.Visibility = cookieBox.Password.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            var cookieHost = new Grid { Margin = new Thickness(0, 0, 8, 0) };
            cookieHost.Children.Add(cookieBox);
            cookieHost.Children.Add(cookiePlaceholder);

            void SubmitCookie()
            {
                if (string.IsNullOrWhiteSpace(cookieBox.Password))
                {
                    MessageBox.Show(this, L("windows_account_cookie_required"), entry.DisplayName, MessageBoxButton.OK, MessageBoxImage.Information);
                    cookieBox.Focus();
                    return;
                }
                store.AddCookieAccount(entry.Provider, labelBox.Text, cookieBox.Password);
                labelBox.Clear();
                cookieBox.Clear();
                if (closeOnDone) this.inlineAddProvider = null;
                this.ShowPane();
            }
            cookieBox.KeyDown += (_, args) =>
            {
                if (args.Key == Key.Enter)
                {
                    SubmitCookie();
                    args.Handled = true;
                }
            };
            row.Children.Add(labelHost);
            row.Children.Add(cookieHost);
            row.Children.Add(this.PillActionButton(L("windows_account_add"), "\uE710", SubmitCookie, accent: true));
            section.Row(L("windows_account_add"), "Cookie", row);
        }
        else if (AppController.LoginCommand(entry.Provider) is { } cmd)
        {
            var btn = this.PillActionButton(L("windows_account_add"), "\uE756", () => this.controller.RunLogin(entry), accent: true);
            section.Row(L("windows_account_add"), cmd, btn);
        }
    }

    private FrameworkElement BuildAccountCard(
        ProviderCatalogEntry entry,
        CodexBar.Windows.Native.AccountStore.ProviderAccount acc,
        bool isActive,
        bool showQuotaBars,
        string? extraMeta = null,
        bool allowDrag = false)
    {
        var store = this.controller.Store;
        var payload = store.PayloadForAccount(entry.Provider, acc.Id);
        var cardModel = payload != null
            ? CardModelBuilder.Build(new CardModelBuilder.Input(
                entry,
                payload,
                isActive ? store.EffectiveCost(entry.Provider) : null,
                payload.Error?.Message,
                false,
                false,
                false,
                this.S,
                this.palette.Primary,
                DateTimeOffset.Now))
            : null;

        var container = new StackPanel { Margin = new Thickness(0, 2, 0, 2) };

        // Row 1: Optional drag handle + Name + badges on left, sleek ghost icon actions on right
        var topRow = new DockPanel { LastChildFill = true };
        var controls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var targetId = acc.Id;
        if (this.editingAccountId == acc.Id)
        {
            var renameBox = new TextBox
            {
                Text = acc.Label ?? acc.DisplayName,
                Width = 140,
                Height = 26,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            void CommitRename()
            {
                store.RenameAccount(entry.Provider, targetId, renameBox.Text);
                this.editingAccountId = null;
                this.ShowPane();
            }
            renameBox.KeyDown += (_, args) =>
            {
                if (args.Key == Key.Enter)
                {
                    CommitRename();
                    args.Handled = true;
                }
                else if (args.Key == Key.Escape)
                {
                    this.editingAccountId = null;
                    this.ShowPane();
                    args.Handled = true;
                }
            };
            var saveBtn = this.PillActionButton(L("windows_api_key_save"), null, CommitRename, accent: true);
            saveBtn.Margin = new Thickness(0, 0, 4, 0);
            var cancelBtn = this.PillActionButton(L("windows_account_cancel"), null, () =>
            {
                this.editingAccountId = null;
                this.ShowPane();
            }, ghost: true);
            controls.Children.Add(renameBox);
            controls.Children.Add(saveBtn);
            controls.Children.Add(cancelBtn);
        }
        else
        {
            if (!isActive)
            {
                var switchBtn = this.PillActionButton(L("windows_account_switch"), null, () =>
                {
                    store.SelectAccount(entry.Provider, targetId);
                    this.ShowPane();
                }, accent: false, ghost: false);
                switchBtn.Margin = new Thickness(0, 0, 4, 0);
                controls.Children.Add(switchBtn);
            }
            var refreshBtn = this.GhostIconButton("\uE72C", L("Refresh"), async () =>
            {
                await store.RefreshAccountAsync(entry.Provider, targetId);
                this.ShowPane();
            });
            refreshBtn.Margin = new Thickness(0, 0, 2, 0);
            controls.Children.Add(refreshBtn);

            var renameBtn = this.GhostIconButton("\uE70F", L("windows_account_rename"), () =>
            {
                this.editingAccountId = targetId;
                this.ShowPane();
            });
            renameBtn.Margin = new Thickness(0, 0, 2, 0);
            controls.Children.Add(renameBtn);

            var delBtn = this.GhostIconButton("\uE74D", L("windows_account_delete"), () =>
            {
                if (this.editingAccountId == targetId)
                {
                    this.editingAccountId = null;
                }
                store.RemoveAccount(entry.Provider, targetId);
                this.ShowPane();
            }, danger: true);
            controls.Children.Add(delBtn);
        }
        DockPanel.SetDock(controls, Dock.Right);
        topRow.Children.Add(controls);

        var leftHeader = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (allowDrag)
        {
            var grip = new TextBlock
            {
                Text = "⋮⋮",
                FontSize = 11,
                Foreground = Palette.Brush(this.palette.Tertiary),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(-2, 0, 6, 0),
                Cursor = Cursors.SizeNS,
                ToolTip = L("windows_drag_to_reorder"),
            };
            leftHeader.Children.Add(grip);
        }
        leftHeader.Children.Add(MenuElements.Text(acc.DisplayName, Typography.Subheadline + 0.5, this.palette.Primary, FontWeights.SemiBold));
        if (isActive)
        {
            var badgeBg = Color.FromArgb(0x24, this.palette.Accent.R, this.palette.Accent.G, this.palette.Accent.B);
            leftHeader.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(4),
                Background = Palette.Brush(badgeBg),
                Padding = new Thickness(6, 1, 6, 1),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = MenuElements.Text(L("windows_account_current"), Typography.Caption - 1, this.palette.AccentText, FontWeights.Medium),
            });
        }
        if (!string.IsNullOrWhiteSpace(cardModel?.PlanText))
        {
            leftHeader.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(4),
                Background = Palette.Brush(this.palette.Fill),
                Padding = new Thickness(6, 1, 6, 1),
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = MenuElements.Text(cardModel!.PlanText!, Typography.Caption - 1, this.palette.Secondary),
            });
        }
        topRow.Children.Add(leftHeader);
        container.Children.Add(topRow);

        // Row 2: Secondary metadata (email / masked key / platform stats / updated time)
        var metaParts = new List<string>();
        if (!string.IsNullOrEmpty(acc.MaskedApiKey))
        {
            metaParts.Add(acc.MaskedApiKey!);
        }
        else if (!string.IsNullOrWhiteSpace(acc.Email) && !string.Equals(acc.Email, acc.DisplayName, StringComparison.OrdinalIgnoreCase))
        {
            metaParts.Add(acc.Email!);
        }
        if (!string.IsNullOrEmpty(extraMeta))
        {
            metaParts.Add(extraMeta);
        }
        if (payload?.Usage?.UpdatedAt is { } updated && updated != default)
        {
            metaParts.Add(UsageFormatter.UpdatedString(updated, DateTimeOffset.Now));
        }
        if (metaParts.Count > 0)
        {
            var metaLine = MenuElements.Text(string.Join(" · ", metaParts), Typography.Footnote, this.palette.Secondary);
            metaLine.Margin = new Thickness(allowDrag ? 14 : 0, 3, 0, 0);
            container.Children.Add(metaLine);
        }

        // Row 3: Live quota bars / balance / error
        if (showQuotaBars)
        {
            if (payload?.Error != null && payload.Usage == null)
            {
                var errLine = MenuElements.Text(UsageStore.FriendlyError(payload.Error.Message), Typography.Footnote, this.palette.Error, wrapping: TextWrapping.Wrap);
                errLine.Margin = new Thickness(allowDrag ? 14 : 0, 6, 0, 0);
                container.Children.Add(errLine);
            }
            else if (cardModel is { Metrics.Count: > 0 })
            {
                var metricsBox = new StackPanel { Margin = new Thickness(allowDrag ? 14 : 0, 8, 0, 0) };
                var tint = CardModelBuilder.BrandColor(entry);
                for (var i = 0; i < cardModel.Metrics.Count; i++)
                {
                    var metricView = this.MetricInlineRow(cardModel.Metrics[i], tint);
                    if (i > 0)
                    {
                        metricView.Margin = new Thickness(0, 8, 0, 0);
                    }
                    metricsBox.Children.Add(metricView);
                }
                container.Children.Add(metricsBox);
            }
            else
            {
                var hint = MenuElements.Text(L("windows_accounts_not_fetched"), Typography.Footnote, this.palette.Tertiary);
                hint.Margin = new Thickness(allowDrag ? 14 : 0, 6, 0, 0);
                container.Children.Add(hint);
            }
        }

        var host = new Border
        {
            Background = Brushes.Transparent,
            Child = container,
        };

        if (allowDrag && this.editingAccountId != acc.Id)
        {
            var dragFormat = "QuoAccountReorder:" + entry.Provider;
            var dragKey = $"{entry.Provider}:{acc.Id}";
            host.AllowDrop = true;
            host.PreviewMouseLeftButtonDown += (_, args) =>
            {
                if (args.OriginalSource is DependencyObject src && IsDescendant(src, controls))
                {
                    return;
                }
                this.accountDragOrigin = args.GetPosition(this);
                this.accountDragKey = dragKey;
            };
            host.PreviewMouseMove += (_, args) =>
            {
                if (args.LeftButton != MouseButtonState.Pressed
                    || this.accountDragInProgress
                    || this.accountDragOrigin is not { } origin
                    || this.accountDragKey != dragKey)
                {
                    return;
                }
                var current = args.GetPosition(this);
                if (Math.Abs(current.Y - origin.Y) < 6 && Math.Abs(current.X - origin.X) < 6)
                {
                    return;
                }
                this.accountDragInProgress = true;
                try
                {
                    DragDrop.DoDragDrop(host, new DataObject(dragFormat, acc.Id), DragDropEffects.Move);
                }
                finally
                {
                    this.accountDragInProgress = false;
                    this.accountDragOrigin = null;
                    this.accountDragKey = null;
                }
            };
            host.DragOver += (_, args) =>
            {
                if (!args.Data.GetDataPresent(dragFormat))
                {
                    args.Effects = DragDropEffects.None;
                    args.Handled = true;
                    return;
                }
                var sourceId = args.Data.GetData(dragFormat) as string;
                if (string.IsNullOrEmpty(sourceId) || string.Equals(sourceId, acc.Id, StringComparison.OrdinalIgnoreCase))
                {
                    args.Effects = DragDropEffects.None;
                    host.BorderThickness = new Thickness(0);
                    args.Handled = true;
                    return;
                }
                args.Effects = DragDropEffects.Move;
                var insertBefore = args.GetPosition(host).Y < host.ActualHeight / 2;
                host.BorderBrush = Palette.Brush(this.palette.Accent);
                host.BorderThickness = insertBefore ? new Thickness(0, 2, 0, 0) : new Thickness(0, 0, 0, 2);
                args.Handled = true;
            };
            host.DragLeave += (_, _) => host.BorderThickness = new Thickness(0);
            host.Drop += (_, args) =>
            {
                host.BorderThickness = new Thickness(0);
                if (!args.Data.GetDataPresent(dragFormat)) return;
                var sourceId = args.Data.GetData(dragFormat) as string;
                if (string.IsNullOrEmpty(sourceId) || string.Equals(sourceId, acc.Id, StringComparison.OrdinalIgnoreCase)) return;

                var insertBefore = args.GetPosition(host).Y < host.ActualHeight / 2;
                var ids = store.Accounts(entry.Provider).Select(a => a.Id).ToList();
                var fromIdx = ids.FindIndex(id => string.Equals(id, sourceId, StringComparison.OrdinalIgnoreCase));
                if (fromIdx < 0) return;
                var moving = ids[fromIdx];
                ids.RemoveAt(fromIdx);
                var targetIdx = ids.FindIndex(id => string.Equals(id, acc.Id, StringComparison.OrdinalIgnoreCase));
                if (targetIdx < 0) return;
                ids.Insert(insertBefore ? targetIdx : targetIdx + 1, moving);
                store.ReorderAccounts(entry.Provider, ids);
                this.ShowPane();
                args.Handled = true;
            };
        }

        return host;
    }

    private void AccountsSection(FormBuilder form, ProviderCatalogEntry entry)
    {
        var store = this.controller.Store;
        var accounts = store.Accounts(entry.Provider);
        var activeId = store.ActiveAccountId(entry.Provider);

        var canManage = entry.Provider is "antigravity" or "codex"
            || entry.SupportsAPIKey
            || entry.ManualCookieSupported
            || AppController.LoginCommand(entry.Provider) != null;
        if (!canManage)
        {
            return;
        }

        string? footer = entry.Provider switch
        {
            "antigravity" => L("windows_antigravity_login_hint"),
            "codex" => L("windows_codex_add_hint"),
            _ when entry.SupportsAPIKey => L("windows_api_key_hint"),
            _ => null,
        };
        var sectionTitle = entry.SupportsAPIKey ? L("windows_section_api_keys") : L("Accounts");
        var section = form.Section(sectionTitle, footer);

        var dsCost = entry.Provider == "deepseek" ? store.Cost("deepseek") : null;
        var platformKeys = dsCost?.KeyBreakdowns;
        var platformCurrency = dsCost?.CurrencyCode ?? "CNY";
        var matchedPlatformIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (accounts.Count == 0 && (platformKeys == null || platformKeys.Count == 0))
        {
            var emptyText = entry.SupportsAPIKey ? L("windows_api_key_empty") : L("windows_account_empty");
            section.Row(emptyText, null, new TextBlock { Text = "" });
        }
        else
        {
            var canDrag = accounts.Count >= 2;
            foreach (var acc in accounts)
            {
                var isActive = acc.Id == activeId;
                string? extraInfo = null;
                if (platformKeys != null && acc.ApiKey is { Length: >= 4 } rawKey)
                {
                    var suffix = rawKey.Trim()[^4..];
                    var matched = platformKeys.FirstOrDefault(k =>
                        !string.IsNullOrEmpty(k.SensitiveId) && k.SensitiveId.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
                    if (matched != null)
                    {
                        matchedPlatformIds.Add(matched.KeyId);
                        extraInfo = $"{UsageFormatter.TokenCountString(matched.TotalTokens)} token · {UsageFormatter.CurrencyString(matched.TotalCost, platformCurrency)}";
                    }
                }
                section.Custom(this.BuildAccountCard(entry, acc, isActive, showQuotaBars: true, extraMeta: extraInfo, allowDrag: canDrag));
            }

            if (platformKeys != null)
            {
                foreach (var pk in platformKeys)
                {
                    if (matchedPlatformIds.Contains(pk.KeyId))
                    {
                        continue;
                    }
                    var isViewing = string.Equals(store.SelectedDeepSeekKeyId, pk.KeyId, StringComparison.OrdinalIgnoreCase);
                    var keyId = pk.KeyId;
                    var pkControls = new StackPanel { Orientation = Orientation.Horizontal };
                    var viewBtn = new Button
                    {
                        Content = isViewing ? L("windows_scope_all") : L("windows_key_view"),
                        Padding = new Thickness(10, 4, 10, 4),
                    };
                    viewBtn.Click += (_, _) =>
                    {
                        store.SelectDeepSeekKey(isViewing ? "all" : keyId);
                        this.ShowPane();
                    };
                    pkControls.Children.Add(viewBtn);

                    var pkParts = new List<string> { isViewing ? L("windows_key_viewing") : L("windows_platform_synced") };
                    if (!string.IsNullOrEmpty(pk.SensitiveId))
                    {
                        pkParts.Add(pk.SensitiveId!);
                    }
                    pkParts.Add($"{UsageFormatter.TokenCountString(pk.TotalTokens)} token");
                    pkParts.Add(UsageFormatter.CurrencyString(pk.TotalCost, platformCurrency));
                    section.Row(pk.KeyName, string.Join(" · ", pkParts), pkControls);
                }
            }
        }

        if (entry.Provider == "antigravity")
        {
            var running = store.IsAntigravityLoginRunning;
            var subtitle = running ? L("windows_antigravity_login_waiting") : "Google OAuth";
            section.Button(
                L("windows_account_add"),
                subtitle,
                running ? L("windows_antigravity_login_waiting") : L("windows_account_add"),
                () => this.controller.RunLogin(entry),
                enabled: !running);
        }
        else if (entry.Provider == "codex")
        {
            var actions = new StackPanel { Orientation = Orientation.Horizontal };
            var loginBtn = new Button
            {
                Content = L("windows_account_add"),
                Padding = new Thickness(12, 4, 12, 4),
                Margin = new Thickness(0, 0, 8, 0),
            };
            loginBtn.Click += (_, _) => this.controller.RunLogin(entry);
            var importBtn = new Button
            {
                Content = L("windows_account_import_codex"),
                Padding = new Thickness(12, 4, 12, 4),
            };
            importBtn.Click += (_, _) =>
            {
                var imported = store.ImportCodexCliAccount();
                if (imported != null)
                {
                    MessageBox.Show(this, L("windows_account_codex_imported", imported.DisplayName), entry.DisplayName, MessageBoxButton.OK, MessageBoxImage.Information);
                }
                else
                {
                    MessageBox.Show(this, L("windows_account_codex_not_found"), entry.DisplayName, MessageBoxButton.OK, MessageBoxImage.Information);
                }
                this.ShowPane();
            };
            actions.Children.Add(loginBtn);
            actions.Children.Add(importBtn);
            section.Row(L("windows_account_add"), "codex login", actions);
        }
        else if (entry.SupportsAPIKey)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var labelBox = new TextBox
            {
                Width = 112,
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            var labelPlaceholder = MenuElements.Text(L("windows_account_label_placeholder"), Typography.Footnote, this.palette.Tertiary);
            labelPlaceholder.IsHitTestVisible = false;
            labelPlaceholder.VerticalAlignment = VerticalAlignment.Center;
            labelPlaceholder.Margin = new Thickness(8, 0, 4, 0);
            labelBox.TextChanged += (_, _) =>
                labelPlaceholder.Visibility = labelBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            var labelHost = new Grid { Margin = new Thickness(0, 0, 6, 0) };
            labelHost.Children.Add(labelBox);
            labelHost.Children.Add(labelPlaceholder);

            var keyBox = new PasswordBox
            {
                Width = 160,
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            var keyPlaceholder = MenuElements.Text(L("windows_api_key_placeholder"), Typography.Footnote, this.palette.Tertiary);
            keyPlaceholder.IsHitTestVisible = false;
            keyPlaceholder.VerticalAlignment = VerticalAlignment.Center;
            keyPlaceholder.Margin = new Thickness(8, 0, 4, 0);
            keyBox.PasswordChanged += (_, _) =>
                keyPlaceholder.Visibility = keyBox.Password.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            var keyHost = new Grid { Margin = new Thickness(0, 0, 6, 0) };
            keyHost.Children.Add(keyBox);
            keyHost.Children.Add(keyPlaceholder);

            void SubmitApiKey()
            {
                if (string.IsNullOrWhiteSpace(keyBox.Password))
                {
                    MessageBox.Show(this, L("windows_account_key_required"), entry.DisplayName, MessageBoxButton.OK, MessageBoxImage.Information);
                    keyBox.Focus();
                    return;
                }
                store.AddApiKeyAccount(entry.Provider, labelBox.Text, keyBox.Password);
                labelBox.Clear();
                keyBox.Clear();
                this.RebuildSidebar();
                this.ShowPane();
            }
            keyBox.KeyDown += (_, args) =>
            {
                if (args.Key == Key.Enter)
                {
                    SubmitApiKey();
                    args.Handled = true;
                }
            };

            var addBtn = new Button
            {
                Content = L("windows_api_key_add"),
                Padding = new Thickness(10, 4, 10, 4),
            };
            addBtn.Click += (_, _) => SubmitApiKey();
            row.Children.Add(labelHost);
            row.Children.Add(keyHost);
            row.Children.Add(addBtn);
            section.Row(L("windows_api_key_add"), null, row);

            if (entry.Provider == "deepseek")
            {
                var ptBox = new PasswordBox { Width = 200, VerticalContentAlignment = VerticalAlignment.Center };
                var ptSave = new Button { Content = L("windows_api_key_save"), Padding = new Thickness(12, 3, 12, 3), Margin = new Thickness(8, 0, 0, 0) };
                var ptRow = new StackPanel { Orientation = Orientation.Horizontal };
                ptRow.Children.Add(ptBox);
                ptRow.Children.Add(ptSave);
                var ptSub = store.HasDeepSeekPlatformToken
                    ? $"{L("windows_api_key_configured")} · {L("windows_deepseek_platform_token_subtitle")}"
                    : L("windows_deepseek_platform_token_subtitle");
                section.Row(L("windows_deepseek_platform_token_title"), ptSub, ptRow);
                ptSave.Click += async (_, _) =>
                {
                    ptSave.IsEnabled = false;
                    var err = await store.SetDeepSeekPlatformTokenAsync(ptBox.Password);
                    ptSave.IsEnabled = true;
                    ptBox.Clear();
                    if (err != null)
                    {
                        MessageBox.Show(this, err, entry.DisplayName, MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }
                    this.ShowPane();
                    _ = store.RefreshCostAsync(force: true);
                };
            }
        }
        else if (entry.ManualCookieSupported)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var labelBox = new TextBox
            {
                Width = 100,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = L("windows_account_label_placeholder"),
            };
            var cookieBox = new PasswordBox
            {
                Width = 140,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            var addBtn = new Button
            {
                Content = L("windows_account_add"),
                Padding = new Thickness(10, 4, 10, 4),
            };
            addBtn.Click += (_, _) =>
            {
                if (string.IsNullOrWhiteSpace(cookieBox.Password))
                {
                    return;
                }
                store.AddCookieAccount(entry.Provider, labelBox.Text, cookieBox.Password);
                this.ShowPane();
            };
            row.Children.Add(labelBox);
            row.Children.Add(cookieBox);
            row.Children.Add(addBtn);
            section.Row(L("windows_account_add"), "Cookie", row);
        }
        else if (AppController.LoginCommand(entry.Provider) is { } loginCommand)
        {
            section.Button(L("windows_account_add"), loginCommand, L("windows_account_add"), () => this.controller.RunLogin(entry));
        }
    }

    /// `ProviderAccentColorSettingsView`: hex field, color swatch (system color dialog) and Reset when overridden.
    private void AccentColorSection(FormBuilder form, ProviderCatalogEntry entry)
    {
        var section = form.Section(L("provider_accent_color_title"), L("provider_accent_color_footer"));
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var current = CardModelBuilder.BrandColor(entry);
        var hex = new TextBox
        {
            Text = Hex(current),
            Width = 92,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = Typography.Body,
            VerticalContentAlignment = VerticalAlignment.Center,
            ToolTip = L("provider_accent_color_hex_label"),
        };
        var swatch = new Border
        {
            Width = 52,
            Height = 26,
            CornerRadius = new CornerRadius(13),
            Background = Palette.Brush(current),
            BorderBrush = Palette.Brush(this.palette.Separator),
            BorderThickness = new Thickness(3),
            Margin = new Thickness(10, 0, 0, 0),
            Cursor = Cursors.Hand,
            ToolTip = L("provider_accent_color_title"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        row.Children.Add(hex);
        row.Children.Add(swatch);
        if (entry.AccentColorOverridden)
        {
            var reset = new Button
            {
                Content = L("provider_accent_color_reset"),
                Padding = new Thickness(10, 2, 10, 2),
                Margin = new Thickness(12, 0, 0, 0),
                FontFamily = Typography.Family,
                FontSize = Typography.Footnote,
                VerticalAlignment = VerticalAlignment.Center,
            };
            reset.Click += async (_, _) => await this.ApplyAccent(entry, null);
            row.Children.Add(reset);
        }

        void Commit()
        {
            var text = hex.Text.Trim();
            if (!text.StartsWith('#'))
            {
                text = "#" + text;
            }
            if (!System.Text.RegularExpressions.Regex.IsMatch(text, "^#[0-9A-Fa-f]{6}$"))
            {
                hex.Text = Hex(CardModelBuilder.BrandColor(entry));
                return;
            }
            if (!string.Equals(text, Hex(CardModelBuilder.BrandColor(entry)), StringComparison.OrdinalIgnoreCase))
            {
                _ = this.ApplyAccent(entry, text.ToUpperInvariant());
            }
        }
        hex.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Enter)
            {
                args.Handled = true;
                Commit();
            }
        };
        hex.LostKeyboardFocus += (_, _) => Commit();
        swatch.MouseLeftButtonUp += async (_, _) =>
        {
            if (ColorChooser.Show(this, CardModelBuilder.BrandColor(entry)) is { } picked)
            {
                await this.ApplyAccent(entry, Hex(picked));
            }
        };
        section.Custom(row);
    }

    private async System.Threading.Tasks.Task ApplyAccent(ProviderCatalogEntry entry, string? hex)
    {
        if (await this.controller.Store.SetAccentColorAsync(entry, hex) is { } error)
        {
            MessageBox.Show(this, error, entry.DisplayName, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        this.controller.UpdateTrayIcons();
        this.ShowPane();
    }

    private static string Hex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    /// `ProviderDetailHeaderRow`: brand glyph, name, "cli version • updated" subtitle, refresh and the enable switch.
    private FrameworkElement ProviderHeaderRow(ProviderCatalogEntry entry, ProviderPayload? payload)
    {
        var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var icon = new Image
        {
            Source = ProviderIcons.Template(entry.IconResourceName, this.palette.Secondary),
            Width = 28,
            Height = 28,
            Margin = new Thickness(0, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        row.Children.Add(icon);

        var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(MenuElements.Text(entry.DisplayName, 16, this.palette.Primary, FontWeights.SemiBold));
        var detailLine = string.IsNullOrWhiteSpace(payload?.Version) ? entry.CliName : $"{entry.CliName} {payload!.Version}";
        var subtitle = MenuElements.Text($"{detailLine} • {this.UsageSubtitle(entry, payload)}", Typography.Footnote, this.palette.Secondary);
        subtitle.Margin = new Thickness(0, 2, 0, 0);
        titles.Children.Add(subtitle);
        Grid.SetColumn(titles, 1);
        row.Children.Add(titles);

        var refresh = new Button
        {
            Content = new TextBlock { Text = MenuElements.Glyphs.Refresh, FontFamily = Typography.Symbols, FontSize = 13, Foreground = Palette.Brush(this.palette.Secondary) },
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(6),
            Margin = new Thickness(8, 0, 6, 0),
            Cursor = Cursors.Hand,
            ToolTip = L("Refresh"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        refresh.Click += (_, _) => this.controller.Refresh();
        Grid.SetColumn(refresh, 2);
        row.Children.Add(refresh);

        var toggle = new ToggleSwitch(entry.Enabled) { VerticalAlignment = VerticalAlignment.Center, ToolTip = L("Enabled") };
        toggle.Toggled += async on =>
        {
            if (!await this.SetProviderEnabled(entry, on))
            {
                toggle.IsOn = !on;
            }
        };
        Grid.SetColumn(toggle, 3);
        row.Children.Add(toggle);
        return row;
    }

    private async System.Threading.Tasks.Task<bool> SetProviderEnabled(ProviderCatalogEntry entry, bool on)
    {
        if (await this.controller.Store.SetProviderEnabledAsync(entry, on) is { } error)
        {
            MessageBox.Show(this, error, entry.DisplayName, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        this.RebuildSidebar();
        this.ShowPane();
        _ = this.controller.Store.RefreshAsync();
        return true;
    }

    /// Second half of `providerSubtitle`.
    private string UsageSubtitle(ProviderCatalogEntry entry, ProviderPayload? payload)
    {
        var store = this.controller.Store;
        if (store.IsStale(entry.Provider) || (payload?.Usage == null && store.Error(entry.Provider) != null))
        {
            return L("last_fetch_failed");
        }
        return payload?.Usage?.UpdatedAt is { } at && at != default
            ? UsageFormatter.UpdatedString(at, DateTimeOffset.Now)
            : L("usage_not_fetched_yet");
    }

    private string UpdatedText(ProviderCatalogEntry entry, ProviderPayload? payload)
    {
        if (payload?.Usage?.UpdatedAt is { } at && at != default)
        {
            return UsageFormatter.UpdatedString(at, DateTimeOffset.Now);
        }
        if (this.controller.Store.IsRefreshing)
        {
            return L("Refreshing");
        }
        return this.controller.Store.Error(entry.Provider) != null ? L("Unavailable") : L("Not fetched yet");
    }

    private static string StatusLabel(string indicator) => indicator switch
    {
        "none" => L("status_operational"),
        "minor" => L("status_partial_outage"),
        "major" => L("status_major_outage"),
        "critical" => L("status_critical_issue"),
        "maintenance" => L("status_maintenance"),
        _ => L("status_unknown"),
    };

    /// `ProviderMetricsInlineView` under the "Usage" header.
    private void UsageSection(FormBuilder form, ProviderCatalogEntry entry, CardModel model)
    {
        var usage = form.Section(L("Usage"));
        var hasContent = false;
        foreach (var metric in model.Metrics)
        {
            usage.Custom(this.MetricInlineRow(metric, model.ProgressColor));
            hasContent = true;
        }
        if (model.UsageNotes.Count > 0)
        {
            var notes = new StackPanel();
            foreach (var note in model.UsageNotes)
            {
                notes.Children.Add(MenuElements.Text(note, Typography.Footnote, this.palette.Secondary, wrapping: TextWrapping.Wrap, maxLines: 2));
            }
            usage.Custom(notes);
            hasContent = true;
        }
        if (model.CreditsText != null)
        {
            usage.Info(L("Credits"), model.CreditsText);
            hasContent = true;
        }
        if (model.LimitResetCredits is { } resetCredits)
        {
            usage.Custom(this.ResetCreditsInlineRow(resetCredits));
            hasContent = true;
        }
        if (model.ProviderCost is { } cost)
        {
            usage.Custom(this.CostInlineRow(cost, model.ProgressColor));
            hasContent = true;
        }
        if (model.InlineDashboard is { } dash && dash.Kpis.Count > 0)
        {
            foreach (var kpi in dash.Kpis)
            {
                usage.Info(kpi.Title, kpi.Value);
            }
            hasContent = true;
        }
        else if (model.TokenUsage is { } tokens)
        {
            usage.Custom(this.InlineTextRow(tokens.Header, tokens.SessionLine));
            usage.Custom(this.InlineTextRow("", tokens.MonthLine));
            hasContent = true;
        }
        if (!hasContent)
        {
            var placeholder = !entry.Enabled
                ? L("Disabled — no recent data")
                : this.controller.Store.IsRefreshing ? L("Refreshing") : model.Placeholder ?? L("No usage yet");
            usage.Text(placeholder);
        }
    }

    /// `ProviderMetricInlineRow`: title with percent, reset time on the right, bar, then meta and detail lines.
    private FrameworkElement MetricInlineRow(MetricModel metric, Color tint)
    {
        var row = new StackPanel { Margin = new Thickness(0, 2, 0, 2) };
        var header = new DockPanel { LastChildFill = true };
        var trailing = metric.StatusText ?? metric.ResetText;
        if (trailing != null)
        {
            var reset = MenuElements.Text(trailing, Typography.Footnote, this.palette.Secondary);
            reset.Margin = new Thickness(8, 0, 0, 0);
            reset.VerticalAlignment = VerticalAlignment.Bottom;
            DockPanel.SetDock(reset, Dock.Right);
            header.Children.Add(reset);
        }
        header.Children.Add(metric.StatusText != null
            ? MenuElements.Text(metric.Title, Typography.Subheadline + 0.5, this.palette.Primary, FontWeights.SemiBold)
            : MenuElements.MetricTitle(metric.LabelText, metric.PercentValueText, Typography.Subheadline, Typography.Body + 1, this.palette.Primary));
        row.Children.Add(header);
        if (metric.StatusText != null)
        {
            return row;
        }
        row.Children.Add(new UsageProgressBar
        {
            Percent = metric.Percent,
            Tint = tint,
            Track = this.palette.ProgressTrack,
            MarkerColor = Color.FromArgb(0xAD, this.palette.Primary.R, this.palette.Primary.G, this.palette.Primary.B),
            PacePercent = metric.PacePercent,
            PaceOnTop = metric.PaceOnTop,
            WarningMarkerPercents = metric.WarningMarkerPercents,
            Margin = new Thickness(0, 5, 0, 0),
        });
        if (metric.MetaText is { } meta)
        {
            var metaBlock = MenuElements.Text(meta, Typography.Footnote, this.palette.Secondary);
            metaBlock.Margin = new Thickness(0, 5, 0, 0);
            row.Children.Add(metaBlock);
        }
        if (metric.DetailText is { } detail && detail.Length > 0)
        {
            var detailBlock = MenuElements.Text(detail, Typography.Footnote, this.palette.Tertiary);
            detailBlock.Margin = new Thickness(0, 3, 0, 0);
            row.Children.Add(detailBlock);
        }
        return row;
    }

    /// `ProviderLimitResetCreditsInlineRow`: title with the available count, expiries right-aligned below.
    private FrameworkElement ResetCreditsInlineRow(LimitResetCreditsModel model)
    {
        var row = new StackPanel { Margin = new Thickness(0, 2, 0, 2), ToolTip = model.HelpText };
        var header = new DockPanel { LastChildFill = true };
        var count = MenuElements.Text(model.Text, Typography.Footnote, this.palette.Secondary);
        count.Margin = new Thickness(8, 0, 0, 0);
        count.VerticalAlignment = VerticalAlignment.Bottom;
        DockPanel.SetDock(count, Dock.Right);
        header.Children.Add(count);
        header.Children.Add(MenuElements.Text(L("Limit Reset Credits"), Typography.Subheadline + 0.5, this.palette.Primary, FontWeights.SemiBold));
        row.Children.Add(header);
        var expiries = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 4, 0, 0) };
        var clock = MenuElements.Text("\uE823", Typography.Caption - 1, this.palette.Tertiary);
        clock.FontFamily = Typography.Symbols;
        clock.VerticalAlignment = VerticalAlignment.Center;
        clock.Margin = new Thickness(0, 1, 4, 0);
        expiries.Children.Add(clock);
        expiries.Children.Add(MenuElements.Text(model.ExpirySummary, Typography.Caption, this.palette.Tertiary));
        row.Children.Add(expiries);
        return row;
    }

    /// `ProviderMetricInlineCostRow`.
    private FrameworkElement CostInlineRow(ProviderCostSectionModel section, Color tint)
    {
        var row = new StackPanel { Margin = new Thickness(0, 2, 0, 2) };
        var header = new DockPanel { LastChildFill = true };
        if (section.PercentLine != null)
        {
            var percent = MenuElements.Text(section.PercentLine, Typography.Footnote, this.palette.Secondary);
            percent.Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(percent, Dock.Right);
            header.Children.Add(percent);
        }
        header.Children.Add(MenuElements.Text(section.Title, Typography.Subheadline + 0.5, this.palette.Primary, FontWeights.SemiBold));
        row.Children.Add(header);
        if (section.PercentUsed is { } used)
        {
            row.Children.Add(new UsageProgressBar { Percent = used, Tint = tint, Track = this.palette.ProgressTrack, Margin = new Thickness(0, 5, 0, 0) });
        }
        var spend = MenuElements.Text(section.SpendLine, Typography.Footnote, this.palette.Secondary);
        spend.HorizontalAlignment = HorizontalAlignment.Right;
        spend.Margin = new Thickness(0, 5, 0, 0);
        row.Children.Add(spend);
        return row;
    }

    /// `ProviderMetricInlineTextRow`.
    private FrameworkElement InlineTextRow(string title, string value)
    {
        var row = new DockPanel { LastChildFill = true };
        var valueBlock = MenuElements.Text(value, Typography.Footnote, this.palette.Secondary);
        valueBlock.TextAlignment = TextAlignment.Right;
        DockPanel.SetDock(valueBlock, Dock.Right);
        row.Children.Add(valueBlock);
        row.Children.Add(MenuElements.Text(title, Typography.Subheadline + 0.5, this.palette.Primary, FontWeights.SemiBold));
        return row;
    }

    /// `ProviderErrorView`: title, the message (selectable) and a copy button.
    private FrameworkElement ErrorView(ProviderCatalogEntry entry, string message)
    {
        var panel = new StackPanel();
        var header = new DockPanel { LastChildFill = true };
        var copy = new Button
        {
            Content = L("Copy"),
            Padding = new Thickness(10, 2, 10, 2),
            FontFamily = Typography.Family,
            FontSize = Typography.Footnote,
        };
        copy.Click += (_, _) => Clipboard.SetText(message);
        DockPanel.SetDock(copy, Dock.Right);
        header.Children.Add(copy);
        var title = MenuElements.Text(L("last_fetch_failed_with_provider", entry.DisplayName), Typography.Body, this.palette.Primary, FontWeights.SemiBold);
        title.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(title);
        panel.Children.Add(header);
        var body = MenuElements.Text(message, Typography.Footnote, this.palette.Secondary, wrapping: TextWrapping.Wrap, maxLines: 6);
        body.Margin = new Thickness(0, 6, 0, 0);
        body.ToolTip = message;
        panel.Children.Add(body);
        return panel;
    }
}
