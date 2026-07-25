using AchievementTracker.Core.Services;
using AchievementTracker.Core.Xbox;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AchievementTracker.App.ViewModels;

/// <summary>
/// Xbox library row. Property names deliberately mirror GameItemViewModel so
/// both platforms share the same game-row DataTemplate.
/// </summary>
public partial class XboxGameItemViewModel : ObservableObject
{
    public XboxGameItemViewModel(XboxGame game)
    {
        TitleId = game.TitleId;
        Name = game.Name;
        IconUrl = game.IconUrl;
        lastPlayedUnix = game.LastPlayed?.ToUnixTimeSeconds() ?? 0;
        achievementUnlocked = game.AchUnlocked;
        achievementTotal = game.AchTotal;
        scoreEarned = game.ScoreEarned;
        scoreTotal = game.ScoreTotal;
        playtimeMinutes = game.PlaytimeMinutes;
    }

    /// <summary>Minutes played per the stats service; null = never reported
    /// (Xbox 360-era titles) and the tooltip shows no playtime line.</summary>
    [ObservableProperty]
    private int? playtimeMinutes;

    public string TitleId { get; }
    public string Name { get; }
    public string? IconUrl { get; }

    /// <summary>Unix time the title was last played (0 = unknown). Drives list order;
    /// observable so a presence-driven advance can re-sort the list in-session.</summary>
    [ObservableProperty]
    private long lastPlayedUnix;

    [ObservableProperty]
    private int achievementUnlocked;

    [ObservableProperty]
    private int achievementTotal;

    [ObservableProperty]
    private int scoreEarned;

    [ObservableProperty]
    private int scoreTotal;

    [ObservableProperty]
    private int unreadUnlockCount;

    public bool HasUnreadUnlocks => UnreadUnlockCount > 0;
    public string UnreadUnlockText => $"{UnreadUnlockCount} new";

    public string AchievementText
    {
        get
        {
            var counts = AchievementTotal > 0
                ? $"🏆 {AchievementUnlocked} / {AchievementTotal}"
                : $"🏆 {AchievementUnlocked}";
            return ScoreTotal > 0 ? $"{counts}   🅶 {ScoreEarned} / {ScoreTotal}" : counts;
        }
    }

    public bool IsCompleted =>
        (AchievementTotal > 0 && AchievementUnlocked == AchievementTotal) ||
        (AchievementTotal == 0 && ScoreTotal > 0 && ScoreEarned == ScoreTotal);

    /// <summary>Titles reporting no achievements and no Gamerscore (apps, demos).</summary>
    public bool HasNoAchievements => AchievementTotal == 0 && ScoreTotal == 0 && AchievementUnlocked == 0;

    // "Closest to 100%" sort keys (owner request, 22 July 2026). Same member names on
    // all three platforms' game rows so GameListSort can drive any of the lists.
    /// <summary>0 = in progress, 1 = counts not confirmed, 2 = completed (bottom block).</summary>
    public int CompletionSortBucket => IsCompleted ? 2 : AchievementTotal > 0 ? 0 : 1;

    public int CompletionRemaining => AchievementTotal > 0
        ? Math.Max(0, AchievementTotal - AchievementUnlocked)
        : int.MaxValue;

    public double CompletionFraction => AchievementTotal > 0
        ? (double)AchievementUnlocked / AchievementTotal
        : -1;

    public string ToolTipText
    {
        get
        {
            var text = LastPlayedUnix > 0
                ? $"Last played {DateTimeOffset.FromUnixTimeSeconds(LastPlayedUnix).LocalDateTime:d MMM yyyy}"
                : Name;
            // Playtime leads, matching the Steam row's tooltip order; when the
            // fallback is the bare name, the hours read better underneath it.
            if (PlaytimeText.Line(PlaytimeMinutes) is { } played)
                text = LastPlayedUnix > 0 ? $"{played}\n{text}" : $"{text}\n{played}";
            return IsInactive ? $"{text}\nNo longer in your Xbox title history" : text;
        }
    }

    // M-11: set when a complete title-history response omitted this title. Display
    // metadata only — cached achievements stay browsable and nothing is deleted.
    [ObservableProperty]
    private bool isInactive;

    public void SetCounts(int unlocked, int total)
    {
        AchievementUnlocked = unlocked;
        AchievementTotal = total;
    }

    /// <summary>
    /// Repairs the Gamerscore from per-achievement data. Only ever raises a value: a
    /// truncated (earned-only) Xbox 360 achievement list would otherwise compute totals
    /// that are too low and overwrite correct ones.
    /// </summary>
    /// <returns>True when a value was actually raised.</returns>
    public bool RepairScore(int earned, int total)
    {
        var changed = false;
        if (earned > ScoreEarned) { ScoreEarned = earned; changed = true; }
        if (total > ScoreTotal) { ScoreTotal = total; changed = true; }
        return changed;
    }

    /// <summary>Monotonic: a stale presence report must never move a row backwards.</summary>
    public void AdvanceActivity(long unix)
    {
        if (unix > LastPlayedUnix) LastPlayedUnix = unix;
    }

    public void AddUnreadUnlock() => UnreadUnlockCount++;

    public void ClearUnreadUnlocks() => UnreadUnlockCount = 0;

    partial void OnLastPlayedUnixChanged(long value) => OnPropertyChanged(nameof(ToolTipText));

    partial void OnIsInactiveChanged(bool value) => OnPropertyChanged(nameof(ToolTipText));

    partial void OnPlaytimeMinutesChanged(int? value) => OnPropertyChanged(nameof(ToolTipText));

    partial void OnAchievementUnlockedChanged(int value) => RaiseDerived();

    partial void OnAchievementTotalChanged(int value) => RaiseDerived();

    partial void OnScoreEarnedChanged(int value) => RaiseDerived();

    partial void OnScoreTotalChanged(int value) => RaiseDerived();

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
