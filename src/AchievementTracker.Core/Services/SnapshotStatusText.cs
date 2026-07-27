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
        isComplete ? "" : " (partial — some entries couldn't be read, so none were removed)";
}
