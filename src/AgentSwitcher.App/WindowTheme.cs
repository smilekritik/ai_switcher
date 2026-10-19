using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace AgentSwitcher.App;

internal static class WindowTheme
{
    private const int DwmUseImmersiveDarkMode = 20;

    public static void Attach(Window window) => window.SourceInitialized += (_, _) => Apply(window);

    public static void Apply(Window window)
    {
        if (PresentationSource.FromVisual(window) is not HwndSource source) return;
        var dark = IsDarkTheme() ? 1 : 0;
        _ = DwmSetWindowAttribute(source.Handle, DwmUseImmersiveDarkMode, ref dark, sizeof(int));
    }

    private static bool IsDarkTheme()
    {
        if (Application.Current.TryFindResource("WindowBrush") is not SolidColorBrush brush) return true;
        var color = brush.Color;
        return (color.R * 299 + color.G * 587 + color.B * 114) / 1000 < 128;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
