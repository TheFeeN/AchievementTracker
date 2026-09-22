using AchievementTracker.Core.Models;
using AchievementTracker.Core.Rpcs3;
using AchievementTracker.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AchievementTracker.App.ViewModels;

/// <summary>
/// RPCS3 library row (0.55.14). Property names deliberately mirror the other three platforms'
/// game rows, so the one shared game-row DataTemplate and <c>GameListSort</c> drive it too.
/// </summary>
public partial class Rpcs3GameItemViewModel : ObservableObject
{
    public Rpcs3GameItemViewModel(Rpcs3Game game, string? iconPath)
    {
        NpCommId = game.NpCommId;
        TitleName = game.TitleName;
        IconUrl = Rpcs3IconSource.ToUrl(iconPath);
        name = game.DisplayName;
        serial = game.Serial;
        lastPlayedUnix = Activity(game);
        earnedTotal = game.Earned.Total;
        definedTotal = game.Defined.Total;
        hasPlatinum = game.Earned.Platinum > 0;
        platinumDefined = game.Defined.Platinum > 0;
        playtimeMinutes = game.PlaytimeMinutes;
    }

    public string NpCommId { get; }

    /// <summary>What the trophy set calls itself ("Wolverine Trophies"): the name until linked.</summary>
    public string TitleName { get; }

    public string? IconUrl { get; }

    /// <summary>The game's proper name once the set is linked to its disc; the set's title until then.</summary>
    [ObservableProperty]
    private string name;

    /// <summary>The disc serial (BLES00150); null = not linked yet.</summary>
    [ObservableProperty]
    private string? serial;

    public bool IsLinked => Serial is not null;

    [ObservableProperty]
    private int? playtimeMinutes;

    [ObservableProperty]
    private long lastPlayedUnix;

    [ObservableProperty]
    private int earnedTotal;

    [ObservableProperty]
    private int definedTotal;

    [ObservableProperty]
    private bool hasPlatinum;

    /// <summary>The set defines a platinum (most do; a DLC-only set may not): the cards' "Platinum" label.</summary>
    [ObservableProperty]
    private bool platinumDefined;

    [ObservableProperty]
    private int unreadUnlockCount;

    [ObservableProperty]
    private int unobtainableLockedCount;

    /// <summary>The set's folder is no longer in the RPCS3 profile. Nothing is deleted.</summary>
    [ObservableProperty]
    private bool isInactive;

    public bool HasUnreadUnlocks => UnreadUnlockCount > 0;
    public string UnreadUnlockText => $"{UnreadUnlockCount} new";

    public string AchievementText
    {
        get
        {
            var counts = DefinedTotal > 0
                ? $"🏆 {EarnedTotal} / {DefinedTotal}" + EffectivelyComplete.Suffix(
                    EarnedTotal, DefinedTotal, UnobtainableLockedCount)
                : $"🏆 {EarnedTotal}";
            if (HasPlatinum) counts += " 💎";
            // The quiet row (owner pick B, 21 September 2026): it says so and nothing more.
            return IsLinked ? counts : $"{counts}   links itself on next play";
        }
    }

    public bool IsCompleted => DefinedTotal > 0 && EarnedTotal == DefinedTotal;

    public bool HasNoAchievements => DefinedTotal == 0 && EarnedTotal == 0;

    public int CompletionSortBucket => IsCompleted ? 2 : DefinedTotal > 0 ? 0 : 1;

    public int CompletionRemaining => DefinedTotal > 0 ? Math.Max(0, DefinedTotal - EarnedTotal) : int.MaxValue;

    public double CompletionFraction => DefinedTotal > 0 ? (double)EarnedTotal / DefinedTotal : -1;

    public string ToolTipText
    {
        get
        {
            var text = LastPlayedUnix > 0
                ? $"Last activity {DateTimeOffset.FromUnixTimeSeconds(LastPlayedUnix).LocalDateTime:d MMM yyyy}"
                : Name;
            if (PlaytimeText.Line(PlaytimeMinutes) is { } played)
                text = LastPlayedUnix > 0 ? $"{played}\n{text}" : $"{text}\n{played}";
            if (!IsLinked)
                text += "\nRPCS3 does not record which game a trophy list belongs to. Play it once with the app open and it is named.";
            return IsInactive ? $"{text}\nNo longer in your RPCS3 trophy folder" : text;
        }
    }

    /// <summary>
    /// Takes a freshly stored row IN PLACE. Counts are assigned, never raised: the files on this
    /// PC are the truth, so a set that was reset really does go back down (see CacheDb.Rpcs3).
    /// </summary>
    public void Apply(Rpcs3Game game)
    {
        Name = game.DisplayName;
        Serial = game.Serial;
        EarnedTotal = game.Earned.Total;
        DefinedTotal = game.Defined.Total;
        HasPlatinum = game.Earned.Platinum > 0;
        PlatinumDefined = game.Defined.Platinum > 0;
        PlaytimeMinutes = game.PlaytimeMinutes;
        // The one forward-only value: a running game's in-session bump is not in the cache.
        AdvanceActivity(Activity(game));
    }

    /// <summary>Forward only: a running game moves its row up the list, nothing moves it back.</summary>
    public void AdvanceActivity(long unix)
    {
        if (unix > LastPlayedUnix) LastPlayedUnix = unix;
    }

    public void AddUnreadUnlock() => UnreadUnlockCount++;

    public void ClearUnreadUnlocks() => UnreadUnlockCount = 0;

    private static long Activity(Rpcs3Game game) => Math.Max(
        game.LastPlayed?.ToUnixTimeSeconds() ?? 0, game.LastUpdated?.ToUnixTimeSeconds() ?? 0);

    partial void OnEarnedTotalChanged(int value) => RaiseDerived();

    partial void OnDefinedTotalChanged(int value) => RaiseDerived();

    partial void OnHasPlatinumChanged(bool value) => RaiseDerived();

    partial void OnSerialChanged(string? value)
    {
        OnPropertyChanged(nameof(IsLinked));
        OnPropertyChanged(nameof(AchievementText));
        OnPropertyChanged(nameof(ToolTipText));
    }

    partial void OnNameChanged(string value) => OnPropertyChanged(nameof(ToolTipText));

    partial void OnLastPlayedUnixChanged(long value) => OnPropertyChanged(nameof(ToolTipText));

    partial void OnIsInactiveChanged(bool value) => OnPropertyChanged(nameof(ToolTipText));

    partial void OnPlaytimeMinutesChanged(int? value) => OnPropertyChanged(nameof(ToolTipText));

    partial void OnUnreadUnlockCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasUnreadUnlocks));
        OnPropertyChanged(nameof(UnreadUnlockText));
    }

    partial void OnUnobtainableLockedCountChanged(int value) => OnPropertyChanged(nameof(AchievementText));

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
