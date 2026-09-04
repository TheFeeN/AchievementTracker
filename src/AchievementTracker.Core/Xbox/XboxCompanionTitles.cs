namespace AchievementTracker.Core.Xbox;

/// <summary>
/// Xbox Live titles that are COMPANION SURFACES, not games. Opening the Xbox mobile
/// app put "Now playing: Xbox App on iOS" in the banner, recorded a real session and
/// stored a recap card — "0 Achievements · Played 9 min" — occupying a history slot
/// (owner report, 7 August 2026: "it's not even a game"). Sessions on these titles
/// are dropped at the presence boundary exactly like hidden device types: no banner,
/// no session, no recap, no achievement polling. The account's online flag survives.
/// The Xbox Insider Hub joined the list on 22 August 2026 (owner report: "just an app
/// with no achievements or anything like that") after "Now playing: Xbox Insider Hub
/// on Xbox Series X" appeared in the banner with a session behind it. The Microsoft
/// Store joined on 4 September 2026 ("Now playing: Microsoft Store on Xbox Series X",
/// owner report: "another game that needs to be excluded as being tracked") — by NAME
/// only: its title id was not in any presence line the diagnostics view held at the
/// time, so add it to TitleIds when it is captured.
/// </summary>
/// <remarks>
/// Filtering is by TITLE, deliberately not by device type: a cloud session played
/// from a phone reports a REAL game title on a mobile device, and hiding the device
/// would break the cloud-gaming tracking that <c>0.50.9</c>/<c>0.50.10</c> support.
/// </remarks>
public static class XboxCompanionTitles
{
    /// <summary>
    /// Known companion-app title ids, each captured verbatim from the owner's own presence
    /// sessions: 328178078 is the Xbox mobile app (7 August 2026, iOS); 1941660886 is the
    /// Xbox Insider Hub (22 August 2026, Xbox Series X).
    /// </summary>
    public static readonly IReadOnlyCollection<string> TitleIds = ["328178078", "1941660886"];

    /// <summary>
    /// Exact-name fallback for app builds whose title id differs (Android/store
    /// variants report their own ids). Exact, trimmed, case-insensitive match only —
    /// no real game carries these precise names.
    /// </summary>
    public static readonly IReadOnlyCollection<string> Names = ["Xbox App", "Xbox Insider Hub", "Microsoft Store"];

    public static bool Matches(string? titleId, string? name) =>
        (titleId is not null
            && TitleIds.Contains(titleId, StringComparer.OrdinalIgnoreCase))
        || (name is not null
            && Names.Contains(name.Trim(), StringComparer.OrdinalIgnoreCase));
}
