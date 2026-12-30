using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using CodexBar.Windows.Data;
using CodexBar.Windows.Platform;
using CodexBar.Windows.Presentation;
using static CodexBar.Windows.Localization;

namespace CodexBar.Windows.Menu;

/// The status item menu. Section order follows `StatusItemController.rebuildMenuContent` and
/// `MenuDescriptor.build`: switcher → card → contextual actions → Refresh/Settings/About/Quit.
public sealed class MenuWindow : Window
{
    private const double ScreenMargin = 8;
    private readonly AppController controller;
    private readonly StackPanel content = new();
    private static double Shadow => FlyoutSurface.EffectiveShadowMargin;
    private readonly ScrollViewer scroller;
    private readonly FlyoutSurface chrome;
    private TokenActivityGrid? activeActivityGrid;
    private Rect? anchor;
    private bool suppressDeactivate;
    private bool warmedUp;
    private string? activeSwitcherKey;
    private string? previousSwitcherKey;
    private int pendingSlideDirection;
    private FrameworkElement? activeCardHost;
    private List<FrameworkElement> activeStaggerTargets = new();

    public MenuWindow(AppController controller)
    {
        this.controller = controller;
        this.WindowStyle = WindowStyle.None;
        if (WindowEffects.SupportsSystemBackdrop)
        {
            System.Windows.Shell.WindowChrome.SetWindowChrome(this, new System.Windows.Shell.WindowChrome
            {
                CaptionHeight = 0,
                ResizeBorderThickness = new Thickness(0),
                GlassFrameThickness = new Thickness(-1),
                CornerRadius = new CornerRadius(0),
            });
        }
        else
        {
            this.AllowsTransparency = true;
        }
        this.Background = Brushes.Transparent;
        this.ResizeMode = ResizeMode.NoResize;
        this.ShowInTaskbar = false;
        this.Topmost = true;
        this.ShowActivated = true;
        this.WindowStartupLocation = WindowStartupLocation.Manual;
        this.Left = -10000;
        this.Top = -10000;
        // Manual sizing prevents WPF's top-anchored SizeToContent from shrinking the bottom edge away from the taskbar before repositioning.
        this.SizeToContent = SizeToContent.Manual;
        this.Width = MenuElements.MenuWidth + (WindowEffects.SupportsSystemBackdrop ? 0 : 2) + Shadow * 2;
        this.Height = 320;
        this.UseLayoutRounding = true;
        this.Title = "Quo";
        this.scroller = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = this.content,
            Focusable = false,
        };
        this.chrome = new FlyoutSurface(new Thickness(0)) { Content = this.scroller };
        this.Content = this.chrome;

        this.SourceInitialized += (_, _) =>
        {
            WindowEffects.HideFromAltTab(this);
            this.ApplyMaterial();
        };
        this.Deactivated += (_, _) =>
        {
            if (this.suppressDeactivate)
            {
                return;
            }
            // Clicking inside the submenu activates it; that must not dismiss the menu.
            this.Dispatcher.BeginInvoke(() =>
            {
                if (!this.IsActive && this.submenu?.IsActive != true)
                {
                    this.Hide();
                }
            }, System.Windows.Threading.DispatcherPriority.Background);
        };
        this.IsVisibleChanged += (_, _) =>
        {
            if (!this.IsVisible)
            {
                this.CloseSubmenu();
            }
        };
        this.PreviewKeyDown += this.OnKeyDown;
        this.PreviewMouseDown += this.OnPreviewMouseDown;
    }

    private void OnPreviewMouseDown(object sender, MouseButtonEventArgs args)
    {
        if (this.submenu?.IsVisible != true)
        {
            return;
        }
        // Keep the secondary details panel open only when clicking a day cell in the activity grid.
        if (args.OriginalSource is DependencyObject source && HasAncestor<TokenActivityGrid>(source))
        {
            return;
        }
        this.CloseSubmenu();
    }

    private static bool HasAncestor<T>(DependencyObject node) where T : DependencyObject
    {
        for (DependencyObject? current = node; current != null; current = GetParent(current))
        {
            if (current is T)
            {
                return true;
            }
        }
        return false;
    }

    private static DependencyObject? GetParent(DependencyObject node) =>
        node is Visual || node is System.Windows.Media.Media3D.Visual3D
            ? VisualTreeHelper.GetParent(node)
            : LogicalTreeHelper.GetParent(node);

    private SubmenuWindow? submenu;

    private void OpenSubmenu(string key, FrameworkElement row, Func<FrameworkElement> content)
    {
        if (this.submenu == null)
        {
            this.submenu = new SubmenuWindow();
            this.submenu.Deactivated += (_, _) => this.Dispatcher.BeginInvoke(() =>
            {
                if (!this.IsActive && this.submenu?.IsActive != true)
                {
                    this.Hide();
                }
            }, System.Windows.Threading.DispatcherPriority.Background);
            this.submenu.PreviewKeyDown += (_, args) =>
            {
                if (args.Key == Key.Escape)
                {
                    args.Handled = true;
                    this.CloseSubmenu();
                    this.Activate();
                }
            };
            this.submenu.IsVisibleChanged += (_, _) =>
            {
                if (this.submenu?.IsVisible != true)
                {
                    this.activeActivityGrid?.ClearSelection();
                }
            };
        }
        this.submenu.ShowBeside(key, content(), this, row);
    }

    private void CloseSubmenu()
    {
        this.submenu?.Hide();
        this.activeActivityGrid?.ClearSelection();
    }

    /// Clicking/dragging the card's activity grid expands single-day or multi-day usage details beside the menu.
    private void ToggleUsageDetails(ProviderCatalogEntry entry, FrameworkElement card, DateTime? startDate, DateTime? endDate)
    {
        var key = "details:" + entry.Provider;
        if (startDate == null)
        {
            this.CloseSubmenu();
            return;
        }
        if (this.controller.Store.EffectiveCost(entry.Provider) is not { } cost)
        {
            return;
        }
        var (work, scale) = WindowEffects.MonitorAt(new Point((this.Left + this.ActualWidth / 2) * this.DpiScale(), (this.Top + 10) * this.DpiScale()));
        var maxHeight = Math.Min(780, work.Height / scale - ScreenMargin * 2 - 12);
        this.OpenSubmenu(key, card, () => new UsageDetailPanel(entry, cost, this.controller.Store, Palette.Current, startDate, endDate ?? startDate, maxHeight));
    }

    private double DpiScale() => VisualTreeHelper.GetDpi(this).DpiScaleX;

    public string SourceKey { get; private set; } = AppController.MergedIconKey;

    private Palette palette = Palette.Current;
    private (IntPtr Handle, bool IsDark, int Opacity)? appliedMaterial;

    private void ApplyMaterial(bool force = false)
    {
        this.palette = Palette.Current;
        this.chrome.Apply(this.palette);
        if (!WindowEffects.SupportsSystemBackdrop)
        {
            return;
        }
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }
        var key = (handle, this.palette.IsDark, WindowEffects.PanelOpacityPercent);
        if (!force && this.appliedMaterial == key)
        {
            return;
        }
        this.appliedMaterial = key;
        WindowEffects.ApplyAcrylic(this, this.palette.IsDark);
    }

    /// Off-screen cold-start warmup: creates the HWND, primes WPF/D3D, caches provider icons, and initializes Acrylic
    /// without activating or stealing focus so the user's very first tray click opens immediately.
    public void Warmup()
    {
        if (this.warmedUp || this.IsVisible)
        {
            return;
        }
        this.warmedUp = true;
        try
        {
            this.Rebuild();
            this.suppressDeactivate = true;
            this.ShowActivated = false;
            this.Opacity = 0;
            this.Left = -10000;
            this.Top = -10000;
            this.Show();
            this.UpdateLayout();
            this.ApplyMaterial(force: true);
            this.Hide();
        }
        catch
        {
        }
        finally
        {
            this.ShowActivated = true;
            this.Opacity = 1;
            this.suppressDeactivate = false;
        }
    }

    public void ShowFor(string sourceKey, Rect? iconRect)
    {
        this.SourceKey = sourceKey;
        this.anchor = iconRect;
        var wasVisible = this.IsVisible;
        this.pendingSlideDirection = 0;
        this.previousSwitcherKey = null;
        this.Rebuild(animate: !wasVisible);
        this.suppressDeactivate = true;
        var (targetHeight, needsScroll) = this.MeasureTargetHeight();
        this.scroller.VerticalScrollBarVisibility = needsScroll ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden;
        if (!wasVisible)
        {
            // Keep invisible while positioning so the first visible frame lands directly above the tray.
            this.Opacity = 0;
            this.Height = targetHeight;
            this.Show();
        }
        this.UpdateLayout();
        var (finalHeight, finalScroll) = this.MeasureTargetHeight();
        this.scroller.VerticalScrollBarVisibility = finalScroll ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden;
        this.PositionImmediate(finalHeight);
        this.ApplyMaterial(force: !wasVisible);
        if (!wasVisible)
        {
            this.Opacity = 1;
            this.PlayCardTransition(direction: 0);
        }
        this.Activate();
        if (new System.Windows.Interop.WindowInteropHelper(this).Handle is var handle && handle != IntPtr.Zero)
        {
            NativeMethods.SetForegroundWindow(handle);
        }
        this.suppressDeactivate = false;
    }

    public void RebuildIfVisible(bool animate = false)
    {
        // Rebuilding would detach the row that owns an open submenu.
        if (this.IsVisible && this.submenu?.IsVisible != true)
        {
            var offset = animate ? 0 : this.scroller.VerticalOffset;
            this.Rebuild(animate);
            this.UpdateLayout();
            this.scroller.ScrollToVerticalOffset(offset);
            var (targetHeight, needsScroll) = this.MeasureTargetHeight();
            this.scroller.VerticalScrollBarVisibility = needsScroll ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden;
            // Single bottom-anchored SetWindowPos avoids per-frame DWM Acrylic surface reallocation jank.
            this.PositionImmediate(targetHeight);
            if (animate)
            {
                this.PlayCardTransition(this.pendingSlideDirection);
                this.pendingSlideDirection = 0;
            }
        }
    }

    private void PlayCardTransition(int direction)
    {
        if (this.activeCardHost != null)
        {
            Motion.PlayDirectionalSlide(this.activeCardHost, direction, distance: 18, durationMs: 260);
        }
        if (this.activeStaggerTargets.Count > 0)
        {
            Motion.PlayStaggeredBounce(
                this.activeStaggerTargets,
                staggerMs: 26,
                offsetY: direction == 0 ? 11 : 9,
                amplitude: 0.30,
                durationMs: 320);
        }
    }

    private (Rect WorkArea, Point Point, double Scale) TargetMonitorMetrics()
    {
        Point physical;
        if (this.anchor is { } rect)
        {
            physical = new Point(rect.X + rect.Width / 2, rect.Y + rect.Height / 2);
        }
        else
        {
            NativeMethods.GetCursorPos(out var cursor);
            physical = new Point(cursor.X, cursor.Y);
        }
        var (work, scale) = WindowEffects.MonitorAt(physical);
        var workArea = new Rect(work.X / scale, work.Y / scale, work.Width / scale, work.Height / scale);
        var point = new Point(physical.X / scale, physical.Y / scale);
        return (workArea, point, scale);
    }

    private (double TotalHeight, bool NeedsScroll) MeasureTargetHeight()
    {
        var (workArea, _, _) = this.TargetMonitorMetrics();
        var maxVisibleHeight = Math.Max(200, workArea.Height - ScreenMargin * 2 - 10);
        this.scroller.MaxHeight = maxVisibleHeight;
        this.chrome.Measure(new Size(this.Width, double.PositiveInfinity));
        var desired = Math.Ceiling(this.chrome.DesiredSize.Height);
        var maxTotal = maxVisibleHeight + Shadow * 2;
        var needsScroll = desired > maxTotal + 1;
        return (Math.Clamp(desired, 120, maxTotal), needsScroll);
    }

    /// Places the flyout with its bottom edge anchored above the notification area, clamped to the monitor work area.
    private void PositionImmediate(double totalHeight)
    {
        var (workArea, point, scale) = this.TargetMonitorMetrics();
        var maxVisibleHeight = Math.Max(200, workArea.Height - ScreenMargin * 2 - 10);
        this.scroller.MaxHeight = maxVisibleHeight;
        // Lay out the visible surface; the window itself extends `Shadow` beyond it on every side.
        var width = this.Width - Shadow * 2;
        var height = Math.Max(80, totalHeight - Shadow * 2);

        var left = point.X - width / 2;
        double top;
        if (point.Y >= workArea.Bottom - 1)
        {
            top = workArea.Bottom - height - ScreenMargin;
        }
        else if (point.Y <= workArea.Top + 1)
        {
            top = workArea.Top + ScreenMargin;
        }
        else
        {
            top = point.Y - height - ScreenMargin;
        }
        if (point.X >= workArea.Right - 1)
        {
            left = workArea.Right - width - ScreenMargin;
        }
        else if (point.X <= workArea.Left + 1)
        {
            left = workArea.Left + ScreenMargin;
        }
        left = Math.Clamp(left, workArea.Left + ScreenMargin, Math.Max(workArea.Left + ScreenMargin, workArea.Right - width - ScreenMargin)) - Shadow;
        top = Math.Clamp(top, workArea.Top + ScreenMargin, Math.Max(workArea.Top + ScreenMargin, workArea.Bottom - height - ScreenMargin)) - Shadow;
        // WPF reads Left/Top in the DPI of the monitor the window is on now, not the target one; across monitors
        // with different scaling that lands the window straddling both. Place it in physical pixels instead.
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
        {
            this.Left = left;
            this.Top = top;
            this.Height = totalHeight;
            return;
        }
        // Combine move + resize into one SetWindowPos when DPI already matches so bottom edge stays rock-solid.
        var currentDpi = NativeMethods.GetDpiForWindow(handle);
        var currentScale = currentDpi > 0 ? currentDpi / 96.0 : this.DpiScale();
        var totalWidth = this.Width;
        if (Math.Abs(currentScale - scale) < 0.001)
        {
            NativeMethods.SetWindowPos(
                handle,
                IntPtr.Zero,
                (int)Math.Round(left * scale),
                (int)Math.Round(top * scale),
                (int)Math.Round(totalWidth * scale),
                (int)Math.Round(totalHeight * scale),
                NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
            return;
        }
        // Moving first lets Windows switch the window's DPI synchronously; the size then uses the DPI it landed on.
        NativeMethods.SetWindowPos(
            handle,
            IntPtr.Zero,
            (int)Math.Round(left * scale),
            (int)Math.Round(top * scale),
            0,
            0,
            NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
        this.FitPixelSize(handle, totalWidth, totalHeight);
    }

    /// A layered window keeps a stale pixel size across a DPI change (WPF scales it by the DPI ratio from the
    /// monitor it was created on), clipping the content; size it from the DPI it is on now.
    private void FitPixelSize(IntPtr handle, double width, double height)
    {
        var dpi = NativeMethods.GetDpiForWindow(handle);
        var actual = dpi > 0 ? dpi / 96.0 : this.DpiScale();
        NativeMethods.SetWindowPos(
            handle,
            IntPtr.Zero,
            0,
            0,
            (int)Math.Round(width * actual),
            (int)Math.Round(height * actual),
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        this.Dispatcher.BeginInvoke(() =>
        {
            var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (handle != IntPtr.Zero && this.IsVisible)
            {
                this.UpdateLayout();
                this.FitPixelSize(handle, this.Width, this.ActualHeight);
            }
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void OnKeyDown(object sender, KeyEventArgs args)
    {
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        if (args.Key == Key.Escape)
        {
            this.Hide();
        }
        else if (ctrl && args.Key == Key.R)
        {
            this.controller.Refresh();
        }
        else if (ctrl && args.Key == Key.OemComma)
        {
            this.controller.OpenSettings();
        }
        else if (ctrl && args.Key == Key.Q)
        {
            this.controller.Quit();
        }
        else
        {
            return;
        }
        args.Handled = true;
    }

    // MARK: - Content

    private void Rebuild(bool animate = false)
    {
        var palette = this.palette = Palette.Current;
        this.content.Children.Clear();
        this.activeActivityGrid = null;
        this.activeCardHost = null;
        this.activeStaggerTargets = new List<FrameworkElement>();
        var store = this.controller.Store;
        var enabled = store.EnabledProviders();

        if (store.Catalog.Count == 0 && store.CatalogError != null)
        {
            this.content.Children.Add(MenuElements.SecondaryTextRow(palette, store.CatalogError));
            this.content.Children.Add(MenuElements.Separator(palette));
            this.AddMetaSection(palette, null);
            return;
        }

        var merged = this.SourceKey == AppController.MergedIconKey && this.controller.ShouldMergeIcons;
        ProviderCatalogEntry? current;
        var showOverview = false;
        if (merged)
        {
            showOverview = this.controller.OverviewSelected;
            var selected = this.controller.SelectedProvider;
            current = enabled.FirstOrDefault(entry => entry.Provider == selected) ?? enabled.FirstOrDefault();
            var selectedKey = showOverview ? ProviderSwitcher.OverviewKey : current?.Provider ?? "";
            this.AddSwitcher(palette, enabled, selectedKey, animate);
            this.activeSwitcherKey = selectedKey;
        }
        else
        {
            current = enabled.FirstOrDefault(entry => entry.Provider == this.SourceKey) ?? enabled.FirstOrDefault();
        }

        var cardPanel = new StackPanel();
        var cardClip = new Border { ClipToBounds = true, Child = cardPanel };
        this.activeCardHost = cardPanel;

        if (current == null)
        {
            cardPanel.Children.Add(MenuElements.SecondaryTextRow(palette, L("No usage configured.")));
            cardPanel.Children.Add(MenuElements.Separator(palette));
        }
        else if (showOverview)
        {
            this.AddOverview(cardPanel, palette, enabled, animate);
        }
        else
        {
            var providerAccounts = store.Accounts(current.Provider);
            if (providerAccounts.Count >= 2 && current.Provider != "deepseek")
            {
                var accSwitcher = this.BuildAccountSwitcher(palette, current.Provider, providerAccounts, store.ActiveAccountId(current.Provider));
                cardPanel.Children.Add(accSwitcher);
                if (animate)
                {
                    this.activeStaggerTargets.Add(accSwitcher);
                }
            }
            FrameworkElement? card = null;
            var entry = current;
            card = CardView.Build(this.controller.BuildCard(current, palette), palette,
                openUsageDetails: (startDate, endDate) => this.ToggleUsageDetails(entry, card!, startDate, endDate),
                changeUsageScope: scope =>
                {
                    this.CloseSubmenu();
                    if (entry.Provider == "deepseek")
                    {
                        this.controller.Store.SelectDeepSeekKey(scope);
                    }
                    else
                    {
                        this.controller.Store.SetCodexUsageScope(scope);
                    }
                },
                onActivityGridCreated: grid => this.activeActivityGrid = grid,
                animateEntrance: animate,
                staggerTargets: animate ? this.activeStaggerTargets : null);
            cardPanel.Children.Add(card);
            cardPanel.Children.Add(MenuElements.Separator(palette));
        }

        if (current != null && this.AddActionsSection(cardPanel, palette, current))
        {
            cardPanel.Children.Add(MenuElements.Separator(palette));
        }
        this.content.Children.Add(cardClip);
        this.AddMetaSection(palette, current);
    }

    /// Segmented pill switcher matching the Usage Scope pill when a provider has multiple accounts.
    private FrameworkElement BuildAccountSwitcher(
        Palette palette,
        string provider,
        IReadOnlyList<CodexBar.Windows.Native.AccountStore.ProviderAccount> accounts,
        string? activeId)
    {
        var selectedBg = palette.IsDark
            ? Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF);
        var selectedBorder = palette.IsDark
            ? Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0x1A, 0x00, 0x00, 0x00);

        var outerRow = new Grid { Margin = new Thickness(10, 8, 10, 2) };
        outerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (provider == "codex" && !string.IsNullOrEmpty(activeId))
        {
            outerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        }

        var diskCodexId = provider == "codex" ? this.controller.Store.DiskCodexAccountId() : null;
        var activeAcc = accounts.FirstOrDefault(a => a.Id == activeId);

        var grid = new UniformGrid { Rows = 1, Columns = accounts.Count };
        foreach (var account in accounts)
        {
            var selected = account.Id == activeId;
            var isDiskLogin = diskCodexId != null && account.Id == diskCodexId;
            var text = MenuElements.Text(
                account.ShortLabel,
                Typography.Caption - 1,
                selected ? palette.Primary : palette.Secondary,
                FontWeights.Normal);
            text.HorizontalAlignment = HorizontalAlignment.Center;
            text.VerticalAlignment = VerticalAlignment.Center;
            text.TextTrimming = TextTrimming.CharacterEllipsis;

            var tipParts = new List<string> { account.DisplayName };
            if (this.controller.Store.PayloadForAccount(provider, account.Id)?.Usage is { } cachedUsage)
            {
                if (cachedUsage.Primary != null)
                {
                    tipParts.Add($"5h {Math.Round(cachedUsage.Primary.RemainingPercent):0}%");
                }
                if (cachedUsage.Secondary != null)
                {
                    tipParts.Add($"{L("Weekly")} {Math.Round(cachedUsage.Secondary.RemainingPercent):0}%");
                }
            }
            if (isDiskLogin)
            {
                tipParts.Add(L("windows_account_current"));
            }

            var segment = new Border
            {
                Height = 24,
                Padding = new Thickness(8, 0, 8, 0),
                CornerRadius = new CornerRadius(5),
                Background = selected ? Palette.Brush(selectedBg) : Brushes.Transparent,
                BorderBrush = selected ? Palette.Brush(selectedBorder) : Brushes.Transparent,
                BorderThickness = new Thickness(1),
                Child = text,
                Cursor = Cursors.Hand,
                ToolTip = string.Join(" · ", tipParts),
            };
            if (!selected)
            {
                var targetId = account.Id;
                segment.MouseEnter += (_, _) => segment.Background = Palette.Brush(palette.NavHoverBackground);
                segment.MouseLeave += (_, _) => segment.Background = Brushes.Transparent;
                segment.MouseLeftButtonUp += (_, args) =>
                {
                    args.Handled = true;
                    this.CloseSubmenu();
                    this.controller.Store.SelectAccount(provider, targetId);
                    this.RebuildIfVisible(animate: true);
                };
            }
            grid.Children.Add(segment);
        }

        var trackBg = palette.IsDark
            ? Color.FromArgb(0x26, 0x00, 0x00, 0x00)
            : Color.FromArgb(0x0A, 0x00, 0x00, 0x00);
        var switcherPill = new Border
        {
            CornerRadius = new CornerRadius(7),
            Background = Palette.Brush(trackBg),
            BorderBrush = Palette.Brush(palette.CardBorder),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(2),
            Child = grid,
        };
        outerRow.Children.Add(switcherPill);

        if (provider == "codex" && !string.IsNullOrEmpty(activeId))
        {
            var isCurrentDisk = diskCodexId != null && string.Equals(diskCodexId, activeId, StringComparison.OrdinalIgnoreCase);
            var btnText = MenuElements.Text(
                isCurrentDisk ? L("windows_account_cli_active") : L("windows_account_cli_switch_short"),
                Typography.Caption - 1,
                isCurrentDisk ? palette.Tertiary : palette.Primary);
            btnText.VerticalAlignment = VerticalAlignment.Center;
            btnText.HorizontalAlignment = HorizontalAlignment.Center;

            var actionBg = isCurrentDisk ? trackBg : selectedBg;
            var actionBtn = new Border
            {
                Height = 30,
                MinWidth = 48,
                Margin = new Thickness(6, 0, 0, 0),
                Padding = new Thickness(10, 0, 10, 0),
                CornerRadius = new CornerRadius(7),
                Background = Palette.Brush(actionBg),
                BorderBrush = Palette.Brush(isCurrentDisk ? palette.CardBorder : selectedBorder),
                BorderThickness = new Thickness(1),
                Child = btnText,
                Cursor = isCurrentDisk ? Cursors.Arrow : Cursors.Hand,
                Opacity = isCurrentDisk ? 0.65 : 1.0,
                VerticalAlignment = VerticalAlignment.Center,
            };

            if (!isCurrentDisk)
            {
                var glassBg = WindowEffects.SupportsSystemBackdrop
                    ? Color.FromArgb(palette.IsDark ? (byte)0x18 : (byte)0x28, palette.IsDark ? (byte)0x1E : (byte)0xFF, palette.IsDark ? (byte)0x1E : (byte)0xFF, palette.IsDark ? (byte)0x22 : (byte)0xFF)
                    : Color.FromArgb(0xE6, palette.IsDark ? (byte)0x24 : (byte)0xFA, palette.IsDark ? (byte)0x24 : (byte)0xFA, palette.IsDark ? (byte)0x28 : (byte)0xFC);

                var confirmPopup = new Popup
                {
                    PlacementTarget = actionBtn,
                    Placement = PlacementMode.Custom,
                    StaysOpen = false,
                    AllowsTransparency = true,
                    PopupAnimation = PopupAnimation.Fade,
                    CustomPopupPlacementCallback = (popupSize, targetSize, _) => new[]
                    {
                        new CustomPopupPlacement(new Point(targetSize.Width - popupSize.Width, targetSize.Height + 6), PopupPrimaryAxis.Horizontal),
                    },
                };

                var popStack = new StackPanel { Width = 148 };
                var titleLine = MenuElements.Text(
                    L("windows_account_cli_confirm_title", activeAcc?.ShortLabel ?? ""),
                    Typography.Caption,
                    palette.Primary,
                    FontWeights.Normal,
                    wrapping: TextWrapping.Wrap);
                popStack.Children.Add(titleLine);

                var restartHint = MenuElements.Text(
                    L("windows_account_cli_confirm_restart"),
                    Typography.Caption - 1,
                    palette.Secondary,
                    wrapping: TextWrapping.Wrap);
                restartHint.Margin = new Thickness(0, 3, 0, 0);
                popStack.Children.Add(restartHint);

                var btnGrid = new UniformGrid
                {
                    Rows = 1,
                    Columns = 2,
                    Margin = new Thickness(0, 10, 0, 0),
                };

                var cancelBg = palette.IsDark
                    ? Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF)
                    : Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF);
                var cancelText = MenuElements.Text(L("windows_account_cancel"), Typography.Caption - 1, palette.Secondary);
                cancelText.HorizontalAlignment = HorizontalAlignment.Center;
                cancelText.VerticalAlignment = VerticalAlignment.Center;
                var cancelBtn = new Border
                {
                    Height = 26,
                    CornerRadius = new CornerRadius(6),
                    Background = Palette.Brush(cancelBg),
                    BorderBrush = Palette.Brush(palette.CardBorder),
                    BorderThickness = new Thickness(1),
                    Cursor = Cursors.Hand,
                    Margin = new Thickness(0, 0, 3, 0),
                    Child = cancelText,
                };
                cancelBtn.MouseEnter += (_, _) => cancelBtn.Background = Palette.Brush(palette.NavHoverBackground);
                cancelBtn.MouseLeave += (_, _) => cancelBtn.Background = Palette.Brush(cancelBg);
                cancelBtn.MouseLeftButtonUp += (_, args) =>
                {
                    args.Handled = true;
                    confirmPopup.IsOpen = false;
                };

                var okText = MenuElements.Text(L("windows_account_cli_confirm_ok"), Typography.Caption - 1, Colors.White, FontWeights.Medium);
                okText.HorizontalAlignment = HorizontalAlignment.Center;
                okText.VerticalAlignment = VerticalAlignment.Center;
                var okBg = this.controller.Store.Entry(provider) is { } providerEntry
                    ? CardModelBuilder.BrandColor(providerEntry)
                    : palette.Accent;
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
                var switchTargetId = activeId;
                okBtn.MouseLeftButtonUp += (_, args) =>
                {
                    args.Handled = true;
                    confirmPopup.IsOpen = false;
                    if (this.controller.Store.SwitchCodexCliLogin(switchTargetId, out var err, restartDesktopApp: true))
                    {
                        this.RebuildIfVisible(animate: false);
                    }
                    else if (!string.IsNullOrEmpty(err))
                    {
                        MessageBox.Show(L("windows_account_cli_switch_failed", err), "Codex", MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                };

                btnGrid.Children.Add(cancelBtn);
                btnGrid.Children.Add(okBtn);
                popStack.Children.Add(btnGrid);

                confirmPopup.Child = new Border
                {
                    CornerRadius = new CornerRadius(8),
                    Background = Palette.Brush(glassBg),
                    BorderBrush = Palette.Brush(palette.CardBorder),
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(10, 9, 10, 9),
                    Child = popStack,
                };
                confirmPopup.Opened += (_, _) => WindowEffects.ApplyAcrylicToPopup(confirmPopup, palette.IsDark);

                var pressedWhileClosed = false;
                actionBtn.MouseEnter += (_, _) => actionBtn.Background = Palette.Brush(palette.NavHoverBackground);
                actionBtn.MouseLeave += (_, _) =>
                {
                    pressedWhileClosed = false;
                    actionBtn.Background = Palette.Brush(actionBg);
                };
                actionBtn.PreviewMouseLeftButtonDown += (_, args) =>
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
                actionBtn.PreviewMouseLeftButtonUp += (_, args) =>
                {
                    if (pressedWhileClosed)
                    {
                        pressedWhileClosed = false;
                        args.Handled = true;
                        confirmPopup.IsOpen = true;
                    }
                };
            }

            Grid.SetColumn(actionBtn, 1);
            outerRow.Children.Add(actionBtn);
        }

        return outerRow;
    }

    private void AddSwitcher(Palette palette, IReadOnlyList<ProviderCatalogEntry> enabled, string selectedKey, bool animatePill)
    {
        var segments = new List<SwitcherSegment> { new(ProviderSwitcher.OverviewKey, L("Overview"), null, palette.Accent, null) };
        foreach (var entry in enabled)
        {
            var usage = this.controller.Store.Payload(entry.Provider)?.Usage;
            var remaining = entry.BalanceOnly ? null : usage?.Secondary?.RemainingPercent ?? usage?.Primary?.RemainingPercent;
            segments.Add(new SwitcherSegment(entry.Provider, entry.ShortDisplayName, entry.IconResourceName, CardModelBuilder.BrandColor(entry), remaining));
        }
        this.content.Children.Add(ProviderSwitcher.Build(
            segments,
            selectedKey,
            this.controller.Settings.SwitcherShowsIcons,
            palette,
            key =>
            {
                if (key == this.activeSwitcherKey)
                {
                    return;
                }
                var oldIdx = segments.FindIndex(s => s.Key == this.activeSwitcherKey);
                var newIdx = segments.FindIndex(s => s.Key == key);
                this.previousSwitcherKey = this.activeSwitcherKey;
                this.pendingSlideDirection = (oldIdx >= 0 && newIdx >= 0) ? Math.Sign(newIdx - oldIdx) : 0;

                if (key == ProviderSwitcher.OverviewKey)
                {
                    this.controller.OverviewSelected = true;
                }
                else
                {
                    this.controller.SelectedProvider = key;
                }
                this.CloseSubmenu();
                this.RebuildIfVisible(animate: true);
                this.Dispatcher.BeginInvoke(this.controller.UpdateTrayIcons, System.Windows.Threading.DispatcherPriority.Background);
            },
            previousSelectedKey: this.previousSwitcherKey,
            animatePill: animatePill));
        this.content.Children.Add(MenuElements.Separator(palette));
    }

    /// Overview rows: compact cards; clicking one selects that provider (`selectOverviewProvider`).
    private void AddOverview(StackPanel target, Palette palette, IReadOnlyList<ProviderCatalogEntry> enabled, bool animate)
    {
        for (var index = 0; index < enabled.Count; index++)
        {
            var entry = enabled[index];
            var card = CardView.Build(this.controller.BuildCard(entry, palette), palette, compact: true, animateEntrance: animate);
            var row = new Border { Background = Brushes.Transparent, Child = card, Cursor = Cursors.Arrow };
            row.MouseEnter += (_, _) => row.Background = Palette.Brush(palette.Fill);
            row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
            row.MouseLeftButtonUp += (_, _) =>
            {
                this.previousSwitcherKey = ProviderSwitcher.OverviewKey;
                this.pendingSlideDirection = 1;
                this.controller.SelectedProvider = entry.Provider;
                this.RebuildIfVisible(animate: true);
                this.Dispatcher.BeginInvoke(this.controller.UpdateTrayIcons, System.Windows.Threading.DispatcherPriority.Background);
            };
            target.Children.Add(row);
            if (animate)
            {
                this.activeStaggerTargets.Add(row);
            }
            target.Children.Add(MenuElements.Separator(palette));
        }
    }

    /// `MenuDescriptor.actionsSection`.
    private bool AddActionsSection(StackPanel target, Palette palette, ProviderCatalogEntry entry)
    {
        var added = false;
        var payload = this.controller.Store.Payload(entry.Provider);
        if (this.controller.Settings.ProviderChangelogLinksEnabled && entry.ChangelogURL != null)
        {
            target.Children.Add(MenuElements.ActionRow(palette, L("Changelog"), MenuElements.Glyphs.Changelog, null, () =>
            {
                this.Hide();
                AppController.OpenUrl(entry.ChangelogURL);
            }));
            added = true;
        }
        // A failed status fetch arrives as "unknown" carrying the transport error; the Mac menu only lists real incidents.
        if (payload?.Status is { } status && status.Indicator is not ("none" or "unknown"))
        {
            var label = !string.IsNullOrWhiteSpace(status.Description) ? status.Description!.Trim() : StatusLabel(status.Indicator);
            if (status.UpdatedAt is { } updated)
            {
                label = $"{label} — {UsageFormatter.UpdatedString(updated, DateTimeOffset.Now)}";
            }
            target.Children.Add(MenuElements.SecondaryTextRow(palette, label));
            added = true;
        }
        return added;
    }

    private static string StatusLabel(string indicator) => indicator switch
    {
        "minor" => L("status_partial_outage"),
        "major" => L("status_major_outage"),
        "critical" => L("status_critical_issue"),
        "maintenance" => L("status_maintenance"),
        _ => L("status_unknown"),
    };

    /// `MenuDescriptor.metaSection`.
    /// One row of equal buttons: account (when the provider has a login), Refresh and Settings. Quit stays on
    /// Ctrl+Q; About lives in Settings.
    private void AddMetaSection(Palette palette, ProviderCatalogEntry? entry)
    {
        var store = this.controller.Store;
        var buttons = new List<FrameworkElement>();
        if (entry != null && (AppController.LoginCommand(entry.Provider) != null || entry.SupportsAPIKey || entry.ManualCookieSupported))
        {
            if (entry.Provider == "codex")
            {
                buttons.Add(this.BuildCodexAddAccountButton(palette, entry));
            }
            else
            {
                buttons.Add(MenuElements.ToolbarButton(
                    palette,
                    L("windows_account_add"),
                    MenuElements.Glyphs.AddAccount,
                    null,
                    () =>
                    {
                        this.Hide();
                        this.controller.RunLogin(entry);
                    }));
            }
        }
        var refreshing = store.IsRefreshing || store.IsRefreshingCost;
        buttons.Add(MenuElements.ToolbarButton(palette, refreshing ? $"{L("Refreshing")}…" : L("Refresh"),
            MenuElements.Glyphs.Refresh, "Ctrl+R", this.controller.Refresh));
        buttons.Add(MenuElements.ToolbarButton(palette, L("Settings...").TrimEnd('.', '…'), MenuElements.Glyphs.Settings, "Ctrl+,", () =>
        {
            this.Hide();
            this.controller.OpenSettings();
        }));
        var row = new UniformGrid { Rows = 1, Columns = buttons.Count, Margin = new Thickness(10, 4, 10, 10) };
        for (var i = 0; i < buttons.Count; i++)
        {
            if (buttons[i] is FrameworkElement element)
            {
                var left = i == 0 ? 0 : 3;
                var right = i == buttons.Count - 1 ? 0 : 3;
                element.Margin = new Thickness(left, 0, right, 0);
            }
            row.Children.Add(buttons[i]);
        }
        this.content.Children.Add(row);
    }

    private FrameworkElement BuildCodexAddAccountButton(Palette palette, ProviderCatalogEntry entry)
    {
        var popupBg = palette.IsDark
            ? Color.FromRgb(0x26, 0x26, 0x28)
            : Color.FromRgb(0xFC, 0xFC, 0xFD);

        var popup = new Popup
        {
            Placement = PlacementMode.Top,
            VerticalOffset = -4,
            StaysOpen = false,
            AllowsTransparency = true,
            PopupAnimation = PopupAnimation.Fade,
        };

        var trigger = MenuElements.ToolbarButton(
            palette,
            L("windows_account_add"),
            MenuElements.Glyphs.AddAccount,
            null,
            () => { });
        popup.PlacementTarget = trigger;

        var menuPanel = new StackPanel();
        void AddOption(string glyph, string label, Action onClick)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var icon = new TextBlock
            {
                Text = glyph,
                FontFamily = Typography.Symbols,
                FontSize = 11,
                Foreground = Palette.Brush(palette.Secondary),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
            };
            var text = MenuElements.Text(label, Typography.Footnote, palette.Primary);
            text.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(icon);
            row.Children.Add(text);

            var item = new Border
            {
                MinHeight = 28,
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(10, 4, 12, 4),
                Margin = new Thickness(0, 1, 0, 1),
                Background = Brushes.Transparent,
                Child = row,
                Cursor = Cursors.Hand,
            };
            item.MouseEnter += (_, _) => item.Background = Palette.Brush(palette.NavHoverBackground);
            item.MouseLeave += (_, _) => item.Background = Brushes.Transparent;
            item.MouseLeftButtonUp += (_, args) =>
            {
                args.Handled = true;
                popup.IsOpen = false;
                onClick();
            };
            menuPanel.Children.Add(item);
        }

        AddOption("\uE774", L("windows_account_codex_browser_login"), () =>
        {
            this.Hide();
            this.controller.RunLogin(entry, codexDeviceAuth: false);
        });
        AddOption("\uE8C9", L("windows_account_codex_device_login"), () =>
        {
            this.Hide();
            this.controller.RunLogin(entry, codexDeviceAuth: true);
        });
        AddOption("\uE896", L("windows_account_import_codex"), () =>
        {
            var imported = this.controller.Store.ImportCodexCliAccount();
            if (imported != null)
            {
                this.RebuildIfVisible(animate: true);
            }
            else
            {
                MessageBox.Show(L("windows_account_codex_not_found"), entry.DisplayName, MessageBoxButton.OK, MessageBoxImage.Information);
            }
        });

        popup.Child = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = Palette.Brush(popupBg),
            BorderBrush = Palette.Brush(palette.CardBorder),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(4),
            Margin = new Thickness(12, 12, 12, 4),
            Child = menuPanel,
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 12,
                ShadowDepth = 2,
                Opacity = palette.IsDark ? 0.36 : 0.10,
            },
        };

        var pressedWhileClosed = false;
        trigger.MouseLeave += (_, _) => pressedWhileClosed = false;
        trigger.PreviewMouseLeftButtonDown += (_, args) =>
        {
            if (!popup.IsOpen)
            {
                pressedWhileClosed = true;
                args.Handled = true;
            }
            else
            {
                pressedWhileClosed = false;
                popup.IsOpen = false;
                args.Handled = true;
            }
        };
        trigger.PreviewMouseLeftButtonUp += (_, args) =>
        {
            if (pressedWhileClosed)
            {
                pressedWhileClosed = false;
                args.Handled = true;
                popup.IsOpen = true;
            }
        };

        return trigger;
    }
}
