using AchievementTracker.Core.Storage;

namespace AchievementTracker.Core.Psn;

/// <summary>Timing knobs, injectable for offline checks.</summary>
public sealed record PsnWatcherOptions(
    TimeSpan TickInterval,
    TimeSpan MinimumPollInterval,
    TimeSpan MaxBackoff)
{
    public static PsnWatcherOptions Default { get; } = new(
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(60),
        TimeSpan.FromMinutes(15));
}

/// <summary>
/// Poll-based PSN presence and unlock detection. Each interval checks basic
/// presence plus the first trophy-title activity page. When a title's
/// lastUpdated moves, its full trophy state is fetched, diffed, and cached.
/// </summary>
public sealed class PsnWatcher : IAsyncDisposable
{
    private const int ActivityPageSize = 25;

    private readonly IPsnDataSource _source;
    private readonly CacheDb _cache;
    private readonly string _accountId;
    private readonly Func<int> _pollIntervalSeconds;
    private readonly PsnWatcherOptions _options;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private int _isPaused;

    public PsnWatcher(IPsnDataSource source, CacheDb cache, string accountId,
        Func<int> pollIntervalSeconds, PsnWatcherOptions? options = null)
    {
        _source = source;
        _cache = cache;
        _accountId = accountId;
        _pollIntervalSeconds = pollIntervalSeconds;
        _options = options ?? PsnWatcherOptions.Default;
    }

    /// <summary>npCommunicationId, trophy def, earned state (time + rarity).</summary>
    public event Action<string, PsnTrophyDef, PsnTrophyState>? TrophyEarned;

    /// <summary>Fresh snapshot for a title whose trophies just changed.</summary>
    public event Action<PsnSnapshot>? StateRefreshed;

    /// <summary>Titles from the activity poll (keeps library rows/ordering current).</summary>
    public event Action<IReadOnlyList<PsnGame>>? TitlesRefreshed;

    public event Action<PsnPresence>? PresenceChanged;

    public event Action<string>? StatusChanged;

    public bool AuthFailed { get; private set; }

    public void SetPaused(bool paused) => Volatile.Write(ref _isPaused, paused ? 1 : 0);

    public void Start()
    {
        if (_loop is not null) return;
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is null) return;
        _cts.Cancel();
        try { await (_loop ?? Task.CompletedTask); }
        catch (OperationCanceledException) { }
        _cts.Dispose();
        _cts = null;
        _loop = null;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var lastPoll = DateTimeOffset.MinValue;
        var backoff = TimeSpan.Zero;
        // lastUpdated per title as of the previous poll (seeded from cache).
        var knownUpdated = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        foreach (var cached in _cache.GetPsnGames(_accountId))
        {
            if (cached.LastUpdated is { } at) knownUpdated[cached.NpCommunicationId] = at;
        }
        var firstPoll = true;

        while (!ct.IsCancellationRequested && !AuthFailed)
        {
            try
            {
                if (Volatile.Read(ref _isPaused) == 1 ||
                    DateTimeOffset.UtcNow - lastPoll < PollInterval())
                {
                    await Task.Delay(_options.TickInterval, ct);
                    continue;
                }
                lastPoll = DateTimeOffset.UtcNow;

                await PollPresenceAsync(ct);
                var recent = await _source.GetTrophyTitlesAsync(ActivityPageSize, ct);
                TitlesRefreshed?.Invoke(recent);

                foreach (var title in recent)
                {
                    if (title.LastUpdated is not { } updated) continue;
                    var seen = knownUpdated.TryGetValue(title.NpCommunicationId, out var previous);
                    if (seen && updated <= previous) continue;
                    knownUpdated[title.NpCommunicationId] = updated;

                    // On the very first poll an unseen title just means the
                    // cache was empty — establish history without notifying.
                    var notify = !firstPoll || seen;
                    await RefreshTitleAsync(title, notify, ct);
                }

                _cache.UpsertPsnGames(_accountId, recent);
                firstPoll = false;
                backoff = TimeSpan.Zero;
                await Task.Delay(_options.TickInterval, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (PsnApiException ex) when (ex.Unauthorized)
            {
                AuthFailed = true;
                StatusChanged?.Invoke(
                    "PlayStation connection expired — paste a fresh NPSSO token in Settings. Cached data remains available.");
            }
            catch (Exception ex)
            {
                var wait = ex is PsnApiException { RetryAfter: { } retryAfter }
                    ? retryAfter
                    : backoff = backoff == TimeSpan.Zero
                        ? TimeSpan.FromSeconds(15)
                        : TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, _options.MaxBackoff.Ticks));
                StatusChanged?.Invoke($"PSN sync: {ex.Message}");
                try { await Task.Delay(wait, ct); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task PollPresenceAsync(CancellationToken ct)
    {
        try
        {
            PresenceChanged?.Invoke(await _source.GetPresenceAsync(_accountId, ct));
        }
        catch (PsnApiException ex) when (ex.Unauthorized)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Presence/privacy failure must not stop trophy activity polling.
            StatusChanged?.Invoke($"PSN presence: {ex.Message}");
        }
    }

    private async Task RefreshTitleAsync(PsnGame title, bool notifyNewUnlocks, CancellationToken ct)
    {
        // Baseline BEFORE saving the fresh snapshot, so the diff is real.
        var previouslyEarned = new HashSet<int>();
        if (_cache.TryLoadPsnSnapshot(_accountId, title.NpCommunicationId) is { } cached)
        {
            foreach (var state in cached.PlayerState.Values)
            {
                if (state.Earned) previouslyEarned.Add(state.TrophyId);
            }
        }
        else
        {
            notifyNewUnlocks = false; // first complete snapshot = history only
        }

        var snapshot = await _source.GetTrophiesAsync(title.NpCommunicationId, title.NpServiceName, ct);
        if (snapshot.Defs.Count == 0) return;

        _cache.SavePsnSnapshot(_accountId, snapshot);
        StateRefreshed?.Invoke(snapshot);

        foreach (var state in snapshot.PlayerState.Values)
        {
            if (!state.Earned || previouslyEarned.Contains(state.TrophyId)) continue;

            var earnedAt = state.EarnedAt ?? DateTimeOffset.Now;
            if (!_cache.RecordPsnUnlock(_accountId, title.NpCommunicationId, state.TrophyId, earnedAt)) continue;
            if (!notifyNewUnlocks) continue;

            var def = snapshot.Defs.FirstOrDefault(d => d.TrophyId == state.TrophyId)
                      ?? new PsnTrophyDef(state.TrophyId, "bronze", $"Trophy {state.TrophyId}", "", "", false, null);
            TrophyEarned?.Invoke(title.NpCommunicationId, def, state);
        }
    }

    private TimeSpan PollInterval()
    {
        var requested = TimeSpan.FromSeconds(Math.Max(0, _pollIntervalSeconds()));
        return requested > _options.MinimumPollInterval ? requested : _options.MinimumPollInterval;
    }
}
