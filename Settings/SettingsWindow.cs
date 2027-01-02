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
    private const double SidebarWidth = 248;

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
    private readonly Border sidebarFooterHost = new();
    private readonly Border sidebarCard = new();
    private readonly Border detailHost = new();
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
    private readonly Dictionary<string, string> detailUsageScope = new(StringComparer.OrdinalIgnoreCase);
    private Point? accountDragOrigin;
    private string? accountDragKey;
    private bool accountDragInProgress;

    public SettingsWindow(AppController controller)
    {
        this.controller = controller;
        this.Title = $"Quo {L("Settings...").TrimEnd('.', '…')}";
        this.Width = 940;
        this.Height = 656;
        this.MinWidth = 820;
        this.MinHeight = 540;
        this.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        this.WindowStyle = WindowStyle.None;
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

        // Borderless immersive chrome: eliminates the redundant legacy Windows title bar while keeping native snap/resize/Mica.
        System.Windows.Shell.WindowChrome.SetWindowChrome(this, new System.Windows.Shell.WindowChrome
        {
            CaptionHeight = 42,
            ResizeBorderThickness = new Thickness(6),
            GlassFrameThickness = new Thickness(-1),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false,
        });

        this.searchField = this.SearchField();

        var root = new Grid();
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(SidebarWidth + 14) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // Floating rounded sidebar dock (Linear / Raycast style)
        var sidebarDock = new DockPanel { LastChildFill = true };

        var brandHeader = this.BuildSidebarBrandHeader();
        DockPanel.SetDock(brandHeader, Dock.Top);
        sidebarDock.Children.Add(brandHeader);

        DockPanel.SetDock(this.sidebarFooterHost, Dock.Bottom);
        sidebarDock.Children.Add(this.sidebarFooterHost);

        var sidebarScroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            Content = this.sidebarRows,
            Focusable = false,
            Padding = new Thickness(0, 2, 0, 8),
            Background = Brushes.Transparent,
        };
        System.Windows.Shell.WindowChrome.SetIsHitTestVisibleInChrome(sidebarScroll, true);
        System.Windows.Shell.WindowChrome.SetIsHitTestVisibleInChrome(this.sidebarFooterHost, true);
        sidebarDock.Children.Add(sidebarScroll);

        this.sidebarCard.CornerRadius = new CornerRadius(12);
        this.sidebarCard.Margin = new Thickness(10, 10, 4, 10);
        this.sidebarCard.BorderThickness = new Thickness(1);
        this.sidebarCard.Child = sidebarDock;
        root.Children.Add(this.sidebarCard);

        // Right floating rounded canvas matching the sidebar dock symmetrically
        var detailGrid = new Grid();
        detailGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(36) });
        detailGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var captionBar = this.BuildWindowControlsBar();
        detailGrid.Children.Add(captionBar);

        Grid.SetRow(this.detail, 1);
        this.detail.Margin = new Thickness(0, -18, 0, 0);
        detailGrid.Children.Add(this.detail);

        this.detailHost.CornerRadius = new CornerRadius(12);
        this.detailHost.Margin = new Thickness(4, 10, 10, 10);
        this.detailHost.BorderThickness = new Thickness(1);
        this.detailHost.ClipToBounds = true;
        this.detailHost.Child = detailGrid;
        Grid.SetColumn(this.detailHost, 1);
        root.Children.Add(this.detailHost);
        this.Content = root;

        this.StateChanged += (_, _) =>
        {
            // Keep content cleanly inset when maximized so borderless window chrome doesn't clip at screen edges.
            root.Margin = this.WindowState == WindowState.Maximized
                ? new Thickness(7)
                : new Thickness(0);
        };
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

    private FrameworkElement BuildSidebarBrandHeader()
    {
        var row = new DockPanel
        {
            Margin = new Thickness(14, 12, 12, 10),
            LastChildFill = true,
        };
        var left = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        try
        {
            var logo = new Image
            {
                Source = BitmapFrame.Create(new Uri("pack://application:,,,/Assets/Quo.png")),
                Width = 22,
                Height = 22,
                Margin = new Thickness(0, 0, 9, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            RenderOptions.SetBitmapScalingMode(logo, BitmapScalingMode.HighQuality);
            left.Children.Add(logo);
        }
        catch (IOException)
        {
        }
        left.Children.Add(MenuElements.Text("Quo", 15, this.palette.Primary, FontWeights.SemiBold));
        var verBadge = new Border
        {
            CornerRadius = new CornerRadius(5),
            Background = Palette.Brush(this.palette.Fill),
            Padding = new Thickness(6, 1, 6, 1),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = MenuElements.Text($"v{AppController.Version}", Typography.Caption - 1, this.palette.Tertiary),
        };
        left.Children.Add(verBadge);
        row.Children.Add(left);
        return row;
    }

    private FrameworkElement BuildWindowControlsBar()
    {
        var bar = new DockPanel
        {
            Background = Brushes.Transparent,
            LastChildFill = false,
            Margin = new Thickness(0, 6, 10, 0),
        };

        var controls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Top,
        };

        FrameworkElement CaptionBtn(string glyph, string tooltip, Action onClick, bool isClose = false)
        {
            var icon = new TextBlock
            {
                Text = glyph,
                FontFamily = Typography.Symbols,
                FontSize = 10,
                Foreground = Palette.Brush(this.palette.Secondary),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var btn = new Border
            {
                Width = 30,
                Height = 28,
                CornerRadius = new CornerRadius(7),
                Margin = new Thickness(2, 0, 0, 0),
                Background = Brushes.Transparent,
                Child = icon,
                ToolTip = tooltip,
                Cursor = Cursors.Hand,
            };
            System.Windows.Shell.WindowChrome.SetIsHitTestVisibleInChrome(btn, true);
            btn.MouseEnter += (_, _) =>
            {
                btn.Background = Palette.Brush(isClose ? Color.FromRgb(0xE8, 0x11, 0x23) : this.palette.NavHoverBackground);
                icon.Foreground = Palette.Brush(isClose ? Colors.White : this.palette.Primary);
            };
            btn.MouseLeave += (_, _) =>
            {
                btn.Background = Brushes.Transparent;
                icon.Foreground = Palette.Brush(this.palette.Secondary);
            };
            btn.MouseLeftButtonUp += (_, args) =>
            {
                args.Handled = true;
                onClick();
            };
            return btn;
        }

        controls.Children.Add(CaptionBtn("\uE921", L("Minimize"), () => this.WindowState = WindowState.Minimized));
        controls.Children.Add(CaptionBtn("\uE922", L("Maximize"), () =>
            this.WindowState = this.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized));
        controls.Children.Add(CaptionBtn("\uE8BB", L("Close"), this.Close, isClose: true));

        DockPanel.SetDock(controls, Dock.Right);
        bar.Children.Add(controls);
        return bar;
    }

    private IEnumerable<Pane> MonitorPanes() => new[]
    {
        new Pane("usageSpend", L("tab_usage_spend"), "\uE9D2"),
        new Pane("accounts", L("windows_tab_accounts"), "\uE77B"),
        new Pane("resetWatch", L("windows_tab_reset_watch"), "\uE823"),
    };

    private IEnumerable<Pane> PreferencePanes() => new[]
    {
        new Pane("general", L("tab_general"), "\uE713"),
        new Pane("notifications", L("tab_notifications"), "\uEA8F"),
        new Pane("trayAndMenu", L("windows_tab_tray_and_menu"), "\uE7F4"),
        new Pane("advanced", L("tab_advanced"), "\uE9E9"),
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
            || this.selection is "usageSpend" or "accounts" or "resetWatch")
        {
            this.ShowPane();
        }
    }

    // MARK: - Sidebar

    private static bool IsMainstream(string provider) => MainstreamRank.ContainsKey(provider);

    private void RebuildSidebar()
    {
        this.palette = Palette.Current;
        this.sidebarCard.Background = Palette.Brush(this.palette.IsDark
            ? Color.FromArgb(0x62, 0x1A, 0x1B, 0x1F)
            : Color.FromArgb(0xB8, 0xF4, 0xF5, 0xF8));
        this.sidebarCard.BorderBrush = Palette.Brush(this.palette.CardBorder);

        this.detailHost.Background = Palette.Brush(this.palette.IsDark
            ? Color.FromArgb(0x78, 0x16, 0x17, 0x1B)
            : Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF));
        this.detailHost.BorderBrush = Palette.Brush(this.palette.CardBorder);

        if (this.searchField.Parent is Panel oldParent)
        {
            oldParent.Children.Remove(this.searchField);
        }
        this.sidebarRows.Children.Clear();

        void AddGroupHeader(string text, string? rightBadge = null, double topMargin = 8)
        {
            var hdr = new DockPanel { Margin = new Thickness(14, topMargin, 14, 5) };
            if (!string.IsNullOrEmpty(rightBadge))
            {
                var badge = new Border
                {
                    CornerRadius = new CornerRadius(5),
                    Background = Palette.Brush(this.palette.Fill),
                    Padding = new Thickness(6, 0, 6, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = MenuElements.Text(rightBadge!, Typography.Caption - 1.5, this.palette.Secondary),
                };
                DockPanel.SetDock(badge, Dock.Right);
                hdr.Children.Add(badge);
            }
            hdr.Children.Add(MenuElements.Text(text, Typography.Caption - 0.5, this.palette.Secondary, FontWeights.SemiBold));
            this.sidebarRows.Children.Add(hdr);
        }

        // Group 1: Monitor
        AddGroupHeader(L("windows_nav_group_monitor"), topMargin: 2);
        foreach (var pane in this.MonitorPanes())
        {
            this.sidebarRows.Children.Add(this.NavRow(pane.Key, pane.Title, pane.Glyph));
        }

        // Group 2: Preferences
        AddGroupHeader(L("windows_nav_group_preferences"), topMargin: 12);
        foreach (var pane in this.PreferencePanes())
        {
            this.sidebarRows.Children.Add(this.NavRow(pane.Key, pane.Title, pane.Glyph));
        }

        // Group 3: Providers
        var catalog = this.controller.Store.Catalog.ToList();
        var enabled = catalog.Where(entry => entry.Enabled).ToList();
        var disabledAll = catalog.Where(entry => !entry.Enabled).ToList();
        var disabledMainstream = disabledAll
            .Where(entry => IsMainstream(entry.Provider))
            .OrderBy(entry => MainstreamRank[entry.Provider])
            .ToList();

        AddGroupHeader(L("tab_providers"), enabled.Count > 0 ? $"{enabled.Count}" : null, topMargin: 14);

        foreach (var entry in enabled)
        {
            this.sidebarRows.Children.Add(this.ProviderSidebarRow(entry));
        }

        if (disabledAll.Count > 0)
        {
            this.sidebarRows.Children.Add(this.AddProvidersExpander(disabledMainstream.Count));
            if (this.inactiveExpanded)
            {
                this.searchField.Margin = new Thickness(10, 4, 10, 6);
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
                    none.Margin = new Thickness(16, 4, 12, 4);
                    this.sidebarRows.Children.Add(none);
                }

                if (query.Length == 0 && disabledAll.Count > disabledMainstream.Count)
                {
                    var toggleAllLabel = this.showAllProviders
                        ? L("windows_show_mainstream_only")
                        : L("windows_show_all_providers", disabledAll.Count);
                    var toggleAll = new Border
                    {
                        CornerRadius = new CornerRadius(7),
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

        // Docked bottom footer: About entry + quick refresh button
        this.sidebarFooterHost.BorderBrush = Palette.Brush(this.palette.CardDivider);
        this.sidebarFooterHost.BorderThickness = new Thickness(0, 1, 0, 0);
        this.sidebarFooterHost.Padding = new Thickness(0, 6, 0, 8);
        var footerGrid = new Grid();
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var aboutRow = this.NavRow("about", L("tab_about"), "\uE946");
        footerGrid.Children.Add(aboutRow);

        var refreshBtn = this.GhostIconButton("\uE72C", L("Refresh"), () => this.controller.Refresh());
        refreshBtn.Margin = new Thickness(0, 0, 10, 0);
        Grid.SetColumn(refreshBtn, 1);
        footerGrid.Children.Add(refreshBtn);

        this.sidebarFooterHost.Child = footerGrid;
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
        var idleColor = this.palette.IsDark
            ? Color.FromRgb(0xC8, 0xCC, 0xD4)
            : Color.FromRgb(0x36, 0x39, 0x42);
        var icon = new TextBlock
        {
            Text = glyph,
            FontFamily = Typography.Symbols,
            FontSize = 14,
            Foreground = Palette.Brush(selected ? this.palette.Primary : idleColor),
            Width = 22,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        return this.SidebarRow(key, title, icon, null, idleColor);
    }

    private FrameworkElement ProviderSidebarRow(ProviderCatalogEntry entry)
    {
        var key = "provider:" + entry.Provider;
        var selected = this.selection == key;
        var brand = CardModelBuilder.BrandColor(entry);
        var foreground = selected || entry.Enabled ? this.palette.Primary : this.palette.Secondary;
        var icon = new Image
        {
            Source = ProviderIcons.Template(entry.IconResourceName, entry.Enabled || selected ? brand : this.palette.Secondary),
            Width = 14,
            Height = 14,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var iconBg = entry.Enabled
            ? Color.FromArgb(this.palette.IsDark ? (byte)0x26 : (byte)0x18, brand.R, brand.G, brand.B)
            : this.palette.Fill;
        var iconHost = new Border
        {
            Width = 22,
            Height = 22,
            CornerRadius = new CornerRadius(6),
            Background = Palette.Brush(iconBg),
            Child = icon,
        };

        // Live compact quota/balance pill on the right instead of a generic green dot.
        FrameworkElement? trailing = null;
        if (entry.Enabled)
        {
            var badgeInfo = this.ProviderSidebarMetricBadge(entry);
            if (badgeInfo is { } info)
            {
                trailing = MenuElements.Text(
                    info.Text,
                    Typography.Caption - 0.5,
                    info.IsLow ? this.palette.Error : this.palette.Secondary,
                    info.IsLow ? FontWeights.SemiBold : FontWeights.Normal);
            }
        }

        var row = (Border)this.SidebarRow(key, entry.DisplayName, iconHost, trailing, foreground);
        row.Opacity = entry.Enabled || selected ? 1 : 0.68;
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

    private (string Text, bool IsLow)? ProviderSidebarMetricBadge(ProviderCatalogEntry entry)
    {
        var store = this.controller.Store;
        ProviderPayload? payload = null;
        if (entry.Provider == "codex" && store.DiskCodexAccountId() is { } diskId)
        {
            payload = store.PayloadForAccount("codex", diskId);
        }
        payload ??= store.Payload(entry.Provider);
        var usage = payload?.Usage;
        if (usage == null)
        {
            return null;
        }
        if (entry.BalanceOnly)
        {
            var desc = usage.Primary?.ResetDescription;
            if (!string.IsNullOrWhiteSpace(desc))
            {
                var m = System.Text.RegularExpressions.Regex.Match(desc, @"[¥$]\s*[0-9]+(?:\.[0-9]+)?");
                if (m.Success)
                {
                    return (m.Value.Replace(" ", ""), false);
                }
            }
            return null;
        }
        var primary = usage.Primary;
        var secondary = usage.Secondary;
        if (primary != null && secondary == null && primary.WindowMinutes is >= 7200)
        {
            secondary = primary;
            primary = null;
        }
        double? remaining = null;
        if (entry.Provider == "antigravity" && usage.ExtraRateWindows is { Count: > 0 } extras)
        {
            var gemini = extras.FirstOrDefault(e => e.Window != null && e.UsageKnown && e.Title.Contains("gemini", StringComparison.OrdinalIgnoreCase));
            remaining = gemini?.Window?.RemainingPercent;
        }
        remaining ??= primary?.RemainingPercent ?? secondary?.RemainingPercent;
        if (remaining is { } pct)
        {
            var rounded = (int)Math.Round(Math.Clamp(pct, 0, 100));
            return ($"{rounded}%", rounded <= 10);
        }
        return null;
    }

    /// Linear / Raycast floating pill sidebar item (no legacy Windows vertical accent bar).
    private FrameworkElement SidebarRow(string key, string title, FrameworkElement icon, FrameworkElement? trailing, Color? textColor = null)
    {
        var selected = this.selection == key;
        var grid = new Grid { Height = 34 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        icon.Margin = new Thickness(9, 0, 9, 0);
        icon.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(icon, 0);
        grid.Children.Add(icon);

        var label = MenuElements.Text(
            title,
            Typography.Footnote + 1,
            selected ? this.palette.Primary : (textColor ?? this.palette.Primary),
            selected ? FontWeights.SemiBold : FontWeights.Normal);
        label.VerticalAlignment = VerticalAlignment.Center;
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);

        if (trailing != null)
        {
            trailing.Margin = new Thickness(6, 0, 10, 0);
            trailing.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(trailing, 2);
            grid.Children.Add(trailing);
        }

        var selectedBg = this.palette.IsDark
            ? Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0xF8, 0xFF, 0xFF, 0xFF);
        var selectedBorder = this.palette.IsDark
            ? Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0x18, 0x00, 0x00, 0x00);

        var row = new Border
        {
            CornerRadius = new CornerRadius(8),
            Margin = new Thickness(8, 1.5, 8, 1.5),
            Background = selected ? Palette.Brush(selectedBg) : Brushes.Transparent,
            BorderBrush = selected ? Palette.Brush(selectedBorder) : Brushes.Transparent,
            BorderThickness = new Thickness(1),
            Child = grid,
            Cursor = Cursors.Hand,
        };
        if (selected && !this.palette.IsDark)
        {
            row.Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 6,
                ShadowDepth = 1,
                Opacity = 0.05,
            };
        }
        if (!selected)
        {
            row.MouseEnter += (_, _) =>
            {
                row.Background = Palette.Brush(this.palette.NavHoverBackground);
                label.Foreground = Palette.Brush(this.palette.Primary);
            };
            row.MouseLeave += (_, _) =>
            {
                row.Background = Brushes.Transparent;
                label.Foreground = Palette.Brush(textColor ?? this.palette.Secondary);
            };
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
            case "resetWatch": this.ResetWatch(form); break;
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
        var quit = FormBuilder.BuildPillButton(this.palette, L("quit_app"), "\uE7E8", () => this.controller.Quit(), ghost: true, danger: true);
        DockPanel.SetDock(quit, Dock.Right);
        footer.Children.Add(quit);
        var verText = MenuElements.Text(L("version_format", AppController.Version), Typography.Footnote, this.palette.Tertiary);
        verText.VerticalAlignment = VerticalAlignment.Center;
        footer.Children.Add(verText);
        form.Add(footer);
    }

    private void UsageSpend(FormBuilder form)
    {
        var store = this.controller.Store;
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 18) };
        if (this.S.TokenCostUsageEnabled)
        {
            var refreshBtn = FormBuilder.BuildPillButton(
                this.palette,
                store.IsRefreshingCost ? $"{L("Refreshing")}…" : L("Refresh"),
                "\uE72C",
                () => _ = store.RefreshCostAsync(force: true),
                enabled: !store.IsRefreshingCost);
            DockPanel.SetDock(refreshBtn, Dock.Right);
            header.Children.Add(refreshBtn);
        }
        header.Children.Add(MenuElements.Text(L("tab_usage_spend"), 24, this.palette.Primary, FontWeights.SemiBold));
        form.Add(header);

        var section = form.Section(L("section_cost_summary"), L("cost_data_explanation"));
        section.Toggle(L("cost_summary_title"), L("show_cost_summary_subtitle"), this.S.TokenCostUsageEnabled, on =>
        {
            this.S.TokenCostUsageEnabled = on;
            this.Save();
            if (on)
            {
                _ = store.RefreshCostAsync(force: true);
            }
            this.ShowPane();
        });
        if (!this.S.TokenCostUsageEnabled)
        {
            return;
        }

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

    /// Per-provider spend dashboard: brand header, Bento KPI tiles, daily token activity grid, and model/key mix.
    private void SpendDashboard(FormBuilder form, ProviderCatalogEntry entry, CostPayload cost)
    {
        var currency = cost.CurrencyCode ?? "USD";
        var windowLabel = cost.HistoryLabel != null ? L(cost.HistoryLabel) : L("Last %d days", cost.HistoryDays ?? 30);
        var brandColor = CardModelBuilder.BrandColor(entry);

        var groupHeader = new DockPanel();
        if (cost.UpdatedAt is { } updatedAt)
        {
            var updText = MenuElements.Text(UsageFormatter.UpdatedString(updatedAt, DateTimeOffset.Now), Typography.Caption, this.palette.Tertiary);
            updText.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(updText, Dock.Right);
            groupHeader.Children.Add(updText);
        }
        var headerLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        headerLeft.Children.Add(new Image
        {
            Source = ProviderIcons.Template(entry.IconResourceName, brandColor),
            Width = 15,
            Height = 15,
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
        });
        headerLeft.Children.Add(MenuElements.Text(entry.DisplayName, Typography.Body, this.palette.Primary, FontWeights.SemiBold));
        groupHeader.Children.Add(headerLeft);

        var section = form.SectionWithHeader(groupHeader);

        var tileBg = this.palette.IsDark
            ? Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0x07, 0x00, 0x00, 0x00);
        var kpis = new UniformGrid { Columns = 3 };
        FrameworkElement KpiTile(string title, string value, string? detail, int index)
        {
            var panel = new StackPanel();
            panel.Children.Add(MenuElements.Text(title, Typography.Caption, this.palette.Secondary));
            var valText = MenuElements.Text(value, 18, this.palette.Primary, FontWeights.SemiBold);
            valText.Margin = new Thickness(0, 3, 0, 0);
            panel.Children.Add(valText);
            if (detail != null)
            {
                var detText = MenuElements.Text(detail, Typography.Caption, this.palette.Tertiary);
                detText.Margin = new Thickness(0, 2, 0, 0);
                panel.Children.Add(detText);
            }
            return new Border
            {
                CornerRadius = new CornerRadius(8),
                Background = Palette.Brush(tileBg),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(index == 0 ? 0 : 4, 0, index == 2 ? 0 : 4, 0),
                Child = panel,
            };
        }
        kpis.Children.Add(KpiTile(L("Today"),
            cost.SessionCostUSD.HasValue ? UsageFormatter.CurrencyString(cost.SessionCostUSD.Value, currency) : "—",
            cost.SessionTokens.HasValue ? L("%@ tokens", UsageFormatter.TokenCountString(cost.SessionTokens.Value)) : null, 0));
        kpis.Children.Add(KpiTile(windowLabel,
            cost.Last30DaysCostUSD.HasValue ? UsageFormatter.CurrencyString(cost.Last30DaysCostUSD.Value, currency) : "—",
            cost.Last30DaysTokens.HasValue ? L("%@ tokens", UsageFormatter.TokenCountString(cost.Last30DaysTokens.Value)) : null, 1));
        var activeDays = cost.Daily.Count(day => (day.TotalTokens ?? 0) > 0 || (day.TotalCost ?? 0) > 0);
        var average = activeDays > 0 && cost.Last30DaysCostUSD.HasValue ? cost.Last30DaysCostUSD.Value / activeDays : (double?)null;
        kpis.Children.Add(KpiTile(L("Avg / active day"),
            average.HasValue ? UsageFormatter.CurrencyString(average.Value, currency) : "—",
            L("%d active days", activeDays), 2));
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

    private void ResetWatch(FormBuilder form)
    {
        var store = this.controller.Store;
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 18) };
        var checkBtn = FormBuilder.BuildPillButton(
            this.palette,
            store.IsRefreshingResetNews ? $"{L("Refreshing")}…" : L("windows_reset_watch_check_now"),
            "\uE72C",
            () => _ = store.RefreshResetNewsAsync(),
            enabled: !store.IsRefreshingResetNews && this.S.ResetWatchEnabled);
        DockPanel.SetDock(checkBtn, Dock.Right);
        header.Children.Add(checkBtn);

        var titleStack = new StackPanel();
        titleStack.Children.Add(MenuElements.Text(L("windows_tab_reset_watch"), 24, this.palette.Primary, FontWeights.SemiBold));
        var sub = MenuElements.Text(L("windows_reset_watch_subtitle"), Typography.Footnote, this.palette.Secondary, wrapping: TextWrapping.Wrap);
        sub.Margin = new Thickness(0, 3, 0, 0);
        titleStack.Children.Add(sub);
        header.Children.Add(titleStack);
        form.Add(header);

        var controls = form.Section();
        controls.Toggle(L("windows_reset_watch_enable"), L("windows_reset_watch_enable_sub"), this.S.ResetWatchEnabled, on =>
        {
            this.S.ResetWatchEnabled = on;
            this.Save();
            this.controller.ApplyResetWatchSchedule();
            this.ShowPane();
        });
        controls.Toggle(L("windows_reset_watch_notify"), L("windows_reset_watch_notify_sub"), this.S.ResetWatchNotifyEnabled, on =>
        {
            this.S.ResetWatchNotifyEnabled = on;
            this.Save();
        }, enabled: this.S.ResetWatchEnabled);
        controls.Picker(L("windows_reset_watch_interval"), null, new[]
        {
            (0, L("windows_reset_watch_interval_manual")),
            (5, L("windows_reset_watch_interval_5m")),
            (15, L("windows_reset_watch_interval_15m")),
            (30, L("windows_reset_watch_interval_30m")),
            (60, L("windows_reset_watch_interval_60m")),
        }, this.S.ResetWatchIntervalMinutes, value =>
        {
            this.S.ResetWatchIntervalMinutes = value;
            this.Save();
            this.controller.ApplyResetWatchSchedule();
            this.ShowPane();
        }, enabled: this.S.ResetWatchEnabled);

        if (!this.S.ResetWatchEnabled)
        {
            return;
        }

        var supportedEnabled = store.EnabledProviders()
            .Where(e => CodexBar.Windows.Native.AiHotResetClient.IsSupported(e.Provider))
            .ToList();

        if (supportedEnabled.Count == 0)
        {
            form.Section().Text(L("windows_reset_watch_empty"), this.palette.Secondary);
            return;
        }

        foreach (var entry in supportedEnabled)
        {
            var feed = store.ResetFeed(entry.Provider);
            var brandColor = CardModelBuilder.BrandColor(entry);
            var pageUrl = CodexBar.Windows.Native.AiHotResetClient.PageUrlFor(entry.Provider);

            var groupHeader = new DockPanel();
            if (!string.IsNullOrEmpty(pageUrl))
            {
                var openBtn = FormBuilder.BuildPillButton(
                    this.palette,
                    L("windows_reset_watch_open_site"),
                    "\uE8A7",
                    () => AppController.OpenUrl(pageUrl),
                    ghost: true);
                DockPanel.SetDock(openBtn, Dock.Right);
                groupHeader.Children.Add(openBtn);
            }
            var hLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            hLeft.Children.Add(new Image
            {
                Source = ProviderIcons.Template(entry.IconResourceName, brandColor),
                Width = 15,
                Height = 15,
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
            });
            hLeft.Children.Add(MenuElements.Text(entry.DisplayName, Typography.Body, this.palette.Primary, FontWeights.SemiBold));
            if (feed?.CheckedAt is { } checkedAt)
            {
                var upd = MenuElements.Text(UsageFormatter.UpdatedString(checkedAt, DateTimeOffset.Now), Typography.Caption, this.palette.Tertiary);
                upd.Margin = new Thickness(8, 1, 0, 0);
                upd.VerticalAlignment = VerticalAlignment.Center;
                hLeft.Children.Add(upd);
            }
            groupHeader.Children.Add(hLeft);

            var section = form.SectionWithHeader(groupHeader);
            if (feed == null)
            {
                section.Text(store.IsRefreshingResetNews ? $"{L("Refreshing")}…" : L("windows_reset_watch_no_events"), this.palette.Tertiary);
                continue;
            }
            if (!string.IsNullOrEmpty(feed.Error) && feed.Events.Count == 0)
            {
                section.Text(UsageStore.FriendlyError(feed.Error), this.palette.Error);
                continue;
            }
            if (feed.Events.Count == 0)
            {
                section.Text(L("windows_reset_watch_no_events"), this.palette.Tertiary);
                continue;
            }

            foreach (var ev in feed.Events.Take(5))
            {
                section.Custom(this.BuildResetEventRow(ev));
            }
        }
    }

    private FrameworkElement BuildResetEventRow(CodexBar.Windows.Native.AiHotResetClient.ResetEvent ev)
    {
        var (phaseText, phaseColor) = ev.Phase switch
        {
            "in_progress" => (L("windows_reset_watch_phase_progress"), Color.FromRgb(0xF5, 0x9E, 0x0B)),
            "confirmed" => (L("windows_reset_watch_phase_confirmed"), Color.FromRgb(0x22, 0xC5, 0x5E)),
            _ => (L("windows_reset_watch_phase_announced"), Color.FromRgb(0x3B, 0x82, 0xF6)),
        };

        var stack = new StackPanel();
        var top = new DockPanel();
        var timeRef = ev.UpdatedAt ?? ev.CreatedAt;
        if (timeRef.HasValue)
        {
            var ts = MenuElements.Text(timeRef.Value.ToLocalTime().ToString("M.d HH:mm"), Typography.Caption, this.palette.Tertiary);
            ts.VerticalAlignment = VerticalAlignment.Center;
            ts.Margin = new Thickness(10, 0, 0, 0);
            DockPanel.SetDock(ts, Dock.Right);
            top.Children.Add(ts);
        }

        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var badge = new Border
        {
            CornerRadius = new CornerRadius(4),
            Background = Palette.Brush(Color.FromArgb(ev.Expired ? (byte)0x14 : (byte)0x24, phaseColor.R, phaseColor.G, phaseColor.B)),
            Padding = new Thickness(6, 1, 6, 1),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = MenuElements.Text(phaseText, Typography.Caption - 1, ev.Expired ? this.palette.Secondary : phaseColor, FontWeights.Medium),
        };
        left.Children.Add(badge);
        var title = MenuElements.Text(ev.Title, Typography.Body, ev.Expired ? this.palette.Secondary : this.palette.Primary, FontWeights.SemiBold);
        title.VerticalAlignment = VerticalAlignment.Center;
        left.Children.Add(title);
        top.Children.Add(left);
        stack.Children.Add(top);

        if (!string.IsNullOrWhiteSpace(ev.EstimateLabel))
        {
            var est = MenuElements.Text(ev.EstimateLabel!, Typography.Footnote, this.palette.AccentText);
            est.Margin = new Thickness(0, 4, 0, 0);
            stack.Children.Add(est);
        }

        if (!string.IsNullOrWhiteSpace(ev.PostText))
        {
            var prefix = !string.IsNullOrWhiteSpace(ev.PostAuthor) ? $"@{ev.PostAuthor}: " : "";
            var body = MenuElements.Text(prefix + ev.PostText!.Trim(), Typography.Footnote, this.palette.Secondary, wrapping: TextWrapping.Wrap, maxLines: 2);
            body.Margin = new Thickness(0, 3, 0, 0);
            stack.Children.Add(body);
        }

        var clickHost = new Border
        {
            Background = Brushes.Transparent,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(4, 2, 4, 2),
            Margin = new Thickness(-4, -2, -4, -2),
            Cursor = Cursors.Hand,
            Child = stack,
            ToolTip = !string.IsNullOrWhiteSpace(ev.EstimateReason) ? ev.EstimateReason : ev.BestUrl,
        };
        clickHost.MouseEnter += (_, _) => clickHost.Background = Palette.Brush(this.palette.NavHoverBackground);
        clickHost.MouseLeave += (_, _) => clickHost.Background = Brushes.Transparent;
        clickHost.MouseLeftButtonUp += (_, args) =>
        {
            args.Handled = true;
            AppController.OpenUrl(ev.BestUrl);
        };
        return clickHost;
    }

    private void Notifications(FormBuilder form)
    {
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 18) };
        var testBtn = FormBuilder.BuildPillButton(
            this.palette,
            L("windows_test_notification_button"),
            "\uEA8F",
            () => this.controller.SendTestNotification(),
            enabled: this.S.QuotaWarningNotificationsEnabled);
        DockPanel.SetDock(testBtn, Dock.Right);
        header.Children.Add(testBtn);
        header.Children.Add(MenuElements.Text(L("tab_notifications"), 24, this.palette.Primary, FontWeights.SemiBold));
        form.Add(header);

        var master = form.Section();
        master.Toggle(L("threshold_warnings_title"), L("quota_warning_notifications_subtitle"), this.S.QuotaWarningNotificationsEnabled, on =>
        {
            this.S.QuotaWarningNotificationsEnabled = on;
            this.Save();
            this.ShowPane();
        });

        var presets = ThresholdPresets();
        var globalRules = form.Section(L("section_alerts"));
        globalRules.Picker(L("windows_alert_5h_title"), null, presets, string.Join(",", this.S.QuotaWarningThresholds), value =>
        {
            this.S.QuotaWarningThresholds = ParseThresholds(value);
            this.Save();
            this.ShowPane();
        }, enabled: this.S.QuotaWarningNotificationsEnabled);
        globalRules.Picker(L("windows_alert_weekly_title"), null, presets, string.Join(",", this.S.EffectiveGlobalWeeklyThresholds()), value =>
        {
            this.S.WeeklyQuotaWarningThresholds = ParseThresholds(value);
            this.Save();
            this.ShowPane();
        }, enabled: this.S.QuotaWarningNotificationsEnabled);

        // Global amount alert for balance-based API providers (prefix-embedded ¥ inputs, auto-save on Enter/blur).
        var globalAmountRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var gBalLabel = MenuElements.Text(L("windows_alert_low_balance"), Typography.Footnote, this.palette.Secondary);
        gBalLabel.VerticalAlignment = VerticalAlignment.Center;
        gBalLabel.Margin = new Thickness(0, 0, 6, 0);
        var gBalInput = FormBuilder.BuildPrefixedInput(
            this.palette,
            "¥",
            this.S.GlobalLowBalanceThreshold is > 0 ? this.S.GlobalLowBalanceThreshold.Value.ToString("0.##") : "",
            "0",
            76,
            val =>
            {
                this.S.GlobalLowBalanceThreshold = double.TryParse(val, out var b) && b > 0 ? b : null;
                this.Save();
                this.ShowPane();
            },
            enabled: this.S.QuotaWarningNotificationsEnabled);
        var gSpendLabel = MenuElements.Text(L("windows_alert_daily_spend"), Typography.Footnote, this.palette.Secondary);
        gSpendLabel.VerticalAlignment = VerticalAlignment.Center;
        gSpendLabel.Margin = new Thickness(12, 0, 6, 0);
        var gSpendInput = FormBuilder.BuildPrefixedInput(
            this.palette,
            "¥",
            this.S.GlobalDailySpendThreshold is > 0 ? this.S.GlobalDailySpendThreshold.Value.ToString("0.##") : "",
            "0",
            76,
            val =>
            {
                this.S.GlobalDailySpendThreshold = double.TryParse(val, out var s) && s > 0 ? s : null;
                this.Save();
                this.ShowPane();
            },
            enabled: this.S.QuotaWarningNotificationsEnabled);
        globalAmountRow.Children.Add(gBalLabel);
        globalAmountRow.Children.Add(gBalInput);
        globalAmountRow.Children.Add(gSpendLabel);
        globalAmountRow.Children.Add(gSpendInput);
        globalRules.Row(L("windows_alert_amount_global_title"), L("windows_alert_amount_global_subtitle"), globalAmountRow, enabled: this.S.QuotaWarningNotificationsEnabled);

        var enabledProviders = this.controller.Store.EnabledProviders();
        if (enabledProviders.Count > 0)
        {
            var perProvider = form.Section(L("windows_section_provider_alerts"), L("windows_provider_alert_footer"));
            foreach (var entry in enabledProviders)
            {
                this.AddProviderAlertRow(perProvider, entry, entry.DisplayName, showIcon: true);
            }
        }
    }

    private void AddProviderAlertRow(Section section, ProviderCatalogEntry entry, string rowTitle, bool showIcon = false)
    {
        var ov = this.S.GetProviderQuotaWarning(entry.Provider);
        FrameworkElement? leadingIcon = showIcon
            ? new Image
            {
                Source = ProviderIcons.Template(entry.IconResourceName, CardModelBuilder.BrandColor(entry)),
                Width = 16,
                Height = 16,
            }
            : null;

        var modeOptions = new[]
        {
            ("global", L("windows_alert_mode_global")),
            ("custom", L("windows_alert_mode_custom")),
            ("off", L("windows_alert_mode_off")),
        };
        var modeSeg = FormBuilder.BuildSegmented(
            this.palette,
            modeOptions,
            ov.Mode,
            newMode =>
            {
                this.S.SetProviderQuotaWarning(entry.Provider, newMode);
                this.Save();
                this.ShowPane();
            },
            enabled: this.S.QuotaWarningNotificationsEnabled);

        if (entry.BalanceOnly)
        {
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

            if (ov.Mode != "custom")
            {
                section.Row(rowTitle, balSub, modeSeg, enabled: this.S.QuotaWarningNotificationsEnabled, leadingIcon: leadingIcon);
                return;
            }

            var stack = new StackPanel { IsEnabled = this.S.QuotaWarningNotificationsEnabled, Opacity = this.S.QuotaWarningNotificationsEnabled ? 1.0 : 0.45 };
            var top = new DockPanel();
            DockPanel.SetDock(modeSeg, Dock.Right);
            top.Children.Add(modeSeg);
            var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            if (leadingIcon != null)
            {
                leadingIcon.Margin = new Thickness(0, 0, 12, 0);
                left.Children.Add(leadingIcon);
            }
            var titleStack = new StackPanel();
            titleStack.Children.Add(MenuElements.Text(rowTitle, Typography.Body, this.palette.Primary));
            titleStack.Children.Add(MenuElements.Text(balSub, Typography.Footnote, this.palette.Secondary));
            left.Children.Add(titleStack);
            top.Children.Add(left);
            stack.Children.Add(top);

            var customRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(showIcon ? 28 : 0, 10, 0, 0) };
            var balLbl = MenuElements.Text(L("windows_alert_low_balance"), Typography.Footnote, this.palette.Secondary);
            balLbl.VerticalAlignment = VerticalAlignment.Center;
            balLbl.Margin = new Thickness(0, 0, 6, 0);
            var balInput = FormBuilder.BuildPrefixedInput(
                this.palette, "¥",
                ov.LowBalanceThreshold is > 0 ? ov.LowBalanceThreshold.Value.ToString("0.##") : "",
                "0", 80,
                val =>
                {
                    double? lowBal = double.TryParse(val, out var b) && b > 0 ? b : null;
                    this.S.SetProviderQuotaWarning(entry.Provider, "custom", lowBalanceThreshold: lowBal, dailySpendThreshold: ov.DailySpendThreshold, updateAmounts: true);
                    this.Save();
                    this.ShowPane();
                },
                enabled: this.S.QuotaWarningNotificationsEnabled);
            var spendLbl = MenuElements.Text(L("windows_alert_daily_spend"), Typography.Footnote, this.palette.Secondary);
            spendLbl.VerticalAlignment = VerticalAlignment.Center;
            spendLbl.Margin = new Thickness(14, 0, 6, 0);
            var spendInput = FormBuilder.BuildPrefixedInput(
                this.palette, "¥",
                ov.DailySpendThreshold is > 0 ? ov.DailySpendThreshold.Value.ToString("0.##") : "",
                "0", 80,
                val =>
                {
                    double? maxSpend = double.TryParse(val, out var s) && s > 0 ? s : null;
                    this.S.SetProviderQuotaWarning(entry.Provider, "custom", lowBalanceThreshold: ov.LowBalanceThreshold, dailySpendThreshold: maxSpend, updateAmounts: true);
                    this.Save();
                    this.ShowPane();
                },
                enabled: this.S.QuotaWarningNotificationsEnabled);
            customRow.Children.Add(balLbl);
            customRow.Children.Add(balInput);
            customRow.Children.Add(spendLbl);
            customRow.Children.Add(spendInput);
            stack.Children.Add(customRow);
            section.Custom(stack);
            return;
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

        if (ov.Mode != "custom")
        {
            section.Row(rowTitle, subtitle, modeSeg, enabled: this.S.QuotaWarningNotificationsEnabled, leadingIcon: leadingIcon);
            return;
        }

        var qStack = new StackPanel { IsEnabled = this.S.QuotaWarningNotificationsEnabled, Opacity = this.S.QuotaWarningNotificationsEnabled ? 1.0 : 0.45 };
        var qTop = new DockPanel();
        DockPanel.SetDock(modeSeg, Dock.Right);
        qTop.Children.Add(modeSeg);
        var qLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (leadingIcon != null)
        {
            leadingIcon.Margin = new Thickness(0, 0, 12, 0);
            qLeft.Children.Add(leadingIcon);
        }
        var qTitles = new StackPanel();
        qTitles.Children.Add(MenuElements.Text(rowTitle, Typography.Body, this.palette.Primary));
        qTitles.Children.Add(MenuElements.Text(subtitle, Typography.Footnote, this.palette.Secondary));
        qLeft.Children.Add(qTitles);
        qTop.Children.Add(qLeft);
        qStack.Children.Add(qTop);

        var presets = ThresholdPresets();
        var qCustomRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(showIcon ? 28 : 0, 10, 0, 0) };
        var lbl5h = MenuElements.Text(L("windows_alert_5h_short"), Typography.Footnote, this.palette.Secondary);
        lbl5h.VerticalAlignment = VerticalAlignment.Center;
        lbl5h.Margin = new Thickness(0, 0, 6, 0);
        var drop5h = FormBuilder.BuildDropdown(
            this.palette,
            presets,
            string.Join(",", ov.Thresholds),
            val =>
            {
                this.S.SetProviderQuotaWarning(entry.Provider, "custom", thresholds: ParseThresholds(val));
                this.Save();
                this.ShowPane();
            },
            enabled: this.S.QuotaWarningNotificationsEnabled,
            minWidth: 112);

        var lblWk = MenuElements.Text(L("windows_alert_weekly_short"), Typography.Footnote, this.palette.Secondary);
        lblWk.VerticalAlignment = VerticalAlignment.Center;
        lblWk.Margin = new Thickness(14, 0, 6, 0);
        var wkList = ov.WeeklyThresholds ?? ov.Thresholds;
        var dropWk = FormBuilder.BuildDropdown(
            this.palette,
            presets,
            string.Join(",", wkList),
            val =>
            {
                this.S.SetProviderQuotaWarning(entry.Provider, "custom", weeklyThresholds: ParseThresholds(val));
                this.Save();
                this.ShowPane();
            },
            enabled: this.S.QuotaWarningNotificationsEnabled,
            minWidth: 112);

        qCustomRow.Children.Add(lbl5h);
        qCustomRow.Children.Add(drop5h);
        qCustomRow.Children.Add(lblWk);
        qCustomRow.Children.Add(dropWk);
        qStack.Children.Add(qCustomRow);
        section.Custom(qStack);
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
            TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Palette.Brush(this.palette.Primary),
            FontFamily = Typography.Family,
            FontSize = Typography.Footnote,
            FontWeight = FontWeights.Medium,
        };
        var opacityBadge = new Border
        {
            Width = 42,
            Height = 24,
            CornerRadius = new CornerRadius(5),
            Background = Palette.Brush(this.palette.Fill),
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = opacityLabel,
        };
        var opacitySlider = new Slider
        {
            Minimum = 10,
            Maximum = 95,
            TickFrequency = 5,
            IsSnapToTickEnabled = false,
            Value = Math.Clamp(this.S.PanelOpacityPercent, 10, 95),
            Width = 156,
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
        opacityRow.Children.Add(opacityBadge);
        opacityRow.Children.Add(opacitySlider);
        tray.Row(L("windows_panel_opacity_title"), L("windows_panel_opacity_subtitle"), opacityRow);

        var usage = form.Section(L("section_usage"));
        usage.Segmented(L("usage_bars_fill_title"), null, new[]
        {
            (false, L("usage_bars_fill_remaining")),
            (true, L("usage_bars_fill_used")),
        }, this.S.UsageBarsShowUsed, value =>
        {
            this.S.UsageBarsShowUsed = value;
            this.Save();
            this.ShowPane();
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
        usage.Segmented(L("reset_times_title"), null, new[]
        {
            (false, L("reset_times_countdown")),
            (true, L("reset_times_clock")),
        }, this.S.ResetTimesShowAbsolute, value =>
        {
            this.S.ResetTimesShowAbsolute = value;
            this.Save();
            this.ShowPane();
        });

        var content = form.Section(L("section_content"));
        content.Segmented(L("switcher_rows_title"), L("Show provider icons in the switcher (otherwise show a weekly progress line)."), new[]
        {
            (true, L("switcher_rows_icons")),
            (false, L("switcher_rows_progress")),
        }, this.S.SwitcherShowsIcons, value =>
        {
            this.S.SwitcherShowsIcons = value;
            this.Save();
            this.ShowPane();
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

    /// Compact provider detail pane: brand Hero card → Bento usage grid → accounts → alerts → accent.
    private void ProviderPane(FormBuilder form, ProviderCatalogEntry entry)
    {
        var store = this.controller.Store;
        var payload = store.Payload(entry.Provider);
        var model = this.controller.BuildCard(entry, this.palette);

        var head = form.Section();
        head.Custom(this.ProviderHeroHeader(entry, payload, model));
        if (payload?.Status is { } status && status.Indicator is not ("unknown" or "none"))
        {
            head.Info(L("Status"), !string.IsNullOrWhiteSpace(status.Description) ? status.Description!.Trim() : StatusLabel(status.Indicator));
        }

        this.AccountsSection(form, entry);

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
            var cookieBox = new PasswordBox { MinWidth = 220, Height = 28, VerticalContentAlignment = VerticalAlignment.Center };
            var cookieRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var saveCookie = FormBuilder.BuildPillButton(this.palette, L("windows_api_key_save"), null, async () =>
            {
                var header = cookieBox.Password.Trim();
                if (header.Length == 0)
                {
                    return;
                }
                var error = await store.SetCookieHeaderAsync(entry, header);
                cookieBox.Clear();
                if (error != null)
                {
                    MessageBox.Show(this, error, entry.DisplayName, MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                this.RebuildSidebar();
                this.ShowPane();
                _ = store.RefreshAsync();
            }, accent: true);
            saveCookie.Margin = new Thickness(8, 0, 0, 0);
            cookieRow.Children.Add(cookieBox);
            cookieRow.Children.Add(saveCookie);
            cookieSection.Row(L("windows_cookie_header_title"), entry.ManualCookieConfigured ? L("windows_api_key_configured") : null, cookieRow);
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

            var groupRight = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            if (entry.Provider == "antigravity" && store.IsAntigravityLoginRunning && !string.IsNullOrEmpty(store.PendingAntigravityLoginUrl))
            {
                var copyBtn = this.BuildCopyLinkButton(store.PendingAntigravityLoginUrl!);
                copyBtn.Margin = new Thickness(0, 0, 6, 0);
                groupRight.Children.Add(copyBtn);
            }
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
            groupRight.Children.Add(addAction);
            DockPanel.SetDock(groupRight, Dock.Right);
            groupHeader.Children.Add(groupRight);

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
            var actions = new WrapPanel { Orientation = Orientation.Horizontal };
            var loginBtn = this.PillActionButton(L("windows_account_codex_browser_login"), "\uE774", () => this.controller.RunLogin(entry, codexDeviceAuth: false), accent: true);
            loginBtn.Margin = new Thickness(0, 0, 6, 4);
            var deviceBtn = this.PillActionButton(L("windows_account_codex_device_short"), "\uE8C9", () => this.controller.RunLogin(entry, codexDeviceAuth: true));
            deviceBtn.Margin = new Thickness(0, 0, 6, 4);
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
            importBtn.Margin = new Thickness(0, 0, 0, 4);
            actions.Children.Add(loginBtn);
            actions.Children.Add(deviceBtn);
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
            var isDiskCodex = entry.Provider == "codex"
                && string.Equals(store.DiskCodexAccountId(), targetId, StringComparison.OrdinalIgnoreCase);
            if (entry.Provider == "codex")
            {
                if (!isDiskCodex && acc.CodexAuth != null)
                {
                    var cliSwitchBtn = this.BuildCodexSwitchConfirmButton(entry, acc, targetId);
                    cliSwitchBtn.Margin = new Thickness(0, 0, 4, 0);
                    controls.Children.Add(cliSwitchBtn);
                }
            }
            else if (!isActive)
            {
                var switchBtn = this.PillActionButton(L("windows_account_switch"), null, () =>
                {
                    store.SelectAccount(entry.Provider, targetId);
                    this.ShowPane();
                }, accent: false, ghost: true);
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

            var delBtn = this.BuildAccountDeleteConfirmButton(entry, acc, targetId);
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
        var showCurrentBadge = entry.Provider == "codex"
            ? string.Equals(store.DiskCodexAccountId(), acc.Id, StringComparison.OrdinalIgnoreCase)
            : isActive;
        if (showCurrentBadge)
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
        if (!string.IsNullOrWhiteSpace(cardModel?.CreditsText))
        {
            metaParts.Add(cardModel!.CreditsText!);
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

    private FrameworkElement BuildAccountDeleteConfirmButton(
        ProviderCatalogEntry entry,
        CodexBar.Windows.Native.AccountStore.ProviderAccount acc,
        string targetId)
    {
        var store = this.controller.Store;
        var baseColor = this.palette.Secondary;
        var hoverColor = Color.FromRgb(0xE0, 0x3E, 0x3E);
        var hoverBg = Color.FromArgb(0x1E, 0xE0, 0x3E, 0x3E);

        var icon = new TextBlock
        {
            Text = "\uE74D",
            FontFamily = Typography.Symbols,
            FontSize = 13,
            Foreground = Palette.Brush(baseColor),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var trigger = new Border
        {
            Width = 28,
            Height = 28,
            CornerRadius = new CornerRadius(6),
            Background = Brushes.Transparent,
            Child = icon,
            ToolTip = L("windows_account_delete"),
            Cursor = Cursors.Hand,
        };

        var glassBg = WindowEffects.SupportsSystemBackdrop
            ? Color.FromArgb(this.palette.IsDark ? (byte)0x18 : (byte)0x28, this.palette.IsDark ? (byte)0x1E : (byte)0xFF, this.palette.IsDark ? (byte)0x1E : (byte)0xFF, this.palette.IsDark ? (byte)0x22 : (byte)0xFF)
            : Color.FromArgb(0xE6, this.palette.IsDark ? (byte)0x24 : (byte)0xFA, this.palette.IsDark ? (byte)0x24 : (byte)0xFA, this.palette.IsDark ? (byte)0x28 : (byte)0xFC);

        var confirmPopup = new Popup
        {
            PlacementTarget = trigger,
            Placement = PlacementMode.Custom,
            StaysOpen = false,
            AllowsTransparency = true,
            PopupAnimation = PopupAnimation.Fade,
            CustomPopupPlacementCallback = (popupSize, targetSize, _) => new[]
            {
                new CustomPopupPlacement(new Point(targetSize.Width - popupSize.Width, targetSize.Height + 6), PopupPrimaryAxis.Horizontal),
            },
        };

        var popStack = new StackPanel { Width = 160 };
        popStack.Children.Add(MenuElements.Text(
            L("windows_account_delete_confirm_title", acc.ShortLabel),
            Typography.Caption,
            this.palette.Primary,
            FontWeights.Normal,
            wrapping: TextWrapping.Wrap));
        var hint = MenuElements.Text(
            L("windows_account_delete_confirm_detail"),
            Typography.Caption - 1,
            this.palette.Secondary,
            wrapping: TextWrapping.Wrap);
        hint.Margin = new Thickness(0, 3, 0, 0);
        popStack.Children.Add(hint);

        var btnGrid = new UniformGrid
        {
            Rows = 1,
            Columns = 2,
            Margin = new Thickness(0, 10, 0, 0),
        };
        var cancelBg = this.palette.IsDark
            ? Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF);
        var cancelText = MenuElements.Text(L("windows_account_cancel"), Typography.Caption - 1, this.palette.Secondary);
        cancelText.HorizontalAlignment = HorizontalAlignment.Center;
        cancelText.VerticalAlignment = VerticalAlignment.Center;
        var cancelBtn = new Border
        {
            Height = 26,
            CornerRadius = new CornerRadius(6),
            Background = Palette.Brush(cancelBg),
            BorderBrush = Palette.Brush(this.palette.CardBorder),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            Margin = new Thickness(0, 0, 3, 0),
            Child = cancelText,
        };
        cancelBtn.MouseEnter += (_, _) => cancelBtn.Background = Palette.Brush(this.palette.NavHoverBackground);
        cancelBtn.MouseLeave += (_, _) => cancelBtn.Background = Palette.Brush(cancelBg);
        cancelBtn.MouseLeftButtonUp += (_, args) =>
        {
            args.Handled = true;
            confirmPopup.IsOpen = false;
        };

        var delText = MenuElements.Text(L("windows_account_delete"), Typography.Caption - 1, Colors.White, FontWeights.Medium);
        delText.HorizontalAlignment = HorizontalAlignment.Center;
        delText.VerticalAlignment = VerticalAlignment.Center;
        var delBg = Color.FromRgb(0xDC, 0x35, 0x45);
        var delHoverBg = Color.FromRgb(0xC8, 0x23, 0x33);
        var delConfirmBtn = new Border
        {
            Height = 26,
            CornerRadius = new CornerRadius(6),
            Background = Palette.Brush(delBg),
            Cursor = Cursors.Hand,
            Margin = new Thickness(3, 0, 0, 0),
            Child = delText,
        };
        delConfirmBtn.MouseEnter += (_, _) => delConfirmBtn.Background = Palette.Brush(delHoverBg);
        delConfirmBtn.MouseLeave += (_, _) => delConfirmBtn.Background = Palette.Brush(delBg);
        delConfirmBtn.MouseLeftButtonUp += (_, args) =>
        {
            args.Handled = true;
            confirmPopup.IsOpen = false;
            if (this.editingAccountId == targetId)
            {
                this.editingAccountId = null;
            }
            store.RemoveAccount(entry.Provider, targetId);
            this.ShowPane();
        };
        btnGrid.Children.Add(cancelBtn);
        btnGrid.Children.Add(delConfirmBtn);
        popStack.Children.Add(btnGrid);

        confirmPopup.Child = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = Palette.Brush(glassBg),
            BorderBrush = Palette.Brush(this.palette.CardBorder),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 9, 10, 9),
            Child = popStack,
        };
        confirmPopup.Opened += (_, _) => WindowEffects.ApplyAcrylicToPopup(confirmPopup, this.palette.IsDark);

        var pressedWhileClosed = false;
        trigger.MouseEnter += (_, _) =>
        {
            trigger.Background = Palette.Brush(hoverBg);
            icon.Foreground = Palette.Brush(hoverColor);
        };
        trigger.MouseLeave += (_, _) =>
        {
            pressedWhileClosed = false;
            if (!confirmPopup.IsOpen)
            {
                trigger.Background = Brushes.Transparent;
                icon.Foreground = Palette.Brush(baseColor);
            }
        };
        confirmPopup.Closed += (_, _) =>
        {
            trigger.Background = Brushes.Transparent;
            icon.Foreground = Palette.Brush(baseColor);
        };
        trigger.PreviewMouseLeftButtonDown += (_, args) =>
        {
            if (!confirmPopup.IsOpen)
            {
                pressedWhileClosed = true;
                args.Handled = true;
            }
            else
            {
                pressedWhileClosed = false;
                confirmPopup.IsOpen = false;
                args.Handled = true;
            }
        };
        trigger.PreviewMouseLeftButtonUp += (_, args) =>
        {
            if (pressedWhileClosed)
            {
                pressedWhileClosed = false;
                args.Handled = true;
                confirmPopup.IsOpen = true;
            }
        };

        return trigger;
    }

    private FrameworkElement BuildCodexSwitchConfirmButton(
        ProviderCatalogEntry entry,
        CodexBar.Windows.Native.AccountStore.ProviderAccount acc,
        string targetId)
    {
        var store = this.controller.Store;
        var bgNormal = this.palette.IsDark
            ? Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0x0B, 0x00, 0x00, 0x00);
        var bgHover = this.palette.NavHoverBackground;

        var label = MenuElements.Text(L("windows_account_cli_switch"), Typography.Caption, this.palette.Secondary);
        label.VerticalAlignment = VerticalAlignment.Center;
        var trigger = new Border
        {
            Height = 26,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 0, 10, 0),
            Background = Palette.Brush(bgNormal),
            Child = label,
            Cursor = Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var glassBg = WindowEffects.SupportsSystemBackdrop
            ? Color.FromArgb(this.palette.IsDark ? (byte)0x18 : (byte)0x28, this.palette.IsDark ? (byte)0x1E : (byte)0xFF, this.palette.IsDark ? (byte)0x1E : (byte)0xFF, this.palette.IsDark ? (byte)0x22 : (byte)0xFF)
            : Color.FromArgb(0xE6, this.palette.IsDark ? (byte)0x24 : (byte)0xFA, this.palette.IsDark ? (byte)0x24 : (byte)0xFA, this.palette.IsDark ? (byte)0x28 : (byte)0xFC);

        var confirmPopup = new Popup
        {
            PlacementTarget = trigger,
            Placement = PlacementMode.Custom,
            StaysOpen = false,
            AllowsTransparency = true,
            PopupAnimation = PopupAnimation.Fade,
            CustomPopupPlacementCallback = (popupSize, targetSize, _) => new[]
            {
                new CustomPopupPlacement(new Point(targetSize.Width - popupSize.Width, targetSize.Height + 6), PopupPrimaryAxis.Horizontal),
            },
        };

        var popStack = new StackPanel { Width = 152 };
        popStack.Children.Add(MenuElements.Text(
            L("windows_account_cli_confirm_title", acc.ShortLabel),
            Typography.Caption,
            this.palette.Primary,
            FontWeights.Normal,
            wrapping: TextWrapping.Wrap));
        var hint = MenuElements.Text(
            L("windows_account_cli_confirm_restart"),
            Typography.Caption - 1,
            this.palette.Secondary,
            wrapping: TextWrapping.Wrap);
        hint.Margin = new Thickness(0, 3, 0, 0);
        popStack.Children.Add(hint);

        var btnGrid = new UniformGrid
        {
            Rows = 1,
            Columns = 2,
            Margin = new Thickness(0, 10, 0, 0),
        };
        var cancelBg = this.palette.IsDark
            ? Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF);
        var cancelText = MenuElements.Text(L("windows_account_cancel"), Typography.Caption - 1, this.palette.Secondary);
        cancelText.HorizontalAlignment = HorizontalAlignment.Center;
        cancelText.VerticalAlignment = VerticalAlignment.Center;
        var cancelBtn = new Border
        {
            Height = 26,
            CornerRadius = new CornerRadius(6),
            Background = Palette.Brush(cancelBg),
            BorderBrush = Palette.Brush(this.palette.CardBorder),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            Margin = new Thickness(0, 0, 3, 0),
            Child = cancelText,
        };
        cancelBtn.MouseEnter += (_, _) => cancelBtn.Background = Palette.Brush(this.palette.NavHoverBackground);
        cancelBtn.MouseLeave += (_, _) => cancelBtn.Background = Palette.Brush(cancelBg);
        cancelBtn.MouseLeftButtonUp += (_, args) =>
        {
            args.Handled = true;
            confirmPopup.IsOpen = false;
        };

        var okText = MenuElements.Text(L("windows_account_cli_confirm_ok"), Typography.Caption - 1, Colors.White, FontWeights.Medium);
        okText.HorizontalAlignment = HorizontalAlignment.Center;
        okText.VerticalAlignment = VerticalAlignment.Center;
        var okBg = CardModelBuilder.BrandColor(entry);
        var okHoverBg = Color.FromArgb(0xDC, okBg.R, okBg.G, okBg.B);
        var okBtn = new Border
        {
            Height = 26,
            CornerRadius = new CornerRadius(6),
            Background = Palette.Brush(okBg),
            Cursor = Cursors.Hand,
            Margin = new Thickness(3, 0, 0, 0),
            Child = okText,
        };
        okBtn.MouseEnter += (_, _) => okBtn.Background = Palette.Brush(okHoverBg);
        okBtn.MouseLeave += (_, _) => okBtn.Background = Palette.Brush(okBg);
        okBtn.MouseLeftButtonUp += (_, args) =>
        {
            args.Handled = true;
            confirmPopup.IsOpen = false;
            if (store.SwitchCodexCliLogin(targetId, out var err, restartDesktopApp: true))
            {
                this.ShowPane();
            }
            else if (!string.IsNullOrEmpty(err))
            {
                MessageBox.Show(this, L("windows_account_cli_switch_failed", err), entry.DisplayName, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
        btnGrid.Children.Add(cancelBtn);
        btnGrid.Children.Add(okBtn);
        popStack.Children.Add(btnGrid);

        confirmPopup.Child = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = Palette.Brush(glassBg),
            BorderBrush = Palette.Brush(this.palette.CardBorder),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 9, 10, 9),
            Child = popStack,
        };
        confirmPopup.Opened += (_, _) => WindowEffects.ApplyAcrylicToPopup(confirmPopup, this.palette.IsDark);

        var pressedWhileClosed = false;
        trigger.MouseEnter += (_, _) =>
        {
            trigger.Background = Palette.Brush(bgHover);
            label.Foreground = Palette.Brush(this.palette.Primary);
        };
        trigger.MouseLeave += (_, _) =>
        {
            pressedWhileClosed = false;
            trigger.Background = Palette.Brush(bgNormal);
            label.Foreground = Palette.Brush(this.palette.Secondary);
        };
        trigger.PreviewMouseLeftButtonDown += (_, args) =>
        {
            if (!confirmPopup.IsOpen)
            {
                pressedWhileClosed = true;
                args.Handled = true;
            }
            else
            {
                pressedWhileClosed = false;
                confirmPopup.IsOpen = false;
                args.Handled = true;
            }
        };
        trigger.PreviewMouseLeftButtonUp += (_, args) =>
        {
            if (pressedWhileClosed)
            {
                pressedWhileClosed = false;
                args.Handled = true;
                confirmPopup.IsOpen = true;
            }
        };

        return trigger;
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
                    if (!string.IsNullOrEmpty(pk.SensitiveId))
                    {
                        pkParts.Add(pk.SensitiveId!);
                    }
                    pkParts.Add($"{UsageFormatter.TokenCountString(pk.TotalTokens)} token");
                    pkParts.Add(UsageFormatter.CurrencyString(pk.TotalCost, platformCurrency));
                    section.Row(pk.KeyName, string.Join(" · ", pkParts), viewBtn);
                }
            }
        }

        if (entry.Provider == "antigravity")
        {
            var running = store.IsAntigravityLoginRunning;
            var subtitle = running ? L("windows_antigravity_login_waiting") : "Google OAuth";
            var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            if (running && !string.IsNullOrEmpty(store.PendingAntigravityLoginUrl))
            {
                var copyBtn = this.BuildCopyLinkButton(store.PendingAntigravityLoginUrl!);
                copyBtn.Margin = new Thickness(0, 0, 8, 0);
                actions.Children.Add(copyBtn);
            }
            var addBtn = FormBuilder.BuildPillButton(
                this.palette,
                running ? L("windows_antigravity_login_waiting") : L("windows_account_add"),
                "\uE710",
                () => this.controller.RunLogin(entry),
                accent: true,
                enabled: !running);
            actions.Children.Add(addBtn);
            section.Row(L("windows_account_add"), subtitle, actions);
        }
        else
        {
            this.AppendInlineAddRow(section, entry, closeOnDone: false);
            if (entry.Provider == "deepseek")
            {
                var ptBox = new PasswordBox { Width = 200, Height = 28, VerticalContentAlignment = VerticalAlignment.Center };
                var ptRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                var ptSave = FormBuilder.BuildPillButton(this.palette, L("windows_api_key_save"), null, async () =>
                {
                    var err = await store.SetDeepSeekPlatformTokenAsync(ptBox.Password);
                    ptBox.Clear();
                    if (err != null)
                    {
                        MessageBox.Show(this, err, entry.DisplayName, MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }
                    this.ShowPane();
                    _ = store.RefreshCostAsync(force: true);
                });
                ptSave.Margin = new Thickness(8, 0, 0, 0);
                ptRow.Children.Add(ptBox);
                ptRow.Children.Add(ptSave);
                var ptSub = store.HasDeepSeekPlatformToken
                    ? $"{L("windows_api_key_configured")} · {L("windows_deepseek_platform_token_subtitle")}"
                    : L("windows_deepseek_platform_token_subtitle");
                section.Row(L("windows_deepseek_platform_token_title"), ptSub, ptRow);
            }
        }
    }

    /// `ProviderAccentColorSettingsView`: hex field, color swatch (system color dialog) and Reset when overridden.
    private void AccentColorSection(FormBuilder form, ProviderCatalogEntry entry)
    {
        var section = form.Section(L("provider_accent_color_title"), L("provider_accent_color_footer"));
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var current = CardModelBuilder.BrandColor(entry);
        var hex = new TextBox
        {
            Text = Hex(current),
            Width = 92,
            Height = 28,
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
            var reset = FormBuilder.BuildPillButton(this.palette, L("provider_accent_color_reset"), "\uE7A7", async () => await this.ApplyAccent(entry, null), ghost: true);
            reset.Margin = new Thickness(10, 0, 0, 0);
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

    /// Compact brand Hero header replacing 5 redundant info rows (Source / Updated / Account / Plan).
    private FrameworkElement ProviderHeroHeader(ProviderCatalogEntry entry, ProviderPayload? payload, CardModel model)
    {
        var brandColor = CardModelBuilder.BrandColor(entry);
        var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var iconHost = new Border
        {
            Width = 42,
            Height = 42,
            CornerRadius = new CornerRadius(10),
            Background = Palette.Brush(Color.FromArgb(0x20, brandColor.R, brandColor.G, brandColor.B)),
            Margin = new Thickness(0, 0, 14, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new Image
            {
                Source = ProviderIcons.Template(entry.IconResourceName, brandColor),
                Width = 22,
                Height = 22,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        row.Children.Add(iconHost);

        var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var titleLine = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleLine.Children.Add(MenuElements.Text(entry.DisplayName, 17, this.palette.Primary, FontWeights.SemiBold));
        if (!string.IsNullOrWhiteSpace(model.PlanText))
        {
            titleLine.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(4),
                Background = Palette.Brush(Color.FromArgb(0x22, brandColor.R, brandColor.G, brandColor.B)),
                Padding = new Thickness(6, 1, 6, 1),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = MenuElements.Text(model.PlanText!, Typography.Caption - 1, brandColor, FontWeights.Medium),
            });
        }
        if (!string.IsNullOrWhiteSpace(payload?.Source))
        {
            titleLine.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(4),
                Background = Palette.Brush(this.palette.Fill),
                Padding = new Thickness(6, 1, 6, 1),
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = MenuElements.Text(payload!.Source, Typography.Caption - 1, this.palette.Secondary),
            });
        }
        titles.Children.Add(titleLine);

        var metaParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(model.Email))
        {
            metaParts.Add(model.Email);
        }
        if (!string.IsNullOrWhiteSpace(payload?.Version))
        {
            metaParts.Add($"v{payload!.Version}");
        }
        metaParts.Add(this.UsageSubtitle(entry, payload));
        var subtitle = MenuElements.Text(string.Join(" · ", metaParts), Typography.Footnote, this.palette.Secondary);
        subtitle.Margin = new Thickness(0, 3, 0, 0);
        titles.Children.Add(subtitle);

        Grid.SetColumn(titles, 1);
        row.Children.Add(titles);

        var refresh = this.GhostIconButton(MenuElements.Glyphs.Refresh, L("Refresh"), () => this.controller.Refresh());
        refresh.Margin = new Thickness(8, 0, 8, 0);
        refresh.VerticalAlignment = VerticalAlignment.Center;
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

    private FrameworkElement BuildCopyLinkButton(string url)
    {
        var bgNormal = this.palette.IsDark
            ? Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0x0A, 0x00, 0x00, 0x00);
        var bgHover = this.palette.NavHoverBackground;

        var icon = new TextBlock
        {
            Text = "\uE8C8",
            FontFamily = Typography.Symbols,
            FontSize = 11,
            Foreground = Palette.Brush(this.palette.Secondary),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 5, 0),
        };
        var label = MenuElements.Text(L("windows_copy_login_link"), Typography.Caption, this.palette.Secondary);
        label.VerticalAlignment = VerticalAlignment.Center;

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(icon);
        row.Children.Add(label);

        var btn = new Border
        {
            Height = 26,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 0, 10, 0),
            Background = Palette.Brush(bgNormal),
            Child = row,
            Cursor = Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Center,
        };
        btn.MouseEnter += (_, _) =>
        {
            btn.Background = Palette.Brush(bgHover);
            icon.Foreground = Palette.Brush(this.palette.Primary);
            label.Foreground = Palette.Brush(this.palette.Primary);
        };
        btn.MouseLeave += (_, _) =>
        {
            btn.Background = Palette.Brush(bgNormal);
            icon.Foreground = Palette.Brush(this.palette.Secondary);
            label.Foreground = Palette.Brush(this.palette.Secondary);
        };
        btn.MouseLeftButtonUp += async (_, args) =>
        {
            args.Handled = true;
            try
            {
                Clipboard.SetText(url);
            }
            catch
            {
                return;
            }
            icon.Text = "\uE73E";
            label.Text = L("windows_copied");
            icon.Foreground = Palette.Brush(this.palette.AccentText);
            label.Foreground = Palette.Brush(this.palette.AccentText);
            await System.Threading.Tasks.Task.Delay(1500);
            icon.Text = "\uE8C8";
            label.Text = L("windows_copy_login_link");
            icon.Foreground = Palette.Brush(this.palette.Secondary);
            label.Foreground = Palette.Brush(this.palette.Secondary);
        };
        return btn;
    }

    /// `ProviderMetricsInlineView` under the "Usage" header:
    /// When accounts are already listed above (with their own quota bars & credits), focus strictly on token/cost usage
    /// with a clean `[ All | Account 1 | Account 2 ]` scope switcher so there is zero duplication.
    private void UsageSection(FormBuilder form, ProviderCatalogEntry entry, CardModel model)
    {
        var store = this.controller.Store;
        var accounts = store.Accounts(entry.Provider);
        var hasAccountCards = accounts.Count > 0
            && (entry.Provider is "antigravity" or "codex"
                || entry.SupportsAPIKey
                || entry.ManualCookieSupported
                || AppController.LoginCommand(entry.Provider) != null);
        var supportsPerAccountUsage = UsageStore.HasSessionHistory(entry.Provider) && accounts.Count >= 2;

        string selectedScope = "all";
        if (supportsPerAccountUsage)
        {
            if (this.detailUsageScope.TryGetValue(entry.Provider, out var saved)
                && (saved == "all" || accounts.Any(a => string.Equals(a.Id, saved, StringComparison.OrdinalIgnoreCase))))
            {
                selectedScope = saved;
            }
            else
            {
                this.detailUsageScope[entry.Provider] = "all";
            }
        }

        Section usage;
        if (supportsPerAccountUsage)
        {
            var headerRow = new DockPanel { LastChildFill = true };
            var scopeOpts = new List<(string Value, string Label)> { ("all", L("windows_scope_all")) };
            foreach (var acc in accounts)
            {
                scopeOpts.Add((acc.Id, acc.ShortLabel));
            }
            var seg = FormBuilder.BuildSegmented(this.palette, scopeOpts, selectedScope, chosen =>
            {
                this.detailUsageScope[entry.Provider] = chosen;
                this.ShowPane();
            });
            DockPanel.SetDock(seg, Dock.Right);
            headerRow.Children.Add(seg);
            var title = MenuElements.Text(L("Usage"), Typography.Footnote + 0.5, this.palette.Secondary, FontWeights.SemiBold);
            title.VerticalAlignment = VerticalAlignment.Center;
            headerRow.Children.Add(title);
            usage = form.SectionWithHeader(headerRow);
        }
        else
        {
            usage = form.Section(L("Usage"));
        }

        var hasContent = false;
        if (!hasAccountCards)
        {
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
        }
        if (model.ProviderCost is { } cost)
        {
            usage.Custom(this.CostInlineRow(cost, model.ProgressColor));
            hasContent = true;
        }

        CardModel usageModel = model;
        if (supportsPerAccountUsage)
        {
            var isAll = selectedScope == "all";
            var localSnap = store.LocalUsageForAccount(entry.Provider, isAll ? null : selectedScope);
            var scopedPayload = isAll
                ? store.Payload(entry.Provider)
                : (store.PayloadForAccount(entry.Provider, selectedScope) ?? store.Payload(entry.Provider));
            var tempSettings = new AppSettings
            {
                CodexUsageScope = isAll ? CodexHistoryScope.All : CodexHistoryScope.Current,
                ShowAntigravityClaudeQuota = this.S.ShowAntigravityClaudeQuota,
                UsageBarsShowUsed = this.S.UsageBarsShowUsed,
                ResetTimesShowAbsolute = this.S.ResetTimesShowAbsolute,
            };
            usageModel = CardModelBuilder.Build(new CardModelBuilder.Input(
                entry,
                scopedPayload,
                store.EffectiveCost(entry.Provider),
                scopedPayload?.Error?.Message,
                false,
                false,
                store.IsLoadingLocalUsage(entry.Provider),
                tempSettings,
                this.palette.Primary,
                DateTimeOffset.Now,
                LocalDaily: localSnap?.Daily));
        }

        if (usageModel.InlineDashboard is { } dash && dash.Kpis.Count > 0)
        {
            var tileBg = this.palette.IsDark
                ? Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF)
                : Color.FromArgb(0x07, 0x00, 0x00, 0x00);
            var cols = dash.Kpis.Count >= 3 ? 3 : 2;
            var grid = new UniformGrid { Columns = cols };
            for (var i = 0; i < dash.Kpis.Count; i++)
            {
                var kpi = dash.Kpis[i];
                var col = i % cols;
                var rowIdx = i / cols;
                var cell = new StackPanel();
                cell.Children.Add(MenuElements.Text(kpi.Title, Typography.Caption, this.palette.Secondary));
                var val = MenuElements.Text(kpi.Value, Typography.Subheadline + 0.5, this.palette.Primary, FontWeights.SemiBold);
                val.Margin = new Thickness(0, 3, 0, 0);
                val.TextTrimming = TextTrimming.CharacterEllipsis;
                val.ToolTip = !string.IsNullOrEmpty(kpi.ToolTip) ? $"{kpi.Value}\n{kpi.ToolTip}" : kpi.Value;
                cell.Children.Add(val);

                grid.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(8),
                    Background = Palette.Brush(tileBg),
                    Padding = new Thickness(12, 9, 12, 9),
                    Margin = new Thickness(col == 0 ? 0 : 4, rowIdx == 0 ? 0 : 8, col == cols - 1 ? 0 : 4, 0),
                    ToolTip = kpi.ToolTip,
                    Child = cell,
                });
            }
            usage.Custom(grid);
            hasContent = true;
        }
        else if (usageModel.TokenUsage is { } tokens)
        {
            usage.Custom(this.InlineTextRow(tokens.Header, tokens.SessionLine));
            usage.Custom(this.InlineTextRow("", tokens.MonthLine));
            hasContent = true;
        }
        if (!hasContent)
        {
            var placeholder = !entry.Enabled
                ? L("Disabled — no recent data")
                : store.IsRefreshing ? L("Refreshing") : model.Placeholder ?? L("No usage yet");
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

    /// `ProviderErrorView`: title, the message (selectable) and a sleek copy button.
    private FrameworkElement ErrorView(ProviderCatalogEntry entry, string message)
    {
        var panel = new StackPanel();
        var header = new DockPanel { LastChildFill = true };
        var copy = FormBuilder.BuildPillButton(this.palette, L("Copy"), "\uE8C8", () => Clipboard.SetText(message), ghost: true);
        DockPanel.SetDock(copy, Dock.Right);
        header.Children.Add(copy);
        var title = MenuElements.Text(L("last_fetch_failed_with_provider", entry.DisplayName), Typography.Body, this.palette.Error, FontWeights.SemiBold);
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
