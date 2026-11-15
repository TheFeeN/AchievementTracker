using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Windows;
using System.Windows.Data;
using AchievementTracker.Core.Models;
using AchievementTracker.Core.Services;
using AchievementTracker.Core.Steam;
using AchievementTracker.Core.Storage;
using AchievementTracker.Core.Xbox;
using AchievementTracker.Core.XboxLive;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AchievementTracker.App.ViewModels;

/// <summary>
/// Drives the Xbox tab: OpenXBL-backed library, per-title achievements,
/// presence-driven "now playing", and unlock toasts. Independent of the Steam
/// view model apart from sharing the cache and the achievement row VM.
/// </summary>
public partial class XboxViewModel : ObservableObject, IAsyncDisposable, IContentGroupSummarySource
{
    private AppSettings _settings = new();
    private CacheDb? _cache;
    private OpenXblClient? _client;
    private XboxWatcher? _watcher;
    private XboxWatcherOptions _watcherOptions = XboxWatcherOptions.Default;
    private XboxLiveAuth? _rtaAuth;
    // The "Mythic" group source (0.55.28): alive exactly as long as _rtaAuth, because it is
    // authorised by the same chain. Null = no real-time sign-in = no group data, by design.
    private IXboxGroupSource? _groupSource;
    // Titles whose group fetch already failed this process: the failure is logged once, and
    // a broken endpoint cannot write a warning per pane open.
    private readonly HashSet<string> _groupFetchFailed = new(StringComparer.OrdinalIgnoreCase);

    // Review M14 (26 Sept 2026): the newest-issued group fetch per title owns the answer.
    private readonly XboxGroupFetchGate _groupFetchGate = new();

    /// <summary>
    /// How long an unlock that should complete the Mythic waits before asking the server once
    /// more, when the first answer still says "not complete" (review M14). A seam for checks.
    /// </summary>
    internal TimeSpan GroupRefetchDelay { get; set; } = TimeSpan.FromSeconds(30);

    // XBX-02: when each title whose group fetch failed may be asked again (session only).
    private readonly Dictionary<string, DateTimeOffset> _groupFetchRetryAt = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The group fetch's clock (a seam for the checks).</summary>
    internal Func<DateTimeOffset> GroupFetchNow { get; set; } = static () => DateTimeOffset.UtcNow;
    private RtaConnection? _rtaConnection;
    private XboxRtaWatcher? _rtaWatcher;
    private RtaConnection? _presenceRtaConnection;
    private XboxPresenceRta? _presenceRta;
    private XboxTitlePresenceRta? _titlePresence;
    private readonly LatestOperationCoordinator _foregroundLoad = new();
    private readonly ProgressBaselines _progressBaselines = new();

    private string? _activeTitleId;
    // Kept alongside the id so an RTA coverage change can repaint the status line without waiting
    // for the next presence tick to hand them over again.
    private string? _activeTitleName;
    // The device presence reports for the active title ("Xbox360", "Scarlett", ...). Kept for
    // ReconcileUnmatchedSession, which refuses to re-key anything that is not a 360 title.
    private string? _activeTitleDeviceType;
    private int _activeTitleCount = 1;
    private readonly HashSet<string> _activeTitleIds = new(StringComparer.OrdinalIgnoreCase);
    // Which of several simultaneously active titles is THE game (0.54.35): the newest confirmed
    // arrival, never simply the first the service lists. See XboxPrimaryTitle for the rule and
    // the owner's Warhammer/Mahjong evening that produced it.
    private readonly XboxPrimaryTitle _primary = new();
    // Name per active title exactly as presence last described it (0.54.7). Presence is the
    // ONLY name source for a title the synced title history has not listed yet — the
    // achievement snapshot that follows seconds later carries no name at all — so it is kept
    // here for DiscoverTitle to build the row from.
    private readonly Dictionary<string, string> _presenceNames = new(StringComparer.OrdinalIgnoreCase);
    // Presence title id -> the library row's title id, for a title the two services key
    // DIFFERENTLY (0.54.12). Owner-reported 23 August 2026 and proven from his cache: Zuma, a
    // backwards-compatible Xbox 360 title, is `1007468375` in presence and `1480656879` in the
    // library, so the session opened under an id that matches no row and its recap card rendered
    // an empty "All time" block. Populated ONLY by an unambiguous name match; once a title is in
    // here every later report carries the library id, so the recorder never sees the session
    // flip back to the presence id and read it as a different game.
    private readonly Dictionary<string, string> _libraryKeyForPresence =
        new(StringComparer.OrdinalIgnoreCase);
    // Device per title exactly as presence last reported it (0.54.14): "Xbox360",
    // "WindowsOneCore", "Scarlett", ... It is the one honest generation signal the app ever sees,
    // and the recap card's "Xbox 360" / "Xbox" line reads it in preference to the playtime
    // proxy, which mislabelled a first-ever PC title as Xbox 360 (owner-reported 23 August
    // 2026: a fresh row has no playtime because the stats fetch has not met it yet).
    private readonly Dictionary<string, string> _presenceDevices = new(StringComparer.OrdinalIgnoreCase);
    // Session memo for NeedsRefetch's flag-only reason (verify-xbox-cache finding 3, 0.48.33):
    // titles already re-fetched this process because their defs_complete flag reads 0. Cleared
    // on reconfigure so an account switch cannot inherit another account's throttle.
    private readonly HashSet<string> _degradedRefetchedTitles = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    /// <summary>Test seam: the presence-activity timestamp source (deterministic in checks).</summary>
    internal Func<DateTimeOffset> PresenceNow { get; set; } = static () => DateTimeOffset.UtcNow;

    /// <summary>
    /// Test seam: how the OpenXBL client is built (0.52.45 — THE INJECTION SEAM).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Until this existed, <c>Configure</c> built its client from the STATIC <c>App.Http</c> and
    /// <c>App.XboxRequests</c>, so no check could drive this view model at all. The 8 August audit
    /// recorded the consequence precisely: "the view model actually consults X" was only ever a
    /// SOURCE PIN for <c>0.52.27</c>, <c>0.52.28</c> and <c>CHK-H1</c>/<c>H2</c>/<c>H3</c>, and an
    /// injected break that fed a fabricated value left every check green. It then blocked real
    /// checks three more times on 9 August (<c>0.52.40</c>'s active branch, <c>0.52.38</c>'s
    /// wiring, <c>0.52.42</c>'s Steam sibling).
    /// </para>
    /// <para>
    /// Production is unchanged: the default is exactly the expression it replaced, including the
    /// SHARED request bucket rather than a fresh one (CR-22 — this runs again on every settings
    /// save).
    /// </para>
    /// </remarks>
    internal Func<string, OpenXblClient> ClientFactory { get; set; } =
        static apiKey => new OpenXblClient(App.Http, apiKey, App.XboxRequests);

    /// <summary>
    /// Test seam: the socket the ACCOUNT-WIDE presence channel dials. Null means production —
    /// <see cref="RtaConnection"/>'s own real WebSocket. Supplying one is what lets a check prove
    /// the channel is genuinely started and subscribed rather than merely mentioned in source
    /// (<c>CHK-H1</c>).
    /// </summary>
    internal Func<IRtaSocket>? PresenceSocketFactory { get; set; }

    /// <summary>
    /// Test seam: the socket the ACHIEVEMENT channel dials — the one carrying real-time unlocks,
    /// the Resync signal (<c>CHK-H2</c>) and per-title presence (<c>CHK-H3</c>). Null means
    /// production.
    /// </summary>
    internal Func<IRtaSocket>? AchievementSocketFactory { get; set; }

    /// <summary>
    /// Test seam: how the Xbox Live sign-in used by the achievement socket is built. Null means
    /// production (<see cref="XboxLiveAuth"/> over its own default <c>HttpClient</c>); checks pass
    /// one over a scripted handler so the socket can be reached without a live sign-in.
    /// </summary>
    internal Func<string, XboxLiveAuth>? AchievementAuthFactory { get; set; }

    /// <summary>
    /// Test seam: the contract-6 achievement group source built over the real-time sign-in
    /// (0.55.28). Null means production (<see cref="XboxLiveAchievementsClient"/> over the same
    /// <see cref="XboxLiveAuth"/> the socket uses, so a rotated refresh token is persisted by
    /// the one existing subscriber). A check hands back a fake to see which titles are asked.
    /// </summary>
    internal Func<XboxLiveAuth, IXboxGroupSource>? GroupSourceFactory { get; set; }

    /// <summary>The most recent group fetch this pane started; checks await it. Null when none ran.</summary>
    internal Task? LastGroupFetch { get; private set; }

    /// <summary>
    /// Code review XBX-13 (27 September 2026): the group fetches in flight, and the token that
    /// ends them with the real-time sign-in they ride on. <see cref="DisposeRtaAsync"/> cancels
    /// the token (the Xbox request and the Mythic re-fetch pause stop, and nothing is saved
    /// after it) and waits up to <see cref="GroupFetchDrainTimeout"/> for them, so a sign-in
    /// refresh already under way finishes and its rotated token is saved before a new sign-in
    /// is built from settings, and no fetch writes the cache after shutdown closed it.
    /// </summary>
    private readonly HashSet<Task> _groupFetches = [];
    private CancellationTokenSource _groupFetchCts = new();

    /// <summary>How long a dispose waits for in-flight group fetches. A seam for checks.</summary>
    internal TimeSpan GroupFetchDrainTimeout { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The launch-time Mythic check's gap between titles (owner decisions 1 October 2026). The
    /// group call is Microsoft's own endpoint, outside the OpenXBL budget, but its limits are not
    /// published, so the check walks the library slowly rather than in a burst.
    /// </summary>
    internal static readonly TimeSpan MythicCheckSpacing = TimeSpan.FromSeconds(3);

    /// <summary>Test seam: the Mythic check's waits (the spacing and a rate limit's Retry-After).</summary>
    internal Func<TimeSpan, CancellationToken, Task> MythicCheckDelay { get; set; } =
        static (wait, ct) => Task.Delay(wait, ct);

    /// <summary>The most recent launch-time Mythic check; checks await it. Null when none ran.</summary>
    internal Task? LastMythicCheck { get; private set; }

    private bool _mythicCheckRunning;
    private bool _mythicCheckDone;

    /// <summary>
    /// Test seam: the achievement RTA watcher's clock. Null means production. A check needs this
    /// to reach the Resync path at all — a <c>[4]</c> frame within <c>ResyncSuppression</c> of a
    /// (re)connect is absorbed BY DESIGN, so without a movable clock a Resync check would pass
    /// against an inert handler and prove nothing (<c>CHK-H2</c>).
    /// </summary>
    internal Func<DateTimeOffset>? AchievementNow { get; set; }

    /// <summary>
    /// Test seam: the presence connection's backoff wait. Null means production. This is what
    /// lets a check WATCH the reconnect ladder climb instead of asserting a constant — the
    /// difference between pinning <c>ReconnectMaxDelay</c>'s text and proving the channel
    /// actually backs off to fifteen minutes rather than the two-minute default (<c>CHK-H5</c>).
    /// </summary>
    internal Func<TimeSpan, CancellationToken, Task>? PresenceDelay { get; set; }

    /// <summary>Raised when the owner clicks an Xbox now-playing toast; MainWindow
    /// activates itself, selects the Xbox tab, and shows the running game.</summary>
    public event Action? NowPlayingViewRequested;

    private readonly NowPlayingToastGate _nowPlayingGate = new();

    /// <summary>Test seam: checks must never construct a real toast window
    /// (game name, detail line, icon URL, click action).</summary>
    internal Action<string, string, string?, Action> NowPlayingToastPresenter { get; set; }
        = Views.NotificationWindow.ShowNowPlaying;

    /// <summary>
    /// Stops the presence/achievement watcher and cancels any in-flight
    /// foreground load. Idempotent; part of coordinated window shutdown (M-01).
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _foregroundLoad.CancelCurrent();
        if (_watcher is not null)
        {
            await _watcher.DisposeAsync();
            _watcher = null;
        }
        await DisposeRtaAsync();
    }

    /// <summary>
    /// Persistent Xbox-tab banner shown when automatic sync stopped because only
    /// the user can fix the connection (expired OpenXBL pass/key). Cleared on
    /// reconfigure; empty = hidden (M-10).
    /// </summary>
    [ObservableProperty]
    private string connectionAlert = "";

    public bool HasConnectionAlert => ConnectionAlert.Length > 0;

    partial void OnConnectionAlertChanged(string value) => OnPropertyChanged(nameof(HasConnectionAlert));

    /// <summary>The tab-header outage dot (FeatureRequests #3): amber while OpenXBL
    /// is tripped, tooltip naming what broke and what still works. Recomposed on
    /// the main view model's one-second clock — shared state only, no traffic.</summary>
    [ObservableProperty]
    private bool hasServiceOutage;

    [ObservableProperty]
    private string serviceOutageText = "";

    public event Action<InAppUnlockInfo>? InAppAchievementUnlocked;

    public XboxViewModel()
    {
        GamesView = CollectionViewSource.GetDefaultView(Games);
        GamesView.Filter = o => IsGameVisible((XboxGameItemViewModel)o);
        GamesView.SortDescriptions.Add(new SortDescription(nameof(XboxGameItemViewModel.HasNoAchievements), ListSortDirection.Ascending));
        GamesView.SortDescriptions.Add(new SortDescription(nameof(XboxGameItemViewModel.LastPlayedUnix), ListSortDirection.Descending));
        if (GamesView is ICollectionViewLiveShaping liveGames)
        {
            liveGames.LiveSortingProperties.Add(nameof(XboxGameItemViewModel.HasNoAchievements));
            // The presence poll advances LastPlayedUnix in-session (owner request,
            // 25 July 2026); without live sorting a playing title cannot move up
            // the list until a full library reload.
            liveGames.LiveSortingProperties.Add(nameof(XboxGameItemViewModel.LastPlayedUnix));
            liveGames.IsLiveSorting = true;
            // With the filter on, a title vanishes/appears live if a sync
            // changes whether it reports any achievements or Gamerscore.
            liveGames.LiveFilteringProperties.Add(nameof(XboxGameItemViewModel.HasNoAchievements));
            liveGames.LiveFilteringProperties.Add(nameof(XboxGameItemViewModel.IsInactive));
            liveGames.IsLiveFiltering = true;
            GameListSort.RegisterLiveSortingProperties(liveGames);
        }

        AchievementsView = CollectionViewSource.GetDefaultView(Achievements);
        AchievementsView.Filter = o =>
        {
            var item = (AchievementItemViewModel)o;
            var stateMatches = FilterMode switch
            {
                "Locked" => !item.Unlocked,
                "Unlocked" => item.Unlocked,
                "Pinned" => item.IsPinned,
                // 0.55.29 "Required for Mythic" (owner pick B): the server's BaseGame members
                // by achievement id (an Xbox row's ApiName IS the definition id). With no
                // group known the radio is hidden, and the predicate shows nothing rather
                // than everything, so a stale selection cannot pass off the whole list as
                // "required".
                XboxMythic.FilterMode => _mythicGroup?.Contains(item.ApiName) ?? false,
                _ => true,
            };
            // The tag filter ANDs with state and search; pinned rows get no
            // exemption (owner decision, 31 August 2026).
            return stateMatches && TagFilter.Matches(item) && AchievementTextFilter.Matches(
                AchievementSearchText, item.DisplayNameText, item.DescriptionText);
        };
        TagFilter.Changed += () => AchievementsView.Refresh();
        // The ordering follows the state filter (0.54.22; see AchievementListSort):
        // "All" by players, every other mode by the buckets. Group rank leads either
        // way (see PsnViewModel): base-first content groups, all-zero when flat.
        AchievementListSort.Apply(AchievementsView, FilterMode);
        if (AchievementsView is ICollectionViewLiveShaping liveAch)
        {
            AchievementListSort.RegisterLiveSortingProperties(liveAch);
            liveAch.IsLiveSorting = true;
            liveAch.LiveFilteringProperties.Add(nameof(AchievementItemViewModel.DisplayNameText));
            liveAch.LiveFilteringProperties.Add(nameof(AchievementItemViewModel.DescriptionText));
            // Unpinning under the Pinned filter removes the row live (0.49.22).
            liveAch.LiveFilteringProperties.Add(nameof(AchievementItemViewModel.IsPinned));
            // Tagging under an active tag filter re-evaluates the row live
            // (0.54.17, the IsPinned precedent).
            foreach (var flagProperty in AchievementItemViewModel.FlagPropertyNames)
                liveAch.LiveFilteringProperties.Add(flagProperty);
            liveAch.IsLiveFiltering = true;
        }
    }

    public ObservableCollection<XboxGameItemViewModel> Games { get; } = [];
    public ObservableCollection<AchievementItemViewModel> Achievements { get; } = [];
    public ICollectionView GamesView { get; }
    public ICollectionView AchievementsView { get; }

    /// <summary>This pane's tag filter (0.54.17); the popup binds to it.</summary>
    public TagFilterViewModel TagFilter { get; } = new();

    /// <summary>The selected game's change history (0.55.26): the Changes button beside Tags.</summary>
    public ContentChangeHistoryViewModel Changes { get; } = new();

    [ObservableProperty]
    private bool isConfigured;

    [ObservableProperty]
    private string gamertag = "";

    [ObservableProperty]
    private int? gamerscore;

    public string AccountSummaryText => XboxAccountSummary.Format(Gamerscore);

    [ObservableProperty]
    private string statusMessage = "";

    [ObservableProperty]
    private bool isBusy;

    [ObservableProperty]
    private bool isAutoSyncPaused;

    [ObservableProperty]
    private string searchText = "";

    /// <summary>Hides titles with no achievements and no Gamerscore (apps, demos, betas). Persisted via Settings > Xbox.</summary>
    [ObservableProperty]
    private bool showOnlyAchievementGames;

    /// <summary>Hides titles no longer in the Xbox title history (M-11). Persisted via Settings > Xbox.</summary>
    [ObservableProperty]
    private bool hideInactiveTitles;

    [ObservableProperty]
    private XboxGameItemViewModel? selectedGame;

    // The pane header's play block (owner request, 8 August 2026): total on top so the
    // header doesn't shift when the session line appears and disappears beneath it.
    [ObservableProperty]
    private string? selectedGameHoursLine;

    [ObservableProperty]
    private string? selectedGameSessionLine;

    // M-07: keyboard users reveal the selected row with Enter; the click path is unchanged.
    [ObservableProperty]
    private AchievementItemViewModel? selectedAchievement;

    [ObservableProperty]
    private string filterMode = "All";

    /// <summary>Local filter for the selected game's displayed achievement names/descriptions.</summary>
    [ObservableProperty]
    private string achievementSearchText = "";

    [ObservableProperty]
    private bool isGameRunning;

    [ObservableProperty]
    private string currentlyPlayingText = "";

    [ObservableProperty]
    private int unlockedCount;

    [ObservableProperty]
    private int totalCount;

    [ObservableProperty]
    private double completionPercent;

    // The Mythic surfaces (0.55.29): the selected game's BaseGame group as the SERVER last sent
    // it — null until it has. Feeds the header's second bar, the "Required for Mythic" filter
    // and nothing else; the game row's star has its own property. Counts are the server's.
    private XboxAchievementGroup? _mythicGroup;

    /// <summary>True once the server has sent the selected game's BaseGame group.</summary>
    [ObservableProperty]
    private bool hasMythicGroup;

    /// <summary>"Mythic 21 / 45 original" — the header's second bar (owner pick A).</summary>
    [ObservableProperty]
    private string mythicLine = "";

    [ObservableProperty]
    private double mythicPercent;

    /// <summary>"X: 5 min ago" — when Xbox data was last fetched from OpenXBL (any trigger).</summary>
    [ObservableProperty]
    private string lastRefreshText = "never";

    [ObservableProperty]
    private string lastRefreshToolTip = "Last account/library sync: never\nLast achievement sync: never";

    private readonly SyncActivityTimestamps _syncActivity = new();
    private string? _syncAccountId;

    /// <summary>
    /// The busy status line a foreground operation staged, recomposed each clock
    /// tick with the scheduler's current budget wait (0.49.15). Owned by the
    /// current foreground operation: reset on entry, cleared by the finally of
    /// the operation that is still current.
    /// </summary>
    private string? _busyStatusBase;

    /// <summary>
    /// The status-bar ages start from what the cache remembers (0.54.60), the same stamps the
    /// Health page reads, so a fresh launch says when the achievements were last checked
    /// instead of "never" until the next check happens to run.
    /// </summary>
    private void SeedSyncAgesFromCache()
    {
        if (_cache is null || _settings.XboxXuid is null) return;
        _syncActivity.SeedFrom(_cache.GetSyncStamps(null, _settings.XboxXuid, null)
            .FirstOrDefault(stamp => stamp.Platform == "Xbox"));
    }

    private void MarkAccountRefreshed()
    {
        _syncActivity.MarkAccount(DateTimeOffset.UtcNow);
        UpdateRefreshText();
    }

    private void MarkAchievementsRefreshed()
    {
        _syncActivity.MarkAchievements(DateTimeOffset.UtcNow);
        UpdateRefreshText();
    }

    /// <summary>Re-renders the relative time; called by the main view model's clock.</summary>
    public void UpdateRefreshText()
    {
        LastRefreshText = TimeText.Ago(_syncActivity.Latest);
        var tooltip = TimeText.SyncToolTip(_syncActivity);
        // Owner request (25 July 2026): the key's real remaining hourly balance,
        // read from headers on responses the app already makes — never fetched.
        if (XboxRateLimit.Latest is { } rate)
            tooltip += $"\nOpenXBL API calls left this hour: {rate.Remaining:N0}";
        // RTA connection health at a glance (plan decision 5); wording lives in Core.
        if (XboxRtaStatus.Line(
                configured: _settings.XboxLiveRefreshTokenProtected is not null,
                enabled: _settings.XboxRtaEnabled,
                connected: _rtaConnection?.IsConnected == true,
                authFailed: _rtaConnection?.AuthFailed == true) is { } rtaLine)
        {
            tooltip += $"\n{rtaLine}";
        }
        // The presence push health at a glance (0.52.18; both layers since 0.52.25 —
        // the per-title count keeps the line honest while the account-wide channel is
        // refused server-side). Wording in Core.
        if (XboxPresenceRtaStatus.Line(
                configured: _presenceRta is not null,
                healthy: _presenceRta?.IsHealthy == true,
                // The watcher's OWN last decision, never a configured constant (0.52.28).
                _watcher?.PresenceCadence ?? XboxPresenceCadence.Unknown,
                perTitleCount: _titlePresence?.SubscribedCount ?? 0) is { } presenceLine)
        {
            tooltip += $"\n{presenceLine}";
        }
        LastRefreshToolTip = tooltip;

        // 0.49.15: while a foreground operation is paced by the shared OpenXBL
        // budget, name the wait instead of looking hung. Recomposed on this
        // clock's 1 s tick, so the countdown is live.
        if (IsBusy && _busyStatusBase is { } paced)
            StatusMessage = XboxBudgetStatus.Compose(paced, App.XboxRequests.EstimateWait());

        // The outage dot (FeatureRequests #3). The RTA flag picks which honest
        // Xbox wording applies: with a healthy socket, unlocks still arrive.
        ServiceOutageText = ServiceOutageStatus.Line(
            ServiceHealthTracker.Xbox,
            ServiceHealth.Current.OutageFor(ServiceHealthTracker.Xbox),
            ServiceHealth.Current.TrippedCount,
            xboxRtaConnected: IsRtaConnectedForHealth) ?? "";
        HasServiceOutage = ServiceOutageText.Length > 0;
    }

    /// <summary>The same socket-health condition the outage wording keys on
    /// (FeatureRequests #3), for the Health page's Service status section.</summary>
    internal bool IsRtaConnectedForHealth =>
        _rtaConnection is { IsConnected: true, AuthFailed: false };

    /// <summary>The RTA status line for the Health page (0.50.4) — the same wording
    /// the sync-age tooltip shows, null when nothing is configured.</summary>
    /// <summary>The presence channel's Health-page row (0.52.30) — coverage only, no
    /// cadence: that page answers "is it connected", not "what is it spending".</summary>
    internal string PresenceHealthLine() => XboxPresenceRtaStatus.HealthLine(
        configured: _presenceRta is not null,
        healthy: _presenceRta?.IsHealthy == true,
        perTitleCount: _titlePresence?.SubscribedCount ?? 0);

    internal string? RtaHealthLine() => XboxRtaStatus.Line(
        configured: _settings.XboxLiveRefreshTokenProtected is not null,
        enabled: _settings.XboxRtaEnabled,
        connected: _rtaConnection?.IsConnected == true,
        authFailed: _rtaConnection?.AuthFailed == true);

    public async Task InitializeAsync(AppSettings settings, CacheDb cache)
    {
        _settings = settings;
        _cache = cache;
        ShowOnlyAchievementGames = settings.XboxShowOnlyAchievementGames;
        HideInactiveTitles = settings.XboxHideInactiveTitles;
        var apiKey = SettingsStore.TryGetXboxApiKey(settings);
        if (settings.IsXboxConfigured && apiKey is not null)
        {
            Configure(apiKey);
            if (IsAutoSyncPaused) LoadCachedLibraryWhilePaused();
            else await LoadLibraryAsync();
        }
        else
        {
            IsConfigured = false;
            StatusMessage = "Xbox not connected: open Settings to link your account via OpenXBL.";
        }
    }

    /// <summary>
    /// Takes the freshly loaded settings object without reconfiguring (0.54.55): for a Save
    /// that changed nothing Xbox reads. Every Xbox field this class consults is platform-owned,
    /// so an app-only Save leaves every value it holds the same; only the reference moves.
    /// </summary>
    internal void AdoptSettings(AppSettings settings) => _settings = settings;

    public async Task ReconfigureAsync(AppSettings settings)
    {
        _foregroundLoad.CancelCurrent();
        ClearPresenceForReconfigure();
        _settings = settings;
        ShowOnlyAchievementGames = settings.XboxShowOnlyAchievementGames;
        HideInactiveTitles = settings.XboxHideInactiveTitles;
        foreach (var row in Achievements) row.ShowHiddenName = settings.XboxShowHiddenNames;
        if (_watcher is not null)
        {
            await _watcher.DisposeAsync();
            _watcher = null;
            // Dispose waits for the old loop, but it may have published one final callback after
            // the synchronous reset above. Clear again before a paused/new watcher is installed.
            ClearPresenceForReconfigure();
        }
        await DisposeRtaAsync();

        var apiKey = SettingsStore.TryGetXboxApiKey(settings);
        if (settings.IsXboxConfigured && apiKey is not null)
        {
            Configure(apiKey);
            if (IsAutoSyncPaused) LoadCachedLibraryWhilePaused();
            else await LoadLibraryAsync();
        }
        else
        {
            _syncActivity.Reset();
            _syncAccountId = null;
            UpdateRefreshText();
            _client = null;
            IsConfigured = false;
            ConnectionAlert = "";
            Games.Clear();
            Achievements.Clear();
            Gamertag = "";
            Gamerscore = null;
            IsGameRunning = false;
            StatusMessage = "Xbox not connected.";
        }
    }

    private void Configure(string apiKey)
    {
        if (!string.Equals(_syncAccountId, _settings.XboxXuid, StringComparison.Ordinal))
        {
            _syncActivity.Reset();
            _syncAccountId = _settings.XboxXuid;
            SeedSyncAgesFromCache();
            UpdateRefreshText();
        }
        IsAutoSyncPaused = _settings.XboxAutoSyncPaused;
        ConnectionAlert = ""; // a fresh (re)configuration clears the renew prompt
        _degradedRefetchedTitles.Clear(); // the refetch throttle never outlives a (re)configuration
        // CR-22: the shared bucket, never a fresh one — this runs again on every settings save.
        // Through the 0.52.45 seam, whose default is exactly that expression.
        _client = ClientFactory(apiKey);
        Gamertag = _settings.XboxGamertag ?? "";
        Gamerscore = _settings.XboxGamerscore;
        IsConfigured = true;

        // The PS5 version of Minecraft (and similar cross-platform Microsoft-account games)
        // reports Xbox Live presence on device type "PlayStation" while earning PlayStation
        // trophies, not Xbox achievements; the PlayStation tab tracks those sessions natively,
        // so by default they are hidden from Xbox presence and achievement polling.
        var watcherOptions = _settings.XboxHidePlayStationPresence
            ? XboxWatcherOptions.Default with { HiddenPresenceDeviceTypes = ["PlayStation"] }
            : XboxWatcherOptions.Default;
        _watcherOptions = watcherOptions;
        _watcher = new XboxWatcher(_client, _cache!, _settings.XboxXuid!,
            () => _settings.XboxPollIntervalSeconds, watcherOptions,
            rtaCovered: IsRtaCovering,
            // Presence speeds up only while the socket is genuinely healthy —
            // the same connection state the coverage seam requires (0.50.6).
            rtaConnected: () => _rtaConnection?.IsConnected == true
                && _rtaConnection?.AuthFailed != true,
            // The presence PUSH channel relaxes the base poll to the safety cadence
            // (owner decision 8 Aug 2026); reads false the moment anything degrades.
            presenceRtaHealthy: () => _presenceRta?.IsHealthy == true,
            // 0.52.29: the per-title layer earns the same idle relaxation. Deterministic on
            // this account's own XSTS, unlike the account-wide lottery, so this is the
            // relief that actually applies most of the time.
            titlePresenceCovered: () => _titlePresence?.SubscribedCount > 0
                && _rtaConnection?.IsConnected == true,
            // 0.55.108: a real-time frame for a title missing from presence vetoes its quit.
            lastActivity: id => _rtaWatcher?.LastActivity(id));
        _watcher.PresenceChanged += p => RunOnUi(() => OnPresenceChanged(p));
        _watcher.AchievementUnlocked += (titleId, def, at) => RunOnUi(() => OnAchievementUnlocked(titleId, def, at));
        _watcher.StateRefreshed += s => RunOnUi(() => OnStateRefreshed(s));
        _watcher.StatusChanged += s => RunOnUi(() => StatusMessage = s);
        _watcher.AuthRequired += text => RunOnUi(() =>
        {
            ConnectionAlert = text;
            // U-TIMERRUNSON: AuthRequired is TERMINAL for this watcher (its loop stops
            // until reconfigured), so tracking is knowingly suspended — the session
            // clock must stop with it. PlayStation deliberately has no equivalent:
            // since 0.52.10 its refusals retry and tracking continues, so a silent
            // refusal streak there is covered by the header's freshness bound instead.
            TrackingSuspended?.Invoke();
        });
        _watcher.SetPaused(IsAutoSyncPaused);
        ConfigureRta();
        ConfigurePresenceRta();
        _watcher.Start();
    }

    /// <summary>
    /// The presence push channel (owner go 8 Aug 2026, probe-proven that evening).
    /// Deliberately INDEPENDENT of <see cref="ConfigureRta"/>: it needs only the
    /// OpenXBL key — no Xbox Live sign-in — so it works where the achievement socket
    /// cannot. Shares the XboxRtaEnabled toggle (owner decision: one real-time switch).
    /// </summary>
    private void ConfigurePresenceRta()
    {
        if (!XboxPresenceRtaGate.ShouldStart(_settings.XboxRtaEnabled,
                _settings.IsXboxConfigured, _client is not null, IsAutoSyncPaused)) return;

        var client = _client!;
        _presenceRtaConnection = new RtaConnection(
            async ct =>
            {
                // Steady background traffic: the per-cycle nonce mint yields the
                // shared OpenXBL budget to interactive requests, like the watcher.
                using var _ = XboxRequestLanes.EnterBackground();
                return new RtaConnectTicket(
                    await client.GetRtaConnectUriAsync(ct), AuthorizationHeader: null);
            },
            socketFactory: PresenceSocketFactory,
            delay: PresenceDelay,
            options: RtaConnectionOptions.Default with
            {
                // Each reconnect attempt costs one OpenXBL call, so a dead key must
                // retry patiently rather than at the 2-minute cap (≤4 calls/hour
                // worst case — the 0.52.10 cadence); the polling path owns telling
                // the owner about a genuinely dead key.
                ReconnectMaxDelay = TimeSpan.FromMinutes(15),
                // ...and that ceiling is only reachable if the ladder actually climbs.
                // A socket that handshakes and then dies (unacked subscribe, keep-alive
                // timeout, service close) used to reset it every cycle and retry at 5 s
                // forever — one metered nonce each time (audit `U-BACKOFF`, 9 Aug 2026).
                // 60 s outlasts both the 30 s ack abort and the ~50 s keep-alive abort,
                // so neither can pass for a healthy connection.
                MinimumStableUptime = TimeSpan.FromSeconds(60),
                // Microsoft ends RTA connections at ~2 h; rotate ahead of it like
                // their own SDK (banked 8 Aug 2026). Rotation reconnects with no
                // backoff and re-mints the nonce.
                SessionLifetime = TimeSpan.FromMinutes(90),
            });
        _presenceRta = new XboxPresenceRta(_presenceRtaConnection, _settings.XboxXuid!);
        _presenceRta.PokeRequested += () => _watcher?.RequestPresencePoll();
        // Repaint the tooltip line the moment health flips instead of waiting a tick.
        _presenceRta.HealthChanged += () => RunOnUi(UpdateRefreshText);
        _presenceRta.Start();
    }

    /// <summary>
    /// Candidate-5 poll relief seam: a title counts as RTA-covered only while the socket
    /// is up, the auth chain is healthy, and the title holds a live subscription. Every
    /// degraded state reads false, returning that title's poll to its normal cadence on
    /// the watcher's next tick. Called from the watcher loop thread — field reads plus
    /// the RTA watcher's own lock, no UI state.
    /// </summary>
    /// <summary>
    /// The real poll cadence for a title the watcher is actively polling, or 0 when nothing is
    /// watching it. Shares <c>XboxPollStatus.EffectivePollSeconds</c> with the status line so the
    /// two can never quote different numbers (the CR-22b defect).
    /// </summary>
    private int PollSecondsFor(string titleId) =>
        _activeTitleId is { } active && active.Equals(titleId, StringComparison.OrdinalIgnoreCase)
            ? XboxPollStatus.EffectivePollSeconds(
                _settings.XboxPollIntervalSeconds, _activeTitleCount,
                (int)_watcherOptions.MinimumAchievementInterval.TotalSeconds)
            : 0;

    /// <summary>
    /// Repaints the owner-visible cadence the moment RTA coverage changes, instead of waiting for
    /// the next 60-second presence tick. Owner-reported 29 July 2026: a running game took "a few
    /// minutes" to admit it was tracked in real time, and most of that was this delay.
    /// <para>
    /// `U-STATUSBLANK` (audit, both passes): both branches used to write UNCONDITIONALLY, so a
    /// routine socket drop for the selected, non-running title blanked whatever was in the bar —
    /// an unlock announcement, a sync summary, an error — and the active branch could stomp them
    /// too. Every write now routes through <see cref="XboxPollStatus.CoverageRepaint"/>: a
    /// repaint lands only on an empty bar or the tracking subsystem's own line, an owned line
    /// falls back to <see cref="NeutralStatusLine"/> on coverage loss instead of blanking, and
    /// foreign text survives. Internal for the checks (the Configure seam gap — the decision
    /// itself is pure and pinned in Core; these branches are exercised directly).
    /// </para>
    /// </summary>
    internal void OnRtaCoverageChanged(string titleId)
    {
        string? repaint = null;
        if (_activeTitleId is { } active && active.Equals(titleId, StringComparison.OrdinalIgnoreCase)
            && _activeTitleName is { Length: > 0 } name)
        {
            repaint = XboxPollStatus.CoverageRepaint(StatusMessage,
                XboxPollStatus.Line(name, _settings.XboxPollIntervalSeconds,
                    IsRtaCovering(titleId), _watcherOptions.RtaCoveredAchievementInterval,
                    _activeTitleCount,
                    (int)_watcherOptions.MinimumAchievementInterval.TotalSeconds,
                    runningIsSelected: SelectedGame?.TitleId.Equals(
                        titleId, StringComparison.OrdinalIgnoreCase) == true),
                NeutralStatusLine());
        }
        else if (SelectedGame is { } selected
                 && selected.TitleId.Equals(titleId, StringComparison.OrdinalIgnoreCase))
        {
            // Coverage dropped for a title that is no longer the running one: the open game's line
            // must stop claiming real-time tracking too.
            // Owner request (8 Aug 2026): the selected game's name and counts are on
            // screen three times already (row, header, pane) — the status line keeps
            // only the state note, on every platform.
            repaint = XboxPollStatus.CoverageRepaint(StatusMessage,
                SnapshotStatusText.TrackingNote(
                    IsRtaCovering(titleId), PollSecondsFor(titleId), null).TrimStart(),
                NeutralStatusLine());
        }
        if (repaint is not null) StatusMessage = repaint;
    }

    /// <summary>
    /// Records the contract-6 group data for one title (0.55.28, docs/XBOX-MYTHIC-RESEARCH.md).
    /// Two sources, per the owner's "Both": whatever OpenXBL forwarded on the snapshot just
    /// loaded (saved only when it holds LIVE data — today it carries empty <c>groupIds</c> on
    /// every row, which is not an answer), and the app's own contract-6 call through the
    /// real-time sign-in, by <see cref="XboxGroupFetchPolicy"/>. Fire-and-forget and fail-soft:
    /// the pane never waits on it, a failure is logged once per title per process, and the
    /// only owner-visible product is the diagnostics line that says the server has switched
    /// the feature on. Nothing here touches a row, a badge or a status line by decision.
    /// </summary>
    private void StartGroupFetch(string accountId, string titleId, bool live, XboxGroupReport? viaOpenXbl,
        bool retryIfIncomplete = false)
    {
        var cache = _cache;
        var source = _groupSource;
        if (cache is null) return;
        // The caller's context (the pane load runs on the UI thread): a saved report is applied
        // to the row and the header back there, never from the worker.
        var ui = SynchronizationContext.Current;
        void OnUi(Action action)
        {
            if (ui is null) action();
            else ui.Post(_ => action(), null);
        }

        var ct = _groupFetchCts.Token;
        var fetch = Task.Run(async () =>
        {
            try
            {
                if (viaOpenXbl is { HasLiveData: true } && !ct.IsCancellationRequested)
                {
                    cache.SaveXboxGroupReport(accountId, viaOpenXbl);
                    if (viaOpenXbl.SwitchOnNote() is { } openXblNote)
                        DiagnosticLog.Current.WriteNote("Xbox", "Achievements.Groups", openXblNote);
                    OnUi(() => ApplyGroupReport(titleId, viaOpenXbl));
                }

                if (source is null) return;
                // XBX-02: a title whose last fetch failed waits out its backoff, even on a live load.
                lock (_groupFetchRetryAt)
                {
                    if (_groupFetchRetryAt.TryGetValue(titleId, out var retryAt) && GroupFetchNow() < retryAt)
                        return;
                }
                var stamp = cache.TryGetXboxGroupFetch(accountId, titleId);
                if (!XboxGroupFetchPolicy.ShouldFetch(stamp?.FetchedAt, GroupFetchNow(), live))
                    return;

                // Review M14: only the newest-issued fetch saves and shows; an older one that
                // finishes late would otherwise overwrite the fresher answer.
                var generation = _groupFetchGate.Issue(titleId);
                var report = await source.GetGroupsAsync(accountId, titleId, ct).ConfigureAwait(false);
                // The unlock that should complete the Mythic may land before the server's own
                // verdict does: ask once more after a pause rather than wait seven days.
                if (retryIfIncomplete && report.BaseGame is { IsComplete: false }
                    && _groupFetchGate.IsNewest(titleId, generation))
                {
                    await Task.Delay(GroupRefetchDelay, ct).ConfigureAwait(false);
                    if (!_groupFetchGate.IsNewest(titleId, generation)) return;
                    generation = _groupFetchGate.Issue(titleId);
                    report = await source.GetGroupsAsync(accountId, titleId, ct).ConfigureAwait(false);
                }
                // XBX-08 (29 September 2026): a no-data answer from the direct call never replaces
                // live groups OpenXBL sent in this same fetch (the two routes can disagree while
                // Microsoft rolls the feature out); saving it wiped them and hid the Mythic star.
                if (!report.HasLiveData && viaOpenXbl is { HasLiveData: true }) return;
                // A source that answered anyway after its sign-in ended saves nothing (XBX-13).
                if (ct.IsCancellationRequested || !_groupFetchGate.IsNewest(titleId, generation)) return;
                cache.SaveXboxGroupReport(accountId, report);
                if (report.SwitchOnNote() is { } note)
                    DiagnosticLog.Current.WriteNote("Xbox", "Achievements.Groups", note);
                OnUi(() => ApplyGroupReport(titleId, report));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The sign-in it rode on ended (a Settings save or shutdown); the next open asks.
            }
            // XBX-09: a storage failure (busy past the timeout, a constraint) is caught and logged
            // too; before, it faulted this fire-and-forget task and nothing ever observed it.
            catch (Exception ex) when (ex is XboxApiException or ObjectDisposedException or XboxLiveAuthException
                                           or Microsoft.Data.Sqlite.SqliteException)
            {
                // A disposed auth means a reconfigure raced this fetch; the next open retries.
                // Any other failure is remembered (XBX-02), honouring a 429's Retry-After.
                if (ex is not ObjectDisposedException)
                {
                    lock (_groupFetchRetryAt)
                        _groupFetchRetryAt[titleId] = XboxGroupFetchPolicy.NextAttemptAfterFailure(
                            GroupFetchNow(), (ex as XboxApiException)?.RetryAfter);
                }
                lock (_groupFetchFailed)
                {
                    if (!_groupFetchFailed.Add(titleId)) return;
                }
                DiagnosticLog.Current.WriteException("Xbox", "Achievements.Groups.Fetch", ex, severity: "Warning");
            }
        });
        lock (_groupFetches) _groupFetches.Add(fetch);
        _ = fetch.ContinueWith(done => { lock (_groupFetches) _groupFetches.Remove(done); },
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        LastGroupFetch = fetch;
    }

    /// <summary>
    /// Ends the group fetches of the sign-in being torn down (XBX-13): cancel, then wait a
    /// bounded time for them. A fetch that outlives the wait still saves nothing, because it
    /// checks the cancelled token before every cache write.
    /// </summary>
    private async Task EndGroupFetchesAsync()
    {
        var cts = _groupFetchCts;
        _groupFetchCts = new CancellationTokenSource();
        await cts.CancelAsync();
        Task[] running;
        lock (_groupFetches) running = [.. _groupFetches];
        if (running.Length > 0)
            await Task.WhenAny(Task.WhenAll(running), Task.Delay(GroupFetchDrainTimeout));
        cts.Dispose();
    }

    /// <summary>
    /// The launch-time Mythic check (owner decisions 1 October 2026: every launch, any game with
    /// an unlock, quiet). After a live library sync, every title the cache says may have changed
    /// (<see cref="CacheDb.GetXboxMythicCheckCandidates"/>) asks Microsoft for its group data over
    /// the real-time sign-in, so the Mythic star reaches games that are never opened and no
    /// OpenXBL request is spent. Runs once per run of the app; a pass that was cut short (the
    /// sign-in ended, a reconfigure) runs again after the next live sync, and the stamps it
    /// already wrote mean it picks up where it stopped. Without the real-time sign-in there is
    /// nothing to ask with, so nothing runs.
    /// </summary>
    private void StartMythicCheck(string accountId)
    {
        if (_mythicCheckDone || _mythicCheckRunning || _groupSource is not { } source || _cache is not { } cache)
            return;
        _mythicCheckRunning = true;
        var check = RunMythicCheckAsync(accountId, source, cache, _groupFetchCts.Token);
        lock (_groupFetches) _groupFetches.Add(check);
        _ = check.ContinueWith(done => { lock (_groupFetches) _groupFetches.Remove(done); },
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        LastMythicCheck = check;
    }

    [SuppressMessage("Design", "CA1031", Justification =
        "A background check is decoration: any failure is logged and the pass simply ends.")]
    private async Task RunMythicCheckAsync(string accountId, IXboxGroupSource source, CacheDb cache, CancellationToken ct)
    {
        var candidates = 0;
        var asked = 0;
        var withData = 0;
        var mythic = 0;
        var failed = 0;
        string? stopped = null;
        try
        {
            var now = GroupFetchNow();
            var titles = await Task.Run(() => cache.GetXboxMythicCheckCandidates(accountId, now), ct);
            candidates = titles.Count;
            var consecutiveFailures = 0;
            foreach (var titleId in titles)
            {
                // A title whose last fetch failed this run waits out its backoff (XBX-02).
                lock (_groupFetchRetryAt)
                {
                    if (_groupFetchRetryAt.TryGetValue(titleId, out var retryAt) && GroupFetchNow() < retryAt)
                        continue;
                }
                if (asked > 0) await MythicCheckDelay(MythicCheckSpacing, ct);

                XboxGroupReport? report = null;
                var generation = 0;
                for (var attempt = 0; report is null; attempt++)
                {
                    generation = _groupFetchGate.Issue(titleId);
                    try
                    {
                        asked++;
                        report = await source.GetGroupsAsync(accountId, titleId, ct);
                    }
                    catch (XboxApiException ex) when (ex.RetryAfter is { } wait && !ex.Unauthorized)
                    {
                        // Microsoft is pacing us: wait as told (bounded) and ask again once. A
                        // second refusal ends the pass; the next sync carries on from here.
                        if (attempt > 0)
                        {
                            stopped = "Xbox Live is rate-limiting group requests";
                            return;
                        }
                        var bounded = wait < TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1)
                            : wait > TimeSpan.FromMinutes(15) ? TimeSpan.FromMinutes(15) : wait;
                        await MythicCheckDelay(bounded, ct);
                    }
                    catch (XboxApiException ex) when (!ex.Unauthorized)
                    {
                        // One title's failure skips that title (remembered, XBX-02). Three in a
                        // row is an outage, not a title: the pass ends rather than walk on.
                        failed++;
                        lock (_groupFetchRetryAt)
                            _groupFetchRetryAt[titleId] =
                                XboxGroupFetchPolicy.NextAttemptAfterFailure(GroupFetchNow(), null);
                        if (++consecutiveFailures >= 3)
                        {
                            stopped = "three titles in a row failed";
                            DiagnosticLog.Current.WriteException(
                                "Xbox", "Achievements.Groups.Check", ex, severity: "Warning");
                            return;
                        }
                        break;
                    }
                }
                if (report is null) continue;
                consecutiveFailures = 0;

                // A pane load asked about this title meanwhile: its answer is the newer one.
                if (ct.IsCancellationRequested || !_groupFetchGate.IsNewest(titleId, generation)) continue;
                // XBX-08's rule: an answer with no group data never replaces live groups already
                // stored, which would wipe them and hide the star. Since 0.55.99 an answer with
                // NEITHER groupIds nor a completion block is kept out by CacheDb.SaveXboxGroupReport
                // itself (which also moves the stamp's time, so a played title answering nothing
                // is not re-asked every launch); this check still covers groupIds that are all empty.
                if (!report.HasLiveData && report.GroupIdsPresent &&
                    await Task.Run(() => cache.TryGetXboxGroupFetch(accountId, titleId), ct) is
                        { GroupIdsPresent: true } or { CompletionPresent: true })
                    continue;
                await Task.Run(() => cache.SaveXboxGroupReport(accountId, report), CancellationToken.None);
                if (report.HasLiveData) withData++;
                if (report.BaseGame is { IsComplete: true }) mythic++;
                ApplyGroupReport(titleId, report);
            }
            _mythicCheckDone = true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            stopped = "the real-time sign-in ended";
        }
        catch (Exception ex) when (ex is XboxApiException or XboxLiveAuthException or ObjectDisposedException
                                       or Microsoft.Data.Sqlite.SqliteException)
        {
            failed++;
            stopped = ex is XboxApiException { Unauthorized: true } or XboxLiveAuthException
                ? "the real-time sign-in was refused"
                : "a request failed";
            DiagnosticLog.Current.WriteException("Xbox", "Achievements.Groups.Check", ex, severity: "Warning");
        }
        finally
        {
            _mythicCheckRunning = false;
            DiagnosticLog.Current.WriteNote("Xbox", "Achievements.Groups.Check",
                $"Background Mythic check: asked {asked} time(s) for {candidates} title(s) to check; " +
                $"{withData} with group data, {mythic} Mythic complete" +
                (failed > 0 ? $", {failed} failed" : "") +
                (stopped is null ? "" : $"; stopped: {stopped}, the rest waits for the next library sync"));
        }
    }

    /// <summary>
    /// A freshly saved group report reaches the two live surfaces (0.55.29): the game row's
    /// star follows the server's verdict in BOTH directions (the server owns it), and the
    /// selected game's header bar and filter re-read the group.
    /// </summary>
    private void ApplyGroupReport(string titleId, XboxGroupReport report)
    {
        // 0.55.99: a no-data answer (neither groupIds nor a completion block) leaves the stored
        // groups in place (CacheDb.SaveXboxGroupReport), so the surfaces keep showing them too.
        if (!report.GroupIdsPresent && !report.CompletionPresent) return;
        var baseGame = report.BaseGame;
        var row = Games.FirstOrDefault(g => g.TitleId.Equals(titleId, StringComparison.OrdinalIgnoreCase));
        if (row is not null) row.HasMythic = baseGame?.IsComplete ?? false;
        if (SelectedGame?.TitleId.Equals(titleId, StringComparison.OrdinalIgnoreCase) == true)
            SetMythicGroup(baseGame);
    }

    /// <summary>The selected game's BaseGame group as the header and the filter read it.</summary>
    /// <param name="fallBack">
    /// False only for the transient clear at the start of a game load (code review XBX-21,
    /// owner decision D9, 29 September 2026): the "Required for Mythic" filter survives a switch
    /// to a game that has a group, and falls back to All only on the final answer.
    /// </param>
    private void SetMythicGroup(XboxAchievementGroup? group, bool fallBack = true)
    {
        _mythicGroup = group;
        HasMythicGroup = group is not null;
        MythicLine = group is null ? "" : XboxMythic.HeaderLine(group);
        MythicPercent = group is null ? 0 : XboxMythic.HeaderPercent(group);
        if (FilterMode == XboxMythic.FilterMode)
        {
            // The radio it belongs to is hidden without a group: fall back to All rather
            // than leave an empty list under a filter the user can no longer see.
            if (group is null)
            {
                if (fallBack) FilterMode = "All";
            }
            else AchievementsView?.Refresh();
        }
    }

    private bool IsRtaCovering(string titleId) =>
        _rtaConnection is { IsConnected: true, AuthFailed: false }
        && _rtaWatcher?.IsSubscribed(titleId) == true;

    /// <summary>
    /// Starts the RTA push channel when a persisted Xbox Live sign-in exists and the
    /// toggle is on. Purely additive (plan decision 2): the polling watcher above is
    /// untouched, and RecordXboxUnlock dedupe guarantees one toast per unlock whichever
    /// path sees it first. The existing presence poll feeds the subscription set — RTA
    /// adds no presence traffic.
    /// </summary>
    private void ConfigureRta()
    {
        var refreshToken = SettingsStore.TryGetXboxLiveRefreshToken(_settings);
        if (refreshToken is null || !_settings.XboxRtaEnabled)
        {
            // Owner-reported (1 Aug 2026): a token that had VANISHED left this gate
            // silently, so nothing on screen said real-time unlocks were off — the
            // poll-cadence line was the only hint and it took a diagnostics session
            // to spot. A previously-connected sign-in now missing rides the existing
            // amber banner; the fresh-(re)configuration clear above resets it once
            // a reconnect brings the token back.
            if (XboxRtaStatus.DisconnectedAlert(
                    _settings.XboxRtaEnabled,
                    tokenPresent: refreshToken is not null,
                    _settings.XboxRtaWasConnected) is { } alert)
            {
                ConnectionAlert = alert;
            }
            return;
        }

        _rtaAuth = AchievementAuthFactory is { } authFactory
            ? authFactory(refreshToken)
            : new XboxLiveAuth(refreshToken, expectedXuid: _settings.XboxXuid);
        // XBX-13: the group client's header mint is never cancelled (a sign-in refresh abandoned
        // mid-POST can lose a rotated refresh token; DisposeRtaAsync waits for it instead), and
        // its 401 re-mints only the Xbox tokens, never the rotating MSA one.
        var groupAuth = _rtaAuth;
        _groupSource = GroupSourceFactory is { } groupFactory
            ? groupFactory(_rtaAuth)
            : new XboxLiveAchievementsClient(
                _ => groupAuth.GetAuthHeaderAsync(CancellationToken.None), groupAuth.InvalidateServiceTokens);
        // Microsoft rotates refresh tokens; the newest one must be the saved one or the next
        // silent resume fails and nags for a reconnect. RTA-2 (0.51.61): this subscriber is
        // invoked SYNCHRONOUSLY from the auth chain — RunOnUi uses Dispatcher.Invoke, which
        // rethrows on the calling thread — so anything that escapes here re-enters
        // RtaConnection.RunAsync above the socket and restarts the silent rotate-and-lose loop.
        // Every persistence outcome is therefore absorbed and reported, never thrown. Keep this
        // routed through XboxRtaTokenPersistence; a raw SettingsStore.Save here is the bug.
        _rtaAuth.RefreshTokenUpdated += token => RunOnUi(() =>
            ApplyRtaTokenSaveResult(
                token, XboxRtaTokenPersistence.TryPersistRotatedToken(_settings, token)));
        _rtaConnection = new RtaConnection(
            _rtaAuth.GetAuthHeaderAsync, invalidateAuth: _rtaAuth.InvalidateAuthHeader,
            socketFactory: AchievementSocketFactory,
            // Review XBX-11 (26 Sept 2026): the socket itself is free, but every Connected
            // reconciles each active title through OpenXBL, so a socket that handshakes and
            // then dies used to reset the ladder and pay that reconcile every 5 s. The
            // presence socket's U-BACKOFF rule now applies here too.
            options: RtaConnectionOptions.Default with { MinimumStableUptime = TimeSpan.FromSeconds(60) });
        _rtaWatcher = new XboxRtaWatcher(_rtaConnection, _client!, _cache!, _settings.XboxXuid!,
            utcNow: AchievementNow);

        // Same funnel as the polling watcher: toasts, history, rows.
        _rtaWatcher.AchievementUnlocked += (titleId, def, at) =>
            RunOnUi(() => OnAchievementUnlocked(titleId, def, at));
        _rtaWatcher.StateRefreshed += s => RunOnUi(() => OnStateRefreshed(s));
        // RTA V2: cache-accepted progress pushes update the open row live.
        _rtaWatcher.ProgressUpdated += update => RunOnUi(() => OnRtaProgress(update));
        _rtaWatcher.CoverageChanged += titleId => RunOnUi(() => OnRtaCoverageChanged(titleId));

        var watcher = _rtaWatcher;
        var conn = _rtaConnection;
        // 0.52.32: bind the resubscribe to THIS connection cycle. Without the token these
        // kept sending after a reconfigure had torn the socket down, and every Settings
        // save logged "The real-time connection is not open." twice.
        _rtaConnection.Connected += () => ObserveRta(watcher.HandleConnectedAsync(conn.CycleToken));
        _rtaConnection.Disconnected += _ => watcher.HandleDisconnected();
        _rtaConnection.EventReceived += (subId, payload) =>
            ObserveRta(watcher.HandleEventAsync(subId, payload));
        // The service's own "data may have been lost" signal repairs state immediately
        // instead of waiting for the next reconnect or poll (adopted 8 Aug 2026).
        _rtaConnection.ResyncRequested += () => ObserveRta(watcher.HandleResyncAsync());

        // Per-title presence push on THIS socket's deterministic sign-in (0.52.24,
        // probe-proven the same evening): recent titles get instant start/stop events
        // regardless of the account-wide channel's server-side lottery. Purely
        // additive — every event is one poke into the ordinary confirm path.
        var cache = _cache!;
        var xuid = _settings.XboxXuid!;
        _titlePresence = new XboxTitlePresenceRta(_rtaConnection, xuid,
            () => cache.GetXboxGames(xuid)
                .OrderByDescending(g => g.LastPlayed ?? DateTimeOffset.MinValue)
                .Select(g => g.TitleId)
                .ToList());
        var titlePresence = _titlePresence;
        _titlePresence.PokeRequested += () => _watcher?.RequestPresencePoll();
        _rtaConnection.Connected += () => ObserveRta(titlePresence.HandleConnectedAsync(conn.CycleToken));
        _rtaConnection.Disconnected += _ => titlePresence.HandleDisconnected();
        _rtaConnection.EventReceived += (subId, payload) =>
            titlePresence.HandleEvent(subId, payload);
        _watcher!.PresenceChanged += p => ObserveRta(titlePresence.NotifyPresenceAsync(p));
        // The amber reconnect reminder (plan decision 4) reuses the Xbox connection
        // banner the OpenXBL auth path already shows; polling continues untouched.
        _rtaConnection.AuthRequired += message => RunOnUi(() => ConnectionAlert = message);
        // The existing 1/min presence poll drives the subscription set (decision 1).
        _watcher!.PresenceChanged += p => ObserveRta(watcher.NotifyPresenceAsync(p));
        // Review XBX-19, owner decision D8 (26 Sept 2026): pausing auto-sync stops OpenXBL
        // traffic, not real-time unlocks. A paused watcher polls no presence, so the RTA
        // watcher used to learn no titles at all while the tooltip still said "connected".
        // The per-title presence pushes (free, on this socket's own sign-in) now tell it which
        // games run, and its OpenXBL catch-ups are off. A game already running when the pause
        // began joins at its next start or stop.
        watcher.ReconcileSuspended = IsAutoSyncPaused;
        if (IsAutoSyncPaused)
        {
            var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            titlePresence.TransitionObserved += (started, titleId) =>
            {
                XboxPresence presence;
                lock (running)
                {
                    if (started) running.Add(titleId);
                    else running.Remove(titleId);
                    presence = new XboxPresence(true,
                        [.. running.Select(id => new XboxActiveTitle(id, null, null))]);
                }
                ObserveRta(watcher.NotifyPresenceAsync(presence));
            };
        }
        _rtaConnection.Start();
    }

    /// <summary>
    /// RTA V2: a live progress push for the currently open game's list updates that
    /// row in place (the observable progress fields re-derive the bar and text). The
    /// cache was already updated before the event fired, so a closed list simply shows
    /// the new value next time it loads.
    /// </summary>
    private void OnRtaProgress(XboxRtaProgressUpdate update)
    {
        if (SelectedGame?.TitleId.Equals(update.TitleId, StringComparison.OrdinalIgnoreCase) != true)
            return;
        var stateKey = $"{update.Scid}:{update.AchievementId}";
        var row = Achievements.FirstOrDefault(a =>
            a.StateKey.Equals(stateKey, StringComparison.OrdinalIgnoreCase));
        if (row is null || row.Unlocked) return;
        if (update.Kind is not null) row.ProgressKind = update.Kind;   // 0.54.50: the pair's rule travels with it
        row.ProgressCurrent = update.Current;
        row.ProgressTarget = update.Target;
        // The baseline stays where the session set it, so the gained slice grows;
        // Observe only fills a gap (first sight / after a manual reset).
        row.ProgressBaseline = _progressBaselines.Observe(
            update.TitleId, stateKey, update.Current);
    }

    /// <summary>
    /// RTA-2: the newest rotated refresh token while it exists ONLY in memory, or null when disk
    /// is current. The session is unaffected — the token is valid — but a restart before it lands
    /// costs a reconnect, so the banner stays up and the retry hooks keep trying.
    /// </summary>
    /// <remarks>
    /// 0.51.62: this was a bare <c>bool</c>, and independent review found that a flag cannot say
    /// WHICH token is pending. <c>ReconfigureAsync</c> assigns a freshly loaded <c>_settings</c>
    /// before <c>DisposeRtaAsync</c> runs the retry, so the retry re-saved an object holding the
    /// OLD token, reported success and cleared the banner — losing the good token and the warning
    /// in one step. Holding the token itself makes a retry independent of which settings instance
    /// is current, and it re-runs the DPAPI protect, so it cannot report success without storing.
    /// </remarks>
    private string? _pendingRtaRefreshToken;

    private void ApplyRtaTokenSaveResult(string token, bool persisted)
    {
        _pendingRtaRefreshToken = persisted ? null : token;
        // One shared banner, several writers: yield to a foreign alert and clear only our own.
        ConnectionAlert = XboxRtaTokenPersistence.NextAlert(ConnectionAlert, persisted);
    }

    /// <summary>
    /// Retry hook for a token that has not reached disk (owner decision, option 3). Re-runs the
    /// whole operation — protect and save — against the CURRENT settings object, so a settings
    /// reload between the failure and the retry cannot make it persist the wrong token.
    /// </summary>
    private void RetryPendingRtaTokenSave()
    {
        if (_pendingRtaRefreshToken is not { } token) return;
        ApplyRtaTokenSaveResult(
            token, XboxRtaTokenPersistence.TryPersistRotatedToken(_settings, token));
    }

    private async Task DisposeRtaAsync()
    {
        // First (XBX-13): a group fetch still refreshing the sign-in finishes, and its rotated
        // token is saved, before the retry below and before any new sign-in reads settings.
        await EndGroupFetchesAsync();
        // The last chance to persist a rotated token before the process ends — the case that
        // otherwise costs a reconnect. Worst case ~200 ms (three attempts, 100 ms apart), well
        // inside MainWindow's three-second bounded cleanup.
        RetryPendingRtaTokenSave();
        if (_rtaConnection is not null)
        {
            await _rtaConnection.DisposeAsync();
            _rtaConnection = null;
        }
        _groupSource = null; // dies with the sign-in it is authorised by
        _rtaAuth?.Dispose();
        _rtaAuth = null;
        _rtaWatcher = null;
        _titlePresence = null; // its subscriptions die with the connection above
        if (_presenceRta is not null)
        {
            // Disposes its connection too; the watcher seam reads unhealthy at once.
            await _presenceRta.DisposeAsync();
            _presenceRta = null;
            _presenceRtaConnection = null;
        }
    }

    /// <summary>Fire-and-forget guard for RTA handlers: a faulted dispatch lands in
    /// diagnostics instead of crashing the process from an event thread.</summary>
    private static void ObserveRta(Task task) => _ = task.ContinueWith(
        static t => DiagnosticLog.Current.WriteException(
            "Xbox", "Rta.Dispatch", t.Exception!, severity: "Warning"),
        CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

    [RelayCommand]
    private Task RefreshLibrary()
    {
        // Owner gesture (26 July 2026 rule): manual Sync folds the "new progress"
        // highlights; automatic syncs and RTA pushes never do.
        _progressBaselines.Reset();
        RestampProgressBaselines();
        return LoadLibraryAsync();
    }

    [RelayCommand]
    private Task RefreshGame()
    {
        if (SelectedGame is { } game)
        {
            _progressBaselines.ResetGame(game.TitleId);
            RestampProgressBaselines();
        }
        return LoadAchievementsAsync(SelectedGame, forceRefresh: true);
    }

    // ---- The DLC sorter, Xbox stage (0.54.52; the Steam stage is 0.54.42–0.54.48) ----

    /// <summary>Test seam: the sorter window. Checks never open it.</summary>
    internal Func<DlcSortViewModel, bool> DlcSortPresenter { get; set; } = Views.DlcSortWindow.Prompt;

    /// <summary>
    /// Test seam: the Steam store's search by name (keyless), for a title the owner's Steam
    /// library does not hold. Null when the store did not answer.
    /// </summary>
    internal Func<string, Task<IReadOnlyList<SteamSearchHit>?>> SteamStoreSearch { get; set; } =
        term => new SteamStoreCatalog(App.Http).SearchAsync(term);

    /// <summary>
    /// The sorter's store half. The main view model hands over its own instance so both
    /// panes share one set of answers; a pane built alone (the checks) has its own.
    /// </summary>
    internal DlcStoreLookup DlcStore { get; set; } = new();

    private bool _dlcSortOpen;

    // Title id → its Steam twin's app id, or null for a title that has none (the library
    // does not hold it and the store's search found no unique match). A search that did not
    // ANSWER is not remembered, so the next opening asks again.
    private readonly Dictionary<string, uint?> _steamTwins = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The shared group-header menu's "Sort into DLC groups…": this group's rows.</summary>
    [RelayCommand]
    private Task SortDlcGroups(string? groupHeader) => SortDlcAsync(SelectedGame, groupHeader, automatic: false);

    /// <summary>Game-row right-click (routed here by the main view model): everything in the title without a confirmed name.</summary>
    internal Task SortGameDlcAsync(XboxGameItemViewModel game)
    {
        ArgumentNullException.ThrowIfNull(game);
        if (!ReferenceEquals(SelectedGame, game)) SelectedGame = game;
        return SortDlcAsync(game, null, automatic: false);
    }

    /// <summary>
    /// Opens the sorter for a title: chooses the rows (<see cref="DlcSorter.Scope"/>), finds the
    /// title's Steam twin, asks the shared lookup for the twin's DLC list and the proposal, shows
    /// it, and applies what the user confirmed. The Xbox mirror of the Steam pane's
    /// <c>SortDlcAsync</c>, with two differences: the store is asked about the TWIN, and the
    /// launch split's computed headers map onto the unbatched rows they show.
    /// </summary>
    /// <param name="automatic">
    /// True for the once-per-batch offer on opening a title with a fresh batch: silent when there
    /// is nothing to sort, and never stacked on a sorter already open.
    /// </param>
    internal async Task SortDlcAsync(XboxGameItemViewModel? game, string? groupHeader, bool automatic)
    {
        if (game is null || _cache is not { } cache || _settings.XboxXuid is not { } account) return;
        if (_dlcSortOpen)
        {
            if (!automatic) StatusMessage = "The DLC sorter is already open, or still looking up the store.";
            return;
        }
        var snapshot = cache.TryLoadXboxSnapshot(account, game.TitleId);
        if (snapshot is null || snapshot.Defs.Count == 0)
        {
            if (!automatic) StatusMessage = $"{game.Name}: no achievement list is cached yet — open the game once, then try again.";
            return;
        }
        var batches = cache.GetXboxContentBatches(account, game.TitleId);
        var stamps = cache.GetXboxDefBatchIds(account, game.TitleId);
        var allKeys = snapshot.Defs.Select(d => $"{d.Scid}:{d.Id}").ToList();
        // The launch split's two headers are computed per open, not batches (XboxLaunchBoundary).
        // Where the split exists, "Base game" is the launch set's unbatched rows and "Added
        // after launch" the rest's, each header covering exactly the rows it draws; without a
        // split, "Base game" is the unbatched remainder, as on Steam, and the other header
        // draws nothing. Both reach the sorter as its "Base game" scope over those keys.
        var header = groupHeader;
        if (groupHeader is { Length: > 0 } &&
            (groupHeader.Equals(XboxLaunchBoundary.PostLaunchLabel, StringComparison.Ordinal) ||
             groupHeader.Equals(XboxLaunchBoundary.BaseLabel, StringComparison.Ordinal)))
        {
            var launchSet = XboxLaunchBoundary.LaunchSet(snapshot.Defs);
            var postLaunch = groupHeader.Equals(XboxLaunchBoundary.PostLaunchLabel, StringComparison.Ordinal);
            if (launchSet is not null)
                allKeys = [.. snapshot.Defs.Where(d => launchSet.Contains(d.Id) != postLaunch).Select(d => $"{d.Scid}:{d.Id}")];
            else if (postLaunch)
                allKeys = [];
            header = DlcSorter.BaseGameHeader;
        }
        var scope = DlcSorter.Scope(header, batches, stamps, allKeys, wholeGame: !automatic && groupHeader is null);
        if (scope is null)
        {
            if (!automatic)
            {
                StatusMessage = groupHeader is { Length: > 0 }
                    ? $"{game.Name}: nothing to sort in that group."
                    : $"{game.Name}: every achievement is already in a named group. Right-click a group header to sort it anyway.";
            }
            return;
        }

        _dlcSortOpen = true;
        var previousStatus = StatusMessage;
        try
        {
            var wanted = scope.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
            // The locked text stands in for a row whose description is withheld until unlock.
            static DlcSortRow ToRow(XboxAchievementDef d) => new($"{d.Scid}:{d.Id}",
                d.Name.Length > 0 ? d.Name : d.Id,
                d.Description.Length > 0 ? d.Description : d.LockedDescription);
            var rows = snapshot.Defs.Where(d => wanted.Contains($"{d.Scid}:{d.Id}")).Select(ToRow).ToList();
            var shown = new HashSet<string>(wanted, StringComparer.OrdinalIgnoreCase);
            foreach (var group in scope.Existing) shown.UnionWith(group.Keys);
            var allRows = snapshot.Defs.Where(d => shown.Contains($"{d.Scid}:{d.Id}")).Select(ToRow).ToList();

            StatusMessage = $"Looking for {game.Name} on the Steam store…";
            var (answered, twin) = await FindSteamTwinAsync(game);
            if (!answered)
            {
                StatusMessage = $"{game.Name}: the Steam store did not answer, so the sorter did not open. Try again in a minute.";
                return;
            }
            IReadOnlyList<StoreDlc> store = [];
            string intro;
            if (twin is { } appId)
            {
                StatusMessage = $"Looking up {game.Name}'s DLC on the Steam store…";
                var list = await DlcStore.ListAsync(appId, "Xbox");
                if (list is null)
                {
                    StatusMessage = $"{game.Name}: the Steam store did not answer, so the sorter did not open. Try again in a minute.";
                    return;
                }
                store = list;
                intro = store.Count == 0
                    ? scope.Intro + " The Steam store lists no DLC for this game, so there is nothing to suggest; you can still name groups yourself."
                    : scope.Intro;
            }
            else
            {
                // His decision (8 September 2026): open anyway, with nothing to suggest.
                intro = scope.Intro + " No Steam listing was found for this game, so there is nothing to suggest; you can still name groups yourself and order them with the arrows.";
            }
            var plan = await DlcStore.PlanAsync(rows, store, game.Name, scope, "Xbox");
            var viewModel = new DlcSortViewModel(game.Name, intro, plan, allRows, offersDontAsk: automatic, existing: scope.Existing);
            StatusMessage = previousStatus;
            if (!DlcSortPresenter(viewModel))
            {
                // X and Not now postpone; only "Don't ask for this game" settles the offer.
                if (viewModel.DontAskAgain && await Task.Run(() => cache.SettleXboxSortOffers(account, game.TitleId)))
                    StatusMessage = $"{game.Name}: the sorter will not open by itself for this game again; the right-click menus still reach it.";
                return;
            }
            var groups = viewModel.Plan();
            var applied = await Task.Run(() => cache.ApplyXboxSortPlan(account, game.TitleId, groups));
            game.HasUnseenContentBatch = false;
            if (applied)
            {
                StatusMessage = groups.Count == 1
                    ? $"{game.Name}: 1 group applied."
                    : $"{game.Name}: {groups.Count} groups applied.";
                if (ReferenceEquals(SelectedGame, game)) _ = LoadAchievementsAsync(game);
            }
        }
        finally
        {
            _dlcSortOpen = false;
        }
    }

    /// <summary>
    /// The title's Steam twin for the session: the owner's own Steam library by unique name
    /// first (free, and his), else the store's search by name (<see cref="SteamSibling"/>). A
    /// twin found, or a search that answered with none, is remembered; a search that did not
    /// answer is reported as such and not remembered.
    /// </summary>
    private async Task<(bool Answered, uint? Twin)> FindSteamTwinAsync(XboxGameItemViewModel game)
    {
        if (_steamTwins.TryGetValue(game.TitleId, out var known)) return (true, known);
        uint? twin = null;
        if (_cache is { } cache && _settings.SteamId64 is { Length: > 0 } steamAccount)
            twin = SteamSibling.FindInLibrary(game.Name, await Task.Run(() => cache.GetOwnedGames(steamAccount)));
        if (twin is null)
        {
            var hits = await SteamStoreSearch(game.Name);
            if (hits is null)
            {
                DiagnosticLog.Current.WriteNote("Xbox", "Store.Search",
                    "The Steam store's search did not answer, so the sorter did not open; the next opening asks again.",
                    severity: "Warning");
                return (false, null);
            }
            twin = SteamSibling.PickFromSearch(game.Name, hits);
        }
        _steamTwins[game.TitleId] = twin;
        return (true, twin);
    }

    /// <summary>
    /// The pane's "Game recap" button (0.54.37): title id and name go to the main view
    /// model, which builds and presents the card. Null in the checks.
    /// </summary>
    internal Action<string, string>? GameRecapRequested { get; set; }

    [RelayCommand]
    private void ShowGameRecap()
    {
        if (SelectedGame is { } game) GameRecapRequested?.Invoke(game.TitleId, game.Name);
    }

    /// <summary>Folds the open rows' highlights after a manual baseline reset.</summary>
    private void RestampProgressBaselines()
    {
        if (SelectedGame is not { } game) return;
        foreach (var row in Achievements)
        {
            if (row.ProgressCurrent is { } current)
                row.ProgressBaseline = _progressBaselines.Observe(game.TitleId, row.StateKey, current);
        }
    }

    [RelayCommand]
    private void SetFilter(string mode) => FilterMode = mode;

    /// <summary>Shared by the view predicate and the loaded-count message (0.45.21).</summary>
    private bool IsGameVisible(XboxGameItemViewModel game)
    {
        if (ShowOnlyAchievementGames && game.HasNoAchievements) return false;
        if (HideInactiveTitles && game.IsInactive) return false;
        return string.IsNullOrWhiteSpace(SearchText) ||
               game.Name.Contains(SearchText, StringComparison.OrdinalIgnoreCase);
    }

    [RelayCommand]
    private void ClearAchievementSearch() => AchievementSearchText = "";

    [RelayCommand]
    private void ClearLibrarySearch() => SearchText = "";

    /// <summary>Owner request (30 July 2026): the pane had no way back to its
    /// placeholder. Null rides the same load path as selection, so the open
    /// rows clear and any in-flight foreground load is cancelled.</summary>
    [RelayCommand]
    private void ClearSelectedGame() => SelectedGame = null;

    /// <summary>
    /// The status line for "no game selected": the tracked running title's real
    /// cadence when presence holds one (mirroring OnRtaCoverageChanged), else
    /// the loaded-library summary.
    /// </summary>
    private string NeutralStatusLine() =>
        _activeTitleId is { } active && _activeTitleName is { Length: > 0 } name
            ? XboxPollStatus.Line(name, _settings.XboxPollIntervalSeconds,
                IsRtaCovering(active), _watcherOptions.RtaCoveredAchievementInterval,
                _activeTitleCount,
                (int)_watcherOptions.MinimumAchievementInterval.TotalSeconds)
            : LoadedSummaryLine();

    // The loaded count reflects what the list actually shows: with the
    // no-achievement/inactive filters on, counting every cached title-history
    // row reads as wrong (owner-reported: "Loaded 995" vs ~796 real games).
    // Counted against the backing list — enumerating a live-shaped view
    // mid-rebuild can return 0 rows (Steam incident, 23 July 2026).
    private string LoadedSummaryLine()
    {
        var visible = Games.Count(IsGameVisible);
        return visible < Games.Count
            ? $"Loaded {visible} Xbox titles ({Games.Count - visible} hidden by your filters)."
            : $"Loaded {visible} Xbox titles (games you've played on this account).";
    }

    /// <summary>Test seam: checks must never open the modal rename dialog.</summary>
    internal Func<string, string, string?> RenameGroupDialog { get; set; }
        = (game, current) => Views.RenameGroupWindow.Prompt(game, current, suggestion: null);

    /// <summary>
    /// Header right-click (Phase 3c): only BATCHES rename — the launch split is
    /// computed per open and has nothing durable to write a label onto.
    /// </summary>
    [RelayCommand]
    private void RenameContentGroup(string? groupHeader)
    {
        if (groupHeader is not { Length: > 0 } || SelectedGame is not { } game ||
            _cache is null || _settings.XboxXuid is null)
            return;
        var batches = _cache.GetXboxContentBatches(_settings.XboxXuid, game.TitleId);
        if (batches.Values.FirstOrDefault(b => b.DisplayLabel.Equals(
                groupHeader, StringComparison.Ordinal)) is not { } batch)
        {
            StatusMessage =
                "Only \"Title Update\" groups can be renamed: the launch split is computed, not stored.";
            return;
        }
        if (RenameGroupDialog(game.Name, batch.Label) is not { } newLabel) return;
        _cache.RenameXboxContentBatch(_settings.XboxXuid, game.TitleId, batch.BatchId, newLabel);
        _ = LoadAchievementsAsync(game); // repaint under the owner's label
    }

    /// <summary>The library row's name for a title id, for the batch toast
    /// (null when the library has not loaded that far — the toast falls back
    /// to generic wording rather than showing a raw title id).</summary>
    internal string? FindGameName(string titleId) =>
        Games.FirstOrDefault(g => g.TitleId.Equals(titleId, StringComparison.OrdinalIgnoreCase))?.Name;

    /// <summary>Toast click: show this Xbox title (mirrors ViewRunningGame's shape).</summary>
    internal Task ShowGameByTitleId(string titleId)
    {
        if (Games.FirstOrDefault(g =>
                g.TitleId.Equals(titleId, StringComparison.OrdinalIgnoreCase)) is not { } game)
            return Task.CompletedTask;
        SearchText = "";
        // STM-12's Xbox twin: the toast for the game already open opens the pending sorter offer.
        if (ReferenceEquals(SelectedGame, game)) return OfferPendingDlcSortAsync(game);
        SelectedGame = game;
        return Task.CompletedTask;
    }

    private async Task OfferPendingDlcSortAsync(XboxGameItemViewModel game)
    {
        if (_cache is not { } cache || _settings.XboxXuid is not { } account) return;
        var pending = await Task.Run(() => cache.HasPendingXboxSortOffer(account, game.TitleId));
        if (pending && ReferenceEquals(SelectedGame, game)) await SortDlcAsync(game, null, automatic: true);
    }

    [RelayCommand]
    private void ViewRunningGame()
    {
        var game = Games.FirstOrDefault(g =>
            g.TitleId.Equals(_activeTitleId, StringComparison.OrdinalIgnoreCase));
        if (game is null)
        {
            StatusMessage = "The active Xbox game is not present in the synced library yet. Use Sync and try again.";
            return;
        }

        SearchText = "";
        SelectedGame = game;
    }

    private async Task LoadLibraryAsync()
    {
        if (_client is null || _cache is null)
        {
            _foregroundLoad.CancelCurrent();
            IsBusy = false;
            return;
        }

        // The PSN owner-crash of 1 August 2026, mirrored here before it fires: a plain
        // Save of a CHANGED key nulls XboxXuid on the SHARED settings instance until
        // Test & Save re-identifies the account, and until the reconfigure lands this
        // pane still holds a live client. A null inside a cache query is a dispatcher
        // death. Capture once; the locals below survive a mid-await mutation.
        if (_settings.XboxXuid is not { } accountId)
        {
            _foregroundLoad.CancelCurrent();
            IsBusy = false;
            StatusMessage = "Xbox key saved but not validated: open Settings and use Test & Save to finish connecting.";
            return;
        }

        // Cached library first so the tab is instantly browsable offline.
        ReplaceGames(_cache.GetXboxGames(accountId));

        using var operation = _foregroundLoad.Begin();
        IsBusy = true;
        _busyStatusBase = "Syncing Xbox title history…";
        StatusMessage = _busyStatusBase;
        var perf = System.Diagnostics.Stopwatch.StartNew();
        // 0.55.9 (owner request queued 14 August 2026): the span above is timed as a whole, so
        // a slow sync could only be blamed on the history walk by elimination. One Info entry
        // now names each stage. Written from the finally, so a sync that FAILS slowly still
        // says where the time went.
        var stages = new StageTimings();
        var finished = false;
        try
        {
            var live = await _client.GetTitleHistoryAsync(operation.Token);
            stages.Mark($"history [{live.Count} titles]");
            if (!operation.IsCurrent) return;
            // Batch persistence runs off the dispatcher (M-09); awaiting the hop preserves
            // the write -> re-read ordering below.
            await Task.Run(() =>
            {
                _cache.UpsertXboxGames(accountId, live);
                // Membership marking is only valid here: GetTitleHistoryAsync consumed every
                // continuation token, so this is the complete title history (M-11).
                _cache.MarkXboxLibraryMembership(accountId, live.Select(g => g.TitleId));
            });
            stages.Mark("persist");
            if (!operation.IsCurrent) return;
            await FetchPlaytimesAsync(accountId, live, operation.Token);
            stages.Mark("playtimes");
            if (!operation.IsCurrent) return;
            ReplaceGames(_cache.GetXboxGames(accountId));
            _ = BackfillMissingArtAsync();   // once per install, after the rows exist (0.54.32)
            StartMythicCheck(accountId);     // once per run, after the rows exist (0.55.96)
            LibrarySynced?.Invoke();         // the recap cards re-render from these rows (0.54.33)
            stages.Mark("rows");
            await RefreshAccountSummaryAsync(operation.Token);
            stages.Mark("account");
            finished = true;
            if (!operation.IsCurrent) return;
            MarkAccountRefreshed();
            StatusMessage = LoadedSummaryLine();
            DiagnosticLog.Current.WritePerf("Xbox", "Library.Sync", perf.Elapsed, $"{Games.Count} titles");
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested)
        {
        }
        catch (XboxApiException ex)
        {
            DiagnosticLog.Current.WriteException("Xbox", "Library.Sync", ex);
            if (operation.IsCurrent) StatusMessage = Games.Count > 0
                ? $"{ex.Message} Showing cached Xbox library."
                : ex.Message;
        }
        finally
        {
            // The stage that was running when the sync failed, was cancelled or was superseded:
            // without this a history walk that times out after 30 s would log no stage at all.
            if (!finished) stages.Mark("then stopped after");
            DiagnosticLog.Current.WritePerf("Xbox", "Library.Sync.Stages", perf.Elapsed, stages.Detail);
            if (operation.IsCurrent)
            {
                IsBusy = false;
                _busyStatusBase = null;
            }
        }
    }

    /// <summary>
    /// Bulk MinutesPlayed fetch after a successful title-history sync (owner
    /// request, 25 July 2026). One stats request covers the whole library.
    /// Playtime is optional garnish: any failure logs a warning and the sync
    /// stays successful — cached hours simply keep their last values.
    /// </summary>
    private async Task FetchPlaytimesAsync(string accountId, IReadOnlyList<XboxGame> live, CancellationToken ct)
    {
        if (_client is null || _cache is null) return;
        try
        {
            var minutes = await _client.GetPlaytimeMinutesAsync(
                accountId, live.Select(g => g.TitleId).ToList(), ct);
            if (minutes.Count > 0)
                await Task.Run(() => _cache.UpdateXboxPlaytimes(accountId, minutes));
        }
        catch (XboxApiException ex)
        {
            DiagnosticLog.Current.WriteException(
                "Xbox", "Playtime.Fetch", ex, severity: "Warning");
        }
    }

    private async Task RefreshAccountSummaryAsync(CancellationToken ct = default)
    {
        if (_client is null) return;
        try
        {
            var account = await _client.GetAccountAsync(ct);
            Gamertag = account.Gamertag;
            Gamerscore = account.Gamerscore;
            _settings.XboxGamertag = account.Gamertag;
            _settings.XboxGamerscore = account.Gamerscore;
            SettingsStore.Save(_settings);
        }
        catch (XboxApiException ex)
        {
            // Keep the successful title-history sync if this optional call is rate-limited.
            DiagnosticLog.Current.WriteException(
                "Xbox", "AccountSummary.Refresh", ex, severity: "Warning");
        }
    }

    private void ReplaceGames(IReadOnlyList<XboxGame> games)
    {
        var unread = Games.ToDictionary(g => g.TitleId, g => g.UnreadUnlockCount,
            StringComparer.OrdinalIgnoreCase);
        var inactive = _cache is not null && _settings.XboxXuid is { } xuid
            ? _cache.GetInactiveXboxTitleIds(xuid)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unseenBatches = _cache is not null && _settings.XboxXuid is { } unseenXuid
            ? _cache.GetXboxTitlesWithUnseenBatches(unseenXuid)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unobtainable = _cache is not null && _settings.XboxXuid is { } flagsXuid
            ? _cache.GetXboxUnobtainableLockedCounts(flagsXuid)
            : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        // 0.55.29: the rows the server has marked Mythic-complete, one query for the list.
        var mythicTitles = _cache?.GetXboxMythicTitleIds(_settings.XboxXuid)
            ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Games.Clear();
        foreach (var game in games)
        {
            var item = new XboxGameItemViewModel(game);
            if (unread.TryGetValue(game.TitleId, out var count)) item.UnreadUnlockCount = count;
            item.IsInactive = inactive.Contains(game.TitleId);
            item.HasUnseenContentBatch = unseenBatches.Contains(game.TitleId);
            item.UnobtainableLockedCount =
                unobtainable.TryGetValue(game.TitleId, out var u) ? u : 0;
            item.HasMythic = mythicTitles.Contains(game.TitleId);
            Games.Add(item);
        }

        // The row may have arrived in THIS rebuild (a title-history sync is how a
        // differently-keyed title first appears), so reconcile now rather than waiting up to a
        // minute for the next presence tick. The re-report is what moves the recorder over.
        if (ReconcileUnmatchedSession())
            ActiveGameObserved?.Invoke(SessionKeyFor(_activeTitleId), _activeTitleName);
    }

    /// <summary>
    /// Reloads the library from the cache exactly as a paused auto-sync does. A checks seam:
    /// a title-history sync landing MID-SESSION is the path 0.54.12 reconciles on, and
    /// <see cref="ReconfigureAsync"/> cannot stand in for it because it clears presence first,
    /// which is precisely the state the reconciliation needs.
    /// </summary>
    internal void ReloadCachedLibraryForChecks() => LoadCachedLibraryWhilePaused();

    private void LoadCachedLibraryWhilePaused()
    {
        if (_settings.XboxXuid is not { } accountId) return;
        ReplaceGames(_cache!.GetXboxGames(accountId));
        StatusMessage = Games.Count > 0
            ? "Xbox auto-sync paused: showing the cached library. Manual Sync and Refresh still work."
            : "Xbox auto-sync paused: no cached Xbox library yet. Use Sync to load it manually.";
    }

    private async Task LoadAchievementsAsync(XboxGameItemViewModel? game, bool forceRefresh = false)
    {
        Achievements.Clear();
        UnlockedCount = 0;
        TotalCount = 0;
        CompletionPercent = 0;
        // XBX-21: a load that will read the new game's stored group keeps the Mythic filter
        // until that answer; every other exit here is final and falls back at once.
        SetMythicGroup(null, fallBack: game is null || _client is null || _cache is null
                                       || _settings.XboxXuid is null);
        if (game is null || _client is null || _cache is null)
        {
            var wasBusy = IsBusy;
            _foregroundLoad.CancelCurrent();
            IsBusy = false;
            // Owner-reported (31 July 2026): deselecting a game left its status line
            // standing until the next repaint. A deliberate deselect restores the
            // neutral line; a mid-operation coerced null must not stomp the
            // operation's own status (wasBusy), and an unconfigured pane keeps its
            // not-connected message (Games is empty there).
            if (game is null && !wasBusy && Games.Count > 0)
                StatusMessage = NeutralStatusLine();
            return;
        }

        // Same rule as LoadLibraryAsync: an unvalidated-key window must produce a
        // message, never a null account id inside a cache query (the 1 August 2026
        // PSN owner-crash class). Captured once; the chain below uses the local.
        if (_settings.XboxXuid is not { } accountId)
        {
            _foregroundLoad.CancelCurrent();
            IsBusy = false;
            StatusMessage = "Xbox key saved but not validated: open Settings and use Test & Save to finish connecting.";
            return;
        }

        using var operation = _foregroundLoad.Begin();
        IsBusy = true;
        // A superseded operation's finally deliberately skips cleanup, so the
        // previous operation's staged busy line must be reset here — the
        // cache-first path below stages none and must not inherit one.
        _busyStatusBase = null;
        var perf = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            // Cache-first: a previously viewed game costs zero API calls.
            // The service is only called for never-synced games, a cache that
            // is obviously incomplete (fewer defs than title history reports,
            // e.g. saved by an older app version), or an explicit Refresh.
            // The unlock watcher keeps the actively played game current.
            XboxSnapshot? snapshot = null;
            var fromCache = false;
            if (!forceRefresh)
            {
                snapshot = _cache.TryLoadXboxSnapshot(accountId, game.TitleId);
                // CR-18 (audit 2026-07 finding #4): the count test alone cannot see a degraded
                // cache, because since 0.48.16 ach_total means "at least N" after an incomplete
                // save — SaveXboxSnapshot raises it to MAX(ach_total, parsed count), deliberately,
                // since that raise is what arms the 360 truncation detector (gating it is REFUTED,
                // see the comment on that write). So a title whose history reported no total saved
                // 30 of its 50 definitions, ach_total became 30, and `30 < 30` was false forever:
                // the promise in the line below never happened and re-opening the game — the
                // obvious remedy — provably made no request. The persisted completeness flag is
                // the honest input, and it is already on the snapshot we just loaded.
                if (snapshot is not null && XboxAchievementTotal.NeedsRefetch(
                        snapshot.Defs.Count, game.AchievementTotal, snapshot.IsComplete,
                        _degradedRefetchedTitles.Contains(game.TitleId)))
                {
                    // verify-xbox-cache finding 3 (0.48.33): the flag-only reason re-fetches
                    // once per title per process (see NeedsRefetch's remarks) — the memo below
                    // is what stops a permanently-degraded title paying a metered request on
                    // every open. The count reason and explicit Refresh are unthrottled.
                    if (!snapshot.IsComplete) _degradedRefetchedTitles.Add(game.TitleId);
                    snapshot = null; // incomplete — re-fetch
                }
                fromCache = snapshot is not null;
            }

            if (snapshot is null)
            {
                _busyStatusBase = $"Loading Xbox achievements for {game.Name} from OpenXBL…";
                StatusMessage = _busyStatusBase;
                try
                {
                    snapshot = await _client.GetAchievementsAsync(
                        accountId, game.TitleId, game.AchievementTotal, operation.Token);
                    if (!operation.IsCurrent) return;
                    if (snapshot.Defs.Count > 0)
                    {
                        // Multi-row snapshot write off the dispatcher (M-09).
                        var toSave = snapshot;
                        await Task.Run(() => _cache.SaveXboxSnapshot(accountId, toSave));
                        if (!operation.IsCurrent) return;
                        MarkAchievementsRefreshed();
                    }
                    else if (_cache.TryLoadXboxSnapshot(accountId, game.TitleId) is
                             { } cached && XboxAchievementTotal.EmptyLiveContradicted(
                                 snapshot.Defs.Count, cached.Defs.Count))
                    {
                        // verify-xbox-cache finding 2 (30 July 2026, 0.48.32): an empty LIVE
                        // answer for a title whose cache holds definitions is an outage shape,
                        // not data — see EmptyLiveContradicted's remarks. Publishing it as a
                        // success blanked the pane, dropped the row to 0/N and stamped
                        // freshness, all while the cache sat intact (this method's own catch
                        // never ran, because nothing threw). Cached definitions veto the empty
                        // answer; the freshness stamp is withheld (0.48.13) so the cached age
                        // keeps climbing.
                        DiagnosticLog.Current.WriteException(
                            "Xbox", "Achievements.Load.EmptyContradictedByCache",
                            new XboxApiException(
                                $"OpenXBL answered {game.TitleId} with no achievements while " +
                                $"{cached.Defs.Count} definitions are cached; serving the cache."),
                            severity: "Warning");
                        snapshot = cached;
                        fromCache = true;
                    }
                    else
                    {
                        // A genuinely achievement-less title: nothing cached contradicts the
                        // empty answer, so it is data and the check counts as fresh.
                        MarkAchievementsRefreshed();
                    }
                }
                catch (XboxApiException ex)
                {
                    DiagnosticLog.Current.WriteException(
                        "Xbox", "Achievements.Load.CacheFallback", ex, severity: "Warning");
                    snapshot = _cache.TryLoadXboxSnapshot(accountId, game.TitleId)
                        ?? throw new XboxApiException(
                            "Could not load achievements from OpenXBL and nothing is cached for this game yet.");
                    fromCache = true;
                }
            }

            if (SelectedGame?.TitleId != game.TitleId) return; // user moved on

            // 0.55.28: the "Mythic" group data, off the pane's own path (nothing displays from
            // it yet; see StartGroupFetch). Runs after the snapshot so its stamp never precedes
            // the definitions it describes.
            StartGroupFetch(accountId, game.TitleId, live: !fromCache, snapshot.Groups);
            // 0.55.29: the header bar and the filter read the STORED group now; a fetch that
            // lands later re-applies through ApplyGroupReport.
            var storedGroup = await Task.Run(() => _cache.GetXboxBaseGameGroup(accountId, game.TitleId));
            if (!operation.IsCurrent) return;
            SetMythicGroup(storedGroup);

            // 0.54.52 (the sorter's Xbox stage): a fresh "Title Update" batch offers the sorter
            // once the list is painted — the Steam pane's rule since 0.54.42/0.54.44: a durable
            // per-batch state (v18), not the glow; X and Not now postpone it, so the title asks
            // again on its next open until Confirm, "Don't ask for this game", or a rename.
            var offerCache = _cache;
            var offerDlcSort = await Task.Run(() => offerCache.HasPendingXboxSortOffer(accountId, game.TitleId));
            if (!operation.IsCurrent) return;

            // Opening the game acknowledges its content batches: the durable
            // glow clears here, not on the toast (which can be missed).
            if (game.HasUnseenContentBatch && _settings.XboxXuid is { } seenXuid)
            {
                game.HasUnseenContentBatch = false;
                var seenCache = _cache;
                await Task.Run(() => seenCache.MarkXboxContentBatchesSeen(seenXuid, game.TitleId));
                if (!operation.IsCurrent) return;
            }

            // DLC separation Phase 4: an offline import attempt on EVERY open —
            // the 0.49.6 once-per-process throttle meant an attempt that ran
            // before the PSN sibling had grouped defs never retried, which is
            // exactly what the owner hit with Destiny (30 July 2026). The
            // import is cached-data-only and idempotent, so re-running is
            // cheap and only NULL-stamped rows can ever change.
            if (_settings.PsnAccountId is { Length: > 0 } psnAccount)
            {
                var cache = _cache;
                await Task.Run(() => ContentGroupImport.ImportForXbox(
                    cache, accountId, game.TitleId, game.Name, psnAccount));
                if (!operation.IsCurrent) return;
            }

            // DLC separation Phases 2+3: the launch/post-launch split is computed
            // from the defs every time (display-only, self-heals as defs change),
            // while dated delta batches come from the cache stamps the save sink
            // wrote. A batch stamp beats the launch split for its rows; anything
            // unmatched while grouped is base; no signal at all renders flat.
            var launchSet = XboxLaunchBoundary.LaunchSet(snapshot.Defs);
            var batchIds = _cache.GetXboxDefBatchIds(accountId, game.TitleId);
            var batches = batchIds.Count > 0
                ? _cache.GetXboxContentBatches(accountId, game.TitleId)
                : new Dictionary<long, ContentBatch>();
            ApplyContentGrouping(launchSet is not null || batchIds.Count > 0);

            PaintTimer.LogWhenLaidOut("Xbox", snapshot.Defs.Count);   // 0.54.53: add-to-laid-out, in the log
            foreach (var item in BuildItems(accountId, snapshot, game.Name, launchSet, batchIds, batches))
                Achievements.Add(item);
            RecalculateCounts();
            // A truncated (earned-only) Xbox 360 list must not shrink the
            // known total from title history — and CR-10's rule applies to the unlocked side
            // too (verify-xbox-cache findings 2+3, 0.48.33): the pane may honestly render a
            // degraded response's fewer rows, but the library row must never move backwards
            // because of it. OnStateRefreshed merges the same way in both of its writes (its
            // open-pane write was raw until 0.55.80, code review XBX-07).
            game.SetCounts(Math.Max(UnlockedCount, game.AchievementUnlocked),
                Math.Max(TotalCount, game.AchievementTotal));
            // CR-12 §8.5c: same mirror as OnStateRefreshed. Without it, opening a degraded game
            // repaints the row from the cached snapshot and the '+' marker silently drops off
            // the one surface the owner is actually looking at.
            game.DefinitionsComplete = snapshot.IsComplete;
            TryRepairGamerscore(accountId, game, snapshot);
            TryCorrectInflatedTotal(game, snapshot);

            // Owner-reported 29 July 2026: this used to lead with "(cached 49 min ago — Refresh to
            // re-check)" even while the watcher was actively tracking the game, which reads as "not
            // syncing" and asks him to fix something the app is already doing. The cache age is now
            // the fallback for an UNWATCHED title only.
            string? cachedAge = null;
            if (fromCache)
            {
                var syncedAt = _cache.GetXboxLastSynced(accountId, game.TitleId);
                cachedAge = syncedAt is { } at ? DescribeAge(DateTimeOffset.UtcNow - at) : "";
            }
            var cacheNote = SnapshotStatusText.TrackingNote(
                IsRtaCovering(game.TitleId), PollSecondsFor(game.TitleId), cachedAge);

            // CR-12: the owner's only trace that this response could not be read in full. Paired
            // with the withheld freshness stamp, which makes the cached age keep climbing.
            var partialNote = SnapshotStatusText.PartialNote(snapshot.IsComplete);
            // 0.54.49: the legacy parser stamps scid "x360"; nothing else does.
            var legacyList = snapshot.Defs.Count > 0 &&
                snapshot.Defs[0].Scid.Equals("x360", StringComparison.OrdinalIgnoreCase);
            StatusMessage = snapshot.Defs.Count == 0
                ? $"{game.Name} has no Xbox achievements."
                : TotalCount < game.AchievementTotal
                    ? SnapshotStatusText.ShortListLine(game.Name, legacyList, TotalCount, UnlockedCount, game.AchievementTotal)
                    // The standard line drops the name/counts prefix (owner request,
                    // 8 Aug 2026 — they are on screen three times); only the state note
                    // remains, and a fresh live load may honestly show nothing.
                    : $"{cacheNote}{partialNote}".TrimStart();
            DiagnosticLog.Current.WritePerf("Xbox", "Achievements.Load", perf.Elapsed,
                $"{Achievements.Count} rows, cached={fromCache}");
            // The once-per-batch offer: the list is in, the batch is durable, the sorter can
            // name it. Fire-and-forget; the sorter guards against stacking.
            if (offerDlcSort) _ = SortDlcAsync(game, null, automatic: true);
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested)
        {
        }
        catch (XboxApiException ex)
        {
            DiagnosticLog.Current.WriteException("Xbox", "Achievements.Load", ex);
            if (operation.IsCurrent) StatusMessage = ex.Message;
        }
        finally
        {
            if (operation.IsCurrent)
            {
                IsBusy = false;
                _busyStatusBase = null;
                // XBX-21: a load that failed before reading the group still owes the fallback.
                if (_mythicGroup is null) SetMythicGroup(null);
            }
        }
    }

    private static string DescribeAge(TimeSpan age) => age switch
    {
        { TotalMinutes: < 2 } => "moments ago",
        { TotalHours: < 1 } => $"{(int)age.TotalMinutes} min ago",
        { TotalDays: < 1 } => $"{(int)age.TotalHours} h ago",
        _ => $"{(int)age.TotalDays} d ago",
    };

    /// <summary>
    /// Raises a library row's Gamerscore from richer achievement data just loaded.
    /// </summary>
    /// <remarks>
    /// The row's Gamerscore normally comes only from title history, and per-game Refresh
    /// never rewrote it — so a title-history response reporting zero Gamerscore (live-observed
    /// on Xbox 360 titles) used to stick until another full library sync happened to return
    /// good data, with Refresh visibly unable to help.
    ///
    /// Deliberately repair-only rather than replacing the service figure on every load: the
    /// service may legitimately count achievements outside this snapshot. The shared planner and
    /// both update layers only raise values, so a truncated Xbox 360 list cannot lower a correct
    /// total while a richer per-game result can repair zero or a smaller positive legacy value.
    /// </remarks>
    private void TryRepairGamerscore(string accountId, XboxGameItemViewModel row, XboxSnapshot snapshot)
    {
        if (_cache is null) return;

        var repair = XboxGamerscoreRepairPlanner.PlanRaise(
            row.ScoreEarned, row.ScoreTotal, snapshot);
        if (repair is not { } totals) return;

        if (row.RepairScore(totals.Earned, totals.Total))
        {
            _cache.RepairXboxGameScore(
                accountId, row.TitleId, totals.Earned, totals.Total);
        }
    }

    /// <summary>
    /// The one deliberate exception to the no-shrink rule (owner-found 22 July 2026,
    /// Murdered: Soul Suspect on Xbox 360: title history claims 49 achievements while
    /// exactly 48 exist worth the full 1000 G). When the viewed snapshot proves
    /// completion — every achievement earned, all of the title's Gamerscore accounted
    /// for — the inflated total corrects down to reality in the row and the cache; the
    /// upsert clamp keeps the stale service total from re-raising it on the next sync.
    /// </summary>
    private void TryCorrectInflatedTotal(XboxGameItemViewModel game, XboxSnapshot snapshot)
    {
        if (_cache is null || _settings.XboxXuid is null) return;
        // CR-12 (MF7). This is the ONE path that lowers ach_total permanently — CorrectXboxAchTotal
        // writes it down and the upsert clamp then stops any later sync raising it back — so it
        // must never act on a snapshot the app knows it could not read in full.
        //
        // This gate became load-bearing the moment 0.48.11 shipped: dropping an unreadable row
        // lowers snapshot.Defs.Count, which is exactly the input to ShouldCorrect's
        // `Defs.Count < claimedTotal` test, so a partial response could newly satisfy a gate that
        // a complete one would have failed. Narrow (it also needs the title to be provably 100%
        // and the dropped row to be worth 0 Gamerscore) but permanent and unrecoverable.
        //
        // The Murdered: Soul Suspect case this correction exists for is unaffected — its response
        // is clean, so the snapshot is complete and the correction still fires.
        if (!snapshot.IsComplete) return;
        if (!XboxCompletionCorrection.ShouldCorrect(
                snapshot, game.ScoreEarned, game.ScoreTotal, game.AchievementTotal)) return;
        if (_cache.CorrectXboxAchTotal(_settings.XboxXuid, game.TitleId, snapshot.Defs.Count))
            game.SetCounts(snapshot.Defs.Count, snapshot.Defs.Count);
    }

    private IEnumerable<AchievementItemViewModel> BuildItems(
        string accountId, XboxSnapshot snapshot, string gameName, IReadOnlySet<string>? launchSet,
        IReadOnlyDictionary<string, long> batchIds,
        IReadOnlyDictionary<long, ContentBatch> batches)
    {
        var grouped = launchSet is not null || batchIds.Count > 0;
        var pins = _cache?.GetXboxPins(accountId, snapshot.TitleId) ?? new HashSet<string>();
        var flags = _cache?.GetXboxFlags(accountId, snapshot.TitleId);
        foreach (var def in snapshot.Defs)
        {
            var stateKey = $"{def.Scid}:{def.Id}";
            snapshot.PlayerState.TryGetValue(stateKey, out var state);
            var unlocked = state?.Unlocked ?? false;

            // Precedence: dated batch stamp → launch split → base. Rank keeps
            // base 0, the launch split's remainder 1, then batches after it in
            // the order the owner left in the sorter (0.54.52, v19), else creation order.
            var groupName = "";
            var groupRank = 0;
            if (batchIds.TryGetValue(stateKey, out var batchId) &&
                batches.TryGetValue(batchId, out var batch))
            {
                groupName = batch.DisplayLabel;
                groupRank = 1 + (int)Math.Min(batch.Rank, int.MaxValue - 2);
            }
            else if (grouped)
            {
                var postLaunch = launchSet is not null && !launchSet.Contains(def.Id);
                groupName = postLaunch
                    ? XboxLaunchBoundary.PostLaunchLabel
                    : XboxLaunchBoundary.BaseLabel;
                groupRank = postLaunch ? 1 : 0;
            }
            // Xbox supplies a separate pre-unlock description; use it while locked.
            var description = unlocked
                ? def.Description
                : def.LockedDescription.Length > 0 ? def.LockedDescription : def.Description;

            // Auto-unpin, retroactive half (owner design 13 Aug 2026): an already-unlocked
            // pinned row is unpinned durably at load, not hidden by the filter.
            var isPinned = pins.Contains(stateKey);
            if (isPinned && unlocked)
            {
                _cache?.SetXboxPinned(accountId, snapshot.TitleId, stateKey, false);
                isPinned = false;
            }

            var item = new AchievementItemViewModel(
                def.Id, def.Name, description, def.Secret,
                def.IconUrl, def.IconUrl, def.RarityPercent,
                unlocked, state?.UnlockTime,
                state?.ProgressCurrent, state?.ProgressTarget,
                def.Gamerscore, isPinnable: true)
            {
                GameName = gameName,
                StateKey = stateKey,
                ProgressKind = state?.ProgressKind,
                ProgressBaseline = state?.ProgressCurrent is { } progressNow
                    ? _progressBaselines.Observe(snapshot.TitleId, stateKey, progressNow)
                    : null,
                IsPinned = isPinned,
                ShowHiddenName = _settings.XboxShowHiddenNames,
                ContentGroupName = groupName,
                ContentGroupRank = groupRank,
                // A locked secret row shows the teaser as its Description; the explicit
                // click-to-reveal shows the genuine text, which Xbox supplies up front.
                RevealedDescription = !unlocked && def.Secret && def.Description.Length > 0
                    ? def.Description
                    : null,
            };
            if (flags is not null && flags.TryGetValue(stateKey, out var rowFlags))
                item.ApplyFlags(rowFlags);
            yield return item;
        }
    }

    public void TogglePin(AchievementItemViewModel item)
    {
        if (!item.IsPinnable || item.StateKey.Length == 0 ||
            SelectedGame is null || _cache is null || _settings.XboxXuid is null)
            return;

        item.IsPinned = !item.IsPinned;
        _cache.SetXboxPinned(_settings.XboxXuid, SelectedGame.TitleId, item.StateKey, item.IsPinned);
    }

    public void ToggleFlag(AchievementItemViewModel item, string flag)
    {
        if (item.StateKey.Length == 0 ||
            SelectedGame is null || _cache is null || _settings.XboxXuid is null)
            return;

        var next = !item.HasFlag(flag);
        item.SetFlagState(flag, next);
        _cache.SetXboxFlag(_settings.XboxXuid, SelectedGame.TitleId, item.StateKey, flag, next);
        if (flag == AchievementFlags.Unobtainable && !item.Unlocked)
        {
            SelectedGame.UnobtainableLockedCount =
                Math.Max(0, SelectedGame.UnobtainableLockedCount + (next ? 1 : -1));
        }
    }

    public void AddUnreadUnlock(string titleId) =>
        Games.FirstOrDefault(g => g.TitleId.Equals(titleId, StringComparison.OrdinalIgnoreCase))
            ?.AddUnreadUnlock();

    private void RecalculateCounts()
    {
        TotalCount = Achievements.Count;
        UnlockedCount = Achievements.Count(a => a.Unlocked);
        CompletionPercent = TotalCount > 0 ? UnlockedCount * 100.0 / TotalCount : 0;
        GroupCountsVersion++;
    }

    /// <summary>Bumped when unlock state changes so group headers reconvert (0.50.1).</summary>
    [ObservableProperty]
    private int groupCountsVersion;

    /// <summary>
    /// Content-group header summary, computed over the FULL row set — never the
    /// filtered view, which would misreport under Locked/Unlocked/Pinned.
    /// </summary>
    public (string Text, bool Complete) GroupSummary(string groupName) =>
        ContentGroupSummary.Compose(Achievements
            .Where(a => a.ContentGroupName == groupName)
            .Select(a => (a.Unlocked, a.Gamerscore)));

    internal void OnPresenceChanged(XboxPresence presence)
    {
        MarkAccountRefreshed();
        RememberPresenceNames(presence);
        DiscoverUnlistedTitles(presence);
        AdvanceActiveTitleActivity(presence);
        // 0.54.35: among several active titles the primary is the newest CONFIRMED arrival, not
        // the first the service lists (XboxPrimaryTitle). Observed before the branch so an empty
        // read clears the selector too. Both notes below are for the log alone: a deferral is the
        // rule holding a newcomer back for one read, a change is the rule choosing between two.
        _lastPresence = presence;
        var previousPrimary = _activeTitleId;
        var chosen = _primary.Observe(presence.ActiveTitles);
        if (_primary.Deferred.Count > 0)
        {
            DiagnosticLog.Current.WriteNote("Xbox", "Presence.Primary",
                $"{string.Join(", ", _primary.Deferred)}: listed beside {chosen?.TitleId}; not primary "
                + $"until reported on {XboxPrimaryTitle.ConfirmReads} consecutive reads");
        }
        ApplyPrimary(presence, chosen, previousPrimary);
    }

    /// <summary>
    /// Everything downstream of the primary decision — banner, status line, toast gate, the
    /// "also listed as active" line and the session report — split out so the owner's pick
    /// (0.54.36) can re-run it against the last report without counting another read.
    /// </summary>
    private void ApplyPrimary(XboxPresence presence, XboxActiveTitle? chosen, string? previousPrimary)
    {
        if (chosen is not null)
        {
            var primary = chosen;
            var titleId = primary.TitleId;
            if (presence.ActiveTitles.Count > 1 && previousPrimary is not null
                && !titleId.Equals(previousPrimary, StringComparison.OrdinalIgnoreCase))
            {
                DiagnosticLog.Current.WriteNote("Xbox", "Presence.Primary",
                    _primary.PinnedId is { } pinned && pinned.Equals(titleId, StringComparison.OrdinalIgnoreCase)
                        ? $"{titleId} is now primary over {previousPrimary}: your choice, pinned while both are listed"
                        : $"{titleId} is now primary over {previousPrimary}: the newest confirmed arrival while both are listed");
            }
            _activeTitleId = titleId;
            _activeTitleDeviceType = primary.DeviceType;
            _activeTitleCount = presence.ActiveTitles.Count;
            var row = Games.FirstOrDefault(g =>
                g.TitleId.Equals(titleId, StringComparison.OrdinalIgnoreCase));
            // Cloud gaming reports the title BEFORE it fully launches with an
            // EMPTY (not null) name — owner-reported 31 July 2026, refined the
            // same evening: an UNRESOLVABLE name (service blank AND no cached
            // row) announces NOTHING — no banner, no tab dot, no toast — and
            // the one-shot toast gate is deliberately NOT consumed, so the
            // announcement fires the moment a later tick resolves the real
            // name. Tracking itself (polls, RTA subscription, bump-to-top)
            // continues regardless via _activeTitleId. (PSN is safe by
            // construction — its presence gate requires a non-blank name — and
            // Steam presence is numeric-only.)
            var name = !string.IsNullOrWhiteSpace(primary.Name) ? primary.Name
                : row?.Name is { Length: > 0 } cachedName ? cachedName
                : null;
            _activeTitleName = name;
            IsGameRunning = name is not null;
            if (name is null)
            {
                CurrentlyPlayingText = "";
                ActiveGameObserved?.Invoke(null, null);
                return;
            }
            var deviceLabel = XboxPresenceDeviceLabel.Format(primary.DeviceType);
            var device = deviceLabel is not null ? $" on {deviceLabel}" : "";
            CurrentlyPlayingText = $"Now playing: {name}{device}";
            // Honest cadence (candidate 5): while RTA covers this title the poll runs at
            // the stretched safety cadence, and the status line must say so. Coverage is
            // re-read each presence tick, so the line follows connect/drop within a tick.
            // CR-22b: the count and the floor both come from the watcher's own inputs — it divides
            // the budget between active titles, so quoting the bare configured interval understated
            // the real wait whenever more than one session was live.
            StatusMessage = XboxPollStatus.Line(name, _settings.XboxPollIntervalSeconds,
                IsRtaCovering(titleId), _watcherOptions.RtaCoveredAchievementInterval,
                presence.ActiveTitles.Count,
                (int)_watcherOptions.MinimumAchievementInterval.TotalSeconds,
                runningIsSelected: SelectedGame?.TitleId.Equals(
                    titleId, StringComparison.OrdinalIgnoreCase) == true);
            // Click-to-view toast on the first detection of a play session (owner
            // request, 25 July 2026). Primary title only, matching the banner.
            if (_nowPlayingGate.ShouldToast(titleId))
            {
                // Cache rung for the icon (folded in with the Steam name fix,
                // 26 July 2026): Configure() starts the presence watcher BEFORE
                // LoadLibraryAsync, so a title already running at app start is announced
                // while Games is still empty and the toast showed a blank tile. The NAME
                // never needed this — Xbox presence carries it — so only the icon falls
                // back to the cached tile, and only when a toast is actually firing.
                var iconUrl = row?.IconUrl ?? (_cache is not null && _settings.XboxXuid is { } xuid
                    ? _cache.GetXboxTitleIconUrl(xuid, titleId)
                    : null);
                NowPlayingToastPresenter(name,
                    deviceLabel is not null ? $"Xbox on {deviceLabel}" : "Xbox",
                    iconUrl, () => NowPlayingViewRequested?.Invoke());
            }
        }
        else
        {
            _nowPlayingGate.ShouldToast(null); // nothing playing: re-arm for the next session
            _activeTitleId = null;
            _activeTitleName = null;
            _activeTitleDeviceType = null;
            _activeTitleCount = 1;
            IsGameRunning = false;
            CurrentlyPlayingText = "";
            // Owner-reported 3 August 2026: this branch cleared everything EXCEPT the status
            // line, so the bar went on saying "Destiny active — real-time unlocks connected"
            // long after he had stopped. Only OUR line may be replaced — an outage warning,
            // an auth prompt or a sync summary must survive a game ending.
            if (XboxPollStatus.IsTrackingLine(StatusMessage)) StatusMessage = NeutralStatusLine();
        }

        UpdateAlsoActive();

        // Re-key BEFORE reporting, so the report below already carries the library id and the
        // recorder never sees two keys for one game (the 0.54.8 ordering, on the Xbox side).
        ReconcileUnmatchedSession();

        // The session recorder (0.50.8) observes every presence report; the
        // recorder itself is idempotent while the active title is unchanged.
        // (The unresolved-name branch above reported (null, null) and returned —
        // a session starts only once the game has a real name.)
        ActiveGameObserved?.Invoke(SessionKeyFor(_activeTitleId), _activeTitleName);
    }

    /// <summary>MainViewModel's session-recorder hook (0.50.8): (gameKey, name), nulls when idle.</summary>
    internal Action<string?, string?>? ActiveGameObserved { get; set; }

    /// <summary>The last presence report, so the owner's pick can re-run the primary decision against it.</summary>
    private XboxPresence? _lastPresence;

    /// <summary>The overlap the question toast was last shown for ("idA|idB", ordered): one overlap asks once.</summary>
    private string? _chooserOfferedFor;

    /// <summary>Test seam: the "which game are you playing?" toast (0.54.36) — the current primary,
    /// the other confirmed title, the primary's icon, and the choice callback (a title id).</summary>
    internal Action<XboxGameChoice, XboxGameChoice, string?, Action<string>> WhichGameToastPresenter { get; set; }
        = Views.NotificationWindow.ShowWhichGame;

    /// <summary>
    /// The banner's second line (0.54.36): the other confirmed active title, with the button that
    /// makes it the primary. Empty whenever there is nothing to choose between.
    /// </summary>
    [ObservableProperty]
    private bool hasAlsoActive;

    [ObservableProperty]
    private string alsoActiveText = "";

    [ObservableProperty]
    private string? alsoActiveTitleId;

    /// <summary>
    /// The owner's answer to "which game are you playing?" (0.54.36), from the toast or the banner
    /// line: pins the title as primary while both stay listed and re-runs everything downstream —
    /// banner, status line, session report — against the last presence report. Ignored once the
    /// overlap it would answer is over.
    /// </summary>
    [RelayCommand]
    private void ChooseRunningGame(string? titleId)
    {
        if (titleId is null || _lastPresence is not { } presence) return;
        var previousPrimary = _activeTitleId;
        var chosen = _primary.Pin(titleId);
        if (chosen is null) return;
        ApplyPrimary(presence, chosen, previousPrimary);
    }

    /// <summary>
    /// Keeps the "also listed as active" line in step with the selector and asks the question
    /// toast ONCE per overlap: on the first report where a second title is confirmed beside the
    /// primary — never on a one-read flap (an unconfirmed title is not an alternative) and never
    /// for a held record. The owner's pick swaps the two sides of the same overlap, so it does
    /// not ask again.
    /// </summary>
    private void UpdateAlsoActive()
    {
        var other = _primary.Alternatives.FirstOrDefault();
        if (other is null || _activeTitleId is not { } primaryId || _activeTitleName is not { } primaryName)
        {
            HasAlsoActive = false;
            AlsoActiveText = "";
            AlsoActiveTitleId = null;
            _chooserOfferedFor = null;
            return;
        }
        var otherName = !string.IsNullOrWhiteSpace(other.Name) ? other.Name
            : Games.FirstOrDefault(g => g.TitleId.Equals(other.TitleId, StringComparison.OrdinalIgnoreCase))?.Name
                ?? $"Title {other.TitleId}";
        AlsoActiveTitleId = other.TitleId;
        AlsoActiveText = $"Also listed as active: {otherName}";
        HasAlsoActive = true;

        var key = string.CompareOrdinal(primaryId, other.TitleId) < 0
            ? $"{primaryId}|{other.TitleId}"
            : $"{other.TitleId}|{primaryId}";
        if (string.Equals(key, _chooserOfferedFor, StringComparison.Ordinal)) return;
        _chooserOfferedFor = key;
        DiagnosticLog.Current.WriteNote("Xbox", "Presence.Primary",
            $"{primaryId} and {other.TitleId} are both confirmed active; asking which one is being played");
        var iconUrl = Games.FirstOrDefault(g => g.TitleId.Equals(primaryId, StringComparison.OrdinalIgnoreCase))?.IconUrl;
        WhichGameToastPresenter(
            new XboxGameChoice(primaryId, primaryName), new XboxGameChoice(other.TitleId, otherName),
            iconUrl, ChooseRunningGame);
    }

    /// <summary>
    /// MainViewModel's hook (0.54.12): (fromKey, toKey, name). A session that opened under a
    /// presence id the library does not use is carried across to the row's id.
    /// </summary>
    internal Action<string, string, string?>? ActiveGameRekeyed { get; set; }

    /// <summary>
    /// The key the session recorder should see for a presence title id: the library row's id
    /// once we have matched one, otherwise the presence id unchanged.
    /// </summary>
    private string? SessionKeyFor(string? titleId) =>
        titleId is not null && _libraryKeyForPresence.TryGetValue(titleId, out var mapped)
            ? mapped
            : titleId;

    /// <summary>
    /// Carries a session opened under a presence id across to the library row that is really
    /// the same game, when the two services key it differently (0.54.12).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why a NAME match and not an id lookup.</b> There is no id to look up: nothing was ever
    /// stored under the presence id — no row, no definitions, no unlock history, verified
    /// read-only against his live cache on 23 August 2026. The only thing the two services agree
    /// on for such a title is what it is called, and presence is the one source that names it
    /// while it is running.
    /// </para>
    /// <para>
    /// <b>Deliberately timid, three ways.</b> It refuses unless EXACTLY ONE row carries that
    /// name: two candidates mean we know nothing, and inventing a link would attach a session to
    /// the wrong game — strictly worse than the empty card this exists to fix. It refuses when a
    /// row already exists under the presence id, which is the ordinary case for every modern
    /// title. And it refuses unless presence reports the title on an <c>Xbox360</c> device,
    /// because the dual-id shape is a backwards-compatibility artefact and nothing else: a
    /// MODERN title played for the first time has no row yet either (the 0.54.7 case), and if it
    /// happened to share its exact name with a title already in the library — the Xbox and
    /// Windows editions of one game often do — a name-only match would hand its live session to
    /// that other row and then watch 0.54.7 create a second row beside it. The device gate
    /// closes that entirely. A 360 title whose presence omits the device is left alone, which
    /// costs an empty card, not a wrong one.
    /// </para>
    /// <para>
    /// Returns true only when it actually re-keyed, so callers that are not a presence report
    /// know whether to re-report.
    /// </para>
    /// </remarks>
    /// <summary>
    /// The device presence last reported for a title, by library or presence id, or null when
    /// presence has never named it this process (a card healed at startup, for instance).
    /// </summary>
    internal string? PresenceDeviceFor(string titleId) =>
        _presenceDevices.TryGetValue(titleId, out var device) ? device : null;

    /// <summary>The literal OpenXBL device string for a backwards-compatible 360 title.</summary>
    internal static bool IsXbox360Device(string? deviceType) =>
        deviceType is not null
        && deviceType.Trim().Equals("Xbox360", StringComparison.OrdinalIgnoreCase);

    private bool ReconcileUnmatchedSession()
    {
        if (_activeTitleId is not { } presenceId) return false;
        if (_activeTitleName is not { Length: > 0 } presenceName) return false;
        if (!IsXbox360Device(_activeTitleDeviceType)) return false;
        if (_libraryKeyForPresence.ContainsKey(presenceId)) return false;
        if (Games.Any(g => g.TitleId.Equals(presenceId, StringComparison.OrdinalIgnoreCase)))
            return false;

        XboxGameItemViewModel? match = null;
        foreach (var game in Games)
        {
            if (!game.Name.Trim().Equals(presenceName.Trim(), StringComparison.OrdinalIgnoreCase))
                continue;
            if (match is not null) return false;
            match = game;
        }

        if (match is null) return false;

        _libraryKeyForPresence[presenceId] = match.TitleId;
        if (_presenceDevices.TryGetValue(presenceId, out var device)) _presenceDevices[match.TitleId] = device;
        ActiveGameRekeyed?.Invoke(presenceId, match.TitleId, match.Name);
        return true;
    }

    /// <summary>
    /// MainViewModel's hook (0.54.7): a title was just added to the library from its first
    /// achievement snapshot rather than from title history (the argument is the title id).
    /// The auto-open latch was taken while there was no row to show; this is what lets it
    /// fire again on the re-report that follows.
    /// </summary>
    internal Action<string>? LibraryRowDiscovered { get; set; }

    /// <summary>
    /// A row just gained its artwork from the store catalogue (0.54.32). MainViewModel heals
    /// the recap cards on it, so a first-ever title's card stops waiting for the next Sync.
    /// </summary>
    internal Action<string>? LibraryArtArrived { get; set; }

    /// <summary>
    /// A library sync just replaced the rows, play times included (0.54.33, User Request 5:
    /// the recap heal "without restarting the app"). Raised at the end of every successful
    /// <see cref="LoadLibraryAsync"/>: the startup sync and the Sync button. Never from
    /// presence, real-time pushes or the achievement polls, which are not library syncs, so
    /// the call budgets and the polling cadence are untouched. MainViewModel heals the recap
    /// cards on it; the heal itself makes no request.
    /// </summary>
    internal Action? LibrarySynced { get; set; }

    /// <summary>Spacing between the one-off backfill's catalogue calls.</summary>
    internal static readonly TimeSpan ArtBackfillSpacing = TimeSpan.FromSeconds(3);

    /// <summary>Test seam for the backfill's spacing; production is <see cref="Task.Delay(TimeSpan, CancellationToken)"/>.</summary>
    internal Func<TimeSpan, CancellationToken, Task> ArtBackfillDelay { get; set; } = Task.Delay;

    /// <summary>
    /// MainViewModel's recorder-suspension hook (`U-TIMERRUNSON`, owner decision
    /// 9 Aug 2026): raised when this platform KNOWS its tracking stopped — a reconfigure
    /// tear-down (which is how the auto-sync pause arrives) or a terminal auth failure —
    /// so the recorder stops the session clock without fabricating a quit. Deliberately
    /// NOT <c>ActiveGameObserved(null, null)</c>: that starts the resume window and
    /// composes a recap for a quit nobody witnessed.
    /// </summary>
    internal Action? TrackingSuspended { get; set; }

    /// <summary>
    /// A title being played moves to the top of the list in-session (owner request,
    /// 25 July 2026): every presence report advances its row's activity timestamp to
    /// now — monotonically, so live sorting re-orders and nothing ever moves backwards.
    /// A newly active title also touches the cached row once, so the new order survives
    /// a restart before the next title-history sync (the upsert merge is monotonic and
    /// will keep whichever of the local stamp and the service value is later).
    /// </summary>
    private void AdvanceActiveTitleActivity(XboxPresence presence)
    {
        var nowUnix = PresenceNow().ToUnixTimeSeconds();
        foreach (var title in presence.ActiveTitles)
        {
            var row = Games.FirstOrDefault(g =>
                g.TitleId.Equals(title.TitleId, StringComparison.OrdinalIgnoreCase));
            row?.AdvanceActivity(nowUnix);
            if (_activeTitleIds.Add(title.TitleId) && row is not null &&
                _cache is not null && _settings.XboxXuid is { } xuid)
            {
                _cache.TouchXboxLastPlayed(xuid, row.TitleId, nowUnix);
            }
        }
        _activeTitleIds.RemoveWhere(id =>
            !presence.ActiveTitles.Any(t => t.TitleId.Equals(id, StringComparison.OrdinalIgnoreCase)));
    }

    private void RememberPresenceNames(XboxPresence presence)
    {
        foreach (var title in presence.ActiveTitles)
        {
            if (!string.IsNullOrWhiteSpace(title.Name)) _presenceNames[title.TitleId] = title.Name.Trim();
            if (!string.IsNullOrWhiteSpace(title.DeviceType)) _presenceDevices[title.TitleId] = title.DeviceType.Trim();
        }
    }

    /// <summary>
    /// A named running title with no library row but a cached snapshot gets its row from the
    /// cache (0.54.7): the restart case — the watcher saved its snapshot in an earlier run and
    /// no sync has happened since — and the cloud-gaming case where the snapshot arrived
    /// before the name did. Nothing is fetched here; the watcher's own poll is the source.
    /// Runs BEFORE the recorder is told, so the baseline is taken on the very first report.
    /// </summary>
    private void DiscoverUnlistedTitles(XboxPresence presence)
    {
        if (_cache is null || _settings.XboxXuid is not { } xuid) return;
        foreach (var title in presence.ActiveTitles)
        {
            if (!_presenceNames.ContainsKey(title.TitleId)) continue;
            if (Games.Any(g => g.TitleId.Equals(title.TitleId, StringComparison.OrdinalIgnoreCase))) continue;
            if (_cache.TryLoadXboxSnapshot(xuid, title.TitleId) is { } cached) DiscoverTitle(title.TitleId, cached);
        }
    }

    /// <summary>
    /// Adds a library row for a title the synced title history has not listed yet, built from
    /// its first achievement snapshot and the name presence gave it (owner-reported 22 August
    /// 2026, Microsoft Bubble). Returns the new row, or null when nothing honest can be built:
    /// no name yet, a snapshot with no definitions, or a row that already exists.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The defect.</b> <c>xbox_games_v2</c> rows were written by title-history sync ALONE
    /// (startup and the Sync button), while the watcher tracks and polls a title from its first
    /// presence read. A game played for the first time was therefore invisible in the list until
    /// a sync — and, the costly half, <c>MainViewModel.SnapshotFor</c> reads this list, so the
    /// session recorder took a NULL baseline and the 0.51.5 late-adoption rule filled it from
    /// whatever the row said when the sync finally created it: fifteen minutes and six unlocks
    /// into his session, so the card read 5 of 11 unlocks and 190 of 390 G.
    /// </para>
    /// <para>
    /// <b>Why the snapshot and not the presence read.</b> The counts must be the title's real
    /// state, never a placeholder: a 0/0 row would make a previously-played game on a fresh
    /// install read as starting from nothing. The first snapshot arrives in the same watcher tick
    /// as the presence read (a new watch polls immediately), so the row exists within seconds,
    /// and the caller re-reports the session so the baseline is taken from it at once.
    /// </para>
    /// <para>
    /// The Steam precedent is <c>MainViewModel.ResolveUnknownGameAsync</c> (0.52.2): an unknown
    /// running app id gets a provisional row the library APIs have not caught up with. As there,
    /// the row is persisted so it survives a restart, and the next title-history sync merges over
    /// it — the upsert keeps the service's name, its icon and the larger of each count, which is
    /// exactly what a provisional row wants. Artwork is not fetched: presence carries none and the
    /// next sync brings it. Nothing here spends the request budget.
    /// </para>
    /// </remarks>
    [SuppressMessage("Design", "CA1031", Justification =
        "Persisting the provisional row is fail-soft: a cache fault must not cost the list its row or the watcher its event chain; it is logged and the next sync writes the row anyway.")]
    private XboxGameItemViewModel? DiscoverTitle(string titleId, XboxSnapshot snapshot)
    {
        if (snapshot.Defs.Count == 0) return null;
        if (!_presenceNames.TryGetValue(titleId, out var name)) return null;
        if (Games.Any(g => g.TitleId.Equals(titleId, StringComparison.OrdinalIgnoreCase))) return null;

        var achieved = new HashSet<string>(
            snapshot.PlayerState.Values.Where(s => s.Unlocked).Select(s => s.Key),
            StringComparer.OrdinalIgnoreCase);
        var game = new XboxGame(
            titleId, name, IconUrl: null, LastPlayed: PresenceNow(),
            AchUnlocked: achieved.Count, AchTotal: snapshot.Defs.Count,
            ScoreEarned: snapshot.Defs.Where(d => achieved.Contains($"{d.Scid}:{d.Id}")).Sum(d => d.Gamerscore),
            ScoreTotal: snapshot.Defs.Sum(d => d.Gamerscore))
        { DefsComplete = snapshot.IsComplete };

        if (_cache is not null && _settings.XboxXuid is { } xuid)
        {
            try
            {
                _cache.UpsertXboxGames(xuid, [game]);
            }
            catch (Exception ex)
            {
                DiagnosticLog.Current.WriteException("Xbox", "Library.Discover", ex, severity: "Warning");
            }
        }

        var row = new XboxGameItemViewModel(game);
        Games.Add(row);
        // Logged because REST presence reads are not (the 0.54.5 lesson): this line is the
        // evidence that a title reached the list from a snapshot rather than a sync.
        DiagnosticLog.Current.WriteNote("Xbox", "Library.Discover",
            $"{titleId} ({name}) added from its first achievement snapshot: "
            + $"{game.AchUnlocked}/{game.AchTotal}, {game.ScoreEarned} of {game.ScoreTotal} G; "
            + "not yet in the synced title history");
        LibraryRowDiscovered?.Invoke(titleId);
        // The row has no image (presence carries none, the snapshot carries none): one
        // catalogue call fills it now instead of at the next Sync (0.54.32).
        _ = FetchArtAsync(row, "Library.Art");
        return row;
    }

    /// <summary>
    /// One catalogue call for an artless row (0.54.32, owner direction 5 September 2026: box
    /// art "without doing a full account sync"). Only an EMPTY icon is ever filled — the
    /// title-history walk's own image keeps precedence at the next Sync — and a row the
    /// catalogue cannot name stays artless, logged, never retried by this path. Fail-soft:
    /// nothing here may cost the list its row or the session its card.
    /// </summary>
    [SuppressMessage("Design", "CA1031", Justification =
        "Artwork is decoration: any failure is logged and the row simply keeps no image.")]
    private async Task FetchArtAsync(XboxGameItemViewModel row, string operation)
    {
        if (_client is not { } client || _cache is null || _settings.XboxXuid is not { } xuid) return;
        if (!string.IsNullOrEmpty(row.IconUrl)) return;
        try
        {
            var url = await client.GetTitleArtAsync(row.TitleId);
            if (url is null)
            {
                DiagnosticLog.Current.WriteNote("Xbox", operation,
                    $"{row.TitleId} ({row.Name}): the store catalogue has no artwork for it");
                return;
            }
            var cache = _cache;
            var filled = await Task.Run(() => cache.FillXboxIconUrl(xuid, row.TitleId, url));
            if (filled && string.IsNullOrEmpty(row.IconUrl))
            {
                row.IconUrl = url;
                LibraryArtArrived?.Invoke(row.TitleId);
            }
            DiagnosticLog.Current.WriteNote("Xbox", operation,
                $"{row.TitleId} ({row.Name}): artwork from the store catalogue"
                + (filled ? "" : " (the row already had an image)"));
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current.WriteException("Xbox", operation, ex, severity: "Info");
        }
    }

    /// <summary>
    /// The one-off backfill (owner decision 5 September 2026: "backfill the 38"): after a
    /// library sync, every row still without an image asks the catalogue once, spaced by
    /// <see cref="ArtBackfillSpacing"/> through the shared scheduler, and the pass is
    /// recorded in settings so it never repeats. Rows the catalogue cannot name stay artless
    /// until a Sync brings an image. Fire-and-forget from the sync path; fail-soft.
    /// </summary>
    [SuppressMessage("Design", "CA1031", Justification =
        "A backfill is decoration: any failure is logged and the pass simply ends.")]
    private async Task BackfillMissingArtAsync()
    {
        if (_settings.XboxArtBackfillCompletedAt is not null || _client is null || _cache is null) return;
        try
        {
            var artless = Games.Where(g => string.IsNullOrEmpty(g.IconUrl)).ToList();
            DiagnosticLog.Current.WriteNote("Xbox", "Library.ArtBackfill",
                $"{artless.Count} row(s) without artwork; asking the store catalogue once each");
            foreach (var row in artless)
            {
                await FetchArtAsync(row, "Library.ArtBackfill");
                await ArtBackfillDelay(ArtBackfillSpacing, CancellationToken.None);
            }
            _settings.XboxArtBackfillCompletedAt = PresenceNow();
            SettingsStore.Save(_settings);
            DiagnosticLog.Current.WriteNote("Xbox", "Library.ArtBackfill",
                $"done; {Games.Count(g => string.IsNullOrEmpty(g.IconUrl))} row(s) remain without artwork");
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current.WriteException("Xbox", "Library.ArtBackfill", ex, severity: "Warning");
        }
    }

    internal void ClearPresenceForReconfigure()
    {
        _activeTitleId = null;
        _activeTitleName = null;
        _activeTitleDeviceType = null;
        _activeTitleCount = 1;
        _activeTitleIds.Clear();
        _primary.Reset();
        _lastPresence = null;
        _chooserOfferedFor = null;
        HasAlsoActive = false;
        AlsoActiveText = "";
        AlsoActiveTitleId = null;
        _presenceNames.Clear();
        _libraryKeyForPresence.Clear();
        _presenceDevices.Clear();
        _nowPlayingGate.Reset();
        IsGameRunning = false;
        CurrentlyPlayingText = "";
        // U-TIMERRUNSON: the watcher is being torn down (every reconfigure, including the
        // one that applies the auto-sync pause), so the app KNOWS tracking stopped here.
        // The now-playing fields above were always cleared; the session clock was not, so
        // the header timer kept climbing while the app said nothing was playing. If the
        // game is still running, the rebuilt watcher's first presence pass revives the
        // clock within seconds — only genuinely blind time is excluded.
        TrackingSuspended?.Invoke();
    }

    [SuppressMessage("Design", "CA1031", Justification =
        "A WPF toast must be fail-soft so it cannot break the watcher event chain; failures are logged. " +
        "The completion read and the row heal below are fail-soft for the same reason: a cache or " +
        "collection-view surprise must never abort the RTA frame or the poll loop that raised this unlock.")]
    internal void OnAchievementUnlocked(string titleId, XboxAchievementDef def, DateTimeOffset unlockedAt)
    {
        StatusMessage = $"Xbox achievement unlocked: {def.Name}!";
        // Code review XBX-20 (29 September 2026): reads, then the toast, then the writes. This
        // handler runs through Dispatcher.Invoke on the RTA receive thread, and the toast waited
        // behind a settings-file save and two SQLite writes (a concurrent sync can hold the write
        // lock up to the five-second busy timeout), the ordering PromoteUnlock already avoids.
        var saveGamerscore = false;
        if (Gamerscore is { } score && def.Gamerscore > 0)
        {
            Gamerscore = score + def.Gamerscore;
            _settings.XboxGamerscore = Gamerscore;
            saveGamerscore = true;
        }
        var row = Games.FirstOrDefault(g =>
            g.TitleId.Equals(titleId, StringComparison.OrdinalIgnoreCase));
        var gameName = row?.Name ?? $"Title {titleId}";
        InAppAchievementUnlocked?.Invoke(new InAppUnlockInfo(
            "Xbox", titleId, gameName, def.Name, def.RarityPercent, def.Gamerscore, unlockedAt));
        // CR-09 (26 July 2026 review): the two Xbox paths write cached state at different
        // times. The poll and the RTA reconciliation save a snapshot BEFORE raising this
        // event; the RTA push raises it first and reconciles after — and it wins that race
        // by design, so reading completion off the library row was permanently one unlock
        // short there and the achievement that completed a game never celebrated. Both
        // inputs below come from the cache with this unlock counted in, so every path
        // gets the same answer. (PlayStation's identical-looking test is CORRECT — its
        // watcher genuinely saves state before raising — so do not "restore symmetry".)
        var completesGame = false;
        var completesMythic = false;
        string? writeXuid = null;
        int? repairScore = null;
        try
        {
            if (_cache is not null && _settings.XboxXuid is { Length: > 0 } xuid)
            {
                // 0.55.29: the Mythic toast, from the SERVER's group and this one unlock —
                // under-fire only (see XboxMythic.Completes). When the server has sent the
                // group at all, the unlock also triggers a re-fetch so the star and the card
                // follow the server's own verdict within seconds.
                var baseGame = _cache.GetXboxBaseGameGroup(xuid, titleId);
                // XBX-03: achievements added since the group was fetched may be new members.
                var addedSinceFetch = baseGame is null
                    ? null
                    : _cache.GetXboxAchievementsAddedSinceGroupFetch(xuid, titleId);
                completesMythic = XboxMythic.Completes(baseGame, def.Id, addedSinceFetch);
                if (baseGame is not null)
                    StartGroupFetch(xuid, titleId, live: true, null, retryIfIncomplete: completesMythic);

                var unlockedNow = _cache.CountXboxUnlockedIncluding(xuid, titleId, def.Id);
                // The persisted total, not the row's: a push can arrive before the library
                // collection has loaded, and an unknown total must not read as complete.
                var knownTotal = Math.Max(
                    _cache.GetXboxAchTotal(xuid, titleId), row?.AchievementTotal ?? 0);
                // Both inputs above are authored by the last saved snapshot, so neither can be
                // trusted when that snapshot could not be read in full — see
                // XboxUnlockCompletion.Completes for the three false-fire routes this closes.
                completesGame = XboxUnlockCompletion.Completes(
                    unlockedNow, knownTotal, _cache.AreXboxDefsComplete(xuid, titleId));

                // CR-09(b), view half: the push has no StateRefreshed behind it, so heal
                // what the user can see. Monotonic — this never lowers a known count.
                if (row is not null && unlockedNow > row.AchievementUnlocked)
                    row.SetCounts(unlockedNow, row.AchievementTotal);

                // Owner-reported 2 August 2026: Halo showed "1 / 58" with "0 / 1000 G" after
                // a 10 G unlock. SetCounts takes unlocked and total — it has NO score
                // argument — and no cache writer touched score_earned either
                // (PromoteXboxAchievementUnlocked and SaveXboxSnapshot both leave it alone),
                // so a live unlock raised the count and left the Gamerscore behind. It
                // healed only when the game was next OPENED, via TryRepairGamerscore, which
                // is why it had gone unnoticed: a brand-new title whose history row arrived
                // at 0 G, unlocked while already on screen, is the case with no reload after.
                // Derived from the cache rather than added to, so a replayed frame cannot
                // double-count; RepairScore and RepairXboxGameScore are both raise-only.
                //
                // 0.51.35, and this is the half 0.51.31 GOT WRONG — owner-reported as still
                // broken, then diagnosed against the live cache. It called the plain
                // GetXboxScoreEarned, which sums what is ALREADY achieved. On the RTA push
                // path this handler runs BEFORE PromoteUnlock (deliberately: the toast must
                // not queue behind a SQLite write), so the achievement that just unlocked is
                // still notStarted, the sum came back equal to the stored figure, the
                // greater-than guard below was false, and the heal was skipped in silence.
                // Halo: Campaign Evolved measured score_earned 50 against a true 60, four
                // minutes after the 10 G unlock the count on the line above had recorded.
                // ...which is the same fault CR-09(a) fixed for the count, and the reason the
                // line above says CountXboxUnlockedIncluding rather than a plain count. The
                // score now uses its twin, so BOTH numbers read the same instant and neither
                // depends on write ordering. The poll path saves its snapshot first and is
                // unaffected either way — the incoming id is counted in exactly once.
                if (row is not null)
                {
                    var scoreNow = _cache.GetXboxScoreEarnedIncluding(xuid, titleId, def.Id);
                    if (scoreNow > row.ScoreEarned
                        && row.RepairScore(scoreNow, row.ScoreTotal))
                    {
                        repairScore = scoreNow;   // written after the toast (XBX-20)
                    }
                }
                writeXuid = xuid;
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current.WriteException(
                "Xbox", "Unlock.CompletionState", ex, severity: "Warning");
        }

        try
        {
            var celebration = UnlockCelebrations.Label(
                UnlockCelebrations.Decide(completesGame, "", def.RarityPercent, completesMythic),
                def.RarityPercent);
            var description = def.Gamerscore > 0 ? $"{def.Description}  (+{def.Gamerscore} G)" : def.Description;
            Views.NotificationWindow.ShowUnlock(new UnlockedAchievement(
                0, new AchievementDef(def.Id, def.Name, description, def.Secret, def.IconUrl, def.IconUrl),
                unlockedAt), celebration: celebration);
        }
        catch (Exception ex)
        {
            // Toast failure must never break the watcher chain.
            DiagnosticLog.Current.WriteException(
                "Application", "Notification.Xbox", ex, severity: "Warning");
        }

        // The writes, after the toast (XBX-20). Each is raise-only or idempotent, so a replayed
        // frame is harmless; a failure is logged and never reaches the watcher chain.
        if (saveGamerscore) SettingsStore.Save(_settings);
        try
        {
            if (writeXuid is not null && repairScore is { } repaired && row is not null)
                _cache?.RepairXboxGameScore(writeXuid, titleId, repaired, row.ScoreTotal);
            if (writeXuid is not null) MarkOpenAchievementUnlocked(titleId, def, unlockedAt);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current.WriteException(
                "Xbox", "Unlock.CompletionState", ex, severity: "Warning");
        }
    }

    /// <summary>
    /// CR-09(b): upgrades the open list's row for a pushed unlock. OnStateRefreshed does
    /// this for the paths that carry a snapshot; the RTA push carries none, and waiting
    /// for its reconciliation left the row visibly locked beside its own toast whenever
    /// that reconciliation failed. Like OnStateRefreshed this only ever upgrades — a row
    /// never returns to locked — and it leaves the library row's counts to the caller,
    /// which merges them monotonically.
    /// </summary>
    private void MarkOpenAchievementUnlocked(
        string titleId, XboxAchievementDef def, DateTimeOffset unlockedAt)
    {
        if (SelectedGame?.TitleId.Equals(titleId, StringComparison.OrdinalIgnoreCase) != true) return;
        var item = Achievements.FirstOrDefault(a =>
            a.StateKey.Equals($"{def.Scid}:{def.Id}", StringComparison.OrdinalIgnoreCase));
        if (item is null || item.Unlocked) return;
        item.Unlocked = true;
        // A frame can carry a placeholder date; never overwrite a real time with one.
        if (unlockedAt > DateTimeOffset.UnixEpoch) item.UnlockTime = unlockedAt;
        if (item.IsPinned)
        {
            // Auto-unpin, immediate half (owner design 13 Aug 2026).
            item.IsPinned = false;
            if (_settings.XboxXuid is { } pinXuid)
                _cache?.SetXboxPinned(pinXuid, titleId, item.StateKey, false);
        }
        RecalculateCounts();
        AchievementsView.Refresh();
    }

    partial void OnGamerscoreChanged(int? value) => OnPropertyChanged(nameof(AccountSummaryText));

    internal void OnStateRefreshed(XboxSnapshot snapshot)
    {
        MarkAchievementsRefreshed();
        // Keep the library row's counts current — monotonic in BOTH columns (CR-10):
        // the achievement rows below only ever upgrade to unlocked, so a stale
        // snapshot's lower count must not drag the summary beneath its own rows.
        var unlocked = snapshot.PlayerState.Values.Count(s => s.Unlocked);
        var row = Games.FirstOrDefault(g => g.TitleId == snapshot.TitleId);
        // 0.54.7: a title the synced title history has not listed yet gets its row HERE,
        // from this first snapshot — see DiscoverTitle for the defect that closes.
        var discovered = false;
        if (row is null && DiscoverTitle(snapshot.TitleId, snapshot) is { } created)
        {
            row = created;
            discovered = true;
        }
        row?.SetCounts(Math.Max(unlocked, row.AchievementUnlocked),
            Math.Max(snapshot.Defs.Count, row.AchievementTotal));
        // CR-12 §8.5c: mirror what this same snapshot writes to defs_complete, so the row and
        // the store cannot disagree about whether the total is exact. Deliberately NOT
        // monotonic — the mark must clear when a clean response arrives.
        if (row is not null) row.DefinitionsComplete = snapshot.IsComplete;
        // The session for a discovered title started before its row existed, so the recorder
        // holds a NULL baseline. Re-report it now: the same-game path adopts the baseline late
        // (0.51.5) from the row just built, at THIS moment's counts, instead of at the next
        // presence tick — or, before 0.54.7, whenever a manual sync finally created the row,
        // with every unlock earned in between already counted into the "before".
        if (discovered && _activeTitleId is { } active
            && active.Equals(snapshot.TitleId, StringComparison.OrdinalIgnoreCase)
            && _activeTitleName is { Length: > 0 })
        {
            ActiveGameObserved?.Invoke(SessionKeyFor(_activeTitleId), _activeTitleName);
        }

        if (SelectedGame?.TitleId != snapshot.TitleId || Achievements.Count == 0) return;

        var byId = snapshot.PlayerState.Values
            .ToDictionary(s => s.Key, StringComparer.OrdinalIgnoreCase);

        var changed = false;
        foreach (var item in Achievements)
        {
            if (!byId.TryGetValue(item.StateKey, out var fresh)) continue;
            if (item.ProgressCurrent != fresh.ProgressCurrent)
            {
                item.ProgressCurrent = fresh.ProgressCurrent;
                changed = true;
            }
            if (item.ProgressTarget != fresh.ProgressTarget)
            {
                item.ProgressTarget = fresh.ProgressTarget;
                changed = true;
            }
            // Only ever upgrade to unlocked from a live poll (see plan: never
            // regress an unlock from a partial response).
            if (fresh.Unlocked && !item.Unlocked)
            {
                item.Unlocked = true;
                item.UnlockTime = fresh.UnlockTime ?? item.UnlockTime;
                if (item.IsPinned)
                {
                    // Auto-unpin, immediate half (owner design 13 Aug 2026).
                    item.IsPinned = false;
                    if (_settings.XboxXuid is { } pinXuid)
                        _cache?.SetXboxPinned(pinXuid, snapshot.TitleId, item.StateKey, false);
                }
                changed = true;
            }
        }
        if (changed)
        {
            RecalculateCounts();
            // XBX-07 (29 September 2026): the same monotonic merge as the load path. This write was
            // raw, so a pane painted from a short list (his Gears of War 4: 165 of 200 listed)
            // shrank the row's total to the pane's row count the moment an unlock landed.
            if (SelectedGame is { } open)
                open.SetCounts(Math.Max(UnlockedCount, open.AchievementUnlocked),
                    Math.Max(TotalCount, open.AchievementTotal));
            AchievementsView.Refresh();
        }
    }

    partial void OnSearchTextChanged(string value) => GamesView.Refresh();

    partial void OnShowOnlyAchievementGamesChanged(bool value) => GamesView.Refresh();

    partial void OnHideInactiveTitlesChanged(bool value) => GamesView.Refresh();

    /// <summary>"Closest to 100%" game-list mode (session-only; owner design 22 July 2026).</summary>
    [ObservableProperty]
    private bool sortByCompletion;

    /// <summary>Within the completion sort: rank by percentage instead of fewest remaining.</summary>
    [ObservableProperty]
    private bool completionSortByPercent;

    partial void OnSortByCompletionChanged(bool value) => ApplyGameSort();

    partial void OnCompletionSortByPercentChanged(bool value) => ApplyGameSort();

    private void ApplyGameSort() => GameListSort.Apply(
        GamesView, SortByCompletion, CompletionSortByPercent,
        nameof(XboxGameItemViewModel.HasNoAchievements),
        nameof(XboxGameItemViewModel.LastPlayedUnix));

    // Re-sorts for the mode; the deferred swap ends in the one refresh that also
    // re-runs the predicate (0.54.22, proven by the runner).
    partial void OnFilterModeChanged(string value) => AchievementListSort.Apply(AchievementsView, value);

    partial void OnAchievementSearchTextChanged(string value) => AchievementsView.Refresh();

    partial void OnSelectedGameChanged(XboxGameItemViewModel? value)
    {
        AchievementSearchText = "";
        // Back to All on every game switch (owner decision, 31 August 2026) —
        // unlike the state radios, which persist while browsing.
        TagFilter.Reset();
        // Hours follow the selection immediately; the session line is nulled rather than
        // recomputed so the previous game's timer never flashes under the new name — the
        // main view model's next 1 s tick restores it when this IS the tracked game.
        SelectedGameHoursLine = HeaderPlaytime.TotalLine(value?.PlaytimeMinutes);
        SelectedGameSessionLine = null;
        Changes.Load(_cache, "Xbox", _settings.XboxXuid, value?.TitleId);
        _ = LoadAchievementsAsync(value);
    }

    /// <summary>Recomposes the header play-time lines; called by the main view model's
    /// clock with this platform's held session, if any.</summary>
    public void UpdateHeaderPlayLines(SessionRecorder.Active? session, DateTimeOffset now)
    {
        SelectedGameHoursLine = HeaderPlaytime.TotalLine(SelectedGame?.PlaytimeMinutes);
        // The freshness bound (`U-TIMERRUNSON`): while a session is live, presence passes
        // re-stamp the heartbeat at least every PresenceInterval, and a failing feed
        // retries within MaxBackoff — so silence beyond their sum means the feed died
        // without ever saying so, and the line hides rather than counting blind.
        // Cadence-derived, never a magic constant.
        SelectedGameSessionLine = HeaderPlaytime.SessionLineFor(session, SelectedGame?.TitleId, now,
            maxSilence: _watcherOptions.MaxBackoff + _watcherOptions.PresenceInterval);
    }

    /// <summary>
    /// Toggles the achievement list between flat and content-grouped
    /// presentation (mirrors PsnViewModel.ApplyContentGrouping).
    /// </summary>
    private void ApplyContentGrouping(bool grouped)
    {
        if (grouped && AchievementsView.GroupDescriptions.Count == 0)
        {
            AchievementsView.GroupDescriptions.Add(new PropertyGroupDescription(
                nameof(AchievementItemViewModel.ContentGroupName)));
        }
        else if (!grouped && AchievementsView.GroupDescriptions.Count > 0)
        {
            AchievementsView.GroupDescriptions.Clear();
        }
    }

    private static void RunOnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) action();
        else dispatcher.Invoke(action);
    }
}
