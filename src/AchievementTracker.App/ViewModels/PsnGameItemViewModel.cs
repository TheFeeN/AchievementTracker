using AchievementTracker.Core.Psn;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AchievementTracker.App.ViewModels;

/// <summary>
/// PlayStation library row. Property names deliberately mirror
/// GameItemViewModel/XboxGameItemViewModel so all platforms share one
/// game-row DataTemplate.
/// </summary>
public partial class PsnGameItemViewModel : ObservableObject
{
    public PsnGameItemViewModel(PsnGame game)
    {
        NpCommunicationId = game.NpCommunicationId;
        NpServiceName = game.NpServiceName;
        Name = game.Name;
        IconUrl = game.IconUrl;
        Platform = game.Platform;
        LastPlayedUnix = game.LastUpdated?.ToUnixTimeSeconds() ?? 0;
        earnedTotal = game.Earned.Total;
        definedTotal = game.Defined.Total;
        hasPlatinum = game.Earned.Platinum > 0;
        definesPlatinum = game.Defined.Platinum > 0;
    }

    public string NpCommunicationId { get; }
    public string NpServiceName { get; }
    public string Name { get; }
    public string? IconUrl { get; }
    public string Platform { get; }
    public long LastPlayedUnix { get; }

    [ObservableProperty]
    private int earnedTotal;

    [ObservableProperty]
    private int definedTotal;

    [ObservableProperty]
    private bool hasPlatinum;

    [ObservableProperty]
    private bool definesPlatinum;

    [ObservableProperty]
    private int unreadUnlockCount;

    public bool HasUnreadUnlocks => UnreadUnlockCount > 0;
    public string UnreadUnlockText => $"{UnreadUnlockCount} new";

    public string AchievementText
    {
        get
        {
            var counts = DefinedTotal > 0
                ? $"🏆 {EarnedTotal} / {DefinedTotal}"
                : $"🏆 {EarnedTotal}";
            var platform = Platform.Length > 0 ? $"   {Platform}" : "";
            return HasPlatinum ? $"{counts} 💎{platform}" : $"{counts}{platform}";
        }
    }

    public bool IsCompleted => DefinedTotal > 0 && EarnedTotal == DefinedTotal;

    public bool HasNoAchievements => DefinedTotal == 0 && EarnedTotal == 0;

    public string ToolTipText => LastPlayedUnix > 0
        ? $"Last trophy activity {DateTimeOffset.FromUnixTimeSeconds(LastPlayedUnix).LocalDateTime:d MMM yyyy}"
        : Name;

    public void SetCounts(int earned, int total)
    {
        EarnedTotal = earned;
        DefinedTotal = total;
    }

    public void AddUnreadUnlock() => UnreadUnlockCount++;

    public void ClearUnreadUnlocks() => UnreadUnlockCount = 0;

    partial void OnEarnedTotalChanged(int value) => RaiseDerived();

    partial void OnDefinedTotalChanged(int value) => RaiseDerived();

    partial void OnHasPlatinumChanged(bool value) => RaiseDerived();

    partial void OnUnreadUnlockCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasUnreadUnlocks));
        OnPropertyChanged(nameof(UnreadUnlockText));
    }

    private void RaiseDerived()
    {
        OnPropertyChanged(nameof(AchievementText));
        OnPropertyChanged(nameof(IsCompleted));
        OnPropertyChanged(nameof(HasNoAchievements));
    }
}
