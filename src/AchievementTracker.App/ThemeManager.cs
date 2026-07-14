using System.Windows;
using System.Windows.Media;

namespace AchievementTracker.App;

public static class ThemeManager
{
    public const string DefaultAccent = "#F28C28";
    public const string DefaultBackground = "#121214";
    public const int MinUiScalePercent = 100;
    public const int MaxUiScalePercent = 175;

    /// <summary>Swaps the app-wide UiScaleTransform; 100 = standard size.</summary>
    public static void ApplyUiScale(int percent)
    {
        var factor = Math.Clamp(percent, MinUiScalePercent, MaxUiScalePercent) / 100.0;
        var transform = new ScaleTransform(factor, factor);
        transform.Freeze();
        Application.Current.Resources["UiScaleTransform"] = transform;
    }

    /// <summary>Swaps the app-wide Accent brush. Returns false for an unparseable colour.</summary>
    public static bool TryApplyAccent(string? hex)
    {
        try
        {
            SetBrush("Accent", ParseColor(hex, DefaultAccent));
            NativeTitleBar.ApplyToOpenWindows();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Swaps the app-wide background palette. The given colour becomes the
    /// window background; panel, item, control, and border shades are derived
    /// by progressively lightening it, so any dark base colour works.
    /// </summary>
    public static bool TryApplyBackground(string? hex)
    {
        try
        {
            var baseColor = ParseColor(hex, DefaultBackground);
            SetBrush("BgDark", baseColor);
            SetBrush("BgPanel", Lighten(baseColor, 9));
            SetBrush("BgItem", Lighten(baseColor, 19));
            SetBrush("BgControl", Lighten(baseColor, 30));
            SetBrush("BorderMuted", Lighten(baseColor, 48));
            NativeTitleBar.ApplyToOpenWindows();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static Color ParseColor(string? hex, string fallback) =>
        (Color)ColorConverter.ConvertFromString(string.IsNullOrWhiteSpace(hex) ? fallback : hex.Trim());

    private static void SetBrush(string key, Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        Application.Current.Resources[key] = brush;
    }

    private static Color Lighten(Color c, byte amount) => Color.FromRgb(
        (byte)Math.Min(255, c.R + amount),
        (byte)Math.Min(255, c.G + amount),
        (byte)Math.Min(255, c.B + amount));
}
