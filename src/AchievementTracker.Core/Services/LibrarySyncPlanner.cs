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
public readonly record struct SteamGameSyncInfo(
    int Unlocked, int? Total, long SyncedAt, long AttemptedAt,
    long LastPlayed = 0, long? CheckedLastPlayed = null, bool Skipped = false);

/// <summary>
/// Decides which games the background library sync should re-check. Games with
/// known achievement state are re-checked only when they have been played since
/// their last successful check (achievement state can't change without play),
/// and 100%-completed games are skipped by every automatic check. Unknown or
/// failed checks still retry on a schedule. Manual per-game refresh bypasses
/// this entirely.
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

        if (i.Total is not { } total)
            return now.ToUnixTimeSeconds() - i.AttemptedAt >= (long)UnknownRetry.TotalSeconds;

        // 100%-completed games are skipped by every automatic check; manual
        // per-game Refresh is the way to pick up achievements added later.
        if (total > 0 && i.Unlocked >= total) return false;

        // Known state changes only by playing: re-check when the game was
        // played since the last successful check (no snapshot yet = re-check
        // once to establish the baseline).
        return i.CheckedLastPlayed != i.LastPlayed;
    }
}
