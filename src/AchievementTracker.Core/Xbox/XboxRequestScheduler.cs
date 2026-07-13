using System.Diagnostics;

namespace AchievementTracker.Core.Xbox;

/// <summary>
/// Token bucket applied at the physical HTTP-send boundary. One shared client
/// therefore budgets watcher, library, and manual requests together.
/// </summary>
public sealed class XboxRequestScheduler
{
    private readonly object _gate = new();
    private readonly double _capacity;
    private readonly double _tokensPerSecond;
    private readonly Func<long> _getTimestamp;
    private readonly long _timestampFrequency;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private double _tokens;
    private long _lastTimestamp;

    public XboxRequestScheduler(
        double burstCapacity = 10,
        double requestsPerHour = 135,
        Func<long>? getTimestamp = null,
        long? timestampFrequency = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        if (burstCapacity < 1) throw new ArgumentOutOfRangeException(nameof(burstCapacity));
        if (requestsPerHour <= 0) throw new ArgumentOutOfRangeException(nameof(requestsPerHour));
        if (timestampFrequency is <= 0) throw new ArgumentOutOfRangeException(nameof(timestampFrequency));
        _capacity = burstCapacity;
        _tokens = burstCapacity;
        _tokensPerSecond = requestsPerHour / 3600d;
        _getTimestamp = getTimestamp ?? Stopwatch.GetTimestamp;
        _timestampFrequency = timestampFrequency ?? Stopwatch.Frequency;
        _delay = delay ?? ((wait, ct) => Task.Delay(wait, ct));
        _lastTimestamp = _getTimestamp();
    }

    public async ValueTask WaitAsync(CancellationToken ct = default)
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
                if (_tokens >= 1)
                {
                    _tokens -= 1;
                    return;
                }

                delay = TimeSpan.FromSeconds((1 - _tokens) / _tokensPerSecond);
            }

            await _delay(delay, ct).ConfigureAwait(false);
        }
    }
}
