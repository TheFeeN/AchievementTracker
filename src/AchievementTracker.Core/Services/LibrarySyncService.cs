using AchievementTracker.Core.Steam;
using AchievementTracker.Core.Storage;

namespace AchievementTracker.Core.Services;

/// <summary>
/// Slowly walks the user's library in the background fetching achievement
/// counts per game (one GetPlayerAchievements call each, ~1.2 s apart, far
/// inside Steam's rate limits). Results are cached, so this is a one-time
/// cost per game plus periodic refreshes of stale entries.
/// </summary>
public sealed class LibrarySyncService : IAsyncDisposable
{
    private static readonly TimeSpan CallSpacing = TimeSpan.FromMilliseconds(1200);
    private static readonly TimeSpan ErrorSpacing = TimeSpan.FromSeconds(5);

    private readonly SteamWebApiClient _client;
    private readonly CacheDb _cache;
    private readonly string _steamId64;
    private CancellationTokenSource? _cts;
    private Task? _run;

    public LibrarySyncService(SteamWebApiClient client, CacheDb cache, string steamId64)
    {
        _client = client;
        _cache = cache;
        _steamId64 = steamId64;
    }

    /// <summary>appId, unlocked, total (total 0 = game has no achievements).</summary>
    public event Action<uint, int, int>? GameSynced;

    /// <summary>done, queued.</summary>
    public event Action<int, int>? ProgressChanged;

    public bool IsRunning => _run is { IsCompleted: false };

    public void Start(IReadOnlyList<uint> appIds)
    {
        if (IsRunning || appIds.Count == 0) return;
        _cts = new CancellationTokenSource();
        _run = Task.Run(() => RunAsync(appIds, _cts.Token));
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is null) return;
        _cts.Cancel();
        try { await (_run ?? Task.CompletedTask); }
        catch (OperationCanceledException) { }
        _cts.Dispose();
        _cts = null;
        _run = null;
    }

    private async Task RunAsync(IReadOnlyList<uint> appIds, CancellationToken ct)
    {
        var done = 0;
        foreach (var appId in appIds)
        {
            if (ct.IsCancellationRequested) break;
            var spacing = CallSpacing;
            try
            {
                var state = await _client.GetPlayerAchievementsAsync(_steamId64, appId, ct);
                var unlocked = state.Count(a => a.Unlocked);
                _cache.UpdateGameCounts(appId, unlocked, state.Count);
                GameSynced?.Invoke(appId, unlocked, state.Count);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SteamApiException)
            {
                // Transient failure or an app Steam won't report on — record
                // the attempt so LibrarySyncPlanner throttles the retry, and
                // slow down a little.
                _cache.MarkSyncAttempt(appId);
                spacing = ErrorSpacing;
            }

            done++;
            ProgressChanged?.Invoke(done, appIds.Count);
            try { await Task.Delay(spacing, ct); }
            catch (OperationCanceledException) { break; }
        }
    }
}
