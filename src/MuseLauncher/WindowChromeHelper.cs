using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace MuseLauncher;

/// <summary>让系统标题栏跟随应用主题，避免深色界面顶着一条白色标题栏。</summary>
internal static class WindowChromeHelper
{
    private const int DwmwaUseImmersiveDarkModeLegacy = 19;
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaBorderColor = 34;
    private const int DwmwaCaptionColor = 35;
    private const int DwmwaTextColor = 36;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    public static void Apply(Window window, ThemePalette palette)
    {
        void ApplyNow()
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            var dark = palette.IsDark ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeLegacy, ref dark, sizeof(int));
            SetColor(hwnd, DwmwaCaptionColor, palette.WindowBg);
            SetColor(hwnd, DwmwaTextColor, palette.Foreground);
            SetColor(hwnd, DwmwaBorderColor, palette.BorderBrush);
        }

        if (new WindowInteropHelper(window).Handle != IntPtr.Zero) ApplyNow();
        else window.SourceInitialized += (_, _) => ApplyNow();
    }

    private static void SetColor(IntPtr hwnd, int attribute, Brush brush)
    {
        if (brush is not SolidColorBrush solid) return;
        var c = solid.Color;
        var colorRef = c.R | (c.G << 8) | (c.B << 16);
        _ = DwmSetWindowAttribute(hwnd, attribute, ref colorRef, sizeof(int));
    }
}
