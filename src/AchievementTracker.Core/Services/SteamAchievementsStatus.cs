namespace AchievementTracker.Core.Services;

/// <summary>
/// The Steam pane's status line after an achievement list loads — a check-pinned wording table
/// (the <c>XboxRtaStatus</c> / <c>ServiceOutageStatus</c> idiom), extracted from
/// <c>MainViewModel</c> for 0.52.47.
/// </summary>
/// <remarks>
/// <para>
/// The decision was previously three inline ternary arms inside the load method, so the only way
/// to check it was to grep the source — and the audit proved that hollow as <c>CHK-M9</c>:
/// restoring the name-and-counts prefix the owner asked to be REMOVED left the whole suite green,
/// twice (9 and 10 August).
/// </para>
/// <para>
/// The owner's request (8 August 2026) was that a normal load say NOTHING: the game name and its
/// counts are already on screen three times. Lines that need a subject keep one, because without
/// it they would be unreadable — a cached-because-failure note and a no-achievements note both
/// name the game deliberately.
/// </para>
/// </remarks>
public static class SteamAchievementsStatus
{
    /// <summary>
    /// The line for a completed load. <paramref name="failureMessage"/> is the reason the data is
    /// stale when <paramref name="isLive"/> is false.
    /// </summary>
    public static string Line(bool isLive, int definitionCount, string gameName, string? failureMessage)
    {
        ArgumentNullException.ThrowIfNull(gameName);

        // Cached because something failed: the bar must say WHY, and name what it is about.
        if (!isLive) return $"{gameName}: showing cached achievements because {failureMessage}";

        // A game with no achievement list at all needs its subject too — "has no Steam
        // achievements" alone would read as a statement about the app.
        if (definitionCount == 0) return $"{gameName} has no Steam achievements.";

        // The ordinary case, and the owner's request: silence. A live load has no state note
        // worth keeping, so the bar honestly shows nothing rather than repeating the screen.
        return "";
    }

    /// <summary>
    /// Local mode's unknown-state line (0.54.16, owner decision 28 August 2026): the game has
    /// a full achievement list from the public schema but no local Steam data exists on this
    /// PC, so the rows render in the ordinary locked style while the truth is "unknown" —
    /// this line is what keeps that presentation honest.
    /// </summary>
    public static string LocalUnknownLine(string gameName)
    {
        ArgumentNullException.ThrowIfNull(gameName);
        return $"{gameName}: progress unknown until it's played on this PC — showing its achievement list.";
    }
}
