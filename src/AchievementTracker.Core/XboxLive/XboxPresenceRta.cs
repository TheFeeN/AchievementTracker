using System.Globalization;

namespace AchievementTracker.Core.XboxLive;

/// <summary>
/// The Xbox presence push channel (owner go 8 Aug 2026; probe-proven the same evening:
/// every start/stop on PC and console arrived within seconds over the OpenXBL-nonce
/// socket, carrying the full multi-device detail set). Owns the nonce-authorized
/// <see cref="RtaConnection"/> with ONE account-level richpresence subscription.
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

    private readonly RtaConnection _connection;
    private readonly string _xuid;
    private readonly TimeSpan _pokeDebounce;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly CancellationTokenSource _cts = new();
    private volatile bool _subscribed;
    private int _pokePending;

    public XboxPresenceRta(RtaConnection connection, string xuid,
        TimeSpan? pokeDebounce = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _connection = connection;
        _xuid = xuid;
        _pokeDebounce = pokeDebounce ?? DefaultPokeDebounce;
        _delay = delay ?? (static (duration, ct) => Task.Delay(duration, ct));
        _connection.Connected += () => _ = SubscribeLoopAsync();
        _connection.Disconnected += _ =>
        {
            _subscribed = false;
            HealthChanged?.Invoke();
        };
        // Any pushed change — and any Resync loss signal — is answered the same way:
        // one confirmed snapshot through the ordinary presence path.
        _connection.EventReceived += (_, _) => SchedulePoke();
        _connection.ResyncRequested += SchedulePoke;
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

    private async Task SubscribeLoopAsync()
    {
        while (_connection.IsConnected && !_cts.IsCancellationRequested)
        {
            try
            {
                await _connection.SubscribeAsync(
                    $"https://userpresence.xboxlive.com/users/xuid({_xuid})/richpresence",
                    _cts.Token).ConfigureAwait(false);
                _subscribed = true;
                HealthChanged?.Invoke();
                // The ack's initial payload is null (probe fact) and RTA replays
                // nothing, so current state comes from one confirm poll right away.
                PokeRequested?.Invoke();
                return;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (RtaException)
            {
                // A timed-out ack already aborted the socket (the connection's own
                // rule) and the loop condition ends this task; a REJECTION leaves the
                // socket up, so retry on a slow cadence until it works or the socket
                // cycles to a fresh nonce.
                _subscribed = false;
                HealthChanged?.Invoke();
            }

            try
            {
                await _delay(SubscribeRetryDelay, _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private void SchedulePoke()
    {
        if (Interlocked.Exchange(ref _pokePending, 1) == 1) return;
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

/// <summary>Tooltip wording for the presence push channel (pinned by checks; the
/// XboxRtaStatus idiom).</summary>
public static class XboxPresenceRtaStatus
{
    /// <summary>Null when the channel is not configured at all (no line beats noise).</summary>
    public static string? Line(bool configured, bool healthy, TimeSpan safetyInterval) =>
        !configured
            ? null
            : healthy
                ? string.Create(CultureInfo.InvariantCulture,
                    $"Real-time presence: connected — presence poll relaxed to {(int)safetyInterval.TotalMinutes} min")
                : "Real-time presence: reconnecting — presence polls at the normal cadence";
}
