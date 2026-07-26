namespace AchievementTracker.Core.Xbox;

/// <summary>
/// Decides whether one incoming unlock completes its game — the celebration input only
/// (CR-09(a), 26 July 2026 review). The two Xbox unlock paths write cached state at
/// different times: the polling watcher and the RTA reconciliation save a snapshot
/// BEFORE raising the unlock, while the RTA push raises it about a second after the
/// frame arrives and reconciles only afterwards — and it wins that race by design. A
/// completion test read from the library row was therefore exactly one unlock short on
/// the push path, so the achievement that completed a game never celebrated.
///
/// The rule takes the achieved count with THIS unlock counted in
/// (<see cref="Storage.CacheDb.CountXboxUnlockedIncluding"/>, which excludes the incoming
/// achievement and adds one, so it answers identically before or after the row is
/// promoted) against the largest total the app knows. Both inputs can only understate
/// completion — the count is joined to live definitions so orphan rows cannot inflate it,
/// and an unknown total refuses outright — so a celebration may be missed, never faked.
/// That is the documented rule: under-fire, never false-fire.
/// </summary>
public static class XboxUnlockCompletion
{
    /// <param name="unlockedIncludingThis">Achieved achievements for the title that still
    /// have a definition, with the incoming unlock counted exactly once.</param>
    /// <param name="knownTotal">The title's achievement total. 0 means "not known yet" and
    /// never celebrates: a truncated earned-only Xbox 360 list must not read as complete.</param>
    public static bool Completes(int unlockedIncludingThis, int knownTotal) =>
        knownTotal > 0 && unlockedIncludingThis >= knownTotal;
}
