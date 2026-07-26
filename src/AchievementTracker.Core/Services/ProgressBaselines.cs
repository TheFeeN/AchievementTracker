namespace AchievementTracker.Core.Services;

/// <summary>
/// Session-only progress baselines for the "new progress" highlight (owner request,
/// 26 July 2026): the first value seen for an achievement this session is its baseline,
/// and anything gained above it renders as the brighter bar slice with a "(+N)" suffix.
/// Deliberately in-memory — an app restart is one of the two reset gestures; the other
/// is the owner's own Sync / Refresh actions. Automatic syncs and live pushes NEVER
/// move a baseline: Steam's tracked-counter refresh runs every few seconds while a game
/// is played, and Xbox reconciles after every RTA unlock — if those re-baselined, the
/// highlight would vanish the moment it appeared.
/// </summary>
public sealed class ProgressBaselines
{
    private readonly object _gate = new();
    private readonly Dictionary<string, double> _values = new(StringComparer.Ordinal);

    /// <summary>
    /// Returns the session baseline for this achievement, recording
    /// <paramref name="current"/> on first sight. A value below the stored baseline
    /// lowers it — a service-side correction must not render as fake gain.
    /// </summary>
    public double Observe(string gameId, string achievementKey, double current)
    {
        var key = Key(gameId, achievementKey);
        lock (_gate)
        {
            if (!_values.TryGetValue(key, out var baseline) || current < baseline)
                _values[key] = baseline = current;
            return baseline;
        }
    }

    /// <summary>Owner gesture: fold every highlight (the library Sync / Refresh button).</summary>
    public void Reset()
    {
        lock (_gate) _values.Clear();
    }

    /// <summary>Owner gesture scoped to one game (the per-game refresh button).</summary>
    public void ResetGame(string gameId)
    {
        var prefix = Key(gameId, "");
        lock (_gate)
        {
            foreach (var key in _values.Keys
                .Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
            {
                _values.Remove(key);
            }
        }
    }

    // The separator keeps game "1" from prefix-matching game "11" in ResetGame.
    private static string Key(string gameId, string achievementKey) =>
        $"{gameId}\n{achievementKey}";
}
