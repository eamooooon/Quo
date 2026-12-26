using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using CodexBar.Windows.Platform;

namespace CodexBar.Windows.Menu;

/// A flyout beside the menu that plays the role of an NSMenu submenu (the expanded usage details).
public sealed class SubmenuWindow : Window
{
    private const double Gap = 4;
    private static double Shadow => FlyoutSurface.EffectiveShadowMargin;
    private readonly FlyoutSurface chrome = new(new Thickness(0));
    private Window? ownerMenu;
    private FrameworkElement? anchorRow;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeMethods.RECT lpRect);

    public SubmenuWindow()
    {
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
        this.ShowActivated = false;
        this.SizeToContent = SizeToContent.WidthAndHeight;
        this.UseLayoutRounding = true;
        this.Title = "Quo";
        this.Content = this.chrome;
        this.SizeChanged += (_, _) =>
        {
            if (this.IsVisible && this.ownerMenu != null && this.anchorRow != null)
            {
                this.PositionBeside(this.ownerMenu, this.anchorRow);
            }
        };
        this.SourceInitialized += (_, _) =>
        {
            WindowEffects.HideFromAltTab(this);
            if (WindowEffects.SupportsSystemBackdrop)
            {
                WindowEffects.ApplyAcrylic(this, Palette.Current.IsDark);
            }
        };
    }

    public string? Key { get; private set; }

    /// Shows `content` next to the menu, preferring the side with room, top-aligned with `row`.
    public void ShowBeside(string key, FrameworkElement content, Window menu, FrameworkElement row)
    {
        this.Key = key;
        this.ownerMenu = menu;
        this.anchorRow = row;
        var palette = Palette.Current;
        this.chrome.Apply(palette);
        this.chrome.Content = content;
        this.Show();
        if (WindowEffects.SupportsSystemBackdrop)
        {
            WindowEffects.ApplyAcrylic(this, palette.IsDark);
        }
        this.UpdateLayout();
        this.PositionBeside(menu, row);
        this.Dispatcher.BeginInvoke(() =>
        {
            if (this.IsVisible && this.ownerMenu == menu && this.anchorRow == row)
            {
                this.PositionBeside(menu, row);
            }
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void PositionBeside(Window menu, FrameworkElement row)
    {
        var menuHandle = new WindowInteropHelper(menu).Handle;
        var subHandle = new WindowInteropHelper(this).Handle;
        if (menuHandle == IntPtr.Zero || subHandle == IntPtr.Zero
            || !GetWindowRect(menuHandle, out var menuRect)
            || !GetWindowRect(subHandle, out var subRect))
        {
            return;
        }

        var dpi = NativeMethods.GetDpiForWindow(menuHandle);
        var scale = dpi > 0 ? dpi / 96.0 : DpiScale(menu);
        var shadowPx = (int)Math.Round(Shadow * scale);
        var gapPx = (int)Math.Round(Gap * scale);

        var menuVisLeft = menuRect.Left + shadowPx;
        var menuVisRight = menuRect.Right - shadowPx;
        var subWidthPx = Math.Max(subRect.Right - subRect.Left, (int)Math.Round(this.ActualWidth * scale));
        var subHeightPx = Math.Max(subRect.Bottom - subRect.Top, (int)Math.Round(this.ActualHeight * scale));
        var subVisWidthPx = subWidthPx - shadowPx * 2;
        var subVisHeightPx = subHeightPx - shadowPx * 2;

        int rowTopPx;
        try
        {
            var relY = row.IsLoaded ? row.TranslatePoint(new Point(0, 0), menu).Y : 0;
            rowTopPx = menuRect.Top + (int)Math.Round(relY * scale);
        }
        catch (InvalidOperationException)
        {
            rowTopPx = menuRect.Top;
        }

        var screen = WindowEffects.MonitorAt(new Point((menuRect.Left + menuRect.Right) / 2.0, rowTopPx));
        var work = screen.WorkArea;

        var leftVisPx = menuVisLeft - subVisWidthPx - gapPx;
        if (leftVisPx < work.X + 4)
        {
            leftVisPx = menuVisRight + gapPx;
        }

        var minTop = (int)Math.Round(work.Y + 4 * scale);
        var maxTop = Math.Max(minTop, (int)Math.Round(work.Y + work.Height - 4 * scale) - subVisHeightPx);
        var topVisPx = Math.Clamp(rowTopPx - (int)Math.Round(5 * scale), minTop, maxTop);

        NativeMethods.SetWindowPos(
            subHandle,
            IntPtr.Zero,
            leftVisPx - shadowPx,
            topVisPx - shadowPx,
            0,
            0,
            NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
    }

    private static double DpiScale(Visual visual) => VisualTreeHelper.GetDpi(visual).DpiScaleX;
}
