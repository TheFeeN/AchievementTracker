using System.Windows.Media;

namespace AchievementTracker.App;

/// <summary>
/// Every brush the theme paints, as <see cref="ThemeManager.Derive"/> computes it from one
/// background and one accent by the brightness rule (0.54.30). A record rather than a bag of
/// resource writes so the checks can pin a whole palette, dark and light, headlessly.
/// </summary>
public sealed record ThemePalette(
    bool IsLight,
    Color BgDark,
    Color BgPanel,
    Color BgItem,
    Color BgControl,
    Color BorderMuted,
    Color TextPrimary,
    Color TextMuted,
    Color Accent,
    Color AccentProgressNew,
    Color AccentVivid,
    Color AccentMuted,
    Color AccentSelection,
    Color UnlockGreen,
    Color RareGold,
    Color PlayingGreen,
    Color WarningAmber,
    Color TextError,
    Color AccentHover,
    Color Scrim,
    Color CardArtVeil);
