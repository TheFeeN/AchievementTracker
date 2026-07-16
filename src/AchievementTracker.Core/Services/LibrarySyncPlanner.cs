namespace AchievementTracker.Core.Services;

/// <summary>
/// Cached per-game achievement-check metadata. Total null = support unknown
/// (never successfully checked); 0 = confirmed no achievements; &gt;0 = confirmed
/// count. AttemptedAt records the last check attempt, successful or not.
/// LastPlayed is the game's current Steam last-played time; CheckedLastPlayed
/// is the last-played value captured by the most recent successful check
/// (null = no snapshot recorded yet).
/// </summary>
public readonly record struct SteamGameSyncInfo(
    int Unlocked, int? Total, long SyncedAt, long AttemptedAt,
    long LastPlayed = 0, long? CheckedLastPlayed = null);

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

    public static bool ShouldSync(SteamGameSyncInfo? info, DateTimeOffset now)
    {
        if (info is not { } i) return true; // never seen this game before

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
