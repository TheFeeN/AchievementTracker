using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AchievementTracker.App.ViewModels;

public sealed record InAppUnlockInfo(
    string Platform,
    string GameKey,
    string GameName,
    string AchievementName,
    double? RarityPercent,
    int Gamerscore,
    DateTimeOffset UnlockedAt);

public sealed class RecentUnlockItemViewModel(InAppUnlockInfo info)
{
    public string AchievementName { get; } = info.AchievementName;
    public string UnlockTimeText { get; } = info.UnlockedAt.LocalDateTime.ToString("HH:mm:ss");
    public string DetailText { get; } = BuildDetail(info);

    private static string BuildDetail(InAppUnlockInfo value)
    {
        var parts = new List<string>();
        if (value.RarityPercent is { } rarity) parts.Add($"{rarity:0.#}% rarity");
        if (value.Gamerscore > 0) parts.Add($"{value.Gamerscore} G");
        return string.Join(" · ", parts);
    }
}

public sealed partial class RecentUnlockGroupViewModel(
    string platform, string gameKey, string gameName) : ObservableObject
{
    public string Platform { get; } = platform;
    public string GameKey { get; } = gameKey;
    public string GameName { get; } = gameName;
    public string HeaderText => $"{Platform}  {GameName}  ({Items.Count})";
    public ObservableCollection<RecentUnlockItemViewModel> Items { get; } = [];

    public void Add(InAppUnlockInfo info)
    {
        Items.Insert(0, new RecentUnlockItemViewModel(info));
        OnPropertyChanged(nameof(HeaderText));
    }
}
