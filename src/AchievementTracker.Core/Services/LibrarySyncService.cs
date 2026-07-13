using AchievementTracker.Core.Models;
using AchievementTracker.Core.Steam;
using AchievementTracker.Core.Storage;

namespace AchievementTracker.Core.Services;

public sealed record LibrarySyncOptions(
    TimeSpan CallSpacing,
    TimeSpan ErrorSpacing,
    int ConsecutiveTransientLimit)
{
    public static LibrarySyncOptions Default { get; } = new(
        TimeSpan.FromMilliseconds(1200), TimeSpan.FromSeconds(5), 3);
}

/// <summary>
/// Slowly walks the Steam library while classifying failures. Authentication,
/// privacy, malformed data, and an open transient-error circuit stop the walk
/// instead of sending hundreds of predictably failing requests.
/// </summary>
public sealed class LibrarySyncService : IAsyncDisposable
{
    private readonly SteamWebApiClient _client;
    private readonly CacheDb _cache;
    private readonly string _steamId64;
    private readonly LibrarySyncOptions _options;
    private CancellationTokenSource? _cts;
    private Task? _run;

    public LibrarySyncService(
        SteamWebApiClient client,
        CacheDb cache,
        string steamId64,
        LibrarySyncOptions? options = null)
    {
        _client = client;
        _cache = cache;
        _steamId64 = steamId64;
        _options = options ?? LibrarySyncOptions.Default;
    }

    /// <summary>appId, unlocked, total (total 0 = game has no achievements).</summary>
    public event Action<uint, int, int>? GameSynced;

    /// <summary>The player state already fetched for a background count sync.</summary>
    public event Action<uint, IReadOnlyList<PlayerAchievement>>? StateRefreshed;

    /// <summary>done, queued.</summary>
    public event Action<int, int>? ProgressChanged;

    public event Action<string>? Paused;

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
        var consecutiveTransientFailures = 0;
        foreach (var appId in appIds)
        {
            if (ct.IsCancellationRequested) break;
            var spacing = _options.CallSpacing;
            var stop = false;
            try
            {
                var state = await _client.GetPlayerAchievementsAsync(_steamId64, appId, ct);
                consecutiveTransientFailures = 0;
                var unlocked = state.Count(a => a.Unlocked);
                if (state.Count > 0)
                    _cache.UpdatePlayerState(_steamId64, appId, state);
                else
                    _cache.UpdateGameCounts(_steamId64, appId, 0, 0);
                StateRefreshed?.Invoke(appId, state);
                GameSynced?.Invoke(appId, unlocked, state.Count);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (SteamApiException ex)
            {
                _cache.MarkSyncAttempt(_steamId64, appId);
                if (!ex.IsTransient)
                {
                    Paused?.Invoke($"Steam background sync paused: {ex.Message}");
                    stop = true;
                }
                else
                {
                    consecutiveTransientFailures++;
                    spacing = ex.RetryAfter ?? _options.ErrorSpacing;
                    if (consecutiveTransientFailures >= _options.ConsecutiveTransientLimit)
                    {
                        Paused?.Invoke(
                            $"Steam background sync paused after {consecutiveTransientFailures} consecutive failures: {ex.Message}");
                        stop = true;
                    }
                }
            }

            done++;
            ProgressChanged?.Invoke(done, appIds.Count);
            if (stop) break;
            try { await Task.Delay(spacing, ct); }
            catch (OperationCanceledException) { break; }
        }
    }
}
