using AchievementTracker.Core.Models;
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
        iconUrl = game.IconUrl;
        lastPlayedUnix = game.LastPlayed?.ToUnixTimeSeconds() ?? 0;
        achievementUnlocked = game.AchUnlocked;
        achievementTotal = game.AchTotal;
        scoreEarned = game.ScoreEarned;
        scoreTotal = game.ScoreTotal;
        playtimeMinutes = game.PlaytimeMinutes;
        definitionsComplete = game.DefsComplete;
    }

    /// <summary>
    /// Whether the definitions behind <see cref="AchievementTotal"/> were last read in FULL
    /// (<c>xbox_games_v2.defs_complete</c>). False makes the total a LOWER BOUND, which is why
    /// this row then declines to claim completion from it — see <see cref="XboxAchievementTotal"/>.
    /// Deliberately NOT monotonic: it must clear again on the next clean save, and it mirrors
    /// exactly what that same save writes to the column, so row and store cannot disagree.
    /// </summary>
    [ObservableProperty]
    private bool definitionsComplete = true;

    /// <summary>Minutes played per the stats service; null = never reported
    /// (Xbox 360-era titles) and the tooltip shows no playtime line.</summary>
    [ObservableProperty]
    private int? playtimeMinutes;

    public string TitleId { get; }
    public string Name { get; }
    /// <summary>Observable since 0.54.32: a row discovered artless gains its catalogue image in place.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ArtUrl), nameof(ArtFallbackUrl))]
    private string? iconUrl;

    /// <summary>
    /// What the row shows (0.55.100): the 360 catalogue cover when the stored icon is the old
    /// 360 dashboard tile, otherwise the stored icon itself. <see cref="IconUrl"/> stays the
    /// stored value, which the artwork backfill and the toasts read.
    /// </summary>
    public string? ArtUrl => Xbox360Art.CoverFor(TitleId, IconUrl) ?? IconUrl;

    /// <summary>The tile, shown if the cover does not load; null when no cover is in use.</summary>
    public string? ArtFallbackUrl => Xbox360Art.CoverFor(TitleId, IconUrl) is null ? null : IconUrl;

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

    /// <summary>Locked achievements currently flagged unobtainable (the v12 courtesy
    /// input). Display-only by owner decision: completion, sorting, and Stats
    /// never read it.</summary>
    [ObservableProperty]
    private int unobtainableLockedCount;

    public string AchievementText
    {
        get
        {
            var counts = "🏆 " + XboxAchievementTotal.CountText(
                AchievementUnlocked, AchievementTotal, DefinitionsComplete);
            // A lower-bound total (defs not read in full) cannot prove how many
            // achievements are locked, so the courtesy stays off with it.
            if (DefinitionsComplete)
            {
                counts += EffectivelyComplete.Suffix(
                    AchievementUnlocked, AchievementTotal, UnobtainableLockedCount);
            }
            return ScoreTotal > 0 ? $"{counts}   🅶 {ScoreEarned} / {ScoreTotal}" : counts;
        }
    }

    /// <summary>
    /// CR-12 §8.5c: BOTH clauses are gated on the definitions flag, for two different reasons.
    /// The first because a total that is only a lower bound cannot prove `unlocked == total`.
    /// The second because <c>XboxGamerscoreRepairPlanner.PlanRaise</c> sums Gamerscore over the
    /// snapshot's definitions alone, so a degraded list whose missing row is worth 0 G computes
    /// earned == total and the app manufactures a full-Gamerscore row from a response it admits
    /// it could not read in full — which this clause would then badge as complete.
    /// </summary>
    public bool IsCompleted =>
        XboxAchievementTotal.ProvesCompletion(AchievementUnlocked, AchievementTotal, DefinitionsComplete) ||
        (DefinitionsComplete && AchievementTotal == 0 && ScoreTotal > 0 && ScoreEarned == ScoreTotal);

    /// <summary>
    /// Xbox's server has marked this game's Mythic complete (0.55.29): the green star beside
    /// the tick (mock pick A). Read from <c>xbox_achievement_groups</c>, never inferred from
    /// the counts above, and deliberately NOT monotonic — the server owns the verdict.
    /// </summary>
    [ObservableProperty]
    private bool hasMythic;

    /// <summary>
    /// Titles reporting no achievements and no Gamerscore (apps, demos). Gated on the
    /// definitions flag so "we could not read the list" is never mistaken for "there is no
    /// list": this drives a 40% opacity trigger, the "only games with achievements" filter and
    /// last place in the default sort, so an ungated version would make a degraded title
    /// DISAPPEAR from the library rather than merely show an uncertain count.
    /// </summary>
    public bool HasNoAchievements =>
        DefinitionsComplete && AchievementTotal == 0 && ScoreTotal == 0 && AchievementUnlocked == 0;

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
            if (!DefinitionsComplete) text = $"{text}\n{XboxAchievementTotal.PartialTotalNote}";
            return IsInactive ? $"{text}\nNo longer in your Xbox title history" : text;
        }
    }

    // M-11: set when a complete title-history response omitted this title. Display
    // metadata only — cached achievements stay browsable and nothing is deleted.
    [ObservableProperty]
    private bool isInactive;

    // A dated content batch the owner has not yet viewed (mirrors
    // GameItemViewModel); drives the row glow and clears on open.
    [ObservableProperty]
    private bool hasUnseenContentBatch;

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

    partial void OnDefinitionsCompleteChanged(bool value)
    {
        RaiseDerived();
        OnPropertyChanged(nameof(ToolTipText));
    }

    partial void OnUnreadUnlockCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasUnreadUnlocks));
        OnPropertyChanged(nameof(UnreadUnlockText));
    }

    partial void OnUnobtainableLockedCountChanged(int value) =>
        OnPropertyChanged(nameof(AchievementText));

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
