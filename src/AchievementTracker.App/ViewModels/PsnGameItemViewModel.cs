using AchievementTracker.Core.Psn;
using AchievementTracker.Core.Services;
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
        lastPlayedUnix = game.LastUpdated?.ToUnixTimeSeconds() ?? 0;
        earnedTotal = game.Earned.Total;
        definedTotal = game.Defined.Total;
        hasPlatinum = game.Earned.Platinum > 0;
        definesPlatinum = game.Defined.Platinum > 0;
        playtimeMinutes = game.PlaytimeMinutes;
    }

    /// <summary>Minutes played per Sony's game-list feed; null = no unambiguous
    /// match (PS3/Vita titles) and the tooltip shows no playtime line.</summary>
    [ObservableProperty]
    private int? playtimeMinutes;

    public string NpCommunicationId { get; }
    public string NpServiceName { get; }
    public string Name { get; }
    public string? IconUrl { get; }
    public string Platform { get; }

    // The activity poll advances this in-session so live sorting can re-order the library;
    // it may only ever move forward because the poll's first-page data is partial.
    [ObservableProperty]
    private long lastPlayedUnix;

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

    // "Closest to 100%" sort keys (owner request, 22 July 2026). Same member names on
    // all three platforms' game rows so GameListSort can drive any of the lists.
    /// <summary>0 = in progress, 1 = counts not confirmed, 2 = completed (bottom block).</summary>
    public int CompletionSortBucket => IsCompleted ? 2 : DefinedTotal > 0 ? 0 : 1;

    public int CompletionRemaining => DefinedTotal > 0
        ? Math.Max(0, DefinedTotal - EarnedTotal)
        : int.MaxValue;

    public double CompletionFraction => DefinedTotal > 0
        ? (double)EarnedTotal / DefinedTotal
        : -1;

    public string ToolTipText
    {
        get
        {
            var text = LastPlayedUnix > 0
                ? $"Last trophy activity {DateTimeOffset.FromUnixTimeSeconds(LastPlayedUnix).LocalDateTime:d MMM yyyy}"
                : Name;
            // Playtime leads, matching the Steam and Xbox rows; under a bare-name
            // fallback the hours read better underneath it.
            if (PlaytimeText.Line(PlaytimeMinutes) is { } played)
                text = LastPlayedUnix > 0 ? $"{played}\n{text}" : $"{text}\n{played}";
            return IsInactive ? $"{text}\nNo longer in your PlayStation trophy list" : text;
        }
    }

    // M-11: set when a complete trophy-library response omitted this title. Display
    // metadata only — cached trophies stay browsable and nothing is deleted.
    [ObservableProperty]
    private bool isInactive;

    public void SetCounts(int earned, int total)
    {
        EarnedTotal = earned;
        DefinedTotal = total;
    }

    /// <summary>Monotonic: a stale partial activity page must never move a row backwards.</summary>
    public void AdvanceActivity(long unix)
    {
        if (unix > LastPlayedUnix) LastPlayedUnix = unix;
    }

    public void AddUnreadUnlock() => UnreadUnlockCount++;

    public void ClearUnreadUnlocks() => UnreadUnlockCount = 0;

    partial void OnEarnedTotalChanged(int value) => RaiseDerived();

    partial void OnDefinedTotalChanged(int value) => RaiseDerived();

    partial void OnHasPlatinumChanged(bool value) => RaiseDerived();

    partial void OnLastPlayedUnixChanged(long value) => OnPropertyChanged(nameof(ToolTipText));

    partial void OnIsInactiveChanged(bool value) => OnPropertyChanged(nameof(ToolTipText));

    partial void OnPlaytimeMinutesChanged(int? value) => OnPropertyChanged(nameof(ToolTipText));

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
        OnPropertyChanged(nameof(CompletionSortBucket));
        OnPropertyChanged(nameof(CompletionRemaining));
        OnPropertyChanged(nameof(CompletionFraction));
    }
}
