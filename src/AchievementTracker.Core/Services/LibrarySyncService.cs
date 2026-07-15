using AchievementTracker.Core.Models;
using AchievementTracker.Core.Steam;
using AchievementTracker.Core.Storage;

namespace AchievementTracker.Core.Services;

public sealed record LibrarySyncOptions(
    TimeSpan CallSpacing,
    TimeSpan ErrorSpacing,
    int ConsecutiveTransientLimit)
{
    /// <summary>
    /// How many times the walk automatically resumes after the transient-error
    /// circuit opens. Each resume waits <see cref="ResumeCooldown"/> and retries
    /// only the games that were not synced yet. 0 disables auto-resume.
    /// </summary>
    public int MaxResumeAttempts { get; init; } = 5;

    /// <summary>How long to wait after the circuit opens before retrying the remaining games.</summary>
    public TimeSpan ResumeCooldown { get; init; } = TimeSpan.FromMinutes(5);

    public static LibrarySyncOptions Default { get; } = new(
        TimeSpan.FromMilliseconds(1200), TimeSpan.FromSeconds(5), 3);
}

/// <summary>
/// Slowly walks the Steam library while classifying failures. Authentication,
/// privacy, and malformed data stop the walk immediately. A run of transient
/// errors (Steam Web API 5xx, timeouts, rate limits) opens a circuit that pauses
/// the walk instead of hammering a struggling API; the walk then resumes on its
/// own after a cooldown, retrying only the games it never managed to sync.
/// </summary>
public sealed class LibrarySyncService : IAsyncDisposable
{
    private readonly SteamWebApiClient _client;
    private readonly CacheDb _cache;
    private readonly string _steamId64;
    private readonly LibrarySyncOptions _options;
    private readonly SteamProvisionalUnlocks _provisionalUnlocks;
    private CancellationTokenSource? _cts;
    private Task? _run;

    public LibrarySyncService(
        SteamWebApiClient client,
        CacheDb cache,
        string steamId64,
        LibrarySyncOptions? options = null,
        SteamProvisionalUnlocks? provisionalUnlocks = null)
    {
        _client = client;
        _cache = cache;
        _steamId64 = steamId64;
        _options = options ?? LibrarySyncOptions.Default;
        _provisionalUnlocks = provisionalUnlocks ?? new SteamProvisionalUnlocks();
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

    private enum PassOutcome
    {
        /// <summary>Every game in the batch was attempted; the walk is finished.</summary>
        Completed,

        /// <summary>A non-recoverable error (auth/privacy/cancellation) stopped the walk.</summary>
        HardStop,

        /// <summary>Too many consecutive transient errors — the batch was cut short.</summary>
        CircuitOpen,
    }

    private async Task RunAsync(IReadOnlyList<uint> appIds, CancellationToken ct)
    {
        IReadOnlyList<uint> batch = appIds;
        var resumeAttempts = 0;
        while (!ct.IsCancellationRequested)
        {
            var pass = await RunPassAsync(batch, ct);
            if (pass.Outcome != PassOutcome.CircuitOpen) return;

            if (resumeAttempts >= _options.MaxResumeAttempts || pass.Retry.Count == 0)
            {
                Paused?.Invoke(
                    "Steam kept returning temporary errors, so the background achievement check " +
                    "has stopped for now. It will try again the next time you open Achievement Tracker.");
                return;
            }

            resumeAttempts++;
            // Never resume before Steam's Retry-After deadline: wait at least as long
            // as the longest Retry-After any failure in the pass requested (D-H01).
            var cooldown = _options.ResumeCooldown;
            if (pass.RetryAfter is { } retryAfter && retryAfter > cooldown)
                cooldown = retryAfter;
            Paused?.Invoke(
                $"Steam is having temporary problems ({pass.LastTransientError}). Pausing the " +
                $"background achievement check for {Describe(cooldown)}, then " +
                $"automatically retrying {pass.Retry.Count} game(s).");
            try { await Task.Delay(cooldown, ct); }
            catch (OperationCanceledException) { return; }
            batch = pass.Retry;
        }
    }

    private readonly record struct PassResult(
        PassOutcome Outcome, IReadOnlyList<uint> Retry, string LastTransientError,
        TimeSpan? RetryAfter);

    private async Task<PassResult> RunPassAsync(IReadOnlyList<uint> appIds, CancellationToken ct)
    {
        var retry = new List<uint>();
        var lastTransientError = "Steam Web API error";
        // Longest Retry-After any transient failure in this pass asked us to wait.
        // Carried out so the resume cooldown can never fire before Steam's deadline.
        TimeSpan? maxRetryAfter = null;
        var done = 0;
        var consecutiveTransientFailures = 0;
        for (var index = 0; index < appIds.Count; index++)
        {
            if (ct.IsCancellationRequested)
                return new PassResult(PassOutcome.HardStop, retry, lastTransientError, maxRetryAfter);

            var appId = appIds[index];
            var spacing = _options.CallSpacing;
            try
            {
                var state = await _client.GetPlayerAchievementsAsync(_steamId64, appId, ct);
                consecutiveTransientFailures = 0;
                var unlocked = state.Count(a => a.Unlocked);
                if (state.Count > 0)
                    _cache.UpdatePlayerState(_steamId64, appId, state);
                else
                    _cache.UpdateGameCounts(_steamId64, appId, 0, 0);
                _provisionalUnlocks.Confirm(appId, state);
                StateRefreshed?.Invoke(appId, state);
                GameSynced?.Invoke(appId, unlocked, state.Count);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return new PassResult(PassOutcome.HardStop, retry, lastTransientError, maxRetryAfter);
            }
            catch (SteamApiException ex)
            {
                _cache.MarkSyncAttempt(_steamId64, appId);
                if (!ex.IsTransient)
                {
                    Paused?.Invoke($"Steam background sync stopped: {ex.Message}");
                    return new PassResult(PassOutcome.HardStop, retry, lastTransientError, maxRetryAfter);
                }

                lastTransientError = ex.Message;
                consecutiveTransientFailures++;
                retry.Add(appId);
                if (ex.RetryAfter is { } retryAfter &&
                    (maxRetryAfter is null || retryAfter > maxRetryAfter))
                    maxRetryAfter = retryAfter;
                if (consecutiveTransientFailures >= _options.ConsecutiveTransientLimit)
                {
                    // Everything after the current game was never attempted, so it
                    // belongs in the retry batch alongside the games that just failed.
                    for (var j = index + 1; j < appIds.Count; j++) retry.Add(appIds[j]);
                    return new PassResult(PassOutcome.CircuitOpen, retry, lastTransientError, maxRetryAfter);
                }
                spacing = ex.RetryAfter ?? _options.ErrorSpacing;
            }

            done++;
            ProgressChanged?.Invoke(done, appIds.Count);
            try { await Task.Delay(spacing, ct); }
            catch (OperationCanceledException)
            {
                return new PassResult(PassOutcome.HardStop, retry, lastTransientError, maxRetryAfter);
            }
        }
        return new PassResult(PassOutcome.Completed, retry, lastTransientError, maxRetryAfter);
    }

    private static string Describe(TimeSpan span)
    {
        if (span.TotalMinutes >= 1)
        {
            var minutes = (int)Math.Round(span.TotalMinutes);
            return $"{minutes} minute{(minutes == 1 ? "" : "s")}";
        }
        var seconds = Math.Max(1, (int)Math.Round(span.TotalSeconds));
        return $"{seconds} second{(seconds == 1 ? "" : "s")}";
    }
}
