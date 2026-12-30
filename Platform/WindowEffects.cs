using System;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace CodexBar.Windows.Platform;

/// Native window helpers: Mica for Settings, tool-window styling and monitor metrics. Menus draw their own
/// material (`FlyoutSurface`) because DWM corners are smaller than the Mac menu's.
public static class WindowEffects
{
    public static bool SupportsSystemBackdrop => Environment.OSVersion.Version.Build >= 22621;

    /// Acrylic glass opacity percentage (10..95), synced from AppSettings.
    public static int PanelOpacityPercent { get; set; } = 30;

    public static void ApplyMica(Window window, bool dark)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }
        var darkMode = dark ? 1 : 0;
        NativeMethods.DwmSetWindowAttribute(handle, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));
        if (!SupportsSystemBackdrop)
        {
            return;
        }
        if (HwndSource.FromHwnd(handle) is { CompositionTarget: { } target })
        {
            target.BackgroundColor = Colors.Transparent;
        }
        var margins = new NativeMethods.MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        NativeMethods.DwmExtendFrameIntoClientArea(handle, ref margins);
        var mica = 2;
        NativeMethods.DwmSetWindowAttribute(handle, NativeMethods.DWMWA_SYSTEMBACKDROP_TYPE, ref mica, sizeof(int));
    }

    /// Applies real-time Acrylic blur-behind + native Win11 rounded corners & shadow.
    /// Uses `SetWindowCompositionAttribute(ACCENT_ENABLE_ACRYLICBLURBEHIND)` so acrylic stays active
    /// immediately on tray-icon open and on non-activated submenus (never falling back to opaque gray).
    public static void ApplyAcrylic(Window window, bool dark)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }
        var darkMode = dark ? 1 : 0;
        NativeMethods.DwmSetWindowAttribute(handle, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));
        if (!SupportsSystemBackdrop)
        {
            return;
        }
        var round = NativeMethods.DWMWCP_ROUND;
        NativeMethods.DwmSetWindowAttribute(handle, NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
        // Remove the default dark DWM window border around borderless flyouts.
        var noBorder = unchecked((int)0xFFFFFFFE);
        NativeMethods.DwmSetWindowAttribute(handle, NativeMethods.DWMWA_BORDER_COLOR, ref noBorder, sizeof(int));
        if (HwndSource.FromHwnd(handle) is { CompositionTarget: { } target })
        {
            target.BackgroundColor = Colors.Transparent;
        }
        var margins = new NativeMethods.MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        NativeMethods.DwmExtendFrameIntoClientArea(handle, ref margins);

        // ABGR color for Acrylic tint with user-configured opacity.
        var alpha = (uint)Math.Clamp((int)Math.Round(Math.Clamp(PanelOpacityPercent, 5, 98) / 100.0 * 255.0), 1, 255);
        var tint = (alpha << 24) | (dark ? 0x001E1E20u : 0x00FAF8F8u);
        var accent = new NativeMethods.ACCENT_POLICY
        {
            AccentState = NativeMethods.ACCENT_ENABLE_ACRYLICBLURBEHIND,
            AccentFlags = 2,
            GradientColor = tint,
            AnimationId = 0,
        };
        var size = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.ACCENT_POLICY>();
        var ptr = System.Runtime.InteropServices.Marshal.AllocHGlobal(size);
        try
        {
            System.Runtime.InteropServices.Marshal.StructureToPtr(accent, ptr, false);
            var data = new NativeMethods.WINDOWCOMPOSITIONATTRIBDATA
            {
                Attribute = NativeMethods.WCA_ACCENT_POLICY,
                Data = ptr,
                SizeOfData = size,
            };
            NativeMethods.SetWindowCompositionAttribute(handle, ref data);
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.FreeHGlobal(ptr);
        }
    }

    /// Applies native Win11 Acrylic glass + rounded corners to a WPF Popup's HWND (must have zero outer margin).
    public static void ApplyAcrylicToPopup(System.Windows.Controls.Primitives.Popup popup, bool dark)
    {
        if (!SupportsSystemBackdrop || popup.Child == null)
        {
            return;
        }
        if (PresentationSource.FromVisual(popup.Child) is not HwndSource source || source.Handle == IntPtr.Zero)
        {
            return;
        }
        var handle = source.Handle;
        var darkMode = dark ? 1 : 0;
        NativeMethods.DwmSetWindowAttribute(handle, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));
        var round = NativeMethods.DWMWCP_ROUND;
        NativeMethods.DwmSetWindowAttribute(handle, NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
        var noBorder = unchecked((int)0xFFFFFFFE);
        NativeMethods.DwmSetWindowAttribute(handle, NativeMethods.DWMWA_BORDER_COLOR, ref noBorder, sizeof(int));
        if (source.CompositionTarget != null)
        {
            source.CompositionTarget.BackgroundColor = Colors.Transparent;
        }
        var margins = new NativeMethods.MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        NativeMethods.DwmExtendFrameIntoClientArea(handle, ref margins);

        // Slightly denser than main flyout so overlay text stays crisp while showing real Acrylic blur behind.
        var pct = Math.Clamp(PanelOpacityPercent + 28, 42, 78);
        var alpha = (uint)Math.Clamp((int)Math.Round(pct / 100.0 * 255.0), 1, 255);
        var tint = (alpha << 24) | (dark ? 0x001E1E22u : 0x00FAFAFCu);
        var accent = new NativeMethods.ACCENT_POLICY
        {
            AccentState = NativeMethods.ACCENT_ENABLE_ACRYLICBLURBEHIND,
            AccentFlags = 2,
            GradientColor = tint,
            AnimationId = 0,
        };
        var size = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.ACCENT_POLICY>();
        var ptr = System.Runtime.InteropServices.Marshal.AllocHGlobal(size);
        try
        {
            System.Runtime.InteropServices.Marshal.StructureToPtr(accent, ptr, false);
            var data = new NativeMethods.WINDOWCOMPOSITIONATTRIBDATA
            {
                Attribute = NativeMethods.WCA_ACCENT_POLICY,
                Data = ptr,
                SizeOfData = size,
            };
            NativeMethods.SetWindowCompositionAttribute(handle, ref data);
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.FreeHGlobal(ptr);
        }
    }

    public static void HideFromAltTab(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        var style = NativeMethods.GetWindowLongPtr(handle, NativeMethods.GWL_EXSTYLE).ToInt64();
        style = (style | NativeMethods.WS_EX_TOOLWINDOW) & ~NativeMethods.WS_EX_APPWINDOW;
        NativeMethods.SetWindowLongPtr(handle, NativeMethods.GWL_EXSTYLE, new IntPtr(style));
    }

    /// Work area (physical pixels) and DPI scale of the monitor containing `point`.
    public static (Rect WorkArea, double Scale) MonitorAt(Point physicalPoint)
    {
        var point = new NativeMethods.POINT { X = (int)physicalPoint.X, Y = (int)physicalPoint.Y };
        var monitor = NativeMethods.MonitorFromPoint(point, 2);
        var info = new NativeMethods.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        NativeMethods.GetMonitorInfoW(monitor, ref info);
        var scale = 1.0;
        if (NativeMethods.GetDpiForMonitor(monitor, 0, out var dpiX, out _) == 0 && dpiX > 0)
        {
            scale = dpiX / 96.0;
        }
        var work = info.rcWork;
        return (new Rect(work.Left, work.Top, work.Right - work.Left, work.Bottom - work.Top), scale);
    }
}
