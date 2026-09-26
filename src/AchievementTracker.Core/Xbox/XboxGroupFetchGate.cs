namespace AchievementTracker.Core.Xbox;

/// <summary>
/// Orders one title's achievement-group fetches: only the most recently ISSUED fetch may save
/// or show its answer (review M14 / XBX-01, 26 September 2026).
/// </summary>
/// <remarks>
/// A burst of unlocks starts several fetches for the same title, and whichever finished last
/// used to win, even one issued before the final unlock (the server still saying "not
/// complete") that overwrote the fresher answer, after which nothing re-fetched for seven days.
/// A fetch takes a generation when it is issued; a fetch that is no longer the newest drops its
/// answer. Thread-safe: fetches run on the thread pool.
/// </remarks>
public sealed class XboxGroupFetchGate
{
    private readonly Dictionary<string, int> _generations = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Called just before a request goes out; returns that request's generation.</summary>
    public int Issue(string titleId)
    {
        lock (_generations)
        {
            var next = _generations.GetValueOrDefault(titleId) + 1;
            _generations[titleId] = next;
            return next;
        }
    }

    /// <summary>True while no later request for the title has been issued.</summary>
    public bool IsNewest(string titleId, int generation)
    {
        lock (_generations) return _generations.GetValueOrDefault(titleId) == generation;
    }
}
