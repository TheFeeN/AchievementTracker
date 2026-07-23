using System.Collections.ObjectModel;
using AchievementTracker.Core.Services;

namespace AchievementTracker.App.ViewModels;

public sealed record InAppUnlockInfo(
    string Platform,
    string GameKey,
    string GameName,
    string AchievementName,
    double? RarityPercent,
    int Gamerscore,
    DateTimeOffset UnlockedAt);

/// <summary>
/// One row of the unlock-centre history feed. Built either from a cached
/// <see cref="UnlockHistoryEntry"/> (the durable account history) or live from an
/// in-session unlock; both flow through the same entry shape so the row renders
/// identically. The key deduplicates a live-inserted row against a later
/// "Show more" batch that re-reads it from the cache.
/// </summary>
public sealed class UnlockFeedItemViewModel(UnlockHistoryEntry entry)
{
    public string GameName { get; } = entry.GameName;
    public string Name { get; } = entry.Name;
    public string TimeText { get; } = entry.UnlockedAt.LocalDateTime.ToString("HH:mm");
    public string DetailText { get; } = UnlockHistoryFeed.DetailText(entry);
    public DateTimeOffset UnlockedAt { get; } = entry.UnlockedAt;

    public string BadgeLetter { get; } = entry.Platform switch
    {
        "Xbox" => "X",
        "PlayStation" => "P",
        _ => "S",
    };

    public string BadgeBackground { get; } = entry.Platform switch
    {
        "Xbox" => "#107C10",
        "PlayStation" => "#0070D1",
        _ => "#2A475E",
    };

    public string BadgeForeground { get; } = entry.Platform == "Steam" ? "#66C0F4" : "#FFFFFF";

    /// <summary>The owner-provided platform logo (0.45.14); used where rows show logos.</summary>
    public string LogoSource { get; } = entry.Platform switch
    {
        "Xbox" => "/Assets/platform-xbox.png",
        "PlayStation" => "/Assets/platform-psn.png",
        _ => "/Assets/platform-steam.png",
    };

    public string Key { get; } =
        $"{entry.Platform}|{entry.GameName}|{entry.Name}|{entry.UnlockedAt.ToUnixTimeSeconds()}";

    public static UnlockFeedItemViewModel FromLiveUnlock(InAppUnlockInfo info) =>
        new(new UnlockHistoryEntry(
            info.Platform, info.GameName, info.AchievementName, info.UnlockedAt,
            info.RarityPercent, info.Gamerscore > 0 ? info.Gamerscore : null, null));
}

/// <summary>A day group in the feed ("Today", "Yesterday", or a date), newest first.</summary>
public sealed class UnlockFeedDayViewModel(string label)
{
    public string Label { get; } = label;
    public ObservableCollection<UnlockFeedItemViewModel> Items { get; } = [];
}
