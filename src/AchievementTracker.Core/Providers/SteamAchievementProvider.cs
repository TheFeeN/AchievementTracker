using AchievementTracker.Core.Models;
using AchievementTracker.Core.Steam;
using AchievementTracker.Core.Storage;

namespace AchievementTracker.Core.Providers;

/// <summary>
/// Steam implementation of <see cref="IAchievementProvider"/>. Fetches live data
/// from the Steam Web API, mirrors it into the local cache, and falls back to
/// the cache when Steam is unreachable.
/// </summary>
public sealed class SteamAchievementProvider : IAchievementProvider
{
    private readonly SteamWebApiClient _client;
    private readonly string _steamId64;

    public SteamAchievementProvider(SteamWebApiClient client, CacheDb cache, string steamId64)
    {
        _client = client;
        Cache = cache;
        _steamId64 = steamId64;
    }

    public string PlatformId => "steam";

    public CacheDb Cache { get; }

    public async Task<IReadOnlyList<OwnedGame>> GetOwnedGamesAsync(CancellationToken ct = default)
    {
        try
        {
            var games = await _client.GetOwnedGamesAsync(_steamId64, ct);
            Cache.UpsertOwnedGames(games);
            return games;
        }
        catch (SteamApiException)
        {
            var cached = Cache.GetOwnedGames();
            if (cached.Count > 0) return cached;
            throw;
        }
    }

    public async Task<GameAchievementSnapshot> GetGameAchievementsAsync(uint appId, CancellationToken ct = default)
    {
        try
        {
            var schemaTask = _client.GetSchemaForGameAsync(appId, ct);
            var stateTask = _client.GetPlayerAchievementsAsync(_steamId64, appId, ct);
            var percentTask = _client.GetGlobalPercentagesAsync(appId, ct);
            var progressTask = CommunityProgress.FetchAsync(_client.Http, _steamId64, appId, ct);
            await Task.WhenAll(schemaTask, stateTask, percentTask, progressTask);

            var state = stateTask.Result.ToDictionary(a => a.ApiName, StringComparer.OrdinalIgnoreCase);

            // Attach scraped progress, matched by display name (unique names only).
            if (progressTask.Result.Count > 0)
            {
                var apiNameByDisplay = schemaTask.Result
                    .GroupBy(d => d.DisplayName, StringComparer.Ordinal)
                    .Where(g => g.Count() == 1)
                    .ToDictionary(g => g.Key, g => g.First().ApiName, StringComparer.Ordinal);
                foreach (var (displayName, (current, target)) in progressTask.Result)
                {
                    if (apiNameByDisplay.TryGetValue(displayName, out var apiName) &&
                        state.TryGetValue(apiName, out var existing))
                    {
                        state[apiName] = existing with { ProgressCurrent = current, ProgressTarget = target };
                    }
                }
            }

            var snapshot = new GameAchievementSnapshot(
                appId,
                schemaTask.Result,
                state,
                percentTask.Result,
                DateTimeOffset.UtcNow);

            if (snapshot.Defs.Count > 0)
                Cache.SaveSnapshot(snapshot);
            return snapshot;
        }
        catch (SteamApiException)
        {
            return Cache.TryLoadSnapshot(appId) ?? throw new SteamApiException(
                "Could not load achievements from Steam and nothing is cached for this game yet.");
        }
    }

    /// <summary>Lightweight poll of just the player's locked/unlocked state (used by the unlock watcher).</summary>
    public Task<IReadOnlyList<PlayerAchievement>> GetPlayerStateAsync(uint appId, CancellationToken ct = default) =>
        _client.GetPlayerAchievementsAsync(_steamId64, appId, ct);
}
