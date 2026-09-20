using System.Diagnostics;
using System.Globalization;

namespace AchievementTracker.Core.Services;

/// <summary>
/// Splits one timed span into named stages for the diagnostics log (0.55.9; owner request
/// queued 14 August 2026). It exists because a slow first Xbox sync — 30–35 s against a
/// logged 8.6–16.2 s baseline — could only be blamed on the title-history walk by
/// elimination: the span was timed as a whole, so nothing in the log said which part was
/// slow. Each <see cref="Mark"/> closes the stage that has been running since the previous
/// mark (or since construction). Not thread-safe; one instance per operation.
/// </summary>
public sealed class StageTimings(Func<TimeSpan>? clock = null)
{
    private readonly Func<TimeSpan> _clock = clock ?? StartedStopwatch();
    private readonly List<(string Name, TimeSpan Elapsed)> _stages = [];
    private TimeSpan _last = TimeSpan.Zero;

    /// <summary>Closes the current stage under <paramref name="name"/>.</summary>
    public void Mark(string name)
    {
        var now = _clock();
        _stages.Add((name, now - _last));
        _last = now;
    }

    /// <summary>"history 28104 ms, persist 212 ms" — stages in the order they closed.</summary>
    public string Detail => string.Join(", ", _stages.Select(s =>
        string.Create(CultureInfo.InvariantCulture, $"{s.Name} {(long)s.Elapsed.TotalMilliseconds} ms")));

    private static Func<TimeSpan> StartedStopwatch()
    {
        var watch = Stopwatch.StartNew();
        return () => watch.Elapsed;
    }
}
