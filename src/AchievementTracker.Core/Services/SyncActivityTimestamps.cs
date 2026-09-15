namespace AchievementTracker.Core.Services;

/// <summary>
/// Separates successful account/library activity from per-game achievement
/// activity while still exposing the newest platform touch for compact UI.
/// </summary>
public sealed class SyncActivityTimestamps
{
    public DateTimeOffset? Account { get; private set; }
    public DateTimeOffset? Achievements { get; private set; }

    public DateTimeOffset? Latest => Account is null
        ? Achievements
        : Achievements is null || Account >= Achievements ? Account : Achievements;

    public void MarkAccount(DateTimeOffset at) => Account = at;

    public void MarkAchievements(DateTimeOffset at) => Achievements = at;

    /// <summary>
    /// Fills the stamps from what the cache remembers (0.54.60; owner-reported 15 September
    /// 2026: every launch showed "Last achievement sync: never" in the status-bar tooltip while
    /// the Health page, reading the cache, knew exactly when it was). A seed never moves a
    /// stamp backwards: a live mark already newer than the cache's value stays.
    /// </summary>
    public void Seed(DateTimeOffset? account, DateTimeOffset? achievements)
    {
        if (account is { } a && (Account is null || a > Account)) Account = a;
        if (achievements is { } b && (Achievements is null || b > Achievements)) Achievements = b;
    }

    /// <summary>The cache's newest library and per-game stamps for one platform, as a seed.</summary>
    public void SeedFrom(HealthSyncStamp? stamp)
    {
        if (stamp is null) return;
        Seed(stamp.LibrarySynced, stamp.StateSynced);
    }

    public void Reset()
    {
        Account = null;
        Achievements = null;
    }
}
