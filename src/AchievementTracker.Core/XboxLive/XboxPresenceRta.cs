using System.Globalization;
using AchievementTracker.Core.Services;
using AchievementTracker.Core.Xbox;

namespace AchievementTracker.Core.XboxLive;

/// <summary>
/// The Xbox presence push channel (owner go 8 Aug 2026; probe-proven the same evening:
/// every start/stop on PC and console arrived within seconds over the OpenXBL-nonce
/// socket, carrying the full multi-device detail set). Owns the nonce-authorized
/// <see cref="RtaConnection"/> and its account-level subscriptions.
/// <para>
/// Since 0.52.44 it subscribes TWO resources per cycle — <c>devices</c> first, then
/// <c>richpresence</c> — reproducing probe 1, the only recorded acceptance. Only
/// <c>richpresence</c> is a trigger source; <c>devices</c> events are routed away by
/// subscription id and never poke.
/// </para>
/// <para>
/// <b>Events are TRIGGERS, never state.</b> The pushed payload is not parsed into app
/// data — a poke asks the polling watcher for one ordinary OpenXBL presence pass, so
/// device labels, companion filtering (0.52.11), and outage recording (0.52.9) stay on
/// the single proven path, and a bad push can at worst cost one confirm call. While
/// <see cref="IsHealthy"/>, the watcher relaxes its presence poll to the safety cadence
/// (owner decision 8 Aug 2026: five minutes); any unhealthiness restores the normal
/// cadence within one watcher tick.
/// </para>
/// </summary>
public sealed class XboxPresenceRta : IAsyncDisposable
{
    /// <summary>
    /// How long pushed events coalesce before one poke fires. The probe showed
    /// transitions arriving as small bursts seconds apart (quit + shell resurface);
    /// three seconds folds a burst into one confirm call without hurting the
    /// seconds-scale detection the channel exists for.
    /// </summary>
    public static readonly TimeSpan DefaultPokeDebounce = TimeSpan.FromSeconds(3);

    /// <summary>Retry cadence for a subscribe REJECTED on a live socket (costs socket
    /// frames only, never an OpenXBL call).</summary>
    public static readonly TimeSpan SubscribeRetryDelay = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Consecutive refusals before the socket is recycled for a fresh nonce. Acceptance
    /// is per-CONNECTION (probe-proven 8 Aug 2026: accepted twice in the morning,
    /// refused that evening on both the probe and the owner's live app, which sat
    /// "reconnecting" until noticed) — so same-socket retries may never succeed. Two
    /// strikes: the 0.52.10 idiom.
    /// </summary>
    public const int RefusalRecycleThreshold = 2;

    /// <summary>
    /// Progressive spacing between refusal-driven recycles (owner numbers, approved
    /// 9 Aug 2026; register item 19): each recycle costs one budgeted OpenXBL nonce
    /// call, and the previous fixed 5-minute pace ran ~12 calls/hour for as long as a
    /// refusal drought lasted (~288/day). Consecutive recycles with no intervening
    /// acceptance now escalate through this ladder and hold at its cap (~2 calls/hour),
    /// while the first retries of a fresh drought stay quick. An ACCEPTED subscribe
    /// resets the ladder — and since 0.52.44 acceptance is the normal case ("first
    /// time every time", owner-confirmed 13 Aug), so it rarely engages at all.
    /// Same-socket retries remain free between recycles either way.
    /// </summary>
    public static readonly IReadOnlyList<TimeSpan> RecycleBackoff =
    [
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(10),
        TimeSpan.FromMinutes(15),
        TimeSpan.FromMinutes(30),
    ];

    /// <summary>
    /// How long after a successful subscribe — or a previous accepted Resync — a [4]
    /// Resync frame is absorbed without poking. The achievement socket has carried this
    /// suppression since `0.52.17` (mirroring Microsoft's own SDK); the audit's
    /// `U-POKERATE` found this channel never copied it, leaving Resync bounded only by
    /// the 3-second debounce — a `[4]` storm could demand a confirm per debounce window.
    /// Post-subscribe is covered because the subscribe's own poke just fetched current
    /// state, so a Resync inside the window has nothing new to say. Material presence
    /// EVENTS are deliberately not suppressed — they carry real transitions.
    /// </summary>
    public static readonly TimeSpan ResyncSuppression = TimeSpan.FromMinutes(5);

    /// <summary>No richpresence subscription is live (no service id can be negative).</summary>
    private const int NoSubscription = -1;

    /// <summary>The account-level rich-presence resource — the channel's only trigger source.</summary>
    internal static string RichPresenceResource(string xuid) =>
        $"https://userpresence.xboxlive.com/users/xuid({xuid})/richpresence";

    /// <summary>
    /// The device-presence resource, subscribed FIRST since 0.52.44 (owner-approved 9 Aug 2026).
    /// Probe 1 is the ONLY recorded acceptance of the account-wide subscription and it subscribed
    /// <c>devices</c> AND <c>richpresence</c>; production subscribed <c>richpresence</c> alone, so
    /// the ordering is the last untested difference between the working case and ours. It costs no
    /// OpenXBL call — one extra frame on a socket that is already open.
    /// </summary>
    internal static string DevicesResource(string xuid) =>
        $"https://userpresence.xboxlive.com/users/xuid({xuid})/devices";

    private readonly RtaConnection _connection;
    private readonly string _xuid;
    private readonly TimeSpan _pokeDebounce;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly CancellationTokenSource _cts = new();
    private readonly DiagnosticLog _diagnostics;
    private volatile bool _subscribed;
    /// <summary>
    /// The live richpresence subscription id, or <see cref="NoSubscription"/>. Written on the
    /// subscribe task and read on the receive loop, so it is volatile. A richpresence event
    /// arriving in the instant between the ack and this assignment is dropped — harmless,
    /// because the subscribe's own poke fires immediately after and fetches current state.
    /// </summary>
    private volatile int _richPresenceSubscriptionId = NoSubscription;
    private int _pokePending;
    // The refusal streak is CYCLE-scoped (a local of SubscribeLoopAsync since U-SUBLOOP,
    // per Codex: a fresh socket earns a fresh streak) while the recycle stamp below stays
    // COMPONENT-scoped — it paces the metered nonce spend across every cycle.
    private long _lastRecycleTicks;
    /// <summary>Consecutive refusal-driven recycles with no intervening acceptance —
    /// the (clamped) index into <see cref="RecycleBackoff"/> for the NEXT recycle's
    /// required spacing. Component-scoped like the pace stamp it modulates.</summary>
    private int _recycleStreak;
    /// <summary>
    /// Whether the CURRENT refusal streak has already been reported. Cleared only on a
    /// successful subscribe, so the log records the TRANSITION into partial coverage once
    /// — not the 60 s retry that follows it, sixty times an hour, burying every other
    /// failure on the Health page. The ongoing state is visible on that page's presence
    /// row; the recycle entries below carry the ongoing cost.
    /// </summary>
    private bool _refusalLogged;

    /// <summary>
    /// The <c>_refusalLogged</c> idiom one level down (register item 17): whether the
    /// CURRENT connection-level failure stretch has been reported. A failed nonce mint,
    /// a failed handshake, and a socket dying before the subscribe completed all share
    /// this gate; it clears the moment the service ANSWERS a subscribe either way,
    /// because an answer proves the connection level works. Before this, a stretch of
    /// "not connecting" — the exact state the tooltip and Health row show — was
    /// entirely invisible in diagnostics, which is what made the 10 August acceptance
    /// question unanswerable from the log.
    /// </summary>
    private volatile bool _connectFailureLogged;

    /// <summary>Whether the current cycle's socket ever opened (Connected fired).</summary>
    private volatile bool _cycleConnected;

    /// <summary>Whether the current cycle's richpresence subscribe has been accounted
    /// for — a service verdict (accepted or refused) OR a connection-level failure the
    /// catch already routed to <see cref="LogConnectFailure"/>. The Disconnected
    /// handler logs a pre-subscribe drop only when this is still false, i.e. the cycle
    /// died before the subscribe attempt got anywhere at all.</summary>
    private volatile bool _cycleHadSubscribeOutcome;

    public XboxPresenceRta(RtaConnection connection, string xuid,
        TimeSpan? pokeDebounce = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<DateTimeOffset>? utcNow = null,
        DiagnosticLog? diagnostics = null)
    {
        _connection = connection;
        _xuid = xuid;
        _pokeDebounce = pokeDebounce ?? DefaultPokeDebounce;
        _delay = delay ?? (static (duration, ct) => Task.Delay(duration, ct));
        _utcNow = utcNow ?? (static () => DateTimeOffset.UtcNow);
        _diagnostics = diagnostics ?? DiagnosticLog.Current;
        // Register item 17: the connect stages the log used to be blind to.
        _connection.ConnectCycleFailed += (stage, ex) => LogConnectFailure(
            stage == RtaConnectStage.Ticket
                ? "its connect nonce could not be minted"
                : "the WebSocket handshake failed", ex);
        // U-SUBLOOP: each loop is bound to the cycle whose Connected started it (the
        // 0.52.32 token, read here while the new cycle is current), so a loop parked in
        // the 60 s retry dies with ITS socket instead of waking to join a replacement.
        _connection.Connected += () =>
        {
            _cycleConnected = true;
            _cycleHadSubscribeOutcome = false;
            _ = SubscribeLoopAsync(_connection.CycleToken);
        };
        _connection.Disconnected += reason =>
        {
            // Item 17's third state: the socket OPENED and then died before the service
            // ever answered the subscribe — invisible to both the refusal logging (no
            // verdict) and the connect-stage event (the socket did open).
            if (_cycleConnected && !_cycleHadSubscribeOutcome)
            {
                LogConnectFailure("the socket dropped before the subscribe completed",
                    new RtaException(reason));
            }
            _cycleConnected = false;
            _subscribed = false;
            _richPresenceSubscriptionId = NoSubscription;
            // A new socket's event stream starts from unknown state; the resubscribe's
            // own poke re-anchors, so nothing real can be suppressed by a stale print.
            _lastEventFingerprint = null;
            _lastEventHadGame = false;
            HealthChanged?.Invoke();
        };
        // Any MATERIAL pushed change — and any Resync loss signal — is answered the
        // same way: one confirmed snapshot through the ordinary presence path.
        //
        // ROUTED BY SUBSCRIPTION ID since 0.52.44, and this is load-bearing rather than
        // tidiness. This socket now carries a SECOND subscription (devices), whose payload
        // is a different shape entirely — probe 1 recorded "Scarlett:true". Feeding that to
        // OnEventReceived would fail the fingerprint, and an unreadable payload FAILS OPEN
        // to a poke by design, so every device-state flap would have bought an OpenXBL
        // presence call. Only richpresence events are triggers.
        _connection.EventReceived += (subscriptionId, payload) =>
        {
            if (subscriptionId != _richPresenceSubscriptionId) return;
            OnEventReceived(payload);
        };
        _connection.ResyncRequested += OnResyncRequested;
    }

    /// <summary>Last stamp starting a Resync suppression window: a successful subscribe
    /// (whose own poke just fetched current state) or a previously accepted Resync.
    /// Interlocked because Resync dispatches on the receive loop while subscribes run on
    /// their own task.</summary>
    private long _resyncSuppressUntilBaseTicks;

    private void OnResyncRequested()
    {
        var now = _utcNow();
        var last = Interlocked.Read(ref _resyncSuppressUntilBaseTicks);
        if (now.UtcTicks - last < ResyncSuppression.Ticks)
        {
            // Absorbed, and the log says so: an invisible suppression is the exact
            // failure 0.52.31 existed to end.
            _diagnostics.WriteNote("Xbox", "Presence.Poke",
                "service Resync absorbed — within "
                + $"{ResyncSuppression.TotalMinutes:N0} min of the last subscribe or Resync pass");
            return;
        }
        Interlocked.Exchange(ref _resyncSuppressUntilBaseTicks, now.UtcTicks);
        SchedulePoke("service Resync — data may have been lost");
    }

    /// <summary>
    /// One entry per connection-level failure stretch (register item 17), Warning so it
    /// reaches the Health page's failure list — the surface the owner reads. The gate is
    /// <see cref="_connectFailureLogged"/>; it re-arms when a subscribe gets a service
    /// answer, so recovery is visible from the subscribe entries that follow.
    /// </summary>
    private void LogConnectFailure(string what, Exception ex)
    {
        if (_connectFailureLogged) return;
        _connectFailureLogged = true;
        _diagnostics.WriteException("Xbox", "Presence.Connect", ex, "Warning",
            $"The presence push channel is not connecting — {what}. Reported once per " +
            "stretch; the reconnect ladder keeps retrying, and the polling path still " +
            "covers presence meanwhile.");
    }

    /// <summary>A presence change was pushed (or possibly lost): run one confirm poll now.</summary>
    public event Action? PokeRequested;

    /// <summary>Raised whenever <see cref="IsHealthy"/> may have flipped.</summary>
    public event Action? HealthChanged;

    /// <summary>True only while the socket is up AND the richpresence subscription is
    /// live — the sole state in which the safety poll may relax.</summary>
    public bool IsHealthy => _subscribed && _connection.IsConnected;

    public void Start() => _connection.Start();

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        await _connection.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
    }

    private async Task SubscribeLoopAsync(CancellationToken cycle)
    {
        // U-SUBLOOP (audit, both passes; the mechanism was confirmed and the old comment
        // here — that an ack timeout's abort ends this task via the loop condition — was
        // WRONG: `IsConnected` is the component's CURRENT state, so a loop parked in the
        // retry delay woke after a reconnect, saw the REPLACEMENT socket's true, and
        // joined it — a stale sibling re-subscribing the same resource, able to flip
        // `_subscribed` and recycle a working socket. The linked token makes the loop's
        // life exactly its own cycle's: the drop that ends the socket cancels the park.
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cycle, _cts.Token);
        // Cycle-scoped on Codex's instruction: two refusals must both come from THIS
        // socket before its recycle is earned; the pace stamp stays component-wide.
        var refusals = 0;

        // THE ORDERING EXPERIMENT (0.52.44). Once per cycle, BEFORE the first richpresence
        // attempt — not once per retry: a repeat subscribe would spend extra frames and bury
        // the very signal this exists to read. Its outcome is recorded and then reported
        // alongside the richpresence verdict below, because the pair is the whole datum.
        bool devicesAccepted;
        try
        {
            devicesAccepted = await TrySubscribeDevicesAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (_connection.IsConnected && !linked.IsCancellationRequested)
        {
            try
            {
                _richPresenceSubscriptionId = await _connection.SubscribeAsync(
                    RichPresenceResource(_xuid),
                    linked.Token).ConfigureAwait(false);
                _cycleHadSubscribeOutcome = true;
                _diagnostics.WriteNote("Xbox", "Presence.Subscribe",
                    "richpresence ACCEPTED; devices "
                    + (devicesAccepted ? "accepted" : "refused")
                    + " first (subscribe-order experiment)");
                // Back to full coverage: re-arm the transition reports so the NEXT fall
                // to partial — and the next connect-failure stretch — are recorded too,
                // and reset the recycle ladder (register item 19): an acceptance ends
                // the drought, so the next drought's first recycle is quick again.
                _refusalLogged = false;
                _connectFailureLogged = false;
                Interlocked.Exchange(ref _recycleStreak, 0);
                _subscribed = true;
                HealthChanged?.Invoke();
                // The ack's initial payload is null (probe fact) and RTA replays
                // nothing, so current state comes from one confirm poll right away —
                // which also starts the Resync suppression window: a [4] arriving just
                // after this poke has nothing to add to the state it fetched.
                Interlocked.Exchange(ref _resyncSuppressUntilBaseTicks, _utcNow().UtcTicks);
                PokeRequested?.Invoke();
                return;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (RtaException ex)
            {
                if (ex.StatusCode is null)
                {
                    // No status code means NO service verdict: the socket died, stopped
                    // answering, or was already closed under the subscribe — a
                    // connection-level failure (register item 17), not a refusal. The
                    // old code logged this with the refusal wording, which mislabelled
                    // an ack timeout as a Microsoft authorization decision.
                    LogConnectFailure("the socket dropped before the subscribe completed", ex);
                }
                else
                {
                    // The service ANSWERED — the connection level provably works, so a
                    // logged connect-failure stretch has ended and may report again.
                    _connectFailureLogged = false;
                    // 0.52.31 (owner-found 9 Aug 2026: "Should this failure for the full
                    // connection be showing up in the recent failures list? If so then it is
                    // not"). It was not — this whole channel wrote nothing to diagnostics, so
                    // the Health page's failure list never mentioned it, and neither did
                    // anything else. Reported ONCE per streak; see _refusalLogged.
                    if (!_refusalLogged)
                    {
                        _refusalLogged = true;
                        _diagnostics.WriteException("Xbox", "Presence.Subscribe", ex, "Warning",
                            "The account-wide presence subscription was refused. Microsoft grants " +
                            "it per connection, so this is expected; per-title push continues to " +
                            "cover recent games and the socket recycles periodically to retry.");
                        // The other half of the experiment's datum: a refusal is only evidence
                        // once it is known whether devices was accepted on the same socket.
                        _diagnostics.WriteNote("Xbox", "Presence.Subscribe",
                            "richpresence REFUSED; devices "
                            + (devicesAccepted ? "accepted" : "refused")
                            + " first (subscribe-order experiment)");
                    }
                }
                _cycleHadSubscribeOutcome = true;
                // A timed-out ack aborts the socket, which ends this cycle — and since
                // U-SUBLOOP that genuinely ends this task: the cycle token cancels the
                // retry park below. A REJECTION leaves the socket up — and acceptance is
                // per-connection, so after the threshold the socket is RECYCLED for a
                // fresh nonce (paced: each recycle costs one budgeted call; between
                // recycles the same-socket retry is free).
                _subscribed = false;
                _richPresenceSubscriptionId = NoSubscription;
                HealthChanged?.Invoke();
                refusals++;
                var now = _utcNow();
                var spacing = RecycleBackoff[Math.Min(
                    Volatile.Read(ref _recycleStreak), RecycleBackoff.Count - 1)];
                if (refusals >= RefusalRecycleThreshold
                    && now.UtcTicks - Interlocked.Read(ref _lastRecycleTicks)
                        >= spacing.Ticks)
                {
                    Interlocked.Exchange(ref _lastRecycleTicks, now.UtcTicks);
                    var streak = Interlocked.Increment(ref _recycleStreak);
                    var next = RecycleBackoff[Math.Min(streak, RecycleBackoff.Count - 1)];
                    // Every recycle mints a fresh nonce — ONE budgeted OpenXBL call. This
                    // is the entry that makes the channel's ongoing cost visible, and the
                    // ladder paces it so a sustained drought cannot flood the list.
                    _diagnostics.WriteException("Xbox", "Presence.Recycle", ex, "Warning",
                        "Recycling the presence socket for a fresh nonce after repeated " +
                        "refusals. Costs one OpenXBL request; the next recycle is paced at " +
                        $"{next.TotalMinutes:N0} minutes (the 5→10→15→30 " +
                        "ladder, reset by an accepted subscribe).");
                    _connection.Recycle();
                    return; // the fresh socket's Connected starts a new loop
                }
            }

            try
            {
                // The linked token, never the component's: this park is exactly where a
                // stale loop used to outlive its socket (U-SUBLOOP).
                await _delay(SubscribeRetryDelay, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Subscribes the device-presence resource, reporting whether Microsoft accepted it.
    /// <para>
    /// <b>Deliberately fail-soft, and deliberately outside the refusal accounting.</b> A refused
    /// devices subscribe must neither prevent the richpresence attempt nor count toward the
    /// recycle streak: this is an experiment riding along, and it must not be able to change the
    /// channel's spend or its recovery behaviour. Cancellation still propagates, so a torn-down
    /// cycle ends the loop rather than pressing on.
    /// </para>
    /// </summary>
    private async Task<bool> TrySubscribeDevicesAsync(CancellationToken ct)
    {
        try
        {
            await _connection.SubscribeAsync(DevicesResource(_xuid), ct).ConfigureAwait(false);
            return true;
        }
        catch (RtaException)
        {
            // Not logged on its own: the pair is the datum, and the richpresence verdict
            // below carries it. A lone "devices refused" line would be noise.
            return false;
        }
    }

    // Touched only on the connection's receive-loop thread (events and disconnects
    // both dispatch from there, sequentially), so no lock is needed.
    private string? _lastEventFingerprint;

    /// <summary>Whether the last fingerprinted payload contained an explicit game. Same
    /// thread discipline as <see cref="_lastEventFingerprint"/> — receive loop only — and
    /// cleared with it on disconnect, so a new socket starts from unknown state.</summary>
    private bool _lastEventHadGame;

    /// <summary>
    /// Owner-observed 8 Aug 2026, within the hour of `0.52.18` going live: during
    /// stable play his game re-pushed presence with only cosmetic differences —
    /// rich-presence text rewrites — and every push bought a confirm poll ("it synced
    /// again", ~1–2 min apart, each one OpenXBL call). A poke is now warranted only
    /// when the MATERIAL presence picture changed: the set of devices, titles, and
    /// their states. Anything the fingerprint cannot read fails OPEN to a poke, so a
    /// service shape-change can never silence real transitions; the 5-minute safety
    /// poll bounds every remaining case.
    /// </summary>
    private void OnEventReceived(System.Text.Json.JsonElement payload)
    {
        var fingerprint = PresenceFingerprint(payload);
        if (fingerprint is not null && fingerprint == _lastEventFingerprint) return;
        var previous = _lastEventFingerprint;
        var previousHadGame = _lastEventHadGame;
        var hasGame = fingerprint is not null && HasExplicitGame(payload);
        _lastEventFingerprint = fingerprint;
        _lastEventHadGame = hasGame;
        // 0.52.34 (owner-diagnosed 9 Aug 2026 by going AFK deliberately and watching the
        // tooltip): his account going OFFLINE empties presenceDetails and coming back
        // repopulates it, and the fingerprint treats empty-vs-non-empty as material on
        // purpose — that is how a quit is caught. So "went offline" and "quit a game" look
        // identical to it, and each AFK cycle bought two confirm polls plus two minutes of
        // 30 s cadence for an event carrying no information.
        //
        // They ARE separable, by the one question the fingerprint never asked: was a game
        // involved? No explicit game before and none after cannot be a launch or a quit. A
        // real quit always has a game on the BEFORE side and still pokes; a real launch
        // always puts one on the AFTER side and still pokes.
        //
        // ACCEPTED RISK, and it is a narrowing of the fail-open rule, not a free win: a
        // launch whose row OMITS isGame is no longer instant. Microsoft has always sent the
        // flag on game rows in every probe (8 Aug), the per-title channel covers recent
        // titles independently of this path, and the safety poll bounds the rest — so the
        // worst case is a launch seen within the safety interval instead of seconds, the
        // same trade the owner already accepted for 0.52.29.
        if (fingerprint is not null && !hasGame && !previousHadGame)
        {
            _diagnostics.WriteNote("Xbox", "Presence.Poke",
                $"suppressed, no game either side [{Show(previous)}] -> [{Show(fingerprint)}]");
            return;
        }
        // 0.52.33: name WHAT changed. Every poke source was invisible, so a cadence that
        // swung between 30 s and 5 min while idle could only be guessed at — the owner
        // eventually identified his account going offline/online by watching the tooltip
        // and going AFK deliberately. The tuples are device/title/state, not personal data,
        // and they are exactly the evidence needed to decide what "material" should mean.
        SchedulePoke(fingerprint is null
            ? $"unreadable payload — failing open; previous was [{Show(previous)}]"
            : $"presence changed [{Show(previous)}] -> [{Show(fingerprint)}]");
    }

    /// <summary>
    /// Whether the payload contains at least one entry Microsoft POSITIVELY marks as a game
    /// (<c>isGame:true</c>). Deliberately stricter than the fingerprint's rule, which keeps
    /// entries with a MISSING flag: this answers "was a game involved", and only an explicit
    /// yes counts. See the materiality gate in <c>OnEventReceived</c> for why.
    /// </summary>
    public static bool HasExplicitGame(System.Text.Json.JsonElement payload)
    {
        if (payload.ValueKind != System.Text.Json.JsonValueKind.Object) return false;
        if (!payload.TryGetProperty("presenceDetails", out var details)
            || details.ValueKind != System.Text.Json.JsonValueKind.Array)
        {
            return false;
        }
        foreach (var detail in details.EnumerateArray())
        {
            if (detail.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
            if (detail.TryGetProperty("isGame", out var gameEl)
                && gameEl.ValueKind == System.Text.Json.JsonValueKind.True)
            {
                return true;
            }
        }
        return false;
    }

    private static string Show(string? fingerprint) =>
        fingerprint is null ? "none" : fingerprint.Length == 0 ? "(no games)" : fingerprint;

    /// <summary>
    /// The material content of a pushed richpresence event: the sorted
    /// (device, titleId, state) tuples of the GAME entries in presenceDetails — and
    /// nothing else. Excluded on purpose: presence/rich-presence text and isPrimary
    /// (flap without the picture changing, owner-observed within the hour of 0.52.18);
    /// entries marked isGame:false and the account's top-level Online/Offline flag
    /// (owner's OpenXBL dashboard, 8 Aug 2026 evening: shell/app churn on an idle PC —
    /// the "Online"/Xbox-app rows the REST parser itself filters out — kept opening
    /// attention windows, pairs of presence calls a minute apart). An entry missing
    /// the isGame flag COUNTS — only an explicit false is excluded — so an omitted
    /// flag can never hide a launch, and an unreadable payload returns null so the
    /// caller pokes (fail-open). An empty game set prints as "" — the games→none
    /// transition still differs from games-present, so quits always poke.
    /// </summary>
    public static string? PresenceFingerprint(System.Text.Json.JsonElement payload)
    {
        if (payload.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
        if (!payload.TryGetProperty("presenceDetails", out var details)
            || details.ValueKind != System.Text.Json.JsonValueKind.Array)
        {
            return null;
        }

        var parts = new List<string>();
        // (HasExplicitGame below walks the same shape — keep the two in step.)
        foreach (var detail in details.EnumerateArray())
        {
            if (detail.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
            if (detail.TryGetProperty("isGame", out var gameEl)
                && gameEl.ValueKind == System.Text.Json.JsonValueKind.False)
            {
                continue;
            }
            var device = detail.TryGetProperty("device", out var deviceEl)
                && deviceEl.ValueKind == System.Text.Json.JsonValueKind.String
                    ? deviceEl.GetString() : "?";
            var titleId = detail.TryGetProperty("titleId", out var titleEl)
                ? (titleEl.ValueKind == System.Text.Json.JsonValueKind.String
                    ? titleEl.GetString() : titleEl.GetRawText())
                : "?";
            var state = detail.TryGetProperty("state", out var stateEl)
                && stateEl.ValueKind == System.Text.Json.JsonValueKind.String
                    ? stateEl.GetString() : "?";
            parts.Add($"{device}|{titleId}|{state}");
        }
        parts.Sort(StringComparer.Ordinal);
        return string.Join(",", parts);
    }

    private void SchedulePoke(string reason)
    {
        // Logged BEFORE the coalesce check, so the note records every trigger and says
        // which ones folded into a pending poke — the push-to-call ratio is the number
        // that matters for budget, and it was previously unobservable.
        var coalesced = Interlocked.Exchange(ref _pokePending, 1) == 1;
        _diagnostics.WriteNote("Xbox", "Presence.Poke",
            coalesced ? $"{reason} — coalesced into the pending poke" : reason);
        if (coalesced) return;
        _ = DebouncedPokeAsync();
    }

    private async Task DebouncedPokeAsync()
    {
        try
        {
            await _delay(_pokeDebounce, _cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Interlocked.Exchange(ref _pokePending, 0);
            return;
        }
        Interlocked.Exchange(ref _pokePending, 0);
        PokeRequested?.Invoke();
    }
}

/// <summary>
/// Whether the ACCOUNT-WIDE presence push channel may run at all. Extracted from the
/// view model so the decision itself is testable rather than merely grepped for.
/// </summary>
public static class XboxPresenceRtaGate
{
    /// <summary>
    /// The channel needs the real-time toggle, a configured Xbox account and an API
    /// client — and, since the `U-PAUSE` audit finding (9 Aug 2026), it must ALSO not be
    /// paused. Every connection cycle mints a metered OpenXBL nonce, and while auto-sync
    /// is paused the watcher discards every poke that spend buys: in the account-wide
    /// refused state the owner actually hit, that was ~12 wasted calls/hour, about 120
    /// across a paused night, on the one lever whose whole purpose is to spend nothing.
    /// <para>
    /// Deliberately NOT applied to the achievement socket: it costs no OpenXBL budget,
    /// and pausing sync was never a request to stop real-time unlocks.
    /// </para>
    /// </summary>
    public static bool ShouldStart(
        bool realTimeEnabled, bool xboxConfigured, bool hasApiClient, bool autoSyncPaused) =>
        realTimeEnabled && xboxConfigured && hasApiClient && !autoSyncPaused;
}

/// <summary>Tooltip wording for the presence push channel (pinned by checks; the
/// XboxRtaStatus idiom).</summary>
public static class XboxPresenceRtaStatus
{
    /// <summary>
    /// Null when neither presence layer is configured (no line beats noise). Three
    /// real states since 0.52.25 (owner-reported the same evening: "presence is still
    /// not connecting" while the per-title layer was working — the line only described
    /// the account-wide lottery channel and read as a failure): account-wide connected
    /// (everything instant, the relaxed poll); per-title only (recent games instant,
    /// ordinary polls — the expected state whenever Microsoft refuses the account-wide
    /// subscription); genuinely reconnecting (nothing pushing).
    /// </summary>
    /// <param name="cadence">
    /// What the watcher is ACTUALLY doing, not a constant. Until `0.52.28` this method took
    /// only the safety interval and so claimed "relaxed to 5 min" in every healthy state —
    /// true while idle, false the whole time a game was running (the `0.52.22` quit
    /// guarantor) or a transition was settling. On 9 Aug 2026 that line cost the owner about
    /// forty minutes: he watched a correct 30 s attention window against a tooltip insisting
    /// on 5 min, and reasonably reported it as a defect. A status line that can disagree
    /// with the behaviour it describes is worse than no status line.
    /// </param>
    public static string? Line(bool configured, bool healthy, XboxPresenceCadence cadence,
        int perTitleCount = 0)
    {
        ArgumentNullException.ThrowIfNull(cadence);
        if (!configured && perTitleCount <= 0) return null;
        // 0.52.29 (owner picked this from three rendered mocks): short labels, no
        // explanatory clause — he knows the model now and called the long form "long for
        // no reason". Coverage is the LABEL, cadence is the NUMBER, and the number is
        // bare: no "polls" suffix, no game count.
        //
        // FULL coverage stays SILENT while relaxed: that is the expected resting state, so
        // no news is good news, and a number appearing means spend is above the safety
        // cadence. PARTIAL always names its cadence — it is a caveated state, and the
        // number is what qualifies it now that this layer earns the relaxation too.
        var interval = Cadence(cadence.Interval);
        if (configured && healthy)
        {
            return cadence.Reason == XboxPresenceCadenceReason.Idle
                ? "Real-time presence: connected"
                : string.Create(CultureInfo.InvariantCulture,
                    $"Real-time presence: connected — {interval}");
        }
        if (perTitleCount > 0)
        {
            return string.Create(CultureInfo.InvariantCulture,
                $"Real-time presence: partial connection — {interval}");
        }
        return string.Create(CultureInfo.InvariantCulture,
            $"Real-time presence: reconnecting — {interval}");
    }

    /// <summary>
    /// The Health page's row (0.52.30, owner request 9 Aug 2026: the presence channel was
    /// missing from that page entirely). Deliberately says NOTHING about cadence — his
    /// words: "the app health section is purely to see if the services are connected or
    /// not", and the poll spend already has a home in the OpenXBL balance row above and in
    /// the sync-age tooltip. What it MUST make unambiguous is full versus partial: those
    /// are different coverage guarantees, and telling them apart has mattered repeatedly.
    /// </summary>
    public static string HealthLine(bool configured, bool healthy, int perTitleCount)
    {
        // Account-wide accepted: Microsoft pushes for EVERY title, not just recent ones.
        if (configured && healthy) return "full connection — all titles push";
        // The account-wide subscription is a per-connection lottery (probe-proven 8 Aug
        // 2026); losing it is the ordinary state, and the per-title layer still covers the
        // recent set deterministically. That is a real, useful distinction, not a failure.
        if (perTitleCount > 0)
        {
            return string.Create(CultureInfo.InvariantCulture,
                $"partial connection — {perTitleCount} recent games push");
        }
        return configured ? "not connected" : "off";
    }

    /// <summary>
    /// Cadences under five minutes read in seconds. "60 s" beside "5 min" is unmistakable;
    /// "1 min" beside "5 min" is the exact misreading these lines exist to prevent — proven
    /// by an injected break on 9 Aug 2026 that rendered precisely that.
    /// </summary>
    private static string Cadence(TimeSpan interval) =>
        interval >= TimeSpan.FromMinutes(5)
            ? XboxPollStatus.FormatInterval(interval)
            : string.Create(CultureInfo.InvariantCulture, $"{(long)interval.TotalSeconds} s");
}
