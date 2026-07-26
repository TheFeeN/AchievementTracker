namespace AchievementTracker.Core.Xbox;

/// <summary>
/// The "Xbox: {game} active — …" status line (the 0.46.12 precedent: user-visible wording
/// lives in Core and is check-pinned). With candidate-5 poll relief the line must not
/// claim a 60-second check while the RTA-covered safety poll is actually running at the
/// stretched cadence — the covered variant says what is really happening.
/// </summary>
public static class XboxPollStatus
{
    public static string Line(string gameName, int configuredPollSeconds,
        bool rtaCovered, TimeSpan rtaCoveredInterval)
    {
        var pollSeconds = Math.Max(60, configuredPollSeconds);
        if (!rtaCovered || rtaCoveredInterval <= TimeSpan.FromSeconds(pollSeconds))
        {
            // Pre-candidate-5 wording, byte-identical: a configured cadence at or above
            // the covered floor means relief adds nothing, so the honest line is the poll.
            return $"Xbox: {gameName} active — checking achievements every {pollSeconds} s.";
        }

        return "Xbox: " + gameName + " active — real-time unlocks connected; " +
               $"safety poll every {FormatInterval(rtaCoveredInterval)}.";
    }

    // Whole minutes read as "5 min"; anything else stays in seconds ("90 s").
    private static string FormatInterval(TimeSpan interval) =>
        interval >= TimeSpan.FromMinutes(1) && interval.Ticks % TimeSpan.TicksPerMinute == 0
            ? $"{(long)interval.TotalMinutes} min"
            : $"{(long)interval.TotalSeconds} s";
}
