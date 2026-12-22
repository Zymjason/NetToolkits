using System;
using System.Runtime.InteropServices;

namespace NetToolkits.Modules.NetMoniter.Native;

/// <summary>
/// Paints the native window frame (title bar, border) to match the current theme. Silently falls
/// back on Windows builds that do not support the attributes.
/// </summary>
internal static class WindowTheme
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1 = 19;
    private const int DWMWA_CAPTION_COLOR = 35;
    private const int DWMWA_TEXT_COLOR = 36;
    private const int DWMWA_BORDER_COLOR = 34;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private static int ToColorRef(uint rgb) => (int)(0x00FF0000u & (rgb & 0xFF) << 16 | 0x0000FF00u & rgb & 0xFF00 | 0x000000FFu & (rgb >> 16));

    public static void ApplyDark(IntPtr hwnd, bool dark)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            int on = dark ? 1 : 0;
            if (DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref on, sizeof(int)) != 0)
            {
                DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1, ref on, sizeof(int));
            }

            uint captionRgb = dark ? 0x0B1120u : 0xFFFFFFu;
            uint textRgb = dark ? 0xE6EDF7u : 0x16203Au;
            uint borderRgb = dark ? 0x1F2C49u : 0xD9E0ECu;

            int caption = ToColorRef(captionRgb);
            int text = ToColorRef(textRgb);
            int border = ToColorRef(borderRgb);
            DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref caption, sizeof(int));
            DwmSetWindowAttribute(hwnd, DWMWA_TEXT_COLOR, ref text, sizeof(int));
            DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref border, sizeof(int));
        }
        catch
        {
            // Older Windows builds simply keep the default frame.
        }
    }
}
