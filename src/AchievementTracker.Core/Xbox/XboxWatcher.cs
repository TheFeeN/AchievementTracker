using AchievementTracker.Core.Services;
using AchievementTracker.Core.Storage;

namespace AchievementTracker.Core.Xbox;

/// <summary>
/// Adaptive Xbox watcher built for OpenXBL's free allowance. Presence is
/// checked once per minute; achievement polling shares one request budget
/// across every active PC/console title.
/// </summary>
public sealed class XboxWatcher : IAsyncDisposable
{
    private readonly IXboxDataSource _source;
    private readonly CacheDb _cache;
    private readonly string _xuid;
    private readonly Func<int> _pollIntervalSeconds;
    private readonly XboxWatcherOptions _options;
    private readonly DiagnosticLog _diagnostics;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<string, bool> _rtaCovered;
    private readonly Func<bool> _rtaConnected;

    /// <summary>
    /// Consecutive empty answers before a title with no known achievements stops being checked
    /// (review M13, owner decision D7, 26 Sept 2026). Three, not one: OpenXBL has answered empty
    /// for a real game three times running before (Destiny, 1 August 2026), and a real game
    /// with a known total is never given up at all.
    /// </summary>
    internal const int EmptyAnswersBeforeGivingUp = 3;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _emptyAnswers =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _noAchievementTitles =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True once a title has been given up as having no achievements, for this run.</summary>
    public bool HasGivenUpOn(string titleId) => _noAchievementTitles.ContainsKey(titleId);
    private readonly Func<bool> _presenceRtaHealthy;
    private readonly Func<bool> _titlePresenceCovered;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private int _isPaused;
    /// <summary>Sticky pending confirmation (`U-POKELOST`): set by any poke, cleared
    /// ONLY after a presence read succeeds. Any number of pokes coalesce into it.</summary>
    private int _confirmPending;
    private long _attentionUntilTicks;
    /// <summary>Fingerprint of the last SUCCESSFUL presence read (title ids + devices +
    /// online state) — what "the state the poke interrupted" means. Loop-thread written,
    /// poke-thread read.</summary>
    private volatile string? _lastPresenceFingerprint;
    /// <summary>Confirm-until-settled (register item 18, owner request 9 Aug 2026): the
    /// fingerprint captured by the poke that OPENED the current attention window. A
    /// confirm matching it means REST still shows the pre-poke state (keep settling); a
    /// confirm differing from it means the transition landed and the window closes at
    /// once. Anchored like the window itself: coalesced pokes never re-capture it.</summary>
    private volatile string? _settleBaselineFingerprint;
    private XboxPresenceCadence _presenceCadence = XboxPresenceCadence.Unknown;

    private sealed class WatchedTitle
    {
        public HashSet<string> KnownUnlocked { get; } = new(StringComparer.OrdinalIgnoreCase);
        public DateTimeOffset LastPoll { get; set; } = DateTimeOffset.MinValue;
        public bool BaselineEstablished { get; set; }

        /// <summary>
        /// The title exactly as the most recent read that DID report it described it.
        /// A held, unconfirmed disappearance republishes this record rather than
        /// synthesising one.
        /// </summary>
        public XboxActiveTitle? LastSeen { get; set; }

        /// <summary>
        /// One presence read has failed to report this title and nothing has
        /// corroborated that yet. The title stays tracked, published and polled until a
        /// second read agrees — see the confirm rule in the presence pass.
        /// </summary>
        public bool EndUnconfirmed { get; set; }

        /// <summary>0.55.108: when the current absence began (the first read that omitted it).</summary>
        public DateTimeOffset AbsentSince { get; set; }

        /// <summary>0.55.108: the last time this watcher's own poll found a new unlock.</summary>
        public DateTimeOffset? LastActivity { get; set; }

        /// <summary>0.55.108: the "kept by recent activity" note is written once per absence.</summary>
        public bool ActivityHoldLogged { get; set; }
    }

    public XboxWatcher(IXboxDataSource source, CacheDb cache, string xuid,
        Func<int> pollIntervalSeconds, XboxWatcherOptions? options = null,
        DiagnosticLog? diagnostics = null,
        Func<DateTimeOffset>? utcNow = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<string, bool>? rtaCovered = null,
        Func<bool>? rtaConnected = null,
        Func<bool>? presenceRtaHealthy = null,
        Func<bool>? titlePresenceCovered = null,
        Func<string, DateTimeOffset?>? lastActivity = null)
    {
        _source = source;
        _cache = cache;
        _xuid = xuid;
        _pollIntervalSeconds = pollIntervalSeconds;
        _options = options ?? XboxWatcherOptions.Default;
        _diagnostics = diagnostics ?? DiagnosticLog.Current;
        // Test seams (M-13, mirrors UnlockWatcher): the loop's scheduling clock and
        // tick/backoff delays are injectable so checks can single-step iterations
        // against a virtual clock instead of racing real short intervals. Unlock
        // timestamps deliberately stay on real time — user-visible data, not scheduling.
        _utcNow = utcNow ?? (static () => DateTimeOffset.UtcNow);
        _delay = delay ?? (static (duration, ct) => Task.Delay(duration, ct));
        // Candidate 5 poll relief: reports whether the RTA push channel currently holds a
        // live subscription for a title (the runningAppId Func idiom). Default: never —
        // without RTA the poll cadence is exactly the pre-candidate-5 behavior.
        _rtaCovered = rtaCovered ?? (static _ => false);
        _rtaConnected = rtaConnected ?? (static () => false);
        // Presence push relief (owner decision 8 Aug 2026): while the presence channel is
        // healthy, the base presence poll relaxes to the safety cadence — pushes carry the
        // launches, the poll only guards against silent loss. Default: never relaxed.
        _presenceRtaHealthy = presenceRtaHealthy ?? (static () => false);
        // 0.52.29: true while the PER-TITLE layer holds live subscriptions on a connected
        // socket. Earns the same idle relaxation as the account-wide channel, which is the
        // state the owner is actually in most of the time. Default: never — so nothing that
        // does not wire this sees any cadence change.
        _titlePresenceCovered = titlePresenceCovered ?? (static () => false);
        // 0.55.108: the real-time socket's last frame for a title (XboxRtaWatcher.LastActivity).
        // Default: none, so only this watcher's own polled unlocks count as activity.
        _lastActivity = lastActivity ?? (static _ => null);
    }

    private readonly Func<string, DateTimeOffset?> _lastActivity;

    private static DateTimeOffset? Latest(DateTimeOffset? a, DateTimeOffset? b) =>
        a is null ? b : b is null ? a : (a > b ? a : b);

    /// <summary>
    /// Why a tracked title is missing from a read, value-free (0.55.108, owner pick "Log why a
    /// title vanished"): Microsoft's own state and placement words when it was still LISTED but
    /// not counted as playing, or "not listed at all". The Guitar Hero 2 drop (4 October 2026)
    /// could not be told apart without it.
    /// </summary>
    internal static string AbsenceReason(XboxPresence read, string titleId)
    {
        var listed = read.NotActive.FirstOrDefault(t =>
            t.TitleId.Equals(titleId, StringComparison.OrdinalIgnoreCase));
        return listed is null
            ? "not listed at all"
            : $"still listed as state {Word(listed.State)}, placement {Word(listed.Placement)}";

        // Enum words only: letters, at most 16, so nothing else can reach the log.
        static string Word(string? value)
        {
            var letters = new string((value ?? "").Where(char.IsAsciiLetter).Take(16).ToArray());
            return letters.Length == 0 ? "(none)" : letters;
        }
    }

    /// <summary>
    /// When a missing title's quit may be published (0.55.108): <see cref="XboxWatcherOptions.QuitHold"/>
    /// after it went missing, or <see cref="XboxWatcherOptions.ActivityVeto"/> after its latest
    /// activity, whichever is later.
    /// </summary>
    internal static DateTimeOffset QuitDue(
        DateTimeOffset absentSince, DateTimeOffset? lastActivity, XboxWatcherOptions options)
    {
        var due = absentSince + options.QuitHold;
        return lastActivity is { } at && at + options.ActivityVeto > due ? at + options.ActivityVeto : due;
    }

    /// <summary>
    /// The presence cadence the loop last actually decided on, and why — published so the
    /// tooltip can state what is really happening instead of naming a constant. Before
    /// `0.52.28` the line claimed the 5-minute safety figure in EVERY healthy state, which
    /// cost the owner about forty minutes on 9 Aug 2026 chasing a 30 s cadence that was
    /// the attention window behaving correctly. A reference-type record so the interval and
    /// its reason are read atomically together and cannot be seen torn apart.
    /// </summary>
    public XboxPresenceCadence PresenceCadence => Volatile.Read(ref _presenceCadence);

    public event Action<XboxPresence>? PresenceChanged;
    public event Action<string, XboxAchievementDef, DateTimeOffset>? AchievementUnlocked;
    public event Action<XboxSnapshot>? StateRefreshed;
    public event Action<string>? StatusChanged;

    /// <summary>
    /// The presence push channel saw a change (or a possible loss): run the next tick's
    /// presence pass immediately instead of waiting out the interval, and hold the fast
    /// cadence for the attention window — Microsoft's REST presence lags its own push
    /// on quits, so the first confirm may still see the old state and the follow-ups
    /// are what actually settle it. Safe from any thread; repeated requests coalesce
    /// into ONE sticky pending confirmation that the loop clears only after a presence
    /// read SUCCEEDS (`U-POKELOST`: the flag used to be consumed before the request that
    /// answered it, so a failure in the backoff band lost the only launch cue).
    /// <para>
    /// The attention window ANCHORS to the poke that opened it (`U-POKERATE`): a poke
    /// arriving while the window is open does not slide it — it still gets its own
    /// immediate confirm via the sticky flag, budget permitting — so a sub-2-minute
    /// event stream can no longer hold the fast cadence forever. A poke after expiry
    /// opens a fresh window, because a MATERIAL transition deserves settling coverage.
    /// </para>
    /// </summary>
    public void RequestPresencePoll()
    {
        var until = Interlocked.Read(ref _attentionUntilTicks);
        var now = _utcNow();
        if (now.UtcTicks >= until)
        {
            // Single attempt: if another poke won the race, the window just opened —
            // re-stamping would be the sliding behaviour this exists to remove.
            if (Interlocked.CompareExchange(ref _attentionUntilTicks,
                    (now + _options.PresenceAttentionWindow).UtcTicks, until) == until)
            {
                // Confirm-until-settled: the WINNING poke records the state it
                // interrupted, so the loop can stand down the moment a confirm shows
                // anything else. Losing racers keep the winner's baseline — the same
                // anchoring rule as the window end itself.
                _settleBaselineFingerprint = _lastPresenceFingerprint;
            }
        }
        Interlocked.Exchange(ref _confirmPending, 1);
    }

    /// <summary>
    /// The comparable essence of a presence answer for the settle rule: online state
    /// plus the sorted set of active title ids and their devices. Names are excluded —
    /// a blank name resolving later is not a presence transition. Devices are included:
    /// the same title moving between devices IS the change a push announced, even when
    /// the display layer filters it.
    /// </summary>
    internal static string PresenceFingerprint(XboxPresence presence) =>
        (presence.Online ? "online|" : "offline|") + string.Join(",",
            presence.ActiveTitles
                .Select(t => $"{t.TitleId}:{t.DeviceType}")
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// The presence answer as the watcher currently BELIEVES it, which differs from the
    /// read only while a disappearance is unconfirmed: each held title is re-attached
    /// exactly as the last read that reported it described it.
    /// </summary>
    /// <remarks>
    /// Retention, not fabrication — the record republished is one the service really
    /// sent, and it is dropped the moment a second read corroborates the absence. Without
    /// this the hold would protect the watcher's own polling and cadence while every
    /// subscriber downstream (the now-playing banner, the tab dot, the session recorder,
    /// both RTA layers) still saw the empty read and acted on the quit anyway, which is
    /// the whole defect. The common path allocates nothing: with nothing held, the read
    /// is returned unchanged. <c>Online</c> is passed through untouched — a held title is
    /// a claim about the TITLE, and nothing licenses claiming the account is online.
    /// </remarks>
    private static XboxPresence HoldUnconfirmedEnds(
        XboxPresence read, Dictionary<string, WatchedTitle> tracked)
    {
        List<XboxActiveTitle>? held = null;
        foreach (var (titleId, watch) in tracked)
        {
            if (!watch.EndUnconfirmed || watch.LastSeen is not { } last) continue;
            if (read.ActiveTitles.Any(t =>
                    t.TitleId.Equals(titleId, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            // Marked Held so the primary-title rule downstream treats it as retention, not as
            // another sighting (0.54.35); the record is otherwise exactly what the service sent.
            (held ??= []).Add(last with { Held = true });
        }
        return held is null ? read : read with { ActiveTitles = [.. read.ActiveTitles, .. held] };
    }

    /// <summary>
    /// Raised once when automatic sync stops because only the user can fix the
    /// connection (expired API pass, revoked key). Carries the guidance text for
    /// a persistent UI prompt (M-10).
    /// </summary>
    public event Action<string>? AuthRequired;

    public bool AuthFailed { get; private set; }

    /// <summary>
    /// Titles whose most recent refresh failed for a reason specific to that title, keyed by
    /// title id. A successful refresh removes its own entry, so this is a live "not syncing
    /// right now" set rather than a running tally.
    /// </summary>
    /// <remarks>
    /// Bounded by the ACTIVE titles being polled — normally one or two games actually running —
    /// not the library, so it can never report an absurd count.
    /// <para>
    /// Service-wide faults are deliberately NOT recorded here: if Xbox is rate-limiting or
    /// unreachable, every title would land in this set and the user would be told their games
    /// are broken when nothing is wrong with any of them. Those rethrow to the loop's own
    /// handler, which is what owns backoff. See <see cref="IsServiceWide"/>.
    /// </para>
    /// </remarks>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _failingTitles =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How many titles are currently failing to sync. Feeds the tab's problem banner.</summary>
    public int FailingTitleCount => _failingTitles.Count;

    /// <summary>The failing titles' ids, for a UI that wants to name them.</summary>
    public IReadOnlyCollection<string> FailingTitleIds => _failingTitles.Keys.ToArray();

    /// <summary>Raised with the new count whenever the failing set changes size.</summary>
    public event Action<int>? FailingTitlesChanged;

    /// <summary>Stops automatic API requests without affecting manual view-model actions.</summary>
    public bool IsPaused => Volatile.Read(ref _isPaused) != 0;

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
        // Every request this loop makes (presence, achievement polls, final
        // refreshes) is steady traffic nobody is staring at: it yields the
        // shared budget to interactive requests (0.49.14).
        using var _ = XboxRequestLanes.EnterBackground();
        var activeTitles = new Dictionary<string, WatchedTitle>(StringComparer.OrdinalIgnoreCase);
        var finalRefreshes = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        var lastPresence = DateTimeOffset.MinValue;
        var backoff = TimeSpan.Zero;
        // U-POKERATE: the rolling ceiling's ledger — the UTC tick of each of the last N
        // push-attributable presence reads, as a ring (loop-thread only, no locking).
        var pushReadTicks = new long[Math.Max(1, _options.PushPresenceReadsPerHour)];
        var pushReadIndex = 0;
        var deferralLogged = false;

        while (!ct.IsCancellationRequested && !AuthFailed)
        {
            try
            {
                if (IsPaused)
                {
                    await _delay(_options.TickInterval, ct).ConfigureAwait(false);
                    continue;
                }

                var now = _utcNow();
                // Owner request (31 July 2026): faster start/stop detection while
                // real-time unlocks pay the bill. min() so this only ever
                // shortens; gated on a healthy socket AND full coverage of the
                // active set, because THAT is what relieves the achievement
                // polls and funds the extra presence traffic (see the option's
                // remarks for the budget arithmetic).
                // 0.52.5 (owner design, confirmed 6 Aug 2026): the fast cadence also
                // requires a RUNNING title. All() on an EMPTY active set is vacuously
                // true, so a healthy idle socket used to run 30 s presence around the
                // clock — ~120 of the free tier's 150 calls/hour for start-detection the
                // design assigns to the BASE cadence. Fast presence is funded by RTA
                // relieving a running title's achievement polls; with nothing running
                // there is nothing to relieve.
                // Presence push relief (owner decision 8 Aug 2026, cadence revised the
                // same evening on his live evidence): pushes are RELIABLE FOR LAUNCHES
                // — probe-proven in seconds on both devices — but NOT for quits: twice
                // tonight a quit event never arrived promptly and the game lingered
                // until a poll noticed (0.52.20's Halo report, then again under the
                // dedupe). So the 5-minute relaxation applies only while NOTHING is
                // playing — the idle hours, which are most hours; a LIVE session keeps
                // the base cadence as the quit guarantor, and the post-poke attention
                // window holds the fast cadence while a transition settles (REST lags
                // its own push). Any unhealthiness falls through to the old logic.
                // 0.52.29 (owner decision 9 Aug 2026, on his own live evidence): the
                // PER-TITLE layer now earns the idle relaxation too. Until this, relief
                // required the ACCOUNT-WIDE subscription — which Microsoft grants by a
                // per-connection lottery he mostly loses, so the arc's headline saving
                // almost never applied: his normal state polled 60/hour while idle rather
                // than the intended 12. Per-title coverage is deterministic on his own
                // XSTS and pushes start/stop for the 20 most recent titles within seconds.
                // ACCEPTED COST, his words: a title OUTSIDE that set is noticed in up to
                // the safety interval instead of 60 s — "If needed i can run a manual sync
                // to catch the game if it's not showing" — and once seen active it
                // subscribes live, so the gap never recurs for that game.
                var accountWidePush = _presenceRtaHealthy();
                var perTitlePush = _titlePresenceCovered();
                var pushCovered = accountWidePush || perTitlePush;
                var settling = now.UtcTicks < Interlocked.Read(ref _attentionUntilTicks);
                var fastCadence = TimeSpan.FromTicks(Math.Min(
                    _options.RtaPresenceInterval.Ticks, _options.PresenceInterval.Ticks));
                // The BASE cadence — what the loop owes with no push influence at all.
                // Reads at this cadence never touch the push ceiling below: they are the
                // floor that keeps invariant 4 when the ceiling defers a confirm.
                var baseInterval =
                    // Nothing playing and something is pushing: the safety poll.
                    pushCovered && activeTitles.Count == 0 ? _options.PresenceSafetyInterval
                    // A LIVE session under the account-wide channel keeps the quit
                    // guarantor (0.52.22) — unchanged.
                    : accountWidePush && activeTitles.Count > 0 ? _options.PresenceInterval
                    // Candidate-5 fast presence, unchanged: funded by RTA relieving a
                    // running title's achievement polls.
                    : activeTitles.Count > 0
                        && _rtaConnected()
                        && activeTitles.Keys.All(id => _rtaCovered(id))
                    ? fastCadence
                    : _options.PresenceInterval;
                // U-POKERATE: push-attributable reads — the immediate poke confirms and
                // the attention window's fast follow-ups — fit a rolling hourly ceiling.
                // The slot about to be overwritten holds the Nth-most-recent spend, so
                // "empty or over an hour old" is exactly "spending now keeps at most N
                // in any trailing hour".
                var canSpendPushRead = _options.PushPresenceReadsPerHour > 0
                    && (pushReadTicks[pushReadIndex] == 0L
                        || now.UtcTicks - pushReadTicks[pushReadIndex] >= TimeSpan.TicksPerHour);
                // A transition settles fast under EITHER layer: REST lags its own push,
                // so relaxing straight back after a quit poke would confirm nothing —
                // but only while the ceiling has room. A dry budget publishes AND runs
                // the base cadence, so the tooltip can never quote a cadence the loop
                // is not actually granting (the 0.52.28 rule).
                var accelerated = settling && pushCovered && canSpendPushRead;
                var presenceInterval = accelerated ? fastCadence : baseInterval;
                // Publish the decision the loop just made, so the tooltip quotes reality
                // rather than a constant. Written only on a real change: the ordinary tick
                // must stay allocation-free.
                var reason = !pushCovered ? XboxPresenceCadenceReason.Degraded
                    : accelerated ? XboxPresenceCadenceReason.Settling
                    : activeTitles.Count > 0 ? XboxPresenceCadenceReason.Playing
                    : XboxPresenceCadenceReason.Idle;
                var cadence = Volatile.Read(ref _presenceCadence);
                if (cadence.Interval != presenceInterval || cadence.Reason != reason)
                    Volatile.Write(ref _presenceCadence, new XboxPresenceCadence(presenceInterval, reason));
                // The read decision, and whether it spends the ceiling: base-cadence
                // reads are free; a pending confirm or an attention follow-up running
                // EARLIER than the base cadence is what the ceiling meters.
                var confirmPending = Volatile.Read(ref _confirmPending) == 1;
                var sinceLastPresence = now - lastPresence;
                var freeRead = sinceLastPresence >= baseInterval;
                var budgetedRead = !freeRead && canSpendPushRead
                    && (confirmPending || (accelerated && sinceLastPresence >= presenceInterval));
                if (confirmPending && !freeRead && !budgetedRead && !deferralLogged)
                {
                    // Once per streak: the confirm is DEFERRED, never dropped — the
                    // sticky flag holds until a read succeeds, and the base poll bounds
                    // the wait. Logged so a storm's protective state reads as protection
                    // in diagnostics, not as a stuck channel.
                    deferralLogged = true;
                    _diagnostics.WriteNote("Xbox", "Presence.Poke",
                        "confirm deferred: the push-read ceiling "
                        + $"({_options.PushPresenceReadsPerHour}/hour) is spent; the pending "
                        + "confirmation holds until the next permitted read, and the base "
                        + $"poll answers within {baseInterval.TotalMinutes:N1} min regardless");
                }
                if (freeRead || budgetedRead)
                {
                    deferralLogged = false;
                    if (budgetedRead)
                    {
                        // Spend at ATTEMPT, not success: a failed request still hit the
                        // API, and a failing endpoint must drain this ceiling rather
                        // than bypass it.
                        pushReadTicks[pushReadIndex] = now.UtcTicks;
                        pushReadIndex = (pushReadIndex + 1) % pushReadTicks.Length;
                    }
                    var presence = FilterHiddenSessions(await _source.GetPresenceAsync(_xuid, ct).ConfigureAwait(false));
                    // U-POKELOST: the stamp and the pending-confirm clear both sit AFTER
                    // the read succeeded. On a failure the catch below backs off and
                    // retries with the flag still armed and lastPresence still old, so
                    // the cue that prompted this read can never be lost to a transient
                    // error — it used to be consumed before the request that answered it.
                    lastPresence = now;
                    Interlocked.Exchange(ref _confirmPending, 0);
                    // Confirm-until-settled (register item 18): a read showing ANY state
                    // other than the one the opening poke interrupted means the
                    // transition is REST-visible — the window has done its job and
                    // closes NOW instead of running its fixed span (typically 1–2 reads
                    // per transition instead of ~4). A read still MATCHING the baseline
                    // keeps the fast cadence: REST lags its own push on quits, and that
                    // lag is what the window exists for — bounded by the window cap and
                    // the push-read ceiling, because a poke fails open on unreadable
                    // payloads by design, so a purely state-bound window could be held
                    // open by a push that never manifests in REST.
                    var fingerprint = PresenceFingerprint(presence);
                    if (now.UtcTicks < Interlocked.Read(ref _attentionUntilTicks)
                        && !string.Equals(fingerprint, _settleBaselineFingerprint,
                            StringComparison.Ordinal))
                    {
                        Interlocked.Exchange(ref _attentionUntilTicks, 0L);
                        _diagnostics.WriteNote("Xbox", "Presence.Poke",
                            "settled: the confirm shows the transition; the attention "
                            + "window closes early instead of running its full span");
                    }
                    _lastPresenceFingerprint = fingerprint;
                    var reportedIds = presence.ActiveTitles
                        .Select(t => t.TitleId)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                    // A held title that is REPORTED again was never gone: the read that
                    // omitted it flickered, and because the hold kept it in this set no
                    // quit was ever published for it. Cleared before the ended sweep so
                    // one read can never both revive and confirm the same title.
                    foreach (var revived in reportedIds)
                    {
                        if (!activeTitles.TryGetValue(revived, out var held)
                            || !held.EndUnconfirmed)
                        {
                            continue;
                        }
                        held.EndUnconfirmed = false;
                        _diagnostics.WriteNote("Xbox", "Presence.Confirm",
                            $"{revived}: reported again on the next read — the "
                            + "disappearance was a flicker and no quit was published");
                    }

                    // CONFIRM BEFORE BELIEVING A QUIT (owner-reported 21 Aug 2026, playing
                    // Black Ops 6). One presence read came back with no active title while
                    // the game was still running, and this sweep acted on that single
                    // sample: the title left activeTitles, the view model cleared the
                    // now-playing banner, the tab dot and the status line, the session
                    // recorder was told the game had stopped, and ~90 s later a recap card
                    // for a session that had not ended was published. Worse, an empty
                    // activeTitles selects PresenceSafetyInterval over the 60 s quit
                    // guarantor below, so the app stopped looking for FIVE MINUTES at the
                    // exact moment it was wrong — measured 20:44:10 to 20:49:11 in his log.
                    //
                    // So a disappearance is now a CLAIM, not a fact. The first read that
                    // omits an active title only marks it, holds it in this set and arms
                    // the sticky confirm so the next tick re-reads; the title ends only
                    // when a second read also omits it. Holding it is what keeps the base
                    // cadence at PresenceInterval too, so even a deferred confirm bounds
                    // the wrong state at 60 s instead of 5 minutes.
                    //
                    // Cost of a REAL quit: one extra presence read and ~5 s of latency,
                    // well inside FinalRefreshDelay, so the final catch-up refresh and
                    // the recap timing are unchanged in every way the owner can see. The
                    // confirm read is charged to the push ceiling deliberately — that
                    // ceiling meters reads taken EARLIER than the base cadence, which is
                    // exactly what this is, and a spent ceiling degrades to the 60 s poll
                    // rather than bypassing the meter.
                    //
                    // 0.55.108 (owner picks, 15 November 2026, after Gears of War: E-Day and
                    // Guitar Hero 2 were dropped mid-play on 4 October): one confirming read
                    // ~5 s later was not enough, because Microsoft's presence can lose a title
                    // for minutes. The quit now waits QuitHold (2 min) from the first absence,
                    // or ActivityVeto (10 min) from the title's latest real-time frame or
                    // polled unlock, whichever is later; every absence says why it happened.
                    foreach (var ended in activeTitles
                                 .Where(pair => !reportedIds.Contains(pair.Key)).ToList())
                    {
                        var watch = ended.Value;
                        var whyAbsent = AbsenceReason(presence, ended.Key);
                        if (!watch.EndUnconfirmed)
                        {
                            watch.EndUnconfirmed = true;
                            watch.AbsentSince = now;
                            watch.ActivityHoldLogged = false;
                            Interlocked.Exchange(ref _confirmPending, 1);
                            _diagnostics.WriteNote("Xbox", "Presence.Confirm",
                                $"{ended.Key}: absent from a presence read while tracked ({whyAbsent}) — "
                                + $"held up to {_options.QuitHold.TotalMinutes:0.#} min before any "
                                + "quit is published");
                            continue;
                        }
                        var activity = Latest(_lastActivity(ended.Key), watch.LastActivity);
                        var due = QuitDue(watch.AbsentSince, activity, _options);
                        if (now < due)
                        {
                            if (activity is not null && due > watch.AbsentSince + _options.QuitHold
                                && now >= watch.AbsentSince + _options.QuitHold && !watch.ActivityHoldLogged)
                            {
                                watch.ActivityHoldLogged = true;
                                _diagnostics.WriteNote("Xbox", "Presence.Confirm",
                                    $"{ended.Key}: still absent ({whyAbsent}) but active "
                                    + $"{(now - activity.Value).TotalMinutes:0.#} min ago — kept tracked");
                            }
                            continue;
                        }
                        _diagnostics.WriteNote("Xbox", "Presence.Confirm",
                            $"{ended.Key}: quit published after {(now - watch.AbsentSince).TotalMinutes:0.#} "
                            + $"min absent ({whyAbsent})");
                        finalRefreshes[ended.Key] = now + _options.FinalRefreshDelay;
                        activeTitles.Remove(ended.Key);
                    }

                    foreach (var startedTitle in reportedIds.Where(id => !activeTitles.ContainsKey(id)))
                    {
                        var watch = new WatchedTitle();
                        watch.BaselineEstablished = SeedKnownUnlocked(startedTitle, watch.KnownUnlocked);
                        activeTitles[startedTitle] = watch;
                    }

                    // Remember each title exactly as the service just described it: a hold
                    // republishes THAT record, never a synthesised one.
                    foreach (var title in presence.ActiveTitles)
                    {
                        if (activeTitles.TryGetValue(title.TitleId, out var watch))
                            watch.LastSeen = title;
                    }

                    PresenceChanged?.Invoke(HoldUnconfirmedEnds(presence, activeTitles));
                }

                if (IsPaused) continue;

                // One active title polls at the configured interval. If two
                // devices are active, each polls at twice that interval so the
                // aggregate request rate stays within the same budget.
                var perTitleInterval = TimeSpan.FromTicks(
                    AchievementInterval().Ticks * Math.Max(1, activeTitles.Count));
                foreach (var (titleId, watch) in activeTitles.ToList())
                {
                    if (IsPaused) break;
                    if (HasGivenUpOn(titleId)) continue;
                    if (_utcNow() - watch.LastPoll < EffectiveInterval(titleId, perTitleInterval)) continue;
                    watch.LastPoll = _utcNow();
                    var knownBefore = watch.KnownUnlocked.Count;
                    var hadBaseline = watch.BaselineEstablished;
                    if (await TryRefreshTitleAsync(titleId, watch.KnownUnlocked,
                            watch.BaselineEstablished, ct).ConfigureAwait(false) == true)
                    {
                        watch.BaselineEstablished = true;
                    }
                    // 0.55.108: a NEW unlock found by this poll is activity (a baseline's
                    // first read only learns what was already earned, so it is not).
                    if (hadBaseline && watch.KnownUnlocked.Count > knownBefore)
                        watch.LastActivity = _utcNow();
                }

                foreach (var (endedTitle, due) in finalRefreshes
                             .Where(pair => _utcNow() >= pair.Value).ToList())
                {
                    if (IsPaused) break;
                    finalRefreshes.Remove(endedTitle);
                    if (HasGivenUpOn(endedTitle)) continue;
                    var endedKnown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var hasBaseline = SeedKnownUnlocked(endedTitle, endedKnown);
                    // Isolated too: a quit game's final catch-up refresh failing must not take
                    // down the titles still running.
                    await TryRefreshTitleAsync(endedTitle, endedKnown, hasBaseline, ct).ConfigureAwait(false);
                }

                backoff = TimeSpan.Zero;
                await _delay(_options.TickInterval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Only the caller's token means shutdown. A timeout that escaped
                // classification must fall through to the transient handler below
                // instead of silently killing the loop (M-03).
                break;
            }
            catch (XboxApiException ex) when (ex.Unauthorized)
            {
                _diagnostics.WriteException("Xbox", "Watcher.Authentication", ex);
                AuthFailed = true;
                var guidance =
                    $"{ex.Message} Automatic Xbox sync is stopped until the connection is fixed; " +
                    "cached data and manual Sync/Refresh remain available.";
                StatusChanged?.Invoke(guidance);
                AuthRequired?.Invoke(guidance);
            }
            catch (Exception ex)
            {
                _diagnostics.WriteException("Xbox", "Watcher.Poll", ex, severity: "Warning");
                // Server Retry-After is honored exactly (already clamped non-negative by
                // the client); computed backoff gets positive-only jitter (M-10).
                var wait = ex is XboxApiException { RetryAfter: { } retryAfter }
                    ? (retryAfter < TimeSpan.Zero ? TimeSpan.Zero : retryAfter)
                    : RetryTiming.ApplyJitter(
                        backoff = backoff == TimeSpan.Zero
                            ? TimeSpan.FromTicks(Math.Min(
                                TimeSpan.FromSeconds(15).Ticks, _options.MaxBackoff.Ticks))
                            : TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, _options.MaxBackoff.Ticks)),
                        _options.JitterSource());
                StatusChanged?.Invoke($"Xbox sync: {ex.Message}");
                try { await _delay(wait, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    /// <summary>
    /// Runs one title's refresh in isolation. Returns the refresh result, or <c>null</c> when
    /// that title failed.
    /// </summary>
    /// <remarks>
    /// ⚠ Before 0.53.5 there was no per-title catch at all: <see cref="RefreshTitleAsync"/> ran
    /// bare inside the active-titles loop, so ONE title's failure escaped to the loop's handler
    /// and ended the whole poll cycle — every other running game stopped being watched because
    /// of a fault that had nothing to do with it. That is the same defect class as bug SDHJ9Z
    /// on Steam (0.53.3), and as CR-14 (0.48.18) and register item 3 (0.52.54) before it: an
    /// answer about ONE request applied to a wider scope.
    /// <para>
    /// Cancellation and service-wide faults still rethrow — the loop owns shutdown, auth and
    /// backoff, and treating a rate limit as a per-title fault would blame every game for the
    /// service being busy.
    /// </para>
    /// </remarks>
    private async Task<bool?> TryRefreshTitleAsync(string titleId, HashSet<string> knownUnlocked,
        bool notifyNewUnlocks, CancellationToken ct)
    {
        try
        {
            var refreshed = await RefreshTitleAsync(titleId, knownUnlocked, notifyNewUnlocks, ct)
                .ConfigureAwait(false);
            ClearTitleFailure(titleId);
            return refreshed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsServiceWide(ex))
        {
            throw;
        }
        catch (Exception ex)
        {
            _diagnostics.WriteException("Xbox", "Watcher.TitleRefresh", ex, severity: "Warning");
            RecordTitleFailure(titleId);
            return null;
        }
    }

    /// <summary>
    /// Whether a fault is about the SERVICE rather than one title, and so belongs to the poll
    /// loop's own handler (auth prompt, backoff) instead of the failing-titles set.
    /// </summary>
    private static bool IsServiceWide(Exception ex) =>
        ex is XboxApiException x && x.Kind is Models.ApiFailureKind.Authentication
            or Models.ApiFailureKind.RateLimited
            or Models.ApiFailureKind.TransientNetwork
            or Models.ApiFailureKind.Timeout
            or Models.ApiFailureKind.Service;

    private void RecordTitleFailure(string titleId)
    {
        var before = _failingTitles.Count;
        _failingTitles[titleId] = titleId;
        if (_failingTitles.Count != before) FailingTitlesChanged?.Invoke(_failingTitles.Count);
    }

    private void ClearTitleFailure(string titleId)
    {
        if (_failingTitles.TryRemove(titleId, out _)) FailingTitlesChanged?.Invoke(_failingTitles.Count);
    }

    private async Task<bool> RefreshTitleAsync(string titleId, HashSet<string> knownUnlocked,
        bool notifyNewUnlocks, CancellationToken ct)
    {
        var expectedTotal = _cache.GetXboxAchTotal(_xuid, titleId);
        var snapshot = await _source.GetAchievementsAsync(_xuid, titleId, expectedTotal, ct)
            .ConfigureAwait(false);
        if (snapshot.Defs.Count == 0)
        {
            NoteEmptyAnswer(titleId, expectedTotal);
            return false;
        }
        _emptyAnswers.TryRemove(titleId, out _);

        _cache.SaveXboxSnapshot(_xuid, snapshot);
        StateRefreshed?.Invoke(snapshot);

        foreach (var state in snapshot.PlayerState.Values)
        {
            if (!state.Unlocked || !knownUnlocked.Add(state.Key)) continue;

            var unlockedAt = state.UnlockTime ?? DateTimeOffset.Now;
            if (!_cache.RecordXboxUnlock(_xuid, titleId, state.Id, state.Scid, unlockedAt)) continue;

            // A first complete snapshot establishes history. It must not toast
            // every achievement that the account earned before this app ran.
            if (!notifyNewUnlocks) continue;

            var def = snapshot.Defs.FirstOrDefault(d =>
                          d.Id.Equals(state.Id, StringComparison.OrdinalIgnoreCase) &&
                          d.Scid.Equals(state.Scid, StringComparison.OrdinalIgnoreCase))
                      ?? new XboxAchievementDef(
                          state.Id, state.Scid, state.Id, "", "", false, "", 0, null);
            AchievementUnlocked?.Invoke(titleId, def, unlockedAt);
        }
        return true;
    }

    /// <summary>
    /// An app with no achievements in the foreground (a media app, a Steam game run through the
    /// Xbox PC app) cost three OpenXBL calls a minute for as long as it ran: the modern list is
    /// empty, so the Xbox 360 detour runs too, and nothing ever marked the title done. After
    /// <see cref="EmptyAnswersBeforeGivingUp"/> empty answers in a row for a title the library
    /// knows no achievements for, it is not checked again this run. Now playing and its
    /// session are untouched; only the achievement checks stop.
    /// </summary>
    private void NoteEmptyAnswer(string titleId, int expectedTotal)
    {
        if (expectedTotal > 0) return;
        var empties = _emptyAnswers.AddOrUpdate(titleId, 1, (_, n) => n + 1);
        if (empties < EmptyAnswersBeforeGivingUp || !_noAchievementTitles.TryAdd(titleId, 0)) return;
        _diagnostics.WriteNote("Xbox", "Watcher.NoAchievements",
            $"{titleId}: {empties} empty answers in a row; not checked again this run.");
    }

    // Sessions on a hidden device type — or on a companion-app title — are dropped before they
    // can become watched titles: they must not surface as Xbox presence and must not spend the
    // shared request budget on achievement polls. Concretely (owner decision, 19 July 2026):
    // the PS5 version of Minecraft reports on device type "PlayStation" but earns PlayStation
    // trophies, not Xbox achievements, and the PlayStation tab tracks that session natively.
    // The companion filter (owner report, 7 August 2026) is UNCONDITIONAL and by TITLE, never
    // by device: the Xbox mobile app is not a game on any device, while a real game streamed
    // to a phone must keep tracking. The account's online flag is deliberately preserved.
    // A title with no reported device type is never device-filtered.
    private XboxPresence FilterHiddenSessions(XboxPresence presence)
    {
        if (presence.ActiveTitles.Count == 0) return presence;

        var kept = presence.ActiveTitles
            .Where(t => !XboxCompanionTitles.Matches(t.TitleId, t.Name))
            .Where(t => _options.HiddenPresenceDeviceTypes.Count == 0
                || t.DeviceType is null
                || !_options.HiddenPresenceDeviceTypes.Contains(
                    t.DeviceType.Trim(), StringComparer.OrdinalIgnoreCase))
            .ToList();
        return kept.Count == presence.ActiveTitles.Count
            ? presence
            : presence with { ActiveTitles = kept }; // 0.55.108: keeps NotActive for the drop's reason
    }

    private bool SeedKnownUnlocked(string titleId, HashSet<string> knownUnlocked)
    {
        var cached = _cache.TryLoadXboxSnapshot(_xuid, titleId);
        if (cached is null) return false;
        foreach (var state in cached.PlayerState.Values)
        {
            if (state.Unlocked) knownUnlocked.Add(state.Key);
        }
        return true;
    }

    private TimeSpan AchievementInterval()
    {
        var requested = TimeSpan.FromSeconds(Math.Max(0, _pollIntervalSeconds()));
        return requested > _options.MinimumAchievementInterval
            ? requested
            : _options.MinimumAchievementInterval;
    }

    // Candidate 5 poll relief: while RTA covers a title its poll is only the safety net,
    // so the interval stretches to the covered floor — max(), never a replacement, so a
    // longer configured cadence always wins. The seam is re-read every tick, which is
    // what snaps the cadence back within one TickInterval of a socket drop.
    private TimeSpan EffectiveInterval(string titleId, TimeSpan baseInterval) =>
        baseInterval < _options.RtaCoveredAchievementInterval && _rtaCovered(titleId)
            ? _options.RtaCoveredAchievementInterval
            : baseInterval;
}
