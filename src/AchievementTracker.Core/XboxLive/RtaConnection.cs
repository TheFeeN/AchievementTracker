using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AchievementTracker.Core.Services;

namespace AchievementTracker.Core.XboxLive;

/// <summary>
/// The socket seam under <see cref="RtaConnection"/>, faked by the deterministic checks.
/// <see cref="ReceiveAsync"/> deliberately takes NO CancellationToken: cancelling
/// <c>ClientWebSocket.ReceiveAsync</c> ABORTS the socket (probe-verified trap,
/// 25 July 2026) — termination happens via <see cref="Abort"/>, which the receive
/// observes as a null message.
/// </summary>
public interface IRtaSocket : IDisposable
{
    /// <summary>A null <paramref name="authorizationHeader"/> means the endpoint carries
    /// its own credential (the nonce-authorized presence route, 8 Aug 2026).</summary>
    Task ConnectAsync(Uri endpoint, string? authorizationHeader, CancellationToken ct);
    Task SendAsync(string message, CancellationToken ct);

    /// <summary>The next complete text message, or null once the socket is closed/aborted.</summary>
    Task<string?> ReceiveAsync();

    void Abort();
}

/// <summary>
/// The subscription surface <see cref="XboxRtaWatcher"/> consumes — implemented by
/// <see cref="RtaConnection"/>, faked by the deterministic checks.
/// </summary>
public interface IRtaSubscriber
{
    bool IsConnected { get; }
    Task<int> SubscribeAsync(string resourceUri, CancellationToken ct = default);
    Task<bool> TryUnsubscribeAsync(int subscriptionId, CancellationToken ct = default);
}

/// <summary>Production <see cref="IRtaSocket"/> over one <see cref="ClientWebSocket"/>.</summary>
public sealed class ClientWebSocketRtaSocket : IRtaSocket
{
    public const string SubProtocol = "rta.xboxlive.com.V2";

    private readonly ClientWebSocket _ws = new();
    private readonly TimeSpan _keepAliveInterval;
    private readonly TimeSpan _keepAliveTimeout;

    public ClientWebSocketRtaSocket(TimeSpan keepAliveInterval, TimeSpan keepAliveTimeout)
    {
        _keepAliveInterval = keepAliveInterval;
        _keepAliveTimeout = keepAliveTimeout;
    }

    public async Task ConnectAsync(Uri endpoint, string? authorizationHeader, CancellationToken ct)
    {
        _ws.Options.AddSubProtocol(SubProtocol);
        if (authorizationHeader is not null)
            _ws.Options.SetRequestHeader("Authorization", authorizationHeader);
        // A-1 (26 July 2026 review): the liveness watchdog the RTA plan specified and
        // which was never built. The receive loop has no timer, so a socket that stops
        // delivering WITHOUT closing used to leave the connection "up" forever — keeping
        // titles RTA-covered and holding candidate 5's safety poll at five minutes while
        // nothing arrived. Ping/Pong is the right signal because it is POSITIVE: silence
        // from the achievements channel is normal for hours of play, but an unanswered
        // Ping is evidence. KeepAliveTimeout defaults to InfiniteTimeSpan — i.e. .NET
        // sends Pings but never acts on a missing Pong — so BOTH values are required.
        // The abort lands on the existing path: ReceiveAsync returns null, the loop
        // raises Disconnected, subscription ids clear, and the poll returns to 60 s.
        _ws.Options.KeepAliveInterval = _keepAliveInterval;
        _ws.Options.KeepAliveTimeout = _keepAliveTimeout;
        await _ws.ConnectAsync(endpoint, ct).ConfigureAwait(false);
    }

    public async Task SendAsync(string message, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(message);
        await _ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text,
            endOfMessage: true, ct).ConfigureAwait(false);
    }

    public async Task<string?> ReceiveAsync()
    {
        // CancellationToken.None is deliberate — see the IRtaSocket contract.
        var buffer = new byte[16 * 1024];
        using var stream = new MemoryStream();
        try
        {
            while (true)
            {
                var result = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer),
                    CancellationToken.None).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) return null;
                stream.Write(buffer, 0, result.Count);
                if (result.EndOfMessage)
                    return Encoding.UTF8.GetString(stream.ToArray());
            }
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException
            or InvalidOperationException or OperationCanceledException or IOException)
        {
            return null; // aborted or torn down — the connection loop owns recovery
        }
    }

    public void Abort()
    {
        try
        {
            _ws.Abort();
        }
        catch (ObjectDisposedException)
        {
            // Already torn down — abort is idempotent for our purposes.
        }
    }

    public void Dispose() => _ws.Dispose();
}

/// <summary>
/// How one RTA socket cycle is established: the endpoint to dial and the Authorization
/// header to present. A null header means the endpoint carries its own credential —
/// the OpenXBL nonce route (probe-verified 8 Aug 2026), where each cycle mints a fresh
/// single-use nonce into the connect URI.
/// </summary>
public sealed record RtaConnectTicket(Uri Endpoint, string? AuthorizationHeader);

/// <summary>The stage a connect cycle failed in before the socket opened.</summary>
public enum RtaConnectStage
{
    /// <summary>The connect ticket could not be produced — the presence route's metered
    /// OpenXBL nonce mint, or the XSTS route's auth-header mint.</summary>
    Ticket,

    /// <summary>The WebSocket handshake to the endpoint failed.</summary>
    Handshake,
}

public sealed record RtaConnectionOptions(
    TimeSpan ReconnectBaseDelay,
    TimeSpan ReconnectMaxDelay,
    TimeSpan AckTimeout)
{
    public static readonly RtaConnectionOptions Default = new(
        ReconnectBaseDelay: TimeSpan.FromSeconds(5),
        ReconnectMaxDelay: TimeSpan.FromMinutes(2),
        AckTimeout: TimeSpan.FromSeconds(30));

    /// <summary>
    /// How often the socket Pings the service (A-1). 30 s matches .NET's own default
    /// cadence and is cheap: a Ping/Pong pair is a few bytes on a connection the app
    /// already holds open, and it is NOT a service API request, so the OpenXBL hourly
    /// allowance is untouched.
    /// </summary>
    public TimeSpan KeepAliveInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a Pong may take before the socket is aborted as dead (A-1). MUST be a
    /// finite value: .NET's default is <see cref="Timeout.InfiniteTimeSpan"/>, which
    /// sends Pings but never acts on a missing Pong — the exact gap that let a dead
    /// socket keep reporting itself connected. 20 s is generous for a healthy link and
    /// still returns the safety poll to its normal cadence inside a minute.
    /// </summary>
    public TimeSpan KeepAliveTimeout { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Planned socket lifetime; null = reconnect only on failure. Microsoft's RTA V2
    /// service ends connections at ~2 hours and its own SDK proactively rotates at
    /// ~90 minutes because some WebSocket stacks miss the service-side close (banked
    /// 8 Aug 2026 from the capability review). A planned rotation reconnects
    /// IMMEDIATELY — no backoff — and rides the ordinary Connected path, whose
    /// resubscribe + reconciliation covers the no-replay gap like any other reconnect.
    /// </summary>
    public TimeSpan? SessionLifetime { get; init; }

    /// <summary>
    /// How long a cycle must hold the connection open before the reconnect ladder counts
    /// it a success and resets. Zero (the default) keeps the original rule — a completed
    /// handshake resets — which is correct for the XSTS achievement socket, where a
    /// reconnect costs nothing and fast recovery is pure upside.
    /// <para>
    /// A NON-ZERO value is for a route where every cycle spends money. The presence socket
    /// mints a fresh metered OpenXBL nonce per connect, so a socket that handshakes and
    /// then dies — an unacknowledged subscribe (aborted at <see cref="AckTimeout"/>), a
    /// keep-alive timeout, or a service-side close — used to reset the ladder every time
    /// and retry forever at the 5 s base delay. <see cref="ReconnectMaxDelay"/> was then
    /// unreachable on exactly the path it was raised to bound (audit `U-BACKOFF`,
    /// 9 Aug 2026). Set this above <see cref="AckTimeout"/> so those two failure modes
    /// cannot look stable.
    /// </para>
    /// <para>
    /// A subscription REFUSED on a socket that stays open still counts as stable: refusal
    /// is a per-connection service verdict, and the paced recycler — not transport backoff
    /// — owns its retry cadence.
    /// </para>
    /// </summary>
    public TimeSpan MinimumStableUptime { get; init; } = TimeSpan.Zero;
}

/// <summary>
/// One reconnecting RTA WebSocket: connects with the <see cref="XboxLiveAuth"/> header,
/// correlates subscribe/unsubscribe acknowledgments by sequence number, dispatches event
/// frames, and reconnects with jittered exponential backoff. RTA replays nothing across a
/// drop (probe-proven), so subscribers MUST answer <see cref="Connected"/> — raised on
/// every successful (re)connect — with resubscribe + REST reconciliation. An unauthorized
/// auth failure stops the loop and raises <see cref="AuthRequired"/> once (the amber
/// reconnect reminder path); transient failures retry forever.
/// </summary>
public sealed class RtaConnection : IAsyncDisposable, IRtaSubscriber
{
    public static readonly Uri Endpoint = new("wss://rta.xboxlive.com/connect");

    private readonly Func<CancellationToken, Task<RtaConnectTicket>> _connect;
    private readonly Action? _invalidateAuth;
    private readonly Func<IRtaSocket> _socketFactory;
    private readonly RtaConnectionOptions _options;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<double> _jitterSample;
    private readonly Func<TimeSpan> _monotonic;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<RtaFrame>> _pending = new();

    /// <summary>
    /// Process-wide monotonic source for <see cref="RtaConnectionOptions.MinimumStableUptime"/>.
    /// Deliberately NOT a wall clock: a DST shift or an NTP correction must not be able to
    /// make a 5-second connection look stable (or a stable one look brief), and a check
    /// must be able to drive uptime without sleeping.
    /// </summary>
    private static readonly Stopwatch ProcessUptime = Stopwatch.StartNew();

    private CancellationTokenSource? _cts;
    private volatile CancellationTokenSource? _cycleCts;
    private Task? _loop;
    private volatile IRtaSocket? _socket;
    private volatile bool _isConnected;
    private int _sequence;
    private int _unparseableFrames;

    /// <summary>
    /// <paramref name="authHeader"/> mints the XBL3.0 header (normally
    /// <see cref="XboxLiveAuth.GetAuthHeaderAsync"/>); <paramref name="invalidateAuth"/>
    /// (normally <see cref="XboxLiveAuth.InvalidateAuthHeader"/>) is called after a failed
    /// cycle so an expired token re-mints on the next attempt. The socket factory, delay,
    /// and jitter sample are check seams with production defaults.
    /// </summary>
    public RtaConnection(Func<CancellationToken, Task<string>> authHeader,
        Action? invalidateAuth = null,
        Func<IRtaSocket>? socketFactory = null,
        RtaConnectionOptions? options = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<double>? jitterSample = null,
        Func<TimeSpan>? monotonic = null)
        : this(async ct => new RtaConnectTicket(Endpoint, await authHeader(ct).ConfigureAwait(false)),
            invalidateAuth, socketFactory, options, delay, jitterSample, monotonic)
    {
    }

    /// <summary>
    /// Ticket-mode constructor (8 Aug 2026): each cycle asks <paramref name="connectTicket"/>
    /// how to establish the socket — endpoint plus optional Authorization header. The
    /// nonce-authorized presence route mints a fresh OpenXBL nonce per cycle here and
    /// presents no header at all; the XSTS route above is a ticket that never changes
    /// its endpoint.
    /// </summary>
    public RtaConnection(Func<CancellationToken, Task<RtaConnectTicket>> connectTicket,
        Action? invalidateAuth = null,
        Func<IRtaSocket>? socketFactory = null,
        RtaConnectionOptions? options = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<double>? jitterSample = null,
        Func<TimeSpan>? monotonic = null)
    {
        _connect = connectTicket;
        _invalidateAuth = invalidateAuth;
        _options = options ?? RtaConnectionOptions.Default;
        _socketFactory = socketFactory
            ?? (() => new ClientWebSocketRtaSocket(
                _options.KeepAliveInterval, _options.KeepAliveTimeout));
        _delay = delay ?? (static (duration, ct) => Task.Delay(duration, ct));
        _jitterSample = jitterSample ?? (static () => Random.Shared.NextDouble());
        _monotonic = monotonic ?? (static () => ProcessUptime.Elapsed);
    }

    /// <summary>Raised on every successful (re)connect — resubscribe and reconcile now.</summary>
    public event Action? Connected;

    /// <summary>Raised when a connection attempt fails or an open connection drops.</summary>
    public event Action<string>? Disconnected;

    /// <summary>
    /// Raised when a connect cycle fails BEFORE the socket opens, with the stage that
    /// failed — the ticket mint or the WebSocket handshake (register item 17: these
    /// states were invisible in diagnostics while being exactly what the presence
    /// tooltip and Health row surface). Raised from an exception filter, so the
    /// existing failure flow — auth stop, invalidate, backoff — is unchanged; teardown
    /// cancellations are not reported.
    /// </summary>
    public event Action<RtaConnectStage, Exception>? ConnectCycleFailed;

    /// <summary>Raised per event frame with the subscription id and its detached payload.</summary>
    public event Action<int, JsonElement>? EventReceived;

    /// <summary>
    /// Raised for the service's [4] Resync control frame — Microsoft's explicit "data may
    /// have been lost" signal (SDK contract; adopted 8 Aug 2026). Subscribers answer with
    /// a bounded REST reconciliation, never by resubscribing — the subscriptions survive.
    /// </summary>
    public event Action? ResyncRequested;

    /// <summary>Raised once when only a fresh connect can fix the auth chain; the loop stops.</summary>
    public event Action<string>? AuthRequired;

    public bool IsConnected => _isConnected;

    /// <summary>
    /// Cancels when the CURRENT connection cycle ends — a drop, a rotation, a recycle or
    /// disposal. <see cref="Connected"/> subscribers do fire-and-forget resubscribe work;
    /// without this they kept sending against a socket the loop had already torn down and
    /// got "The real-time connection is not open." back (owner-observed 9 Aug 2026: every
    /// Settings save produced exactly that pair, from the OUTGOING connection).
    /// <para>
    /// Reads as already-cancelled between cycles, so a late handler does no work rather
    /// than failing noisily — a cancelled task is Canceled, not Faulted, so it also stops
    /// the fault logger reporting an expected teardown as a failure.
    /// </para>
    /// </summary>
    public CancellationToken CycleToken
    {
        get
        {
            var cycle = _cycleCts;
            if (cycle is null) return new CancellationToken(canceled: true);
            try
            {
                return cycle.Token;
            }
            catch (ObjectDisposedException)
            {
                // Raced the teardown below; the cycle is over either way.
                return new CancellationToken(canceled: true);
            }
        }
    }

    public bool AuthFailed { get; private set; }

    /// <summary>Frames the parser could not read — a protocol-drift telltale for diagnostics.</summary>
    public int UnparseableFrames => Volatile.Read(ref _unparseableFrames);

    public void Start()
    {
        if (_loop is not null) return;
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    /// <summary>
    /// Deliberately ends the CURRENT socket so the loop reconnects with a fresh ticket.
    /// For a subscriber whose subscription was REFUSED on this connection: acceptance is
    /// per-CONNECTION (probe-proven 8 Aug 2026 — the same account's richpresence
    /// subscribe was accepted twice in the morning run and refused in the evening run
    /// and in the owner's live app), so retrying the same socket may never succeed,
    /// while a fresh nonce gets a fresh authorization decision. Rides the ordinary
    /// drop path: Disconnected fires, subscriptions clear, backoff, reconnect.
    /// </summary>
    public void Recycle() => _socket?.Abort();

    public async ValueTask DisposeAsync()
    {
        if (_cts is null) return;
        _cts.Cancel();
        // The parked receive ignores cancellation by design; the abort is what unblocks it.
        _socket?.Abort();
        try
        {
            await (_loop ?? Task.CompletedTask).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown path.
        }
        _cts.Dispose();
        _cts = null;
        _loop = null;
    }

    /// <summary>
    /// Subscribes to an RTA resource and returns the subscription id from the ack. A
    /// rejection or missing id throws <see cref="RtaException"/>; an ack that never
    /// arrives within the timeout aborts the socket (a connection that eats acks is
    /// broken — the reconnect path recovers it) and throws.
    /// </summary>
    public async Task<int> SubscribeAsync(string resourceUri, CancellationToken ct = default)
    {
        var frame = await SendCorrelatedAsync(
            seq => RtaFrames.Subscribe(seq, resourceUri), ct).ConfigureAwait(false);
        if (frame.Status != 0)
        {
            throw new RtaException(
                $"The RTA subscribe was rejected ({frame.Status?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "no status"}): " +
                $"{frame.ErrorMessage ?? "no detail"}.", frame.Status);
        }
        return frame.SubscriptionId
            ?? throw new RtaException("The RTA subscribe ack carried no subscription id.");
    }

    /// <summary>
    /// Best-effort unsubscribe. The [2,…] frame form was not probe-verified; a rejection
    /// or timeout returns false and the caller falls back to a socket rebuild — never an
    /// exception, because cleanup must not break the watcher.
    /// </summary>
    public async Task<bool> TryUnsubscribeAsync(int subscriptionId, CancellationToken ct = default)
    {
        try
        {
            var frame = await SendCorrelatedAsync(
                seq => RtaFrames.Unsubscribe(seq, subscriptionId), ct,
                abortOnTimeout: false).ConfigureAwait(false);
            return frame.Status == 0;
        }
        catch (RtaException)
        {
            return false;
        }
    }

    private async Task<RtaFrame> SendCorrelatedAsync(
        Func<int, string> buildFrame, CancellationToken ct, bool abortOnTimeout = true)
    {
        // 0.52.35: cancellation is checked BEFORE the socket. 0.52.32 bound resubscribe
        // work to its connection cycle, but the throw below fired first — so a cancelled
        // cycle still surfaced as an RtaException and was logged as a failure, which is
        // exactly the noise 0.52.32 set out to remove (owner-observed on 0.52.34: the
        // "connection is not open" pair survived the fix). Order matters more than the
        // cancellation itself here.
        ct.ThrowIfCancellationRequested();
        var socket = _socket
            ?? throw new RtaException("The real-time connection is not open.");
        var seq = Interlocked.Increment(ref _sequence);
        var tcs = new TaskCompletionSource<RtaFrame>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[seq] = tcs;
        try
        {
            await socket.SendAsync(buildFrame(seq), ct).ConfigureAwait(false);
            var timeout = _delay(_options.AckTimeout, ct);
            var first = await Task.WhenAny(tcs.Task, timeout).ConfigureAwait(false);
            if (first == tcs.Task)
                return await tcs.Task.ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();
            if (abortOnTimeout) socket.Abort();
            throw new RtaException("The RTA request was never acknowledged.");
        }
        finally
        {
            _pending.TryRemove(seq, out _);
        }
    }

    [SuppressMessage("Design", "CA1031", Justification =
        "The reconnect loop is deliberately fail-soft: any connect/receive surprise " +
        "becomes a Disconnected cycle with backoff, never a dead watcher. Unauthorized " +
        "auth failures are handled specifically above the general catch.")]
    private async Task RunAsync(CancellationToken ct)
    {
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            IRtaSocket? socket = null;
            var reason = "The real-time connection closed.";
            var rotated = false;
            TimeSpan? connectedAt = null;
            try
            {
                RtaConnectTicket ticket;
                try
                {
                    ticket = await _connect(ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ReportConnectFailure(RtaConnectStage.Ticket, ex, ct))
                {
                    throw; // unreachable — the filter never handles
                }
                socket = _socketFactory();
                try
                {
                    await socket.ConnectAsync(ticket.Endpoint, ticket.AuthorizationHeader, ct)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ReportConnectFailure(RtaConnectStage.Handshake, ex, ct))
                {
                    throw; // unreachable — the filter never handles
                }
                _socket = socket;
                // Review XBX-14 (26 Sept 2026): a disposal that landed after the handshake
                // but before the line above read _socket as null and aborted nothing, and the
                // receive below ignores cancellation, so DisposeAsync waited on it for good
                // (a Settings save then left Xbox tracking stopped). DisposeAsync cancels
                // before it reads _socket, so checking here closes the gap: the finally
                // disposes this socket.
                ct.ThrowIfCancellationRequested();
                connectedAt = _monotonic();
                // A completed handshake resets the ladder ONLY where a cycle is free
                // (MinimumStableUptime = 0, the XSTS achievement socket — unchanged). Where
                // every cycle mints a metered nonce, success is measured by how long the
                // connection actually held, below.
                if (_options.MinimumStableUptime <= TimeSpan.Zero) failures = 0;
                _isConnected = true;
                // Opened BEFORE the handlers run so every subscribe they start is bound to
                // THIS cycle and dies with it.
                _cycleCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                Connected?.Invoke();
                rotated = await ReceiveUntilClosedOrRotatedAsync(socket, ct).ConfigureAwait(false);
                if (rotated) reason = "The real-time connection rotated on schedule.";
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (XboxLiveAuthException ex) when (ex.Unauthorized)
            {
                AuthFailed = true;
                AuthRequired?.Invoke(ex.Message);
                return;
            }
            catch (Exception ex)
            {
                reason = ex.Message;
                // An expired XSTS surfaces as a rejected connect; re-mint next cycle.
                // (Nonce-route failures are XboxApiExceptions and land here too — ALL
                // of them retry on the backoff below, never stop: a sign-in refusal
                // must not kill the run (the 0.52.10 rule), and the polling path owns
                // telling the owner about a genuinely dead key.)
                _invalidateAuth?.Invoke();
            }
            finally
            {
                _isConnected = false;
                _socket = null;
                // Null it FIRST so anything reading CycleToken from here on gets the
                // already-cancelled token and never touches the source being disposed.
                // Cancel-then-dispose is the documented-safe order; the linked source must
                // be disposed or its registration on `ct` accumulates across reconnects.
                var cycle = _cycleCts;
                _cycleCts = null;
                cycle?.Cancel();
                cycle?.Dispose();
                socket?.Dispose();
                FaultPending();
            }

            // Sampled BEFORE the Disconnected handlers so a slow one (0.52.18 routes one
            // through a blocking Dispatcher.Invoke) cannot inflate the measured uptime.
            var endedAt = _monotonic();
            if (ct.IsCancellationRequested) return;
            Disconnected?.Invoke(reason);
            // A cycle that genuinely held the connection open is the success this route
            // measures. A rotation always qualifies — it ran the full SessionLifetime — so
            // this deliberately sits ABOVE the rotation continue.
            if (_options.MinimumStableUptime > TimeSpan.Zero
                && connectedAt is { } startedAt
                && endedAt - startedAt >= _options.MinimumStableUptime)
            {
                failures = 0;
            }
            // A planned rotation is not a failure: reconnect immediately, no backoff.
            if (rotated) continue;
            var backoff = ComputeBackoff(failures);
            failures++;
            try
            {
                await _delay(RetryTiming.ApplyJitter(backoff, _jitterSample()), ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Receives until the socket closes — or, with <see cref="RtaConnectionOptions.SessionLifetime"/>
    /// set, until the planned lifetime elapses first, in which case the socket is aborted
    /// deliberately and true is returned so the caller reconnects without backoff.
    /// </summary>
    private async Task<bool> ReceiveUntilClosedOrRotatedAsync(IRtaSocket socket, CancellationToken ct)
    {
        if (_options.SessionLifetime is not { } lifetime)
        {
            await ReceiveUntilClosedAsync(socket).ConfigureAwait(false);
            return false;
        }

        using var cycle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var receive = ReceiveUntilClosedAsync(socket);
        var rotation = RotationElapsedAsync(lifetime, cycle.Token);
        var first = await Task.WhenAny(receive, rotation).ConfigureAwait(false);
        var rotated = first == rotation && await rotation.ConfigureAwait(false)
            && !ct.IsCancellationRequested;
        if (rotated) socket.Abort();
        await receive.ConfigureAwait(false);
        cycle.Cancel(); // releases the parked rotation timer when the socket died first
        return rotated;
    }

    private async Task<bool> RotationElapsedAsync(TimeSpan lifetime, CancellationToken ct)
    {
        try
        {
            await _delay(lifetime, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private async Task ReceiveUntilClosedAsync(IRtaSocket socket)
    {
        while (true)
        {
            var text = await socket.ReceiveAsync().ConfigureAwait(false);
            if (text is null) return;
            DispatchFrame(text);
        }
    }

    private void DispatchFrame(string text)
    {
        var frame = RtaFrames.TryParse(text);
        if (frame is null)
        {
            Interlocked.Increment(ref _unparseableFrames);
            return;
        }

        switch (frame.Type)
        {
            case RtaFrameType.SubscribeResponse or RtaFrameType.UnsubscribeResponse:
                if (frame.Sequence is { } seq && _pending.TryRemove(seq, out var tcs))
                    tcs.TrySetResult(frame);
                break;
            case RtaFrameType.Event:
                if (frame.SubscriptionId is { } subId && frame.Payload is { } payload)
                    EventReceived?.Invoke(subId, payload);
                break;
            case RtaFrameType.Resync:
                ResyncRequested?.Invoke();
                break;
            default:
                break; // unknown frame types are tolerated — protocol drift must not kill the loop
        }
    }

    /// <summary>
    /// Exception-filter body for the two pre-open stages: raises
    /// <see cref="ConnectCycleFailed"/> and returns false, so the exception continues to
    /// the cycle's ordinary catches untouched. A cancellation during teardown is the
    /// loop ending, not a connect failure, and stays silent.
    /// </summary>
    private bool ReportConnectFailure(RtaConnectStage stage, Exception ex, CancellationToken ct)
    {
        if (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            ConnectCycleFailed?.Invoke(stage, ex);
        return false;
    }

    private void FaultPending()
    {
        foreach (var (seq, tcs) in _pending)
        {
            _pending.TryRemove(seq, out _);
            tcs.TrySetException(new RtaException(
                "The real-time connection dropped before the request was acknowledged."));
        }
    }

    private TimeSpan ComputeBackoff(int failures)
    {
        var shifted = _options.ReconnectBaseDelay.Ticks << Math.Min(failures, 10);
        return TimeSpan.FromTicks(Math.Min(_options.ReconnectMaxDelay.Ticks, shifted));
    }
}
