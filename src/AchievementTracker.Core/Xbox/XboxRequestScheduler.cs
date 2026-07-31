using System.Diagnostics;

namespace AchievementTracker.Core.Xbox;

/// <summary>
/// Token bucket applied at the physical HTTP-send boundary. One shared client
/// therefore budgets watcher, library, and manual requests together.
/// Given a balance source (the X-RateLimit-Remaining observations the client
/// already captures on every response), the service's own count becomes the
/// authority: requests grant immediately while the key demonstrably has plenty
/// left this hour, fall back to bucket pacing once the reserve floor
/// approaches, and slow to a probe cadence at the hard floor so the next
/// response can observe the hourly reset. Without a source the bucket alone
/// governs, byte-identical to the pre-balance behaviour.
/// </summary>
public sealed class XboxRequestScheduler
{
    private readonly object _gate = new();
    private readonly double _capacity;
    private readonly double _tokensPerSecond;
    private readonly Func<long> _getTimestamp;
    private readonly long _timestampFrequency;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<XboxRateLimitObservation?>? _balanceSource;
    private readonly int _fastFloor;
    private readonly int _hardFloor;
    private readonly TimeSpan _probeInterval;
    private double _tokens;
    private long _lastTimestamp;
    private XboxRateLimitObservation? _grantBaseline;
    private int _grantsSinceObservation;
    private bool _hasProbe;
    private long _lastProbe;
    private int _interactiveWaiting;

    /// <summary>
    /// How long a deferring background request stands aside before re-checking
    /// whether the interactive queue has drained. Short and fixed: the point is
    /// to stay out of the way, not to model the refill.
    /// </summary>
    private static readonly TimeSpan InteractivePendingRecheck = TimeSpan.FromSeconds(1);

    public XboxRequestScheduler(
        double burstCapacity = 10,
        double requestsPerHour = 135,
        Func<long>? getTimestamp = null,
        long? timestampFrequency = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<XboxRateLimitObservation?>? balanceSource = null,
        int fastFloorRemaining = 30,
        int hardFloorRemaining = 10,
        TimeSpan? probeInterval = null)
    {
        if (burstCapacity < 1) throw new ArgumentOutOfRangeException(nameof(burstCapacity));
        if (requestsPerHour <= 0) throw new ArgumentOutOfRangeException(nameof(requestsPerHour));
        if (timestampFrequency is <= 0) throw new ArgumentOutOfRangeException(nameof(timestampFrequency));
        if (hardFloorRemaining < 0) throw new ArgumentOutOfRangeException(nameof(hardFloorRemaining));
        if (fastFloorRemaining <= hardFloorRemaining) throw new ArgumentOutOfRangeException(nameof(fastFloorRemaining));
        if (probeInterval is { } probe && probe <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(probeInterval));
        _capacity = burstCapacity;
        _tokens = burstCapacity;
        _tokensPerSecond = requestsPerHour / 3600d;
        _getTimestamp = getTimestamp ?? Stopwatch.GetTimestamp;
        _timestampFrequency = timestampFrequency ?? Stopwatch.Frequency;
        _delay = delay ?? ((wait, ct) => Task.Delay(wait, ct));
        _balanceSource = balanceSource;
        _fastFloor = fastFloorRemaining;
        _hardFloor = hardFloorRemaining;
        _probeInterval = probeInterval ?? TimeSpan.FromMinutes(5);
        _lastTimestamp = _getTimestamp();
    }

    public ValueTask WaitAsync(CancellationToken ct = default) =>
        WaitAsync(XboxRequestLanes.Current, ct);

    public async ValueTask WaitAsync(XboxRequestLane lane, CancellationToken ct = default)
    {
        var counted = false;
        try
        {
            while (true)
            {
                TimeSpan delay;
                lock (_gate)
                {
                    var now = _getTimestamp();
                    var elapsed = Math.Max(0, now - _lastTimestamp) / (double)_timestampFrequency;
                    _lastTimestamp = now;
                    _tokens = Math.Min(_capacity, _tokens + elapsed * _tokensPerSecond);

                    if (lane == XboxRequestLane.Background && _interactiveWaiting > 0)
                    {
                        // Background traffic never takes a grant out from under a
                        // waiting interactive request — the owner is watching the
                        // interactive one. Stand aside and re-check shortly.
                        delay = InteractivePendingRecheck;
                    }
                    else
                    {
                        var estimate = ObservedEstimate();
                        if (estimate is { } fat && fat > _fastFloor)
                        {
                            // The key demonstrably has plenty left this hour; the local
                            // bucket must not slow a spend the service itself allows.
                            // The bucket is deliberately not consumed: it stays the
                            // governor for the reserve band below the fast floor.
                            _grantsSinceObservation++;
                            return;
                        }

                        if (estimate is { } nearlySpent && nearlySpent <= _hardFloor)
                        {
                            // Nearly spent: one request per probe interval, so the next
                            // response (any status — 429s carry the header too) can
                            // observe the hourly reset. Bucket tokens are ignored here;
                            // spending the last few at bucket speed is exactly what
                            // this floor exists to prevent.
                            var sinceProbe = _hasProbe
                                ? TimeSpan.FromSeconds(Math.Max(0, now - _lastProbe) / (double)_timestampFrequency)
                                : _probeInterval;
                            if (sinceProbe >= _probeInterval)
                            {
                                _hasProbe = true;
                                _lastProbe = now;
                                _grantsSinceObservation++;
                                return;
                            }

                            delay = _probeInterval - sinceProbe;
                        }
                        else if (_tokens >= 1)
                        {
                            _tokens -= 1;
                            if (estimate is not null) _grantsSinceObservation++;
                            return;
                        }
                        else
                        {
                            delay = TimeSpan.FromSeconds((1 - _tokens) / _tokensPerSecond);
                        }
                    }

                    if (lane == XboxRequestLane.Interactive && !counted)
                    {
                        counted = true;
                        _interactiveWaiting++;
                    }
                }

                await _delay(delay, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            if (counted)
            {
                lock (_gate)
                {
                    _interactiveWaiting--;
                }
            }
        }
    }

    /// <summary>
    /// What an interactive request arriving now would wait before its grant.
    /// Read-only: consumes no token, no balance grant, and no probe slot. Feeds
    /// the owner-facing "waiting for the Xbox request budget" suffix (0.49.15).
    /// </summary>
    public TimeSpan EstimateWait()
    {
        lock (_gate)
        {
            var now = _getTimestamp();
            var elapsed = Math.Max(0, now - _lastTimestamp) / (double)_timestampFrequency;
            _lastTimestamp = now;
            _tokens = Math.Min(_capacity, _tokens + elapsed * _tokensPerSecond);

            var estimate = ObservedEstimate();
            if (estimate is { } fat && fat > _fastFloor) return TimeSpan.Zero;
            if (estimate is { } nearlySpent && nearlySpent <= _hardFloor)
            {
                var sinceProbe = _hasProbe
                    ? TimeSpan.FromSeconds(Math.Max(0, now - _lastProbe) / (double)_timestampFrequency)
                    : _probeInterval;
                return sinceProbe >= _probeInterval ? TimeSpan.Zero : _probeInterval - sinceProbe;
            }

            if (_tokens >= 1) return TimeSpan.Zero;
            return TimeSpan.FromSeconds((1 - _tokens) / _tokensPerSecond);
        }
    }

    /// <summary>
    /// Called under <see cref="_gate"/>. Conservative view of the key's
    /// remaining balance: the last observed header value minus every grant made
    /// since it was observed. A request granted before the observation arrived
    /// but still in flight can make this read slightly high; the floors absorb
    /// that bounded slop.
    /// </summary>
    private int? ObservedEstimate()
    {
        var observation = _balanceSource?.Invoke();
        if (observation is null) return null;
        if (!ReferenceEquals(observation, _grantBaseline))
        {
            _grantBaseline = observation;
            _grantsSinceObservation = 0;
        }

        return observation.Remaining - _grantsSinceObservation;
    }
}
