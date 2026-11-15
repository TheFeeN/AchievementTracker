using System.Globalization;
using System.Windows.Media;

namespace AchievementTracker.App;

/// <summary>
/// WCAG contrast validation for owner-chosen theme colours (M-08). Since 0.54.30 the text
/// palette FOLLOWS the background by the brightness rule (light text on a dark base, dark
/// text on a light one), so what this refuses is the band in the middle where neither text
/// colour reads, and an accent that cannot be read as link text even after the rule deepens
/// it. A proposed background/accent pair is validated against the same shade derivation
/// <see cref="ThemeManager"/> applies; failures return a user-facing explanation with the
/// measured ratio (owner decision: reject and explain, never auto-adjust). Unparseable
/// values return the parse message so the Save paths have one gate for both problems.
/// </summary>
public static class ThemeContrast
{
    /// <summary>The dark palette's text, mirroring App.xaml's TextPrimary literal — a check pins them together.</summary>
    public static readonly Color TextPrimary = ThemeManager.DarkTextPrimary;

    public const double BodyTextMinimum = 4.5; // WCAG AA body text
    public const double AccentMinimum = 3.0;   // WCAG AA large-text/component floor
    public const double MutedMinimum = 3.0;    // UIX-14 / D20: muted text is adjusted up to this

    /// <summary>
    /// Returns null when the pair themes readably, otherwise the message Settings shows.
    /// Body text is checked on the base background and every lightened shade text sits on;
    /// the accent is checked where it renders as text (panel and item surfaces).
    /// </summary>
    public static string? Validate(string? backgroundHex, string? accentHex)
    {
        var background = ThemeManager.TryParseThemeColor(backgroundHex, ThemeManager.DefaultBackground);
        if (background is null)
            return "That background colour isn't a valid hex colour (e.g. #121214).";
        var accent = ThemeManager.TryParseThemeColor(accentHex, ThemeManager.DefaultAccent);
        if (accent is null)
            return "That accent colour isn't a valid hex colour (e.g. #F28C28).";
        // UIX-14 / D20 (A): an 8-digit colour with transparency used to be accepted and painted
        // the app see-through or washed out.
        if (background.Value.A != 255)
            return "That background colour is see-through. Use a 6-digit hex colour (e.g. #121214).";
        if (accent.Value.A != 255)
            return "That accent colour is see-through. Use a 6-digit hex colour (e.g. #F28C28).";

        var light = ThemeManager.IsLight(background.Value);
        var text = light ? ThemeManager.LightTextPrimary : ThemeManager.DarkTextPrimary;
        var surfaces = new (string Name, Color Colour)[]
        {
            ("window background", background.Value),
            ("panel shade", ThemeManager.Shade(background.Value, ThemeManager.PanelLighten, light)),
            ("item shade", ThemeManager.Shade(background.Value, ThemeManager.ItemLighten, light)),
            ("control shade", ThemeManager.Shade(background.Value, ThemeManager.ControlLighten, light)),
        };
        foreach (var (name, colour) in surfaces)
        {
            var ratio = ContrastRatio(text, colour);
            if (ratio < BodyTextMinimum)
            {
                return "That background is too close to the middle for the app's text: contrast " +
                    $"{Format(ratio)}:1 against the {name} where {Format(BodyTextMinimum)}:1 " +
                    "is needed. Pick a clearly darker or clearly lighter colour.";
            }
        }

        // The accent is judged as the palette will paint it: deepened on a light base.
        var painted = ThemeManager.AccentFor(accent.Value, surfaces[1].Colour, light);
        foreach (var (name, colour) in surfaces[1..3])
        {
            var ratio = ContrastRatio(painted, colour);
            if (ratio < AccentMinimum)
            {
                return "That accent doesn't stand out enough to read as link text: contrast " +
                    $"{Format(ratio)}:1 against the {name} where {Format(AccentMinimum)}:1 " +
                    "is needed. Pick a brighter accent.";
            }
        }
        return null;
    }

    /// <summary>WCAG 2.x relative luminance (sRGB linearised, 0 = black, 1 = white).</summary>
    public static double RelativeLuminance(Color colour)
    {
        return (0.2126 * Channel(colour.R)) + (0.7152 * Channel(colour.G)) + (0.0722 * Channel(colour.B));

        static double Channel(byte value)
        {
            var srgb = value / 255.0;
            return srgb <= 0.04045 ? srgb / 12.92 : Math.Pow((srgb + 0.055) / 1.055, 2.4);
        }
    }

    /// <summary>WCAG contrast ratio, 1:1 (identical) to 21:1 (black on white). Symmetric.</summary>
    public static double ContrastRatio(Color first, Color second)
    {
        var lighter = Math.Max(RelativeLuminance(first), RelativeLuminance(second));
        var darker = Math.Min(RelativeLuminance(first), RelativeLuminance(second));
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static string Format(double ratio) => ratio.ToString("0.0", CultureInfo.CurrentCulture);
}
