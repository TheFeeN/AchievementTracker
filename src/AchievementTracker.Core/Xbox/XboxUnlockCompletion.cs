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
/// promoted) against the largest total the app knows.
///
/// **Neither count nor total is self-bounding since CR-12 made the definition prune
/// conditional.** The count joins achieved rows to the CACHED definitions — bounded by the
/// title's live set only while the last save was complete — and the same save authors
/// <c>ach_total</c> from the count it could parse, so a response the app could not read in full
/// authors the very total it is then measured against. Three reachable false 100% celebrations
/// were constructed from that on 27 July 2026. The rule therefore refuses outright unless the
/// title's definitions were last written by a COMPLETE snapshot — see
/// <paramref name="definitionsComplete"/>, which is the common precondition of all three.
/// With that in place a celebration may be missed, never faked: under-fire, never false-fire.
/// </summary>
public static class XboxUnlockCompletion
{
    /// <param name="unlockedIncludingThis">Achieved achievements for the title that still
    /// have a definition, with the incoming unlock counted exactly once.</param>
    /// <param name="knownTotal">The title's achievement total. 0 means "not known yet" and
    /// never celebrates: a truncated earned-only Xbox 360 list must not read as complete.</param>
    /// <param name="definitionsComplete">
    /// Whether the title's cached definitions were last written by a snapshot the app could read
    /// in FULL (<c>xbox_games_v2.defs_complete</c>, schema v9).
    ///
    /// **This is what keeps the "never false-fire" half of the contract true.** Since CR-12 the
    /// definition prune is conditional, and an adversarial review (27 July 2026) constructed
    /// THREE reachable false 100% celebrations from that — every one of them requiring the
    /// title's last save to have been incomplete:
    ///   * the save authors <c>ach_total</c> from the count it could PARSE, so a dropped row
    ///     leaves the total one short and the next-to-last unlock satisfies the test;
    ///   * the skipped prune leaves retired-but-earned definitions the count still joins, so the
    ///     cached set can exceed <c>ach_total</c>;
    ///   * with <c>ach_total</c> at 0 an earned-only Xbox 360 list is trusted whole and authors
    ///     the total from itself.
    /// One flag closes all three, because it is the common precondition — and it closes them in
    /// the safe direction: it can only ever SUPPRESS a celebration, never invent one, which is
    /// exactly what "under-fire, never false-fire" asks for.
    ///
    /// Cost, accepted deliberately: genuinely completing a title whose last response was
    /// unreadable misses its celebration until a clean sync clears the flag. A missed
    /// celebration is the documented acceptable failure; a faked one is not.
    /// </param>
    public static bool Completes(int unlockedIncludingThis, int knownTotal, bool definitionsComplete) =>
        definitionsComplete && knownTotal > 0 && unlockedIncludingThis >= knownTotal;
}
