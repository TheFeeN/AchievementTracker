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

    public void Reset()
    {
        Account = null;
        Achievements = null;
    }
}
