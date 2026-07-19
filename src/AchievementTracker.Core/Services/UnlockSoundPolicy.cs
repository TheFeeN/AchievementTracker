namespace AchievementTracker.Core.Services;

/// <summary>
/// Decides whether an unlock notification should play its ping.
///
/// Simultaneous unlocks each raise their own notification, so a short coalescing window keeps a
/// burst to a single ping instead of a machine-gun run — the same reasoning behind the in-app
/// banner's "(+X more)" aggregation. The decision lives in Core, away from WPF, so it can be
/// driven deterministically; the App layer owns only the actual playback.
/// </summary>
public sealed class UnlockSoundPolicy
{
    /// <summary>Unlocks arriving within this window of the last ping are covered by that ping.</summary>
    public static readonly TimeSpan DefaultCoalesceWindow = TimeSpan.FromSeconds(2);

    private readonly TimeSpan _coalesceWindow;
    private readonly object _gate = new();
    private DateTimeOffset _lastPlayed = DateTimeOffset.MinValue;

    public UnlockSoundPolicy(TimeSpan? coalesceWindow = null) =>
        _coalesceWindow = coalesceWindow ?? DefaultCoalesceWindow;

    /// <summary>
    /// Returns true when this unlock should play the ping, recording it as the burst's ping.
    /// Platform watchers marshal to the UI thread, but this stays locked so a future caller on
    /// another thread cannot slip a duplicate ping through the window.
    /// </summary>
    public bool ShouldPlay(bool soundEnabled, DateTimeOffset now)
    {
        if (!soundEnabled) return false;

        lock (_gate)
        {
            if (now - _lastPlayed < _coalesceWindow) return false;
            _lastPlayed = now;
            return true;
        }
    }
}
