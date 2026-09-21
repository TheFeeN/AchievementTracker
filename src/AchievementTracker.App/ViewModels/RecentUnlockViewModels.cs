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

    /// <summary>Calendar date for rows shown outside a day group (the Stats latest-unlocks block).</summary>
    public string DateText { get; } = entry.UnlockedAt.LocalDateTime.ToString("d MMM yyyy");
    public string DetailText { get; } = UnlockHistoryFeed.DetailText(entry);
    public DateTimeOffset UnlockedAt { get; } = entry.UnlockedAt;

    /// <summary>The owner-provided platform logo (0.45.14) shown at the row's left edge.</summary>
    public string? LogoSource { get; } = entry.Platform switch
    {
        "Xbox" => "/Assets/platform-xbox.png",
        "PlayStation" => "/Assets/platform-psn.png",
        // No logo rather than the wrong one (0.55.16): the logos are owner-provided and there is
        // no RPCS3 asset yet, and falling through to Steam's would mislabel the row.
        "RPCS3" => null,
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
