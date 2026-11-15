using AchievementTracker.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AchievementTracker.App.ViewModels;

public partial class GameItemViewModel : ObservableObject
{
    public GameItemViewModel(OwnedGame game)
    {
        AppId = game.AppId;
        Name = game.Name;
        IconUrl = game.IconUrl;
        lastPlayedUnix = game.LastPlayedUnix;
        playtimeMinutes = game.PlaytimeMinutes;
    }

    public uint AppId { get; }
    public string Name { get; }
    public string? IconUrl { get; }

    /// <summary>Raw minutes behind <see cref="PlaytimeText"/>. The recap card needs the
    /// number rather than the sentence, and formats it its own way (0.51.11).
    /// Observable since 0.55.8 (owner-reported, 20 September 2026): the row used to keep
    /// the minutes of the library load that built it, so an app left open in the tray
    /// showed hours from before the day's play.</summary>
    [ObservableProperty]
    private int playtimeMinutes;

    public string PlaytimeText => PlaytimeMinutes switch
    {
        0 => "Never played",
        < 60 => $"{PlaytimeMinutes} min played",
        _ => $"{PlaytimeMinutes / 60.0:0.#} h played",
    };

    /// <summary>Unix time the game was last played (0 = unknown). Drives list order;
    /// observable so a running-game advance can re-sort the list in-session.</summary>
    [ObservableProperty]
    private long lastPlayedUnix;

    public string ToolTipText
    {
        get
        {
            var text = LastPlayedUnix > 0
                ? $"{PlaytimeText}\nLast played {DateTimeOffset.FromUnixTimeSeconds(LastPlayedUnix).LocalDateTime:d MMM yyyy}"
                : PlaytimeText;
            return IsInactive ? $"{text}\nNo longer in your Steam library" : text;
        }
    }

    // M-11: set when a complete owned-games response omitted this game. Display
    // metadata only — cached achievements stay browsable and nothing is deleted.
    [ObservableProperty]
    private bool isInactive;

    // A dated content batch the owner has not yet viewed (the durable answer to
    // "what if I miss the toast?"); drives the same row glow as unread unlocks
    // and clears when the game is opened.
    [ObservableProperty]
    private bool hasUnseenContentBatch;

    [ObservableProperty]
    private int? achievementUnlocked;

    [ObservableProperty]
    private int? achievementTotal;

    /// <summary>0.55.104 ("counts follow Steam"): the achievements Steam counts that are
    /// unlocked; null = no set data, the raw pair is shown.</summary>
    [ObservableProperty]
    private int? countedUnlocked;

    /// <summary>0.55.104: how many achievements Steam counts (archived and unowned-DLC ones
    /// left out); null = no set data.</summary>
    [ObservableProperty]
    private int? countedTotal;

    /// <summary>The unlocked figure the row shows and judges completion by.</summary>
    public int? ShownUnlocked => UsesCounted ? CountedUnlocked : AchievementUnlocked;

    /// <summary>The total the row shows and judges completion by.</summary>
    public int? ShownTotal => UsesCounted ? CountedTotal : AchievementTotal;

    private bool UsesCounted => CountedTotal is > 0 && CountedUnlocked is not null && AchievementUnlocked is not null;

    /// <summary>0.55.106 (owner pick A, 15 November 2026): Steam's verdict says the game's base
    /// set is complete; the row shows the green star, the Xbox Mythic mark, beside the tick.</summary>
    [ObservableProperty]
    private bool hasBaseSetComplete;

    /// <summary>Sets the counted pair (both null clears it) and the base-set mark from storage.
    /// The mark is required so no caller can refresh the pair and forget it.</summary>
    public void SetCounted(int? unlocked, int? total, bool baseSetComplete)
    {
        CountedUnlocked = unlocked;
        CountedTotal = total;
        HasBaseSetComplete = baseSetComplete || _baseSetEarnedThisRun;
    }

    /// <summary>An unlock here finished the base set: the star shows at once and stays for the
    /// run (Steam: a finished set stays finished), whatever the stored verdict says until the
    /// next page read stores Steam's own.</summary>
    public void MarkBaseSetEarned()
    {
        _baseSetEarnedThisRun = true;
        HasBaseSetComplete = true;
    }

    private bool _baseSetEarnedThisRun;

    [ObservableProperty]
    private int unreadUnlockCount;

    public bool HasUnreadUnlocks => UnreadUnlockCount > 0;
    public string UnreadUnlockText => $"{UnreadUnlockCount} new";

    /// <summary>Locked achievements currently flagged unobtainable (the v12 courtesy
    /// input). Display-only by owner decision: completion, sorting, and Stats
    /// never read it.</summary>
    [ObservableProperty]
    private int unobtainableLockedCount;

    /// <summary>Shown under the game name in the library list.</summary>
    public string AchievementText => AchievementTotal switch
    {
        null => "…",
        0 => "No achievements",
        // Local mode's schema-only state (0.54.16): the total is fact (public schema), the
        // player's count is genuinely unknown — no local Steam data for the game exists on
        // this PC, and unlocks may live on another device. "?" over a fabricated 0.
        _ when AchievementUnlocked is null =>
            $"🏆 ? / {AchievementTotal} · not tracked on this PC yet",
        _ => $"🏆 {ShownUnlocked ?? 0} / {ShownTotal}" + EffectivelyComplete.Suffix(
            ShownUnlocked ?? 0, ShownTotal ?? 0, UnobtainableLockedCount),
    };

    /// <summary>Every achievement unlocked — the game is 100% completed.</summary>
    /// <remarks>0.55.104: by Steam's rule (owner decision "Complete, like Steam"): every counted
    /// achievement, so archived and unowned-DLC achievements left locked do not stop it.</remarks>
    public bool IsCompleted => ShownTotal is > 0 && ShownUnlocked >= ShownTotal;

    /// <summary>The game has no achievement support at all (e.g. R.E.P.O).</summary>
    public bool HasNoAchievements => AchievementTotal == 0;

    /// <summary>Confirmed to have achievements (unknown-support games are excluded).</summary>
    public bool HasAchievements => AchievementTotal is > 0;

    // "Closest to 100%" sort keys (owner request, 22 July 2026). Same member names on
    // all three platforms' game rows so GameListSort can drive any of the lists.
    /// <summary>0 = in progress, 1 = counts not confirmed, 2 = completed (bottom block).
    /// A known total with an UNKNOWN unlocked count (local mode's schema-only state) is
    /// bucket 1: ranking it as 0% progress would be a claim, not a fact.</summary>
    public int CompletionSortBucket =>
        IsCompleted ? 2 : ShownTotal is > 0 && ShownUnlocked is not null ? 0 : 1;

    public int CompletionRemaining => ShownTotal is int total and > 0 && ShownUnlocked is not null
        ? Math.Max(0, total - ShownUnlocked.Value)
        : int.MaxValue;

    public double CompletionFraction => ShownTotal is int t and > 0 && ShownUnlocked is not null
        ? (double)ShownUnlocked.Value / t
        : -1;

    public void SetCounts(int unlocked, int total)
    {
        AchievementUnlocked = unlocked;
        AchievementTotal = total;
    }

    /// <summary>
    /// Local mode's schema-only state (0.54.16): the game's total is known from the public
    /// schema, but no local Steam data exists on this PC, so the unlocked count is honestly
    /// unknown rather than zero. Renders as "? / N · not tracked on this PC yet".
    /// </summary>
    public void SetTotalOnly(int total)
    {
        AchievementUnlocked = null;
        AchievementTotal = total;
    }

    /// <summary>Monotonic: a stale observation must never move a row backwards.</summary>
    public void AdvanceActivity(long unix)
    {
        if (unix > LastPlayedUnix) LastPlayedUnix = unix;
    }

    public void AddUnreadUnlock() => UnreadUnlockCount++;

    public void ClearUnreadUnlocks() => UnreadUnlockCount = 0;

    partial void OnLastPlayedUnixChanged(long value) => OnPropertyChanged(nameof(ToolTipText));

    partial void OnPlaytimeMinutesChanged(int value)
    {
        OnPropertyChanged(nameof(PlaytimeText));
        OnPropertyChanged(nameof(ToolTipText));
    }

    partial void OnIsInactiveChanged(bool value) => OnPropertyChanged(nameof(ToolTipText));

    partial void OnAchievementUnlockedChanged(int? value) => RaiseDerived();

    partial void OnAchievementTotalChanged(int? value) => RaiseDerived();

    partial void OnCountedUnlockedChanged(int? value) => RaiseDerived();

    partial void OnCountedTotalChanged(int? value) => RaiseDerived();

    partial void OnUnreadUnlockCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasUnreadUnlocks));
        OnPropertyChanged(nameof(UnreadUnlockText));
    }

    partial void OnUnobtainableLockedCountChanged(int value) =>
        OnPropertyChanged(nameof(AchievementText));

    private void RaiseDerived()
    {
        OnPropertyChanged(nameof(ShownUnlocked));
        OnPropertyChanged(nameof(ShownTotal));
        OnPropertyChanged(nameof(AchievementText));
        OnPropertyChanged(nameof(IsCompleted));
        OnPropertyChanged(nameof(HasNoAchievements));
        OnPropertyChanged(nameof(HasAchievements));
        RaiseCompletionSortChanged();
    }

    private void RaiseCompletionSortChanged()
    {
        OnPropertyChanged(nameof(CompletionSortBucket));
        OnPropertyChanged(nameof(CompletionRemaining));
        OnPropertyChanged(nameof(CompletionFraction));
    }
}
