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

    /// <summary>
    /// The active-title fast lane's cadence (owner-chosen 15 s, 1 August 2026, on the
    /// probe's ~3 s propagation verdict — docs/RTA-PLAYSTATION.md). Only the one matched
    /// title's STATE-ONLY endpoint is polled this often; the 60 s presence/activity poll
    /// is untouched as the global fallback.
    /// </summary>
    public TimeSpan FastPollInterval { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// The doc's "long cool-down after rate limiting": a 429 suspends the fast lane for
    /// at least this long (or Sony's Retry-After, whichever is longer). The normal
    /// 60 s poll keeps running — losing the fast lane must never lose unlock detection.
    /// </summary>
    public TimeSpan FastPollRateLimitFloor { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Presence polls on its own cadence (owner-chosen 30 s, 1 August 2026), decoupled
    /// from the configured trophy-activity poll: game-START detection — the banner, the
    /// session recorder, and the fast lane engaging — is governed by this interval, so
    /// halving it halves the notice delay at the cost of two cheap requests a minute.
    /// The trophy-activity page keeps the configured 60 s minimum.
    /// </summary>
    public TimeSpan PresenceInterval { get; init; } = TimeSpan.FromSeconds(30);

    public static PsnWatcherOptions Default { get; } = new(
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(60),
        TimeSpan.FromMinutes(15));
}

/// <summary>
/// The PlayStation tracking line (the 0.46.12/0.48.28 precedent: user-visible wording
/// lives in Core and is check-pinned). While the fast lane covers the active title the
/// line must say what is really watching it — claiming the configured 60 s cadence
/// during 15 s coverage is exactly the dishonesty 0.48.27 removed on Xbox.
/// </summary>
public static class PsnPollStatus
{
    /// <param name="runningIsSelected">
    /// The PlayStation twin of register item 20 (owner order 14 Aug 2026, mirroring the
    /// Xbox rule of 0.52.73): when the RUNNING title is also the SELECTED one, its name
    /// is already on screen twice more (pane header and tracking banner), so the line
    /// keeps only the state. The name stays whenever they differ — then this line is
    /// the only place the running title is visible.
    /// </param>
    public static string Line(string gameName, int configuredPollSeconds,
        bool fastCovered, TimeSpan fastInterval, int minimumPollSeconds = 60,
        bool runningIsSelected = false)
    {
        // A title carrying its own colon beside the "PlayStation:" prefix rendered two
        // colons in one line; the em-dash prefix carries that case (the 0.52.73 rule).
        var subject = runningIsSelected ? "" : gameName + " ";
        var prefix = subject.Contains(':') ? "PlayStation - " : "PlayStation: ";
        if (!fastCovered)
        {
            // Pre-fast-lane wording, byte-identical in the named colon-less case.
            return $"{prefix}{subject}active, checking trophies every " +
                   $"{Math.Max(minimumPollSeconds, configuredPollSeconds)} s.";
        }

        return $"{prefix}{subject}active, checking trophies every " +
               $"{(int)fastInterval.TotalSeconds} s while you play.";
    }

    /// <summary>
    /// Whether a status line is one of ours, so the caller may safely replace it when the
    /// game stops. Same rule and same reason as <c>XboxPollStatus.IsTrackingLine</c> — the
    /// idle path must never stomp an outage warning, an auth prompt or a sync summary.
    /// </summary>
    public static bool IsTrackingLine(string? line) =>
        line is not null
        && (line.StartsWith("PlayStation: ", StringComparison.Ordinal)
            // The colon-bearing-title form (the 0.52.73 rule, PlayStation twin).
            || line.StartsWith("PlayStation - ", StringComparison.Ordinal))
        && line.Contains(" active, ", StringComparison.Ordinal);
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
        DiagnosticLog? diagnostics = null,
        Func<(string NpCommunicationId, string NpServiceName)?>? fastPollTarget = null,
        Func<string, string, CancellationToken, Task<IReadOnlyList<PsnTrophyState>>>? fetchEarnedStates = null)
    {
        _source = source;
        _cache = cache;
        _accountId = accountId;
        _pollIntervalSeconds = pollIntervalSeconds;
        _options = options ?? PsnWatcherOptions.Default;
        _diagnostics = diagnostics ?? DiagnosticLog.Current;
        _fastPollTarget = fastPollTarget;
        _fetchEarnedStates = fetchEarnedStates;
    }

    // The active-title fast lane (owner-approved 1 August 2026 after the propagation
    // probe measured Sony's console→PSN lag at ~3 s; design: docs/RTA-PLAYSTATION.md
    // §"If the probe is positive"). Both seams follow the 0.48.2 rtaCovered pattern:
    // null (the default) means the lane does not exist and behavior is byte-identical.
    // The VM supplies the presence-MATCHED title through fastPollTarget — ambiguous or
    // absent matches yield null and the lane stays quiet (doc suspension rule 7).
    private readonly Func<(string NpCommunicationId, string NpServiceName)?>? _fastPollTarget;
    private readonly Func<string, string, CancellationToken, Task<IReadOnlyList<PsnTrophyState>>>? _fetchEarnedStates;
    private DateTimeOffset _lastFastPoll = DateTimeOffset.MinValue;
    private DateTimeOffset _fastCooldownUntil = DateTimeOffset.MinValue;
    private TimeSpan _fastBackoff = TimeSpan.Zero;
    private int _fastFailures;
    private string? _fastTitleId;
    private string? _fastServiceName;
    private HashSet<int>? _fastEarned;      // baseline earned ids, from the CACHED snapshot
    private Dictionary<int, PsnTrophyState>? _fastStates;
    private IReadOnlyList<PsnTrophyDef>? _fastDefs;
    private bool _fastCovered;

    /// <summary>Raised on transitions of "the fast lane is actively covering a title" —
    /// drives the tracking line, the 0.48.28 CoverageChanged precedent.</summary>
    public event Action<bool>? FastCoverageChanged;

    /// <summary>Raised after EVERY successful fast poll, changed or not — the
    /// "Last trophy sync" stamp must not read "never" while the lane is checking
    /// every 15 s (the 0.48.28 honesty rule applied to the sync-age tooltip).</summary>
    public event Action? FastPollSucceeded;

    /// <summary>npCommunicationId, trophy def, earned state (time + rarity).</summary>
    public event Action<string, PsnTrophyDef, PsnTrophyState>? TrophyEarned;

    /// <summary>
    /// Raised before a batch's TrophyEarned events: the one trophy id of that batch that may
    /// carry "100% COMPLETED!" (code review PSR-09, owner decision D3). The row is updated with
    /// the whole batch first, so without this every trophy in it read as completing the set.
    /// </summary>
    public event Action<string, int>? CompletionCarrierChosen;

    private void RaiseBatch(string npCommunicationId, List<(PsnTrophyDef Def, PsnTrophyState State)> batch)
    {
        if (batch.Count == 0) return;
        var carrier = Models.UnlockCelebrations.CompletionCarrier(
            [.. batch.Select(b => (b.Def.Type, b.State.EarnedAt))]);
        CompletionCarrierChosen?.Invoke(npCommunicationId, batch[carrier].Def.TrophyId);
        foreach (var (def, state) in batch) TrophyEarned?.Invoke(npCommunicationId, def, state);
    }

    /// <summary>Fresh snapshot for a title whose trophies just changed.</summary>
    public event Action<PsnSnapshot>? StateRefreshed;

    /// <summary>Titles from the activity poll (keeps library rows/ordering current).</summary>
    public event Action<IReadOnlyList<PsnGame>>? TitlesRefreshed;

    public event Action<PsnPresence>? PresenceChanged;

    public event Action<string>? StatusChanged;

    /// <summary>
    /// Raised when Sony refuses the saved NPSSO/refresh chain on consecutive
    /// attempts (the streak threshold below). Carries renewal guidance for a
    /// persistent PlayStation-tab prompt. The loop KEEPS RETRYING on the ordinary
    /// backoff (0.52.10) — Sony's authorize endpoint demonstrably refuses a VALID
    /// token intermittently, so a refusal is evidence, not a verdict; a later
    /// success raises <see cref="AuthRecovered"/> and withdraws the prompt.
    /// </summary>
    public event Action<string>? AuthRequired;

    /// <summary>
    /// Raised when a sign-in refusal streak that reached the prompt ends in an
    /// authenticated success — the renewal prompt must be withdrawn, and automatic
    /// trophy syncing has already resumed by the time this fires.
    /// </summary>
    public event Action? AuthRecovered;

    /// <summary>
    /// True while the refusal streak has reached the prompt threshold and no
    /// authenticated call has succeeded since. No longer terminal (0.52.10): the
    /// 7 Aug 2026 log showed the same NPSSO refused at 19:17/19:21/19:45 and
    /// accepted at 19:46, so the old stop-on-first-refusal killed whole runs
    /// over Sony-side flakiness.
    /// </summary>
    public bool AuthFailed { get; private set; }

    /// <summary>
    /// Consecutive sign-in refusals before the renewal prompt rises (the 0.52.9
    /// two-strike idiom applied to auth: one blip is not an expiry).
    /// </summary>
    public const int AuthFailureThreshold = 2;

    /// <summary>
    /// Raised on EVERY authenticated success (code review M8): the pane's own loads keep a
    /// refusal streak too, and a banner they raised must clear when the sign-in is seen to work,
    /// which <see cref="AuthRecovered"/> (the watcher's own streak only) cannot tell them.
    /// </summary>
    public event Action? AuthConfirmed;

    private int _authStrikes;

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
        var lastPresencePoll = DateTimeOffset.MinValue;
        var backoff = TimeSpan.Zero;
        var knownUpdated = new Dictionary<string, DateTimeOffset>(
            _cache.GetPsnActivityCheckpoints(_accountId), StringComparer.OrdinalIgnoreCase);
        var pending = new Dictionary<string, PendingTitleRefresh>(StringComparer.OrdinalIgnoreCase);
        var firstPoll = true;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (Volatile.Read(ref _isPaused) == 1)
                {
                    await Task.Delay(_options.TickInterval, ct).ConfigureAwait(false);
                    continue;
                }

                var now = DateTimeOffset.UtcNow;
                // Presence on its own faster cadence (owner-chosen 30 s): game-start
                // detection must not wait for the heavier trophy-activity interval.
                // Failures stretch the next look (psn-3); a success snaps it back.
                var presenceDue = now - lastPresencePoll >= PresenceRetryDelay(
                    _options.PresenceInterval,
                    Volatile.Read(ref _presenceFailureStreak),
                    _lastPresenceRetryAfter);
                // An unconfirmed stop is settled on the NEXT tick rather than a full
                // presence interval later — but only while the lane is healthy, so a
                // confirm can never turn a failing endpoint into a five-second retry
                // loop. On a failure the streak suppresses this, the ordinary backoff
                // takes over, and the flag stays armed until a read actually succeeds.
                var confirmDue = Volatile.Read(ref _presenceConfirmPending) == 1
                    && Volatile.Read(ref _presenceFailureStreak) == 0;
                if (presenceDue || confirmDue)
                {
                    lastPresencePoll = now;
                    await PollPresenceAsync(ct).ConfigureAwait(false);
                }

                if (now - lastPoll >= PollInterval())
                {
                    lastPoll = now;
                    var recent = await _source.GetTrophyTitlesAsync(ActivityPageSize, ct)
                        .ConfigureAwait(false);
                    NoteAuthenticatedSuccess();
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

                await FastPollTickAsync(now, ct).ConfigureAwait(false);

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
                // 0.52.10: a refusal joins the ordinary backoff-retry path instead of
                // killing the run. Strikes count CONSECUTIVE refusals only — the reset
                // sites are every authenticated success the loop owns (presence,
                // activity titles, fast poll). The prompt rises exactly once per
                // streak, at the threshold.
                _authStrikes++;
                if (_authStrikes == AuthFailureThreshold)
                {
                    _diagnostics.WriteException("PlayStation", "Watcher.Authentication", ex);
                    AuthFailed = true;
                    var guidance = PsnApiException.AuthRequiredMessage(ex.Message);
                    StatusChanged?.Invoke(guidance);
                    AuthRequired?.Invoke(guidance);
                }
                else
                {
                    _diagnostics.WriteException(
                        "PlayStation", "Watcher.Authentication", ex, severity: "Warning");
                    // Past the threshold the guidance line and banner are already up —
                    // never stomp them with per-retry chatter.
                    if (!AuthFailed) StatusChanged?.Invoke($"PSN sync: {ex.Message}");
                }
                try { await Task.Delay(backoff = NextBackoff(backoff), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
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

    // Audit 2026-08 `psn-3` (fixed 14 August 2026): the presence lane was the ONE lane with
    // no failure pacing at all — every non-auth failure logged, wrote the raw message to the
    // status line, and the 30 s cadence hammered on regardless, with RetryAfter discarded.
    // The trigger the finding hypothesised (an "appear offline" 403 loop) was REFUTED by the
    // owner's own PS5 test, so this is insurance in the `0.52.72` recycler-ladder spirit:
    // consecutive failures stretch the next look (doubling, capped), a service-stated
    // RetryAfter floors it, and the failure list and status line get ONE entry per stretch
    // rather than one per 30 s. A success resets everything.
    private int _presenceFailureStreak;

    /// <summary>
    /// When the NEXT presence look is allowed, as a delay from the last: the base cadence
    /// doubled per consecutive failure (capped at five minutes, or the base when the owner
    /// chose something slower), floored by whatever RetryAfter the service stated.
    /// </summary>
    public static TimeSpan PresenceRetryDelay(
        TimeSpan baseInterval, int failureStreak, TimeSpan? retryAfter)
    {
        var capped = TimeSpan.FromTicks(Math.Max(
            baseInterval.Ticks,
            Math.Min(
                TimeSpan.FromMinutes(5).Ticks,
                baseInterval.Ticks << Math.Min(Math.Max(failureStreak, 0), 10))));
        return retryAfter is { } stated && stated > capped ? stated : capped;
    }

    private async Task PollPresenceAsync(CancellationToken ct)
    {
        try
        {
            var presence = await _source.GetPresenceAsync(_accountId, ct).ConfigureAwait(false);
            NoteAuthenticatedSuccess();
            if (Interlocked.Exchange(ref _presenceFailureStreak, 0) > 0)
            {
                _diagnostics.WriteNote(
                    "PlayStation", "Watcher.Presence", "Presence lane recovered.");
            }
            _lastPresenceRetryAfter = null;
            // The sticky confirm is cleared only after a read SUCCEEDS, so a failure in
            // the retry band can never lose the corroboration this hold is waiting for
            // (the Xbox U-POKELOST rule, applied here for the same reason).
            Volatile.Write(ref _presenceConfirmPending, 0);
            PresenceChanged?.Invoke(HoldUnconfirmedEnd(presence));
        }
        catch (PsnApiException ex) when (ex.Unauthorized)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Presence/privacy failure must not stop trophy activity polling — and a
            // STRETCH of failures is one event, not one per cadence tick.
            var streak = Interlocked.Increment(ref _presenceFailureStreak);
            _lastPresenceRetryAfter = (ex as PsnApiException)?.RetryAfter;
            if (streak == 1)
            {
                _diagnostics.WriteException(
                    "PlayStation", "Watcher.Presence", ex, severity: "Warning");
                StatusChanged?.Invoke($"PSN presence: {ex.Message}");
            }
        }
    }

    private TimeSpan? _lastPresenceRetryAfter;

    /// <summary>The last presence read that actually NAMED a game, or null.</summary>
    private PsnPresence? _lastPlayingPresence;

    /// <summary>A read has claimed the game stopped and nothing has corroborated it yet.</summary>
    private bool _endUnconfirmed;

    /// <summary>
    /// Set when a hold begins: the loop takes its next presence look on the very next tick
    /// instead of waiting out <see cref="PsnWatcherOptions.PresenceInterval"/>, so the claim
    /// is settled in about five seconds either way. Cleared only after a read succeeds.
    /// </summary>
    private int _presenceConfirmPending;

    /// <summary>
    /// CONFIRM BEFORE BELIEVING A QUIT, the PlayStation half (owner-directed 21 Aug 2026,
    /// after the Xbox defect it mirrors was diagnosed the same evening).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The defect.</b> A single presence read that came back not playing ended a live
    /// session outright: <c>PsnViewModel.OnPresenceChanged</c> cleared the now-playing
    /// banner and the tracking line, dropped the fast lane's target, and reported
    /// <c>(null, null)</c> to the session recorder, which then went dormant and published a
    /// recap card for a session still in progress. Nothing corroborated that sample, and
    /// Sony's presence is exactly as capable of a momentary blank as Microsoft's.
    /// </para>
    /// <para>
    /// <b>The rule.</b> The first read that stops naming a held game is a CLAIM: the held
    /// presence is republished unchanged, a confirming read is armed for the next tick, and
    /// nothing downstream learns of a quit. Only a second read that also declines to name
    /// it publishes the stop. At most ONE extra request per transition — the flag is set
    /// once per hold, and the confirm either restores the game or ends it.
    /// </para>
    /// <para>
    /// Retention, not fabrication: what is republished is a presence Sony really sent. The
    /// Xbox twin (<c>XboxWatcher.HoldUnconfirmedEnds</c>) holds per title because Xbox
    /// reports a SET; PlayStation reports one title, so the whole record is held or none of
    /// it is. Unlike Xbox there is no cadence half to fix here — the PlayStation presence
    /// poll is a flat 30 s whether or not anything is running, so a wrong state was already
    /// bounded at one interval rather than the five minutes Xbox could sit at.
    /// </para>
    /// </remarks>
    private PsnPresence HoldUnconfirmedEnd(PsnPresence read)
    {
        var playing = read.IsOnline && !string.IsNullOrWhiteSpace(read.GameName);
        if (playing)
        {
            if (_endUnconfirmed)
            {
                _diagnostics.WriteNote("PlayStation", "Watcher.Presence",
                    $"{read.GameName}: named again on the next read — the gap was a "
                    + "flicker and no stop was published");
            }
            _endUnconfirmed = false;
            _lastPlayingPresence = read;
            return read;
        }

        if (_lastPlayingPresence is { } held && !_endUnconfirmed)
        {
            _endUnconfirmed = true;
            Volatile.Write(ref _presenceConfirmPending, 1);
            _diagnostics.WriteNote("PlayStation", "Watcher.Presence",
                $"{held.GameName}: a presence read stopped naming it — held pending one "
                + "confirming read before any stop is published");
            return held;
        }

        _endUnconfirmed = false;
        _lastPlayingPresence = null;
        return read;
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

        // The full path just rewrote the covered title's truth — reload the fast lane's
        // baseline from the fresh cache (same loop thread) so it never re-diffs stale
        // state. RecordPsnUnlock would dedupe anyway; this keeps the diff honest.
        if (string.Equals(_fastTitleId, title.NpCommunicationId, StringComparison.OrdinalIgnoreCase))
            LoadFastBaseline(title.NpCommunicationId, title.NpServiceName);

        var batch = new List<(PsnTrophyDef, PsnTrophyState)>();
        foreach (var state in snapshot.PlayerState.Values)
        {
            if (!state.Earned || previouslyEarned.Contains(state.TrophyId)) continue;

            var earnedAt = state.EarnedAt ?? DateTimeOffset.Now;
            if (!_cache.RecordPsnUnlock(_accountId, title.NpCommunicationId, state.TrophyId, earnedAt)) continue;
            if (!notifyNewUnlocks) continue;

            var def = snapshot.Defs.FirstOrDefault(d => d.TrophyId == state.TrophyId)
                      ?? new PsnTrophyDef(state.TrophyId, "bronze", $"Trophy {state.TrophyId}", "", "", false, null);
            batch.Add((def, state));
        }
        RaiseBatch(title.NpCommunicationId, batch);
        return true;
    }

    /// <summary>
    /// One fast-lane tick. Rides the 5 s loop tick; fires a STATE-ONLY poll of the one
    /// matched active title every FastPollInterval. Definitions always come from the
    /// cache (doc rule 4) — a title with no cached snapshot is simply not covered until
    /// the ordinary activity path fetches it. New unlocks take the exact
    /// RefreshTitleAsync shape: save first, then RecordPsnUnlock dedupe, then raise —
    /// so the fast lane and the 60 s path can race without a duplicate toast (rule 5).
    /// </summary>
    private async Task FastPollTickAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (_fastPollTarget is null || _fetchEarnedStates is null) return;

        var target = _fastPollTarget();
        var coolingDown = now < _fastCooldownUntil;
        if (target is { } active && !coolingDown)
        {
            if (!string.Equals(_fastTitleId, active.NpCommunicationId, StringComparison.OrdinalIgnoreCase))
                LoadFastBaseline(active.NpCommunicationId, active.NpServiceName);
        }
        else
        {
            _fastTitleId = null;
            _fastEarned = null;
            _fastStates = null;
            _fastDefs = null;
        }

        var covered = target is not null && !coolingDown && _fastEarned is not null;
        if (covered != _fastCovered)
        {
            _fastCovered = covered;
            FastCoverageChanged?.Invoke(covered);
        }
        if (!covered || now - _lastFastPoll < _options.FastPollInterval) return;

        _lastFastPoll = now;
        try
        {
            var states = await _fetchEarnedStates(_fastTitleId!, _fastServiceName!, ct)
                .ConfigureAwait(false);
            _fastFailures = 0;
            _fastBackoff = TimeSpan.Zero;
            NoteAuthenticatedSuccess();
            FastPollSucceeded?.Invoke();

            var fresh = states.Where(s => s.Earned && !_fastEarned!.Contains(s.TrophyId)).ToList();
            if (fresh.Count == 0) return;

            // AUDIT ROUND 2, `psn-2`. A newly-earned trophy the cached defs do not know PROVES
            // the baseline is a strict subset of the live list — post-launch DLC, or Sony adding
            // trophies — which is the precondition of the whole finding. This lane cannot name
            // or tier that trophy, and everything below is irreversible: the merged snapshot is
            // SAVED, `RecordPsnUnlock` marks the trophy recorded, and `RefreshTitleAsync` then
            // computes `previouslyEarned` FROM THAT CACHE and skips it — so the degraded
            // announcement was the only one the owner would ever get, permanently, with a
            // platinum arriving tiered "bronze" because the fabricated def said so.
            //
            // The guard sits ABOVE the merge deliberately. Detecting it later cannot help: by
            // then the save has happened and the ordinary activity path is already blinded. So
            // nothing is written, nothing is announced, and the lane's baseline is dropped —
            // `RefreshTitleAsync` fetches the full snapshot for any title whose
            // lastUpdatedDateTime moved (which this trophy just did), records the unlock and
            // announces it with its REAL name and tier, then reloads this baseline itself.
            if (fresh.Exists(s => !_fastDefs!.Any(d => d.TrophyId == s.TrophyId)))
            {
                _diagnostics.WriteNote("PlayStation", "Watcher.FastPoll.StaleDefs",
                    $"{_fastTitleId}: a newly earned trophy is absent from the cached definitions; " +
                    "deferring to the full refresh so it can be named and tiered correctly.");
                _fastTitleId = null;
                _fastDefs = null;
                _fastStates = null;
                _fastEarned = null;
                return;
            }

            // Merge and persist BEFORE raising, the RefreshTitleAsync order. The state
            // write inside SavePsnSnapshot is a monotone upsert and the defs are the
            // cached set verbatim, so the save cannot shrink anything (CR-12).
            foreach (var state in states) _fastStates![state.TrophyId] = state;
            var merged = new PsnSnapshot(
                _fastTitleId!, _fastDefs!, _fastStates!, DateTimeOffset.UtcNow, IsComplete: false);
            _cache.SavePsnSnapshot(_accountId, merged);
            StateRefreshed?.Invoke(merged);

            var batch = new List<(PsnTrophyDef, PsnTrophyState)>();
            foreach (var state in fresh)
            {
                _fastEarned!.Add(state.TrophyId);
                var earnedAt = state.EarnedAt ?? DateTimeOffset.Now;
                if (!_cache.RecordPsnUnlock(_accountId, _fastTitleId!, state.TrophyId, earnedAt)) continue;

                // No fabricated def. The guard above guarantees a real one exists; this is the
                // belt-and-braces arm, and it stays SILENT rather than inventing "Trophy 42"
                // typed "bronze" — announcing a trophy this lane cannot name is exactly the
                // defect (`psn-2`), and a wrong permanent announcement is worse than none.
                if (_fastDefs!.FirstOrDefault(d => d.TrophyId == state.TrophyId) is not { } def)
                    continue;
                batch.Add((def, state));
            }
            RaiseBatch(_fastTitleId!, batch);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (PsnApiException ex) when (ex.Unauthorized)
        {
            throw; // the loop's auth handler stops ALL automatic traffic
        }
        catch (PsnApiException ex) when (ex.RetryAfter is { } retryAfter)
        {
            // Doc rule 6: explicit 429 handling with a LONG cool-down. Only the fast
            // lane suspends — the 60 s poll continues, so detection is never lost.
            _fastCooldownUntil = now + Max(NormalizeRetryAfter(retryAfter), _options.FastPollRateLimitFloor);
            _diagnostics.WriteException("PlayStation", "Watcher.FastPoll.RateLimited", ex, severity: "Warning");
        }
        catch (Exception ex)
        {
            _diagnostics.WriteException("PlayStation", "Watcher.FastPoll", ex, severity: "Warning");
            if (++_fastFailures >= 3)
            {
                _fastFailures = 0;
                _fastBackoff = NextBackoff(_fastBackoff);
                _fastCooldownUntil = now + _fastBackoff;
            }
        }
    }

    private void LoadFastBaseline(string npCommunicationId, string npServiceName)
    {
        _fastTitleId = null;
        _fastEarned = null;
        _fastStates = null;
        _fastDefs = null;
        if (_cache.TryLoadPsnSnapshot(_accountId, npCommunicationId) is not { } cached
            || cached.Defs.Count == 0)
        {
            return; // no cached defs — the activity path fetches the full snapshot first
        }

        _fastTitleId = npCommunicationId;
        _fastServiceName = npServiceName;
        _fastStates = new Dictionary<int, PsnTrophyState>(cached.PlayerState);
        _fastEarned = new HashSet<int>(
            cached.PlayerState.Values.Where(s => s.Earned).Select(s => s.TrophyId));
        _fastDefs = cached.Defs;
    }

    /// <summary>
    /// Any successful authenticated call proves the saved NPSSO still works, so it
    /// resets the consecutive-refusal streak — and if the renewal prompt was raised,
    /// withdraws it (0.52.10: a refusal streak can be Sony-side flakiness, not
    /// expiry, and the owner must not be trained to ignore a prompt that lies).
    /// Loop-thread only, like every other piece of watcher state.
    /// </summary>
    private void NoteAuthenticatedSuccess()
    {
        AuthConfirmed?.Invoke();
        if (_authStrikes == 0) return;
        _authStrikes = 0;
        if (!AuthFailed) return;
        AuthFailed = false;
        StatusChanged?.Invoke("PlayStation connection restored.");
        AuthRecovered?.Invoke();
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a >= b ? a : b;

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
