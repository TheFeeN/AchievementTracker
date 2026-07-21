using AchievementTracker.Core.Storage;
using AchievementTracker.Core.Services;

namespace AchievementTracker.Core.Psn;

/// <summary>Timing knobs, injectable for offline checks.</summary>
public sealed record PsnWatcherOptions(
    TimeSpan TickInterval,
    TimeSpan MinimumPollInterval,
    TimeSpan MaxBackoff)
{
    /// <summary>[0,1) sample source for backoff jitter — injectable so checks stay deterministic (M-10).</summary>
    public Func<double> JitterSource { get; init; } = Random.Shared.NextDouble;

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
    private readonly DiagnosticLog _diagnostics;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private int _isPaused;

    private sealed record PendingTitleRefresh(
        PsnGame Title,
        bool NotifyNewUnlocks,
        DateTimeOffset RetryAt,
        TimeSpan Backoff);

    public PsnWatcher(IPsnDataSource source, CacheDb cache, string accountId,
        Func<int> pollIntervalSeconds, PsnWatcherOptions? options = null,
        DiagnosticLog? diagnostics = null)
    {
        _source = source;
        _cache = cache;
        _accountId = accountId;
        _pollIntervalSeconds = pollIntervalSeconds;
        _options = options ?? PsnWatcherOptions.Default;
        _diagnostics = diagnostics ?? DiagnosticLog.Current;
    }

    /// <summary>npCommunicationId, trophy def, earned state (time + rarity).</summary>
    public event Action<string, PsnTrophyDef, PsnTrophyState>? TrophyEarned;

    /// <summary>Fresh snapshot for a title whose trophies just changed.</summary>
    public event Action<PsnSnapshot>? StateRefreshed;

    /// <summary>Titles from the activity poll (keeps library rows/ordering current).</summary>
    public event Action<IReadOnlyList<PsnGame>>? TitlesRefreshed;

    public event Action<PsnPresence>? PresenceChanged;

    public event Action<string>? StatusChanged;

    /// <summary>
    /// Raised once when Sony rejects the saved NPSSO/refresh chain. Carries
    /// renewal guidance for a persistent PlayStation-tab prompt.
    /// </summary>
    public event Action<string>? AuthRequired;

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
        try { await (_loop ?? Task.CompletedTask).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        _cts.Dispose();
        _cts = null;
        _loop = null;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var lastPoll = DateTimeOffset.MinValue;
        var backoff = TimeSpan.Zero;
        var knownUpdated = new Dictionary<string, DateTimeOffset>(
            _cache.GetPsnActivityCheckpoints(_accountId), StringComparer.OrdinalIgnoreCase);
        var pending = new Dictionary<string, PendingTitleRefresh>(StringComparer.OrdinalIgnoreCase);
        var firstPoll = true;

        while (!ct.IsCancellationRequested && !AuthFailed)
        {
            try
            {
                if (Volatile.Read(ref _isPaused) == 1)
                {
                    await Task.Delay(_options.TickInterval, ct).ConfigureAwait(false);
                    continue;
                }

                var now = DateTimeOffset.UtcNow;
                if (now - lastPoll >= PollInterval())
                {
                    lastPoll = now;
                    await PollPresenceAsync(ct).ConfigureAwait(false);
                    var recent = await _source.GetTrophyTitlesAsync(ActivityPageSize, ct)
                        .ConfigureAwait(false);
                    TitlesRefreshed?.Invoke(recent);

                    foreach (var title in recent)
                    {
                        if (title.LastUpdated is not { } updated) continue;
                        var seen = knownUpdated.TryGetValue(title.NpCommunicationId, out var previous);
                        if (seen && updated <= previous && !pending.ContainsKey(title.NpCommunicationId)) continue;

                        // On the first poll, a title with no committed checkpoint
                        // is history. A retry of that same signal must stay silent.
                        var notify = !firstPoll || seen;
                        if (pending.TryGetValue(title.NpCommunicationId, out var existing))
                        {
                            var newerSignal = existing.Title.LastUpdated is { } pendingUpdated && updated > pendingUpdated;
                            pending[title.NpCommunicationId] = existing with
                            {
                                Title = title,
                                NotifyNewUnlocks = existing.NotifyNewUnlocks || (newerSignal && notify),
                                RetryAt = newerSignal ? DateTimeOffset.MinValue : existing.RetryAt,
                            };
                        }
                        else
                        {
                            pending[title.NpCommunicationId] = new PendingTitleRefresh(
                                title, notify, DateTimeOffset.MinValue, TimeSpan.Zero);
                        }
                    }

                    // Store library metadata first, but never advance the
                    // separate activity checkpoint until detail refresh succeeds.
                    _cache.UpsertPsnGames(_accountId, recent);
                    firstPoll = false;
                    backoff = TimeSpan.Zero;
                }

                foreach (var item in pending.Values.Where(p => p.RetryAt <= now).ToArray())
                {
                    var id = item.Title.NpCommunicationId;
                    try
                    {
                        if (!await RefreshTitleAsync(item.Title, item.NotifyNewUnlocks, ct).ConfigureAwait(false))
                            throw new PsnApiException("PlayStation returned an incomplete trophy snapshot.");

                        var updated = item.Title.LastUpdated!.Value;
                        _cache.CommitPsnActivityCheckpoint(_accountId, id, updated);
                        knownUpdated[id] = updated;
                        pending.Remove(id);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (PsnApiException ex) when (ex.Unauthorized)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _diagnostics.WriteException(
                            "PlayStation", "Watcher.TrophyRefresh", ex, severity: "Warning");
                        var retry = ex is PsnApiException { RetryAfter: { } retryAfter }
                            ? NormalizeRetryAfter(retryAfter)
                            : NextBackoff(item.Backoff);
                        pending[id] = item with
                        {
                            RetryAt = DateTimeOffset.UtcNow + retry,
                            Backoff = retry,
                        };
                        StatusChanged?.Invoke($"PSN trophy retry ({item.Title.Name}): {ex.Message}");
                    }
                }

                await Task.Delay(_options.TickInterval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Only the caller's token means shutdown. A timeout that escaped
                // classification must fall through to the transient handler below
                // instead of silently killing the loop (M-03).
                break;
            }
            catch (PsnApiException ex) when (ex.Unauthorized)
            {
                _diagnostics.WriteException("PlayStation", "Watcher.Authentication", ex);
                AuthFailed = true;
                var guidance = PsnApiException.AuthRequiredMessage(ex.Message);
                StatusChanged?.Invoke(guidance);
                AuthRequired?.Invoke(guidance);
            }
            catch (Exception ex)
            {
                _diagnostics.WriteException(
                    "PlayStation", "Watcher.Poll", ex, severity: "Warning");
                var wait = ex is PsnApiException { RetryAfter: { } retryAfter }
                    ? NormalizeRetryAfter(retryAfter)
                    : backoff = NextBackoff(backoff);
                StatusChanged?.Invoke($"PSN sync: {ex.Message}");
                try { await Task.Delay(wait, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task PollPresenceAsync(CancellationToken ct)
    {
        try
        {
            PresenceChanged?.Invoke(await _source.GetPresenceAsync(_accountId, ct).ConfigureAwait(false));
        }
        catch (PsnApiException ex) when (ex.Unauthorized)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Presence/privacy failure must not stop trophy activity polling.
            _diagnostics.WriteException(
                "PlayStation", "Watcher.Presence", ex, severity: "Warning");
            StatusChanged?.Invoke($"PSN presence: {ex.Message}");
        }
    }

    private async Task<bool> RefreshTitleAsync(PsnGame title, bool notifyNewUnlocks, CancellationToken ct)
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

        var snapshot = await _source.GetTrophiesAsync(title.NpCommunicationId, title.NpServiceName, ct)
            .ConfigureAwait(false);
        if (snapshot.Defs.Count == 0) return false;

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
        return true;
    }

    private TimeSpan NextBackoff(TimeSpan previous)
    {
        var initial = TimeSpan.FromTicks(Math.Min(TimeSpan.FromSeconds(15).Ticks, _options.MaxBackoff.Ticks));
        var baseBackoff = previous <= TimeSpan.Zero
            ? initial
            : TimeSpan.FromTicks(Math.Min(previous.Ticks * 2, _options.MaxBackoff.Ticks));
        // Positive-only jitter (M-10); the doubling above re-caps at MaxBackoff
        // every step, so the effective ceiling stays MaxBackoff + 25%.
        return Services.RetryTiming.ApplyJitter(baseBackoff, _options.JitterSource());
    }

    private static TimeSpan NormalizeRetryAfter(TimeSpan retry) =>
        retry <= TimeSpan.Zero ? TimeSpan.Zero : retry;

    private TimeSpan PollInterval()
    {
        var requested = TimeSpan.FromSeconds(Math.Max(0, _pollIntervalSeconds()));
        return requested > _options.MinimumPollInterval ? requested : _options.MinimumPollInterval;
    }
}
