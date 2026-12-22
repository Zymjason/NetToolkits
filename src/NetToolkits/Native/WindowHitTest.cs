using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace NetToolkits.Native;

/// <summary>
/// Borderless-window support: lets Windows treat the custom title bar as a caption (drag, double
/// click to maximize, Aero Snap) and the window edges as a resize frame, while WPF draws everything.
/// </summary>
internal static class WindowHitTest
{
    private const int WM_NCHITTEST = 0x0084;
    private const int WM_GETMINMAXINFO = 0x0024;
    private const int WM_SETTINGCHANGE = 0x001A;

    private const int HTCLIENT = 1;
    private const int HTCAPTION = 2;
    private const int HTLEFT = 10;
    private const int HTRIGHT = 11;
    private const int HTTOP = 12;
    private const int HTTOPLEFT = 13;
    private const int HTTOPRIGHT = 14;
    private const int HTBOTTOM = 16;
    private const int HTBOTTOMLEFT = 17;
    private const int HTBOTTOMRIGHT = 18;
    private const int HTMINBUTTON = 8;
    private const int HTMAXBUTTON = 9;
    private const int HTCLOSE = 20;

    private const int ResizeBorder = 6;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public int dwFlags;
    }

    /// <summary>Registers the message hook on a window and returns the source for removal.</summary>
    public static HwndSource? Attach(Window window, Func<Point, double> titleBarHeight)
    {
        var helper = new WindowInteropHelper(window);
        IntPtr handle = helper.Handle;
        if (handle == IntPtr.Zero)
        {
            handle = helper.EnsureHandle();
        }
        HwndSource? source = HwndSource.FromHwnd(handle);
        if (source == null) return null;

        source.AddHook((IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            switch (msg)
            {
                case WM_NCHITTEST:
                {
                    if (window.WindowState == WindowState.Maximized && !window.ResizeMode.Equals(ResizeMode.NoResize))
                    {
                        // Still allow the edges to resize while maximized (docking gestures).
                    }
                    handled = true;
                    return new IntPtr(HitTest(window, titleBarHeight));
                }
                case WM_GETMINMAXINFO:
                {
                    if (window.WindowStyle == WindowStyle.None)
                    {
                        var info = Marshal.PtrToStructure<MINMAXINFO>(lParam);
                        IntPtr monitor = MonitorFromWindow(hwnd, 2 /* MONITOR_DEFAULTTONEAREST */);
                        var monitorInfo = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                        if (GetMonitorInfo(monitor, ref monitorInfo))
                        {
                            var work = monitorInfo.rcWork;
                            var full = monitorInfo.rcMonitor;
                            info.ptMaxPosition.X = work.Left - full.Left;
                            info.ptMaxPosition.Y = work.Top - full.Top;
                            info.ptMaxSize.X = work.Right - work.Left;
                            info.ptMaxSize.Y = work.Bottom - work.Top;
                            Marshal.StructureToPtr(info, lParam, true);
                            handled = true;
                        }
                    }
                    return IntPtr.Zero;
                }
            }
            return IntPtr.Zero;
        });
        return source;
    }

    private static int HitTest(Window window, Func<Point, double> titleBarHeight)
    {
        if (!GetCursorPos(out POINT cursor)) return HTCLIENT;
        GetWindowRect(new WindowInteropHelper(window).Handle, out RECT rect);

        // Convert physical pixels to WPF device-independent units for the title bar comparison.
        var source = PresentationSource.FromVisual(window);
        double scaleX = source?.CompositionTarget?.TransformFromDevice.M11 ?? 1;
        double scaleY = source?.CompositionTarget?.TransformFromDevice.M22 ?? 1;

        int x = cursor.X - rect.Left;
        int y = cursor.Y - rect.Top;
        int width = rect.Right - rect.Left;
        int height = rect.Bottom - rect.Top;

        if (window.ResizeMode != ResizeMode.NoResize && window.WindowState == WindowState.Normal)
        {
            bool left = x <= ResizeBorder;
            bool right = x >= width - ResizeBorder;
            bool top = y <= ResizeBorder;
            bool bottom = y >= height - ResizeBorder;
            if (top && left) return HTTOPLEFT;
            if (top && right) return HTTOPRIGHT;
            if (bottom && left) return HTBOTTOMLEFT;
            if (bottom && right) return HTBOTTOMRIGHT;
            if (left) return HTLEFT;
            if (right) return HTRIGHT;
            if (top) return HTTOP;
            if (bottom) return HTBOTTOM;
        }

        double caption = titleBarHeight(new Point(x * scaleX, y * scaleY));
        if (caption > 0 && y * scaleY <= caption && !IsOverInteractiveChild(window, new Point(x * scaleX, y * scaleY)))
        {
            return HTCAPTION;
        }
        return HTCLIENT;
    }

    /// <summary>
    /// Buttons and tabs inside the caption strip must stay clickable, so anything that hit-tests to
    /// a ButtonBase (or one of its children) is reported as client area instead of caption.
    /// </summary>
    private static bool IsOverInteractiveChild(Window window, Point pointInWindow)
    {
        try
        {
            var element = window.InputHitTest(pointInWindow) as DependencyObject;
            while (element != null)
            {
                if (element is System.Windows.Controls.Primitives.ButtonBase) return true;
                if (element is System.Windows.FrameworkElement fe && fe.Name == "TitleBar") return false;
                element = System.Windows.Media.VisualTreeHelper.GetParent(element);
            }
        }
        catch
        {
        }
        return false;
    }

    /// <summary>Raised when Windows broadcasts a settings change (theme, DPI, fonts).</summary>
    public static HwndSource? HookSettingChange(Window window, Action onChanged)
    {
        var helper = new WindowInteropHelper(window);
        IntPtr handle = helper.Handle;
        if (handle == IntPtr.Zero) handle = helper.EnsureHandle();
        HwndSource? source = HwndSource.FromHwnd(handle);
        source?.AddHook((IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            if (msg == WM_SETTINGCHANGE)
            {
                onChanged();
            }
            return IntPtr.Zero;
        });
        return source;
    }
}
