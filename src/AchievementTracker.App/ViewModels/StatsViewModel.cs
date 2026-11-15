using System.Collections.ObjectModel;
using AchievementTracker.Core.Models;
using AchievementTracker.Core.Services;
using AchievementTracker.Core.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AchievementTracker.App.ViewModels;

/// <summary>One row of the Stats tab totals table (a platform, or the Overall sum).</summary>
/// <remarks>
/// 0.54.28 (owner request of 31 August 2026, designed from five rounds of mocks on
/// 5 September): the percentage that used to sit in brackets after the unlocked counts is
/// its own Account completion column, a bar plus the figure to two decimals, and the hover
/// text belongs to that cell alone. <see cref="CompletionToolTip"/> is null when a
/// platform's totals are unknown, which leaves the cell without a hover rather than
/// explaining a blank.
/// </remarks>
public sealed record StatsRowViewModel(
    string Name,
    string GamesText,
    string UnlockedText,
    double CompletionPercent,
    string CompletionPercentText,
    string? CompletionToolTip,
    string CompletedText,
    bool IsOverall);

/// <summary>
/// One stacked bar of the unlocks-per-month chart: per-platform segment heights
/// (Steam sits at the bottom, then Xbox, then PlayStation, then RPCS3 on top since
/// 0.55.23) plus a breakdown tooltip.
/// </summary>
public sealed record MonthBarViewModel(
    string Label, int Count, double SteamHeight, double XboxHeight, double PsnHeight, string ToolTip,
    double Rpcs3Height = 0)
{
    public string CountText => Count > 0 ? Count.ToString("N0") : "";
}

/// <summary>One Accounts-block line: the platform logo and the summary text. The logo is
/// null for RPCS3 (0.55.23): no owner-provided asset exists yet, and another platform's
/// logo would mislabel the line (the 0.55.16 feed-row rule).</summary>
public sealed record AccountLineViewModel(string? LogoSource, string Text);

/// <summary>One unlock-calendar heatmap cell (0.50.3); wraps the Core cell for binding.</summary>
public sealed record CalendarCellViewModel(CalendarCell Cell)
{
    public int Level => Cell.Level;
    public string ToolTipText => Cell.Tooltip;
    public bool InRange => Cell.InRange;
}

/// <summary>
/// One stored session as the Recap tab holds it: the decorated facts the lists draw, and
/// the CARD, built only when something asks for it (review STM-08, 26 Sept 2026).
/// </summary>
/// <remarks>
/// A card reads the library row, the unlock span and the platinum, and every refresh used
/// to build one for EVERY stored session on the UI thread, several times a launch, while
/// retention has been unlimited since v16: a cost that grew with every evening played. The
/// lists need only the session's name, platform and times, so now only the card on screen
/// is built, once per entry.
/// </remarks>
public sealed class RecapEntry
{
    private readonly Func<SessionRecap, SessionCardData> _build;
    private SessionCardData? _card;

    public RecapEntry(SessionRecap recap, bool seen, Func<SessionRecap, SessionCardData> build)
    {
        ArgumentNullException.ThrowIfNull(recap);
        ArgumentNullException.ThrowIfNull(build);
        Recap = recap;
        Identity = RecapIdentity.For(recap);
        Seen = seen;
        _build = build;
    }

    /// <summary>An entry around a card that already exists.</summary>
    public RecapEntry(SessionCardData card, bool seen)
        : this((card ?? throw new ArgumentNullException(nameof(card))).Recap, seen, _ => card) => _card = card;

    public SessionRecap Recap { get; }

    public string Identity { get; }

    public bool Seen { get; set; }

    public SessionCardData Card => _card ??= _build(Recap);
}

/// <summary>
/// One entry in the Recap tab's history strip (owner request, 2 August 2026: "can we keep
/// like 3 as a backup?").
/// </summary>
public sealed partial class RecapHistoryItemViewModel : ObservableObject
{
    private readonly RecapEntry _entry;

    public RecapHistoryItemViewModel(RecapEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        _entry = entry;
        Unseen = !entry.Seen;
    }

    public SessionCardData Card => _entry.Card;

    public string Identity => _entry.Identity;

    public string Title => _entry.Recap.GameName;

    /// <summary>Platform and when — enough to tell two entries apart at a glance.</summary>
    public string Subtitle =>
        $"{_entry.Recap.Platform} · {SessionRecapWhen.Describe(_entry.Recap.EndedAt, DateTimeOffset.Now)}";

    /// <summary>Drives this entry's own unseen mark; the tab dot is the OR of them all.</summary>
    [ObservableProperty]
    private bool unseen;

    [ObservableProperty]
    private bool isSelected;
}

/// <summary>
/// One game in the Recap tab's game list (register item 22; owner rework 14 Aug 2026 —
/// his pick from rendered mocks: games left, platform filter on top; the whole tab since
/// 4 Sept 2026). Name over a platform-and-when line; IsSelected drives the accent bar;
/// Unseen the dot, on while any of the game's sessions has not been looked at.
/// </summary>
public sealed partial class RecapArchiveGameViewModel : ObservableObject
{
    public RecapArchiveGameViewModel(string gameId, string name, string platform,
        DateTimeOffset newestEndedAt)
    {
        GameId = gameId;
        Name = name;
        Platform = platform;
        NewestEndedAt = newestEndedAt;
    }

    public string GameId { get; }
    public string Name { get; }
    public string Platform { get; }
    public DateTimeOffset NewestEndedAt { get; }

    public string Subtitle =>
        $"{Platform} · {SessionRecapWhen.Describe(NewestEndedAt, DateTimeOffset.Now)}";

    [ObservableProperty]
    private bool isSelected;

    [ObservableProperty]
    private bool unseen;

    /// <summary>Whatever falls back to ToString (the 0.52.76 combo-face lesson) shows
    /// the name, never the record printout.</summary>
    public override string ToString() => Name;
}

/// <summary>
/// One calendar day of a game's sessions. Flat since the 14 Aug 2026 rework — the owner's
/// live pick of the two-pane mock supersedes the 13 Aug expand/collapse presentation: the
/// date is a plain muted heading and every session is already visible beneath it.
/// </summary>
public sealed record RecapArchiveDayViewModel(
    string DateLabel, IReadOnlyList<RecapArchiveSessionViewModel> Sessions);

/// <summary>One archived session; selecting it shows its card in the usual card area.</summary>
public sealed partial class RecapArchiveSessionViewModel : ObservableObject
{
    private readonly RecapEntry _entry;

    public RecapArchiveSessionViewModel(RecapEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        _entry = entry;
        Unseen = !entry.Seen;
    }

    /// <summary>Built on first read: only a session that is actually shown pays for its card.</summary>
    public SessionCardData Card => _entry.Card;

    public string Identity => _entry.Identity;

    public string TimeLabel =>
        $"{_entry.Recap.StartedAt.LocalDateTime:HH\\:mm}–{_entry.Recap.EndedAt.LocalDateTime:HH\\:mm}";

    public string Summary =>
        $"{_entry.Recap.UnlocksEarned} unlock{(_entry.Recap.UnlocksEarned == 1 ? "" : "s")}";

    [ObservableProperty]
    private bool unseen;

    [ObservableProperty]
    private bool isSelected;
}

/// <summary>One hunting-goal card (the v12 pair); wraps the evaluated Core card.</summary>
public sealed record GoalCardViewModel(GoalCard Card)
{
    public long GoalId => Card.Goal.Id;
    public string Title => Card.Goal.Title;
    public string ProgressLine => Card.ProgressLine;
    public string StatusLine => Card.StatusLine;
    public bool HasStatus => Card.StatusLine.Length > 0;
    public double Percent => Card.Fraction * 100;
    public bool IsComplete => Card.IsComplete;
    public string? LogoSource => Card.Goal.Platform switch
    {
        GoalPlatforms.Steam => "/Assets/platform-steam.png",
        GoalPlatforms.Xbox => "/Assets/platform-xbox.png",
        // No logo rather than PlayStation's (0.55.23): there is no RPCS3 asset yet.
        GoalPlatforms.Rpcs3 => null,
        _ => "/Assets/platform-psn.png",
    };
}

/// <summary>
/// Drives the Stats tab: cache-only aggregates recomputed each time the tab is
/// selected (a handful of SQL aggregate reads, run off the dispatcher). Account
/// display names come from the owning view models via <see cref="NamesProvider"/>.
/// </summary>
public sealed partial class StatsViewModel : ObservableObject
{
    // Raised from 110 when the chart moved to its own full-width row (owner
    // request, 25 July 2026: "large and easier to see").
    private const double MaxBarHeight = 150;

    private CacheDb? _cache;
    private AppSettings _settings = new();
    private bool _loading;

    /// <summary>Supplies (Steam persona, Xbox gamertag, PSN online id) at refresh time.</summary>
    public Func<(string Steam, string Xbox, string Psn)>? NamesProvider { get; set; }

    public ObservableCollection<StatsRowViewModel> TotalRows { get; } = [];
    public ObservableCollection<UnlockFeedItemViewModel> RarestUnlocks { get; } = [];
    public ObservableCollection<UnlockFeedItemViewModel> LatestUnlocks { get; } = [];
    public ObservableCollection<MonthBarViewModel> Months { get; } = [];
    public ObservableCollection<AccountLineViewModel> AccountSummaries { get; } = [];

    /// <summary>Owner-requested scope filter: every block narrows to the selection.</summary>
    public IReadOnlyList<string> PlatformFilters { get; } =
        ["All platforms", "Steam", "Xbox", "PlayStation", "RPCS3"];

    [ObservableProperty]
    private string selectedPlatformFilter = "All platforms";

    partial void OnSelectedPlatformFilterChanged(string value) => _ = RefreshAsync();

    [ObservableProperty]
    private bool hasData;

    // The unlock calendar (owner request, 31 July 2026, approved queue #3).
    public ObservableCollection<CalendarCellViewModel> CalendarCells { get; } = [];
    public ObservableCollection<UnlockFeedItemViewModel> SelectedDayUnlocks { get; } = [];

    [ObservableProperty]
    private string selectedDayTitle = "";

    [ObservableProperty]
    private bool showStreaks;

    [ObservableProperty]
    private string streakText = "";

    private List<DateOnly> _unlockDays = [];
    private (string? Steam, string? Xbox, string? Psn, string? Rpcs3) _calendarScope;
    private bool _configuringStreaks;

    // The away digest (0.50.7): the window is captured ONCE at startup and
    // frozen — see AwayDigest's remarks for why it must not advance mid-session.
    public ObservableCollection<UnlockFeedItemViewModel> AwayUnlocks { get; } = [];

    [ObservableProperty]
    private string awayTitle = "";

    private DateTimeOffset? _digestSince;
    private DateTimeOffset _digestUntil;
    private bool _digestWindowSet;

    // Hunting goals (the v12 pair, 0.50.13): evaluated on every Stats refresh,
    // globally scoped like the away digest — a goal list that vanished under a
    // platform filter would read as deleted goals.
    public ObservableCollection<GoalCardViewModel> ActiveGoals { get; } = [];
    public ObservableCollection<GoalCardViewModel> CompletedGoals { get; } = [];

    [ObservableProperty]
    private bool hasGoals;

    [ObservableProperty]
    private bool hasCompletedGoals;

    /// <summary>
    /// Confirms a goal delete; MainWindow wires the themed dialog (0.54.29, "Delete" rather
    /// than Yes), checks leave it null. Async because the overlay answers on a click.
    /// </summary>
    public Func<string, Task<bool>>? DeleteConfirmer { get; set; }

    /// <summary>The settings/cache pair the goal dialog needs; null until configured.</summary>
    public (AppSettings Settings, CacheDb Cache)? GoalDialogContext =>
        _cache is { } cache ? (_settings, cache) : null;

    [RelayCommand]
    private async Task DeleteGoalAsync(GoalCardViewModel? card)
    {
        if (card is null || _cache is null) return;
        if (DeleteConfirmer is { } confirm && !await confirm(card.Title)) return;
        var cache = _cache;
        await Task.Run(() => cache.DeleteGoal(card.GoalId));
        await RefreshAsync();
    }

    // The last-session recap card (0.50.8): last session only, by owner decision.
    public ObservableCollection<string> LastSessionLines { get; } = [];

    [ObservableProperty]
    private string lastSessionTitle = "";

    /// <summary>
    /// The full model behind the last session, kept for the EXPORTED card (0.51.11). The
    /// on-screen card deliberately still renders from the compact lines above — owner
    /// decision, 2 August 2026: the Stats column is too narrow for the 1200x675 template,
    /// so the big card exists only in the PNG and its preview.
    /// </summary>
    public SessionCardData? LastSessionCard { get; private set; }

    /// <summary>
    /// Raised when a finished session produces a card. The window uses it for the opt-in
    /// auto-open (0.51.15); it fires whether or not that setting is on, so the decision to
    /// act stays with the one place that knows the owner's preference.
    /// </summary>
    public event Action<SessionCardData>? LastSessionArrived;

    /// <summary>
    /// Raised when an archive refresh replaces the SHOWN card with a rebuilt one for the same
    /// session (a heal: the library's real name, art or counts arriving late). Code review M22:
    /// nothing told the window, so a card drawn before the heal stayed on screen, and Export
    /// and Copy wrote that stale bitmap, until another row was clicked.
    /// </summary>
    public event Action? ShownCardReplaced;

    public void SetLastSession(SessionCardData card)
    {
        ArgumentNullException.ThrowIfNull(card);
        LastSessionCard = card;
        LastSessionTitle = SessionRecapText.Title(card.Recap);
        LastSessionLines.Clear();
        foreach (var line in SessionRecapText.Lines(card.Recap))
            LastSessionLines.Add(line);
        HasUnseenRecap = true;
        LastSessionArrived?.Invoke(card);
    }

    /// <summary>
    /// The recent set (owner request, 2 August 2026: "keep like 3 as a backup"): newest
    /// session per game, retention-shaped. Since the 4 September 2026 rework it is no
    /// longer drawn — the Recap tab lists every stored session itself — but it still
    /// decides the TAB DOT: a dot for an ancient never-opened session would never go
    /// out, so only the recent set can arm it.
    /// </summary>
    public ObservableCollection<RecapHistoryItemViewModel> RecapHistory { get; } = [];

    /// <summary>Rebuilds the recent set; the dot follows.</summary>
    public void SetRecapHistory(IReadOnlyList<RecapEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        RecapHistory.Clear();
        foreach (var entry in entries)
            RecapHistory.Add(new RecapHistoryItemViewModel(entry));
        RefreshUnseenRecap();
    }

    /// <summary>The recent set from cards that already exist.</summary>
    public void SetRecapHistory(IReadOnlyList<(SessionCardData Card, bool Seen)> entries) =>
        SetRecapHistory([.. (entries ?? throw new ArgumentNullException(nameof(entries)))
            .Select(e => new RecapEntry(e.Card, e.Seen))]);

    /// <summary>The tab dot is on while ANY recent card has not been looked at.</summary>
    private void RefreshUnseenRecap() => HasUnseenRecap = RecapHistory.Any(e => e.Unseen);

    /// <summary>
    /// A recap card landed and the Recap tab has not been visited since (owner
    /// request, 1 Aug 2026): drives the quiet accent dot on the tab header
    /// — the platform-tab dot pattern, deliberately NOT the presence brush
    /// (PlayingGreen is pinned to exactly six presence fills) and still no toast.
    /// </summary>
    [ObservableProperty]
    private bool hasUnseenRecap;

    /// <summary>
    /// The Recap tab was opened: the SHOWN card is now seen.
    /// </summary>
    /// <remarks>
    /// Only the shown one, and this is the point of the feature. Clearing every dot on a
    /// tab visit would mark cards seen that were never displayed — which is exactly the
    /// "I forgot to open it and lost it" case the history exists for.
    /// </remarks>
    public void MarkRecapSeen()
    {
        if (LastSessionCard is { } shown) MarkSeen(RecapIdentity.For(shown.Recap));
        RefreshUnseenRecap();
    }

    /// <summary>
    /// One session becomes seen everywhere it is represented: the store, the recent set
    /// (the tab dot), its row in the session list, the entries behind the lists (so a
    /// rebuild keeps the state), and its game's own dot.
    /// </summary>
    private void MarkSeen(string identity)
    {
        var changed = false;
        if (RecapHistory.FirstOrDefault(e =>
                string.Equals(e.Identity, identity, StringComparison.Ordinal)) is { Unseen: true } recent)
        {
            recent.Unseen = false;
            changed = true;
        }
        foreach (var day in ArchiveDays)
            foreach (var session in day.Sessions)
                if (session.Unseen && string.Equals(session.Identity, identity, StringComparison.Ordinal))
                {
                    session.Unseen = false;
                    changed = true;
                }
        foreach (var entry in _archiveEntries)
        {
            if (!entry.Seen && string.Equals(entry.Identity, identity, StringComparison.Ordinal))
            {
                entry.Seen = true;
                changed = true;
            }
        }
        if (changed) _cache?.MarkRecapSeen(identity);
        RefreshGameDots();
    }

    // ── The session browser (register item 22, owner design 13 Aug 2026; two panes from
    //    14 Aug; three columns 4 Sept 2026, and the SAME DAY it became the whole Recap
    //    tab — his words: "have the new design be the main recap page? as it looks a bit
    //    crap as the old one now"). Games down the left, that game's sessions beside
    //    them, the picked session's card on the right. Selecting a session routes
    //    through LastSessionCard, so Export/Copy write what is on screen, always. ──

    /// <summary>The platform filter over the game list; "All" is the owner's chosen
    /// default (14 Aug 2026).</summary>
    public IReadOnlyList<string> ArchivePlatforms { get; } =
        ["All", "Steam", "Xbox", "PlayStation", "RPCS3"];

    [ObservableProperty]
    private string selectedArchivePlatform = "All";

    /// <summary>A filter change re-lists games; it never changes the card (nothing was
    /// clicked), so it never marks anything seen either.</summary>
    partial void OnSelectedArchivePlatformChanged(string value) =>
        RebuildArchiveGames(SelectedArchiveGame?.GameId);

    public ObservableCollection<RecapArchiveGameViewModel> ArchiveGames { get; } = [];

    [ObservableProperty]
    private RecapArchiveGameViewModel? selectedArchiveGame;

    public ObservableCollection<RecapArchiveDayViewModel> ArchiveDays { get; } = [];

    private List<RecapEntry> _archiveEntries = [];

    private string? ShownIdentity => LastSessionCard is { } shown ? RecapIdentity.For(shown.Recap) : null;

    /// <summary>
    /// Replaces the lists with EVERY stored session, decorated and card-built, newest
    /// first — MainViewModel calls this on every recap refresh (startup, each platform's
    /// heal, each finished session), so the lists are live rather than loaded on demand.
    /// </summary>
    /// <remarks>
    /// The shown card is re-resolved from the fresh entries by identity, which is the
    /// 0.52.4/0.52.12 heal: a card rebuilt with the library's current name and art
    /// replaces the stale object without changing which session is shown. A session that
    /// has just finished IS the shown card (SetLastSession put it there), so it arrives
    /// selected — the 4 September 2026 decision, replacing the strip's keep-what-was-selected
    /// rule: on a page that lists every session, the new row lighting up at the top is
    /// not a silent swap. Nothing shown yet (startup) selects the newest session.
    /// </remarks>
    public void SetArchive(IReadOnlyList<RecapEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        _archiveEntries = [.. entries.OrderByDescending(e => e.Recap.EndedAt)];
        var shownIdentity = ShownIdentity;
        var shown = _archiveEntries.FirstOrDefault(e =>
            shownIdentity is not null
            && string.Equals(e.Identity, shownIdentity, StringComparison.Ordinal));
        if (shown is null && shownIdentity is null) shown = _archiveEntries.FirstOrDefault();
        // The one card this refresh builds (STM-08).
        var before = LastSessionCard;
        if (shown is not null) LastSessionCard = shown.Card;
        if (before is not null && LastSessionCard is not null && !ReferenceEquals(before, LastSessionCard)
            && string.Equals(RecapIdentity.For(before.Recap), shownIdentity, StringComparison.Ordinal))
        {
            ShownCardReplaced?.Invoke();
        }
        // The lists follow the card: its game first, else whatever was chosen, else the newest.
        RebuildArchiveGames(
            shown is not null ? RecapIdentity.GameOf(shown.Recap) : SelectedArchiveGame?.GameId);
    }

    /// <summary>The archive from cards that already exist.</summary>
    public void SetArchive(IReadOnlyList<(SessionCardData Card, bool Seen)> entries) =>
        SetArchive([.. (entries ?? throw new ArgumentNullException(nameof(entries)))
            .Select(e => new RecapEntry(e.Card, e.Seen))]);

    private void RebuildArchiveGames(string? preferredGameId)
    {
        ArchiveGames.Clear();
        foreach (var game in _archiveEntries
            .Where(e => SelectedArchivePlatform == "All"
                || string.Equals(e.Recap.Platform, SelectedArchivePlatform, StringComparison.Ordinal))
            .GroupBy(e => RecapIdentity.GameOf(e.Recap), StringComparer.Ordinal)
            .Select(g => new RecapArchiveGameViewModel(
                g.Key,
                // The newest session carries the freshest decorated name.
                g.First().Recap.GameName,
                g.First().Recap.Platform,
                g.First().Recap.EndedAt))
            .OrderByDescending(g => g.NewestEndedAt))
        {
            ArchiveGames.Add(game);
        }
        RefreshGameDots();

        SelectedArchiveGame =
            ArchiveGames.FirstOrDefault(g => string.Equals(g.GameId, preferredGameId, StringComparison.Ordinal))
            ?? ArchiveGames.FirstOrDefault();
    }

    /// <summary>A game wears a dot while ANY of its sessions has not been looked at.</summary>
    private void RefreshGameDots()
    {
        var unseenGames = _archiveEntries
            .Where(e => !e.Seen)
            .Select(e => RecapIdentity.GameOf(e.Recap))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var game in ArchiveGames)
            game.Unseen = unseenGames.Contains(game.GameId);
    }

    partial void OnSelectedArchiveGameChanged(RecapArchiveGameViewModel? value)
    {
        foreach (var game in ArchiveGames)
            game.IsSelected = ReferenceEquals(game, value);
        RebuildArchiveDays();
    }

    private void RebuildArchiveDays()
    {
        ArchiveDays.Clear();
        if (SelectedArchiveGame is not { } game) return;
        var shownIdentity = ShownIdentity;
        var sessions = _archiveEntries
            .Where(e => string.Equals(
                RecapIdentity.GameOf(e.Recap), game.GameId, StringComparison.Ordinal))
            .ToList();
        foreach (var day in sessions.GroupBy(e => e.Recap.EndedAt.LocalDateTime.Date))
        {
            ArchiveDays.Add(new RecapArchiveDayViewModel(
                day.Key.ToString("ddd d MMM yyyy", System.Globalization.CultureInfo.CurrentCulture)
                    .ToUpperInvariant(),
                [.. day.Select(e =>
                    new RecapArchiveSessionViewModel(e)
                    {
                        IsSelected = string.Equals(e.Identity, shownIdentity, StringComparison.Ordinal),
                    })]));
        }
    }

    /// <summary>
    /// Clicking a game shows its newest session — on a page whose main content is the
    /// card, a game list that changed nothing on the right would read as broken. Returns
    /// true when the shown card changed (the caller's re-render cue).
    /// </summary>
    public bool SelectArchiveGame(RecapArchiveGameViewModel game)
    {
        ArgumentNullException.ThrowIfNull(game);
        SelectedArchiveGame = game;
        var newest = ArchiveDays.FirstOrDefault()?.Sessions.FirstOrDefault();
        return newest is not null && SelectArchiveSession(newest.Identity);
    }

    /// <summary>
    /// Shows a stored session's card. Returns true when the shown card actually changed —
    /// the caller's cue to re-render, the 0.52.56 latest-wins contract. Selecting also
    /// marks the session seen everywhere it is represented, so the dots stay honest.
    /// </summary>
    public bool SelectArchiveSession(string identity)
    {
        var target = ArchiveDays.SelectMany(d => d.Sessions)
            .FirstOrDefault(s => string.Equals(s.Identity, identity, StringComparison.Ordinal));
        if (target is null) return false;

        foreach (var day in ArchiveDays)
            foreach (var session in day.Sessions)
                session.IsSelected = ReferenceEquals(session, target);
        MarkSeen(identity);
        RefreshUnseenRecap();

        var changed = !string.Equals(ShownIdentity, identity, StringComparison.Ordinal);
        if (!changed) return false;
        LastSessionCard = target.Card;
        return true;
    }

    partial void OnShowStreaksChanged(bool value)
    {
        // Owner decision: streaks are opt-in, off by default, persisted — but a
        // configure loading the stored value must not re-save it.
        if (!_configuringStreaks)
        {
            _settings.StatsShowStreaks = value;
            SettingsStore.Save(_settings);
        }

        UpdateStreakText();
    }

    private void UpdateStreakText()
    {
        if (!ShowStreaks)
        {
            StreakText = "";
            return;
        }

        var (current, longest) = UnlockCalendar.Streaks(
            _unlockDays, DateOnly.FromDateTime(DateTime.Now));
        // Never punitive: a broken run is simply a smaller number, not a warning.
        StreakText = $"Current streak: {current} day{(current == 1 ? "" : "s")} · Longest: {longest}";
    }

    [RelayCommand]
    private async Task SelectDayAsync(CalendarCellViewModel? cell)
    {
        if (cell is null || !cell.InRange || _cache is null) return;
        var cache = _cache;
        var (steam, xbox, psn, rpcs3) = _calendarScope;
        var localStart = cell.Cell.Date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Local);
        var from = new DateTimeOffset(localStart).ToUnixTimeSeconds();
        var to = new DateTimeOffset(localStart.AddDays(1)).ToUnixTimeSeconds();
        var rows = await Task.Run(() => cache.GetUnlockHistoryRange(steam, xbox, psn, rpcs3, from, to));
        var day = cell.Cell.Date.ToString(
            "d MMM yyyy", System.Globalization.CultureInfo.InvariantCulture);
        SelectedDayTitle = rows.Count == 0 ? $"{day}: nothing unlocked" : day;
        SelectedDayUnlocks.Clear();
        foreach (var row in rows)
            SelectedDayUnlocks.Add(new UnlockFeedItemViewModel(row));
    }

    public void Configure(AppSettings settings, CacheDb cache)
    {
        // CR-17's second half (verify-settings-stats finding 1, 30 July 2026): re-pointing alone
        // is not enough when the Stats tab is the SELECTED tab during a Settings round trip —
        // nothing re-ran the queries, so the visible numbers stayed stale. The only production
        // triggers (the tab SelectionChanged lambda and the platform-filter setter) do not fire
        // across OpenSettings, and the first-run overlay keys on Steam's IsConfigured, so a
        // PlayStation disconnect never repainted. A RE-configure therefore repaints itself; the
        // startup call keeps its original do-nothing shape (the first tab visit refreshes).
        var reconfigured = _cache is not null;
        _settings = settings;
        _cache = cache;
        if (!_digestWindowSet)
        {
            _digestWindowSet = true;
            _digestSince = settings.LastSeenUnlockAt;
            _digestUntil = DateTimeOffset.Now;
        }

        // Guarded so loading the persisted value does not re-save it through the
        // OnShowStreaksChanged hook.
        _configuringStreaks = true;
        ShowStreaks = settings.StatsShowStreaks;
        _configuringStreaks = false;

        if (reconfigured) ReconfigureRefresh = RefreshAsync();
    }

    /// <summary>
    /// The repaint the latest re-configure fired; null until one runs. Fire-and-forget for the
    /// app, awaitable for the checks — polling a collection instead would race the refresh's own
    /// completion (the 0.46.10 lesson: a wall-clock race in the check itself).
    /// </summary>
    public Task? ReconfigureRefresh { get; private set; }

    /// <summary>
    /// One totals row. The hover names the platform and its word (achievements, or trophies
    /// on PlayStation); the Overall row names no platform and both words.
    /// </summary>
    private static StatsRowViewModel TotalsRow(
        string name, int games, int unlocked, int total, int completed, bool isOverall)
    {
        var noun = isOverall ? "achievements and trophies"
            : PlatformTerms.SaysTrophy(name) ? "trophies" : "achievements";
        return new StatsRowViewModel(
            name,
            games.ToString("N0"),
            StatsOverview.UnlockedText(unlocked, total),
            StatsOverview.CompletionPercent(unlocked, total),
            StatsOverview.CompletionPercentText(unlocked, total),
            StatsOverview.CompletionToolTip(unlocked, total, isOverall ? "" : name, noun),
            completed.ToString("N0"),
            isOverall);
    }

    /// <summary>
    /// Repaints the tab. Code review UIX-13 (easy item 48, 15 November 2026): a refresh asked for
    /// while one runs (a filter change, a deleted goal, a Settings save) used to be DROPPED, so
    /// the tab could show the old scope under the new filter. It is now remembered and runs
    /// once the current one ends, inside the same task, so an awaiting caller sees it done.
    /// </summary>
    public Task RefreshAsync()
    {
        if (_cache is null) return Task.CompletedTask;
        if (_loading)
        {
            _refreshAgain = true;
            return _refreshing ?? Task.CompletedTask;
        }
        _loading = true;
        return _refreshing = RunRefreshesAsync();
    }

    /// <summary>UIX-13: another refresh was asked for while one ran.</summary>
    private bool _refreshAgain;

    /// <summary>UIX-13: the running refresh, re-runs included.</summary>
    private Task? _refreshing;

    private async Task RunRefreshesAsync()
    {
        try
        {
            do
            {
                _refreshAgain = false;
                await RefreshOnceAsync();
            }
            while (_refreshAgain && _cache is not null);
        }
        finally
        {
            _loading = false;
            _refreshing = null;
        }
    }

    private async Task RefreshOnceAsync()
    {
        try
        {
            var cache = _cache!;
            // The scope filter simply blanks the excluded platforms' account ids —
            // every query already treats a null account as "no rows".
            var filter = SelectedPlatformFilter;
            var all = filter == "All platforms";
            var steam = all || filter == "Steam" ? _settings.SteamId64 : null;
            var xbox = all || filter == "Xbox" ? _settings.XboxXuid : null;
            var psn = all || filter == "PlayStation" ? _settings.PsnAccountId : null;
            // RPCS3 joined the feed, the calendar and the digest in 0.55.17 and the filter, the
            // totals and the chart in 0.55.23 (rung 7). Its profile stands in for an account id.
            var rpcs3 = all || filter == "RPCS3" ? Core.Rpcs3.Rpcs3Install.HistoryProfile(_settings) : null;
            var stats = await Task.Run(() => cache.GetPlatformStats(steam, xbox, psn, rpcs3));
            // "All platforms" takes each platform's own rarest few and merges by
            // rarity, so one platform's rarity scale cannot monopolise the list; a
            // single-platform view shows that platform's full top ten.
            var rarest = await Task.Run(() => all
                ? cache.GetRarestUnlocks(steam, null, null, StatsOverview.RarestPerPlatform)
                    .Concat(cache.GetRarestUnlocks(null, xbox, null, StatsOverview.RarestPerPlatform))
                    .Concat(cache.GetRarestUnlocks(null, null, psn, StatsOverview.RarestPerPlatform))
                    .OrderBy(e => e.RarityPercent ?? double.MaxValue)
                    .ToList()
                : (IReadOnlyList<UnlockHistoryEntry>)cache.GetRarestUnlocks(
                    steam, xbox, psn, StatsOverview.RarestCount));
            var monthly = await Task.Run(() => cache.GetMonthlyUnlockCounts(steam, xbox, psn, rpcs3));
            // Latest unlocks (owner request, 25 July 2026): the unlock-history feed
            // already merges the in-scope platforms newest-first, so the first page
            // IS the answer — single platform and "All platforms" alike.
            var latest = await Task.Run(() => cache.GetUnlockHistoryFeed(
                steam, xbox, psn, rpcs3, StatsOverview.LatestCount, 0));

            var included = new[]
            {
                (Row: stats[0], Active: steam is { Length: > 0 }),
                (Row: stats[1], Active: xbox is { Length: > 0 }),
                (Row: stats[2], Active: psn is { Length: > 0 }),
                (Row: stats[3], Active: rpcs3 is { Length: > 0 }),
            };
            TotalRows.Clear();
            var overallGames = 0;
            var overallUnlocked = 0;
            var overallTotal = 0;
            var overallCompleted = 0;
            foreach (var (row, active) in included)
            {
                if (!active) continue;
                overallGames += row.GamesWithAchievements;
                overallUnlocked += row.Unlocked;
                overallTotal += row.Total;
                overallCompleted += row.Completed100;
                TotalRows.Add(TotalsRow(
                    row.Platform, row.GamesWithAchievements, row.Unlocked, row.Total,
                    row.Completed100, isOverall: false));
            }
            if (all)
            {
                TotalRows.Add(TotalsRow(
                    "Overall", overallGames, overallUnlocked, overallTotal, overallCompleted,
                    isOverall: true));
            }

            RarestUnlocks.Clear();
            foreach (var entry in rarest)
                RarestUnlocks.Add(new UnlockFeedItemViewModel(entry));

            LatestUnlocks.Clear();
            foreach (var entry in latest)
                LatestUnlocks.Add(new UnlockFeedItemViewModel(entry));

            // The unlock calendar (0.50.3): a rolling year of local-time days.
            var cutoff = DateTimeOffset.Now.AddDays(-(UnlockCalendar.Weeks * 7 + 7))
                .ToUnixTimeSeconds();
            var dayCounts = await Task.Run(() => cache.GetUnlockDayCounts(steam, xbox, psn, rpcs3, cutoff));
            var cells = UnlockCalendar.Build(dayCounts, DateOnly.FromDateTime(DateTime.Now));
            _calendarScope = (steam, xbox, psn, rpcs3);
            _unlockDays = cells.Where(c => c.Total > 0).Select(c => c.Date).ToList();
            CalendarCells.Clear();
            foreach (var cell in cells)
                CalendarCells.Add(new CalendarCellViewModel(cell));
            SelectedDayTitle = "";
            SelectedDayUnlocks.Clear();
            UpdateStreakText();

            // The away digest: account scope is deliberately GLOBAL — a catch-up
            // for the closed period ignores the platform filter.
            if (_digestSince is { } digestSince)
            {
                var awayRows = await Task.Run(() => cache.GetUnlockHistoryRange(
                    _settings.SteamId64, _settings.XboxXuid, _settings.PsnAccountId,
                    Core.Rpcs3.Rpcs3Install.HistoryProfile(_settings),
                    digestSince.ToUnixTimeSeconds(), _digestUntil.ToUnixTimeSeconds()));
                AwayUnlocks.Clear();
                foreach (var row in awayRows)
                    AwayUnlocks.Add(new UnlockFeedItemViewModel(row));
                AwayTitle = AwayDigest.Title(digestSince, awayRows.Count);
            }

            // Hunting goals: evaluate every stored goal against the cache; the
            // evaluator stamps first-observed completions (stamp-once in SQL).
            var goalCards = await Task.Run(() => GoalEvaluator.Evaluate(
                cache, _settings.SteamId64, _settings.XboxXuid, _settings.PsnAccountId,
                new GoalMetricValues(
                    _settings.XboxGamerscore,
                    _settings.PsnPlatinumTrophies, _settings.PsnGoldTrophies,
                    _settings.PsnSilverTrophies, _settings.PsnBronzeTrophies),
                DateTimeOffset.Now,
                Core.Rpcs3.Rpcs3Install.HistoryProfile(_settings)));
            ActiveGoals.Clear();
            CompletedGoals.Clear();
            foreach (var card in goalCards)
                (card.IsComplete ? CompletedGoals : ActiveGoals).Add(new GoalCardViewModel(card));
            HasGoals = goalCards.Count > 0;
            HasCompletedGoals = CompletedGoals.Count > 0;

            Months.Clear();
            var filled = StatsOverview.FillMonths(
                monthly, DateTimeOffset.Now, StatsOverview.ChartMonths);
            var max = Math.Max(1, filled.Max(m => m.Count));
            foreach (var month in filled)
            {
                var height = month.Count == 0 ? 0 : Math.Max(3, MaxBarHeight * month.Count / max);
                Months.Add(new MonthBarViewModel(
                    month.Label,
                    month.Count,
                    height * month.Steam / Math.Max(1, month.Count),
                    height * month.Xbox / Math.Max(1, month.Count),
                    height * month.Psn / Math.Max(1, month.Count),
                    $"{month.Label}: Steam {month.Steam:N0} · Xbox {month.Xbox:N0} · " +
                    $"PlayStation {month.Psn:N0} · RPCS3 {month.Rpcs3:N0} (total {month.Count:N0})",
                    height * month.Rpcs3 / Math.Max(1, month.Count)));
            }

            AccountSummaries.Clear();
            var names = NamesProvider?.Invoke() ?? ("", "", "");
            if (steam is { Length: > 0 } && names.Steam is { Length: > 0 })
            {
                var s = stats[0];
                AccountSummaries.Add(new AccountLineViewModel("/Assets/platform-steam.png",
                    $"{names.Steam}: {s.Unlocked:N0} achievements across {s.GamesWithAchievements:N0} games"));
            }
            if (xbox is { Length: > 0 } && names.Xbox is { Length: > 0 })
            {
                var x = stats[1];
                AccountSummaries.Add(new AccountLineViewModel("/Assets/platform-xbox.png",
                    $"{names.Xbox}: {AccountGamerscore(x):N0} G · {x.Unlocked:N0} achievements"));
            }
            if (psn is { Length: > 0 } && names.Psn is { Length: > 0 })
            {
                var p = stats[2];
                // Account level + % through it sit on this line by owner choice
                // (25 July 2026); absent until the trophy summary first reports one.
                var level = _settings.PsnTrophyLevel is { } lvl
                    ? $" · Level {lvl:N0}" + (_settings.PsnTrophyLevelProgress is { } pct
                        ? $" ({pct}%)" : "")
                    : "";
                AccountSummaries.Add(new AccountLineViewModel("/Assets/platform-psn.png",
                    $"{names.Psn}, trophies: {_settings.PsnPlatinumTrophies ?? p.Platinum ?? 0:N0} Platinum · " +
                    $"{_settings.PsnGoldTrophies ?? p.Gold ?? 0:N0} Gold · " +
                    $"{_settings.PsnSilverTrophies ?? p.Silver ?? 0:N0} Silver · " +
                    $"{_settings.PsnBronzeTrophies ?? p.Bronze ?? 0:N0} Bronze{level}"));
            }
            if (rpcs3 is { Length: > 0 })
            {
                // RPCS3 (0.55.23) has no account name and no service summary: the line is the
                // cache's own tier sums, the files being the truth (the 0.55.13 rule).
                var r = stats[3];
                AccountSummaries.Add(new AccountLineViewModel(null,
                    $"RPCS3, trophies: {r.Platinum ?? 0:N0} Platinum · {r.Gold ?? 0:N0} Gold · " +
                    $"{r.Silver ?? 0:N0} Silver · {r.Bronze ?? 0:N0} Bronze"));
            }

            HasData = TotalRows.Count > 0;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current.WriteException("App", "Stats.Refresh", ex, severity: "Warning");
        }
    }

    /// <summary>
    /// The Accounts block prefers the ACCOUNT-LEVEL values the services report (the
    /// same numbers as the top-bar hover). The library-derived sums undercount
    /// whenever cached title history is incomplete — live-observed 23 July 2026:
    /// the Xbox library rows summed 342,495 G while the account reported 343,005 G.
    /// </summary>
    private long AccountGamerscore(PlatformStats xboxRow) =>
        _settings.XboxGamerscore ?? xboxRow.GamerscoreEarned ?? 0;
}
