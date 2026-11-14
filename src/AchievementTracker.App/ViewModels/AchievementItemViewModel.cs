using System.Globalization;
using AchievementTracker.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AchievementTracker.App.ViewModels;

public partial class AchievementItemViewModel : ObservableObject
{
    /// <summary>Steam constructor.</summary>
    public AchievementItemViewModel(AchievementDef def, PlayerAchievement? state, double? globalPercent)
        : this(
            def.ApiName,
            def.DisplayName.Length > 0 ? def.DisplayName : def.ApiName,
            def.Description,
            def.Hidden,
            def.IconUrl,
            def.IconGrayUrl,
            globalPercent,
            state?.Unlocked ?? false,
            state?.UnlockTime,
            state?.ProgressCurrent,
            state?.ProgressTarget,
            gamerscore: null,   // Steam has no Gamerscore concept
            isPinnable: true)
    {
    }

    /// <summary>Platform-neutral constructor (used directly by the Xbox view).</summary>
    public AchievementItemViewModel(
        string apiName, string displayName, string description, bool hidden,
        string iconUrl, string iconGrayUrl, double? globalPercent,
        bool unlocked, DateTimeOffset? unlockTime,
        double? progressCurrent, double? progressTarget,
        int? gamerscore, bool isPinnable)
    {
        ApiName = apiName;
        DisplayName = displayName;
        Description = description;
        Hidden = hidden;
        IconUrl = iconUrl;
        IconGrayUrl = iconGrayUrl;
        GlobalPercent = globalPercent;
        this.progressCurrent = progressCurrent;
        this.progressTarget = progressTarget;
        Gamerscore = gamerscore;
        IsPinnable = isPinnable;
        this.unlocked = unlocked;
        this.unlockTime = unlockTime;
    }

    public string ApiName { get; }

    /// <summary>Provider-specific state identity. Xbox uses SCID:ID; Steam uses ApiName.</summary>
    public string StateKey { get; init; } = "";

    /// <summary>
    /// DLC-separation group header and its sort position (0 = base game first).
    /// Defaults mean "ungrouped" — the flat list every platform renders when the
    /// title has no known content groups. Null-equivalent by design, following
    /// the <see cref="Gamerscore"/> precedent for platform-optional concepts;
    /// immutable for a row's lifetime, so the grouped view never live-reshapes.
    /// </summary>
    public string ContentGroupName { get; init; } = "";
    public int ContentGroupRank { get; init; }

    /// <summary>
    /// 0.55.104 ("counts follow Steam", Steam only; true everywhere else): whether this row
    /// counts toward the game's completion by Steam's rule. False for an archived achievement
    /// and for one in a set the player cannot earn (DLC they do not own).
    /// </summary>
    public bool CountsTowardCompletion { get; init; } = true;

    /// <summary>0.55.104: Steam has archived this achievement (owner decision: an earned one is
    /// listed under "Archived", a never-earned one is not shown).</summary>
    public bool IsArchived { get; init; }

    /// <summary>An archived achievement the player never earned: Steam hides it, so does the list.</summary>
    public bool IsHiddenArchived => IsArchived && !Unlocked;

    /// <summary>0.55.104: the row is in a Steam set the player cannot earn (unowned DLC); dimmed.</summary>
    public bool IsInUnownedSet { get; init; }

    /// <summary>
    /// The row's place in its game's OWN list (0.55.14, RPCS3 only; 0 everywhere else, where
    /// it is never a sort key). PS3 trophies have no rarity and no progress, so nothing else
    /// separates two locked rows, and the owner's pick (21 September 2026) was the game's order.
    /// </summary>
    public int DefinitionOrder { get; init; }
    public string DisplayName { get; }
    public string Description { get; }
    public bool Hidden { get; }
    public string IconUrl { get; private set; }
    public string IconGrayUrl { get; private set; }

    /// <summary>
    /// Adopt-late for ART — the fourth member of the family (baseline `0.51.5`, name
    /// `0.52.4`, group label `0.52.12`): a brand-new Steam title's schema ships without
    /// icon fields for ~1.5 h (the Division four-clocks fact, re-hit on ReStory
    /// 9 Aug 2026), so rows built in that window render blank squares and nothing ever
    /// re-attempted them — only a manual Refresh or a restart healed the pane. A later
    /// snapshot's non-empty URL fills the gap IN PLACE; the icon bindings repaint via
    /// the notifications below.
    /// <para>
    /// Fill-gap only, both fields independently: a non-empty URL is NEVER overwritten
    /// (the `0.51.5` rule — this can only ever fill a gap) and an empty incoming value
    /// is never written over anything ("writing empties would look like data", the
    /// FillMissingAchievementNames rule). Returns whether anything changed.
    /// </para>
    /// </summary>
    public bool AdoptArt(string? iconUrl, string? iconGrayUrl)
    {
        var adoptColour = IconUrl.Length == 0 && iconUrl is { Length: > 0 };
        var adoptGray = IconGrayUrl.Length == 0 && iconGrayUrl is { Length: > 0 };
        if (!adoptColour && !adoptGray) return false;
        if (adoptColour) IconUrl = iconUrl!;
        if (adoptGray) IconGrayUrl = iconGrayUrl!;
        // Every icon-derived binding, or the UI keeps the blank it already painted:
        // DisplayIcon picks the tile, DisplayIconFallback the 0.52.6 stand-in,
        // HasDistinctLockedIcon/IsIconMuted the grey-art presentation.
        OnPropertyChanged(nameof(IconUrl));
        OnPropertyChanged(nameof(IconGrayUrl));
        OnPropertyChanged(nameof(DisplayIcon));
        OnPropertyChanged(nameof(DisplayIconFallback));
        OnPropertyChanged(nameof(HasDistinctLockedIcon));
        OnPropertyChanged(nameof(IsIconMuted));
        return true;
    }
    public double? GlobalPercent { get; }
    [ObservableProperty]
    private double? progressCurrent;

    [ObservableProperty]
    private double? progressTarget;

    /// <summary>
    /// Session baseline for the "new progress" highlight (owner request, 26 July 2026):
    /// the portion of the bar above this value renders in the brighter shade and adds
    /// the "(+N)" suffix. Null = no baseline known — no highlight ever. Stamped from
    /// <see cref="AchievementTracker.Core.Services.ProgressBaselines"/> at row build and
    /// re-stamped only by the owner's manual Sync / Refresh gestures.
    /// </summary>
    [ObservableProperty]
    private double? progressBaseline;

    /// <summary>
    /// Xbox Gamerscore reward, or null on platforms that have no such concept
    /// (Steam achievements, PlayStation trophies).
    /// </summary>
    /// <remarks>
    /// Nullable rather than using 0 as the "not applicable" sentinel: a real Xbox
    /// achievement may award 0 G, and the old sentinel made that indistinguishable
    /// from a Steam row, so genuine 0 G achievements silently showed nothing.
    /// </remarks>
    public int? Gamerscore { get; }

    // Xbox rows always show the badge, including 0 G, so the column stays
    // consistent down the list. Non-Xbox rows show nothing at all.
    public string GamerscoreText => Gamerscore is { } score ? $"🅶 {score}" : "";

    /// <summary>PSN trophy tier ("bronze"…"platinum"); empty for other platforms.</summary>
    public string TrophyTier { get; init; } = "";

    public string TrophyTierText => TrophyTier.ToLowerInvariant() switch
    {
        "platinum" => "💎 Platinum",
        "gold" => "🥇 Gold",
        "silver" => "🥈 Silver",
        "bronze" => "🥉 Bronze",
        _ => "",
    };

    /// <summary>Whether this platform supports persistent pinning for the row.</summary>
    public bool IsPinnable { get; }

    /// <summary>Game this achievement belongs to (used for guide searches).</summary>
    public string GameName { get; init; } = "";

    [ObservableProperty]
    private bool unlocked;

    [ObservableProperty]
    private DateTimeOffset? unlockTime;

    /// <summary>User clicked a hidden achievement to see what it is (session-only).</summary>
    [ObservableProperty]
    private bool isRevealed;

    /// <summary>
    /// Real description fetched from the community feed when the schema omits it
    /// (session-only). Masked display and search never read it before reveal.
    /// </summary>
    [ObservableProperty]
    private string? revealedDescription;

    /// <summary>A hidden-details lookup for this row is in flight.</summary>
    [ObservableProperty]
    private bool isRevealPending;

    /// <summary>
    /// Asynchronous source for a hidden achievement's real description when the
    /// schema omits it (wired for Steam rows only). Invoked on explicit click; the
    /// resolver sets <see cref="RevealedDescription"/> where the feed has text and
    /// always clears <see cref="IsRevealPending"/>.
    /// </summary>
    public Func<AchievementItemViewModel, Task>? HiddenDetailsResolver { get; init; }

    /// <summary>Unlock detected in Steam's local files, not yet confirmed by the Web API.</summary>
    [ObservableProperty]
    private bool isProvisional;

    /// <summary>User pinned this achievement to the top of the list (persisted).</summary>
    [ObservableProperty]
    private bool isPinned;

    public string PinText => IsPinned ? "📌 Unpin" : "📌 Pin";

    // Owner-authored flags (the v12 pair; vocabulary reopened 31 August 2026):
    // row badges, the right-click menu checkmarks, and since 0.54.17 the
    // per-game tag filter reads them too — no sort effect, and the
    // effectively-complete courtesy lives on the game row, not here.
    [ObservableProperty]
    private bool isFlaggedUnobtainable;

    [ObservableProperty]
    private bool isFlaggedCoop;

    [ObservableProperty]
    private bool isFlaggedGlitched;

    [ObservableProperty]
    private bool isFlaggedCampaign;

    [ObservableProperty]
    private bool isFlaggedMultiplayer;

    [ObservableProperty]
    private bool isFlaggedMissable;

    /// <summary>The flag property names each pane registers for live filtering,
    /// so tagging a row under an active tag filter re-evaluates it in place.</summary>
    public static readonly IReadOnlyList<string> FlagPropertyNames =
    [
        nameof(IsFlaggedUnobtainable), nameof(IsFlaggedCoop), nameof(IsFlaggedGlitched),
        nameof(IsFlaggedCampaign), nameof(IsFlaggedMultiplayer), nameof(IsFlaggedMissable),
    ];

    /// <summary>True when the row carries no flag at all (the filter's Untagged chip).</summary>
    public bool HasAnyFlag =>
        IsFlaggedUnobtainable || IsFlaggedCoop || IsFlaggedGlitched ||
        IsFlaggedCampaign || IsFlaggedMultiplayer || IsFlaggedMissable;

    /// <summary>Stamps the flag badges from a stored flag set at row build.</summary>
    public void ApplyFlags(IReadOnlySet<string>? flags)
    {
        IsFlaggedUnobtainable = flags?.Contains(AchievementFlags.Unobtainable) == true;
        IsFlaggedCoop = flags?.Contains(AchievementFlags.Coop) == true;
        IsFlaggedGlitched = flags?.Contains(AchievementFlags.Glitched) == true;
        IsFlaggedCampaign = flags?.Contains(AchievementFlags.Campaign) == true;
        IsFlaggedMultiplayer = flags?.Contains(AchievementFlags.Multiplayer) == true;
        IsFlaggedMissable = flags?.Contains(AchievementFlags.Missable) == true;
    }

    public bool HasFlag(string flag) => flag switch
    {
        AchievementFlags.Unobtainable => IsFlaggedUnobtainable,
        AchievementFlags.Coop => IsFlaggedCoop,
        AchievementFlags.Glitched => IsFlaggedGlitched,
        AchievementFlags.Campaign => IsFlaggedCampaign,
        AchievementFlags.Multiplayer => IsFlaggedMultiplayer,
        AchievementFlags.Missable => IsFlaggedMissable,
        _ => false,
    };

    public void SetFlagState(string flag, bool value)
    {
        switch (flag)
        {
            case AchievementFlags.Unobtainable: IsFlaggedUnobtainable = value; break;
            case AchievementFlags.Coop: IsFlaggedCoop = value; break;
            case AchievementFlags.Glitched: IsFlaggedGlitched = value; break;
            case AchievementFlags.Campaign: IsFlaggedCampaign = value; break;
            case AchievementFlags.Multiplayer: IsFlaggedMultiplayer = value; break;
            case AchievementFlags.Missable: IsFlaggedMissable = value; break;
        }
    }

    /// <summary>
    /// 0..1 completion fraction, or -1 when the game exposes no tracking.
    /// Target must exceed 1 (owner request, 31 July 2026): a one-step "0 / 1"
    /// counter says nothing "Locked" doesn't — the same threshold the Xbox
    /// requirement rule applies at parse time, enforced here for every
    /// platform so already-cached one-step rows stop rendering bars too.
    /// </summary>
    public double ProgressFraction =>
        ProgressTarget is > 1 && ProgressCurrent is not null
            ? IsLowerBetter
                ? (ProgressCurrent.Value <= ProgressTarget.Value ? 1 : 0)
                : Math.Min(1, ProgressCurrent.Value / ProgressTarget.Value)
            : -1;

    /// <summary>
    /// How to read the pair (0.54.50, Xbox only so far): null = higher is better;
    /// "minimum" = lower is better, a par time against the par, so the bar stays empty
    /// until the value is under the target; "count" = requirements met of requirements
    /// in all, the way the game itself counts a many-part achievement.
    /// </summary>
    [ObservableProperty]
    private string? progressKind;

    partial void OnProgressKindChanged(string? value) => RaiseProgressChanged();

    public bool IsLowerBetter => string.Equals(ProgressKind, "minimum", StringComparison.Ordinal);

    /// <summary>
    /// A lower-is-better value is shown as a clock ONLY when its target is a whole number of
    /// seconds of at least a minute (60,000 ms and up): every such rule seen so far is a par
    /// time in milliseconds, while a "fewer than N" rule with a small target stays a number.
    /// The owner's caution (8 September 2026): never assume every achievement acts the same.
    /// </summary>
    public bool ShowsAsTime => IsLowerBetter && ProgressTarget is { } t && t >= 60_000 && t % 1000 == 0;

    private string FormatProgressValue(double value) =>
        ShowsAsTime ? FormatClock(value) : value.ToString("#,0.#", CultureInfo.InvariantCulture);

    private static string FormatClock(double milliseconds)
    {
        var span = TimeSpan.FromMilliseconds(Math.Max(0, milliseconds));
        return span.TotalHours >= 1
            ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}"
            : $"{span.Minutes:00}:{span.Seconds:00}";
    }

    /// <summary>
    /// List ordering group: pinned → locked-with-progress → locked-untracked → unlocked.
    /// </summary>
    public int SortBucket => IsPinned ? 0 : !Unlocked ? (ProgressFraction >= 0 ? 1 : 2) : 3;

    /// <summary>Descending rank within the bucket (closest progress / newest unlock first).</summary>
    public double SortRank => SortBucket switch
    {
        0 or 1 => ProgressFraction,
        2 => GlobalPercent ?? -1,
        _ => UnlockTime?.ToUnixTimeSeconds() ?? 0,
    };

    /// <summary>
    /// "All" filter ordering group (owner request, 4 September 2026, corrected the
    /// same day): pinned rows first, then locked rows, then unlocks at the bottom.
    /// </summary>
    public int AllSortBucket => IsPinned ? 0 : !Unlocked ? 1 : 2;

    /// <summary>
    /// Descending rank under "All": the share of players who have the achievement,
    /// commonest first; a row with no figure sinks to the bottom of its group.
    /// </summary>
    public double AllSortRank => GlobalPercent ?? -1;

    /// <summary>Hidden, still locked, and not yet revealed by the user.</summary>
    public bool IsMasked => Hidden && !Unlocked && !IsRevealed;

    /// <summary>
    /// Owner preference (Settings, per platform): show hidden rows' real names while
    /// the description stays click-to-reveal (session-applied, settable live).
    /// </summary>
    [ObservableProperty]
    private bool showHiddenName;

    /// <summary>The name is masked; also gates the guide link, which searches by real name.</summary>
    public bool IsNameMasked => IsMasked && !ShowHiddenName;

    public string DisplayNameText => IsNameMasked ? "Hidden achievement" : DisplayName;

    public string DescriptionText
    {
        get
        {
            if (IsMasked) return "Click to reveal what this achievement is.";
            // A revealed real description outranks the row's own text: Xbox secret rows
            // carry the vague pre-unlock teaser as Description, and the reveal shows the
            // genuine text instead (Steam schema-blank rows have an empty Description).
            if (RevealedDescription is { Length: > 0 } revealed) return revealed;
            if (Description.Length > 0) return Description;
            if (!Hidden) return "";
            if (IsRevealPending) return "Looking up the hidden description…";
            if (HiddenDetailsResolver is not null && Unlocked)
                return "Click to look up the hidden description.";
            return "The description stays hidden until you unlock it. Try Find guide.";
        }
    }

    public string GlobalPercentText =>
        GlobalPercent is { } p ? $"{p:0.#}% of players" : "";

    /// <summary>Under 10% of players — worth calling out as rare.</summary>
    public bool IsRare => GlobalPercent is < 10;

    public bool HasProgress => !Unlocked && ProgressTarget is > 1 && ProgressCurrent is not null;

    public double ProgressPercent => HasProgress
        ? IsLowerBetter
            ? (ProgressCurrent!.Value <= ProgressTarget!.Value ? 100 : 0)
            : Math.Min(100, ProgressCurrent!.Value / ProgressTarget!.Value * 100)
        : 0;

    /// <summary>Progress gained past the session baseline (owner request, 26 July 2026); a lower-is-better value gains by falling.</summary>
    public bool HasNewProgress => HasProgress
        && ProgressBaseline is { } baseline
        && (IsLowerBetter ? ProgressCurrent!.Value < baseline : ProgressCurrent!.Value > baseline);

    /// <summary>
    /// The normal-shade portion of the bar: up to the baseline while new progress
    /// exists, otherwise the whole fill (keeping the bright underlay fully covered).
    /// </summary>
    public double BaselineProgressPercent => !HasProgress
        ? 0
        : HasNewProgress && !IsLowerBetter
            ? Math.Min(100, ProgressBaseline!.Value / ProgressTarget!.Value * 100)
            : ProgressPercent;

    public string ProgressText => !HasProgress
        ? ""
        : HasNewProgress
            ? IsLowerBetter
                ? $"{FormatProgressValue(ProgressCurrent!.Value)} / {FormatProgressValue(ProgressTarget!.Value)} (was {FormatProgressValue(ProgressBaseline!.Value)})"
                : $"{ProgressCurrent:#,0.#} / {ProgressTarget:#,0.#} (+{ProgressCurrent!.Value - ProgressBaseline!.Value:#,0.#})"
            : $"{FormatProgressValue(ProgressCurrent!.Value)} / {FormatProgressValue(ProgressTarget!.Value)}";

    public string? DisplayIcon
    {
        get
        {
            var url = Unlocked ? IconUrl : (IconGrayUrl.Length > 0 ? IconGrayUrl : IconUrl);
            return url.Length > 0 ? url : null;
        }
    }

    /// <summary>
    /// The colour icon as a LOAD-FAILURE stand-in for a locked row's grey art (0.52.6):
    /// Steam's schema hands out grey URLs that 404 until Valve generates the variants for
    /// a brand-new title, and the empty-URL fallback above cannot see a failed load.
    /// Null whenever <see cref="DisplayIcon"/> is already the colour icon.
    /// </summary>
    public string? DisplayIconFallback =>
        !Unlocked && HasDistinctLockedIcon && IconUrl.Length > 0 ? IconUrl : null;

    /// <summary>The platform ships dedicated locked-state art (Steam's grey icons).</summary>
    public bool HasDistinctLockedIcon =>
        IconGrayUrl.Length > 0 && !string.Equals(IconUrl, IconGrayUrl, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Locked rows on platforms that supply one image for both states (Xbox,
    /// PlayStation) grey out locally so they never read as unlocked at a glance.
    /// </summary>
    public bool IsIconMuted => !Unlocked && !HasDistinctLockedIcon;

    public string UnlockText => Unlocked
        ? IsProvisional
            ? "Unlocked, syncing to Steam…"
            : UnlockTime is { } t ? $"Unlocked {t.LocalDateTime:d MMM yyyy HH:mm}" : "Unlocked"
        : "Locked";

    [RelayCommand]
    private void Reveal()
    {
        if (IsMasked) IsRevealed = true;

        // Hidden rows the schema left blank (just revealed, or already unlocked):
        // ask the resolver for the real text. At most one lookup is in flight per
        // row, and a fetched description is never requested again.
        if (HiddenDetailsResolver is null || !Hidden || Description.Length > 0) return;
        if (IsMasked || IsRevealPending || RevealedDescription is { Length: > 0 }) return;
        IsRevealPending = true;
        _ = HiddenDetailsResolver(this);
    }

    partial void OnUnlockedChanged(bool value)
    {
        OnPropertyChanged(nameof(DisplayIcon));
        OnPropertyChanged(nameof(IsIconMuted));
        OnPropertyChanged(nameof(UnlockText));
        OnPropertyChanged(nameof(HasProgress));
        RaiseSortChanged();
        RaiseMaskChanged();
    }

    partial void OnIsPinnedChanged(bool value)
    {
        OnPropertyChanged(nameof(PinText));
        RaiseSortChanged();
    }

    private void RaiseSortChanged()
    {
        OnPropertyChanged(nameof(SortBucket));
        OnPropertyChanged(nameof(SortRank));
        OnPropertyChanged(nameof(AllSortBucket));
        OnPropertyChanged(nameof(AllSortRank));
    }

    partial void OnUnlockTimeChanged(DateTimeOffset? value) =>
        OnPropertyChanged(nameof(UnlockText));

    partial void OnProgressCurrentChanged(double? value) => RaiseProgressChanged();

    partial void OnProgressTargetChanged(double? value) => RaiseProgressChanged();

    partial void OnProgressBaselineChanged(double? value) => RaiseProgressChanged();

    partial void OnIsProvisionalChanged(bool value) =>
        OnPropertyChanged(nameof(UnlockText));

    partial void OnIsRevealedChanged(bool value) => RaiseMaskChanged();

    partial void OnRevealedDescriptionChanged(string? value) =>
        OnPropertyChanged(nameof(DescriptionText));

    partial void OnIsRevealPendingChanged(bool value) =>
        OnPropertyChanged(nameof(DescriptionText));

    private void RaiseProgressChanged()
    {
        OnPropertyChanged(nameof(ProgressFraction));
        OnPropertyChanged(nameof(HasProgress));
        OnPropertyChanged(nameof(ProgressPercent));
        OnPropertyChanged(nameof(HasNewProgress));
        OnPropertyChanged(nameof(BaselineProgressPercent));
        OnPropertyChanged(nameof(ProgressText));
        RaiseSortChanged();
    }

    partial void OnShowHiddenNameChanged(bool value)
    {
        OnPropertyChanged(nameof(IsNameMasked));
        OnPropertyChanged(nameof(DisplayNameText));
    }

    private void RaiseMaskChanged()
    {
        OnPropertyChanged(nameof(IsMasked));
        OnPropertyChanged(nameof(IsNameMasked));
        OnPropertyChanged(nameof(DisplayNameText));
        OnPropertyChanged(nameof(DescriptionText));
    }
}
