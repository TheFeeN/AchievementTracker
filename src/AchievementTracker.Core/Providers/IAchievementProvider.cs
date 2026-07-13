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

    Task<ProviderResult<IReadOnlyList<OwnedGame>>> GetOwnedGamesAsync(CancellationToken ct = default);

    Task<ProviderResult<GameAchievementSnapshot>> GetGameAchievementsAsync(uint appId, CancellationToken ct = default);
}

public enum DataProvenance
{
    Live,
    CacheFallback,
}

public sealed record ProviderResult<T>(
    T Value,
    DataProvenance Provenance,
    Steam.SteamApiException? Failure = null)
{
    public bool IsLive => Provenance == DataProvenance.Live;
}
