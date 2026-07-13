namespace AchievementTracker.Core.Services;

/// <summary>
/// Cached per-game achievement-check metadata. Total null = support unknown
/// (never successfully checked); 0 = confirmed no achievements; &gt;0 = confirmed
/// count. AttemptedAt records the last check attempt, successful or not.
/// </summary>
public readonly record struct SteamGameSyncInfo(int Unlocked, int? Total, long SyncedAt, long AttemptedAt);

/// <summary>
/// Decides which games the background library sync should re-check, so that
/// games Steam errors on are retried on a schedule instead of every launch,
/// and confirmed no-achievement games are still revalidated occasionally in
/// case achievements were added later. Manual per-game refresh bypasses this.
/// </summary>
public static class LibrarySyncPlanner
{
    /// <summary>Confirmed counts refresh cadence.</summary>
    public static readonly TimeSpan KnownStale = TimeSpan.FromDays(3);

    /// <summary>Confirmed no-achievement games revalidate on this cadence.</summary>
    public static readonly TimeSpan NoAchievementRevalidate = TimeSpan.FromDays(14);

    /// <summary>Unknown/failed checks retry on this cadence (was: every launch).</summary>
    public static readonly TimeSpan UnknownRetry = TimeSpan.FromDays(1);

    public static bool ShouldSync(SteamGameSyncInfo? info, DateTimeOffset now)
    {
        if (info is not { } i) return true; // never seen this game before
        var nowUnix = now.ToUnixTimeSeconds();

        if (i.Total is not { } total)
            return nowUnix - i.AttemptedAt >= (long)UnknownRetry.TotalSeconds;

        var sinceSynced = nowUnix - i.SyncedAt;
        return total == 0
            ? sinceSynced >= (long)NoAchievementRevalidate.TotalSeconds
            : sinceSynced >= (long)KnownStale.TotalSeconds;
    }
}
