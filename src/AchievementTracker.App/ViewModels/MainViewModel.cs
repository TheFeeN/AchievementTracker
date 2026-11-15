using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using AchievementTracker.Core.Models;
using AchievementTracker.Core.Providers;
using AchievementTracker.Core.Rpcs3;
using AchievementTracker.Core.Services;
using AchievementTracker.Core.Steam;
using AchievementTracker.Core.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AchievementTracker.App.ViewModels;

public partial class MainViewModel : ObservableObject, IAsyncDisposable, IContentGroupSummarySource
{
    private AppSettings _settings = new();
    // The placeholder above, kept so SettingsLoaded can tell it from the real file's contents
    // (0.55.34, code review STO-20). Assigned in the constructor, before anything can replace it.
    private readonly AppSettings _unloadedSettings;
    private CacheDb? _cache;
    private SteamWebApiClient? _client;
    private SteamAchievementProvider? _provider;
    private UnlockWatcher? _watcher;
    private LibrarySyncService? _syncService;
    private readonly LatestOperationCoordinator _foregroundLoad = new();
    // Code review STM-25 (29 September 2026): "Refresh library" has its OWN lane. It shared
    // _foregroundLoad with the achievement load, so clicking a game (or the per-game Refresh,
    // or an auto-open selection) while the library loaded cancelled the refresh silently: no
    // rows rebuilt, no freshness stamp, no background sync. Latest-wins is for selections.
    private readonly LatestOperationCoordinator _libraryLoad = new();
    // IsBusy is the union of the two lanes, so neither lane's finish clears the other's spinner.
    private bool _libraryBusy;
    private bool _achievementsBusy;

    private void SetLibraryBusy(bool busy)
    {
        _libraryBusy = busy;
        IsBusy = _libraryBusy || _achievementsBusy;
    }

    private void SetAchievementsBusy(bool busy)
    {
        _achievementsBusy = busy;
        IsBusy = _libraryBusy || _achievementsBusy;
    }

    /// <summary>Cancels both lanes (start-up, a settings reload, shutdown).</summary>
    private void CancelForegroundLoads()
    {
        _foregroundLoad.CancelCurrent();
        _libraryLoad.CancelCurrent();
        _libraryBusy = false;
        _achievementsBusy = false;
    }
    private readonly SteamProvisionalUnlocks _provisionalSteamUnlocks = new();
    private readonly ProgressBaselines _progressBaselines = new();

    private uint? _runningAppId;
    private uint? _latestSteamStateAppId;
    private IReadOnlyList<PlayerAchievement>? _latestSteamState;
    // The Steam art auto-heal's state (owner-approved 9 Aug 2026): rows built while
    // Valve had not yet generated their icon fields, watched until every field fills.
    private List<AchievementItemViewModel>? _artHealRows;
    private uint _artHealAppId;
    private DateTimeOffset _lastArtProbeAt;
    private bool _artProbeInFlight;
    private readonly System.Windows.Threading.DispatcherTimer _unlockBannerTimer;
    private readonly System.Windows.Threading.DispatcherTimer _refreshClock;
    private int _bannerUnlockCount;
    private bool _disposed;

    public MainViewModel()
    {
        _unloadedSettings = _settings;
        GamesView = CollectionViewSource.GetDefaultView(Games);
        GamesView.Filter = o => IsGameVisible((GameItemViewModel)o);
        // Most recently played first; games with no achievement support sink to
        // the bottom (live: they sink as the background sync discovers them).
        GamesView.SortDescriptions.Add(new SortDescription(nameof(GameItemViewModel.HasNoAchievements), ListSortDirection.Ascending));
        GamesView.SortDescriptions.Add(new SortDescription(nameof(GameItemViewModel.LastPlayedUnix), ListSortDirection.Descending));
        if (GamesView is ICollectionViewLiveShaping liveGames)
        {
            liveGames.LiveSortingProperties.Add(nameof(GameItemViewModel.HasNoAchievements));
            // A running game advances LastPlayedUnix in-session (owner request,
            // 25 July 2026); without live sorting the playing title cannot move
            // up the list until a full library reload.
            liveGames.LiveSortingProperties.Add(nameof(GameItemViewModel.LastPlayedUnix));
            liveGames.IsLiveSorting = true;
            // With the achievements-only filter on, games appear/disappear live
            // as the background sync confirms or rules out achievement support.
            liveGames.LiveFilteringProperties.Add(nameof(GameItemViewModel.HasAchievements));
            liveGames.LiveFilteringProperties.Add(nameof(GameItemViewModel.IsInactive));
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
                _ => true,
            };
            // 0.55.104: Steam hides an archived achievement the player never earned; so do we.
            if (item.IsHiddenArchived) return false;
            // The tag filter ANDs with state and search; pinned rows get no
            // exemption (owner decision, 31 August 2026).
            return stateMatches && TagFilter.Matches(item) && AchievementTextFilter.Matches(
                AchievementSearchText, item.DisplayNameText, item.DescriptionText);
        };
        TagFilter.Changed += () => AchievementsView.Refresh();
        // The ordering follows the state filter (0.54.22; see AchievementListSort):
        // "All" by players, every other mode by the buckets. Group rank leads either
        // way (see PsnViewModel): all-zero when flat. Live so pins/unlocks re-sort.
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

        // "Hide platforms that are not set up" (0.55.10): Xbox and PlayStation own their
        // IsConfigured flags, so their tabs' visibility is re-announced from here.
        Xbox.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(XboxViewModel.IsConfigured)) return;
            OnPropertyChanged(nameof(IsXboxTabVisible));
            AnnouncePlatformTabsChanged();
        };
        Psn.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(PsnViewModel.IsConfigured)) return;
            OnPropertyChanged(nameof(IsPsnTabVisible));
            AnnouncePlatformTabsChanged();
        };
        Rpcs3.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(Rpcs3ViewModel.IsConfigured)) return;
            OnPropertyChanged(nameof(IsRpcs3TabVisible));
            AnnouncePlatformTabsChanged();
        };

        // Keeps the "last refresh" ages in the status bar honest as time passes.
        // One-second ticks so the sub-minute seconds display counts truthfully
        // (owner request, 0.46.12); each tick is three tiny string formats, and the
        // [ObservableProperty] setters skip PropertyChanged when the text has not
        // changed, so ages past the minute mark cost nothing per tick.
        _refreshClock = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _refreshClock.Tick += (_, _) =>
        {
            UpdateSteamRefreshText();
            Xbox.UpdateRefreshText();
            Psn.UpdateRefreshText();
            Rpcs3.UpdateRefreshText();
            TickSessions();
            UpdateHeaderPlayLines();
            TickSteamArtHeal();
            // The button is useless if it only looks once at startup: a build promoted (or
            // downloaded, 0.55.2) while the app is open would not appear until a restart, which
            // is the very thing it exists to avoid. Debug looks at staged-build/ every fifteen
            // seconds; a published build looks in the Updates folder every ten minutes (owner
            // choice, 17 September 2026).
            if (++_stagedUpdateTicks >= UpdateCheckTicks)
            {
                _stagedUpdateTicks = 0;
                RefreshStagedUpdate();
            }
        };
        _refreshClock.Start();

        _unlockBannerTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(10),
        };
        _unlockBannerTimer.Tick += (_, _) =>
        {
            _unlockBannerTimer.Stop();
            IsUnlockBannerVisible = false;
            _bannerUnlockCount = 0;
        };
        Xbox.InAppAchievementUnlocked += info => RunOnUi(() => RecordInAppUnlock(info));
        Psn.InAppAchievementUnlocked += info => RunOnUi(() => RecordInAppUnlock(info));
        Rpcs3.InAppAchievementUnlocked += info => RunOnUi(() => RecordInAppUnlock(info));
        // The session recorder (0.50.8): both handlers already arrive on the UI
        // thread through the VMs' own RunOnUi presence wrapping.
        // 0.54.52: one store lookup for both panes, so a game's DLC list is fetched once.
        Xbox.DlcStore = DlcStore;
        Xbox.ActiveGameObserved = (key, name) => ObserveSession("Xbox", key, name);
        Psn.ActiveGameObserved = (key, name) => ObserveSession("PlayStation", key, name);
        // 0.54.7: a title that joins the library from its first snapshot took the auto-open
        // latch while there was no row to show; releasing it lets the re-report that follows
        // open the game as any other session start would.
        Xbox.LibraryRowDiscovered = key => ReleaseAutoOpenLatch("Xbox", key);
        // 0.54.32: a row that just gained its catalogue artwork re-renders every card built
        // from it, so a first-ever title's recap shows its box art without a Sync or restart.
        Xbox.LibraryArtArrived = _ => RefreshRecapHistory();
        // 0.54.33 (User Request 5, his shape: automatic after each sync): a library sync on
        // either polled platform re-renders the recap cards from the fresh rows, so a card that
        // waited for play time or artwork stops needing a restart. Steam's sync heals in place
        // inside LoadLibraryAsync. Presence, pushes and achievement polls never trigger this.
        // 0.55.7: fresh rows are also when a recap filed under a presence id can find its row.
        Xbox.LibrarySynced = MigrateThenHealRecaps;
        Psn.LibrarySynced = MigrateThenHealRecaps;
        // 0.54.37: the "Game recap" button on the Xbox and PlayStation panes; the card is
        // built here because only this view model holds every platform's rows and the cache.
        Xbox.GameRecapRequested = (key, name) => ShowGameCard("Xbox", key, name);
        Psn.GameRecapRequested = (key, name) => ShowGameCard("PlayStation", key, name);
        // 0.54.8: a PlayStation session that started under the presence id (no trophy row
        // yet) is re-identified, not ended, when its NPWR row appears.
        Psn.ActiveGameRekeyed = (from, to, name) => RekeySession("PlayStation", from, to, name);
        Xbox.ActiveGameRekeyed = (from, to, name) => RekeySession("Xbox", from, to, name);
        // U-TIMERRUNSON (owner decision 9 Aug 2026, "hide + suspend the recorder"): a
        // KNOWN tracking suspension — pause via reconfigure, Xbox terminal auth — stops
        // the session clock without fabricating a quit, so the header line hides at once
        // and the recap excludes the blind interval. Steam needs no hook: its local process
        // watcher lives as long as Steam stays connected, and the one place that tears it
        // down for good (a reload that leaves Steam unconfigured) suspends the session itself
        // (ClearSteamPresenceForDisconnect, code review STM-27).
        Xbox.TrackingSuspended = () => Sessions.SuspendTracking("Xbox", DateTimeOffset.Now);
        Psn.TrackingSuspended = () => Sessions.SuspendTracking("PlayStation", DateTimeOffset.Now);
        // RPCS3 (0.55.20, rung 6): the same five hooks as PlayStation, its own platform key.
        Rpcs3.ActiveGameObserved = (key, name) => ObserveSession("RPCS3", key, name);
        Rpcs3.ActiveGameRekeyed = (from, to, name) => RekeySession("RPCS3", from, to, name);
        Rpcs3.TrackingSuspended = () => Sessions.SuspendTracking("RPCS3", DateTimeOffset.Now);
        Rpcs3.LibrarySynced = MigrateThenHealRecaps;
        Rpcs3.GameRecapRequested = (key, name) => ShowGameCard("RPCS3", key, name);
    }

    /// <summary>
    /// Weekly data backup (owner design, 22 July 2026): runs on the first launch of the
    /// week once a backup folder is configured. Failures log and never block startup;
    /// the manual Settings button deliberately does not advance this clock.
    /// </summary>
    [SuppressMessage("Design", "CA1031", Justification =
        "The automatic backup is a fail-soft startup task; failures are logged and surfaced as status text.")]
    private async Task RunWeeklyBackupIfDueAsync()
    {
        var folder = _settings.BackupFolder;
        if (string.IsNullOrWhiteSpace(folder)) return;
        if (!DataBackup.IsAutoBackupDue(_settings.LastAutoBackupAt, DateTimeOffset.Now)) return;
        try
        {
            var zipPath = await Task.Run(() => DataBackup.CreateBackup(folder, DateTimeOffset.Now));
            _settings.LastAutoBackupAt = DateTimeOffset.Now; // resumes on the dispatcher
            SettingsStore.Save(_settings);
            StatusMessage = $"Weekly data backup created: {System.IO.Path.GetFileName(zipPath)}";
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current.WriteException(
                "Application", "Backup.Weekly", ex, severity: "Warning");
            StatusMessage = "Weekly data backup failed. See diagnostics.";
        }
    }

    private void ApplyNotificationPreferences()
    {
        _unlockBannerTimer.Interval =
            TimeSpan.FromSeconds(AppSettings.ClampUnlockBannerSeconds(_settings.UnlockBannerSeconds));
        UnlockSound.SetEnabled(_settings.UnlockSoundEnabled);
        UnlockWindowRaise.SetEnabled(_settings.RaiseWindowOnUnlock);
        Views.NotificationWindow.SetPosition(_settings.UnlockToastPosition);
        Views.NotificationWindow.SetNowPlayingEnabled(_settings.ShowNowPlayingToast);
        // Start with Windows (0.54.54) rides the same two moments: startup heals the registered
        // path to this executable, and a Save applies the choice. A Debug build does nothing.
        WindowsStartup.Apply(_settings.StartWithWindows, _settings.StartupDelayMinutes);
        // The same moments again (0.55.10): startup, a full reload and an app-only Save.
        HideUnconfiguredPlatforms = _settings.HideUnconfiguredPlatforms;
    }

    public ObservableCollection<GameItemViewModel> Games { get; } = [];
    public ObservableCollection<AchievementItemViewModel> Achievements { get; } = [];
    public ObservableCollection<UnlockFeedDayViewModel> UnlockFeedDays { get; } = [];
    public ICollectionView GamesView { get; }
    public ICollectionView AchievementsView { get; }

    /// <summary>Drives the Xbox tab; shares only the cache and toast window.</summary>
    public XboxViewModel Xbox { get; } = new();

    /// <summary>Drives the PlayStation tab; same isolation as the Xbox view model.</summary>
    public PsnViewModel Psn { get; } = new();

    /// <summary>Drives the RPCS3 tab (0.55.14): its own platform, never part of PlayStation's.</summary>
    public Rpcs3ViewModel Rpcs3 { get; } = new();

    /// <summary>Drives the Stats tab: cache-only aggregates, recomputed on tab selection.</summary>
    public StatsViewModel Stats { get; } = new();

    /// <summary>
    /// "42 s ago" / "5 min ago" — when Steam data was last fetched (any trigger).
    /// The platform logo beside it in the status bar carries the identity, so the
    /// text is the bare age (the old "S:" prefix moved into the logo, 0.46.12).
    /// </summary>
    [ObservableProperty]
    private string steamRefreshText = "never";

    [ObservableProperty]
    private string steamRefreshToolTip = "Last account/library sync: never\nLast achievement sync: never";

    private readonly SyncActivityTimestamps _steamSyncActivity = new();
    private string? _steamSyncAccountId;

    /// <summary>The status-bar ages start from the cache's stamps (0.54.60); see the Xbox twin.</summary>
    private void SeedSteamSyncAgesFromCache()
    {
        if (_cache is null || _settings.SteamId64 is null) return;
        _steamSyncActivity.SeedFrom(_cache.GetSyncStamps(_settings.SteamId64, null, null)
            .FirstOrDefault(stamp => stamp.Platform == "Steam"));
    }

    private void MarkSteamAccountRefreshed()
    {
        _steamSyncActivity.MarkAccount(DateTimeOffset.UtcNow);
        UpdateSteamRefreshText();
    }

    private void MarkSteamAchievementsRefreshed()
    {
        _steamSyncActivity.MarkAchievements(DateTimeOffset.UtcNow);
        UpdateSteamRefreshText();
    }

    private void UpdateSteamRefreshText()
    {
        SteamRefreshText = TimeText.Ago(_steamSyncActivity.Latest);
        SteamRefreshToolTip = TimeText.SyncToolTip(_steamSyncActivity);

        // The Steam tab-header outage dot (FeatureRequests #3), recomposed on the
        // same one-second clock as the sync ages — shared state only, no traffic.
        SteamServiceOutageText = ServiceOutageStatus.Line(
            ServiceHealthTracker.Steam,
            ServiceHealth.Current.OutageFor(ServiceHealthTracker.Steam),
            ServiceHealth.Current.TrippedCount) ?? "";
        SteamHasServiceOutage = SteamServiceOutageText.Length > 0;
    }

    /// <summary>The Steam tab-header outage dot (FeatureRequests #3): amber while
    /// Steam's Web API is tripped; unlocks still track from the local files.</summary>
    [ObservableProperty]
    private bool steamHasServiceOutage;

    [ObservableProperty]
    private string steamServiceOutageText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSteamTabVisible))]
    private bool isConfigured;

    [ObservableProperty]
    private string personaName = "";

    [ObservableProperty]
    private string statusMessage = "";

    [ObservableProperty]
    private bool isBusy;

    [ObservableProperty]
    private bool isUnlockBannerVisible;

    [ObservableProperty]
    private bool isRecentUnlocksOpen;

    [ObservableProperty]
    private string unlockBannerText = "";

    [ObservableProperty]
    private int recentUnlockCount;

    public string RecentUnlockButtonText =>
        RecentUnlockCount > 0 ? $"🏆 Unlocks ({RecentUnlockCount} new)" : "🏆 Unlocks";

    // Unlock history feed state: entries loaded from the cache so far (paging
    // offset for "Show more") and the keys already shown (dedupes a live insert
    // against a later batch). Rebuilt every time the panel opens.
    private int _unlockFeedDbLoaded;
    private readonly HashSet<string> _unlockFeedKeys = new(StringComparer.Ordinal);
    private bool _unlockFeedLoading;

    [ObservableProperty]
    private bool canShowMoreUnlocks;

    [ObservableProperty]
    private string searchText = "";

    /// <summary>Hides Steam games not confirmed to have achievements. Persisted via Settings > Steam.</summary>
    [ObservableProperty]
    private bool showOnlyAchievementGames;

    /// <summary>Hides games no longer in the Steam library (M-11). Persisted via Settings > Steam.</summary>
    [ObservableProperty]
    private bool hideInactiveGames;

    [ObservableProperty]
    private GameItemViewModel? selectedGame;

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

    /// <summary>
    /// Non-null when startup had to recover (or reset) unreadable settings;
    /// MainWindow surfaces it once after initialization (M-04).
    /// </summary>
    public string? SettingsLoadWarning { get; private set; }

    /// <summary>
    /// Non-null when startup restored or reset a damaged SQLite cache. Kept
    /// separate from settings recovery so each warning names the affected data.
    /// </summary>
    public string? CacheLoadWarning { get; private set; }

    /// <summary>
    /// Test seam (0.52.48): configures the Steam trio — settings, cache, client, provider —
    /// without the service spin-up production's configure path performs.
    /// </summary>
    /// <remarks>
    /// This view model's <see cref="InitializeAsync"/> loads settings from the REAL
    /// <see cref="SettingsStore"/> and opens the real cache, so no check can drive it — the
    /// same wall that kept `CHK-M9` a source pin and `0.52.42`'s Steam checks on pins after
    /// the Xbox seam (0.52.45) had already fallen. This mirrors exactly the fields
    /// <c>Configure</c> assigns for the achievement-load path and deliberately skips
    /// <c>LibrarySyncService</c> and the local watchers: a check must never start background
    /// sync or watch the machine's live Steam files. The path under test —
    /// <c>LoadAchievementsAsync</c> → provider → status line — is byte-identical either way.
    /// </remarks>
    /// <summary>
    /// The settings-only half of the same seam, for paths that touch nothing else — the
    /// "what's new" announcement being the first. Deliberately does NOT set
    /// <see cref="IsConfigured"/> or build a client: this exists so a check can drive the
    /// real startup entry point against its own <see cref="AppSettings"/> instead of the
    /// owner's. (Saves land in the check runner's quarantined data directory, which
    /// <c>Program.cs</c> redirects process-wide before any check runs.)
    /// </summary>
    internal void ConfigureSettingsForChecks(AppSettings settings) => _settings = settings;

    /// <summary>A cache alone, for checks that drive stored recaps with no platform configured (0.55.7).</summary>
    internal void ConfigureCacheForChecks(CacheDb cache) => _cache = cache;

    internal void ConfigureSteamForChecks(AppSettings settings, CacheDb cache, SteamWebApiClient client)
    {
        _settings = settings;
        _cache = cache;
        _client = client;
        _provider = new SteamAchievementProvider(
            client, cache, settings.SteamId64!, _provisionalSteamUnlocks);
        IsConfigured = true;
        // The REAL Fix B wiring, not a stub: checks drive the same seed, the same
        // raw-boundary confirm, and the same confirmed-marker persistence production uses.
        AttachProvisionalStore();
    }

    /// <summary>
    /// Fix B (v16, register item 23b): binds the in-memory provisional set to its durable
    /// twin for the CURRENT account — seeds pending markers a previous run left (the
    /// caveat and the 0.52.64 confirm sweep both survive the restart), and persists each
    /// confirmation by deleting its marker. Shared by the production Configure and the
    /// check seam so the checks exercise the real path.
    /// </summary>
    private void AttachProvisionalStore()
    {
        if (_cache is not { } cache || _settings.SteamId64 is not { } account) return;
        foreach (var (appId, apiName, unlockedAt) in cache.LoadSteamProvisionalUnlocks(account))
            _provisionalSteamUnlocks.Mark(appId, apiName, unlockedAt);
        _provisionalSteamUnlocks.Confirmed =
            (appId, apiName) => cache.ClearSteamProvisionalUnlock(account, appId, apiName);
    }

    /// <summary>
    /// False until the real settings replace the constructor's placeholder: in
    /// <see cref="InitializeAsync"/>, or through a check seam. Anything that WRITES settings
    /// must not run while this is false, because the placeholder is an empty
    /// <see cref="AppSettings"/> and saving it erases the file (code review STO-20,
    /// 26 September 2026, fixed in 0.55.34). The case that found it: a close that lands before
    /// InitializeAsync (a tray Exit or a Windows sign-out during the start-up delay) made
    /// <see cref="DisposeAsync"/> save the placeholder over settings.json, every key, token and
    /// account gone, and the next launch's own save then overwrote the .bak as well.
    /// </summary>
    internal bool SettingsLoaded => !ReferenceEquals(_settings, _unloadedSettings);

    /// <summary>
    /// The one place the app constructs its cache. A seam so a check can see which thread opens
    /// it and how often (STM-09); production never replaces it.
    /// </summary>
    internal Func<string?, CacheDb> CacheFactory { get; set; } =
        static steamAccountId => new CacheDb(AppPaths.CacheDbPath, steamAccountId);

    /// <summary>
    /// Opens the cache on a worker thread (code review STM-09 + STO-10): the initializer's
    /// integrity checks and verified backup copy are whole-file reads and writes. A refusal
    /// (a newer schema, a folder that cannot be written) still surfaces through the await.
    /// </summary>
    private async Task<CacheDb> OpenCacheAsync(string? steamAccountId)
    {
        var cache = await Task.Run(() => CacheFactory(steamAccountId));
        cache.ContentBatchCreated += OnContentBatchCreated;
        return cache;
    }

    public async Task InitializeAsync()
    {
        CancelForegroundLoads();
        var settings = SettingsStore.Load(out var settingsWarning);
        // Code review STM-09 + STO-10 (27 September 2026): opening the cache runs two
        // quick_checks and a verified backup copy, 300 to 550 ms on the owner's 23 MB cache, and
        // it ran on the UI thread before anything painted. It opens on a worker now. The real
        // settings and the cache are assigned together AFTER the wait, so for its length the view
        // model is in the state it already had before InitializeAsync (the start-up delay's state,
        // which everything reachable handles), never half-loaded.
        var cache = await OpenCacheAsync(settings.SteamId64);
        _settings = settings;
        // Before the restored recap cards below: an RPCS3 card's art is a local icon (M9).
        Rpcs3IconSource.Configure(settings);
        // CR-19 (audit finding #5): App.OnStartup already loaded settings once, to apply the theme
        // before any window exists, and that call discards its warning. Because a restore REPAIRS
        // settings.json in place, this second load then finds a readable file and reports nothing —
        // so the "settings recovered" MessageBox could never fire. Fall back to the warning the
        // earlier load left behind.
        SettingsLoadWarning = settingsWarning ?? SettingsStore.TakeRememberedWarning();
        _cache = cache;
        CacheLoadWarning = _cache.RecoveryWarning;
        ShowOnlyAchievementGames = _settings.SteamShowOnlyAchievementGames;
        HideInactiveGames = _settings.SteamHideInactiveGames;
        ApplyNotificationPreferences();
        _ = RunWeeklyBackupIfDueAsync();

        Stats.Configure(_settings, _cache);
        Stats.NamesProvider = () => (PersonaName, Xbox.Gamertag, Psn.OnlineId);
        // Before any watcher reports presence, so a game still running is seen as a REVIVAL
        // of the restored session rather than the start of a new one.
        RemoveCompanionRecaps();
        RestoreSessions();
        RestoreLastRecap();
        // Cheap: Debug probes staged-build/; a published build scans the Updates folder (0.55.2).
        RefreshStagedUpdate();
        // The mirror image: RELEASE-only, because the owner runs numbered candidates all day
        // and does not want his own launches interrupted — "Don't need this in the debug
        // version, but for the publish it would be good for others" (14 August 2026).
        OpenWhatsNewIfDue(RunningVersion(), AutoShowWhatsNew);

        // PlayStation starts first so its configured identity and cached
        // library are visible before any live platform initialization finishes.
        // Each initializer keeps its existing request behavior; only the waits
        // are concurrent instead of Steam -> Xbox -> PlayStation sequential.
        var startupTimer = System.Diagnostics.Stopwatch.StartNew();
        var startup = ConcurrentStartup.RunAsync(
            () => InitThenHealRecapsAsync("PlayStation", () => Psn.InitializeAsync(_settings, _cache)),
            () => InitThenHealRecapsAsync("Xbox", () => Xbox.InitializeAsync(_settings, _cache)),
            () => InitThenHealRecapsAsync("Steam", InitializeSteamAsync),
            // Through the same wrapper as the other three (0.55.14): it has no recaps to heal
            // until the session rung, and then it must not be the one platform that waits.
            () => InitThenHealRecapsAsync("RPCS3", () => Rpcs3.InitializeAsync(_settings, _cache)));
        // Every initializer sets its IsConfigured before its first await, so all three have
        // answered by the time RunAsync returns its task; the tabs can settle now (0.55.10).
        SettlePlatformTabs();
        await startup;
        DiagnosticLog.Current.WritePerf("Application", "Startup.Initialize", startupTimer.Elapsed);

        // Owner-reported 3 August 2026: the restored card read "All time 0 / 0" with a blank
        // art panel. The cards are built from the in-memory LIBRARY rows, and RestoreLastRecap
        // above runs BEFORE those rows exist — so every row-sourced field came back empty
        // while the cache-sourced "First unlock" line printed fine, which is what identified
        // it. The 0.51.5 shape ("every watcher starts before its library loads") in a new
        // consumer. Rebuilding here is the same call a finished session already makes, and
        // it healed his stale card in exactly this way when a new recap arrived.
        // Kept as the completion backstop even though 0.52.8's per-platform heals usually
        // beat it here.
        RefreshRecapHistory();
    }

    /// <summary>
    /// One platform's timed startup init, then a recap-strip heal the moment ITS rows exist
    /// (0.52.8, owner-reported 7 August 2026: the restored Division card showed "App 3749720"
    /// and a blank art panel for ~20 seconds). The heal below used to run only after ALL
    /// three inits — his log showed Steam's rows live at 781 ms while Xbox's 998-title walk
    /// took 20.6 s, so a Steam card sat stale behind a platform it does not use. The refresh
    /// is cheap (at most four stored recaps rebuilt from in-memory rows) and runs on the UI
    /// context, since ConcurrentStartup starts each initializer on the calling thread and
    /// nothing on this path detaches its continuations.
    /// </summary>
    private async Task InitThenHealRecapsAsync(string platform, Func<Task> initializer)
    {
        await TimedInitAsync(platform, initializer);
        MigrateThenHealRecaps();
    }

    private void MigrateThenHealRecaps()
    {
        MigrateRecapKeys();
        RefreshRecapHistory();
    }

    private static async Task TimedInitAsync(string platform, Func<Task> initializer)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        await initializer();
        DiagnosticLog.Current.WritePerf(platform, "Startup.Initialize", timer.Elapsed);
    }

    /// <summary>
    /// Coordinated shutdown (M-01): stops both UI timers, cancels the in-flight
    /// foreground operation, drains and disposes the Steam watcher and background
    /// sync, then disposes the Xbox and PlayStation view models. Idempotent and
    /// safe to call while initialization or background work is still running.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        // The away-digest watermark (0.50.7): everything earned while the app
        // was OPEN was observable live, so the next launch's "while you were
        // away" window starts here. Fail-soft — a save failure must never
        // block shutdown. Never before the load (STO-20, see SettingsLoaded).
        try
        {
            if (SettingsLoaded)
            {
                _settings.LastSeenUnlockAt = DateTimeOffset.Now;
                SettingsStore.Save(_settings);
            }
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            // 0.51.62, from independent review: this filter must cover the SAME failures
            // XboxRtaTokenPersistence treats as retryable, or an UnauthorizedAccessException here
            // escapes before Xbox.DisposeAsync below — taking the RTA token's last-chance retry
            // with it, in exactly the file-contention case that retry was written for. Everything
            // after this point is shutdown work that must run regardless of a failed save.
        }

        _refreshClock.Stop();
        _unlockBannerTimer.Stop();
        CancelForegroundLoads();
        // 0.55.104: the launch-time set check ends with the app; a read in flight is abandoned
        // (it stores nothing it has not finished) and given a moment to observe the cancel.
        _steamSetCheckCts.Cancel();
        if (LastSteamSetCheck is { } setCheck)
        {
            try { await setCheck.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (TimeoutException) { }
        }
        if (_watcher is not null)
        {
            await _watcher.DisposeAsync();
            _watcher = null;
        }
        if (_syncService is not null)
        {
            await _syncService.DisposeAsync();
            _syncService = null;
        }
        await Xbox.DisposeAsync();
        await Psn.DisposeAsync();
        await Rpcs3.DisposeAsync();
        // Every cache user above is drained; checkpoint the WAL into the main
        // database file so no recent writes are stranded in the sidecar.
        CacheDb.CloseAllConnections();
    }

    private Task InitializeSteamAsync()
    {
        var apiKey = SettingsStore.TryGetApiKey(_settings);
        if (_settings.IsConfigured && apiKey is not null)
        {
            Configure(apiKey);
            return LoadLibraryAsync();
        }

        IsConfigured = false;
        StatusMessage = "Not connected to Steam yet. Open Settings to get started.";
        return Task.CompletedTask;
    }

    private void Configure(string apiKey)
    {
        if (!string.Equals(_steamSyncAccountId, _settings.SteamId64, StringComparison.Ordinal))
        {
            _steamSyncActivity.Reset();
            _steamSyncAccountId = _settings.SteamId64;
            SeedSteamSyncAgesFromCache();
            UpdateSteamRefreshText();
            _provisionalSteamUnlocks.Clear();
        }
        // Buffered UI state belongs to the previously configured Steam account.
        _latestSteamStateAppId = null;
        _latestSteamState = null;
        _client = new SteamWebApiClient(App.Http, apiKey);
        // Local mode (0.54.16): state comes from the Steam client's own files on this PC
        // because the profile's game details are not public and the player endpoints
        // would refuse. Built here so the provider, walk, and watcher share one source.
        var localSource = _settings.SteamLocalMode
            ? new SteamLocalSource(_settings.SteamId64!)
            : null;
        _provider = new SteamAchievementProvider(
            _client, _cache!, _settings.SteamId64!, _provisionalSteamUnlocks, localSource);
        PersonaName = _settings.PersonaName ?? "";
        IsConfigured = true;
        AttachProvisionalStore();

        _syncService = new LibrarySyncService(
            _client, _cache!, _settings.SteamId64!, provisionalUnlocks: _provisionalSteamUnlocks,
            localSource: localSource);
        _syncService.GameSynced += (id, unlocked, total) => RunOnUi(() => OnGameSynced(id, unlocked, total));
        _syncService.GameTotalDiscovered += (id, total) => RunOnUi(() => OnGameTotalDiscovered(id, total));
        // The background sync only raises StateRefreshed after a successful live fetch.
        _syncService.StateRefreshed += (id, state) => RunOnUi(() => OnStateRefreshed(id, state, DataProvenance.Live));
        _syncService.ProgressChanged += (done, queued) => RunOnUi(() => OnSyncProgress(done, queued));
        _syncService.Finished += (succeeded, failed, total) => RunOnUi(() => OnSyncFinished(succeeded, failed, total));
        _syncService.Paused += reason => RunOnUi(() => StatusMessage = reason);
        _syncService.PrivacyBlocked += () => RunOnUi(OnSteamPrivacyBlocked);
        // A reconfigure is the user acting on the privacy banner (local mode ticked, or a
        // retry after fixing the setting): the next walk raises it again if it is still true.
        if (_syncProblemIsPrivacy) IsSyncProblemVisible = false;

        _watcher = new UnlockWatcher(
            _provider, () => _settings.PollIntervalSeconds, _settings.SteamId64!, _provisionalSteamUnlocks);
        _watcher.RunningGameChanged += id => RunOnUi(() => OnRunningGameChanged(id));
        _watcher.AchievementUnlocked += u => RunOnUi(() => OnAchievementUnlocked(u));
        _watcher.AchievementProvisionallyUnlocked += u => RunOnUi(() => OnProvisionalUnlock(u));
        _watcher.AchievementSyncConfirmed += u => RunOnUi(() => OnUnlockSyncConfirmed(u));
        _watcher.StateRefreshed += (id, state, provenance) => RunOnUi(() => OnStateRefreshed(id, state, provenance));
        _watcher.ProgressRefreshed += (id, progress) => RunOnUi(() => OnProgressRefreshed(id, progress));
        _watcher.StatusChanged += s => RunOnUi(() => StatusMessage = s);
        _watcher.Start();
    }

    [RelayCommand]
    private Task RefreshLibrary()
    {
        // Owner gesture (26 July 2026 rule): manual Refresh folds the "new progress"
        // highlights; the automatic tracked-counter refresh never does.
        _progressBaselines.Reset();
        RestampProgressBaselines();
        return LoadLibraryAsync();
    }

    [RelayCommand]
    private Task RefreshGame()
    {
        if (SelectedGame is { } game)
        {
            _progressBaselines.ResetGame(game.AppId.ToString(CultureInfo.InvariantCulture));
            RestampProgressBaselines();
            // 0.55.8: the per-game Refresh re-reads that game's hours too; it used to
            // refresh everything in the pane except the number in its header.
            _ = RefreshSteamPlaytimeAsync(game.AppId, afterExit: false);
        }
        return LoadAchievementsAsync(SelectedGame);
    }

    /// <summary>Folds the open rows' highlights after a manual baseline reset.</summary>
    private void RestampProgressBaselines()
    {
        if (SelectedGame is not { } game) return;
        var gameKey = game.AppId.ToString(CultureInfo.InvariantCulture);
        foreach (var row in Achievements)
        {
            if (row.ProgressCurrent is { } current)
                row.ProgressBaseline = _progressBaselines.Observe(gameKey, row.ApiName, current);
        }
    }

    [RelayCommand]
    private void SetFilter(string mode) => FilterMode = mode;

    [RelayCommand]
    private void ClearAchievementSearch() => AchievementSearchText = "";

    [RelayCommand]
    private void ClearLibrarySearch() => SearchText = "";

    /// <summary>Owner request (30 July 2026): the pane had no way back to its
    /// placeholder. Null rides the same load path as selection, so the open
    /// rows clear and any in-flight foreground load is cancelled.</summary>
    [RelayCommand]
    private void ClearSelectedGame() => SelectedGame = null;

    // Same visible-count rule as the Xbox/PlayStation messages (0.45.20);
    // counted against the backing list, never the live-shaped view.
    private string LoadedSummaryLine()
    {
        var visible = Games.Count(IsGameVisible);
        return visible < Games.Count
            ? $"Loaded {visible} games ({Games.Count - visible} hidden by your filters). Select one to see its achievements."
            : $"Loaded {visible} games. Select one to see its achievements.";
    }

    /// <summary>Test seam: checks must never open the modal rename dialog.
    /// Third argument: the Steam store suggestion, or null.</summary>
    internal Func<string, string, string?, string?> RenameGroupDialog { get; set; }
        = Views.RenameGroupWindow.Prompt;

    /// <summary>Test seam: the store suggestion lookup (decision B — fetched
    /// automatically, applied only when the owner confirms in the dialog).</summary>
    internal Func<uint, DateTimeOffset, Task<string?>> StoreSuggestionFetcher { get; set; }
        = (appId, observedAt) =>
            new SteamStoreCatalog(App.Http).SuggestDlcNameAsync(appId, observedAt);

    // ---- The DLC sorter (0.54.42, DLC separation Phase 6; the owner's design, 7 Sept 2026) ----

    /// <summary>Test seam: the sorter window. Checks never open it.</summary>
    internal Func<DlcSortViewModel, bool> DlcSortPresenter { get; set; } = Views.DlcSortWindow.Prompt;

    /// <summary>
    /// The sorter's store half (0.54.52): the list and blurb lookups with the session's
    /// answers (0.54.46). Shared with the Xbox pane, which asks it about a title's Steam twin.
    /// </summary>
    internal DlcStoreLookup DlcStore { get; } = new();

    /// <summary>
    /// Test seam (0.55.102): a game's Steam achievement sets from the public keyless schema.
    /// Keyless and outside the Steam budget question (Steam has none, owner rule 27 July 2026).
    /// </summary>
    /// <remarks>Null means the provider's own read (over the Steam client's HttpClient, so a
    /// check's fake handler answers it and the suite never reaches Steam).</remarks>
    internal Func<uint, CancellationToken, Task<SteamSetSchema?>>? SteamSetFetcher { get; set; }

    /// <summary>Games whose sets were read this run; a live open reads them once per run.</summary>
    private readonly HashSet<uint> _steamSetsRead = [];

    /// <summary>The selected game when its list is grouped by Steam's own sets, else null.</summary>
    private uint? _steamSetsShownFor;

    /// <summary>0.55.104: the shown set game's set headers whose sets the player cannot earn.</summary>
    private IReadOnlySet<string> _unownedSetLabels = new HashSet<string>();

    /// <summary>0.55.104: the shown set game has sets but no page verdict (private profile or
    /// local mode), so DLC sets count; the header count's tooltip says so (owner decision).</summary>
    private bool _steamSetVerdictMissing;

    /// <summary>
    /// Reads and stores the game's Steam sets once per run, on its first live open. A failed
    /// read stores nothing (the last good answer stays), and is not retried until the next run.
    /// </summary>
    private async Task RefreshSteamSetsAsync(uint appId, CancellationToken ct)
    {
        if (_cache is not { } cache || _settings.SteamId64 is not { } account) return;
        bool first;
        lock (_steamSetsRead) first = _steamSetsRead.Add(appId);
        if (!first) return;
        await ReadSteamSetsAsync(cache, account, appId, ct);
    }

    /// <summary>
    /// One game's sets (keyless) and, for a set game, Steam's per-set verdict for the player (the
    /// community page), each stored on success; the storage recount follows each save. A failed
    /// read stores nothing, so the last good answer stays.
    /// </summary>
    private async Task ReadSteamSetsAsync(CacheDb cache, string account, uint appId, CancellationToken ct)
    {
        var sets = SteamSetFetcher is { } fetch
            ? await fetch(appId, ct)
            : _provider is { } provider ? await provider.GetAchievementSetsAsync(appId, ct) : null;
        if (sets is null) return;
        await Task.Run(() => cache.SaveSteamSets(account, appId, sets, DateTimeOffset.UtcNow), CancellationToken.None);
        if (!sets.HasNamedSets) return;
        var progress = SteamSetProgressFetcher is { } fetchProgress
            ? await fetchProgress(appId, ct)
            : _provider is { } p ? await p.GetSetProgressAsync(appId, ct) : null;
        if (progress is null) return;
        await Task.Run(() => cache.SaveSteamSetProgress(account, appId, progress, DateTimeOffset.UtcNow), CancellationToken.None);
    }

    /// <summary>
    /// Test seam (0.55.104): Steam's per-set verdict for the player. Null means the provider's own
    /// read (over the Steam client's HttpClient, so a check's fake handler answers it).
    /// </summary>
    internal Func<uint, CancellationToken, Task<IReadOnlyList<SteamSetProgress>?>>? SteamSetProgressFetcher { get; set; }

    /// <summary>The launch-time set check's spacing between games (0.55.104; seam for checks).</summary>
    internal TimeSpan SteamSetCheckSpacing { get; set; } = TimeSpan.FromSeconds(1);

    private bool _steamSetCheckStarted;
    private readonly CancellationTokenSource _steamSetCheckCts = new();

    /// <summary>The running launch-time set check, for checks to await.</summary>
    internal Task? LastSteamSetCheck { get; private set; }

    /// <summary>
    /// The launch-time set check (0.55.104, owner decision "Launch check + first open"): once per
    /// run, after the Steam library is loaded, every game with achievements whose sets were never
    /// read or that was played since is read quietly, a second apart, newest played first, and its
    /// row takes the new counted pair. Keyless and Steam has no budget (owner rule 27 July 2026).
    /// One summary note at the end.
    /// </summary>
    internal void StartSteamSetCheck()
    {
        if (_steamSetCheckStarted || _cache is not { } cache || _settings.SteamId64 is not { } account) return;
        _steamSetCheckStarted = true;
        var ct = _steamSetCheckCts.Token;
        var ui = SynchronizationContext.Current;
        LastSteamSetCheck = Task.Run(async () =>
        {
            var asked = 0;
            var withSets = 0;
            try
            {
                var apps = cache.GetSteamSetCheckCandidates(account);
                foreach (var appId in apps)
                {
                    if (ct.IsCancellationRequested) return;
                    if (asked > 0) await Task.Delay(SteamSetCheckSpacing, ct).ConfigureAwait(false);
                    asked++;
                    lock (_steamSetsRead) _steamSetsRead.Add(appId);
                    await ReadSteamSetsAsync(cache, account, appId, ct).ConfigureAwait(false);
                    if (cache.GetSteamSets(account, appId) is { HasNamedSets: true }) withSets++;
                    var (cu, ctot) = cache.GetSteamCountedPair(account, appId);
                    var baseComplete = cache.IsSteamBaseSetComplete(account, appId); // 0.55.106
                    void Apply()
                    {
                        if (Games.FirstOrDefault(g => g.AppId == appId) is { } row) row.SetCounted(cu, ctot, baseComplete);
                    }
                    if (ui is null) Apply(); else ui.Post(_ => Apply(), null);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException)
            {
                DiagnosticLog.Current.WriteException("Steam", "Achievements.Sets.Check", ex, severity: "Warning");
            }
            DiagnosticLog.Current.WriteNote("Steam", "Achievements.Sets.Check",
                $"Background set check: read {asked} game(s); {withSets} use Steam achievement sets.");
        }, CancellationToken.None);
    }

    /// <summary>Test seam: the store's DLC list (one keyless call).</summary>
    internal Func<uint, Task<IReadOnlyList<StoreDlc>?>> StoreDlcListFetcher
    {
        get => DlcStore.ListFetcher;
        set => DlcStore.ListFetcher = value;
    }

    /// <summary>Test seam: a DLC's store blurb, for the names it introduces.</summary>
    internal Func<uint, Task<string?>> StoreBlurbFetcher
    {
        get => DlcStore.BlurbFetcher;
        set => DlcStore.BlurbFetcher = value;
    }

    private bool _dlcSortOpen;

    /// <summary>Header right-click: sort this group's achievements ("Base game" = the unbatched remainder).</summary>
    [RelayCommand]
    private Task SortDlcGroups(string? groupHeader)
    {
        if (SelectedGame is { } game && _steamSetsShownFor == game.AppId)
        {
            StatusMessage = SteamSetsOwnNamesMessage;
            return Task.CompletedTask;
        }
        return SortDlcAsync(SelectedGame, groupHeader, automatic: false);
    }

    /// <summary>0.55.102: why a Steam-named set offers no rename or sort.</summary>
    internal const string SteamSetsOwnNamesMessage =
        "Steam names this game's achievement sets itself, so they can't be renamed or sorted here.";

    /// <summary>Game-row right-click: sort everything in the game that has no confirmed name.</summary>
    [RelayCommand]
    private Task SortGameDlc(object? row)
    {
        if (row is GameItemViewModel game)
        {
            if (!ReferenceEquals(SelectedGame, game)) SelectedGame = game;
            return SortDlcAsync(game, null, automatic: false);
        }
        // 0.54.52: the shared row template reaches this command from every pane; an Xbox row
        // goes to the Xbox pane's sorter. PlayStation's groups are Sony's own.
        if (row is XboxGameItemViewModel xboxGame) return Xbox.SortGameDlcAsync(xboxGame);
        StatusMessage = "PlayStation trophy groups come from Sony; there is nothing to sort here.";
        return Task.CompletedTask;
    }

    /// <summary>
    /// Opens the sorter for a game: chooses the rows (<see cref="DlcSorter.Scope"/>), fetches the
    /// store's DLC list and, unless the window rule settles it, the newest blurbs, builds the
    /// proposal (<see cref="DlcSorter.Plan"/>), shows it, and applies what the user confirmed.
    /// </summary>
    /// <param name="automatic">
    /// True for the once-per-batch offer on opening a game with a fresh batch: silent when there
    /// is nothing to sort, and never stacked on a sorter already open.
    /// </param>
    internal async Task SortDlcAsync(GameItemViewModel? game, string? groupHeader, bool automatic)
    {
        if (game is null || _cache is null || _provider is null || _settings.SteamId64 is not { } account) return;
        if (_dlcSortOpen)
        {
            if (!automatic) StatusMessage = "The DLC sorter is already open, or still looking up the store.";
            return;
        }
        var snapshot = _provider.GetCachedGameAchievements(game.AppId);
        if (snapshot is null || snapshot.Defs.Count == 0)
        {
            if (!automatic) StatusMessage = $"{game.Name}: no achievement list is cached yet — open the game once, then try again.";
            return;
        }
        var batches = _cache.GetSteamContentBatches(account, game.AppId);
        var stamps = _cache.GetSteamDefBatchIds(account, game.AppId);
        var allKeys = snapshot.Defs.Select(d => d.ApiName).ToList();
        // 0.54.45: from the game row the sorter covers the whole game minus named groups; the
        // automatic offer (and the toast, which opens the game) covers the fresh batch only.
        var scope = DlcSorter.Scope(groupHeader, batches, stamps, allKeys, wholeGame: !automatic && groupHeader is null);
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
        try
        {
            var wanted = scope.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
            static DlcSortRow ToRow(AchievementDef d) =>
                new(d.ApiName, d.DisplayName.Length > 0 ? d.DisplayName : d.ApiName, d.Description);
            var rows = snapshot.Defs.Where(d => wanted.Contains(d.ApiName)).Select(ToRow).ToList();
            // 0.54.48: the named groups' rows ride along for the dialog (folded), never for the plan.
            var shown = new HashSet<string>(wanted, StringComparer.OrdinalIgnoreCase);
            foreach (var group in scope.Existing) shown.UnionWith(group.Keys);
            var allRows = snapshot.Defs.Where(d => shown.Contains(d.ApiName)).Select(ToRow).ToList();
            StatusMessage = $"Looking up {game.Name}'s DLC on the Steam store…";
            var store = await DlcStore.ListAsync(game.AppId, "Steam");
            if (store is null)
            {
                // 0.54.46: a store that did not answer is not a game with no DLC (the lookup
                // logged it); nothing opens, and the next opening asks again.
                StatusMessage = $"{game.Name}: the Steam store did not answer, so the sorter did not open. Try again in a minute.";
                return;
            }
            var intro = store.Count == 0
                ? scope.Intro + " The Steam store lists no DLC for this game, so there is nothing to suggest; you can still name groups yourself."
                : scope.Intro;
            var plan = await DlcStore.PlanAsync(rows, store, game.Name, scope, "Steam");
            var viewModel = new DlcSortViewModel(game.Name, intro, plan, allRows, offersDontAsk: automatic, existing: scope.Existing);
            StatusMessage = LoadedSummaryLine();
            if (!DlcSortPresenter(viewModel))
            {
                // 0.54.44: X and Not now postpone; only "Don't ask for this game" settles the offer.
                if (viewModel.DontAskAgain && await Task.Run(() => _cache.SettleSteamSortOffers(account, game.AppId)))
                    StatusMessage = $"{game.Name}: the sorter will not open by itself for this game again; the right-click menus still reach it.";
                return;
            }
            var groups = viewModel.Plan();
            var applied = await Task.Run(() => _cache.ApplySteamSortPlan(account, game.AppId, groups));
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

    /// <summary>Header right-click (Phase 3c): Steam batches rename; "Base
    /// game" is the unbatched remainder and has nothing durable to label. A
    /// dated delta batch auto-fetches a store suggestion first (Steam has no
    /// request budget) — shown, never applied without the owner's confirm.</summary>
    [RelayCommand]
    private async Task RenameContentGroup(string? groupHeader)
    {
        if (groupHeader is not { Length: > 0 } || SelectedGame is not { } game ||
            _cache is null || _settings.SteamId64 is not { } account)
            return;
        if (_steamSetsShownFor == game.AppId)
        {
            StatusMessage = SteamSetsOwnNamesMessage;
            return;
        }
        var batches = _cache.GetSteamContentBatches(account, game.AppId);
        if (batches.Values.FirstOrDefault(b => b.DisplayLabel.Equals(
                groupHeader, StringComparison.Ordinal)) is not { } batch)
        {
            StatusMessage =
                "Only \"Title Update\" groups can be renamed: \"Base game\" is everything else.";
            return;
        }
        string? suggestion = null;
        if (batch.Source.Equals("delta", StringComparison.OrdinalIgnoreCase))
            suggestion = await StoreSuggestionFetcher(game.AppId, batch.ObservedAt);
        if (RenameGroupDialog(game.Name, batch.Label, suggestion) is not { } newLabel) return;
        _cache.RenameSteamContentBatch(account, game.AppId, batch.BatchId, newLabel);
        _ = LoadAchievementsAsync(game); // repaint under the owner's label
    }

    [RelayCommand(CanExecute = nameof(CanViewRunningGame))]
    private void ViewRunningGame()
    {
        var game = Games.FirstOrDefault(g => g.AppId == _runningAppId);
        if (game is not null)
        {
            SearchText = "";
            SelectedGame = game;
        }
    }

    private bool CanViewRunningGame() =>
        _runningAppId is { } id && Games.Any(g => g.AppId == id);

    [RelayCommand]
    private void OpenGuide(AchievementItemViewModel? item)
    {
        if (item is null) return;
        var gameName = item.GameName.Length > 0 ? item.GameName : SelectedGame?.Name;
        if (gameName is null) return;
        var query = Uri.EscapeDataString($"\"{gameName}\" \"{item.DisplayName}\" achievement guide");
        Process.Start(new ProcessStartInfo($"https://www.google.com/search?q={query}")
        {
            UseShellExecute = true,
        });
    }

    /// <summary>Feeds the Settings > Steam problem-games list; empty when Steam is unconfigured.</summary>
    public IReadOnlyList<SteamUnresolvedGame> ListUnresolvedSteamGames() =>
        _cache is not null && _settings.SteamId64 is { } accountId
            ? _cache.ListUnresolvedSteamGames(accountId)
            : [];

    /// <summary>The Health tab's content (0.50.4): cache + settings + diagnostics only.</summary>
    private IReadOnlyList<HealthLine> BuildHealthReport() =>
        _cache is { } cache
            ? HealthReport.Build(_settings, cache, Xbox.RtaHealthLine(),
                ListUnresolvedSteamGames().Count,
                xboxRtaConnected: Xbox.IsRtaConnectedForHealth,
                presenceLine: Xbox.PresenceHealthLine())
            : [new HealthLine("Cache", "not open")];

    /// <summary>Manually excludes a game from automatic achievement checks, or re-includes it.</summary>
    public void SetSteamAchievementSkip(uint appId, bool skip)
    {
        if (_cache is not null && _settings.SteamId64 is { } accountId)
            _cache.SetSteamAchievementSkip(accountId, appId, skip);
    }

    /// <summary>
    /// Shows the settings panel; MainWindow supplies the top-right drawer
    /// (owner request, 31 July 2026 — replaced the modal Settings window).
    /// The task completes with true when Test &amp; Save closed the panel.
    /// </summary>
    internal Func<Views.SettingsPanel, Task<bool>>? SettingsHost { get; set; }

    /// <summary>
    /// Shows the first-run welcome and returns what was chosen. Set by the window, on the
    /// <see cref="SettingsHost"/> precedent, so the decision logic below can be driven by a
    /// check without standing up WPF.
    /// </summary>
    internal Func<AppSettings, Func<Views.WelcomeChoice, string, string, Task<SetupResult>>, Task<Views.WelcomeChoice>>? WelcomeHost { get; set; }

    /// <summary>
    /// True while not one platform is connected. Drives the "Set up a platform" button, which
    /// is what stops a remembered skip becoming a dead end.
    /// </summary>
    [ObservableProperty]
    private bool hasNoPlatformConnected;

    /// <summary>
    /// "Hide platforms that are not set up" (0.55.10, owner request 21 September 2026; default
    /// off, and off is exactly the app before the option existed). On, a platform that is not
    /// connected loses its MAIN tab only: Stats and Recap stay, and Stats keeps showing cached
    /// data. The rule itself is <see cref="PlatformTabVisibility"/>.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSteamTabVisible), nameof(IsXboxTabVisible), nameof(IsPsnTabVisible), nameof(IsRpcs3TabVisible))]
    private bool hideUnconfiguredPlatforms;

    public bool IsSteamTabVisible => PlatformTabVisibility.ShowTab(HideUnconfiguredPlatforms, IsConfigured);
    public bool IsXboxTabVisible => PlatformTabVisibility.ShowTab(HideUnconfiguredPlatforms, Xbox.IsConfigured);
    public bool IsPsnTabVisible => PlatformTabVisibility.ShowTab(HideUnconfiguredPlatforms, Psn.IsConfigured);
    public bool IsRpcs3TabVisible => PlatformTabVisibility.ShowTab(HideUnconfiguredPlatforms, Rpcs3.IsConfigured);

    /// <summary>The Get started tab: shown only while the option has hidden all three platform tabs.</summary>
    public bool IsGetStartedTabVisible => PlatformTabVisibility.ShowGetStarted(
        HideUnconfiguredPlatforms, PlatformTabStates());

    /// <summary>
    /// Every platform tab with whether its platform is set up, IN TAB ORDER (0.55.11). This
    /// list is the one place the rule learns which platforms exist: a new platform adds a line
    /// here, a TabItem, and its entry in the window's key map.
    /// </summary>
    private (string Key, bool Configured)[] PlatformTabStates() =>
    [
        (PlatformTabVisibility.Steam, IsConfigured),
        (PlatformTabVisibility.Xbox, Xbox.IsConfigured),
        (PlatformTabVisibility.PlayStation, Psn.IsConfigured),
        (PlatformTabVisibility.Rpcs3, Rpcs3.IsConfigured),
    ];

    /// <summary>
    /// Raised when a platform tab may have appeared or gone, so the window can move the
    /// selection off a tab that was just hidden. Held back until startup has asked all three
    /// platforms whether they are configured: each answers synchronously but one after another,
    /// and resolving in between would land a Steam + PlayStation user on PlayStation.
    /// </summary>
    internal event Action? PlatformTabsChanged;

    private bool _platformTabsSettled;

    /// <summary>Takes and returns a <see cref="PlatformTabVisibility"/> key, never a position.</summary>
    internal string ResolveSelectedTab(string selected) => PlatformTabVisibility.ResolveSelection(
        selected, HideUnconfiguredPlatforms, PlatformTabStates());

    partial void OnHideUnconfiguredPlatformsChanged(bool value) => AnnouncePlatformTabsChanged();

    partial void OnIsConfiguredChanged(bool value) => AnnouncePlatformTabsChanged();

    /// <summary>Startup's "all three have answered" moment; internal so a check can reach it.</summary>
    internal void SettlePlatformTabs()
    {
        _platformTabsSettled = true;
        PlatformTabsChanged?.Invoke();
    }

    private void AnnouncePlatformTabsChanged()
    {
        OnPropertyChanged(nameof(IsGetStartedTabVisible));
        if (_platformTabsSettled) PlatformTabsChanged?.Invoke();
    }

    /// <summary>
    /// Whether the welcome should appear on its own. Static and settings-only on purpose: this
    /// is the whole rule, and a check can drive every combination of it directly.
    /// </summary>
    internal static bool ShouldShowWelcome(AppSettings settings) =>
        settings.HasNoPlatformConnected && !settings.OnboardingSkipped;


    /// <summary>
    /// Called once after startup. Offers the welcome on a fresh install, and remembers a skip
    /// so it is never asked twice (owner decision, 15 August 2026).
    /// </summary>
    internal async Task ShowWelcomeIfFirstRunAsync()
    {
        HasNoPlatformConnected = _settings.HasNoPlatformConnected;
        if (!ShouldShowWelcome(_settings) || WelcomeHost is not { } host) return;
        await RunWelcomeAsync(host);
    }

    /// <summary>
    /// The manual entry point. Ignores <see cref="AppSettings.OnboardingSkipped"/> entirely: a
    /// skip suppresses the automatic appearance, never the user asking for it.
    /// </summary>
    [RelayCommand]
    private async Task StartOnboarding()
    {
        // Not while start-up is still reading the files (see OpenSettings).
        if (!SettingsLoaded || WelcomeHost is not { } host) return;
        await RunWelcomeAsync(host);
    }

    private async Task RunWelcomeAsync(
        Func<AppSettings, Func<Views.WelcomeChoice, string, string, Task<SetupResult>>, Task<Views.WelcomeChoice>> host)
    {
        var choice = await host(_settings, ConnectPlatformAsync);
        if (choice == Views.WelcomeChoice.Skipped)
        {
            _settings.OnboardingSkipped = true;
            SettingsStore.Save(_settings);
        }

        // The wizard writes settings itself, so reload and re-point everything exactly as a
        // Settings save does. Without this, a platform connected during setup would not appear
        // until the app restarted.
        await ReloadAfterSettingsChangeAsync();
        HasNoPlatformConnected = _settings.HasNoPlatformConnected;
    }

    /// <summary>
    /// Validates one platform's credential and saves it, for the first-run wizard. Delegates to
    /// <see cref="PlatformSetup"/>, which is also what the Settings panel's Apply methods use, so
    /// "what gets written when a credential is accepted" exists in exactly one place.
    /// </summary>
    internal Task<SetupResult> ConnectPlatformAsync(
        Views.WelcomeChoice platform, string firstInput, string secondInput) => platform switch
    {
        // Steam collects the key on its first step and the profile on its last, so both arrive
        // together here.
        Views.WelcomeChoice.Steam =>
            PlatformSetup.ConnectSteamAsync(_settings, App.Http, firstInput, secondInput),
        Views.WelcomeChoice.Xbox =>
            PlatformSetup.ConnectXboxAsync(_settings, App.Http, App.XboxRequests, secondInput),
        Views.WelcomeChoice.PlayStation =>
            PlatformSetup.ConnectPsnAsync(_settings, App.Http, secondInput),
        Views.WelcomeChoice.Rpcs3 =>
            Task.FromResult(PlatformSetup.ConnectRpcs3(_settings, secondInput)),
        _ => Task.FromResult(new SetupResult(false, "Nothing to connect.")),
    };

    [RelayCommand]
    private async Task OpenSettings()
    {
        // STM-09 (0.55.48): the window now answers clicks while start-up opens the cache on a
        // worker. Until the real settings arrive, the panel would edit the placeholder, and the
        // settings InitializeAsync assigns a moment later would overwrite what it showed.
        if (!SettingsLoaded || SettingsHost is not { } host) return;
        // Before the panel exists: it edits this very object in place, so a later snapshot
        // would already carry the Save (0.54.55).
        var settingsBefore = SettingsChange.Snapshot(_settings);
        var panel = new Views.SettingsPanel(
            _settings, ListUnresolvedSteamGames, SetSteamAchievementSkip,
            healthReport: BuildHealthReport,
            cacheIntegrityCheck: () => _cache?.RunIntegrityCheck() ?? "no cache open",
            showWhatsNew: ShowWhatsNewAgain,
            updateFolderChanged: RefreshStagedUpdate,
            checkForUpdates: () => CheckForUpdatesNow());
        var paletteBefore = ThemeManager.Current;
        var saved = await host(panel);
        // 0.54.34: the recap card is a bitmap painted under the palette of the moment, so a
        // saved colour change left it in the old colours until a Sync or a restart. The drawer
        // reverts any unsaved preview before it reports back, so a palette that differs here IS
        // a saved change, from either save button; the rebuild reads the local store only.
        if (ThemeManager.Current != paletteBefore)
        {
            RefreshRecapHistory();
            // UIX-16 (0.55.129): the Stats calendar's cells are converter-made brushes, baked at
            // conversion, so they are rebuilt too (they kept the old colours until a repaint).
            _ = Stats.RefreshAsync();
        }
        if (!saved && !panel.HasSaved) return;

        await ReloadAfterSettingsChangeAsync(settingsBefore);
    }

    /// <summary>
    /// Re-reads settings and re-points everything that holds them, after ANY path that writes
    /// them. Shared by the Settings panel and the first-run wizard: the wizard saves settings
    /// itself, and without this a platform connected during setup would not appear until the app
    /// was restarted.
    /// <para>
    /// 0.54.55 (owner design, 15 September 2026): given the snapshot taken before the drawer
    /// opened, a Save whose every changed field is app-only skips the platform half — no cache
    /// re-open, no Xbox or PlayStation reconfigure, no Steam reload, no watcher or sync restart —
    /// because those awaited library syncs were holding the Settings button for the length of an
    /// Xbox sync. The wizard passes no snapshot and always takes the full path.
    /// </para>
    /// </summary>
    internal async Task ReloadAfterSettingsChangeAsync(string? settingsBefore = null)
    {
        var reloaded = SettingsStore.Load();
        if (settingsBefore is not null)
        {
            var changed = SettingsChange.ChangedFields(settingsBefore, SettingsChange.Snapshot(reloaded));
            if (!SettingsChange.NeedsPlatformReconfigure(changed))
            {
                AdoptAppOnlySettings(reloaded);
                DiagnosticLog.Current.WriteNote("Application", "Settings.Reload",
                    $"app-only change ({changed.Count} field(s)); platforms kept as they were");
                return;
            }
            // Field NAMES only, never values (0.54.56): the 0.54.55 log could not say which field
            // had forced the full reload, and it turned out to be three re-encrypted credentials.
            DiagnosticLog.Current.WriteNote("Application", "Settings.Reload",
                $"full reload; changed: {string.Join(", ", changed)}");
        }
        CancelForegroundLoads();
        _settings = reloaded;
        // A Steam account validated in this settings session adopts an unmigrated legacy cache
        // without an app restart. Until 0.55.48 this RE-OPENED the cache, which re-ran the whole
        // start-up initializer on the UI thread (two quick_checks and a full verified backup) on
        // every platform Save, and a recovery there would have replaced the file under the
        // instance Xbox and PlayStation still hold, its warning read by nobody (code review
        // STM-09 + STO-10). The legacy hand-over is all the re-open was for, so the open cache
        // runs just that, off the dispatcher; there is one CacheDb for the life of the app.
        if (_cache is { } openCache)
        {
            var account = reloaded.SteamId64;
            await Task.Run(() => openCache.AdoptLegacySteamCache(account));
        }
        else
        {
            // Only a view model whose start-up never opened one (the check seams) gets here.
            _cache = await OpenCacheAsync(reloaded.SteamId64);
        }
        ShowOnlyAchievementGames = _settings.SteamShowOnlyAchievementGames;
        HideInactiveGames = _settings.SteamHideInactiveGames;
        foreach (var row in Achievements) row.ShowHiddenName = _settings.SteamShowHiddenNames;
        ApplyNotificationPreferences();
        // CR-17 (audit 2026-07 finding #6): Stats must be re-pointed at the SAME new instances every
        // other consumer just received. SettingsStore.Load returns a FRESH AppSettings object and the
        // line above opens a NEW CacheDb, but Configure was only ever called once, from
        // InitializeAsync — so StatsViewModel went on reading the startup objects for the rest of the
        // session. Its RefreshAsync runs on every visit to the tab, so re-selecting the tab
        // reproduced the stale numbers instead of clearing them.
        Stats.Configure(_settings, _cache);
        await Xbox.ReconfigureAsync(_settings);
        await Psn.ReconfigureAsync(_settings);
        await Rpcs3.ReconfigureAsync(_settings, _cache);

        if (_watcher is not null)
        {
            await _watcher.DisposeAsync();
            _watcher = null;
        }
        if (_syncService is not null)
        {
            await _syncService.DisposeAsync();
            _syncService = null;
        }

        var apiKey = SettingsStore.TryGetApiKey(_settings);
        if (apiKey is null || !_settings.IsConfigured)
        {
            _steamSyncActivity.Reset();
            _steamSyncAccountId = null;
            UpdateSteamRefreshText();
            _client = null;
            _provider = null;
            IsConfigured = false;
            PersonaName = "";
            Games.Clear();
            Achievements.Clear();
            _artHealRows = null;
            ClearSteamPresenceForDisconnect();
            StatusMessage = "Steam not connected. Xbox can still be used from its tab.";
            return;
        }
        Configure(apiKey);
        await LoadLibraryAsync();
    }

    /// <summary>
    /// The app-only half of a settings reload (0.54.55): the fresh object goes to everyone who
    /// holds one, the notification and startup preferences apply, and Stats re-points (its
    /// re-configure repaints the visible tab). Nothing platform-side is touched.
    /// </summary>
    private void AdoptAppOnlySettings(AppSettings settings)
    {
        _settings = settings;
        ApplyNotificationPreferences();
        if (_cache is { } cache) Stats.Configure(_settings, cache);
        Xbox.AdoptSettings(settings);
        Psn.AdoptSettings(settings);
        Rpcs3.AdoptSettings(settings);
    }

    internal const string SteamLibraryStorageFailureLine =
        "Couldn't read or save your Steam library in the app's local data. Refresh library to try again.";

    internal static string SteamGameStorageFailureLine(string gameName) =>
        $"Couldn't read or save {gameName} in the app's local data. Open the game again to retry.";

    private async Task LoadLibraryAsync()
    {
        if (_provider is null)
        {
            _libraryLoad.CancelCurrent();
            SetLibraryBusy(false);
            return;
        }
        using var operation = _libraryLoad.Begin();
        SetLibraryBusy(true);
        StatusMessage = "Loading your Steam library…";
        var perf = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var result = await _provider.GetOwnedGamesAsync(operation.Token);
            if (!operation.IsCurrent) return;
            var games = result.Value;
            var unread = Games.ToDictionary(g => g.AppId, g => g.UnreadUnlockCount);
            var inactive = _settings.SteamId64 is { } steamAccount && _cache is not null
                ? _cache.GetInactiveSteamAppIds(steamAccount)
                : new HashSet<uint>();
            Games.Clear();
            foreach (var game in games)
            {
                var item = new GameItemViewModel(game);
                if (unread.TryGetValue(game.AppId, out var count)) item.UnreadUnlockCount = count;
                item.IsInactive = inactive.Contains(game.AppId);
                Games.Add(item); // view sorts by last played
            }
            // Cached achievement counts must land BEFORE the loaded-message below:
            // freshly built rows have unknown totals, and with "only achievement
            // games" on, the visibility filter rejects every unknown row — the
            // 0.45.20/0.45.21 message counted zero visible games under a list that
            // filled in moments later when StartLibrarySync applied these counts.
            if (_cache is not null && _settings.SteamId64 is { } countsAccount)
            {
                var counts = _cache.GetGameSyncInfo(countsAccount);
                var unseenBatches = _cache.GetSteamAppsWithUnseenBatches(countsAccount);
                var unobtainable = _cache.GetSteamUnobtainableLockedCounts(countsAccount);
                foreach (var game in Games)
                {
                    if (counts.TryGetValue(game.AppId, out var c) && c.Total is { } total)
                    {
                        if (c.UnlockedKnown) game.SetCounts(c.Unlocked, total);
                        else game.SetTotalOnly(total);
                        game.SetCounted(c.CountedUnlocked, c.CountedTotal, c.BaseSetComplete); // 0.55.104, 0.55.106
                    }
                    game.HasUnseenContentBatch = unseenBatches.Contains(game.AppId);
                    game.UnobtainableLockedCount =
                        unobtainable.TryGetValue(game.AppId, out var u) ? u : 0;
                }
            }
            if (result.IsLive)
            {
                MarkSteamAccountRefreshed();
                StatusMessage = LoadedSummaryLine();
            }
            else
            {
                if (result.Failure is { } failure)
                    DiagnosticLog.Current.WriteException(
                        "Steam", "Library.Load.CacheFallback", failure, severity: "Warning");
                StatusMessage = $"Steam is unavailable ({result.Failure?.Message}) Showing {Games.Count} cached games; background sync is paused.";
            }
            DiagnosticLog.Current.WritePerf("Steam", "Library.Load", perf.Elapsed,
                $"{Games.Count} games, live={result.IsLive}");
            // The watcher may have announced the running game before the library
            // finished loading; recompute so the banner shows the real name.
            OnRunningGameChanged(_runningAppId);
            // 0.54.33 (User Request 5): the rows just changed, so every card built from them is
            // stale by definition; heal now rather than at the next restart. Local only.
            RefreshRecapHistory();
            if (result.IsLive)
            {
                StartLibrarySync();
                StartSteamSetCheck(); // 0.55.104: once per run, quiet, keyless
            }
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested)
        {
        }
        catch (SteamApiException ex)
        {
            DiagnosticLog.Current.WriteException("Steam", "Library.Load", ex);
            if (operation.IsCurrent) StatusMessage = ex.Message;
        }
        // Code review STM-28 (29 September 2026): the load reads and writes the cache while the
        // other platforms start and the weekly backup may be copying it. A storage failure (busy
        // past the timeout, a file problem) is not a SteamApiException, so it escaped the startup
        // task to the fatal handler and closed the whole app, the healthy platforms with it.
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or System.IO.IOException)
        {
            DiagnosticLog.Current.WriteException("Steam", "Library.Load", ex);
            if (operation.IsCurrent) StatusMessage = SteamLibraryStorageFailureLine;
        }
        finally
        {
            if (operation.IsCurrent) SetLibraryBusy(false);
        }
    }

    private async Task LoadAchievementsAsync(GameItemViewModel? game)
    {
        Achievements.Clear();
        // The art watch list follows the rows it tracks: cleared with them, recomputed
        // by AddContentGroupedItems when the new selection's rows build. A sync event
        // landing in this window must not adopt another game's defs into orphaned rows.
        _artHealRows = null;
        UnlockedCount = 0;
        TotalCount = 0;
        _rawUnlockedCount = 0;
        _rawTotalCount = 0;
        CompletionPercent = 0;
        if (game is null || _provider is null)
        {
            // IsBusy, not the achievements lane alone: a library load still running writes
            // its own summary when it lands, so the deselect must not write one now.
            var wasBusy = IsBusy;
            _foregroundLoad.CancelCurrent();
            SetAchievementsBusy(false);
            // Owner-reported (31 July 2026): deselecting a game left its status line
            // standing until the next repaint. Same rule as the Xbox pane; the
            // wasBusy and Games.Count gates have the same reasons there.
            if (game is null && !wasBusy && Games.Count > 0)
                StatusMessage = LoadedSummaryLine();
            return;
        }

        using var operation = _foregroundLoad.Begin();
        SetAchievementsBusy(true);
        StatusMessage = $"Loading achievements for {game.Name}…";
        var perf = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            // Cache-first paint (owner request, 21 July 2026): a previously viewed game shows
            // its cached achievements instantly, matching the Xbox/PlayStation presentation.
            // The live re-check below still always runs and repaints when it returns; the
            // cached paint stamps no freshness and makes no API request.
            // Opening the game acknowledges its content batches: the durable
            // glow clears here, not on the toast (which can be missed).
            // 0.54.42: a fresh batch also OFFERS the DLC sorter, after the live list is in
            // (below) — the owner's answer to "what happens if you miss the toast?": opening
            // the game brings the same dialog. 0.54.44: the offer is a durable per-batch state
            // (schema v18), not the glow — X and "Not now" only postpone it, so the game asks
            // again on its next open until Confirm, "Don't ask for this game", or a rename.
            var offerDlcSort = false;
            if (_cache is { } seenCache && _settings.SteamId64 is { } seenAccount)
            {
                offerDlcSort = await Task.Run(() => seenCache.HasPendingSteamSortOffer(seenAccount, game.AppId));
                if (!operation.IsCurrent) return;
                if (game.HasUnseenContentBatch)
                {
                    game.HasUnseenContentBatch = false;
                    await Task.Run(() => seenCache.MarkSteamContentBatchesSeen(seenAccount, game.AppId));
                    if (!operation.IsCurrent) return;
                }
            }

            // DLC separation Phase 4: an offline import attempt on EVERY open
            // (see XboxViewModel — the once-per-process throttle starved a
            // title whose PSN sibling grouped later; the import is cheap,
            // cached-data-only, and idempotent).
            if (_cache is { } importCache && _settings.SteamId64 is { Length: > 0 } steamAccount &&
                _settings.PsnAccountId is { Length: > 0 } psnAccount)
            {
                await Task.Run(() => ContentGroupImport.ImportForSteam(
                    importCache, steamAccount, game.AppId, game.Name, psnAccount));
                if (!operation.IsCurrent) return;
            }

            var cachedPaint = await Task.Run(() => _provider.GetCachedGameAchievements(game.AppId));
            if (!operation.IsCurrent) return;
            if (cachedPaint is { } cachedSnapshot && cachedSnapshot.Defs.Count > 0 &&
                SelectedGame?.AppId == game.AppId)
            {
                AddContentGroupedItems(cachedSnapshot);
                RecalculateCounts();
                AchievementsView.Refresh();
                StatusMessage = $"{game.Name}: showing cached achievements while re-checking with Steam…";
            }

            var result = await _provider.GetGameAchievementsAsync(game.AppId, operation.Token);
            if (!operation.IsCurrent) return;
            var snapshot = result.Value;
            if (!result.IsLive && result.Failure is { } failure)
                DiagnosticLog.Current.WriteException(
                    "Steam", "Achievements.Load.CacheFallback", failure, severity: "Warning");
            if (result.IsLive)
            {
                MarkSteamAchievementsRefreshed();
                // 0.52.64's pane-load confirm now lives INSIDE the provider, against the
                // RAW API answer (v16/Fix B, 14 Aug 2026): confirming here used the
                // returned snapshot, whose monotonic merge restores our own durable
                // local unlock — so a pending row confirmed itself with no evidence
                // from Steam. The provider receives _provisionalSteamUnlocks at
                // construction and retires markers only from Steam's verbatim state.
            }
            if (SelectedGame?.AppId != game.AppId) return; // user moved on while we were loading
            // 0.55.102: Steam's achievement sets, read once per run on the first live open,
            // before the repaint so the live list groups by them at once.
            if (result.IsLive)
            {
                await RefreshSteamSetsAsync(game.AppId, operation.Token);
                if (!operation.IsCurrent || SelectedGame?.AppId != game.AppId) return;
            }

            PaintTimer.LogWhenLaidOut("Steam", snapshot.Defs.Count);   // 0.54.53: add-to-laid-out, in the log
            Achievements.Clear(); // replace the cached paint with the live result
            // Batches re-resolve here rather than reusing the cached paint's —
            // the live fetch's save may have just created one.
            AddContentGroupedItems(snapshot);
            if (_latestSteamStateAppId == game.AppId && _latestSteamState is { } latest)
                ApplySteamStateToVisibleList(game.AppId, latest);
            RecalculateCounts();
            AchievementsView.Refresh();
            // The once-per-batch offer (0.54.42): the list is in, the batch is durable, the
            // sorter can now name it. Fire-and-forget; the sorter guards against stacking.
            // 0.55.102: never for a game Steam groups itself; the offer stays pending, so it
            // returns only if the developer ever removes the sets.
            if (offerDlcSort && _steamSetsShownFor != game.AppId) _ = SortDlcAsync(game, null, automatic: true);

            // Viewing a game gives us authoritative fresh counts for the list — but ONLY when
            // the fetch was LIVE. Audit round 1, verify-phase lead 4 (29 July, still open on
            // 11 August): the hard zero below was ungated, so opening a never-synced game while
            // Steam was failing sealed the row as "No achievements" and kept the sync walk away
            // from it until the game was played again. This is the THIRD appearance of the
            // class — 0.48.19 fixed it at the sync sink and 0.51.46 fixed the sibling
            // misclassification one layer up; this caller was never brought across.
            if (result.IsLive)
            {
                if (_settings.SteamLocalMode && snapshot.PlayerState.Count == 0 && _rawTotalCount > 0)
                {
                    // Local mode, no local data (0.54.16): the pane rendered the schema's
                    // rows in the locked style, but the truth is UNKNOWN — never move the
                    // row on it. A row with no counts keeps its honest "? / N"; one already
                    // carrying counts from better evidence keeps them.
                    if (game.AchievementUnlocked is null)
                        game.SetTotalOnly(Math.Max(_rawTotalCount, game.AchievementTotal ?? 0));
                }
                else
                {
                    game.SetCounts(_rawUnlockedCount, _rawTotalCount);
                    if (_rawTotalCount == 0)
                        _cache?.UpdateGameCounts(_settings.SteamId64!, game.AppId, 0, 0);
                }
            }
            else if (_rawTotalCount > 0)
            {
                // The in-memory sibling, found while fixing the write above and NOT part of the
                // original finding: SetCounts assigns RAW, so a cache fallback rendering fewer
                // rows than the library row knows about dragged the visible count down with it.
                // Xbox already refuses this — 0.48.33 / CR-10, "the pane may honestly render a
                // degraded response's fewer rows, but the library row must never move backwards
                // because of it". The Steam sibling was never written. Raise-only.
                game.SetCounts(
                    Math.Max(_rawUnlockedCount, game.AchievementUnlocked ?? 0),
                    Math.Max(_rawTotalCount, game.AchievementTotal ?? 0));
            }
            ApplyCountedFromCache(game); // 0.55.104: after the raw pair, whichever arm ran
            // …and an EMPTY cached snapshot touches the row not at all. This arm is load-bearing
            // and a Math.Max pair would NOT do the job: AchievementTotal is `int?`, where null
            // means "achievement support unknown" and 0 means "this game HAS none"
            // (GameItemViewModel.HasNoAchievements). Maxing null against 0 yields 0, so the
            // tidy-looking version would publish the very claim this candidate exists to stop —
            // just in memory instead of in storage.

            // Wording lives in Core so it can be checked on outcomes rather than grepped —
            // the inline form was CHK-M9, and restoring the name-and-counts prefix the owner
            // asked to be removed left the suite green twice.
            StatusMessage = _settings.SteamLocalMode && result.IsLive &&
                            snapshot.Defs.Count > 0 && snapshot.PlayerState.Count == 0
                ? SteamAchievementsStatus.LocalUnknownLine(game.Name)
                : SteamAchievementsStatus.Line(
                    result.IsLive, snapshot.Defs.Count, game.Name, result.Failure?.Message);
            DiagnosticLog.Current.WritePerf("Steam", "Achievements.Load", perf.Elapsed,
                $"{Achievements.Count} rows, live={result.IsLive}");
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested)
        {
        }
        catch (SteamApiException ex)
        {
            DiagnosticLog.Current.WriteException("Steam", "Achievements.Load", ex);
            if (operation.IsCurrent) StatusMessage = ex.Message;
        }
        // STM-28's sibling on the game view: opening a game writes the cache too (the seen
        // marks, the import, the snapshot save), and a click must not close the app either.
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or System.IO.IOException)
        {
            DiagnosticLog.Current.WriteException("Steam", "Achievements.Load", ex);
            if (operation.IsCurrent) StatusMessage = SteamGameStorageFailureLine(game.Name);
        }
        finally
        {
            if (operation.IsCurrent) SetAchievementsBusy(false);
        }
    }

    /// <summary>Test seam mirroring NowPlayingToastPresenter: checks must never
    /// construct a real toast window (game name, detail line, icon URL, click).</summary>
    internal Action<string, string, string?, Action> ContentBatchToastPresenter { get; set; }
        = Views.NotificationWindow.ShowContentBatch;

    /// <summary>Raised when the owner clicks a new-achievements toast; MainWindow
    /// activates itself, selects the platform tab, and shows the game.</summary>
    public event Action<string, string>? ContentBatchViewRequested;

    /// <summary>
    /// DLC separation Phase 3c: a save just created a dated content batch (the
    /// event fires on whatever thread saved — the background walk included), so
    /// announce it once, non-blockingly, in the app's toast vocabulary. The
    /// batch itself is already durable; this is only the messenger.
    /// </summary>
    private void OnContentBatchCreated(string platform, string titleKey, long batchId, int rowCount)
    {
        RunOnUi(() =>
        {
            string? gameName = null;
            if (platform == "steam" && uint.TryParse(titleKey, out var appId))
            {
                var row = Games.FirstOrDefault(g => g.AppId == appId);
                if (row is not null) row.HasUnseenContentBatch = true; // durable glow behind the 7 s toast
                gameName = row?.Name ?? (_settings.SteamId64 is { } account
                    ? _cache?.GetOwnedGame(account, appId)?.Name : null);
            }
            else if (platform == "xbox")
            {
                var row = Xbox.Games.FirstOrDefault(g =>
                    g.TitleId.Equals(titleKey, StringComparison.OrdinalIgnoreCase));
                if (row is not null) row.HasUnseenContentBatch = true;
                gameName = row?.Name;
            }
            var rows = rowCount == 1 ? "1 new achievement" : $"{rowCount} new achievements";
            // 0.54.42: the click opens the game, and opening a game with a fresh batch opens
            // the DLC sorter — so the toast can promise the sort. Steam first; Xbox since
            // 0.54.52 (its pane offers the same sorter on open). PlayStation's groups are Sony's.
            var promise = platform is "steam" or "xbox"
                ? "Click to sort them into a DLC group."
                : "Shown as a new group in the game's list.";
            ContentBatchToastPresenter(
                gameName ?? "A game in your library",
                $"{rows} found. {promise}",
                null,
                () => ContentBatchViewRequested?.Invoke(platform, titleKey));
        });
    }


    /// <summary>Toast click: show this Steam game (mirrors ViewRunningGame's shape).
    /// STM-12 (code review 26 September 2026): the "click to sort" toast for the game already open
    /// did nothing, because selecting the selected game raises no change and the open load had
    /// checked for the offer BEFORE its own fetch created the batch. It now asks the cache and
    /// opens the sorter the way a fresh open would.</summary>
    internal Task ShowGameByAppId(uint appId)
    {
        if (Games.FirstOrDefault(g => g.AppId == appId) is not { } game) return Task.CompletedTask;
        SearchText = "";
        if (ReferenceEquals(SelectedGame, game)) return OfferPendingDlcSortAsync(game);
        SelectedGame = game;
        return Task.CompletedTask;
    }

    private async Task OfferPendingDlcSortAsync(GameItemViewModel game)
    {
        if (_cache is not { } cache || _settings.SteamId64 is not { } account) return;
        var pending = await Task.Run(() => cache.HasPendingSteamSortOffer(account, game.AppId));
        if (pending && ReferenceEquals(SelectedGame, game)) await SortDlcAsync(game, null, automatic: true);
    }

    /// <summary>
    /// DLC separation Phase 3 (Steam): resolves the title's dated content
    /// batches, toggles the grouped presentation, and adds the rows. Steam has
    /// no launch split (no point values to anchor one), so a title groups only
    /// once a delta batch exists; everything unbatched is "Base game".
    /// </summary>
    private void AddContentGroupedItems(GameAchievementSnapshot snapshot)
    {
        IReadOnlyDictionary<string, long> batchIds = new Dictionary<string, long>();
        IReadOnlyDictionary<long, ContentBatch> batches = new Dictionary<long, ContentBatch>();
        SteamSetSchema? sets = null;
        if (_cache is not null && _settings.SteamId64 is { } account)
        {
            // 0.55.102 (owner decision 14 November 2026, layout A): a game whose developer has
            // named Steam achievement sets groups by Steam's own sets, which outrank the app's
            // dated batches and hand-sorted groups — no sorting by hand, no "Title Update N".
            sets = _cache.GetSteamSets(account, snapshot.AppId) is { HasNamedSets: true } named ? named : null;
            if (sets is null)
            {
                batchIds = _cache.GetSteamDefBatchIds(account, snapshot.AppId);
                if (batchIds.Count > 0)
                    batches = _cache.GetSteamContentBatches(account, snapshot.AppId);
            }
        }
        _steamSetsShownFor = sets is null ? null : snapshot.AppId;
        var progress = sets is not null && _cache is not null
            ? _cache.GetSteamSetProgress(_settings.SteamId64, snapshot.AppId)
            : [];
        _steamSetVerdictMissing = sets is not null && progress.Count == 0;
        _unownedSetLabels = sets is null
            ? []
            : sets.Sets.Where(s => !s.IsBase && progress.Count > 0 && !progress.Any(p => p.GroupId == s.GroupId && p.Achievable))
                .Select(SteamSetSchema.Label).ToHashSet(StringComparer.Ordinal);
        ApplyContentGrouping(sets is not null || batchIds.Count > 0);
        foreach (var item in sets is null ? BuildItems(snapshot, batchIds, batches) : BuildItems(snapshot, sets, progress))
            Achievements.Add(item);

        // The art auto-heal's watch list (owner-approved 9 Aug 2026, third occurrence:
        // the Division twice, then ReStory): rows built while Valve had not generated
        // the schema's icon fields — the ~1.5 h clock — used to sit blank until a
        // manual Refresh or a restart. Every row-build passes through here, so this is
        // the single place the list is computed; for the 99% case it is empty and the
        // 1 s tick below does nothing. The probe stamp starts NOW because this build's
        // own live fetch (just completed or imminent) already was the first probe.
        _artHealRows = Achievements.Where(a =>
            a.IconUrl.Length == 0 || a.IconGrayUrl.Length == 0).ToList();
        _artHealAppId = snapshot.AppId;
        _lastArtProbeAt = DateTimeOffset.Now;
    }

    /// <summary>How often the art heal re-fetches a truly artless selected game's
    /// schema. Valve generates icon fields within ~1.5 h of a new title appearing
    /// (the Division four-clocks fact), so ten minutes notices within one cycle of
    /// that without meaningful spend — Steam Web API calls are outside the budget
    /// discipline (owner rule, 27 July 2026), and the probe stops the moment art
    /// arrives or the game is deselected.</summary>
    private static readonly TimeSpan SteamArtProbeInterval = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The 1 s clock's art-heal gate. Probes ONLY while some row lacks its COLOUR icon
    /// — the blank-square case; a grey-only gap already renders the 0.52.6 greyscaled
    /// stand-in and upgrades free of charge when other traffic lands — and at most once
    /// per <see cref="SteamArtProbeInterval"/>, through the ordinary provider path so
    /// the fetch saves defs exactly like any library check.
    /// </summary>
    private void TickSteamArtHeal()
    {
        if (_artHealRows is not { Count: > 0 } rows || _artProbeInFlight) return;
        if (_provider is null || SelectedGame is not { } game || game.AppId != _artHealAppId) return;
        if (!rows.Any(r => r.IconUrl.Length == 0)) return;
        var now = DateTimeOffset.Now;
        if (now - _lastArtProbeAt < SteamArtProbeInterval) return;
        // Stamped at ATTEMPT (the 0.52.37 idiom): a failing probe must pace, not spin.
        _lastArtProbeAt = now;
        _artProbeInFlight = true;
        _ = ProbeSelectedArtAsync(game.AppId);
    }

    // STM-15 (code review 26 September 2026): this caught only SteamApiException, but the save at
    // the end of the provider path can throw SqliteException (busy beyond the timeout while the
    // walk writes), and anything else vanished into an unobserved task with no diagnostics line.
    // The sibling fire-and-forget (RefreshSteamPlaytimeAsync) catches everything for that reason.
    [SuppressMessage("Design", "CA1031", Justification =
        "A fire-and-forget probe: every failure is logged, and the next probe retries.")]
    internal async Task ProbeSelectedArtAsync(uint appId)
    {
        try
        {
            // The ordinary provider path: fetches schema+state live and SAVES the
            // snapshot, so the cache heals even if the user deselects mid-flight.
            await _provider!.GetGameAchievementsAsync(appId);
            RunOnUi(TryAdoptSelectedArt);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current.WriteException(
                "Steam", "Art.Probe", ex, severity: "Warning");
        }
        finally
        {
            _artProbeInFlight = false;
        }
    }

    /// <summary>
    /// Adopts freshly persisted icon URLs into the open rows, in place — no rebuild,
    /// no scroll jump, the bindings repaint via <see cref="AchievementItemViewModel
    /// .AdoptArt"/>'s notifications. Runs after this pane's own probe and after a
    /// background library sync touches the selected game; reads only the CACHE the
    /// fetch just saved, so it is free and always safe to call.
    /// </summary>
    private void TryAdoptSelectedArt()
    {
        if (_artHealRows is not { Count: > 0 } rows || _provider is null) return;
        if (SelectedGame is not { } game || game.AppId != _artHealAppId) return;
        if (_provider.GetCachedGameAchievements(game.AppId) is not { } snapshot) return;
        var defs = snapshot.Defs
            .GroupBy(d => d.ApiName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var adopted = 0;
        rows.RemoveAll(row =>
        {
            if (defs.TryGetValue(row.ApiName, out var def)
                && row.AdoptArt(def.IconUrl, def.IconGrayUrl))
            {
                adopted++;
            }
            // Fully healed rows leave the watch list; a still-gapped row stays for
            // the next sync or probe.
            return row.IconUrl.Length > 0 && row.IconGrayUrl.Length > 0;
        });
        if (adopted > 0)
        {
            DiagnosticLog.Current.WriteNote("Steam", "Art.AdoptLate",
                $"{adopted} achievement icons adopted late for app {game.AppId}: " +
                "Steam had not generated them when the rows were built");
        }
    }

    /// <summary>Mirror of PsnViewModel.ApplyContentGrouping.</summary>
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

    private IEnumerable<AchievementItemViewModel> BuildItems(
        GameAchievementSnapshot snapshot,
        IReadOnlyDictionary<string, long> batchIds,
        IReadOnlyDictionary<long, ContentBatch> batches)
    {
        var grouped = batchIds.Count > 0;
        return BuildItems(snapshot, apiName => !grouped
            ? new RowGroup("", 0)
            : new RowGroup(batchIds.TryGetValue(apiName, out var batchId) && batches.TryGetValue(batchId, out var batch)
                    ? batch.DisplayLabel
                    : "Base game",
                // 0.54.48: the order the owner left in the sorter (v19), else creation order.
                batchIds.TryGetValue(apiName, out var rankBatch)
                    ? (int)Math.Min(batches.TryGetValue(rankBatch, out var ranked) ? ranked.Rank : rankBatch, int.MaxValue - 1)
                    : 0));
    }

    /// <summary>A row's group and, for a Steam set game (0.55.104), how it counts.</summary>
    private readonly record struct RowGroup(
        string Name, int Rank, bool Counts = true, bool Archived = false, bool Unowned = false);

    /// <summary>The "Archived" group's header (owner decision 14 November 2026: always last).</summary>
    internal const string ArchivedGroupLabel = "Archived";

    /// <summary>
    /// 0.55.102: rows grouped by Steam's own achievement sets, in Steam's order. An achievement
    /// the stored sets do not list yet (added since they were read) sits in the base set.
    /// </summary>
    /// <remarks>
    /// 0.55.104 ("counts follow Steam", owner decisions 14 November 2026): an archived achievement
    /// (or one in an archived set) sits in the "Archived" group, always last, and never counts; the
    /// list filter hides it when it was never earned. A set the page's verdict says the player
    /// cannot earn (or leaves out) keeps its own header but its rows do not count and are dimmed.
    /// With no verdict read (private profile, local mode) every set counts.
    /// </remarks>
    private IEnumerable<AchievementItemViewModel> BuildItems(
        GameAchievementSnapshot snapshot, SteamSetSchema sets, IReadOnlyList<SteamSetProgress> progress) =>
        BuildItems(snapshot, apiName =>
        {
            if (sets.SetFor(apiName) is not { } set)
                return new RowGroup(SteamSetSchema.BaseLabel, int.MinValue);
            if (set.Archived || sets.Members[apiName].Archived)
                return new RowGroup(ArchivedGroupLabel, int.MaxValue, Counts: false, Archived: true);
            var unowned = !set.IsBase && progress.Count > 0
                && !progress.Any(p => p.GroupId == set.GroupId && p.Achievable);
            return new RowGroup(SteamSetSchema.Label(set), set.IsBase ? int.MinValue : set.Order,
                Counts: !unowned, Unowned: unowned);
        });

    private IEnumerable<AchievementItemViewModel> BuildItems(
        GameAchievementSnapshot snapshot, Func<string, RowGroup> groupFor)
    {
        var pins = _cache?.GetPins(_settings.SteamId64!, snapshot.AppId) ?? new HashSet<string>();
        var flags = _cache?.GetSteamFlags(_settings.SteamId64!, snapshot.AppId);
        _hiddenDetailsByApp.TryGetValue(snapshot.AppId, out var hiddenDetails);
        foreach (var def in snapshot.Defs)
        {
            snapshot.PlayerState.TryGetValue(def.ApiName, out var state);
            var overlaid = _provisionalSteamUnlocks.Overlay(snapshot.AppId, def.ApiName, state);
            double? percent = snapshot.GlobalPercent.TryGetValue(def.ApiName, out var p) ? p : null;
            // Only rows the schema left blank get the community lookup; already-fetched
            // details survive the live repaint through the session map.
            var needsHiddenDetails = def.Hidden && def.Description.Length == 0;
            string? knownDescription = null;
            if (needsHiddenDetails) hiddenDetails?.TryGetValue(def.ApiName, out knownDescription);
            // Auto-unpin, retroactive half (owner design 13 Aug 2026): an already-unlocked
            // pinned row is unpinned durably at load — the stored pin is deleted, not
            // hidden by the filter. Provisional local unlocks count: they are durable
            // and the player-state write is monotonic, so the row can never re-lock.
            var isPinned = pins.Contains(def.ApiName);
            if (isPinned && overlaid.State?.Unlocked == true)
            {
                _cache?.SetPinned(_settings.SteamId64!, snapshot.AppId, def.ApiName, false);
                isPinned = false;
            }
            var group = groupFor(def.ApiName);
            var item = new AchievementItemViewModel(def, overlaid.State, percent)
            {
                IsPinned = isPinned,
                GameName = SelectedGame?.Name ?? "",
                ProgressBaseline = overlaid.State?.ProgressCurrent is { } progressNow
                    ? _progressBaselines.Observe(
                        snapshot.AppId.ToString(CultureInfo.InvariantCulture),
                        def.ApiName, progressNow)
                    : null,
                IsProvisional = overlaid.IsProvisional,
                ShowHiddenName = _settings.SteamShowHiddenNames,
                ContentGroupName = group.Name,
                ContentGroupRank = group.Rank,
                CountsTowardCompletion = group.Counts,
                IsArchived = group.Archived,
                IsInUnownedSet = group.Unowned,
                RevealedDescription = knownDescription,
                HiddenDetailsResolver = needsHiddenDetails
                    ? row => ResolveHiddenDetailsAsync(snapshot.AppId, row)
                    : null,
            };
            if (flags is not null && flags.TryGetValue(def.ApiName, out var rowFlags))
                item.ApplyFlags(rowFlags);
            yield return item;
        }
        // Ordering lives in AchievementsView's sort descriptions.
    }

    /// <summary>Session cache of community hidden-details maps (API name → description) per game.</summary>
    private readonly Dictionary<uint, IReadOnlyDictionary<string, string>> _hiddenDetailsByApp = [];
    private readonly Dictionary<uint, Task<IReadOnlyDictionary<string, string>>> _hiddenDetailsFetches = [];

    /// <summary>
    /// Fetches the hidden-details map for a game (once per session; concurrent reveals
    /// share one request) and fills every visible row the schema left blank — masked
    /// rows keep masking what they now hold until their own explicit reveal. The
    /// clicked row's pending flag always clears, even on failure.
    /// </summary>
    private async Task ResolveHiddenDetailsAsync(uint appId, AchievementItemViewModel item)
    {
        try
        {
            var details = await GetHiddenDetailsMapAsync(appId);
            if (details.TryGetValue(item.ApiName, out var description))
                item.RevealedDescription = description;
            if (SelectedGame?.AppId != appId) return;
            foreach (var row in Achievements)
            {
                if (row.RevealedDescription is null && row.HiddenDetailsResolver is not null &&
                    details.TryGetValue(row.ApiName, out var other))
                {
                    row.RevealedDescription = other;
                }
            }
        }
        catch (Exception ex)
        {
            // The fetch itself fails soft; this guards the fire-and-forget boundary.
            DiagnosticLog.Current.WriteException("Steam", "HiddenDetails.Resolve", ex, severity: "Warning");
        }
        finally
        {
            item.IsRevealPending = false;
        }
    }

    private Task<IReadOnlyDictionary<string, string>> GetHiddenDetailsMapAsync(uint appId)
    {
        if (_hiddenDetailsByApp.TryGetValue(appId, out var cached)) return Task.FromResult(cached);
        if (_hiddenDetailsFetches.TryGetValue(appId, out var inFlight)) return inFlight;
        var fetch = FetchHiddenDetailsMapAsync(appId);
        // A synchronously completed fetch already ran its cleanup; don't re-register it.
        if (!fetch.IsCompleted) _hiddenDetailsFetches[appId] = fetch;
        return fetch;
    }

    private async Task<IReadOnlyDictionary<string, string>> FetchHiddenDetailsMapAsync(uint appId)
    {
        try
        {
            IReadOnlyDictionary<string, string> details = _provider is null
                ? new Dictionary<string, string>()
                : await _provider.GetHiddenAchievementDetailsAsync(appId);
            // An empty map is not cached, so a later explicit reveal can retry.
            if (details.Count > 0) _hiddenDetailsByApp[appId] = details;
            return details;
        }
        finally
        {
            _hiddenDetailsFetches.Remove(appId);
        }
    }

    [RelayCommand]
    private void TogglePin(AchievementItemViewModel? item)
    {
        if (item is null || !item.IsPinnable) return;
        if (item.StateKey.StartsWith("psn:", StringComparison.OrdinalIgnoreCase))
        {
            Psn.TogglePin(item);
            return;
        }
        // Before the Xbox fall-through below, which takes ANY other non-empty key.
        if (item.StateKey.StartsWith(Rpcs3ViewModel.StateKeyPrefix, StringComparison.OrdinalIgnoreCase))
        {
            Rpcs3.TogglePin(item);
            return;
        }
        if (item.StateKey.Length > 0)
        {
            Xbox.TogglePin(item);
            return;
        }
        if (SelectedGame is null || _cache is null) return;
        item.IsPinned = !item.IsPinned;
        _cache.SetPinned(_settings.SteamId64!, SelectedGame.AppId, item.ApiName, item.IsPinned);
    }

    /// <summary>This pane's tag filter (0.54.17); the popup binds to it.</summary>
    public TagFilterViewModel TagFilter { get; } = new();

    /// <summary>The selected game's change history (0.55.26): the Changes button beside Tags.</summary>
    public ContentChangeHistoryViewModel Changes { get; } = new();

    // The v12 flags (right-click menu, owner decision 1 Aug 2026): one command per
    // fixed flag because a MenuItem carries a single parameter, all routing by the
    // row's StateKey exactly like TogglePin. The vocabulary grew to six on
    // 31 August 2026 (tag-filter feature, same owner).
    [RelayCommand]
    private void FlagUnobtainable(AchievementItemViewModel? item) =>
        ToggleFlag(item, AchievementFlags.Unobtainable);

    [RelayCommand]
    private void FlagCoop(AchievementItemViewModel? item) =>
        ToggleFlag(item, AchievementFlags.Coop);

    [RelayCommand]
    private void FlagGlitched(AchievementItemViewModel? item) =>
        ToggleFlag(item, AchievementFlags.Glitched);

    [RelayCommand]
    private void FlagCampaign(AchievementItemViewModel? item) =>
        ToggleFlag(item, AchievementFlags.Campaign);

    [RelayCommand]
    private void FlagMultiplayer(AchievementItemViewModel? item) =>
        ToggleFlag(item, AchievementFlags.Multiplayer);

    [RelayCommand]
    private void FlagMissable(AchievementItemViewModel? item) =>
        ToggleFlag(item, AchievementFlags.Missable);

    private void ToggleFlag(AchievementItemViewModel? item, string flag)
    {
        if (item is null) return;
        if (item.StateKey.StartsWith("psn:", StringComparison.OrdinalIgnoreCase))
        {
            Psn.ToggleFlag(item, flag);
            return;
        }
        if (item.StateKey.StartsWith(Rpcs3ViewModel.StateKeyPrefix, StringComparison.OrdinalIgnoreCase))
        {
            Rpcs3.ToggleFlag(item, flag);
            return;
        }
        if (item.StateKey.Length > 0)
        {
            Xbox.ToggleFlag(item, flag);
            return;
        }
        if (SelectedGame is null || _cache is null) return;
        var next = !item.HasFlag(flag);
        item.SetFlagState(flag, next);
        _cache.SetSteamFlag(_settings.SteamId64!, SelectedGame.AppId, item.ApiName, flag, next);
        if (flag == AchievementFlags.Unobtainable && !item.Unlocked)
        {
            SelectedGame.UnobtainableLockedCount =
                Math.Max(0, SelectedGame.UnobtainableLockedCount + (next ? 1 : -1));
        }
    }

    private void RecalculateCounts()
    {
        // The raw pair is every listed row: the library row and storage take it (they stay
        // monotonic, "what Steam lists"). The header shows Steam's rule (0.55.104): only rows that
        // count (not archived, in a set the player can earn), when the game is grouped by sets.
        _rawTotalCount = Achievements.Count;
        _rawUnlockedCount = Achievements.Count(a => a.Unlocked);
        var counting = _steamSetsShownFor is not null && Achievements.Any(a => a.CountsTowardCompletion)
            ? Achievements.Where(a => a.CountsTowardCompletion).ToList()
            : null;
        TotalCount = counting?.Count ?? _rawTotalCount;
        UnlockedCount = counting?.Count(a => a.Unlocked) ?? _rawUnlockedCount;
        CompletionPercent = TotalCount > 0 ? UnlockedCount * 100.0 / TotalCount : 0;
        OnPropertyChanged(nameof(SteamCountToolTip));
        GroupCountsVersion++;
    }

    /// <summary>Every listed row, and how many are unlocked: what the library row and storage
    /// take (0.55.104; the header's TotalCount/UnlockedCount follow Steam's rule instead).</summary>
    private int _rawTotalCount;
    private int _rawUnlockedCount;

    /// <summary>Bumped when unlock state changes so group headers reconvert (0.50.1).</summary>
    [ObservableProperty]
    private int groupCountsVersion;

    /// <summary>
    /// Content-group header summary, computed over the FULL row set — never the
    /// filtered view, which would misreport under Locked/Unlocked/Pinned.
    /// </summary>
    public (string Text, bool Complete) GroupSummary(string groupName)
    {
        // 0.55.104 (owner decision, layout A): Steam's verdict speaks on the header.
        if (_steamSetsShownFor is not null && _unownedSetLabels.Contains(groupName))
            return (UnownedSetSummary, false);
        if (_steamSetsShownFor is not null && groupName == ArchivedGroupLabel)
            return (ArchivedSetSummary(Achievements.Count(a => a.IsArchived && a.Unlocked)), false);
        return ContentGroupSummary.Compose(Achievements
            .Where(a => a.ContentGroupName == groupName)
            .Select(a => (a.Unlocked, a.Gamerscore)));
    }

    /// <summary>0.55.104: an unowned DLC set's header (owner's mock wording).</summary>
    internal const string UnownedSetSummary = "Not owned, not counted";

    /// <summary>0.55.104: the Archived group's header, counting only what is shown (earned ones).</summary>
    internal static string ArchivedSetSummary(int earned) =>
        string.Create(CultureInfo.InvariantCulture, $"{earned} earned · not counted");

    /// <summary>
    /// 0.55.104 (owner decision: "Tooltip on the header"): on a set game whose Steam page could
    /// not be read (private profile or local mode), DLC sets keep counting; the header count's
    /// tooltip says why. Null otherwise (no tooltip).
    /// </summary>
    public string? SteamCountToolTip => _steamSetsShownFor is not null && _steamSetVerdictMissing
        ? SteamVerdictMissingToolTip
        : null;

    internal const string SteamVerdictMissingToolTip =
        "DLC sets count because Steam's achievements page isn't readable for this profile.";

    /// <summary>Test seam: the running-game activity timestamp source (deterministic in checks).</summary>
    internal Func<DateTimeOffset> RunningNow { get; set; } = static () => DateTimeOffset.UtcNow;

    /// <summary>Raised when the owner clicks a Steam now-playing toast; MainWindow
    /// activates itself, selects the Steam tab, and shows the running game.</summary>
    public event Action? NowPlayingViewRequested;

    private readonly NowPlayingToastGate _nowPlayingGate = new();

    /// <summary>Test seam: checks must never construct a real toast window
    /// (game name, detail line, icon URL, click action).</summary>
    internal Action<string, string, string?, Action> NowPlayingToastPresenter { get; set; }
        = Views.NotificationWindow.ShowNowPlaying;

    /// <summary>Raised when the owner clicks a session-recap toast; MainWindow activates
    /// itself and selects the Recap tab.</summary>
    public event Action? RecapViewRequested;

    /// <summary>Test seam: same contract as <see cref="NowPlayingToastPresenter"/>.</summary>
    internal Action<string, string, string?, Action> RecapToastPresenter { get; set; }
        = Views.NotificationWindow.ShowRecapReady;

    /// <summary>Test seam: same contract again, for the quiet-ending toast.</summary>
    internal Action<string, string, string?, Action> SessionEndedToastPresenter { get; set; }
        = Views.NotificationWindow.ShowSessionEnded;

    /// <summary>Test seam: the unlock toast (the last toast without one — 0.52.3). The
    /// default is the real fail-soft notification window.</summary>
    internal Action<UnlockedAchievement, bool, string> UnlockToastPresenter { get; set; }
        = static (unlock, provisional, celebration) => ShowToast(unlock, provisional, celebration);

    /// <summary>
    /// Test seam: the live settings object, for checks that must vary a toggle on a bare
    /// view model — the file-backed load only happens in <see cref="InitializeAsync"/>,
    /// which the toast checks deliberately never call, so until 0.51.64 every check ran
    /// at the defaults and a setting-gate could be deleted without reddening anything.
    /// Read-only and unread by the app itself.
    /// </summary>
    internal AppSettings SettingsForChecks => _settings;

    /// <summary>
    /// The version of a promoted build waiting to be applied, or null when there is none.
    /// Drives the header's update button (owner request, 4 August 2026).
    /// </summary>
    /// <remarks>
    /// Two sources feed it, never both. <b>Debug:</b> the promoted <c>staged-build/</c> beside
    /// the repository, by owner instruction of 4 August 2026 (*"i would not want this to be a
    /// thing in release builds or if i do ever share it with others"*). <b>Published (0.55.2):</b>
    /// the user's own Updates folder, which he asked for on 17 September 2026 once the app was
    /// public on GitHub, so a downloaded build can be applied from inside the app. A published
    /// build with no folder chosen stays exactly as it was: null forever, no button.
    /// </remarks>
    [ObservableProperty]
    private string? _stagedUpdateVersion;

    private int _stagedUpdateTicks;

    /// <summary>Seconds between looks: fifteen at the staged build, six hundred at the folder.</summary>
#if DEBUG
    internal const int UpdateCheckTicks = 15;
#else
    internal const int UpdateCheckTicks = 600;
#endif

    /// <summary>The folder build the button currently offers, when the source is the folder.</summary>
    private UpdateFolder.Candidate? _folderUpdate;

    /// <summary>Test seam: how an exe's version is read (the file header in the app).</summary>
    internal Func<string, string?> ExeVersionReader { get; set; } = static path =>
        System.Diagnostics.FileVersionInfo.GetVersionInfo(path).FileVersion;

    /// <summary>Test seam: the running version the folder scan compares against.</summary>
    internal string? RunningVersionForUpdates { get; set; }

    /// <summary>Test seam: where the folder update copies to and what it relaunches.</summary>
    internal (string TargetDir, string ExePath)? UpdateTargetForChecks { get; set; }

    /// <summary>Test seam: where a zip is unpacked before the swap.</summary>
    internal string? UpdateStagingRootForChecks { get; set; }

    /// <summary>
    /// Test seam: shows the confirm and completes with true to go ahead. ASYNC because the
    /// themed in-window confirm (0.51.56) cannot block the dispatcher the way a native
    /// MessageBox does — it has to wait for a click on the same thread that draws it.
    /// MainWindow replaces this with the themed overlay; the fallback keeps the command
    /// usable if no host is wired.
    /// </summary>
    internal Func<string, Task<bool>> UpdateConfirmPresenter { get; set; } = message =>
        Task.FromResult(System.Windows.MessageBox.Show(
            message, "Achievement Tracker", System.Windows.MessageBoxButton.OKCancel,
            System.Windows.MessageBoxImage.Question) == System.Windows.MessageBoxResult.OK);

    /// <summary>Test seam: starts the helper script (the exit that follows is <see cref="ExitRequester"/>).</summary>
    internal Action<string>? UpdateRunner { get; set; }

    /// <summary>Whether any platform is tracking a game, for the confirm dialog's warning.
    /// STM-10 (code review 26 September 2026): RPCS3 was missing, so an update could restart the
    /// app mid RPCS3 session without the warning.</summary>
    internal bool IsTrackingAGame() =>
        IsGameRunning || Xbox.IsGameRunning || Psn.IsGameRunning || Rpcs3.IsGameRunning;

    /// <summary>
    /// Looks for a build newer than this one: the promoted staged build in Debug, the Updates
    /// folder in a published build.
    /// </summary>
    internal void RefreshStagedUpdate()
    {
#if !DEBUG
        RefreshFolderUpdate();
#else
        try
        {
            var staged = StagedBuildDirectory();
            if (staged is null) { StagedUpdateVersion = null; return; }
            var dll = System.IO.Path.Combine(staged, "AchievementTracker.App.dll");
            if (!System.IO.File.Exists(dll)) { StagedUpdateVersion = null; return; }
            var newer = StagedBuildUpdate.AvailableVersion(
                System.Diagnostics.FileVersionInfo.GetVersionInfo(dll).FileVersion,
                System.Diagnostics.FileVersionInfo.GetVersionInfo(System.IO.Path.Combine(
                    AppContext.BaseDirectory, "AchievementTracker.App.dll")).FileVersion);
            StagedUpdateVersion = newer is null ? null : StagedBuildUpdate.DisplayVersion(newer);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            // A developer convenience must never be able to break startup.
            StagedUpdateVersion = null;
        }
#endif
    }

    /// <summary>
    /// Check for updates now (0.55.5, owner request 18 September 2026): the tray menu's item.
    /// Runs the same per-build look the tick runs, says what it found in the status bar, and
    /// answers whether a newer build is on offer so the tray can open the window for it.
    /// </summary>
    internal bool CheckForUpdatesNow() => CheckForUpdatesNow(RefreshStagedUpdate);

    // The refresh is a parameter so the runner, a Debug build, can drive the folder route.
    internal bool CheckForUpdatesNow(Action refresh)
    {
        refresh();
        StatusMessage = UpdateCheckMessage(StagedUpdateVersion, _settings.UpdateFolder, WindowsStartup.IsPublishedBuild);
        return StagedUpdateVersion is not null;
    }

    /// <summary>What a manual check says, kept pure for the runner.</summary>
    internal static string UpdateCheckMessage(string? found, string? folder, bool publishedBuild) =>
        found is not null ? $"Update to {found} is ready: use the Update button at the top."
        : publishedBuild && string.IsNullOrWhiteSpace(folder)
            ? "No Updates folder is set. Choose one in Settings to check for new builds."
        : "No newer build found. You're up to date.";

    /// <summary>
    /// The Updates folder scan (0.55.2), separated so the runner can drive it in Debug: the
    /// newest build in the folder that is newer than this one becomes the button's offer.
    /// Fail-soft, and a cleared folder clears the offer.
    /// </summary>
    internal void RefreshFolderUpdate()
    {
        try
        {
            var candidates = UpdateFolder.Scan(_settings.UpdateFolder, ExeVersionReader);
            _folderUpdate = UpdateFolder.NewerThan(candidates, RunningVersionForUpdates ?? RunningVersion());
            StagedUpdateVersion = _folderUpdate?.Version;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            _folderUpdate = null;
            StagedUpdateVersion = null;
        }
    }

    /// <summary>
    /// Applies the folder build the button offers: confirm, stage (a zip is unpacked), verify
    /// against its SHA256.txt, then hand off to the helper script that waits for this process
    /// to exit, copies the exe aside, copies the new files in and relaunches. A verification
    /// failure is a status-bar message and a log line, never a swap.
    /// </summary>
    internal async Task ApplyFolderUpdateAsync()
    {
        if (_folderUpdate is not { } candidate) return;
        if (!await UpdateConfirmPresenter(
                StagedBuildUpdate.ConfirmMessage(candidate.Version, IsTrackingAGame())).ConfigureAwait(true))
            return;
        try
        {
            var stagingRoot = UpdateStagingRootForChecks
                ?? System.IO.Path.Combine(System.IO.Path.GetTempPath(), UpdateFolder.StagingFolderName);
            var staged = UpdateFolder.Stage(candidate, stagingRoot);
            if ((UpdateFolder.Verify(staged) ?? UpdateFolder.VerifyVersion(staged, candidate, ExeVersionReader)) is { } problem)
            {
                StatusMessage = problem;
                DiagnosticLog.Current.WriteNote("Application", "Update.Verify", problem);
                return;
            }
            // Only the exe, onto the running exe's own name (0.55.56, D14/D15): the folder is not
            // copied, so nothing beside the exe is overwritten and a renamed exe really updates.
            var (_, exePath) = UpdateTargetForChecks ?? DefaultUpdateTarget();
            var script = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                $"achievementtracker-update-{Environment.ProcessId}.cmd");
            System.IO.File.WriteAllText(script, UpdateFolder.RestartScript(
                Environment.ProcessId, staged, exePath));
            RunUpdateScriptAndExit(script);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException
            or System.IO.InvalidDataException)
        {
            StatusMessage = "The update could not be prepared. See diagnostics.";
            DiagnosticLog.Current.WriteException("Application", "Update.Prepare", ex, severity: "Warning");
        }
    }

    private static (string TargetDir, string ExePath) DefaultUpdateTarget()
    {
        var exe = Environment.ProcessPath ?? System.IO.Path.Combine(AppContext.BaseDirectory, UpdateFolder.ExeName);
        var dir = System.IO.Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory;
        return (dir.TrimEnd(System.IO.Path.DirectorySeparatorChar), exe);
    }

    /// <summary>
    /// The app's real exit, set by the window to <c>MainWindow.RequestExit</c>, so an update
    /// restart runs the same bounded cleanup as the tray's Exit (review M11, 26 Sept 2026).
    /// WPF's <c>Application.Shutdown</c>, which the runner used to call, closes the window with
    /// its cancel ignored: the cleanup stopped at its first await (no WAL checkpoint, no Xbox
    /// sign-in save), and with Close to tray on it never started at all (no away-digest
    /// watermark). Null only without a window (checks), where WPF's shutdown is the fallback.
    /// </summary>
    internal Action? ExitRequester { get; set; }

    /// <summary>Starts the helper script, then exits so the script's wait for this process ends.</summary>
    private void RunUpdateScriptAndExit(string script)
    {
        (UpdateRunner ?? StartUpdateScript)(script);
        (ExitRequester ?? (() => System.Windows.Application.Current?.Shutdown()))();
    }

    private static void StartUpdateScript(string script)
    {
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c \"{script}\"",
            UseShellExecute = true,
            CreateNoWindow = true,
            WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
        });
    }

#if DEBUG
    /// <summary>The promoted-build folder beside the solution file, or null when not found.</summary>
    private static string? StagedBuildDirectory()
    {
        var dir = new System.IO.DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !System.IO.File.Exists(
                   System.IO.Path.Combine(dir.FullName, "AchievementTracker.slnx")))
        {
            dir = dir.Parent;
        }
        if (dir is null) return null;
        var staged = System.IO.Path.Combine(dir.FullName, StagedBuildUpdate.FolderName);
        return System.IO.Directory.Exists(staged) ? staged : null;
    }
#endif

    // ── "What's new" on the first launch of a new version (owner request, 14 August 2026,
    //    for the builds he shares with friends; placement chosen from rendered mocks — the
    //    centred dialog over a dimmed window). RELEASE-ONLY by default, so his own candidate
    //    launches stay silent. ──

    /// <summary>
    /// Whether a launch shows the dialog by itself. FALSE in Debug: the owner builds numbered
    /// candidates all day and asked not to be interrupted by his own release notes. The gate
    /// is a constant rather than a compile-time exclusion of the whole feature so the checks
    /// can drive the real path in Debug by passing <c>enabled: true</c>.
    /// </summary>
#if DEBUG
    internal const bool AutoShowWhatsNew = false;
#else
    internal const bool AutoShowWhatsNew = true;
#endif

    /// <summary>What is new in the range being shown, pooled across every build in it.</summary>
    /// <remarks>
    /// Four collections rather than one list of releases: the dialog stopped rendering a headed
    /// block per version on 23 August 2026, on the owner's objection that the build number is
    /// attribution the reader does not want (<i>"anyone using it would just go 'ok this is new'
    /// not 'this was new from 0.54.5'"</i>). CHANGELOG.md keeps the attribution.
    /// </remarks>
    public ObservableCollection<Core.Services.NoteItem> WhatsNewFeatures { get; } = [];

    public ObservableCollection<Core.Services.NoteItem> WhatsNewFixes { get; } = [];

    public ObservableCollection<Core.Services.NoteItem> WhatsNewImprovements { get; } = [];

    /// <summary>
    /// Unproven work from builds the reader ALREADY had, so an item cannot fall out of view the
    /// moment a newer build arrives while still being the thing that needs testing.
    /// </summary>
    public ObservableCollection<Core.Services.NoteItem> WhatsNewEarlierTesting { get; } = [];

    /// <summary>The ask under the carried-over list; bound rather than duplicated in XAML.</summary>
    public static string WhatsNewTestingAsk => Core.Services.ReleaseNotes.TestingAsk;

    [ObservableProperty]
    private bool hasWhatsNewFeatures;

    [ObservableProperty]
    private bool hasWhatsNewFixes;

    [ObservableProperty]
    private bool hasWhatsNewImprovements;

    [ObservableProperty]
    private bool hasWhatsNewEarlierTesting;

    /// <summary>
    /// True when the dialog was opened by hand and there is genuinely nothing to list, so the
    /// About button says so instead of showing an empty box. It can never be true on an update,
    /// because an update with nothing to say does not open the dialog at all.
    /// </summary>
    [ObservableProperty]
    private bool isWhatsNewEmpty;

    [ObservableProperty]
    private bool isWhatsNewOpen;

    [ObservableProperty]
    private string whatsNewLede = "";

    /// <summary>The running product version, "0.52.78" — the shape stored in settings.</summary>
    private static string RunningVersion()
    {
        var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
        return version is null ? "" : $"{version.Major}.{version.Minor}.{version.Build}";
    }

    /// <summary>
    /// Shows what changed since the version last run, and records the running one either way
    /// — so a FIRST install is silent but its next update is not. Never throws into startup:
    /// a settings write that fails leaves the dialog shown and simply re-announces next time,
    /// which is a far better failure than a launch that dies over release notes.
    /// </summary>
    internal void OpenWhatsNewIfDue(string? currentVersion, bool enabled)
    {
        var lastSeen = _settings.LastSeenVersion;
        RecordSeenVersion(currentVersion);
        if (!enabled) return;

        var merged = Core.Services.ReleaseNotes.Merge(
            Core.Services.ReleaseNotes.All, lastSeen, currentVersion);
        // HasNewWork, NOT !IsEmpty: the carried testing list is build-scoped, so it is non-empty
        // on a same-version relaunch too, and gating on it re-opened the dialog on every launch
        // of 0.54.10 (owner-reported 23 August 2026).
        if (!merged.HasNewWork) return;

        Present(merged, Core.Services.ReleaseNotes.Lede(lastSeen, currentVersion));
    }

    /// <summary>
    /// Re-opens the dialog on demand from Settings, About (owner request, 23 August 2026).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Shows the SAME range the update showed, rebuilt from the stored previous version, because
    /// that is what he asked for: <i>"show them what they saw so it stay consistent incase they
    /// want to recheck anything or mainly so they can see what is 'in testing' so they can help me
    /// confirm if something is working or if it breaks etc."</i>
    /// </para>
    /// <para>
    /// Falls back to the running build's own notes when there is no stored previous version — a
    /// first install, or settings written before 0.54.10 — so the button is never dead. If even
    /// that is empty it opens and says so, which is still an answer.
    /// </para>
    /// </remarks>
    public void ShowWhatsNewAgain()
    {
        var current = RunningVersion();
        var previous = _settings.PreviousSeenVersion;

        var merged = Core.Services.ReleaseNotes.Merge(
            Core.Services.ReleaseNotes.All, previous, current);
        var lede = Core.Services.ReleaseNotes.Lede(previous, current);
        if (merged.IsEmpty)
        {
            merged = Core.Services.ReleaseNotes.MergeCurrentBuild(
                Core.Services.ReleaseNotes.All, current);
            lede = Core.Services.ReleaseNotes.Lede(null, current);
        }

        Present(merged, lede);
    }

    private void Present(Core.Services.MergedNotes merged, string lede)
    {
        Fill(WhatsNewFeatures, merged.Features);
        Fill(WhatsNewFixes, merged.Fixes);
        Fill(WhatsNewImprovements, merged.Improvements);
        Fill(WhatsNewEarlierTesting, merged.EarlierTesting);

        HasWhatsNewFeatures = merged.HasFeatures;
        HasWhatsNewFixes = merged.HasFixes;
        HasWhatsNewImprovements = merged.HasImprovements;
        HasWhatsNewEarlierTesting = merged.HasEarlierTesting;
        IsWhatsNewEmpty = merged.IsEmpty;

        WhatsNewLede = lede;
        IsWhatsNewOpen = true;
    }

    private static void Fill(
        ObservableCollection<Core.Services.NoteItem> target,
        IReadOnlyList<Core.Services.NoteItem> items)
    {
        target.Clear();
        foreach (var item in items) target.Add(item);
    }

    /// <summary>Dismisses the dialog. The version was already recorded when it opened.</summary>
    public void DismissWhatsNew()
    {
        IsWhatsNewOpen = false;
        WhatsNewFeatures.Clear();
        WhatsNewFixes.Clear();
        WhatsNewImprovements.Clear();
        WhatsNewEarlierTesting.Clear();
    }

    private void RecordSeenVersion(string? currentVersion)
    {
        if (string.IsNullOrWhiteSpace(currentVersion)) return;
        if (string.Equals(_settings.LastSeenVersion, currentVersion, StringComparison.Ordinal)) return;
        // Bank the version being replaced BEFORE overwriting it: this is the only moment the
        // range the dialog was shown for still exists, and the About button replays it later.
        _settings.PreviousSeenVersion = _settings.LastSeenVersion;
        _settings.LastSeenVersion = currentVersion;
        try
        {
            SettingsStore.Save(_settings);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            // Deliberately swallowed: re-announcing one release is harmless, and the
            // settings-save retry path (0.51.x) owns telling him about a blocked write.
        }
    }

    /// <summary>
    /// Confirms, then hands off to a helper script that waits for this process to exit, swaps
    /// the promoted build in, and relaunches. No-op in Release.
    /// </summary>
    [RelayCommand]
    private async Task ApplyStagedUpdate()
    {
#if DEBUG
        if (StagedUpdateVersion is not { Length: > 0 } version) return;
        if (StagedBuildDirectory() is not { } staged) return;
        if (!await UpdateConfirmPresenter(
                StagedBuildUpdate.ConfirmMessage(version, IsTrackingAGame())).ConfigureAwait(true))
            return;

        var script = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
            $"achievementtracker-update-{Environment.ProcessId}.cmd");
        System.IO.File.WriteAllText(script, StagedBuildUpdate.RestartScript(
            Environment.ProcessId,
            staged,
            AppContext.BaseDirectory.TrimEnd(System.IO.Path.DirectorySeparatorChar),
            System.IO.Path.Combine(AppContext.BaseDirectory, "AchievementTracker.App.exe")));

        // Default runner is separated out so a check can drive the whole command without
        // starting a process or shutting the app down.
        RunUpdateScriptAndExit(script);
#else
        // A published build offers the Updates folder's build instead (0.55.2).
        await ApplyFolderUpdateAsync().ConfigureAwait(true);
#endif
    }

    /// <summary>
    /// Announces sessions that ended with nothing worth a card (owner request, 3 August
    /// 2026), so every tracked session produces exactly one signal.
    /// </summary>
    /// <remarks>
    /// Gated by the same setting as the recap toast: it is the same question — "tell me when
    /// a session ends" — and the two are mutually exclusive by construction, since the
    /// recorder banks a quiet ending only when it produced no card.
    /// </remarks>
    private void AnnounceQuietEndings()
    {
        // Audit 2026-08 `session-recap-5` (fixed 14 August 2026): the endings are drained
        // on EVERY tick — the setting gates the ANNOUNCEMENT, not the drain. Returning
        // before the drain banked endings while the toast was off, and the next OFF→ON
        // edge replayed every stale one at once ("Stopped tracking" toasts for sessions
        // hours dead). A signal fired into a deliberately muted channel is SPENT, not
        // banked — the same discard the card branch has always applied when the setting
        // is off, so "exactly one signal per session" now means one thing in both.
        var endings = Sessions.DrainQuietEndings();
        if (!_settings.ShowRecapToast) return;
        foreach (var ended in endings)
        {
            SessionEndedToastPresenter(
                ended.GameName, "Stopped tracking: nothing new earned", null,
                () => RecapViewRequested?.Invoke());
        }
    }

    // 0.52.2 (owner-reported 6 August 2026: "App 3749720" for The Division Resurgence, and
    // refreshing the library did not fix it): Steam titles the library APIs don't list resolve
    // their name once via the keyless store catalog. Tri-state per app id: PENDING suppresses
    // every announcement (the 0.50.10 rule — announce nothing until the name exists, gate
    // un-consumed), RESOLVED feeds the normal path and persists a provisional row, FAILED
    // falls back to the legacy "App {id}" — Steam-local presence has no later name source,
    // so permanent silence would cost the session itself.
    private readonly HashSet<uint> _unknownGamePending = [];
    private readonly HashSet<uint> _unknownGameFailed = [];
    private readonly Dictionary<uint, (string Name, string? HeaderImageUrl)> _unknownGameResolved = [];

    /// <summary>Test seam: the store lookup for a running title the library doesn't know
    /// (same pattern as <see cref="StoreSuggestionFetcher"/> — production default, checks
    /// inject).</summary>
    internal Func<uint, Task<(string Name, string? HeaderImageUrl)?>> UnknownGameLookup { get; set; }
        = appId => new SteamStoreCatalog(App.Http).LookupAppAsync(appId);

    // Play time follows the games that ran (0.55.8, owner-reported 20 September 2026): the
    // header read "9.6 h total" beside Steam's 11.8 because a Steam row's minutes came from
    // the library load that built it and nothing re-read them — invisible while the app was
    // restarted daily, obvious once it lived in the tray (0.55.1). Owner's scoping: no
    // timer, and only games that have run while the app is open (plus the one a manual
    // Refresh names). Steam answers all games in the one request either way; the scope
    // limits what is APPLIED, so nothing moves on screen that he did not play or ask about.
    private readonly HashSet<uint> _steamRanThisRun = [];

    /// <summary>Waits before each re-read after a game closes: Steam posts a session's
    /// minutes a little after the process exits, so the first look can still be the old
    /// number; the second is the one retry.</summary>
    internal static readonly TimeSpan[] PlaytimeExitDelays =
        [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2)];

    /// <summary>Test seam: the wait between a game closing and the re-read.</summary>
    internal Func<TimeSpan, Task> PlaytimeRefreshDelay { get; set; } = Task.Delay;

    /// <summary>
    /// Re-reads Steam's play time and applies it in place to <paramref name="appId"/> and
    /// every game that ran this run. Rows are updated, never rebuilt, so the selection and
    /// the open achievement list are untouched. Only a LIVE answer is applied: the cache
    /// fallback is the very number being corrected.
    /// </summary>
    internal async Task RefreshSteamPlaytimeAsync(uint appId, bool afterExit)
    {
        try
        {
            foreach (var delay in afterExit ? PlaytimeExitDelays : [TimeSpan.Zero])
            {
                if (delay > TimeSpan.Zero) await PlaytimeRefreshDelay(delay);
                if (_disposed || _provider is not { } provider) return;
                var result = await provider.GetOwnedGamesAsync();
                // A reconfigure while the request was out: the answer belongs to the
                // previous account, and that account's rows are gone.
                if (_disposed || !ReferenceEquals(provider, _provider)) return;
                if (!result.IsLive) continue;
                var moved = false;
                RunOnUi(() =>
                {
                    foreach (var game in result.Value)
                    {
                        if (game.AppId != appId && !_steamRanThisRun.Contains(game.AppId)) continue;
                        if (Games.FirstOrDefault(g => g.AppId == game.AppId) is not { } row) continue;
                        if (game.AppId == appId && game.PlaytimeMinutes != row.PlaytimeMinutes)
                            moved = true;
                        row.PlaytimeMinutes = game.PlaytimeMinutes;
                        row.AdvanceActivity(game.LastPlayedUnix);
                    }
                });
                if (moved) return;
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current.WriteException(
                "Steam", "Playtime.Refresh", ex, severity: "Warning");
        }
    }

    /// <summary>
    /// Code review STM-27 (29 September 2026). A reload that leaves Steam unconfigured
    /// disposes the running-app watcher, and nothing else would ever report the game's exit:
    /// "Now playing" stayed up, and the 30 s heartbeat (keyed off the running id) kept the
    /// session ACTIVE, its timer climbing after the game closed. Clears the presence the way
    /// the Xbox pane's ClearPresenceForReconfigure does, and suspends the session rather than
    /// ending it (the owner's 9 August rule: a known suspension never fabricates a quit).
    /// </summary>
    private void ClearSteamPresenceForDisconnect()
    {
        _runningAppId = null;
        _nowPlayingGate.Reset();
        IsGameRunning = false;
        CurrentlyPlayingText = "";
        ViewRunningGameCommand.NotifyCanExecuteChanged();
        Sessions.SuspendTracking("Steam", DateTimeOffset.Now);
    }

    internal void OnRunningGameChanged(uint? appId)
    {
        var previous = _runningAppId;
        _runningAppId = appId;
        if (appId is { } started) _steamRanThisRun.Add(started);
        // A game closed (or gave way to another): its minutes are about to change on Steam.
        // The library-load re-announcement passes the SAME id and is correctly not an exit.
        if (previous is { } ended && ended != appId)
            _ = RefreshSteamPlaytimeAsync(ended, afterExit: true);
        IsGameRunning = appId.HasValue;
        // The name the session recorder is told, resolved once below through the same
        // three rungs as the banner (0.51.5 — it used to recompute its own from Games
        // alone and captured "App 1353300" for a game the cache could name).
        string? sessionName = null;
        if (appId is { } id)
        {
            var row = Games.FirstOrDefault(g => g.AppId == id);
            // The playing game moves to the top of the list in-session (owner request,
            // 25 July 2026). The advance is monotonic and session-only: the next
            // owned-games refresh carries Steam's authoritative rtime_last_played,
            // which the cache upsert deliberately overwrites with, so a local stamp
            // is never persisted to fight it.
            row?.AdvanceActivity(RunningNow().ToUnixTimeSeconds());
            // Cache rung (owner-reported bug, 26 July 2026): Configure() starts the
            // watcher BEFORE LoadLibraryAsync, and the watcher's first iteration reads
            // the registry immediately, so a game already running at app start is
            // announced while Games is still empty. Steam presence is only a number —
            // unlike Xbox and PlayStation, whose presence payloads carry the title name —
            // so the toast read "App 1353300" with no icon. The banner recomputes after
            // the load (see LoadLibraryAsync); the toast cannot, because the session gate
            // correctly refuses to fire twice for the same game.
            var cached = row is null && _cache is not null && _settings.SteamId64 is { } account
                ? _cache.GetOwnedGame(account, id)
                : null;
            // 0.52.2: a running game can be REAL and still unknown to both rungs above —
            // GetOwnedGames lags brand-new free-to-play titles by hours and never lists
            // playtest ids, even with include_played_free_games=1 (the request already
            // sends it), so "refresh the library" cannot help. One store lookup per app id
            // resolves the name and toast art; while it runs, announce NOTHING (the 0.50.10
            // rule), with the toast gate deliberately un-consumed so the announcement fires
            // the moment the name exists. The lookup is kicked LAST: a synchronously
            // completing seam re-enters this method, and the suppression below must not
            // overwrite what the re-entry painted.
            (string Name, string? HeaderImageUrl)? storeKnown =
                row is null && cached is null && _unknownGameResolved.TryGetValue(id, out var known)
                    ? known
                    : null;
            if (row is null && cached is null && storeKnown is null &&
                !_unknownGameFailed.Contains(id))
            {
                IsGameRunning = false;
                CurrentlyPlayingText = "";
                ViewRunningGameCommand.NotifyCanExecuteChanged();
                ObserveSession("Steam", null, null);
                if (_unknownGamePending.Add(id)) _ = ResolveUnknownGameAsync(id);
                return;
            }
            var name = row?.Name ?? cached?.Name ?? storeKnown?.Name ?? $"App {id}";
            sessionName = name;
            var iconUrl = row?.IconUrl ?? cached?.IconUrl ?? storeKnown?.HeaderImageUrl;
            CurrentlyPlayingText = $"Now playing: {name}";
            // Click-to-view toast on the first detection of a play session (owner
            // request, 25 July 2026); the gate keeps the post-library-load
            // re-announcement of the same game silent.
            if (_nowPlayingGate.ShouldToast(id.ToString(System.Globalization.CultureInfo.InvariantCulture)))
                NowPlayingToastPresenter(name, "Steam",
                    iconUrl, () => NowPlayingViewRequested?.Invoke());
        }
        else
        {
            _nowPlayingGate.ShouldToast(null); // nothing playing: re-arm for the next session
            CurrentlyPlayingText = "";
        }
        ViewRunningGameCommand.NotifyCanExecuteChanged();

        // The session recorder (0.50.8) observes every running-game report; the recorder
        // is idempotent while the game is unchanged, but still fills in a baseline it
        // could not take at session start. Pass the name resolved above rather than
        // looking it up again: this call site owned a second, cache-blind copy of the
        // lookup, so a game already running at app start — announced while Games is
        // still empty — was recorded as "App 1353300" (owner-reported, 1 August 2026).
        ObserveSession("Steam",
            appId?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            sessionName);
    }

    /// <summary>Resolves an unknown running title's name from the store, then re-enters the
    /// announce path. Failures latch for the run — one attempt per app id.</summary>
    private async Task ResolveUnknownGameAsync(uint appId)
    {
        (string Name, string? HeaderImageUrl)? result = null;
        try
        {
            result = await UnknownGameLookup(appId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current.WriteException(
                "Steam", "UnknownGameLookup", ex, severity: "Warning");
        }
        RunOnUi(() =>
        {
            _unknownGamePending.Remove(appId);
            if (result is { } found)
            {
                _unknownGameResolved[appId] = found;
                // Persist a provisional row: rows are never deleted (M-11 marks absence as
                // reversible inactive metadata and revives on presence), so when Steam
                // finally lists the game this row heals into the real one — and until
                // then, future sessions name it from the cache rung with no lookup.
                if (_cache is not null && _settings.SteamId64 is { } account)
                {
                    try
                    {
                        _cache.UpsertOwnedGames(account, [new OwnedGame(
                            appId, found.Name, 0, null,
                            DateTimeOffset.Now.ToUnixTimeSeconds())]);
                    }
                    catch (Exception ex)
                    {
                        DiagnosticLog.Current.WriteException(
                            "Steam", "UnknownGameUpsert", ex, severity: "Warning");
                    }
                }
            }
            else
            {
                _unknownGameFailed.Add(appId);
            }
            if (_runningAppId == appId) OnRunningGameChanged(appId);
        });
    }

    /// <summary>The session recorder (0.50.8): one active session per platform,
    /// last-session-only, surfaced as the Stats recap card.</summary>
    internal SessionRecorder Sessions { get; } = new();

    private void ObserveSession(string platform, string? gameKey, string? gameName)
    {
        // The window is read LIVE so changing it in Settings applies to the session already
        // in progress, not just the next one.
        var recap = Sessions.Observe(platform, gameKey, gameName,
            key => SnapshotFor(platform, key), DateTimeOffset.Now,
            TimeSpan.FromMinutes(AppSettings.ClampSessionResumeMinutes(_settings.SessionResumeMinutes)));
        if (recap is not null) ReportRecap(recap);

        AnnounceQuietEndings();
        MaybeAutoOpen(platform, gameKey);
        PersistSessions();
    }

    /// <summary>
    /// Re-keys a held session without ending it (0.54.8); see
    /// <see cref="SessionRecorder.Rekey"/>. The auto-open latch is deliberately left on the
    /// old key: the report that follows carries the new one, so it fires again now that
    /// there is a row to show — the outcome the Xbox latch release produces by hand.
    /// </summary>
    private void RekeySession(string platform, string fromKey, string toKey, string? gameName)
    {
        Sessions.Rekey(platform, fromKey, toKey, gameName, key => SnapshotFor(platform, key));
        PersistSessions();
    }

    /// <summary>Raised when a newly tracked game should be shown: (platform, game key).</summary>
    public event Action<string, string>? AutoOpenRequested;

    private readonly Dictionary<string, string> _autoOpened = new(StringComparer.Ordinal);

    /// <summary>
    /// Selects a game the moment it starts being tracked (owner request, 3 August 2026).
    /// </summary>
    /// <remarks>
    /// Fires once per game per platform, on the transition INTO tracking — every platform
    /// funnels through here and reports on a cadence, so without the per-platform latch this
    /// would re-select the game every 30–60 seconds and make the app unusable while playing.
    /// <para>
    /// The most recently started game therefore wins naturally when two platforms are live,
    /// which is the owner's choice and matches the now-playing toast. The window decides
    /// whether to act — it is the only thing that knows if he is looking at it — and this
    /// raises no request to come to the foreground: the clickable toast remains the
    /// deliberate route there.
    /// </para>
    /// </remarks>
    private void MaybeAutoOpen(string platform, string? gameKey)
    {
        if (gameKey is null)
        {
            _autoOpened.Remove(platform); // nothing running: re-arm for the next session
            return;
        }

        if (_autoOpened.TryGetValue(platform, out var already)
            && string.Equals(already, gameKey, StringComparison.Ordinal))
        {
            return;
        }

        // Latched even when the setting is off, so switching it on mid-session does not
        // suddenly yank the view to a game that started an hour ago.
        _autoOpened[platform] = gameKey;
        if (_settings.AutoOpenTrackedGame) AutoOpenRequested?.Invoke(platform, gameKey);
    }

    /// <summary>
    /// Re-arms <see cref="MaybeAutoOpen"/> for a game whose latch was taken before the
    /// platform could show it (0.54.7). Only that game's latch: a different game having
    /// started since must keep its own.
    /// </summary>
    private void ReleaseAutoOpenLatch(string platform, string gameKey)
    {
        if (_autoOpened.TryGetValue(platform, out var latched)
            && string.Equals(latched, gameKey, StringComparison.Ordinal))
        {
            _autoOpened.Remove(platform);
        }
    }

    /// <summary>
    /// Publishes a finished session: the card, the stored copy, and — for the session's
    /// FIRST card only — the toast (owner request, 2 August 2026).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The single place a NEW card is published, which is what keeps the toast honest.
    /// <see cref="RestoreLastRecap"/> deliberately does not come through here: that card has
    /// already been seen, and announcing it at every launch would train the owner to ignore
    /// the toast.
    /// </para>
    /// <para>
    /// The setting is read at publication rather than captured, so toggling it applies to the
    /// next card. Both conditions live here rather than in the toast window so a check can
    /// drive them without constructing WPF.
    /// </para>
    /// </remarks>
    private void ReportRecap(SessionRecap recap)
    {
        Stats.SetLastSession(BuildSessionCard(recap));
        SaveLastRecap(recap);
        RefreshRecapHistory();
        if (!SessionRecapAnnouncement.ShouldToast(recap, _settings.ShowRecapToast)) return;

        var word = PlatformTerms.SaysTrophy(recap.Platform) ? "trophies" : "achievements";
        var detail = recap.UnlocksEarned > 0
            ? $"{recap.UnlocksEarned} {word} in {SessionRecapText.DurationText(recap.Duration)}"
            : $"Played for {SessionRecapText.DurationText(recap.Duration)}";
        RecapToastPresenter(
            recap.GameName, detail, IconUrlForSession(recap),
            () => RecapViewRequested?.Invoke());
    }

    /// <summary>
    /// Drives dormant sessions forward once a second, so a card appears ~90 seconds after
    /// play stops without waiting out the resume window (owner request, 2 August 2026).
    /// </summary>
    /// <remarks>
    /// The one-second clock already exists for the status-bar ages, and this costs nothing
    /// on the common path: the recorder holds at most one session per platform and returns
    /// immediately unless one is dormant. Nothing is written to the cache unless a card
    /// actually results, so the ordinary idle second touches no storage.
    /// </remarks>
    internal void TickSessions()
    {
        HeartbeatRunningSteamSession(DateTimeOffset.Now);
        Rpcs3.HeartbeatSession(DateTimeOffset.Now);   // presence there is raised on change only
        var due = Sessions.Tick(
            (platform, key) => SnapshotFor(platform, key), DateTimeOffset.Now,
            TimeSpan.FromMinutes(AppSettings.ClampSessionResumeMinutes(_settings.SessionResumeMinutes)));
        // The quiet endings are drained every tick, not only when a card resulted — a session
        // binned by the silence rule produces no card at all, which is the whole case.
        AnnounceQuietEndings();
        if (due.Count == 0) return;

        foreach (var recap in due) ReportRecap(recap);

        PersistSessions();
    }

    /// <summary>How often a running Steam game re-reports itself to the session recorder.</summary>
    /// <remarks>
    /// Chosen to match the 30–60 s cadence Xbox and PlayStation already observe at, so this adds
    /// no write pressure the app did not already have. It is also the WORST-CASE loss if the app
    /// dies mid-session: everything up to the last heartbeat is banked.
    /// </remarks>
    internal static readonly TimeSpan SteamSessionHeartbeat = TimeSpan.FromSeconds(30);

    private DateTimeOffset _lastSteamHeartbeat = DateTimeOffset.MinValue;

    /// <summary>
    /// Re-reports a still-running Steam game to the recorder on a cadence, so its banked time
    /// survives an app close (owner-reported 11 August 2026).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The defect this closes.</b> He restarted the app 21 minutes into a game and the header
    /// restarted at 4. Every <c>Observe</c> banks <c>Accumulated = ActiveFor(now)</c> and
    /// re-stamps <c>ActiveSince</c>, which is what makes a restore finalise at the truth — but
    /// <c>ObserveSession("Steam", …)</c> is reached only from <c>OnRunningGameChanged</c>, and
    /// <c>UnlockWatcher.RunningGameChanged</c> fires on START and STOP only. So a Steam session
    /// banked NOTHING for its whole life: <c>Accumulated</c> stayed zero, the persisted row said
    /// zero, and <c>RestoreSessions</c> — which evaluates <c>ActiveFor</c> AT <c>ActiveSince</c>,
    /// adding zero by construction — restored zero. Xbox and PlayStation never had this because
    /// their presence polls re-observe continuously.
    /// </para>
    /// <para>
    /// <b>Why the heartbeat lives HERE and not in <c>SessionRecorder.Tick</c>.</b> Banking from
    /// the recorder's own timer would look more general and would be wrong: <c>ActiveSince</c>
    /// doubles as the staleness heartbeat that <c>U-TIMERRUNSON</c>'s freshness bound reads, so
    /// re-stamping it from a clock would make a SILENTLY DEAD Xbox or PlayStation feed look alive
    /// for ever. Only the component that actually knows the game is running may say so, and for
    /// Steam that is the local running-app watcher whose id is held here.
    /// </para>
    /// <para>
    /// <b>Why it is throttled.</b> <c>ObserveSession</c> ends in <c>PersistSessions</c>, a SQLite
    /// write. On the 1 s clock that would be a database write every second while he plays.
    /// </para>
    /// </remarks>
    /// <summary>Test seam: the running app id the local watcher would have reported.</summary>
    internal uint? RunningAppIdForChecks
    {
        set => _runningAppId = value;
    }

    // Internal for the checks: the THROTTLE is the half a source pin cannot prove. Asserting the
    // constant is 30 s says nothing about whether it gates, and an ungated heartbeat would write
    // to SQLite once a second while he plays — invisible to a suite that only reads the number.
    internal void HeartbeatRunningSteamSession(DateTimeOffset now)
    {
        // No running game, or the recorder holds no Steam session to bank into. The second test
        // matters: without it the first tick after launch would OPEN a session for a game the
        // restore path is still deciding about.
        if (_runningAppId is not { } appId) return;
        if (!Sessions.Sessions.TryGetValue("Steam", out var session)) return;
        if (now - _lastSteamHeartbeat < SteamSessionHeartbeat) return;

        var key = appId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        // Only ever re-report the game the session is already about. A mismatch means the
        // running game changed, and that is OnRunningGameChanged's business, not a heartbeat's.
        if (!session.GameKey.Equals(key, StringComparison.OrdinalIgnoreCase)) return;

        _lastSteamHeartbeat = now;
        // Name passed as null: a heartbeat is not new information about the title, and Observe's
        // late-name rule (`GameName = gameName ?? held.GameName`) keeps whatever is already
        // there — so this can never overwrite a resolved name with a stale one.
        ObserveSession("Steam", key, null);
    }

    /// <summary>
    /// Recomposes the three pane headers' play-time lines on the 1 s clock. The hours
    /// line re-reads its row every tick so a sync that lands new playtime shows without
    /// reselecting; the [ObservableProperty] setters skip PropertyChanged on unchanged
    /// text, so a quiet tick costs three string formats, like the refresh ages.
    /// </summary>
    // Internal for the checks (0.52.48, §6 CHK-M6): the cross-platform routing — WHICH
    // recorder session reaches WHICH platform's header — lives here and nowhere else, so
    // only a check that calls this can prove a Steam session cannot light the Xbox line.
    internal void UpdateHeaderPlayLines()
    {
        var now = DateTimeOffset.Now;
        SelectedGameHoursLine = HeaderPlaytime.TotalLine(SelectedGame?.PlaytimeMinutes);
        SelectedGameSessionLine = HeaderPlaytime.SessionLineFor(
            Sessions.CurrentSession("Steam"),
            SelectedGame?.AppId.ToString(CultureInfo.InvariantCulture), now);
        Xbox.UpdateHeaderPlayLines(Sessions.CurrentSession("Xbox"), now);
        Psn.UpdateHeaderPlayLines(Sessions.CurrentSession("PlayStation"), now);
        Rpcs3.UpdateHeaderPlayLines(Sessions.CurrentSession("RPCS3"), now);
    }

    /// <summary>
    /// Writes the recorder's sessions to the cache after every observation.
    /// </summary>
    /// <remarks>
    /// After EVERY one, not just at shutdown: the whole point is surviving a close the app
    /// did not choose — a crash, or being killed for a build — and neither runs a shutdown
    /// path. The write is one small transaction against a table with at most three rows.
    /// </remarks>
    [SuppressMessage("Design", "CA1031", Justification =
        "Session persistence is a convenience; a cache hiccup must never break the presence path.")]
    private void PersistSessions()
    {
        if (_cache is not { } cache) return;
        try
        {
            cache.SavePlaySessions(Sessions.Sessions);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current.WriteException(
                "Application", "Session.Persist", ex, severity: "Warning");
        }
    }

    /// <summary>
    /// Reloads sessions a previous run left behind, so play that spanned an app close is not
    /// lost (owner request, 2 August 2026).
    /// </summary>
    /// <remarks>
    /// Restored sessions arrive DORMANT — whatever they were when the app stopped, the app
    /// was not watching in between, so the active stretch cannot still be running. If the
    /// game is genuinely still on, the next presence report revives it; if it is not, the
    /// session finalises at its last heartbeat once the window passes, which is the honest
    /// end time. A restore never overwrites a session already live in this run.
    /// </remarks>
    [SuppressMessage("Design", "CA1031", Justification =
        "Persisting the recap is a convenience; a cache hiccup must never break the presence path.")]
    private void SaveLastRecap(SessionRecap recap)
    {
        try
        {
            _cache?.SaveRecap(recap);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current.WriteException(
                "Application", "Recap.Persist", ex, severity: "Warning");
        }
    }

    /// <summary>
    /// Puts the last finished recap back on the Recap tab after a restart (owner request,
    /// 2 August 2026).
    /// </summary>
    /// <remarks>
    /// The CARD is rebuilt from the stored session rather than stored whole, so it reflects
    /// the library as it is now — and nothing here needs migrating when the card gains a
    /// field. The unseen dot is deliberately NOT re-armed: this card has been seen, and
    /// dotting the tab on every launch would train the owner to ignore the marker.
    /// </remarks>
    [SuppressMessage("Design", "CA1031", Justification =
        "A failed restore must not block startup; the tab simply shows its empty state.")]
    private void RestoreLastRecap() => RefreshRecapHistory();

    /// <summary>
    /// Rebuilds the Recap tab's history strip from the cache (owner request, 2 August 2026).
    /// </summary>
    /// <remarks>
    /// The CARDS are rebuilt from the stored session facts rather than stored whole, so a
    /// restored card reflects the library as it is now and nothing here needs migrating when
    /// the card gains a field. The unseen marks come from storage, so a card the owner never
    /// opened still carries its dot after a restart — which is the point of keeping them.
    /// </remarks>
    [SuppressMessage("Design", "CA1031", Justification =
        "A failed restore must not block startup; the tab simply shows its empty state.")]
    private void RefreshRecapHistory()
    {
        if (_cache is not { } cache) return;
        try
        {
            // 0.52.4: stored names are decoration keyed by GameKey — repair them from the
            // CURRENT library row at every render (this method already runs after the
            // library loads, the 0.51.40 ordering), never by writing storage back.
            // 0.52.12: the group chip is decoration too — a generic "Added after launch"
            // stored before the group's real name existed adopts the title's single
            // current batch name the same way.
            // v16 (register item 22): storage now keeps EVERY session; the recent set is
            // the picker VIEW — newest per game, retention-shaped — which since the
            // 4 September 2026 rework only arms the tab dot; the Recap tab itself lists
            // the FULL store, refreshed here every time through the same decoration.
            // STM-08 (26 Sept 2026): the name is resolved through one index per refresh, and
            // the CARD is built only when shown (RecapEntry), never for every stored session.
            var names = RecapNameIndex();
            string? ResolveRecapName(string platform, string? gameKey) => names(platform, gameKey);
            Core.Services.SessionCardData BuildCard(Core.Services.SessionRecap recap)
            {
                RecapCardsBuiltForChecks++;
                return BuildSessionCard(SessionRecapDecoration.WithCurrentGroupNames(
                    recap, ResolveRecapBatchLabels(recap.Platform, recap.GameKey)));
            }
            var entries = new Dictionary<string, RecapEntry>(StringComparer.Ordinal);
            RecapEntry Decorate(Core.Services.StoredRecap e)
            {
                var identity = RecapIdentity.For(e.Recap);
                if (!entries.TryGetValue(identity, out var entry))
                {
                    entry = new RecapEntry(SessionRecapDecoration.WithCurrentName(
                        e.Recap, ResolveRecapName(e.Recap.Platform, e.Recap.GameKey)), e.Seen, BuildCard);
                    entries[identity] = entry;
                }
                return entry;
            }
            var stored = cache.LoadRecaps();
            Stats.SetRecapHistory(
                [.. Core.Services.RecapPicker.View(stored).Select(Decorate)]);
            Stats.SetArchive([.. stored.Select(Decorate)]);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current.WriteException(
                "Application", "Recap.Restore", ex, severity: "Warning");
        }
    }

    /// <summary>The title's current named content batches for a stored recap's key —
    /// Xbox only, where the generic launch-split label exists (0.52.12); null elsewhere,
    /// and the stored labels then stand.</summary>
    private IReadOnlyList<string>? ResolveRecapBatchLabels(string platform, string? gameKey) =>
        platform.Equals("Xbox", StringComparison.Ordinal)
        && gameKey is not null
        && _cache is { } cache
            ? cache.GetXboxContentBatchLabels(_settings.XboxXuid, gameKey)
            : null;

    /// <summary>
    /// The current library name for a stored recap's key, or null when the key resolves to no
    /// loaded row (the stored name then stands). One index per refresh (STM-08): the old
    /// per-recap scan walked the whole library, about 1,000 Xbox rows, for every stored session.
    /// The first row with a key wins, as the scan's FirstOrDefault did.
    /// </summary>
    private Func<string, string?, string?> RecapNameIndex()
    {
        var steam = new Dictionary<uint, string>();
        foreach (var game in Games) steam.TryAdd(game.AppId, game.Name);
        var xbox = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var game in Xbox.Games) xbox.TryAdd(game.TitleId, game.Name);
        var psn = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var game in Psn.Games) psn.TryAdd(game.NpCommunicationId, game.Name);
        // STM-11 (code review 26 September 2026): RPCS3 fell into the PlayStation arm, so a PS3
        // set also on PSN took the PSN row's name and an RPCS3-only game never got the late-name
        // repair. A session is keyed by the set's NPWR id once linked, by the disc serial before.
        var rpcs3 = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var game in Rpcs3.Games)
        {
            rpcs3.TryAdd(game.NpCommId, game.Name);
            if (game.Serial is { } serial) rpcs3.TryAdd(serial, game.Name);
        }
        return (platform, gameKey) => gameKey is null
            ? null
            : platform switch
            {
                "Steam" => uint.TryParse(gameKey, out var appId) && steam.TryGetValue(appId, out var s) ? s : null,
                "Xbox" => xbox.TryGetValue(gameKey, out var x) ? x : null,
                "RPCS3" => rpcs3.TryGetValue(gameKey, out var r) ? r : null,
                _ => psn.TryGetValue(gameKey, out var p) ? p : null,
            };
    }

    /// <summary>Test seam (STM-08): how many recap cards the refreshes have built.</summary>
    internal int RecapCardsBuiltForChecks { get; private set; }

    /// <summary>Test seam: one Recap tab refresh from the cache, as a library load runs it.</summary>
    internal void RefreshRecapHistoryForChecks() => RefreshRecapHistory();

    /// <summary>
    /// One-time startup sweep (0.52.11): a companion-app session recorded before the
    /// presence filter existed left a junk card — "Xbox App · 0 Achievements" — that,
    /// as its platform's newest entry, the retention rule would hold indefinitely.
    /// Startup is a mutation site; renders stay read-only (the 0.52.4 doctrine).
    /// </summary>
    [SuppressMessage("Design", "CA1031", Justification =
        "A failed cleanup must not block startup; the junk card simply survives one more run.")]
    private void RemoveCompanionRecaps()
    {
        if (_cache is not { } cache) return;
        try
        {
            // v16: identities carry a per-session suffix the sweep cannot know, so junk
            // rows are removed by their platform/key COLUMNS — every session of them.
            foreach (var id in Core.Xbox.XboxCompanionTitles.TitleIds)
                cache.DeleteRecapsForGame("Xbox", id);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current.WriteException(
                "Application", "Recap.CompanionCleanup", ex, severity: "Warning");
        }
    }

    /// <summary>
    /// The recap key migration (0.55.7, User Request 6's second half): a stored recap filed
    /// under a presence id moves to its library row's key where exactly one row carries its
    /// name. The rule and its refusals live in <see cref="RecapKeyMigration"/>.
    /// </summary>
    /// <remarks>
    /// A MUTATION site, so it is never called from a render (the 0.52.4 doctrine): it runs
    /// when a platform's rows have just arrived, immediately before the heal that re-renders
    /// the cards. Steam is absent on purpose: a Steam session is always recorded under the app
    /// id, which is the library key. Each move is logged old to new, which is also what makes
    /// one reversible by hand; after the first pass the plan is empty and this costs one read.
    /// </remarks>
    [SuppressMessage("Design", "CA1031", Justification =
        "A failed migration must not block startup or a sync; the recaps simply keep their old keys.")]
    internal int MigrateRecapKeys()
    {
        if (_cache is not { } cache) return 0;
        try
        {
            var library = new Dictionary<string, IReadOnlyList<RecapLibraryRow>>(StringComparer.Ordinal)
            {
                ["Xbox"] = [.. Xbox.Games.Select(g => new RecapLibraryRow(g.TitleId, g.Name))],
                ["PlayStation"] = [.. Psn.Games.Select(g => new RecapLibraryRow(g.NpCommunicationId, g.Name))],
                ["RPCS3"] = [.. Rpcs3.Games.Select(g => new RecapLibraryRow(g.NpCommId, g.Name))],
            };
            var plan = RecapKeyMigration.Plan(cache.LoadRecaps(), library);
            if (plan.Count == 0) return 0;
            var moved = cache.RekeyRecaps(plan);
            foreach (var step in plan)
            {
                DiagnosticLog.Current.WriteNote(step.Platform, "Recap.Rekey",
                    $"{step.GameName}: stored recap moved from key {step.OldKey} to its library row {step.NewKey}");
            }
            return moved;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current.WriteException(
                "Application", "Recap.Rekey", ex, severity: "Warning");
            return 0;
        }
    }

    [SuppressMessage("Design", "CA1031", Justification =
        "A failed restore must not block startup; the session is simply lost, as it was before.")]
    private void RestoreSessions()
    {
        if (_cache is not { } cache) return;
        try
        {
            // The stored card is what tells us a restored session has already reported —
            // deliberately, so the two emission flags never have to be persisted and this
            // needs no schema change. A card whose game and end stamp match the session's
            // dormant moment IS that session's provisional card.
            var reported = cache.LoadRecaps();
            foreach (var (platform, session) in cache.LoadPlaySessions())
            {
                // 0.52.11: a companion-app session persisted before the presence filter
                // existed must not come back as a ghost the silence rule then "ends".
                if (platform.Equals("Xbox", StringComparison.Ordinal)
                    && Core.Xbox.XboxCompanionTitles.Matches(session.GameKey, session.GameName))
                    continue;
                var dormantSince = session.DormantSince ?? session.ActiveSince ?? session.StartedAt;
                var alreadyReported = reported.Any(stored =>
                    // 0.55.7: the card may since have moved to its library key while this
                    // session still carries the presence id, so the same game by name counts.
                    (string.Equals(stored.Recap.GameKey, session.GameKey, StringComparison.Ordinal)
                        || (string.Equals(stored.Recap.Platform, platform, StringComparison.Ordinal)
                            && string.Equals(stored.Recap.GameName, session.GameName, StringComparison.OrdinalIgnoreCase)))
                    // Both stamps round-trip through SQLite, so compare with a second's
                    // tolerance rather than trusting exact equality of two stored instants.
                    && (stored.Recap.EndedAt - dormantSince).Duration() < TimeSpan.FromSeconds(1));
                Sessions.Restore(platform, session with
                {
                    Accumulated = session.ActiveFor(session.ActiveSince ?? session.StartedAt),
                    ActiveSince = null,
                    DormantSince = dormantSince,
                    RecapEmitted = alreadyReported,
                    RecapEverEmitted = alreadyReported,
                });
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current.WriteException(
                "Application", "Session.Restore", ex, severity: "Warning");
        }
    }

    /// <summary>
    /// Gathers everything the exported card shows beyond the session itself (0.51.11). The
    /// lifetime figures come from the SAME in-memory rows the library displays, so the card
    /// can never disagree with what is on screen; only the first-unlock date is a cache read.
    /// </summary>
    /// <remarks>
    /// Every field is optional by design and a missing row yields an empty lifetime rather
    /// than a fabricated zero — see <c>SessionCardText</c>, where absent playtime prints
    /// nothing at all. <c>CompletionIsLowerBound</c> is the honest half: only Xbox can
    /// produce it, and only when the title's definitions were last read short.
    /// </remarks>
    /// <summary>
    /// The stored account id a cache read for this platform must be keyed by. Null is a real
    /// answer — the platform is not signed in — and every cache accessor treats it as "no rows".
    /// </summary>
    private string? AccountIdFor(string platform) => platform switch
    {
        "Steam" => _settings.SteamId64,
        "Xbox" => _settings.XboxXuid,
        "RPCS3" => Rpcs3Install.HistoryProfile(_settings),
        _ => _settings.PsnAccountId,
    };

    /// <summary>
    /// The row for a recap stored under a key the library does not use, found by name
    /// (0.54.15). Null unless EXACTLY ONE row carries the recap's game name.
    /// </summary>
    /// <remarks>
    /// <para>
    /// 0.54.12 re-keys a LIVE session to its library row the moment the two are matched, but a
    /// recap saved BEFORE that fix keeps the presence id it was stored with, and every heal
    /// rebuilt its card by that id, found nothing, and rendered the "All time" heading over an
    /// empty block (owner-reported 23 August 2026: <i>"The Zuma recap is still broken btw"</i>,
    /// on 0.54.14, for a recap stored at 13:13 under <c>1007468375</c> while the library holds
    /// Zuma as <c>1480656879</c>).
    /// </para>
    /// <para>
    /// Read-only on purpose: the stored key is left alone, so the archive still files the recap
    /// under the id it was saved with. Rewriting keys in bulk is a migration, and that belongs
    /// to the archive rework he has queued, not to a card builder. Two rows with the name means
    /// we do not know, and an empty block is honest where a wrong game's figures are not.
    /// </para>
    /// </remarks>
    private XboxGameItemViewModel? XboxRowByExactName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var wanted = name.Trim();
        XboxGameItemViewModel? match = null;
        foreach (var game in Xbox.Games)
        {
            if (!game.Name.Trim().Equals(wanted, StringComparison.OrdinalIgnoreCase)) continue;
            if (match is not null) return null;
            match = game;
        }
        return match;
    }

    internal SessionCardData BuildSessionCardForChecks(SessionRecap recap) => BuildSessionCard(recap);

    internal SessionSnapshot? SnapshotForChecks(string platform, string gameKey) => SnapshotFor(platform, gameKey);

    /// <summary>The game recap card for a library row, as the pane's button builds it (0.54.37).</summary>
    internal GameCardData BuildGameCard(string platform, string? gameKey, string gameName)
    {
        var standing = StandingFor(platform, gameKey, gameName);
        return new GameCardData(platform, gameName, standing.PlayerName, standing.Lifetime,
            standing.ArtUrl, standing.CompletionIsLowerBound, DateTimeOffset.Now)
        {
            ArtFallbackUrl = standing.ArtFallbackUrl,
            ArtLastResortUrl = standing.ArtLastResortUrl,
            PlatformLabel = standing.PlatformLabel,
            PlatinumIconUrl = standing.PlatinumIconUrl,
            PlatinumHeld = standing.PlatinumHeld,
            MythicHeld = standing.MythicHeld,
        };
    }

    private SessionCardData BuildSessionCard(SessionRecap recap)
    {
        var standing = StandingFor(recap.Platform, recap.GameKey, recap.GameName);
        return new SessionCardData(recap, standing.PlayerName, standing.Lifetime,
            standing.ArtUrl, standing.CompletionIsLowerBound)
        {
            ArtFallbackUrl = standing.ArtFallbackUrl,
            ArtLastResortUrl = standing.ArtLastResortUrl,
            PlatformLabel = standing.PlatformLabel,
            PlatinumIconUrl = standing.PlatinumIconUrl,
            PlatinumHeld = standing.PlatinumHeld,
            MythicHeld = standing.MythicHeld,
        };
    }

    /// <summary>
    /// A game's standing as every card reads it: the lifetime block, the art chain, the
    /// platform label and the platinum — ONE lookup for the session recap card and the game
    /// recap card (0.54.37), so the two cannot disagree about the same row.
    /// </summary>
    private sealed record GameStanding(
        string? PlayerName,
        SessionCardLifetime Lifetime,
        string? ArtUrl,
        string? ArtFallbackUrl,
        string? ArtLastResortUrl,
        bool CompletionIsLowerBound,
        string? PlatformLabel,
        string? PlatinumIconUrl,
        bool PlatinumHeld)
    {
        /// <summary>Xbox's server verdict on the game's Mythic (0.55.29); false everywhere else.</summary>
        public bool MythicHeld { get; init; }
    }

    private GameStanding StandingFor(string platform, string? key, string? gameName)
    {
        // ONE read for both the "first unlock" line and the completion-span chip (0.52.49).
        // Null only when there is no cache at all; the span's own empty answer is a value.
        var span = _cache?.GetUnlockSpan(platform, AccountIdFor(platform), key ?? "");
        switch (platform)
        {
            case "Steam":
                var steamRow = uint.TryParse(key, out var appId)
                    ? Games.FirstOrDefault(g => g.AppId == appId)
                    : null;
                return new GameStanding(PersonaName,
                    new SessionCardLifetime(
                        // 0.55.104: Steam's rule (the counted pair when set data exists).
                        steamRow?.ShownUnlocked ?? 0, steamRow?.ShownTotal ?? 0,
                        null, null, steamRow?.PlaytimeMinutes,
                        span?.FirstAt)
                    {
                        LastUnlockAt = span?.LastAt,
                        UnlockStampsComplete = span?.StampsComplete ?? false,
                        // "? / N" (local mode, never played here) is not "0 / N" (review M4).
                        UnlockedKnown = steamRow is not { AchievementUnlocked: null },
                    },
                    // Steam's stored icon is 32x32 — unusable at card scale. The store's
                    // portrait box comes free from the app id (0.51.16).
                    steamRow is not null ? SteamArtwork.LibraryBoxUrl(steamRow.AppId) : null,
                    steamRow is not null ? SteamArtwork.HeaderUrl(steamRow.AppId) : null,
                    // 0.52.6: both store URLs 404 for a brand-new title (its assets live
                    // only at the hashed store_item_assets paths) — the stored 32×32 icon
                    // is the documented last resort so the panel is never empty.
                    steamRow?.IconUrl,
                    CompletionIsLowerBound: false,
                    PlatformLabel: null, PlatinumIconUrl: null, PlatinumHeld: false);
            case "Xbox":
                var xboxRow = Xbox.Games.FirstOrDefault(g =>
                    g.TitleId.Equals(key, StringComparison.OrdinalIgnoreCase))
                    ?? XboxRowByExactName(gameName);
                return new GameStanding(Xbox.Gamertag,
                    new SessionCardLifetime(
                        xboxRow?.AchievementUnlocked ?? 0, xboxRow?.AchievementTotal ?? 0,
                        xboxRow?.ScoreEarned, xboxRow?.ScoreTotal, xboxRow?.PlaytimeMinutes,
                        span?.FirstAt)
                    {
                        LastUnlockAt = span?.LastAt,
                        UnlockStampsComplete = span?.StampsComplete ?? false,
                    },
                    // 0.55.100: a 360 title's catalogue cover in place of its old dashboard tile,
                    // the tile kept as the last resort if the cover does not load.
                    xboxRow?.ArtUrl, null, xboxRow?.ArtFallbackUrl,
                    // The one platform that can under-report a total, and the whole reason
                    // the ring can be withheld. A row we cannot find claims nothing either way.
                    CompletionIsLowerBound: xboxRow is { DefinitionsComplete: false },
                    PlatformLabel: XboxGenerationLabel(key, xboxRow),
                    PlatinumIconUrl: null, PlatinumHeld: false)
                {
                    // The row's star is the server's verdict, already loaded with the list.
                    MythicHeld = xboxRow?.HasMythic ?? false,
                };
            case "RPCS3":
                // No player name (an emulator profile is a folder), the set's own icon as the
                // art, and the platinum's icon from the set's folder (0.55.20).
                var rpcs3Row = Rpcs3.Games.FirstOrDefault(g =>
                    g.NpCommId.Equals(key, StringComparison.OrdinalIgnoreCase));
                var rpcs3Platinum = rpcs3Row is null
                    ? null
                    : _cache?.GetRpcs3Platinum(Rpcs3Install.HistoryProfile(_settings), rpcs3Row.NpCommId);
                return new GameStanding(null,
                    new SessionCardLifetime(
                        rpcs3Row?.EarnedTotal ?? 0, rpcs3Row?.DefinedTotal ?? 0,
                        null, null, rpcs3Row?.PlaytimeMinutes,
                        span?.FirstAt)
                    {
                        LastUnlockAt = span?.LastAt,
                        UnlockStampsComplete = span?.StampsComplete ?? false,
                    },
                    rpcs3Row?.IconUrl, null, null,
                    CompletionIsLowerBound: false,
                    PlatformLabel: "RPCS3",
                    PlatinumIconUrl: rpcs3Platinum is { } plat && rpcs3Row is not null
                        ? Rpcs3.TrophyIconUrl(rpcs3Row.NpCommId, plat.TrophyId)
                        : null,
                    PlatinumHeld: rpcs3Platinum?.Earned ?? false);
            default:
                var psnRow = Psn.Games.FirstOrDefault(g =>
                    g.NpCommunicationId.Equals(key, StringComparison.OrdinalIgnoreCase));
                var psnPlatinum = psnRow is null
                    ? null
                    : _cache?.GetPsnPlatinum(_settings.PsnAccountId, psnRow.NpCommunicationId);
                return new GameStanding(Psn.OnlineId,
                    new SessionCardLifetime(
                        psnRow?.EarnedTotal ?? 0, psnRow?.DefinedTotal ?? 0,
                        null, null, psnRow?.PlaytimeMinutes,
                        span?.FirstAt)
                    {
                        LastUnlockAt = span?.LastAt,
                        UnlockStampsComplete = span?.StampsComplete ?? false,
                    },
                    psnRow?.IconUrl, null, null,
                    CompletionIsLowerBound: false,
                    PlatformLabel: SessionCardText.PlayStationLabel(psnRow?.Platform),
                    PlatinumIconUrl: psnPlatinum?.IconUrl,
                    PlatinumHeld: psnPlatinum?.Earned ?? false);
        }
    }

    /// <summary>
    /// Shows a game recap card (0.54.37): the window renders it into its overlay. Null in the
    /// checks, where nothing draws.
    /// </summary>
    internal Action<GameCardData>? GameCardPresenter { get; set; }

    /// <summary>The Steam pane's "Game recap" button; Xbox and PlayStation route through their own view models.</summary>
    [RelayCommand]
    private void ShowGameRecap()
    {
        if (SelectedGame is not { } game) return;
        ShowGameCard("Steam", game.AppId.ToString(CultureInfo.InvariantCulture), game.Name);
    }

    private void ShowGameCard(string platform, string key, string name) =>
        GameCardPresenter?.Invoke(BuildGameCard(platform, key, name));

    /// <summary>
    /// "Xbox 360" or "Xbox" for the card's attribution line (owner request, 2 August 2026).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The device presence reported is the answer when we have it (0.54.14).</b> Presence
    /// names the device for every running title — <c>Xbox360</c> for a backwards-compatible
    /// title, <c>WindowsOneCore</c> for PC, <c>Scarlett</c> for the Series X — and nothing else
    /// the app sees is as direct. It is per process, not persisted, so a card healed at startup
    /// has no device and falls through to the proxy below.
    /// </para>
    /// <para>
    /// <b>The proxy, and why it was wrong on its own.</b> The stats service silently omits Xbox
    /// 360-era titles, so a null playtime correlates with 360 — but a row the stats fetch has
    /// simply never met looks identical, and since 0.54.7 every first-ever title IS such a row:
    /// its first card said "Xbox 360" for a PC session of Pigeon Simulator (owner-reported
    /// 23 August 2026, <i>"It was played on PC"</i>). The proxy is now only the fallback, and it
    /// is right in the fallback's one real case, a 360 title seen again after a restart, because
    /// by then the stats fetch has filled playtime for everything modern.
    /// </para>
    /// </remarks>
    internal string XboxGenerationLabel(string? key, XboxGameItemViewModel? row)
    {
        // The key can be null for a recap whose game_key was never recorded; presence has
        // nothing to say about such a card, so it falls through to the proxy like any other
        // title presence has not named.
        if (key is not null && Xbox.PresenceDeviceFor(key) is { } device)
            return XboxViewModel.IsXbox360Device(device) ? "Xbox 360" : "Xbox";
        return row is { PlaytimeMinutes: null } ? "Xbox 360" : "Xbox";
    }

    /// <summary>
    /// The small library icon for a session's game, for the recap toast.
    /// </summary>
    /// <remarks>
    /// Deliberately the ROW's icon rather than the card's artwork: the card uses Steam's
    /// 600x900 store box, which is the wrong shape and weight for a toast. This is the same
    /// source the now-playing toast uses, so the two look like siblings. A game whose row
    /// cannot be found simply has no icon, exactly as the now-playing toast handles it.
    /// </remarks>
    private string? IconUrlForSession(SessionRecap recap)
    {
        var key = recap.GameKey;
        return recap.Platform switch
        {
            "Steam" => uint.TryParse(key, out var appId)
                ? Games.FirstOrDefault(g => g.AppId == appId)?.IconUrl
                : null,
            "Xbox" => Xbox.Games
                .FirstOrDefault(g => g.TitleId.Equals(key, StringComparison.OrdinalIgnoreCase))?.IconUrl,
            "RPCS3" => Rpcs3.Games
                .FirstOrDefault(g => g.NpCommId.Equals(key, StringComparison.OrdinalIgnoreCase))?.IconUrl,
            _ => Psn.Games
                .FirstOrDefault(g => g.NpCommunicationId.Equals(key, StringComparison.OrdinalIgnoreCase))?.IconUrl,
        };
    }



    /// <summary>
    /// Which of an Xbox title's content groups are fully unlocked, or null when the question
    /// cannot be answered honestly (0.51.23).
    /// </summary>
    /// <remarks>
    /// Null — not an empty set — for a title whose definitions were last read INCOMPLETELY:
    /// "every achievement in the group is unlocked" means nothing when the group's
    /// membership is only partly known, and an empty set would read as "nothing was
    /// complete", which is a claim. Null also covers a cache with no snapshot yet.
    /// The read happens only at session start and end, not on every presence tick.
    /// </remarks>
    private IReadOnlySet<string>? XboxGroupsComplete(string titleId, XboxGameItemViewModel row)
    {
        if (!row.DefinitionsComplete || _cache is null || _settings.XboxXuid is not { } xuid)
            return null;
        if (_cache.TryLoadXboxSnapshot(xuid, titleId) is not { } snapshot) return null;

        var achieved = new HashSet<string>(
            snapshot.PlayerState
                .Where(s => s.Value.State.Equals("achieved", StringComparison.OrdinalIgnoreCase))
                .Select(s => s.Value.Id),
            StringComparer.OrdinalIgnoreCase);
        return Core.Xbox.XboxSessionGroups.CompleteGroups(
            snapshot.Defs, achieved, _cache.GetXboxAchievementGroups(xuid, titleId));
    }

    /// <summary>
    /// The opt-in "open the recap by itself" setting (0.51.15). Read live rather than
    /// captured, so switching it in Settings takes effect on the very next card.
    /// </summary>
    internal bool RecapAutoOpen => _settings.RecapAutoOpen;

    /// <summary>
    /// Read at each close request (0.55.1), not captured, so a Save applies to the very next
    /// click on the X; the drawer edits the live object and an app-only Save re-points it.
    /// </summary>
    internal bool CloseToTray => _settings.CloseToTray;

    /// <summary>
    /// Where exported recap cards go, or null to ask each time (0.51.27). Read live so a
    /// folder chosen in Settings applies to the very next export without a restart.
    /// </summary>
    internal string? ScreenshotFolder => _settings.ScreenshotFolder;

    /// <summary>The game row's current counts — the recorder diffs these at start vs end.</summary>
    private SessionSnapshot? SnapshotFor(string platform, string gameKey)
    {
        switch (platform)
        {
            case "Steam":
                // An unknown unlocked count ("? / N") is no snapshot at all, never a 0: the
                // recorder then adopts its baseline the moment the real count is learned, so
                // the recap cannot claim every earlier unlock as this session's (review M4).
                return uint.TryParse(gameKey, out var appId)
                    && Games.FirstOrDefault(g => g.AppId == appId) is { AchievementUnlocked: { } unlocked } steamRow
                    ? new SessionSnapshot(steamRow.ShownUnlocked ?? unlocked, steamRow.ShownTotal ?? 0, null)
                    : null;
            case "Xbox":
                return Xbox.Games.FirstOrDefault(g =>
                        g.TitleId.Equals(gameKey, StringComparison.OrdinalIgnoreCase)) is { } xboxRow
                    ? new SessionSnapshot(
                        xboxRow.AchievementUnlocked, xboxRow.AchievementTotal, xboxRow.ScoreEarned,
                        CompleteGroups: XboxGroupsComplete(gameKey, xboxRow))
                    : null;
            case "RPCS3":
                return Rpcs3.Games.FirstOrDefault(g =>
                        g.NpCommId.Equals(gameKey, StringComparison.OrdinalIgnoreCase)) is { } rpcs3Row
                    ? new SessionSnapshot(
                        rpcs3Row.EarnedTotal, rpcs3Row.DefinedTotal, null, rpcs3Row.HasPlatinum)
                    : null;
            default:
                return Psn.Games.FirstOrDefault(g =>
                        g.NpCommunicationId.Equals(gameKey, StringComparison.OrdinalIgnoreCase)) is { } psnRow
                    ? new SessionSnapshot(
                        psnRow.EarnedTotal, psnRow.DefinedTotal, null, psnRow.HasPlatinum)
                    : null;
        }
    }

    private void OnAchievementUnlocked(UnlockedAchievement unlock)
    {
        StatusMessage = $"Achievement unlocked: {unlock.Def.DisplayName}!";
        var celebration = RecordSteamUnlock(unlock);
        UnlockToastPresenter(unlock, false, celebration);
        // No row advance here: the poll that detected this unlock raises StateRefreshed in
        // the same cycle, and AdvanceSteamRow is the row's reconciler for every game (M3).
    }

    /// <summary>
    /// An unlock spotted in Steam's local files (~1 s after it pops in-game),
    /// before the Web API knows. Show it immediately; the next API poll confirms.
    /// </summary>
    internal void OnProvisionalUnlock(UnlockedAchievement unlock)
    {
        StatusMessage = UnlockStatusText.ProvisionalUnlock(unlock.Def.DisplayName);
        var celebration = RecordSteamUnlock(unlock);
        UnlockToastPresenter(unlock, true, celebration);

        // The library row must agree with the other surfaces immediately (the 0.48.3 rule,
        // Steam edition — owner-reported 6 Aug 2026: the pane read 1/33 and the "1 new"
        // badge was up while the row still said 0/33, until a double-click rebuilt it; this
        // title's lagging stats meant no confirmation ever came to heal it). A provisional
        // unlock is by definition absent from the confirmed snapshots that feed SetCounts,
        // and the watcher's history gate raises each at most once, so a one-step advance is
        // monotonic; the next StateRefreshed reconciles via Math.Max. Counts the row has
        // never learned stay unknown — advancing null would fabricate a "1 / 0" game.
        if (Games.FirstOrDefault(g => g.AppId == unlock.AppId) is { } row
            && row.AchievementUnlocked is { } unlockedSoFar
            && row.AchievementTotal is { } total)
        {
            row.SetCounts(unlockedSoFar + 1, total);
            ApplyCountedFromCache(row);
        }

        if (SelectedGame?.AppId == unlock.AppId)
        {
            var item = Achievements.FirstOrDefault(a =>
                a.ApiName.Equals(unlock.Def.ApiName, StringComparison.OrdinalIgnoreCase));
            if (item is not null)
            {
                var changed = !item.Unlocked || !item.IsProvisional || item.IsPinned;
                item.Unlocked = true;
                item.UnlockTime ??= unlock.UnlockTime;
                item.IsProvisional = true;
                if (item.IsPinned)
                {
                    // Auto-unpin, immediate half: the on-screen row loses its pin the
                    // moment the unlock lands (the watcher funnel already deleted the
                    // stored pin; this delete covers paths that raise without it).
                    item.IsPinned = false;
                    _cache?.SetPinned(_settings.SteamId64!, unlock.AppId, item.ApiName, false);
                }
                if (changed)
                {
                    RecalculateCounts();
                    AchievementsView.Refresh();
                }
            }
        }
    }

    /// <summary>
    /// The Web API confirmed a locally announced unlock. No new toast; just retire the
    /// "(detected locally — syncing to Steam)" status wording, which otherwise lingers
    /// and reads like a pending sync. A status that has since moved on is left alone.
    /// </summary>
    private void OnUnlockSyncConfirmed(UnlockedAchievement unlock)
    {
        if (UnlockStatusText.ShouldReplaceWithConfirmed(StatusMessage, unlock.Def.DisplayName))
            StatusMessage = UnlockStatusText.ConfirmedUnlock(unlock.Def.DisplayName);
    }

    [SuppressMessage("Design", "CA1031", Justification =
        "A WPF toast must be fail-soft so it cannot break the watcher event chain; failures are logged.")]
    private static void ShowToast(UnlockedAchievement unlock, bool provisional, string celebration)
    {
        try
        {
            Views.NotificationWindow.ShowUnlock(unlock, provisional, celebration);
        }
        catch (Exception ex)
        {
            // A failed toast must never take down the watcher's event chain;
            // the list itself is kept current by OnStateRefreshed.
            DiagnosticLog.Current.WriteException(
                "Application", "Notification.Steam", ex, severity: "Warning");
        }
    }

    /// <summary>Returns the toast's celebration header ("" for a normal unlock).</summary>
    private string RecordSteamUnlock(UnlockedAchievement unlock)
    {
        var gameName = Games.FirstOrDefault(g => g.AppId == unlock.AppId)?.Name ?? $"App {unlock.AppId}";
        double? rarity = null;
        var cached = _cache?.TryLoadSnapshot(_settings.SteamId64!, unlock.AppId);
        if (cached?.GlobalPercent.TryGetValue(unlock.Def.ApiName, out var percent) == true)
            rarity = percent;

        RecordInAppUnlock(new InAppUnlockInfo(
            "Steam", unlock.AppId.ToString(), gameName, unlock.Def.DisplayName,
            rarity, 0, unlock.UnlockTime));

        // Completion check against the persisted snapshot, counting this unlock even when
        // the stored row lags (provisional unlocks live in history, not player state).
        //
        // CR-21 (audit 2026-07 finding #8): the claim that used to sit here — "a stale snapshot can
        // only under-count: a celebration may be missed, never faked" — was FALSE, because the two
        // operands come from tables with different lifetimes. SaveSnapshot DELETEs and rebuilds
        // steam_achievement_defs_v2 whenever the response was complete, while
        // steam_player_achievements_v2 is NEVER pruned (no DELETE against it exists anywhere in the
        // repo) and TryLoadSnapshot reads the two with independent, unjoined queries. So an
        // api_name that has left the schema — a developer reworking or removing achievements —
        // keeps contributing an unlocked row forever, and the raw count could exceed the definition
        // count and fire a permanent, repeatable false "100% COMPLETED!".
        //
        // Counting only unlocked rows that STILL have a definition restores the invariant by
        // construction: the count can no longer exceed Defs.Count, so the test can only under-fire.
        // 0.55.104: Steam's rule: only the achievements Steam counts must be unlocked (archived
        // and unowned-DLC ones left out), still intersected with the stored definitions so the
        // CR-21 guarantee holds. No set data: the whole list, as before.
        var counted = _cache?.GetSteamCountedApiNames(_settings.SteamId64!, unlock.AppId);
        var completesGame = cached is not null && UnlockCelebrations.CompletesGame(
            [.. cached.Defs.Select(d => d.ApiName).Where(n => counted is null || counted.Contains(n))],
            cached.PlayerState.Values.Where(s => s.Unlocked).Select(s => s.ApiName),
            unlock.Def.ApiName);

        // 0.55.106 (owner design 14 November 2026): the unlock that completes one of Steam's
        // achievement sets says so, "100% COMPLETED!" outranking it. Named-set games only (a
        // game without sets has one list, and its completion is the 100% toast). Same
        // under-fire rule: only the set's counted members with a stored definition.
        int? completedSet = null;
        string? setName = null;
        var steamSets = cached is null ? null : _cache?.GetSteamSets(_settings.SteamId64, unlock.AppId);
        if (cached is not null && steamSets is { HasNamedSets: true })
        {
            completedSet = SteamSetCompletion.CompletedSet(
                _cache!.GetSteamCountedSetMembers(_settings.SteamId64, unlock.AppId),
                [.. cached.Defs.Select(d => d.ApiName)],
                cached.PlayerState.Values.Where(s => s.Unlocked).Select(s => s.ApiName),
                unlock.Def.ApiName);
            if (completedSet is { } group && steamSets.Sets.FirstOrDefault(s => s.GroupId == group) is { } set)
                setName = SteamSetSchema.Label(set);
            // The row's star at once (owner pick A): this unlock finished the base set, or the
            // whole game (which includes it). Steam's own verdict replaces it at the next read.
            if (completedSet == 0 || (completesGame && steamSets.Members.Values.Any(m => m.GroupId == 0 && !m.Archived)))
                Games.FirstOrDefault(g => g.AppId == unlock.AppId)?.MarkBaseSetEarned();
        }
        return UnlockCelebrations.Label(
            UnlockCelebrations.Decide(completesGame, "", rarity, completesSet: completedSet is not null),
            rarity, setName);
    }

    private void RecordInAppUnlock(InAppUnlockInfo info)
    {
        InsertLiveUnlockIntoFeed(info);
        RecentUnlockCount++;

        if (info.Platform.Equals("Steam", StringComparison.OrdinalIgnoreCase) &&
            uint.TryParse(info.GameKey, out var appId))
            Games.FirstOrDefault(g => g.AppId == appId)?.AddUnreadUnlock();
        else if (info.Platform.Equals("Xbox", StringComparison.OrdinalIgnoreCase))
            Xbox.AddUnreadUnlock(info.GameKey);
        else if (info.Platform.Equals("PlayStation", StringComparison.OrdinalIgnoreCase))
            Psn.AddUnreadUnlock(info.GameKey);
        else if (info.Platform.Equals("RPCS3", StringComparison.OrdinalIgnoreCase))
            Rpcs3.AddUnreadUnlock(info.GameKey);

        // Everything above is RECORD-KEEPING and always runs — the feed, the unread count and
        // the per-game badge are all still true of an unlock earned while the app was closed.
        // Only the INTERRUPTION below is withheld once it is old news (owner-reported and
        // owner-decided, 4 August 2026; see UnlockRecency). The launch sync discovers such
        // unlocks as new and used to push them through this banner exactly like a live one,
        // while the "While you were away" digest was already reporting them — two signals for
        // one unlock.
        if (!UnlockRecency.ShouldInterrupt(info.UnlockedAt, DateTimeOffset.Now)) return;

        _bannerUnlockCount = IsUnlockBannerVisible ? _bannerUnlockCount + 1 : 1;
        var detail = new List<string>();
        if (info.RarityPercent is { } rarity) detail.Add($"{rarity:0.#}% rarity");
        if (info.Gamerscore > 0) detail.Add($"{info.Gamerscore} G");
        var suffix = detail.Count > 0 ? $" · {string.Join(" · ", detail)}" : "";
        var more = _bannerUnlockCount > 1 ? $"  (+{_bannerUnlockCount - 1} more)" : "";
        UnlockBannerText = $"{info.Platform}: {info.AchievementName} - {info.GameName}{suffix}{more}";
        IsUnlockBannerVisible = true;
        _unlockBannerTimer.Stop();
        _unlockBannerTimer.Start();
    }

    [RelayCommand]
    private void ToggleRecentUnlocks()
    {
        IsRecentUnlocksOpen = !IsRecentUnlocksOpen;
        if (!IsRecentUnlocksOpen) return;
        // Opening acknowledges the "new" count; the per-game badges stay until
        // "Mark all read" (or per-game marking) clears them.
        RecentUnlockCount = 0;
        _ = ReloadUnlockFeedAsync();
    }

    [RelayCommand]
    private void CloseRecentUnlocks() => IsRecentUnlocksOpen = false;

    [RelayCommand]
    private void ClearRecentUnlocks()
    {
        foreach (var game in Games)
            game.ClearUnreadUnlocks();
        foreach (var game in Xbox.Games)
            game.ClearUnreadUnlocks();
        foreach (var game in Psn.Games)
            game.ClearUnreadUnlocks();
        // STM-10: RPCS3 rows take unread badges too (RecordInAppUnlock) and kept them.
        foreach (var game in Rpcs3.Games)
            game.ClearUnreadUnlocks();

        RecentUnlockCount = 0;
        IsRecentUnlocksOpen = false;

        _unlockBannerTimer.Stop();
        IsUnlockBannerVisible = false;
        _bannerUnlockCount = 0;
        UnlockBannerText = "";
    }

    /// <summary>
    /// Rebuilds the history feed from the cache: the newest batch of every dated
    /// unlock across all four platforms, grouped by local day. The SQLite read
    /// hops off the dispatcher (M-09); a failure leaves the previous content.
    /// </summary>
    private async Task ReloadUnlockFeedAsync()
    {
        if (_cache is null || _unlockFeedLoading) return;
        _unlockFeedLoading = true;
        try
        {
            var cache = _cache;
            var batch = await Task.Run(() => cache.GetUnlockHistoryFeed(
                _settings.SteamId64, _settings.XboxXuid, _settings.PsnAccountId,
                Rpcs3Install.HistoryProfile(_settings), UnlockHistoryFeed.BatchSize, 0));
            UnlockFeedDays.Clear();
            _unlockFeedKeys.Clear();
            AppendUnlockFeedEntries(batch);
            _unlockFeedDbLoaded = batch.Count;
            CanShowMoreUnlocks = batch.Count == UnlockHistoryFeed.BatchSize;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current.WriteException("App", "UnlockFeed.Reload", ex, severity: "Warning");
        }
        finally
        {
            _unlockFeedLoading = false;
        }
    }

    [RelayCommand]
    private async Task ShowMoreUnlocksAsync()
    {
        if (_cache is null || _unlockFeedLoading) return;
        _unlockFeedLoading = true;
        try
        {
            var cache = _cache;
            var offset = _unlockFeedDbLoaded;
            var batch = await Task.Run(() => cache.GetUnlockHistoryFeed(
                _settings.SteamId64, _settings.XboxXuid, _settings.PsnAccountId,
                Rpcs3Install.HistoryProfile(_settings), UnlockHistoryFeed.BatchSize, offset));
            AppendUnlockFeedEntries(batch);
            _unlockFeedDbLoaded += batch.Count;
            CanShowMoreUnlocks = batch.Count == UnlockHistoryFeed.BatchSize;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current.WriteException("App", "UnlockFeed.ShowMore", ex, severity: "Warning");
        }
        finally
        {
            _unlockFeedLoading = false;
        }
    }

    /// <summary>Appends already-DESC-ordered entries, opening a new day group on each label change.</summary>
    private void AppendUnlockFeedEntries(IEnumerable<UnlockHistoryEntry> entries)
    {
        var now = DateTimeOffset.Now;
        foreach (var entry in entries)
        {
            var item = new UnlockFeedItemViewModel(entry);
            if (!_unlockFeedKeys.Add(item.Key)) continue;
            var label = UnlockHistoryFeed.DayLabel(entry.UnlockedAt, now);
            var group = UnlockFeedDays.LastOrDefault();
            if (group is null || group.Label != label)
            {
                group = new UnlockFeedDayViewModel(label);
                UnlockFeedDays.Add(group);
            }
            group.Items.Add(item);
        }
    }

    /// <summary>A fresh in-session unlock lands at the top of today's group immediately.</summary>
    private void InsertLiveUnlockIntoFeed(InAppUnlockInfo info)
    {
        // Nothing to maintain before the feed has ever been built; the next open
        // reloads from the cache, which already holds this unlock durably.
        if (UnlockFeedDays.Count == 0 && !IsRecentUnlocksOpen) return;

        var item = UnlockFeedItemViewModel.FromLiveUnlock(info);
        if (!_unlockFeedKeys.Add(item.Key)) return;
        var label = UnlockHistoryFeed.DayLabel(info.UnlockedAt, DateTimeOffset.Now);
        var group = UnlockFeedDays.FirstOrDefault();
        if (group is null || group.Label != label)
        {
            group = new UnlockFeedDayViewModel(label);
            UnlockFeedDays.Insert(0, group);
        }
        group.Items.Insert(0, item);
    }

    [RelayCommand]
    private void MarkGameRead(object? game)
    {
        switch (game)
        {
            case GameItemViewModel steam:
                steam.ClearUnreadUnlocks();
                break;
            case XboxGameItemViewModel xbox:
                xbox.ClearUnreadUnlocks();
                break;
            case PsnGameItemViewModel psn:
                psn.ClearUnreadUnlocks();
                break;
            case Rpcs3GameItemViewModel rpcs3:
                rpcs3.ClearUnreadUnlocks();
                break;
        }
    }

    partial void OnRecentUnlockCountChanged(int value) =>
        OnPropertyChanged(nameof(RecentUnlockButtonText));

    /// <summary>
    /// Applies freshly fetched player state to the visible list, so the UI stays
    /// current (~every poll interval) even if an unlock toast was missed or the game
    /// was selected before the unlocks happened. Cached fallbacks still reconcile the
    /// list, but only a live fetch advances the "last achievement sync" age (D-M02).
    /// </summary>
    // Internal for checks (the XboxViewModel.OnStateRefreshed precedent).
    internal void OnStateRefreshed(uint appId, IReadOnlyList<PlayerAchievement> state, DataProvenance provenance)
    {
        if (provenance == DataProvenance.Live) MarkSteamAchievementsRefreshed();
        AdvanceSteamRow(appId, state);
        if (SelectedGame?.AppId != appId) return;

        // Keep the latest state even while a foreground load is rebuilding the
        // collection; LoadAchievementsAsync reapplies it after adding rows.
        _latestSteamStateAppId = appId;
        _latestSteamState = state.ToArray();
        if (Achievements.Count == 0) return;

        if (ApplySteamStateToVisibleList(appId, state))
        {
            RecalculateCounts();
            AchievementsView.Refresh();
        }
    }

    /// <summary>
    /// Keeps the library row monotonic while Steam's Web API catches up, for EVERY game the
    /// state is about, open or not (review M3, 26 Sept 2026).
    /// </summary>
    /// <remarks>
    /// This ran only for the selected game, after the list's own early returns, while
    /// OnAchievementUnlocked relies on it as the row's reconciler. So a confirmed unlock on a
    /// running game that was not open never reached the row, and the session recap, which
    /// reads the row, stored "nothing earned" for good. In local mode and in API mode without
    /// Steam's local files every unlock takes that path. A row whose unlocked count is unknown
    /// ("? / N") is learned here too (review M4): an unknown count gives the session recorder
    /// no snapshot, so its baseline is adopted from the count learned here, never a 0.
    /// </remarks>
    private void AdvanceSteamRow(uint appId, IReadOnlyList<PlayerAchievement> state)
    {
        if (state.Count == 0 || Games.FirstOrDefault(g => g.AppId == appId) is not { } game) return;
        var unlocked = Math.Max(game.AchievementUnlocked ?? 0, state.Count(a => a.Unlocked));
        var total = Math.Max(game.AchievementTotal ?? 0, state.Count);
        game.SetCounts(unlocked, total);
        ApplyCountedFromCache(game);
    }

    /// <summary>
    /// 0.55.104 ("counts follow Steam"): the row's counted pair as storage derived it
    /// (CacheDb.RecountSteamGame, called by every Steam count writer). Read after each place
    /// the raw pair changes, so the row shows and judges completion by Steam's rule.
    /// </summary>
    private void ApplyCountedFromCache(GameItemViewModel game)
    {
        if (_cache is null || _settings.SteamId64 is not { } account) return;
        var (unlocked, total) = _cache.GetSteamCountedPair(account, game.AppId);
        game.SetCounted(unlocked, total, _cache.IsSteamBaseSetComplete(account, game.AppId)); // 0.55.106
    }

    /// <summary>
    /// Applies Steam Community progress counters without rebuilding the selected-game collection.
    /// This keeps the visible bar/text current while preserving selection, search, filters, and pins.
    /// </summary>
    private void OnProgressRefreshed(uint appId, IReadOnlyList<AchievementProgress> progress)
    {
        if (SelectedGame?.AppId != appId || progress.Count == 0) return;

        var byName = progress.ToDictionary(p => p.ApiName, StringComparer.OrdinalIgnoreCase);
        var changed = false;
        foreach (var item in Achievements)
        {
            if (!byName.TryGetValue(item.ApiName, out var fresh)) continue;
            if (item.ProgressCurrent != fresh.Current)
            {
                item.ProgressCurrent = fresh.Current;
                changed = true;
            }
            if (item.ProgressTarget != fresh.Target)
            {
                item.ProgressTarget = fresh.Target;
                changed = true;
            }
        }
        if (!changed) return;

        // Deliberately no achievement-freshness mark here: counters come from the
        // Community page, not an unlock-state fetch, so the "last achievement
        // sync" age advances only on live state syncs (D-M02 gate; audit P2-L03).
        AchievementsView.Refresh();
    }

    private bool ApplySteamStateToVisibleList(uint appId, IReadOnlyList<PlayerAchievement> state)
    {
        var byName = new Dictionary<string, PlayerAchievement>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in state) byName[a.ApiName] = a;

        var changed = false;
        foreach (var item in Achievements)
        {
            byName.TryGetValue(item.ApiName, out var fresh);
            var overlaid = _provisionalSteamUnlocks.Overlay(appId, item.ApiName, fresh);
            if (overlaid.State is not { } effective) continue;

            if (!effective.Unlocked)
            {
                // Steam may report stale locked state briefly after its local
                // client has announced an unlock. Achievements are monotonic.
                continue;
            }

            if (!item.Unlocked)
            {
                item.Unlocked = true;
                item.UnlockTime = effective.UnlockTime;
                item.IsProvisional = overlaid.IsProvisional;
                if (item.IsPinned)
                {
                    // Auto-unpin, immediate half (owner design 13 Aug 2026).
                    item.IsPinned = false;
                    _cache?.SetPinned(_settings.SteamId64!, appId, item.ApiName, false);
                }
                changed = true;
            }
            else if (item.IsProvisional && !overlaid.IsProvisional)
            {
                // The API caught up with a locally detected unlock.
                item.IsProvisional = false;
                item.UnlockTime = effective.UnlockTime ?? item.UnlockTime;
                changed = true;
            }
            else if (!item.IsProvisional && overlaid.IsProvisional)
            {
                item.IsProvisional = true;
                item.UnlockTime ??= effective.UnlockTime;
                changed = true;
            }
            else if (item.UnlockTime is null && effective.UnlockTime is not null)
            {
                item.UnlockTime = effective.UnlockTime;
                changed = true;
            }
        }
        return changed;
    }

    /// <summary>
    /// Queues a gentle background sync of achievement counts for every game
    /// LibrarySyncPlanner says is due: games played since their last successful
    /// check and throttled retries of failed checks. 100%-completed games are
    /// skipped by every automatic check (manual per-game Refresh still works).
    /// </summary>
    private void StartLibrarySync()
    {
        if (_cache is null || _syncService is null || Games.Count == 0) return;

        var info = _cache.GetGameSyncInfo(_settings.SteamId64!);
        var now = DateTimeOffset.UtcNow;
        var needsSync = new List<uint>();
        foreach (var game in Games)
        {
            var known = info.TryGetValue(game.AppId, out var i);
            if (known && i.Total is { } total)
            {
                // Local mode's schema-only rows carry a known total over an honestly
                // unknown unlocked count — "? / N", never a fabricated zero.
                if (i.UnlockedKnown) game.SetCounts(i.Unlocked, total);
                else game.SetTotalOnly(total);
                game.SetCounted(i.CountedUnlocked, i.CountedTotal, i.BaseSetComplete); // 0.55.104, 0.55.106
            }
            if (LibrarySyncPlanner.ShouldSync(known ? i : null, now))
                needsSync.Add(game.AppId);
        }

        if (needsSync.Count > 0)
        {
            _syncService.Start(needsSync);
            StatusMessage = $"Checking achievements for {needsSync.Count} games in the background…";
        }
    }

    private void OnGameSynced(uint appId, int unlocked, int total)
    {
        MarkSteamAchievementsRefreshed();
        if (Games.FirstOrDefault(g => g.AppId == appId) is { } game)
        {
            game.SetCounts(
                Math.Max(game.AchievementUnlocked ?? 0, unlocked),
                Math.Max(game.AchievementTotal ?? 0, total));
            ApplyCountedFromCache(game);
        }
        // The background library check just SAVED this game's fresh defs; if it is the
        // open, art-gapped game, adopt the icons now — free, and instant when Valve's
        // ~1.5 h icon clock happens to land during an ordinary sync.
        if (appId == _artHealAppId) TryAdoptSelectedArt();
    }

    /// <summary>
    /// Local mode only (0.54.16): the walk learned a game's schema total but this PC holds no
    /// local data for it. Only a row with no known unlocked count adopts the schema-only
    /// "? / N" shape — a row already carrying counts (an earlier public-era sync, or live
    /// session state) is better evidence and must never be downgraded to unknown.
    /// </summary>
    // Internal for checks (the OnStateRefreshed precedent): the downgrade guard is the
    // whole contract, and driving it directly pins it without standing up a live walk.
    internal void OnGameTotalDiscovered(uint appId, int total)
    {
        MarkSteamAchievementsRefreshed();
        if (Games.FirstOrDefault(g => g.AppId == appId) is { } game &&
            game.AchievementUnlocked is null)
        {
            game.SetTotalOnly(Math.Max(total, game.AchievementTotal ?? 0));
            ApplyCountedFromCache(game);
        }
    }

    private void OnSyncProgress(int done, int queued)
    {
        // Periodic progress only. The terminal message comes from OnSyncFinished so it
        // can tell success apart from a walk that finished with unchecked games — a raw
        // attempt count (which includes failures) must never be reported as "complete".
        if (done != queued && done % 25 == 0)
            StatusMessage = $"Checking library achievements… {done}/{queued}";
    }

    /// <summary>
    /// The sync-problem banner at the top of the Steam tab (owner request, 15 August 2026).
    /// </summary>
    /// <remarks>
    /// Bug SDHJ9Z: a friend's first sync hit two games Steam refused, and all he saw was a
    /// sentence in the bottom-left corner that read as an account-wide privacy failure. His
    /// verdict: <i>"if it's just a single game that is being flagged whilst other games are
    /// showing correctly, then this can cause confusion."</i>
    /// <para>
    /// Three owner decisions are encoded here and must not be quietly changed.
    /// <b>(1) It PERSISTS</b> until Show me or Dismiss — an auto-collapsing banner was proposed
    /// and he overruled it: <i>"it needs to stay displayed until they click 'show me' or dismiss
    /// it, as if they go away and come back, they may miss the error."</i>
    /// <b>(2) It fires ONCE PER COMPLETED PASS</b>, never per failure — Steam threw three 500s
    /// in two minutes in his friend's log, and per-failure firing would talk over him.
    /// <b>(3) The wording must say how many games, that the rest are fine, and that the user's
    /// settings are not the cause.</b> That last claim is honest by construction: an
    /// account-wide fault hard-stops the walk and raises <c>Paused</c> instead, so reaching
    /// <c>Finished</c> with failures PROVES other games succeeded.
    /// </para>
    /// </remarks>
    [ObservableProperty]
    private bool isSyncProblemVisible;

    [ObservableProperty]
    private string syncProblemHeadline = "";

    [ObservableProperty]
    private string syncProblemDetail = "";

    [RelayCommand]
    private void DismissSyncProblem() => IsSyncProblemVisible = false;

    /// <summary>Show me: Settings > Steam already lists the affected games.</summary>
    [RelayCommand]
    private async Task ShowSyncProblems()
    {
        IsSyncProblemVisible = false;
        await OpenSettings();
    }

    // Internal for checks (the OnStateRefreshed precedent above): the banner's whole contract is
    // in this method's branches, and driving it directly is what lets a check pin the wording,
    // the counts, and the clean-pass retirement without standing up a live sync.
    // Which of the two the shared banner is showing, so a reconfigure retires only the privacy one.
    private bool _syncProblemIsPrivacy;

    partial void OnIsSyncProblemVisibleChanged(bool value)
    {
        if (!value) _syncProblemIsPrivacy = false;
    }

    /// <summary>
    /// The privacy banner (0.55.3, owner-approved wording 18 September 2026; design picked
    /// 28 August): an uncorroborated privacy refusal ended the walk, and the status-bar line
    /// that says so is overwritten within seconds. Same banner, same persistence rule, and
    /// Show me lands on Settings > Steam where BOTH ways out live.
    /// </summary>
    internal void OnSteamPrivacyBlocked()
    {
        SyncProblemHeadline = "Steam can't read your achievements: your game details aren't public.";
        SyncProblemDetail =
            "Set Game details to Public in your Steam privacy settings, or turn on local mode in " +
            "Settings → Steam. Local mode is limited to what this PC's Steam client knows.";
        IsSyncProblemVisible = true;
        _syncProblemIsPrivacy = true;
    }

    internal void OnSyncFinished(int succeeded, int failed, int total)
    {
        if (failed == 0)
        {
            StatusMessage = $"Library achievement check complete ({total} games).";
            // A clean pass retires a banner left over from an earlier one: the problem it
            // named is gone, so leaving it up would be a lie the user has to dismiss.
            IsSyncProblemVisible = false;
            return;
        }

        // The resting truth, kept in the status bar after the banner is dismissed.
        StatusMessage = $"Synced {succeeded} of {total} games.";

        SyncProblemHeadline = failed == 1
            ? $"1 game couldn't sync. The other {succeeded} are up to date."
            : $"{failed} games couldn't sync. The other {succeeded} are up to date.";
        SyncProblemDetail =
            "Steam didn't return their data. They'll be retried automatically. " +
            "This isn't a problem with your account or privacy settings.";
        IsSyncProblemVisible = true;
        _syncProblemIsPrivacy = false;
    }

    partial void OnSearchTextChanged(string value) => GamesView.Refresh();

    partial void OnShowOnlyAchievementGamesChanged(bool value) => GamesView.Refresh();

    partial void OnHideInactiveGamesChanged(bool value) => GamesView.Refresh();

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
        nameof(GameItemViewModel.HasNoAchievements),
        nameof(GameItemViewModel.LastPlayedUnix));

    // Re-sorts for the mode; the deferred swap ends in the one refresh that also
    // re-runs the predicate (0.54.22, proven by the runner).
    partial void OnFilterModeChanged(string value) => AchievementListSort.Apply(AchievementsView, value);

    partial void OnAchievementSearchTextChanged(string value) => AchievementsView.Refresh();

    partial void OnSelectedGameChanged(GameItemViewModel? value)
    {
        AchievementSearchText = "";
        // Back to All on every game switch (owner decision, 31 August 2026) —
        // unlike the state radios, which persist while browsing.
        TagFilter.Reset();
        // The hours line changes with the selection immediately; the session line is
        // nulled rather than recomputed so the previous game's timer can never flash
        // under the new name — the next 1 s tick restores it when this IS the tracked game.
        SelectedGameHoursLine = HeaderPlaytime.TotalLine(value?.PlaytimeMinutes);
        SelectedGameSessionLine = null;
        Changes.Load(_cache, "Steam", _settings.SteamId64,
            value?.AppId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        _ = LoadAchievementsAsync(value);
    }

    /// <summary>
    /// The game-list filter, shared by the view predicate and the loaded-count
    /// message. The message must NOT enumerate <see cref="GamesView"/>: with live
    /// shaping on, a bulk rebuild leaves the view pending a deferred refresh, and
    /// enumerating it in that window returns 0 rows (live incident, 23 July 2026 —
    /// "Loaded 0 games (469 hidden by your filters)" under a fully visible list).
    /// </summary>
    private bool IsGameVisible(GameItemViewModel game)
    {
        if (ShowOnlyAchievementGames && !game.HasAchievements) return false;
        if (HideInactiveGames && game.IsInactive) return false;
        return string.IsNullOrWhiteSpace(SearchText) ||
               game.Name.Contains(SearchText, StringComparison.OrdinalIgnoreCase);
    }

    private static void RunOnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) action();
        else dispatcher.Invoke(action);
    }
}
