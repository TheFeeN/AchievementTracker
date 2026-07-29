namespace AchievementTracker.Core.Xbox;

/// <summary>
/// The "Xbox: {game} active — …" status line (the 0.46.12 precedent: user-visible wording
/// lives in Core and is check-pinned). With candidate-5 poll relief the line must not
/// claim a 60-second check while the RTA-covered safety poll is actually running at the
/// stretched cadence — the covered variant says what is really happening.
/// </summary>
public static class XboxPollStatus
{
    /// <param name="activeTitleCount">
    /// How many titles presence currently reports. CR-22b (audit 2026-07 finding #10): the watcher
    /// divides its budget between them — <c>perTitleInterval = AchievementInterval() *
    /// max(1, activeTitles.Count)</c>, so "each polls at twice that interval so the aggregate
    /// request rate stays within the same budget" — but this line was only ever handed the
    /// configured setting and never the count. Signed in on console and PC with the default 60 s,
    /// each title really polls every 120 s while the status bar claimed 60 s.
    /// </param>
    /// <param name="minimumPollSeconds">
    /// <c>XboxWatcherOptions.MinimumAchievementInterval</c> in seconds. Previously hard-coded 60
    /// here; it happens to equal the default, so it was duplication rather than a live error — but
    /// it would have desynchronised silently the moment that option changed.
    /// </param>
    public static string Line(string gameName, int configuredPollSeconds,
        bool rtaCovered, TimeSpan rtaCoveredInterval,
        int activeTitleCount = 1, int minimumPollSeconds = 60)
    {
        var pollSeconds = Math.Max(minimumPollSeconds, configuredPollSeconds)
            * Math.Max(1, activeTitleCount);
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
