namespace AchievementTracker.Core.Services;

/// <summary>
/// Relative-time wording for the status bar sync ages and their tooltips. Lives in
/// Core (not the WPF layer) so the deterministic runner can pin the rules — the
/// same reason UnlockStatusText and XboxAccountSummary.Format live here.
/// </summary>
public static class TimeText
{
    /// <summary>
    /// "never", "42 s ago", "5 min ago", "3 h ago", "2 d ago". Sub-minute ages show
    /// real seconds (owner request, 25 July 2026): the old "just now" covered
    /// anything under 90 s, which read as too generic beside services the app polls
    /// every few seconds.
    /// </summary>
    public static string Ago(DateTimeOffset? at) => Ago(at, DateTimeOffset.UtcNow);

    /// <summary>Testable overload: the caller supplies "now".</summary>
    public static string Ago(DateTimeOffset? at, DateTimeOffset now)
    {
        if (at is null) return "never";
        var age = now - at.Value;
        // A stamp fractionally ahead of the clock (skew, coarse timers) reads as the
        // freshest age, never as a negative number.
        if (age < TimeSpan.Zero) age = TimeSpan.Zero;
        return age switch
        {
            { TotalSeconds: < 60 } => $"{(int)age.TotalSeconds} s ago",
            { TotalMinutes: < 60 } => $"{(int)age.TotalMinutes} min ago",
            { TotalHours: < 24 } => $"{(int)age.TotalHours} h ago",
            _ => $"{(int)age.TotalDays} d ago",
        };
    }

    public static string SyncToolTip(
        SyncActivityTimestamps activity, string achievementTerm = "achievement") =>
        $"Last account/library sync: {Ago(activity.Account)}\n" +
        $"Last {achievementTerm} sync: {Ago(activity.Achievements)}";
}
