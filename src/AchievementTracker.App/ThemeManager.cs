using System.Windows;
using System.Windows.Media;
using AchievementTracker.Core.Storage;

namespace AchievementTracker.App;

public static class ThemeManager
{
    public const string DefaultAccent = "#F28C28";
    public const string DefaultBackground = "#121214";

    // The shade steps the background palette derives from its base colour: ADDED on a dark
    // base, SUBTRACTED on a light one (the brightness rule, 0.54.30). ThemeContrast validates
    // text readability against the same derivation, so the two must never drift apart.
    public const byte PanelLighten = 9;
    public const byte ItemLighten = 19;
    public const byte ControlLighten = 30;
    public const byte BorderLighten = 48;

    /// <summary>
    /// THE BRIGHTNESS RULE (owner decision, 5 September 2026: "Brightness rule", over a separate
    /// light/dark switch). One background colour decides everything: below this relative
    /// luminance it is a dark palette (surfaces lighten step by step, light text, exactly the
    /// app as it always was); above it, a light palette (surfaces DARKEN step by step, text
    /// goes dark, and the accent and status colours deepen so they still read on a pale
    /// surface). The band around the threshold where neither text colour reaches 4.5:1 is
    /// what <see cref="ThemeContrast"/> refuses. His words on why: "if anyone else was to use
    /// this and wants to use it in 'light' mode, then they would not be able to read any of
    /// the text."
    /// </summary>
    public const double LightThreshold = 0.18;

    // The two text pairs. The dark pair is the app's original palette (App.xaml's literals);
    // the light pair was chosen from the owner-approved mock of 5 September 2026.
    public static readonly Color DarkTextPrimary = Color.FromRgb(0xE9, 0xF0, 0xF4);
    public static readonly Color DarkTextMuted = Color.FromRgb(0x8F, 0x98, 0xA0);
    public static readonly Color LightTextPrimary = Color.FromRgb(0x14, 0x17, 0x1A);
    public static readonly Color LightTextMuted = Color.FromRgb(0x5C, 0x66, 0x70);

    // Status colours that would wash out on a light surface, each with its deepened twin.
    public static readonly Color DarkUnlockGreen = Color.FromRgb(0xA4, 0xD0, 0x07);
    public static readonly Color LightUnlockGreen = Color.FromRgb(0x5F, 0x8A, 0x00);
    public static readonly Color DarkRareGold = Color.FromRgb(0xFF, 0xD7, 0x00);
    public static readonly Color LightRareGold = Color.FromRgb(0x9A, 0x7B, 0x00);
    public static readonly Color DarkPlayingGreen = Color.FromRgb(0x3F, 0xB9, 0x50);
    public static readonly Color LightPlayingGreen = Color.FromRgb(0x1F, 0x8A, 0x3B);
    public static readonly Color DarkWarningAmber = Color.FromRgb(0xE8, 0xA3, 0x3D);
    public static readonly Color LightWarningAmber = Color.FromRgb(0x9A, 0x5B, 0x00);
    public static readonly Color DarkTextError = Color.FromRgb(0xFF, 0x8A, 0x8A);
    public static readonly Color LightTextError = Color.FromRgb(0xB3, 0x26, 0x1E);

    /// <summary>
    /// On a light palette the accent is deepened in these steps until it clears
    /// <see cref="ThemeContrast.AccentMinimum"/> against the panel shade (his pick, 5 September
    /// 2026: "Deepen it"), so a bright accent chosen on the dark palette stays readable as
    /// link text on the light one. Untouched on a dark palette.
    /// </summary>
    public const byte AccentDeepenStep = 16;
    public const int AccentDeepenMaxSteps = 12;

    private static Color _background = Color.FromRgb(0x12, 0x12, 0x14);
    private static Color _accent = Color.FromRgb(0xF2, 0x8C, 0x28);

    public static bool IsLight(Color background) =>
        ThemeContrast.RelativeLuminance(background) > LightThreshold;

    /// <summary>Lighten on a dark palette, darken on a light one: the one shade operation.</summary>
    public static Color Shade(Color c, byte amount, bool light) =>
        light ? Darken(c, amount) : Lighten(c, amount);

    /// <summary>
    /// The muted text as the palette will paint it (code review UIX-14, owner decision D20 (A),
    /// 15 November 2026): moved away from the background (darker on a light palette, lighter
    /// on a dark one) in <see cref="AccentDeepenStep"/> steps until it clears
    /// <see cref="ThemeContrast.MutedMinimum"/> against the control shade, the hardest surface it
    /// sits on. The gate used to judge only the primary text, so a mid-light theme left every
    /// description, timestamp and hint at about 2:1. Both default palettes already clear it.
    /// </summary>
    public static Color MutedFor(Color muted, Color control, bool light)
    {
        var adjusted = muted;
        for (var step = 0; step < AccentDeepenMaxSteps
             && ThemeContrast.ContrastRatio(adjusted, control) < ThemeContrast.MutedMinimum; step++)
        {
            adjusted = light ? Darken(adjusted, AccentDeepenStep) : Lighten(adjusted, AccentDeepenStep);
        }
        return adjusted;
    }

    /// <summary>The accent as the palette will actually paint it (see <see cref="AccentDeepenStep"/>).</summary>
    public static Color AccentFor(Color accent, Color panel, bool light)
    {
        if (!light) return accent;
        var deepened = accent;
        for (var step = 0; step < AccentDeepenMaxSteps
             && ThemeContrast.ContrastRatio(deepened, panel) < ThemeContrast.AccentMinimum; step++)
        {
            deepened = Darken(deepened, AccentDeepenStep);
        }
        return deepened;
    }

    /// <summary>
    /// Every brush the theme paints, derived from one background and one accent by the
    /// brightness rule. Pure, so the checks can pin the whole palette without a WPF
    /// Application; <see cref="TryApplyBackground"/> and <see cref="TryApplyAccent"/> both
    /// apply the result of this.
    /// </summary>
    public static ThemePalette Derive(Color background, Color chosenAccent)
    {
        var light = IsLight(background);
        var panel = Shade(background, PanelLighten, light);
        var accent = AccentFor(chosenAccent, panel, light);
        return new ThemePalette(
            light,
            BgDark: background,
            BgPanel: panel,
            BgItem: Shade(background, ItemLighten, light),
            BgControl: Shade(background, ControlLighten, light),
            BorderMuted: Shade(background, BorderLighten, light),
            TextPrimary: light ? LightTextPrimary : DarkTextPrimary,
            TextMuted: MutedFor(light ? LightTextMuted : DarkTextMuted,
                Shade(background, ControlLighten, light), light),
            Accent: accent,
            AccentProgressNew: Lighten(accent, NewProgressLighten),
            AccentVivid: Saturate(accent, VividSaturation, -VividDarken),
            AccentMuted: Saturate(accent, MutedSaturation, MutedLighten),
            AccentSelection: Alpha(accent, SelectionAlpha),
            UnlockGreen: light ? LightUnlockGreen : DarkUnlockGreen,
            RareGold: light ? LightRareGold : DarkRareGold,
            PlayingGreen: light ? LightPlayingGreen : DarkPlayingGreen,
            WarningAmber: light ? LightWarningAmber : DarkWarningAmber,
            TextError: light ? LightTextError : DarkTextError,
            AccentHover: Alpha(accent, HoverAlpha),
            Scrim: Alpha(background, ScrimAlpha),
            CardArtVeil: Alpha(light ? Colors.White : Colors.Black, CardArtVeilAlpha));
    }

    /// <summary>
    /// The palette as currently applied. For callers that need to know whether a change
    /// happened rather than what it is: the recap card is a bitmap painted under the palette
    /// of the moment, so it must be re-drawn by hand when the saved colours change (0.54.34).
    /// </summary>
    public static ThemePalette Current => Derive(_background, _accent);

    private static void Apply(ThemePalette palette)
    {
        SetBrush("BgDark", palette.BgDark);
        SetBrush("BgPanel", palette.BgPanel);
        SetBrush("BgItem", palette.BgItem);
        SetBrush("BgControl", palette.BgControl);
        SetBrush("BorderMuted", palette.BorderMuted);
        SetBrush("TextPrimary", palette.TextPrimary);
        SetBrush("TextMuted", palette.TextMuted);
        SetBrush("Accent", palette.Accent);
        SetBrush("AccentProgressNew", palette.AccentProgressNew);
        SetBrush("AccentVivid", palette.AccentVivid);
        SetBrush("AccentMuted", palette.AccentMuted);
        // The selected game row's fill (owner request, 15 August 2026: the selection was
        // Windows' blue and should be the app's accent). Derived, not a fixed alpha on the
        // element: putting Opacity on the row Border would fade its TEXT too, and a custom
        // accent must carry through here exactly as it does everywhere else.
        SetBrush("AccentSelection", palette.AccentSelection);
        SetBrush("UnlockGreen", palette.UnlockGreen);
        SetBrush("RareGold", palette.RareGold);
        SetBrush("PlayingGreen", palette.PlayingGreen);
        SetBrush("WarningAmber", palette.WarningAmber);
        SetBrush("TextError", palette.TextError);
        SetBrush("AccentHover", palette.AccentHover);
        SetBrush("Scrim", palette.Scrim);
        SetBrush("CardArtVeil", palette.CardArtVeil);
        NativeTitleBar.ApplyToOpenWindows();
    }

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

    /// <summary>The lighter accent tint behind a checked chip (0.54.31; was a literal #1FF28C28).</summary>
    public const byte HoverAlpha = 31;

    /// <summary>
    /// The veil over an unconfigured platform's pane (0.54.31; was a literal #D0121214): the
    /// window background at this alpha, so a light palette gets a light veil rather than a
    /// dark slab.
    /// </summary>
    public const byte ScrimAlpha = 208;

    /// <summary>
    /// The veil over the recap card's blurred art backdrop (0.54.34; was a literal #A6000000
    /// on the template). Black on a dark palette exactly as before, white on a light one, so
    /// the art panel is the card's own shade rather than a dark strip on a light card (owner
    /// decision, 5 September 2026: a dark background gives a dark card, a light one a light card).
    /// </summary>
    public const byte CardArtVeilAlpha = 166;

    /// <summary>Swaps the app-wide Accent brush. Returns false for an unparseable colour.</summary>
    public static bool TryApplyAccent(string? hex)
    {
        try
        {
            _accent = ParseColor(hex, DefaultAccent);
            Apply(Derive(_background, _accent));
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Swaps the app-wide palette from a background colour. The colour becomes the window
    /// background; every other brush follows by the brightness rule (<see cref="Derive"/>),
    /// so ANY base colour works: a dark one lightens into panels and light text, a light
    /// one darkens into panels and dark text. Both entry points apply the whole palette, so
    /// their order no longer matters.
    /// </summary>
    public static bool TryApplyBackground(string? hex)
    {
        try
        {
            _background = ParseColor(hex, DefaultBackground);
            Apply(Derive(_background, _accent));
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

    public static Color Darken(Color c, byte amount) => Color.FromRgb(
        (byte)Math.Max(0, c.R - amount),
        (byte)Math.Max(0, c.G - amount),
        (byte)Math.Max(0, c.B - amount));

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
