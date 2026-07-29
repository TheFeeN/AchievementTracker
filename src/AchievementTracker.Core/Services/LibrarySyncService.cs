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
    /// How many times the walk automatically resumes while games remain unsynced —
    /// whether the transient-error circuit opened or scattered transient failures
    /// simply didn't reach <see cref="ConsecutiveTransientLimit"/>. Each resume waits
    /// <see cref="ResumeCooldown"/> (never less than any Retry-After) and retries only
    /// the games that were not synced yet. 0 disables auto-resume.
    /// </summary>
    public int MaxResumeAttempts { get; init; } = 5;

    /// <summary>How long to wait before retrying games left unsynced by a pass. The
    /// actual wait is never shorter than a failure's HTTP Retry-After (D-H01).</summary>
    public TimeSpan ResumeCooldown { get; init; } = TimeSpan.FromMinutes(5);

    public static LibrarySyncOptions Default { get; } = new(
        TimeSpan.FromMilliseconds(1200), TimeSpan.FromSeconds(5), 3);
}

/// <summary>
/// Slowly walks the Steam library while classifying failures. Authentication,
/// privacy, and malformed data stop the walk immediately. Transient errors (Steam
/// Web API 5xx, timeouts, rate limits) are retried: a run of them opens a circuit
/// that pauses instead of hammering a struggling API, and scattered transient
/// failures that never reach the consecutive limit are retried too. Either way the
/// walk resumes after a cooldown (never before a Retry-After deadline), retrying
/// only the games it could not sync, and reports an honest final tally — it never
/// claims completion while games remain unchecked.
/// </summary>
public sealed class LibrarySyncService : IAsyncDisposable
{
    private readonly SteamWebApiClient _client;
    private readonly CacheDb _cache;
    private readonly string _steamId64;
    private readonly LibrarySyncOptions _options;
    private readonly SteamProvisionalUnlocks _provisionalUnlocks;
    private readonly DiagnosticLog _diagnostics;
    private CancellationTokenSource? _cts;
    private Task? _run;

    public LibrarySyncService(
        SteamWebApiClient client,
        CacheDb cache,
        string steamId64,
        LibrarySyncOptions? options = null,
        SteamProvisionalUnlocks? provisionalUnlocks = null,
        DiagnosticLog? diagnostics = null)
    {
        _client = client;
        _cache = cache;
        _steamId64 = steamId64;
        _options = options ?? LibrarySyncOptions.Default;
        _provisionalUnlocks = provisionalUnlocks ?? new SteamProvisionalUnlocks();
        _diagnostics = diagnostics ?? DiagnosticLog.Current;
    }

    /// <summary>appId, unlocked, total (total 0 = game has no achievements).</summary>
    public event Action<uint, int, int>? GameSynced;

    /// <summary>The player state already fetched for a background count sync.</summary>
    public event Action<uint, IReadOnlyList<PlayerAchievement>>? StateRefreshed;

    /// <summary>done, queued.</summary>
    public event Action<int, int>? ProgressChanged;

    public event Action<string>? Paused;

    /// <summary>
    /// Raised once when the walk finishes a full pass over its batch: succeeded,
    /// failed, total (of the original library). <c>failed &gt; 0</c> means those games
    /// could not be checked after the retry budget was exhausted. Not raised when a
    /// hard error (auth/privacy) or cancellation stopped the walk early.
    /// </summary>
    public event Action<int, int, int>? Finished;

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
        try { await (_run ?? Task.CompletedTask).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        _cts.Dispose();
        _cts = null;
        _run = null;
    }

    private enum PassOutcome
    {
        /// <summary>Every game in the batch was attempted. The retry list may still be
        /// non-empty if some games failed transiently without opening the circuit.</summary>
        Completed,

        /// <summary>A non-recoverable error (auth/privacy/cancellation) stopped the walk.</summary>
        HardStop,

        /// <summary>Too many consecutive transient errors — the batch was cut short.</summary>
        CircuitOpen,
    }

    private async Task RunAsync(IReadOnlyList<uint> appIds, CancellationToken ct)
    {
        var total = appIds.Count;
        IReadOnlyList<uint> batch = appIds;
        var resumeAttempts = 0;
        while (!ct.IsCancellationRequested)
        {
            var pass = await RunPassAsync(batch, ct).ConfigureAwait(false);

            // Auth/privacy/malformed already surfaced their guidance via Paused; a
            // cancellation is a silent shutdown. Either way there is nothing to retry.
            if (pass.Outcome == PassOutcome.HardStop) return;

            // Nothing left to retry means every queued game synced. Because each pass
            // drops synced games from the next retry batch, an empty retry list is a
            // truthful "all done" for the whole original library.
            if (pass.Retry.Count == 0)
            {
                Finished?.Invoke(total, 0, total);
                return;
            }

            // Games are still unsynced — the circuit opened, or scattered transient
            // failures never reached the consecutive limit. Both are retryable, and
            // neither may be reported as a completed walk.
            var failed = pass.Retry.Count;
            var succeeded = total - failed;

            if (resumeAttempts >= _options.MaxResumeAttempts)
            {
                // Out of automatic retries: report honestly instead of claiming success.
                if (pass.Outcome == PassOutcome.CircuitOpen)
                    Paused?.Invoke(
                        "Steam kept returning temporary errors, so the background achievement check " +
                        "has stopped for now. It will try again the next time you open Achievement Tracker.");
                else
                    Finished?.Invoke(succeeded, failed, total);
                return;
            }

            resumeAttempts++;
            // Never resume before Steam's Retry-After deadline: wait at least as long
            // as the longest Retry-After any failure in the pass requested (D-H01).
            var cooldown = _options.ResumeCooldown;
            if (pass.RetryAfter is { } retryAfter && retryAfter > cooldown)
                cooldown = retryAfter;
            // The attempt counter is the only part guaranteed to differ when a retry fails
            // again and re-posts this banner — without it, a failed retry is visually
            // indistinguishable from no retry (owner-observed 20 July 2026).
            if (pass.Outcome == PassOutcome.CircuitOpen)
                Paused?.Invoke(
                    $"Steam is having temporary problems ({pass.LastTransientError}). Pausing the " +
                    $"background achievement check for {Describe(cooldown)}, then " +
                    $"automatically retrying {failed} game(s) " +
                    $"(retry {resumeAttempts} of {_options.MaxResumeAttempts}).");
            else
                Paused?.Invoke(
                    $"{failed} game(s) couldn't be reached ({pass.LastTransientError}); " +
                    $"retry {resumeAttempts} of {_options.MaxResumeAttempts} in " +
                    $"{Describe(cooldown)} ({succeeded} of {total} checked so far).");
            try { await Task.Delay(cooldown, ct).ConfigureAwait(false); }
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
                var state = await _client.GetPlayerAchievementsAsync(_steamId64, appId, ct)
                    .ConfigureAwait(false);
                consecutiveTransientFailures = 0;
                var unlocked = state.Count(a => a.Unlocked);
                if (state.Count > 0)
                {
                    _cache.UpdatePlayerState(_steamId64, appId, state);
                    // The same response already carried the display strings (0.48.9). Storing
                    // them fill-only costs no request and is what lets the unlock history name
                    // a game whose schema is never fetched; it also clears this game's
                    // one-time catch-up eligibility.
                    _cache.FillMissingAchievementNames(_steamId64, appId, state);
                }
                else
                {
                    // CR-15 (audit finding #2): this used to call UpdateGameCounts(…, 0, 0), whose
                    // complete branch ASSIGNS ach_total = 0 over a known total and marks the game
                    // checked at its current last_played — so an empty-but-successful response for
                    // a game that really has achievements relabelled it "No achievements" and kept
                    // the walk away until it was played again. RecordEmptyPlayerStateCheck seals
                    // the row only when nothing stored contradicts the answer.
                    _cache.RecordEmptyPlayerStateCheck(_steamId64, appId);
                }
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
                _diagnostics.WriteException(
                    "Steam", "LibrarySync.Game", ex,
                    severity: ex.IsTransient ? "Warning" : "Error");
                if (!ex.IsTransient)
                {
                    // Hard failures (auth/privacy/malformed) are account-wide, not evidence
                    // against this specific game — stamp the attempt without counting it
                    // toward the per-game auto-skip threshold.
                    _cache.MarkSyncAttempt(_steamId64, appId);
                    Paused?.Invoke($"Steam background sync stopped: {ex.Message}");
                    return new PassResult(PassOutcome.HardStop, retry, lastTransientError, maxRetryAfter);
                }

                // Transient failure: grows the consecutive per-game failure count and
                // auto-skips the game from future automatic checks at the threshold
                // (Steam 500s permanently for some broken/delisted apps). A successful
                // check resets both, so outages cannot permanently skip a healthy game.
                _cache.MarkSyncFailure(_steamId64, appId);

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
            try { await Task.Delay(spacing, ct).ConfigureAwait(false); }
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
