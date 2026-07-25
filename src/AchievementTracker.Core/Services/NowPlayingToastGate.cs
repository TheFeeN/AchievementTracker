namespace AchievementTracker.Core.Services;

/// <summary>
/// Decides when a "Now playing" toast fires: once per detected play session. The
/// first presence report of a title toasts — including the first detection after
/// app launch (owner decision, 25 July 2026) — repeats of the same title stay
/// silent (presence re-polls, library-reload re-announcements), switching titles
/// toasts the new one, and a nothing-playing gap re-arms the same title for its
/// next session.
/// </summary>
public sealed class NowPlayingToastGate
{
    private string? _lastKey;

    /// <summary>
    /// Null/blank = nothing playing (never toasts, re-arms the gate).
    /// Returns true exactly when a toast should fire for this key.
    /// </summary>
    public bool ShouldToast(string? currentKey)
    {
        if (string.IsNullOrWhiteSpace(currentKey))
        {
            _lastKey = null;
            return false;
        }
        if (string.Equals(_lastKey, currentKey, StringComparison.OrdinalIgnoreCase))
            return false;
        _lastKey = currentKey;
        return true;
    }

    /// <summary>Reconfigure/disconnect: the next detection counts as a fresh session.</summary>
    public void Reset() => _lastKey = null;
}
