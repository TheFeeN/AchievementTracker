using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace AchievementTracker.App;

/// <summary>
/// Keeps the native Windows caption controls while matching the caption and
/// border colours to the app's current theme, dark or light (UIX-15).
/// </summary>
internal static class NativeTitleBar
{
    private const int UseImmersiveDarkModeBefore20H1 = 19;
    private const int UseImmersiveDarkMode = 20;
    private const int BorderColor = 34;
    private const int CaptionColor = 35;
    private const int TextColor = 36;

    public static void ApplyWhenReady(Window window)
    {
        if (new WindowInteropHelper(window).Handle != IntPtr.Zero)
        {
            Apply(window);
            return;
        }

        window.SourceInitialized += (_, _) => Apply(window);
    }

    public static void ApplyToOpenWindows()
    {
        if (Application.Current is null) return;
        foreach (Window window in Application.Current.Windows)
        {
            if (window.WindowStyle != WindowStyle.None)
                ApplyWhenReady(window);
        }
    }

    private static void Apply(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;

        // Code review UIX-15 (easy item 50, 15 November 2026): dark mode follows the palette.
        // Always on, a light palette got white minimise/maximise/close glyphs on a light caption.
        var enabled = DarkModeFlag(ResourceColor("BgDark", Color.FromRgb(0x12, 0x12, 0x14)));
        if (DwmSetWindowAttribute(handle, UseImmersiveDarkMode, ref enabled, sizeof(int)) < 0)
        {
            _ = DwmSetWindowAttribute(
                handle, UseImmersiveDarkModeBefore20H1, ref enabled, sizeof(int));
        }

        var caption = ToColorRef(ResourceColor("BgDark", Color.FromRgb(0x12, 0x12, 0x14)));
        var text = ToColorRef(ResourceColor("TextPrimary", Colors.White));
        var border = ToColorRef(ResourceColor("Accent", Color.FromRgb(0xF2, 0x8C, 0x28)));
        _ = DwmSetWindowAttribute(handle, CaptionColor, ref caption, sizeof(int));
        _ = DwmSetWindowAttribute(handle, TextColor, ref text, sizeof(int));
        _ = DwmSetWindowAttribute(handle, BorderColor, ref border, sizeof(int));
    }

    /// <summary>The immersive dark-mode value for a caption of this colour: 1 on a dark
    /// palette, 0 on a light one (UIX-15), by the palette's own brightness rule.</summary>
    internal static int DarkModeFlag(Color caption) => ThemeManager.IsLight(caption) ? 0 : 1;

    private static Color ResourceColor(string key, Color fallback) =>
        Application.Current?.TryFindResource(key) is SolidColorBrush brush ? brush.Color : fallback;

    // DWM expects COLORREF (0x00BBGGRR), not WPF's ARGB ordering.
    private static int ToColorRef(Color color) =>
        color.R | (color.G << 8) | (color.B << 16);

    // Restrict the native library lookup to System32 — dwmapi.dll is a Windows
    // system DLL, so this removes an avoidable DLL-search-path risk (CA5392, D-L01).
    [DllImport("dwmapi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int DwmSetWindowAttribute(
        IntPtr windowHandle, int attribute, ref int value, int valueSize);
}
