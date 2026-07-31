namespace AchievementTracker.Core.Xbox;

/// <summary>
/// Owner-facing wording for a foreground operation paced by the shared OpenXBL
/// request budget (0.49.15). A paced sync used to read as a hang; the suffix
/// names what it is actually doing and roughly how long it will take.
/// </summary>
public static class XboxBudgetStatus
{
    /// <summary>
    /// Waits at or under this stay silent — pacing the owner cannot feel is
    /// not worth naming.
    /// </summary>
    public static readonly TimeSpan SilenceThreshold = TimeSpan.FromSeconds(3);

    public static string Compose(string baseMessage, TimeSpan estimatedWait)
    {
        if (estimatedWait <= SilenceThreshold) return baseMessage;
        var wait = estimatedWait >= TimeSpan.FromSeconds(100)
            ? $"~{Math.Ceiling(estimatedWait.TotalMinutes):0} min"
            : $"~{Math.Ceiling(estimatedWait.TotalSeconds):0} s";
        return $"{baseMessage} (waiting {wait} for the Xbox request budget)";
    }
}
