using AchievementTracker.Core.Models;

namespace AchievementTracker.Core.Providers;

/// <summary>
/// Platform-agnostic achievement source. Steam implements this today;
/// Xbox and PlayStation connectors implement the same contract later so the
/// UI never has to care where the data came from.
/// </summary>
public interface IAchievementProvider
{
    string PlatformId { get; }

    Task<IReadOnlyList<OwnedGame>> GetOwnedGamesAsync(CancellationToken ct = default);

    Task<GameAchievementSnapshot> GetGameAchievementsAsync(uint appId, CancellationToken ct = default);
}
