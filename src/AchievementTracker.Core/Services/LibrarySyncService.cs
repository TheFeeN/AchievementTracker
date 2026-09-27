using AchievementTracker.Core.Models;
using AchievementTracker.Core.Steam;
using AchievementTracker.Core.Storage;

namespace AchievementTracker.Core.Services;

public sealed record LibrarySyncOptions(
    TimeSpan CallSpacing,
    TimeSpan ErrorSpacing,
    int ConsecutiveFailureLimit)
{
    /// <summary>
    /// How many times the walk automatically resumes while games remain unsynced —
    /// whether the failure circuit opened or scattered failures simply didn't reach
    /// <see cref="ConsecutiveFailureLimit"/>. Each resume waits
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
/// Slowly walks the Steam library while classifying failures by BLAST RADIUS rather
/// than by whether waiting would help. Only authentication and privacy stop the walk,
/// because only they are account-wide — no other game can succeed until the owner fixes
/// the key or the profile. Every other failure costs that ONE game: it is marked failed,
/// queued for retry, and counted toward a consecutive-failure circuit that pauses instead
/// of hammering a struggling API. Either way the walk resumes after a cooldown (never
/// before a Retry-After deadline), retrying only the games it could not sync, and reports
/// an honest final tally — it never claims completion while games remain unchecked.
/// </summary>
public sealed class LibrarySyncService : IAsyncDisposable
{
    private readonly SteamWebApiClient _client;
    private readonly CacheDb _cache;
    private readonly string _steamId64;
    private readonly LibrarySyncOptions _options;
    private readonly SteamProvisionalUnlocks _provisionalUnlocks;
    private readonly DiagnosticLog _diagnostics;
    private readonly SteamLocalSource? _localSource;
    private CancellationTokenSource? _cts;
    private Task? _run;

    public LibrarySyncService(
        SteamWebApiClient client,
        CacheDb cache,
        string steamId64,
        LibrarySyncOptions? options = null,
        SteamProvisionalUnlocks? provisionalUnlocks = null,
        DiagnosticLog? diagnostics = null,
        SteamLocalSource? localSource = null)
    {
        _client = client;
        _cache = cache;
        _steamId64 = steamId64;
        _options = options ?? LibrarySyncOptions.Default;
        _provisionalUnlocks = provisionalUnlocks ?? new SteamProvisionalUnlocks();
        _diagnostics = diagnostics ?? DiagnosticLog.Current;
        _localSource = localSource;
    }

    /// <summary>appId, unlocked, total (total 0 = game has no achievements, or the answer
    /// was deferred — 0.52.54; the UI consumer Max-clamps, so 0 can never lower a row).
    /// A schema-corroborated empty player state reports the schema's total.</summary>
    public event Action<uint, int, int>? GameSynced;

    /// <summary>The player state already fetched for a background count sync.</summary>
    public event Action<uint, IReadOnlyList<PlayerAchievement>>? StateRefreshed;

    /// <summary>
    /// Local mode only (0.54.16): a game's schema total was learned, but no local Steam data
    /// exists for it on this PC, so the unlocked count is honestly unknown. Deliberately a
    /// separate event from <see cref="GameSynced"/> — its consumer MAXes an unlocked count
    /// onto the row, and any number here would fabricate a zero the account may contradict
    /// on another device. appId, total.
    /// </summary>
    public event Action<uint, int>? GameTotalDiscovered;

    /// <summary>done, queued.</summary>
    public event Action<int, int>? ProgressChanged;

    public event Action<string>? Paused;

    /// <summary>
    /// The walk hard-stopped on an UNCORROBORATED privacy refusal (0.55.3): no game in the pass
    /// had synced, so the profile genuinely looks private. Raised beside <see cref="Paused"/>,
    /// whose status-bar line the next message overwrites; the consumer raises the persistent
    /// Steam-tab banner naming both ways out (Game details to Public, or local mode).
    /// </summary>
    public event Action? PrivacyBlocked;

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

        /// <summary>An account-wide error (auth/privacy) or a cancellation stopped the walk.
        /// A per-game failure must never produce this — see the catch in
        /// <c>RunPassAsync</c>.</summary>
        HardStop,

        /// <summary>Too many consecutive per-game failures — the batch was cut short.</summary>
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

            // Auth/privacy already surfaced their guidance via Paused; a cancellation is
            // a silent shutdown. Either way there is nothing to retry.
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
                    $"Steam is having temporary problems ({pass.LastError}). Pausing the " +
                    $"background achievement check for {Describe(cooldown)}, then " +
                    $"automatically retrying {failed} game(s) " +
                    $"(retry {resumeAttempts} of {_options.MaxResumeAttempts}).");
            else
                Paused?.Invoke(
                    $"{failed} game(s) couldn't be reached ({pass.LastError}); " +
                    $"retry {resumeAttempts} of {_options.MaxResumeAttempts} in " +
                    $"{Describe(cooldown)} ({succeeded} of {total} checked so far).");
            try { await Task.Delay(cooldown, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            batch = pass.Retry;
        }
    }

    private readonly record struct PassResult(
        PassOutcome Outcome, IReadOnlyList<uint> Retry, string LastError,
        TimeSpan? RetryAfter);

    private async Task<PassResult> RunPassAsync(IReadOnlyList<uint> appIds, CancellationToken ct)
    {
        var retry = new List<uint>();
        var lastError = "Steam Web API error";
        // Longest Retry-After any transient failure in this pass asked us to wait.
        // Carried out so the resume cooldown can never fire before Steam's deadline.
        TimeSpan? maxRetryAfter = null;
        var done = 0;
        var consecutiveFailures = 0;
        // Games this pass has successfully read. This is the CORROBORATION that separates a
        // per-app 403 from a genuinely private profile — see the privacy arm in the catch below.
        var succeeded = 0;
        // Privacy refusals seen before any success (STM-07). One is not yet a verdict: Steam can
        // refuse a single app on a public profile, and that app can sit at the head of the batch.
        // These games are held while the walk tries the next ones; a success releases them as
        // per-game failures, and PrivacyCorroborationLimit of them with none in between is a
        // private profile.
        var heldPrivacy = new List<uint>();
        for (var index = 0; index < appIds.Count; index++)
        {
            if (ct.IsCancellationRequested)
                return new PassResult(PassOutcome.HardStop, retry, lastError, maxRetryAfter);

            var appId = appIds[index];
            var spacing = _options.CallSpacing;

            // LOCAL MODE (0.54.16): the whole game is handled by SyncLocalGameAsync — the
            // player endpoint below is the very call the profile's privacy setting refuses.
            // The tail (progress, spacing) and the failure taxonomy are mirrored from the
            // API arm, with one deliberate difference: a Privacy failure can NEVER stop the
            // local walk, because the walk makes no privacy-gated calls — only a rejected
            // API key (Authentication, which the schema endpoint still needs) is account-wide.
            if (_localSource is not null)
            {
                try
                {
                    await SyncLocalGameAsync(appId, ct).ConfigureAwait(false);
                    consecutiveFailures = 0;
                    succeeded++;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return new PassResult(PassOutcome.HardStop, retry, lastError, maxRetryAfter);
                }
                catch (SteamApiException ex)
                {
                    _diagnostics.WriteException(
                        "Steam", "LibrarySync.Game", ex,
                        severity: ex.IsTransient ? "Warning" : "Error");
                    if (ex.Kind == ApiFailureKind.Authentication)
                    {
                        _cache.MarkSyncAttempt(_steamId64, appId);
                        Paused?.Invoke($"Steam background sync stopped: {ex.Message}");
                        return new PassResult(PassOutcome.HardStop, retry, lastError, maxRetryAfter);
                    }
                    _cache.MarkSyncFailure(_steamId64, appId);
                    lastError = ex.Message;
                    consecutiveFailures++;
                    retry.Add(appId);
                    if (ex.RetryAfter is { } localRetryAfter &&
                        (maxRetryAfter is null || localRetryAfter > maxRetryAfter))
                        maxRetryAfter = localRetryAfter;
                    if (consecutiveFailures >= _options.ConsecutiveFailureLimit)
                    {
                        for (var j = index + 1; j < appIds.Count; j++) retry.Add(appIds[j]);
                        return new PassResult(PassOutcome.CircuitOpen, retry, lastError, maxRetryAfter);
                    }
                    spacing = ex.RetryAfter ?? _options.ErrorSpacing;
                }
                done++;
                ProgressChanged?.Invoke(done, appIds.Count);
                try { await Task.Delay(spacing, ct).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    return new PassResult(PassOutcome.HardStop, retry, lastError, maxRetryAfter);
                }
                continue;
            }

            try
            {
                var state = await _client.GetPlayerAchievementsAsync(_steamId64, appId, ct)
                    .ConfigureAwait(false);
                consecutiveFailures = 0;
                succeeded++;
                ReleaseHeldPrivacy(heldPrivacy, retry);
                var unlocked = state.Count(a => a.Unlocked);
                var totalForEvent = state.Count;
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
                    //
                    // Lead 6 (audit 2026-07; owner decision 12 August 2026): that veto has a blind
                    // spot — "no stats" answers a question about THIS REQUEST (this user's state),
                    // and the seal records it as a fact about the GAME. A never-opened title has
                    // neither a stored total nor cached definitions, so nothing can contradict the
                    // seal and a real game reads "No achievements" until it is next played — for
                    // an unplayed title, forever. When nothing stored can veto, corroborate with
                    // the schema first: it is per-GAME and user-independent. Steam calls are
                    // effectively unlimited here (owner rule, 27 July 2026), and the call is paid
                    // only on the seal path, never on the contradicted one.
                    if (_cache.HasAchievementEvidence(_steamId64, appId))
                    {
                        // Something stored already says the game has achievements: unchanged
                        // behaviour — the guard inside keeps the row and stamps the attempt.
                        _cache.RecordEmptyPlayerStateCheck(_steamId64, appId);
                    }
                    else
                    {
                        int? schemaTotal;
                        try
                        {
                            schemaTotal = (await _client.GetSchemaForGameAsync(appId, ct)
                                .ConfigureAwait(false)).Count;
                        }
                        catch (SteamApiException ex)
                        {
                            // The player call just succeeded, so this is a wobble on the
                            // corroborating call only. Fail toward RETRY (unknown total, the
                            // UnknownRetry cadence), never toward sealing — and not toward the
                            // failure circuit either, because this game's own check did not fail.
                            schemaTotal = null;
                            _diagnostics.WriteException(
                                "Steam", "LibrarySync.SchemaCorroborate", ex, severity: "Warning");
                        }

                        if (schemaTotal > 0)
                        {
                            // The schema says the game HAS achievements this user hasn't touched:
                            // record the truthful 0-of-N (owner decision: the total only, no
                            // definitions). A successful check, sealed like any other — ShouldSync
                            // re-checks when the game is next played, and a later empty answer now
                            // has a stored total to take the contradicted branch above.
                            _cache.UpdateGameCounts(_steamId64, appId, 0, schemaTotal.Value);
                            totalForEvent = schemaTotal.Value;
                        }
                        else if (schemaTotal == 0)
                        {
                            // The schema agrees the game has no achievements — the seal is
                            // truthful, and it keeps the walk from re-asking about the ~109
                            // achievement-less titles every pass (the CR-15 behaviour).
                            _cache.RecordEmptyPlayerStateCheck(_steamId64, appId);
                        }
                        else
                        {
                            _cache.MarkSyncAttempt(_steamId64, appId);
                        }
                    }
                }
                _provisionalUnlocks.Confirm(appId, state);
                StateRefreshed?.Invoke(appId, state);
                GameSynced?.Invoke(appId, unlocked, totalForEvent);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return new PassResult(PassOutcome.HardStop, retry, lastError, maxRetryAfter);
            }
            catch (SteamApiException ex)
            {
                _diagnostics.WriteException(
                    "Steam", "LibrarySync.Game", ex,
                    severity: ex.IsTransient ? "Warning" : "Error");
                // ⚠ AUTHENTICATION is account-wide; PRIVACY IS NOT, and the old code treated
                // them alike. Bug SDHJ9Z (a friend's FIRST sync, 15 August 2026) proved it:
                // his diagnostics show a live 505-game library walk and 520-row achievement
                // loads, then — nineteen seconds later — HTTP 403 "not public" for individual
                // appids. Steam genuinely answers 403 for a single app on a public profile.
                // One such app ended his entire first sync under a message telling him to fix
                // a privacy setting that was already correct.
                //
                // The corroboration is free and already in hand: if ANY game in this pass has
                // been read successfully, the profile is demonstrably public, so this 403 is a
                // fact about THIS APP, not the account — fall through to the per-game arm,
                // which marks it, queues a retry and lets the walk carry on. Only an
                // UNCORROBORATED privacy failure still looks like a genuinely private profile,
                // and only that still stops automatic sync.
                //
                // This is the third instance of one recurring class here — an answer about a
                // single REQUEST recorded as a fact about a wider scope. See CR-14/0.48.18
                // (per-response faults read as account-wide) and register item 3/0.52.54
                // (IsNoStatsError reading a request answer as a fact about the GAME). The fix
                // is the same every time: corroborate before generalising.
                var privacyIsPerGame = ex.Kind == ApiFailureKind.Privacy && succeeded > 0;
                // STM-07 (code review 26 September 2026): "a success earlier in THIS pass" made
                // the corroboration depend on batch order, so one per-app 403 at the head of the
                // batch stopped the walk and raised the private-profile banner on a public
                // profile. An uncorroborated refusal is now held while the walk tries the next
                // game; it becomes a verdict only after PrivacyCorroborationLimit refusals with no
                // success, or on the batch's last game (a private profile refuses every app).
                if (ex.Kind == ApiFailureKind.Privacy && !privacyIsPerGame &&
                    heldPrivacy.Count + 1 < PrivacyCorroborationLimit && index + 1 < appIds.Count)
                {
                    _cache.MarkSyncAttempt(_steamId64, appId);
                    heldPrivacy.Add(appId);
                    lastError = ex.Message;
                    done++;
                    ProgressChanged?.Invoke(done, appIds.Count);
                    try { await Task.Delay(ex.RetryAfter ?? _options.ErrorSpacing, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException)
                    {
                        return new PassResult(PassOutcome.HardStop, retry, lastError, maxRetryAfter);
                    }
                    continue;
                }
                if (ex.StopsAutomaticSync && !privacyIsPerGame)
                {
                    // Genuinely account-wide: no other game can succeed until the owner fixes
                    // the key or the profile, so ending the walk is right. Stamp the attempt
                    // without counting it toward the per-game auto-skip threshold — this game
                    // did nothing wrong.
                    _cache.MarkSyncAttempt(_steamId64, appId);
                    Paused?.Invoke($"Steam background sync stopped: {ex.Message}");
                    if (ex.Kind == ApiFailureKind.Privacy) PrivacyBlocked?.Invoke();
                    return new PassResult(PassOutcome.HardStop, retry, lastError, maxRetryAfter);
                }

                // Everything else is a per-RESPONSE fault, and that distinction is the whole
                // reason SteamApiException.StopsAutomaticSync exists (CR-14/0.48.18). This arm
                // used to test !IsTransient, which swept MalformedResponse and the Unknown
                // default arm of the client's status switch in with auth and privacy — so ONE
                // delisted app answering 400 or 404, or one unparseable body, ended the ENTIRE
                // library walk with no retry and no Finished, under a message that reads as
                // account-wide. The comment that used to sit here even called malformed
                // "account-wide", which it is not. This is the 0.48.18 shape one layer up:
                // 0.48.18 fixed the identical misclassification in UnlockWatcher and this
                // caller was never brought across (audit 2026-07, confirmed real, left open
                // deliberately pending an owner decision).
                //
                // Transient and per-game failures now share this arm: the game is marked
                // failed (the auto-skip retires a permanently broken app over time), queued
                // for retry, and counted toward the consecutive-failure circuit. COUNTING
                // THEM IS DELIBERATE (owner decision, 4 August 2026): a CLUSTER of malformed
                // responses is the signature of Steam itself misbehaving, and letting it open
                // the circuit bounds how many healthy games get failure-marked before the walk
                // backs off. Scattered delisted apps never trip a CONSECUTIVE counter, because
                // any success resets it, so they cost nothing.
                _cache.MarkSyncFailure(_steamId64, appId);

                lastError = ex.Message;
                consecutiveFailures++;
                retry.Add(appId);
                if (ex.RetryAfter is { } retryAfter &&
                    (maxRetryAfter is null || retryAfter > maxRetryAfter))
                    maxRetryAfter = retryAfter;
                if (consecutiveFailures >= _options.ConsecutiveFailureLimit)
                {
                    // Everything after the current game was never attempted, so it
                    // belongs in the retry batch alongside the games that just failed.
                    for (var j = index + 1; j < appIds.Count; j++) retry.Add(appIds[j]);
                    retry.AddRange(heldPrivacy);
                    return new PassResult(PassOutcome.CircuitOpen, retry, lastError, maxRetryAfter);
                }
                spacing = ex.RetryAfter ?? _options.ErrorSpacing;
            }

            done++;
            ProgressChanged?.Invoke(done, appIds.Count);
            try { await Task.Delay(spacing, ct).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                return new PassResult(PassOutcome.HardStop, retry, lastError, maxRetryAfter);
            }
        }
        // Held refusals never met a success or a verdict (the pass ended on some other failure):
        // they are still unchecked, so they ride the retry batch.
        retry.AddRange(heldPrivacy);
        return new PassResult(PassOutcome.Completed, retry, lastError, maxRetryAfter);
    }

    /// <summary>How many privacy refusals with no success in between make a private profile
    /// (STM-07). A private profile refuses every app, so the cost of waiting is two calls.</summary>
    internal const int PrivacyCorroborationLimit = 3;

    // A success proves the profile is public, so every held refusal was about its own app:
    // it joins the per-game arm's bookkeeping (failure mark for the auto-skip, and a retry).
    private void ReleaseHeldPrivacy(List<uint> held, List<uint> retry)
    {
        foreach (var appId in held)
        {
            _cache.MarkSyncFailure(_steamId64, appId);
            retry.Add(appId);
        }
        held.Clear();
    }

    /// <summary>
    /// One game's local-mode check (0.54.16): the total and definitions come from the public
    /// per-game schema, the player's state from this PC's Steam client files, and the player
    /// endpoint is never called — it is the thing the profile's privacy setting refuses.
    /// A game with local data persists through the same monotonic merge as a live response
    /// and reports GameSynced/StateRefreshed; one without persists the schema total over an
    /// untouched (NULL) unlocked count and reports GameTotalDiscovered, so the row can say
    /// "? / N" instead of claiming a zero. Unlock HISTORY is deliberately not seeded from
    /// local files (owner decision, 28 August 2026): the feed accrues from live play onward.
    /// </summary>
    private async Task SyncLocalGameAsync(uint appId, CancellationToken ct)
    {
        var defs = await _client.GetSchemaForGameAsync(appId, ct).ConfigureAwait(false);
        if (defs.Count == 0)
        {
            // The schema is the user-independent record: the game has no achievements
            // (the CR-15 guard inside still refuses when stored evidence contradicts it).
            _cache.RecordEmptyPlayerStateCheck(_steamId64, appId);
            GameSynced?.Invoke(appId, 0, 0);
            return;
        }

        var localState = _localSource!.TryReadState(appId);
        var state = localState ?? [];
        // Defs (and any state) persist through the same monotonic merge as a live save;
        // the schema's count is then assigned as the authoritative total, because the
        // local files may list fewer rows than the game has.
        _cache.SaveSnapshot(_steamId64, new GameAchievementSnapshot(
            appId, defs,
            state.ToDictionary(a => a.ApiName, StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
            DateTimeOffset.UtcNow));
        if (localState is null)
        {
            _cache.UpdateGameTotalOnly(_steamId64, appId, defs.Count);
            GameTotalDiscovered?.Invoke(appId, defs.Count);
            return;
        }

        var unlocked = state.Count(a => a.Unlocked);
        _cache.UpdateGameCounts(_steamId64, appId, unlocked, defs.Count);
        // The librarycache carries real display text; storing it fill-only is what lets
        // the unlock history name a game whose schema entry is ever incomplete.
        _cache.FillMissingAchievementNames(_steamId64, appId, state);
        // Local files showing an unlock is the only confirmation this mode can ever have.
        _provisionalUnlocks.Confirm(appId, state);
        StateRefreshed?.Invoke(appId, state);
        GameSynced?.Invoke(appId, unlocked, defs.Count);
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
