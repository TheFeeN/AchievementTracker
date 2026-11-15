namespace AchievementTracker.Core.Services;

/// <summary>
/// Cached per-game achievement-check metadata. Total null = support unknown
/// (never successfully checked); 0 = confirmed no achievements; &gt;0 = confirmed
/// count. AttemptedAt records the last check attempt, successful or not.
/// LastPlayed is the game's current Steam last-played time; CheckedLastPlayed
/// is the last-played value captured by the most recent successful check
/// (null = no snapshot recorded yet). Skipped = the game is excluded from every
/// automatic check (auto after repeated failures, or manually from Settings);
/// manual per-game view/Refresh still live-checks and a success un-skips it.
/// </summary>
/// <param name="NeedsNames">
/// True when the game has unlock rows but no cached achievement definitions, so the app knows
/// something was earned and cannot say what it was called. Set by the cache, cleared as soon as
/// one successful check stores the names the response already carries.
/// </param>
/// <param name="CountedUnlocked">0.55.104: the achievements Steam counts (not archived, in a set
/// the player can earn) that are unlocked; null = no set data, use <paramref name="Unlocked"/>.</param>
/// <param name="CountedTotal">0.55.104: how many achievements Steam counts; null = use
/// <paramref name="Total"/>. Both null together, or both set.</param>
/// <param name="BaseSetComplete">0.55.106: Steam's verdict says the base set is complete (the
/// row's green star); never read by the planner.</param>
public readonly record struct SteamGameSyncInfo(
    int Unlocked, int? Total, long SyncedAt, long AttemptedAt,
    long LastPlayed = 0, long? CheckedLastPlayed = null, bool Skipped = false,
    bool NeedsNames = false, bool UnlockedKnown = true,
    int? CountedUnlocked = null, int? CountedTotal = null, bool BaseSetComplete = false)
{
    /// <summary>Complete by Steam's rule (owner decision 14 November 2026: "Complete, like
    /// Steam"): every COUNTED achievement unlocked, falling back to the raw pair without set
    /// data. Archived and unowned-DLC achievements left locked do not stop it.</summary>
    public bool IsCompleteBySteam => CountedTotal is > 0 && CountedUnlocked is { } counted
        ? counted >= CountedTotal
        : Total is > 0 && Unlocked >= Total;
}

/// <summary>
/// Decides which games the background library sync should re-check. Games with
/// known achievement state are re-checked only when they have been played since
/// their last successful check (achievement state can't change without play),
/// and 100%-completed games are skipped by every automatic check. Unknown or
/// failed checks still retry on a schedule. Manual per-game refresh bypasses
/// this entirely.
///
/// One exception, added 0.48.9: a game whose unlocks have no cached names is visited once
/// regardless, because no other rule ever would. See <see cref="ShouldSync"/>.
/// </summary>
public static class LibrarySyncPlanner
{
    /// <summary>Unknown/failed checks retry on this cadence (was: every launch).</summary>
    public static readonly TimeSpan UnknownRetry = TimeSpan.FromDays(1);

    /// <summary>
    /// Consecutive transient check failures before a game is skipped automatically. Steam
    /// serves a permanent 500 for some broken/delisted apps; a genuine outage cannot reach
    /// this count because any successful check resets it and outages end. Failed retries
    /// within one session each count, so a broken game crosses this in a few sessions.
    /// </summary>
    public const int AutoSkipFailureThreshold = 10;

    public static bool ShouldSync(SteamGameSyncInfo? info, DateTimeOffset now)
    {
        if (info is not { } i) return true; // never seen this game before

        // Skipped games (auto after repeated failures, or manual) never enter the
        // automatic walk; manual per-game view/Refresh bypasses the planner entirely.
        if (i.Skipped) return false;

        // One-time name catch-up (0.48.9). A game with unlocks but no cached definitions has
        // earned achievements the app cannot name, and every rule below would refuse to visit
        // it: a finished game is skipped outright, and an old one has not been played since its
        // last check. That is precisely the population holding the missing names — measured
        // 27 July 2026, 292 of the 355 Steam apps with unlock rows — so without this clause the
        // unlock history would show api-name fallbacks for them permanently.
        //
        // Self-terminating and therefore not a new recurring cost: the check that follows stores
        // the names the response already carries, which clears NeedsNames for good. It is placed
        // after the Skipped gate on purpose — a game skipped for repeated failures stays skipped.
        if (i.NeedsNames) return true;

        if (i.Total is not { } total)
            return now.ToUnixTimeSeconds() - i.AttemptedAt >= (long)UnknownRetry.TotalSeconds;

        // 100%-completed games are skipped by every automatic check; manual
        // per-game Refresh is the way to pick up achievements added later.
        // 0.55.104: complete by Steam's rule (archived and unowned-DLC achievements do not count).
        if (total > 0 && i.IsCompleteBySteam) return false;

        // Known state changes only by playing: re-check when the game was
        // played since the last successful check (no snapshot yet = re-check
        // once to establish the baseline).
        return i.CheckedLastPlayed != i.LastPlayed;
    }
}
