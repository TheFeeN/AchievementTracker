namespace AchievementTracker.Core.Services;

/// <summary>
/// The owner-visible trace for a snapshot the app could not read in full (CR-12).
///
/// Kept UI-free so the deterministic runner can pin the wording, following the
/// <see cref="UnlockStatusText"/> / <c>XboxPollStatus</c> precedent.
///
/// Why this exists at all: when a response arrives with rows the parser cannot read, the app
/// deliberately saves what it could parse and suppresses the definition prune. That is the right
/// behaviour — the owner keeps seeing his achievements and nothing is destroyed — but on its own
/// it is completely silent. The freshness stamp is now withheld for the same reason, so the
/// "cached N ago" age keeps climbing; this line says WHY it is climbing, instead of leaving a
/// title looking merely stale.
///
/// Deliberately reassuring rather than alarming: nothing is lost in this state, and the honest
/// summary is "some rows were unreadable, so we kept everything".
/// </summary>
public static class SnapshotStatusText
{
    /// <summary>
    /// The suffix appended to a per-game status line, or "" when the snapshot was complete.
    /// Leading space included so callers can concatenate directly.
    /// </summary>
    public static string PartialNote(bool isComplete) =>
        isComplete ? "" : " (partial: some entries couldn't be read, so none were removed)";

    /// <summary>The caveat on its own, as a status line shows it after coverage loss (XBX-15).</summary>
    public static string PartialCaveat => PartialNote(false).TrimStart();

    /// <summary>True when the line ends with the partial caveat (XBX-15).</summary>
    public static bool HasPartialNote(string? line) =>
        line is not null && line.EndsWith(PartialCaveat, StringComparison.Ordinal);

    /// <summary>The line without a trailing partial caveat (XBX-15).</summary>
    public static string WithoutPartialNote(string line) =>
        HasPartialNote(line) ? line[..^PartialCaveat.Length].TrimEnd() : line;

    /// <summary>
    /// The trailing note on a per-game line: what is happening to this title RIGHT NOW, falling
    /// back to the cache age only when nothing is watching it.
    /// </summary>
    /// <param name="rtaCovered">The RTA push channel holds a live subscription for this title.</param>
    /// <param name="pollSeconds">
    /// The real per-title poll cadence (see <c>XboxPollStatus.EffectivePollSeconds</c>) when the
    /// watcher is actively polling this title, or 0 when it is not being watched at all.
    /// </param>
    /// <param name="cachedAge">
    /// Formatted age of the cached snapshot ("49 min"), or null when the data was just fetched.
    /// </param>
    /// <remarks>
    /// Owner-reported 29 July 2026: opening a running Xbox game showed
    /// *"Destiny: 21/60 unlocked. (cached 49 min ago — Refresh to re-check)"* — *"this looks like
    /// it's not being sync'd in real time"*. The line was accurate about the snapshot and silent
    /// about the thing he actually wanted to know, and it told him to press Refresh while the app
    /// was already watching the game for him.
    ///
    /// So the cache age is now the LAST resort, not the first fact. A title the push channel covers
    /// says so outright; a title being polled names its real cadence; only an unwatched title falls
    /// back to the age and the Refresh hint, where that hint is genuinely the useful advice.
    /// Owner-chosen wording (29 July 2026), from three options.
    /// </remarks>
    /// <summary>
    /// The pane's line when the list is shorter than the count title history keeps for the game
    /// (0.54.49; owner-found 8 September 2026 on Gears of War 4, an Xbox One title told it was
    /// an "Xbox 360 list"). Only the legacy route's list — earned records only, by that
    /// endpoint's nature — is a 360 list, and only then is the earned count the row count. A
    /// modern list that is complete by its own paging and still shorter is the achievements
    /// service listing fewer than the history counts (content removed or unavailable), so the
    /// line says that, and the history's total stays (the no-shrink rule).
    /// </summary>
    public static string ShortListLine(string gameName, bool legacyList, int shown, int unlocked, int historyTotal) =>
        legacyList
            ? $"{gameName}: showing only your {unlocked} earned achievements. The full Xbox 360 list ({historyTotal} total) isn't available from the data source."
            : $"{gameName}: showing the {shown} achievements Xbox still lists for it; your history counts {historyTotal}, so {historyTotal - shown} are no longer listed.";

    public static string TrackingNote(bool rtaCovered, int pollSeconds, string? cachedAge)
    {
        if (rtaCovered) return " Tracking unlocks in real time.";
        if (pollSeconds > 0) return $" Checking for new unlocks every {pollSeconds} s.";
        // `U-EMPTYSTATUS` (audit, both passes, LOW): null and empty are DIFFERENT facts
        // and used to collapse to the same silence. Null means LIVE data — no note beats
        // noise. Empty means CACHED WITH NO STAMP: an Xbox title last fetched before the
        // 17 July M-02 migration has a snapshot but no synced-at, and it rendered
        // indistinguishable from fresh live data — no cached hint, and no error text
        // when the Refresh that would heal it failed. The identical PlayStation case
        // already spoke; now the ageless Xbox row does too.
        return cachedAge switch
        {
            null => "",
            { Length: 0 } => " (cached - Refresh to re-check)",
            _ => $" (cached {cachedAge} - Refresh to re-check)",
        };
    }

    /// <summary>
    /// Whether a status-bar line is one of <see cref="TrackingNote"/>'s own products (in
    /// either the leading-space or trimmed form the two call sites use). The coverage
    /// repaint's ownership rule (`U-STATUSBLANK`) needs this because
    /// <c>XboxPollStatus.IsTrackingLine</c> only recognises the "Xbox: … active" shape —
    /// the bare notes this class writes for a SELECTED, non-running title would read as
    /// foreign and never be replaceable, which is exactly why the audit's own suggested
    /// guard was rejected as subtly broken.
    /// </summary>
    public static bool IsTrackingNote(string? line)
    {
        if (line is null) return false;
        // XBX-15 (29 September 2026): a degraded snapshot's line carries CR-12's partial caveat
        // after the note, and read as foreign text, so a coverage change left a stale
        // "Tracking unlocks in real time." claim standing.
        var trimmed = line.TrimStart();
        if (HasPartialNote(trimmed))
        {
            trimmed = WithoutPartialNote(trimmed);
            if (trimmed.Length == 0) return true;   // the bare caveat a coverage loss leaves
        }
        return trimmed == "Tracking unlocks in real time."
            || (trimmed.StartsWith("Checking for new unlocks every ", StringComparison.Ordinal)
                && trimmed.EndsWith(" s.", StringComparison.Ordinal))
            || (trimmed.StartsWith("(cached", StringComparison.Ordinal)
                && trimmed.EndsWith("- Refresh to re-check)", StringComparison.Ordinal));
    }
}
