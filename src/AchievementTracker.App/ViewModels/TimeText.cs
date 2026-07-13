using AchievementTracker.Core.Services;

namespace AchievementTracker.App.ViewModels;

internal static class TimeText
{
    /// <summary>"never", "just now", "5 min ago", "3 h ago", "2 d ago".</summary>
    public static string Ago(DateTimeOffset? at)
    {
        if (at is null) return "never";
        var age = DateTimeOffset.UtcNow - at.Value;
        return age switch
        {
            { TotalSeconds: < 90 } => "just now",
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
