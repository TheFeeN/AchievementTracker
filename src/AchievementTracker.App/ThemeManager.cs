using System.Windows;
using System.Windows.Media;
using AchievementTracker.Core.Storage;

namespace AchievementTracker.App;

public static class ThemeManager
{
    public const string DefaultAccent = "#F28C28";
    public const string DefaultBackground = "#121214";

    // The lightening steps the background palette derives from its base colour.
    // ThemeContrast validates text readability against the same derivation, so the
    // two must never drift apart.
    public const byte PanelLighten = 9;
    public const byte ItemLighten = 19;
    public const byte ControlLighten = 30;
    public const byte BorderLighten = 48;

    /// <summary>Swaps the app-wide UiScaleTransform; 100 = standard size.</summary>
    public static void ApplyUiScale(int percent)
    {
        var factor = AppSettings.ClampUiScalePercent(percent) / 100.0;
        var transform = new ScaleTransform(factor, factor);
        transform.Freeze();
        Application.Current.Resources["UiScaleTransform"] = transform;
    }

    /// <summary>The brighter "new progress" bar slice derives from the accent (owner
    /// request, 26 July 2026) so custom themes keep the pairing readable.</summary>
    public const byte NewProgressLighten = 70;

    /// <summary>
    /// The recap card's ring pair (owner decision, 2 August 2026). The card needed the
    /// OPPOSITE contrast to the progress bars: there, new progress is the LIGHTER shade, but
    /// lightening desaturates, so on the ring the session's slice read as washed out beside
    /// the standing completion — *"instead of the progress circle going lighter, it needs to
    /// be more vibrant"*. So the session's arc is SATURATED and slightly deepened, and the
    /// standing completion is DESATURATED and lifted.
    /// </summary>
    /// <remarks>
    /// Derived from the accent rather than hard-coded, for the same reason
    /// <see cref="NewProgressLighten"/> is: a custom theme must keep the pairing. TheFeeN_ gave
    /// example hexes (#f27c07 vivid, #eda258 muted against the #F28C28 accent) and explicitly
    /// said not to use them literally — they are the DIRECTION, and these factors reproduce
    /// it from whatever accent is set. Deliberately NOT reusing
    /// <c>AccentProgressNew</c>: that brush is the achievement bars' contract and changing it
    /// here would repaint every progress bar in the app.
    /// </remarks>
    public const double VividSaturation = 1.35;
    public const byte VividDarken = 12;
    public const double MutedSaturation = 0.55;
    public const byte MutedLighten = 26;

    /// <summary>
    /// How strongly the accent tints a selected game row. Chosen so the row reads as clearly
    /// selected while its text keeps full contrast: a solid accent behind white text is far too
    /// loud for a list you scan.
    /// </summary>
    public const byte SelectionAlpha = 90;

    /// <summary>Swaps the app-wide Accent brush. Returns false for an unparseable colour.</summary>
    public static bool TryApplyAccent(string? hex)
    {
        try
        {
            var accent = ParseColor(hex, DefaultAccent);
            SetBrush("Accent", accent);
            SetBrush("AccentProgressNew", Lighten(accent, NewProgressLighten));
            SetBrush("AccentVivid", Saturate(accent, VividSaturation, -VividDarken));
            SetBrush("AccentMuted", Saturate(accent, MutedSaturation, MutedLighten));
            // The selected game row's fill (owner request, 15 August 2026: the selection was
            // Windows' blue and should be the app's accent). Derived, not a fixed alpha on the
            // element: putting Opacity on the row Border would fade its TEXT too, and a custom
            // accent must carry through here exactly as it does everywhere else.
            SetBrush("AccentSelection", Alpha(accent, SelectionAlpha));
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
            SetBrush("BgPanel", Lighten(baseColor, PanelLighten));
            SetBrush("BgItem", Lighten(baseColor, ItemLighten));
            SetBrush("BgControl", Lighten(baseColor, ControlLighten));
            SetBrush("BorderMuted", Lighten(baseColor, BorderLighten));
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

    /// <summary>The colour a hex value will actually theme with, or null when unparseable.
    /// Empty input falls back to the given default, matching the apply methods.</summary>
    public static Color? TryParseThemeColor(string? hex, string fallback)
    {
        try
        {
            return ParseColor(hex, fallback);
        }
        catch (FormatException)
        {
            return null;
        }
        catch (InvalidCastException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    private static void SetBrush(string key, Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        Application.Current.Resources[key] = brush;
    }

    public static Color Lighten(Color c, byte amount) => Color.FromRgb(
        (byte)Math.Min(255, c.R + amount),
        (byte)Math.Min(255, c.G + amount),
        (byte)Math.Min(255, c.B + amount));

    /// <summary>
    /// The same colour at a fixed alpha. Used for the selected row's fill, where the
    /// transparency must live in the BRUSH: setting Opacity on the row's Border would fade the
    /// text inside it too, which is the same trap the unlock glow hit on 13 August 2026.
    /// </summary>
    public static Color Alpha(Color c, byte alpha) => Color.FromArgb(alpha, c.R, c.G, c.B);

    /// <summary>
    /// Scales a colour's saturation about its own brightness, then shifts brightness.
    /// <paramref name="saturation"/> above 1 pushes each channel away from the colour's grey
    /// point (more vivid); below 1 pulls them toward it (muted). <paramref name="shift"/> is
    /// added afterwards and may be negative to deepen.
    /// </summary>
    /// <remarks>
    /// Saturation is adjusted about the pixel's own mean rather than by converting to HSL:
    /// the accent palette is a single hue at a time, the operation must be exactly
    /// reversible in feel between the vivid and muted variants, and this keeps the hue fixed
    /// by construction — an HSL round trip can drift it on near-grey inputs. A near-grey
    /// accent therefore stays near-grey in both variants, which is the honest outcome: there
    /// is no saturation to amplify.
    /// </remarks>
    public static Color Saturate(Color c, double saturation, int shift)
    {
        var grey = ((c.R * 0.299) + (c.G * 0.587) + (c.B * 0.114));
        return Color.FromRgb(Channel(c.R), Channel(c.G), Channel(c.B));

        byte Channel(byte value) =>
            (byte)Math.Clamp(grey + ((value - grey) * saturation) + shift, 0, 255);
    }
}
