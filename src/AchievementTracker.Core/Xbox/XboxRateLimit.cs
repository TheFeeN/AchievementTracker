namespace AchievementTracker.Core.Xbox;

/// <summary>An observed OpenXBL rate-limit balance (from X-RateLimit-Remaining).</summary>
public sealed record XboxRateLimitObservation(int Remaining, DateTimeOffset ObservedAt);

/// <summary>
/// The latest OpenXBL rate-limit balance, read from the X-RateLimit-Remaining header
/// each response already carries (owner request, 25 July 2026) — zero extra traffic.
/// Static because every OpenXBL client instance (the Xbox tab's and the Settings
/// Test &amp; Save's) observes the same per-key balance; the value is the whole key's
/// truth, unlike the client-side token-bucket's own accounting.
/// </summary>
public static class XboxRateLimit
{
    private static XboxRateLimitObservation? _latest;

    public static XboxRateLimitObservation? Latest => Volatile.Read(ref _latest);

    public static void Record(int remaining, DateTimeOffset observedAt) =>
        Volatile.Write(ref _latest, new XboxRateLimitObservation(remaining, observedAt));

    /// <summary>Checks only: clear the observation so tests cannot leak into each other.</summary>
    public static void Reset() => Volatile.Write(ref _latest, null);
}
