namespace AchievementTracker.Core.Services;

/// <summary>
/// Shared retry-timing rules for the platform clients and watchers (M-10).
/// Server-provided Retry-After values are honored but never trusted blindly:
/// a past HTTP date must not produce a negative delay (Task.Delay throws and
/// silently kills a watcher loop), and a skewed clock must not stall a watcher
/// for hours. Computed backoff gets positive-only jitter.
/// </summary>
public static class RetryTiming
{
    /// <summary>Longest server-suggested wait we accept before assuming clock skew.</summary>
    public static readonly TimeSpan MaxRetryAfter = TimeSpan.FromMinutes(30);

    /// <summary>Largest fraction of the base delay that jitter may add.</summary>
    public const double MaxJitterFraction = 0.25;

    /// <summary>
    /// Null for missing/zero/negative values so the caller applies its own
    /// default; longer waits are capped at <see cref="MaxRetryAfter"/>.
    /// </summary>
    public static TimeSpan? ClampRetryAfter(TimeSpan? retryAfter)
    {
        if (retryAfter is not { } value || value <= TimeSpan.Zero) return null;
        return value > MaxRetryAfter ? MaxRetryAfter : value;
    }

    /// <summary>
    /// Adds 0–25% to a computed backoff delay. <paramref name="sample"/> is a
    /// [0,1) random sample (injectable for deterministic tests); jitter is
    /// positive-only so a wait is never shortened below its base value.
    /// </summary>
    public static TimeSpan ApplyJitter(TimeSpan backoff, double sample)
    {
        if (backoff <= TimeSpan.Zero) return TimeSpan.Zero;
        if (double.IsNaN(sample)) sample = 0;
        var fraction = Math.Clamp(sample, 0, 1) * MaxJitterFraction;
        return backoff + TimeSpan.FromTicks((long)(backoff.Ticks * fraction));
    }
}
