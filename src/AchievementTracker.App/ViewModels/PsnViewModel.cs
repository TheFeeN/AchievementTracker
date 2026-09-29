using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Windows;
using System.Windows.Data;
using AchievementTracker.Core.Models;
using AchievementTracker.Core.Psn;
using AchievementTracker.Core.Services;
using AchievementTracker.Core.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AchievementTracker.App.ViewModels;

/// <summary>
/// Drives the PlayStation tab: Sony's unofficial mobile API for the trophy
/// library and per-title trophies, poll-based unlock detection, cache-first
/// loading. Mirrors XboxViewModel's shape deliberately.
/// </summary>
public partial class PsnViewModel : ObservableObject, IAsyncDisposable, IContentGroupSummarySource
{
    private AppSettings _settings = new();
    private CacheDb? _cache;
    private PsnClient? _client;
    private PsnWatcher? _watcher;
    private readonly LatestOperationCoordinator _foregroundLoad = new();
    private readonly ProgressBaselines _progressBaselines = new();
    private string? _activePresenceTitleId;
    private string? _activePresenceGameName;
    // The key the session recorder was last given (null when idle), so a stub session keyed
    // by a presence id can be recognised when its trophy row appears (0.54.8).
    private string? _sessionKeyReported;
    private string? _activePresencePlatform;
    private readonly Dictionary<string, PsnTrophyCounts> _earnedByTitle =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Titles whose lazy group-names fetch was already attempted this process —
    /// success or failure, one spend each (the 0.48.33 throttle shape). A fresh
    /// launch re-arms failures; a success never needs re-arming because the
    /// names land in the cache.
    /// </summary>
    private readonly HashSet<string> _groupNamesFetchAttempted =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Titles whose pre-v10 groupless cache already got its one
    /// self-healing re-fetch this process (0.49.9).</summary>
    private readonly HashSet<string> _groupHealAttempted =
        new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    /// <summary>Test seam: the presence-activity timestamp source (deterministic in checks).</summary>
    internal Func<DateTimeOffset> PresenceNow { get; set; } = static () => DateTimeOffset.UtcNow;

    /// <summary>Raised when the owner clicks a PlayStation now-playing toast; MainWindow
    /// activates itself, selects the PlayStation tab, and shows the running game.</summary>
    public event Action? NowPlayingViewRequested;

    private readonly NowPlayingToastGate _nowPlayingGate = new();

    /// <summary>Test seam: checks must never construct a real toast window
    /// (game name, detail line, icon URL, click action).</summary>
    internal Action<string, string, string?, Action> NowPlayingToastPresenter { get; set; }
        = Views.NotificationWindow.ShowNowPlaying;

    /// <summary>
    /// Stops the presence/trophy watcher and cancels any in-flight foreground
    /// load. Idempotent; part of coordinated window shutdown (M-01).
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
        _client?.Dispose();
        _client = null;
    }

    public event Action<InAppUnlockInfo>? InAppAchievementUnlocked;

    /// <summary>
    /// Persistent PlayStation-tab reminder shown when the saved NPSSO token
    /// has expired. Cleared only after reconfiguration or disconnect.
    /// </summary>
    [ObservableProperty]
    private string connectionAlert = "";

    public bool HasConnectionAlert => ConnectionAlert.Length > 0;

    partial void OnConnectionAlertChanged(string value) => OnPropertyChanged(nameof(HasConnectionAlert));

    /// <summary>The tab-header outage dot (FeatureRequests #3): amber while the
    /// PlayStation Network is tripped. Recomposed on the main view model's
    /// one-second clock — shared state only, no traffic.</summary>
    [ObservableProperty]
    private bool hasServiceOutage;

    [ObservableProperty]
    private string serviceOutageText = "";

    public PsnViewModel()
    {
        GamesView = CollectionViewSource.GetDefaultView(Games);
        GamesView.Filter = o => IsGameVisible((PsnGameItemViewModel)o);
        GamesView.SortDescriptions.Add(new SortDescription(nameof(PsnGameItemViewModel.HasNoAchievements), ListSortDirection.Ascending));
        GamesView.SortDescriptions.Add(new SortDescription(nameof(PsnGameItemViewModel.LastPlayedUnix), ListSortDirection.Descending));
        if (GamesView is ICollectionViewLiveShaping liveGames)
        {
            liveGames.LiveSortingProperties.Add(nameof(PsnGameItemViewModel.HasNoAchievements));
            // The activity poll advances LastPlayedUnix in-session (M-11); without live sorting
            // on it, a title with new trophy activity would not re-sort until a full reload.
            liveGames.LiveSortingProperties.Add(nameof(PsnGameItemViewModel.LastPlayedUnix));
            liveGames.IsLiveSorting = true;
            // With the filter on, a title vanishes/appears live if a sync
            // changes whether it reports any trophies.
            liveGames.LiveFilteringProperties.Add(nameof(PsnGameItemViewModel.HasNoAchievements));
            liveGames.LiveFilteringProperties.Add(nameof(PsnGameItemViewModel.IsInactive));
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
            // The tag filter ANDs with state and search; pinned rows get no
            // exemption (owner decision, 31 August 2026).
            return stateMatches && TagFilter.Matches(item) && AchievementTextFilter.Matches(
                AchievementSearchText, item.DisplayNameText, item.DescriptionText);
        };
        TagFilter.Changed += () => AchievementsView.Refresh();
        // The ordering follows the state filter (0.54.22; see AchievementListSort):
        // "All" by players, every other mode by the buckets. Group rank leads either
        // way so content groups order base-first with rows sorting INSIDE their
        // group; on an ungrouped title every rank is 0.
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

    public ObservableCollection<PsnGameItemViewModel> Games { get; } = [];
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
    private string onlineId = "";

    [ObservableProperty]
    private PsnTrophyCounts? earnedTrophies;

    /// <summary>Account trophy level; null until the trophy summary reports one.</summary>
    [ObservableProperty]
    private int? trophyLevel;

    /// <summary>
    /// Top-bar hover text. With a known level it reads "Level 468 · P 133" — the
    /// owner's choice (25 July 2026): the full tier counts live in Stats, the hover
    /// keeps only the level and the platinum count. Tier-only and empty states keep
    /// the previous wording.
    /// </summary>
    public string AccountSummaryText => (TrophyLevel, EarnedTrophies) switch
    {
        ({ } level, { } earned) => $"Level {level:N0} · P {earned.Platinum:N0}",
        ({ } level, null) => $"Level {level:N0}",
        (null, { } earned) =>
            $"P {earned.Platinum:N0} · G {earned.Gold:N0} · S {earned.Silver:N0} · B {earned.Bronze:N0}",
        _ => "Trophies earned: Sync to update",
    };

    [ObservableProperty]
    private string statusMessage = "";

    [ObservableProperty]
    private bool isBusy;

    [ObservableProperty]
    private bool isAutoSyncPaused;

    [ObservableProperty]
    private string searchText = "";

    /// <summary>Hides titles reporting no trophies at all. Persisted via Settings > PlayStation.</summary>
    [ObservableProperty]
    private bool showOnlyTrophyGames;

    /// <summary>Hides games no longer in the trophy list (M-11). Persisted via Settings > PlayStation.</summary>
    [ObservableProperty]
    private bool hideInactiveGames;

    [ObservableProperty]
    private PsnGameItemViewModel? selectedGame;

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

    /// <summary>Local filter for the selected game's displayed trophy names/descriptions.</summary>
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

    /// <summary>"P: 5 min ago" — when PSN data was last fetched (any trigger).</summary>
    [ObservableProperty]
    private string lastRefreshText = "never";

    [ObservableProperty]
    private string lastRefreshToolTip = "Last account/library sync: never\nLast trophy sync: never";

    private readonly SyncActivityTimestamps _syncActivity = new();
    private string? _syncAccountId;

    /// <summary>The status-bar ages start from the cache's stamps (0.54.60); see the Xbox twin.</summary>
    private void SeedSyncAgesFromCache()
    {
        if (_cache is null || _settings.PsnAccountId is null) return;
        _syncActivity.SeedFrom(_cache.GetSyncStamps(null, null, _settings.PsnAccountId)
            .FirstOrDefault(stamp => stamp.Platform == "PlayStation"));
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
        LastRefreshToolTip = TimeText.SyncToolTip(_syncActivity, "trophy");

        // The outage dot (FeatureRequests #3), on the same clock as every other
        // freshness surface.
        ServiceOutageText = ServiceOutageStatus.Line(
            ServiceHealthTracker.PlayStation,
            ServiceHealth.Current.OutageFor(ServiceHealthTracker.PlayStation),
            ServiceHealth.Current.TrippedCount) ?? "";
        HasServiceOutage = ServiceOutageText.Length > 0;
    }

    /// <summary>
    /// Test seam (0.52.69, the MainViewModel.ConfigureSteamForChecks pattern): configures
    /// the trophy-load trio — settings, cache, client — without Configure's watcher
    /// spin-up, so a check can drive the real LoadTrophiesAsync path against a scripted
    /// client with no background polling.
    /// </summary>
    internal void ConfigurePsnForChecks(AppSettings settings, CacheDb cache, PsnClient client)
    {
        _settings = settings;
        _cache = cache;
        _client = client;
        IsConfigured = true;
    }

    public async Task InitializeAsync(AppSettings settings, CacheDb cache)
    {
        _settings = settings;
        _cache = cache;
        ShowOnlyTrophyGames = settings.PsnShowOnlyTrophyGames;
        HideInactiveGames = settings.PsnHideInactiveGames;
        var npsso = SettingsStore.TryGetPsnNpsso(settings);
        if (settings.IsPsnConfigured && npsso is not null)
        {
            Configure(npsso);
            if (IsAutoSyncPaused) LoadCachedLibraryWhilePaused();
            else await LoadLibraryAsync();
        }
        else
        {
            IsConfigured = false;
            StatusMessage = "PlayStation not connected: open Settings to link your account with an NPSSO token.";
        }
    }

    /// <summary>
    /// Takes the freshly loaded settings object without reconfiguring (0.54.55): for a Save
    /// that changed nothing PlayStation reads. Only the reference moves; see the Xbox twin.
    /// </summary>
    internal void AdoptSettings(AppSettings settings) => _settings = settings;

    public async Task ReconfigureAsync(AppSettings settings)
    {
        _foregroundLoad.CancelCurrent();
        ClearPresenceForReconfigure();
        _settings = settings;
        ShowOnlyTrophyGames = settings.PsnShowOnlyTrophyGames;
        HideInactiveGames = settings.PsnHideInactiveGames;
        foreach (var row in Achievements) row.ShowHiddenName = settings.PsnShowHiddenNames;
        if (_watcher is not null)
        {
            await _watcher.DisposeAsync();
            _watcher = null;
            // Dispose waits for the old loop, but it may have published one final callback after
            // the synchronous reset above. Clear again before a paused/new watcher is installed.
            ClearPresenceForReconfigure();
        }

        var npsso = SettingsStore.TryGetPsnNpsso(settings);
        if (settings.IsPsnConfigured && npsso is not null)
        {
            Configure(npsso);
            if (IsAutoSyncPaused) LoadCachedLibraryWhilePaused();
            else await LoadLibraryAsync();
        }
        else
        {
            _syncActivity.Reset();
            _syncAccountId = null;
            UpdateRefreshText();
            _client?.Dispose();
            _client = null;
            IsConfigured = false;
            ConnectionAlert = "";
            Games.Clear();
            Achievements.Clear();
            OnlineId = "";
            EarnedTrophies = null;
            IsGameRunning = false;
            CurrentlyPlayingText = "";
            StatusMessage = "PlayStation not connected.";
        }
    }

    private void Configure(string npsso)
    {
        if (!string.Equals(_syncAccountId, _settings.PsnAccountId, StringComparison.Ordinal))
        {
            _syncActivity.Reset();
            _syncAccountId = _settings.PsnAccountId;
            SeedSyncAgesFromCache();
            UpdateRefreshText();
        }
        IsAutoSyncPaused = _settings.PsnAutoSyncPaused;
        ConnectionAlert = ""; // a fresh (re)configuration clears the renewal reminder
        _loadRefusals.Succeeded();
        _client?.Dispose(); // the client owns its authenticator's gate
        _client = new PsnClient(App.Http, new PsnAuthenticator(npsso));
        OnlineId = _settings.PsnOnlineId ?? "";
        EarnedTrophies = LoadStoredTrophyCounts();
        TrophyLevel = _settings.PsnTrophyLevel;
        IsConfigured = true;

        // The fast-lane seams (0.48.2 pattern): the target reads a reference-typed
        // snapshot field written only on the UI thread — the watcher's loop thread must
        // never touch the ObservableCollection the matcher walks. The client is captured
        // locally so a reconfigure can never point the lane at a disposed client.
        var fastClient = _client;
        _watcher = new PsnWatcher(_client, _cache!, _settings.PsnAccountId!,
            () => _settings.PsnPollIntervalSeconds,
            fastPollTarget: () => _fastPollTarget is { } t ? (t.NpCommunicationId, t.NpServiceName) : null,
            fetchEarnedStates: (id, svc, ct) => fastClient.GetTrophyEarnedStatesAsync(id, svc, ct));
        _watcher.FastCoverageChanged += covered => RunOnUi(() => OnFastCoverageChanged(covered));
        // Every successful fast poll IS a trophy sync of the active title — the
        // sync-age tooltip must not claim "never" while the lane checks every 15 s.
        _watcher.FastPollSucceeded += () => RunOnUi(MarkAchievementsRefreshed);
        _watcher.CompletionCarrierChosen += (commId, trophyId) => RunOnUi(() => OnCompletionCarrierChosen(commId, trophyId));
        _watcher.TrophyEarned += (commId, def, state) => RunOnUi(() => OnTrophyEarned(commId, def, state));
        _watcher.StateRefreshed += s => RunOnUi(() => OnStateRefreshed(s));
        _watcher.TitlesRefreshed += titles => RunOnUi(() => OnTitlesRefreshed(titles));
        _watcher.PresenceChanged += presence => RunOnUi(() => OnPresenceChanged(presence));
        _watcher.StatusChanged += s => RunOnUi(() => StatusMessage = s);
        _watcher.AuthRequired += text => RunOnUi(() => ConnectionAlert = text);
        // A later authenticated success proves the refusal streak was Sony-side
        // flakiness, not expiry — withdraw the renewal prompt, whichever path
        // raised it (the watcher above or a load's ShowAuthenticationReminder;
        // this pane's ConnectionAlert carries nothing else). 0.52.10.
        _watcher.AuthRecovered += () => RunOnUi(() => ConnectionAlert = "");
        // M8: every success, not only the end of the watcher's own streak; checked off the UI
        // thread first so an ordinary poll with nothing to clear costs no UI hop.
        _watcher.AuthConfirmed += () =>
        {
            if (_loadRefusals.Any || HasConnectionAlert) RunOnUi(OnSignInWorked);
        };
        _watcher.SetPaused(IsAutoSyncPaused);
        _watcher.Start();
    }

    [RelayCommand]
    private Task RefreshLibrary()
    {
        // Owner gesture (26 July 2026 rule): manual Sync folds the "new progress"
        // highlights; automatic trophy syncs never do.
        _progressBaselines.Reset();
        RestampProgressBaselines();
        return LoadLibraryAsync();
    }

    [RelayCommand]
    private Task RefreshGame()
    {
        if (SelectedGame is { } game)
        {
            _progressBaselines.ResetGame(game.NpCommunicationId);
            RestampProgressBaselines();
        }
        return LoadTrophiesAsync(SelectedGame, forceRefresh: true);
    }

    /// <summary>The shared group-header menu's "Sort into DLC groups…" (0.54.42): PlayStation's groups are Sony's own.</summary>
    [RelayCommand]
    private void SortDlcGroups(string? groupHeader) =>
        StatusMessage = "PlayStation trophy groups come from Sony; there is nothing to sort here.";

    /// <summary>
    /// The pane's "Game recap" button (0.54.37): the trophy-set id and name go to the main
    /// view model, which builds and presents the card. Null in the checks.
    /// </summary>
    internal Action<string, string>? GameRecapRequested { get; set; }

    [RelayCommand]
    private void ShowGameRecap()
    {
        if (SelectedGame is { } game) GameRecapRequested?.Invoke(game.NpCommunicationId, game.Name);
    }

    /// <summary>Folds the open rows' highlights after a manual baseline reset.</summary>
    private void RestampProgressBaselines()
    {
        if (SelectedGame is not { } game) return;
        foreach (var row in Achievements)
        {
            if (row.ProgressCurrent is { } current)
                row.ProgressBaseline = _progressBaselines.Observe(
                    game.NpCommunicationId, row.StateKey, current);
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

    // Mirrors the Xbox rule: the count states what the list shows, and names
    // how many rows the owner's filters hide. Counted against the backing
    // list — a live-shaped view mid-rebuild can enumerate 0 rows.
    private string LoadedSummaryLine()
    {
        var visible = Games.Count(IsGameVisible);
        return visible < Games.Count
            ? $"Loaded {visible} PlayStation titles ({Games.Count - visible} hidden by your filters)."
            : $"Loaded {visible} PlayStation titles (games with trophy data on this account).";
    }

    /// <summary>
    /// The shared group-header menu reaches every platform (Phase 3c); on
    /// PlayStation the honest answer is that Sony owns these names.
    /// </summary>
    [RelayCommand]
    private void RenameContentGroup(string? groupHeader) =>
        StatusMessage = "PlayStation trophy group names come from Sony and can't be renamed here.";


    [RelayCommand]
    private void ViewRunningGame()
    {
        var game = FindActivePresenceGame();
        if (game is null)
        {
            StatusMessage = "The active PlayStation game could not be matched to a trophy title in your library.";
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

        // Owner-crashed 1 August 2026 (new NPSSO → Save → Sync): a plain Save of a
        // CHANGED token deliberately nulls PsnAccountId until Test & Save re-identifies
        // the account — and it mutates the SAME settings instance this VM holds, so for
        // the moments until the reconfigure lands this pane has a live client and no
        // account id. This method walked into the cache with the null (`!`), SQLite
        // refused the parameter bind, and the dispatcher treated it as fatal. Capture
        // the id ONCE and use the local throughout — the mutation can also happen
        // mid-await, so re-reading _settings after any await recreates the crash.
        if (_settings.PsnAccountId is not { } accountId)
        {
            _foregroundLoad.CancelCurrent();
            IsBusy = false;
            StatusMessage = "PlayStation token saved but not validated: open Settings and use Test & Save to finish connecting.";
            return;
        }

        // Cached library first so the tab is instantly browsable offline.
        ReplaceGames(_cache.GetPsnGames(accountId));

        using var operation = _foregroundLoad.Begin();
        IsBusy = true;
        StatusMessage = Games.Count > 0
            ? "Showing cached PlayStation library while signing in and checking for trophy updates…"
            : "Signing in to PlayStation and syncing trophy titles…";
        var perf = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var live = await _client.GetTrophyTitlesAsync(ct: operation.Token);
            if (!operation.IsCurrent) return;
            // Batch persistence runs off the dispatcher (M-09); awaiting the hop preserves
            // the write -> re-read ordering below.
            await Task.Run(() =>
            {
                _cache.UpsertPsnGames(accountId, live);
                // Membership marking is only valid here: the un-sized GetTrophyTitlesAsync
                // paged the whole trophy library — the watcher's first-page activity poll
                // must never reach it (M-11).
                _cache.MarkPsnLibraryMembership(
                    accountId, live.Select(g => g.NpCommunicationId));
            });
            if (!operation.IsCurrent) return;
            await FetchPlaytimesAsync(accountId, live, operation.Token);
            if (!operation.IsCurrent) return;
            ReplaceGames(_cache.GetPsnGames(accountId));
            // ReplaceGames just reseeded _earnedByTitle from the cache rows the live walk was
            // MAX-merged into, so the dictionary IS the reconciled view. Summing the raw live
            // list here re-introduced the un-merged page values: a walk that under-reported one
            // title (or whose earnedTrophies node failed to parse) lowered the persisted account
            // totals that the watcher had just published correctly (verify-psn finding 3).
            PublishAccountTrophyTotals();
            LibrarySynced?.Invoke();   // the recap cards re-render from these rows (0.54.33)
            await RefreshAccountSummaryAsync(operation.Token);
            if (!operation.IsCurrent) return;
            MarkAccountRefreshed();
            OnSignInWorked();
            StatusMessage = LoadedSummaryLine();
            DiagnosticLog.Current.WritePerf("PlayStation", "Library.Sync", perf.Elapsed, $"{Games.Count} titles");
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested)
        {
        }
        catch (PsnApiException ex)
        {
            DiagnosticLog.Current.WriteException("PlayStation", "Library.Sync", ex);
            if (operation.IsCurrent)
            {
                ShowAuthenticationReminder(ex);
                StatusMessage = Games.Count > 0
                    ? $"{ex.Message} Showing cached PlayStation library."
                    : ex.Message;
            }
        }
        finally
        {
            if (operation.IsCurrent) IsBusy = false;
        }
    }

    /// <summary>
    /// Played-titles fetch after a successful library Sync (owner request,
    /// 25 July 2026): three game-list pages cover the account, matched to trophy
    /// rows by name+platform (<see cref="PsnPlaytimeMatcher"/> — CUSA/PPSA ids
    /// never match NPWR ids) and persisted monotonically. Playtime is optional
    /// garnish: any failure logs a warning and the Sync stays successful.
    /// </summary>
    private async Task FetchPlaytimesAsync(string accountId, IReadOnlyList<PsnGame> live, CancellationToken ct)
    {
        if (_client is null || _cache is null) return;
        try
        {
            var played = await _client.GetPlayedTitlesAsync(ct);
            var minutes = PsnPlaytimeMatcher.Match(live, played);
            if (minutes.Count > 0)
                await Task.Run(() => _cache.UpdatePsnPlaytimes(accountId, minutes));
        }
        catch (PsnApiException ex)
        {
            DiagnosticLog.Current.WriteException(
                "PlayStation", "Playtime.Fetch", ex, severity: "Warning");
        }
    }

    private void ReplaceGames(IReadOnlyList<PsnGame> games)
    {
        var unread = Games.ToDictionary(g => g.NpCommunicationId, g => g.UnreadUnlockCount,
            StringComparer.OrdinalIgnoreCase);
        var inactive = _cache is not null && _settings.PsnAccountId is { } accountId
            ? _cache.GetInactivePsnIds(accountId)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unobtainable = _cache is not null && _settings.PsnAccountId is { } flagsAccount
            ? _cache.GetPsnUnobtainableLockedCounts(flagsAccount)
            : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        _earnedByTitle.Clear();
        Games.Clear();
        foreach (var game in games)
        {
            _earnedByTitle[game.NpCommunicationId] = game.Earned;
            var item = new PsnGameItemViewModel(game);
            if (unread.TryGetValue(game.NpCommunicationId, out var count)) item.UnreadUnlockCount = count;
            item.IsInactive = inactive.Contains(game.NpCommunicationId);
            item.UnobtainableLockedCount =
                unobtainable.TryGetValue(game.NpCommunicationId, out var u) ? u : 0;
            Games.Add(item);
        }
        // A manual Sync or the startup load can be what first lists a running title.
        ReconcileStubSession();
    }

    private void LoadCachedLibraryWhilePaused()
    {
        if (_settings.PsnAccountId is not { } accountId) return;
        ReplaceGames(_cache!.GetPsnGames(accountId));
        StatusMessage = Games.Count > 0
            ? "PlayStation auto-sync paused: showing the cached library. Manual Sync and Refresh still work."
            : "PlayStation auto-sync paused: no cached library yet. Use Sync to load it manually.";
    }

    private async Task LoadTrophiesAsync(PsnGameItemViewModel? game, bool forceRefresh = false)
    {
        Achievements.Clear();
        UnlockedCount = 0;
        TotalCount = 0;
        CompletionPercent = 0;
        if (game is null || _client is null || _cache is null)
        {
            var wasBusy = IsBusy;
            _foregroundLoad.CancelCurrent();
            IsBusy = false;
            // Owner-reported (31 July 2026): deselecting a game left its status line
            // standing until the next repaint. Same rule as the Xbox pane; the
            // wasBusy and Games.Count gates have the same reasons there.
            if (game is null && !wasBusy && Games.Count > 0)
                StatusMessage = LoadedSummaryLine();
            return;
        }

        // Same rule as LoadLibraryAsync: an unvalidated-token window must produce a
        // message, never a null account id inside a cache query. Captured once; the
        // whole method chain below uses the local.
        if (_settings.PsnAccountId is not { } accountId)
        {
            _foregroundLoad.CancelCurrent();
            IsBusy = false;
            StatusMessage = "PlayStation token saved but not validated: open Settings and use Test & Save to finish connecting.";
            return;
        }

        using var operation = _foregroundLoad.Begin();
        IsBusy = true;
        var perf = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            // Cache-first: a previously viewed game costs zero API calls.
            PsnSnapshot? snapshot = null;
            var fromCache = false;
            PsnApiException? liveFailure = null;
            if (!forceRefresh)
            {
                snapshot = _cache.TryLoadPsnSnapshot(accountId, game.NpCommunicationId);
                if (snapshot is not null && snapshot.Defs.Count < game.DefinedTotal)
                {
                    snapshot = null; // incomplete — re-fetch
                }
                else if (snapshot is not null &&
                         PsnTrophyGrouping.NeedsGroupHeal(snapshot.Defs) &&
                         _groupHealAttempted.Add(game.NpCommunicationId))
                {
                    // Pre-v10 cache: one self-healing live re-fetch per title per
                    // process writes the group ids (owner report, 30 July 2026 —
                    // a flat legacy title read as "not working"). The throttle
                    // keeps a title Sony ships groupless from re-fetching on
                    // every open.
                    snapshot = null;
                }
                fromCache = snapshot is not null;
            }

            if (snapshot is null)
            {
                StatusMessage = $"Loading trophies for {game.Name} from PlayStation Network…";
                try
                {
                    snapshot = await _client.GetTrophiesAsync(
                        game.NpCommunicationId, game.NpServiceName, operation.Token);
                    OnSignInWorked();
                    if (!operation.IsCurrent) return;
                    if (snapshot.Defs.Count > 0)
                    {
                        // Multi-row snapshot write off the dispatcher (M-09).
                        var toSave = snapshot;
                        await Task.Run(() => _cache.SavePsnSnapshot(accountId, toSave));
                        if (!operation.IsCurrent) return;
                    }
                    MarkAchievementsRefreshed();
                }
                catch (PsnApiException ex)
                {
                    DiagnosticLog.Current.WriteException(
                        "PlayStation", "Trophies.Load.CacheFallback", ex,
                        severity: "Warning");
                    ShowAuthenticationReminder(ex);
                    snapshot = _cache.TryLoadPsnSnapshot(accountId, game.NpCommunicationId);
                    if (snapshot is null) throw;
                    liveFailure = ex;
                    fromCache = true;
                }
            }

            if (SelectedGame?.NpCommunicationId != game.NpCommunicationId) return; // user moved on

            // DLC separation Phase 1: group only when every def carries a group id
            // and there are at least two groups — anything else renders flat, as
            // always. Group NAMES are fetched at most once per title per process
            // (0.48.33's throttle shape), only when the defs name a group the
            // cache has no metadata for, and never straight after a live failure.
            var grouped = PsnTrophyGrouping.ShouldGroup(snapshot.Defs);
            IReadOnlyDictionary<string, PsnTrophyGroup> groups =
                new Dictionary<string, PsnTrophyGroup>();
            if (grouped)
            {
                groups = await Task.Run(() =>
                    _cache.GetPsnTrophyGroups(accountId, game.NpCommunicationId));
                if (!operation.IsCurrent) return;
                if (liveFailure is null &&
                    PsnTrophyGrouping.NeedsGroupFetch(snapshot.Defs, groups.Keys) &&
                    _groupNamesFetchAttempted.Add(game.NpCommunicationId))
                {
                    try
                    {
                        var live = await _client.GetTrophyGroupsAsync(
                            game.NpCommunicationId, game.NpServiceName, operation.Token);
                        if (!operation.IsCurrent) return;
                        await Task.Run(() => _cache.UpsertPsnTrophyGroups(
                            accountId, game.NpCommunicationId, live));
                        if (!operation.IsCurrent) return;
                        groups = await Task.Run(() => _cache.GetPsnTrophyGroups(
                            accountId, game.NpCommunicationId));
                        if (!operation.IsCurrent) return;
                    }
                    catch (PsnApiException ex)
                    {
                        // Fail-soft: generic "DLC n" labels this session; the next
                        // app launch re-arms the single attempt.
                        DiagnosticLog.Current.WriteException(
                            "PlayStation", "TrophyGroups.Fetch", ex, severity: "Warning");
                    }
                }
            }
            ApplyContentGrouping(grouped);

            PaintTimer.LogWhenLaidOut("PlayStation", snapshot.Defs.Count);   // 0.54.53: add-to-laid-out, in the log
            foreach (var item in BuildItems(accountId, snapshot, game.Name, grouped, groups))
                Achievements.Add(item);
            RecalculateCounts();
            game.SetCounts(UnlockedCount, Math.Max(TotalCount, game.DefinedTotal));

            var cacheNote = "";
            if (fromCache)
            {
                var syncedAt = _cache.GetPsnLastSynced(accountId, game.NpCommunicationId);
                cacheNote = syncedAt is { } at
                    ? $" (cached {TimeText.Ago(at)} - Refresh to re-check)"
                    : " (cached - Refresh to re-check)";
            }

            // CR-12: the owner's only trace that this response could not be read in full. Paired
            // with the withheld freshness stamp, which makes the cached age keep climbing.
            var partialNote = SnapshotStatusText.PartialNote(snapshot.IsComplete);
            StatusMessage = liveFailure?.Unauthorized == true
                ? $"{liveFailure.Message} Showing cached trophies for {game.Name}."
                : snapshot.Defs.Count == 0
                    ? $"{game.Name} has no trophies."
                    // The standard line drops the name/counts prefix (owner request,
                    // 8 Aug 2026 — they are on screen three times); only the state note
                    // remains, and a fresh live load may honestly show nothing.
                    : $"{cacheNote}{partialNote}".TrimStart();
            DiagnosticLog.Current.WritePerf("PlayStation", "Trophies.Load", perf.Elapsed,
                $"{Achievements.Count} rows, cached={fromCache}");
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested)
        {
        }
        catch (PsnApiException ex)
        {
            DiagnosticLog.Current.WriteException("PlayStation", "Trophies.Load", ex);
            if (operation.IsCurrent)
            {
                ShowAuthenticationReminder(ex);
                StatusMessage = ex.Message;
            }
        }
        finally
        {
            if (operation.IsCurrent) IsBusy = false;
        }
    }

    // Code review M8 (approved default): this pane's loads follow the watcher's two-refusal
    // rule, and any sign-in seen to work (a load here, or any watcher poll) clears the banner.
    private readonly SignInRefusalStreak _loadRefusals = new(PsnWatcher.AuthFailureThreshold);

    private void ShowAuthenticationReminder(PsnApiException ex)
    {
        if (ex.Unauthorized && _loadRefusals.Refused())
            ConnectionAlert = PsnApiException.AuthRequiredMessage(ex.Message);
    }

    /// <summary>The saved NPSSO just worked: any refusal streak is over, and so is the banner
    /// (this pane's ConnectionAlert carries nothing but the renewal guidance).</summary>
    private void OnSignInWorked()
    {
        _loadRefusals.Succeeded();
        ConnectionAlert = "";
    }

    /// <summary>
    /// Toggles the trophy list between flat and content-grouped presentation.
    /// The group description is added once and removed whole — never stacked.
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

    private IEnumerable<AchievementItemViewModel> BuildItems(
        string accountId, PsnSnapshot snapshot, string gameName,
        bool grouped, IReadOnlyDictionary<string, PsnTrophyGroup> groups)
    {
        var pins = _cache?.GetPsnPins(accountId, snapshot.NpCommunicationId) ?? new HashSet<int>();
        var flags = _cache?.GetPsnFlags(accountId, snapshot.NpCommunicationId);
        foreach (var def in snapshot.Defs)
        {
            snapshot.PlayerState.TryGetValue(def.TrophyId, out var state);
            var earned = state?.Earned ?? false;

            // Auto-unpin, retroactive half (owner design 13 Aug 2026): an already-earned
            // pinned trophy is unpinned durably at load, not hidden by the filter.
            var isPinned = pins.Contains(def.TrophyId);
            if (isPinned && earned)
            {
                _cache?.SetPsnPinned(accountId, snapshot.NpCommunicationId, def.TrophyId, false);
                isPinned = false;
            }

            var item = new AchievementItemViewModel(
                def.TrophyId.ToString(), def.Name, def.Detail, def.Hidden,
                def.IconUrl, def.IconUrl, state?.RarityPercent,
                earned, state?.EarnedAt,
                state?.ProgressCurrent, def.ProgressTarget,
                gamerscore: null, isPinnable: true)   // PlayStation trophies have no Gamerscore
            {
                GameName = gameName,
                StateKey = $"psn:{def.TrophyId}",
                TrophyTier = def.Type,
                IsPinned = isPinned,
                ShowHiddenName = _settings.PsnShowHiddenNames,
                ContentGroupName = grouped ? PsnTrophyGrouping.Label(def.GroupId, groups) : "",
                ContentGroupRank = grouped ? PsnTrophyGrouping.Rank(def.GroupId) : 0,
                ProgressBaseline = state?.ProgressCurrent is { } progressNow
                    ? _progressBaselines.Observe(
                        snapshot.NpCommunicationId, $"psn:{def.TrophyId}", progressNow)
                    : null,
            };
            if (flags is not null && flags.TryGetValue(def.TrophyId, out var rowFlags))
                item.ApplyFlags(rowFlags);
            yield return item;
        }
    }

    public void TogglePin(AchievementItemViewModel item)
    {
        if (!item.IsPinnable || SelectedGame is null || _cache is null ||
            _settings.PsnAccountId is null ||
            !int.TryParse(item.ApiName, out var trophyId))
            return;

        item.IsPinned = !item.IsPinned;
        _cache.SetPsnPinned(_settings.PsnAccountId, SelectedGame.NpCommunicationId, trophyId, item.IsPinned);
    }

    public void ToggleFlag(AchievementItemViewModel item, string flag)
    {
        if (SelectedGame is null || _cache is null || _settings.PsnAccountId is null ||
            !int.TryParse(item.ApiName, out var trophyId))
            return;

        var next = !item.HasFlag(flag);
        item.SetFlagState(flag, next);
        _cache.SetPsnFlag(_settings.PsnAccountId, SelectedGame.NpCommunicationId, trophyId, flag, next);
        if (flag == AchievementFlags.Unobtainable && !item.Unlocked)
        {
            SelectedGame.UnobtainableLockedCount =
                Math.Max(0, SelectedGame.UnobtainableLockedCount + (next ? 1 : -1));
        }
    }

    public void AddUnreadUnlock(string npCommunicationId) =>
        Games.FirstOrDefault(g => g.NpCommunicationId.Equals(npCommunicationId, StringComparison.OrdinalIgnoreCase))
            ?.AddUnreadUnlock();

    private void RecalculateCounts()
    {
        TotalCount = Achievements.Count;
        UnlockedCount = Achievements.Count(a => a.Unlocked);
        CompletionPercent = TotalCount > 0 ? UnlockedCount * 100.0 / TotalCount : 0;
        GroupCountsVersion++;
    }

    /// <summary>Bumped when earned state changes so group headers reconvert (0.50.1).</summary>
    [ObservableProperty]
    private int groupCountsVersion;

    /// <summary>
    /// Trophy-group header summary, computed over the FULL row set — never the
    /// filtered view, which would misreport under Locked/Earned/Pinned.
    /// </summary>
    public (string Text, bool Complete) GroupSummary(string groupName) =>
        ContentGroupSummary.Compose(Achievements
            .Where(a => a.ContentGroupName == groupName)
            .Select(a => (a.Unlocked, a.Gamerscore)));

    internal void OnPresenceChanged(PsnPresence presence)
    {
        MarkAccountRefreshed();
        IsGameRunning = presence.IsOnline && !string.IsNullOrWhiteSpace(presence.GameName);
        if (IsGameRunning)
        {
            _activePresenceTitleId = presence.TitleId;
            _activePresenceGameName = presence.GameName;
            _activePresencePlatform = presence.Platform;
            // The playing game moves to the top of the list in-session (owner rework
            // of 0.43.1, 25 July 2026): trophy-activity alone cannot re-sort a game
            // that is merely being played, because Sony's lastUpdated advances only
            // on trophy earns. Monotonic and session-only — Sony's activity value
            // stays authoritative in the cache, and presence re-bumps within a poll
            // after a restart while the game is still running.
            var row = FindActivePresenceGame();
            row?.AdvanceActivity(PresenceNow().ToUnixTimeSeconds());
            var platform = !string.IsNullOrWhiteSpace(presence.Platform)
                ? $" on {presence.Platform}"
                : "";
            CurrentlyPlayingText = $"Now playing: {presence.GameName}{platform}";
            StatusMessage = PsnPollStatus.Line(presence.GameName!,
                _settings.PsnPollIntervalSeconds, _fastCovered,
                PsnWatcherOptions.Default.FastPollInterval,
                runningIsSelected: SelectedGame is { } sel && row is not null
                    && sel.NpCommunicationId.Equals(
                        row.NpCommunicationId, StringComparison.OrdinalIgnoreCase));
            // Click-to-view toast on the first detection of a play session (owner
            // request, 25 July 2026).
            if (_nowPlayingGate.ShouldToast(presence.TitleId ?? presence.GameName))
                NowPlayingToastPresenter(presence.GameName ?? "",
                    !string.IsNullOrWhiteSpace(presence.Platform)
                        ? $"PlayStation on {presence.Platform}" : "PlayStation",
                    presence.IconUrl ?? row?.IconUrl, () => NowPlayingViewRequested?.Invoke());
        }
        else
        {
            _nowPlayingGate.ShouldToast(null); // nothing playing: re-arm for the next session
            _activePresenceTitleId = null;
            _activePresenceGameName = null;
            _activePresencePlatform = null;
            CurrentlyPlayingText = "";
            // The identical omission Xbox had (owner-reported 3 August 2026): everything was
            // cleared except the tracking line, which went on naming a game that had stopped.
            // Same guard — only a line this app composed may be replaced.
            if (PsnPollStatus.IsTrackingLine(StatusMessage)) StatusMessage = LoadedSummaryLine();
        }

        // The session recorder (0.50.8): the key is the MATCHED trophy row's id
        // where possible — presence ids (CUSA/PPSA) never match NPWR, so the
        // name+platform matcher supplies the identity the library actually uses.
        var matched = IsGameRunning ? FindActivePresenceGame() : null;
        ReportActiveGame(matched);

        // The fast lane's target (owner-approved 1 August 2026): the same matched row,
        // snapshotted into a reference-typed field the watcher thread can read safely.
        // Null when idle or ambiguous — the lane suspends itself (doc rule 7).
        _fastPollTarget = matched is not null
            ? new FastPollTarget(matched.NpCommunicationId, matched.NpServiceName)
            : null;
    }

    /// <summary>
    /// Reports the active game to the session recorder under the key the library uses, and
    /// re-keys a session that started under the presence id first (0.54.8).
    /// </summary>
    /// <remarks>
    /// A title Sony has not listed yet has no trophy row, so its session starts under the
    /// presence id (CUSA/PPSA). When the activity poll lists it — usually within a minute —
    /// the matcher answers with its NPWR row, and reporting that key cold read to the recorder
    /// as a DIFFERENT game: the stub ended with a false "stopped tracking", a new session
    /// started late, and the trophies earned in between were folded into its baseline (the
    /// PlayStation shape of the Xbox defect 0.54.7 closed, owner-reported 22 August 2026).
    /// The re-key keeps the start and the clock and fills the baseline from the row; the
    /// same-game report that follows is then an ordinary heartbeat.
    /// </remarks>
    private void ReportActiveGame(PsnGameItemViewModel? matched)
    {
        var key = matched?.NpCommunicationId ?? (IsGameRunning ? _activePresenceTitleId : null);
        var name = matched?.Name ?? _activePresenceGameName;
        if (matched is not null && key is not null && _sessionKeyReported is { } prior
            && !prior.Equals(key, StringComparison.Ordinal)
            && prior.Equals(_activePresenceTitleId, StringComparison.OrdinalIgnoreCase))
        {
            ActiveGameRekeyed?.Invoke(prior, key, name);
        }
        ActiveGameObserved?.Invoke(key, name);
        _sessionKeyReported = key;
    }

    /// <summary>
    /// After the library changed: a session still keyed by its presence id re-keys the moment
    /// a row matches, rather than at the next presence tick (0.54.8). A no-op in every other
    /// state, so every list rebuild calls it for free.
    /// </summary>
    private void ReconcileStubSession()
    {
        if (!IsGameRunning || _sessionKeyReported is not { } prior
            || !prior.Equals(_activePresenceTitleId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        if (FindActivePresenceGame() is { } matched) ReportActiveGame(matched);
    }

    /// <summary>Presence-matched active title for the watcher's fast lane; reference
    /// type so the cross-thread read is atomic.</summary>
    private sealed record FastPollTarget(string NpCommunicationId, string NpServiceName);
    private FastPollTarget? _fastPollTarget;
    private bool _fastCovered;

    /// <summary>
    /// 0.48.28's Xbox rule applied here: the tracking line repaints the moment fast
    /// coverage changes instead of waiting for the next presence tick.
    /// </summary>
    private void OnFastCoverageChanged(bool covered)
    {
        _fastCovered = covered;
        if (IsGameRunning && _activePresenceGameName is { } name)
        {
            StatusMessage = PsnPollStatus.Line(name,
                _settings.PsnPollIntervalSeconds, covered,
                PsnWatcherOptions.Default.FastPollInterval,
                runningIsSelected: SelectedGame is { } sel
                    && FindActivePresenceGame() is { } running
                    && sel.NpCommunicationId.Equals(
                        running.NpCommunicationId, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>MainViewModel's session-recorder hook (0.50.8): (gameKey, name), nulls when idle.</summary>
    internal Action<string?, string?>? ActiveGameObserved { get; set; }

    /// <summary>
    /// A library sync just replaced the trophy rows, play times included (0.54.33, User
    /// Request 5). Raised at the end of every successful <see cref="LoadLibraryAsync"/>: the
    /// startup sync and the Sync button, never the presence or activity polls. MainViewModel
    /// heals the recap cards on it; the heal makes no request.
    /// </summary>
    internal Action? LibrarySynced { get; set; }

    /// <summary>
    /// MainViewModel's re-key hook (0.54.8): (fromKey, toKey, name). Raised BEFORE the
    /// <see cref="ActiveGameObserved"/> report that carries the new key, for a session that
    /// started under the presence id because its trophy row did not exist yet.
    /// </summary>
    internal Action<string, string, string?>? ActiveGameRekeyed { get; set; }

    /// <summary>
    /// MainViewModel's recorder-suspension hook (`U-TIMERRUNSON`, owner decision
    /// 9 Aug 2026): raised when this platform KNOWS its tracking stopped — the reconfigure
    /// tear-down, which is how the auto-sync pause arrives. Deliberately NOT
    /// <c>ActiveGameObserved(null, null)</c>: that fabricates a quit nobody witnessed.
    /// No auth call site on purpose — since 0.52.10 PlayStation refusals retry and
    /// tracking continues; a silent refusal streak is covered by the header line's
    /// freshness bound instead.
    /// </summary>
    internal Action? TrackingSuspended { get; set; }

    internal void ClearPresenceForReconfigure()
    {
        _activePresenceTitleId = null;
        _activePresenceGameName = null;
        _activePresencePlatform = null;
        _sessionKeyReported = null;
        _nowPlayingGate.Reset();
        IsGameRunning = false;
        CurrentlyPlayingText = "";
        // U-TIMERRUNSON: the watcher is being torn down (every reconfigure, including the
        // one that applies the auto-sync pause) — stop the session clock with it. A game
        // still running is revived by the rebuilt watcher's first presence pass.
        TrackingSuspended?.Invoke();
    }

    private PsnGameItemViewModel? FindActivePresenceGame()
    {
        if (!string.IsNullOrWhiteSpace(_activePresenceTitleId))
        {
            var idMatch = Games.FirstOrDefault(game => game.NpCommunicationId.Equals(
                _activePresenceTitleId, StringComparison.OrdinalIgnoreCase));
            if (idMatch is not null) return idMatch;
        }

        var activeName = NormalizeGameName(_activePresenceGameName);
        if (activeName.Length == 0) return null;

        var exact = Games.Where(game => NormalizeGameName(game.Name) == activeName).ToList();
        if (ChoosePresenceMatch(exact) is { } exactMatch) return exactMatch;

        var partial = Games.Where(game =>
        {
            var candidate = NormalizeGameName(game.Name);
            return candidate.Length > 0 &&
                   (candidate.Contains(activeName, StringComparison.Ordinal) ||
                    activeName.Contains(candidate, StringComparison.Ordinal));
        }).ToList();
        return ChoosePresenceMatch(partial);
    }

    private PsnGameItemViewModel? ChoosePresenceMatch(List<PsnGameItemViewModel> candidates)
    {
        if (candidates.Count == 1) return candidates[0];
        if (candidates.Count == 0) return null;

        if (!string.IsNullOrWhiteSpace(_activePresencePlatform))
        {
            var platformMatches = candidates.Where(game => game.Platform.Contains(
                _activePresencePlatform, StringComparison.OrdinalIgnoreCase)).ToList();
            if (platformMatches.Count == 1) return platformMatches[0];
            if (platformMatches.Count > 1) candidates = platformMatches;
        }

        return SelectedGame is not null && candidates.Contains(SelectedGame)
            ? SelectedGame
            : null;
    }

    private static string NormalizeGameName(string? value) => string.Concat(
        (value ?? "").Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant));

    [SuppressMessage("Design", "CA1031", Justification =
        "A WPF toast must be fail-soft so it cannot break the watcher event chain; failures are logged.")]
    // D3 (PSR-09): per title, the trophy of the latest batch that may carry the completion.
    private readonly Dictionary<string, int> _completionCarriers = new(StringComparer.OrdinalIgnoreCase);

    internal void OnCompletionCarrierChosen(string npCommunicationId, int trophyId) =>
        _completionCarriers[npCommunicationId] = trophyId;

    internal void OnTrophyEarned(string npCommunicationId, PsnTrophyDef def, PsnTrophyState state)
    {
        StatusMessage = $"Trophy earned: {def.Name}!";
        var row = Games.FirstOrDefault(g =>
            g.NpCommunicationId.Equals(npCommunicationId, StringComparison.OrdinalIgnoreCase));
        var gameName = row?.Name ?? npCommunicationId;
        var earnedAt = state.EarnedAt ?? DateTimeOffset.Now;

        InAppAchievementUnlocked?.Invoke(new InAppUnlockInfo(
            "PlayStation", npCommunicationId, gameName, $"{TierEmoji(def.Type)} {def.Name}",
            state.RarityPercent, 0, earnedAt));

        try
        {
            // The watcher refreshed row counts (StateRefreshed) before raising this trophy,
            // so the row's completion state already includes it.
            // A trophy not named as its batch's carrier does not carry the completion (D3); a
            // title with no carrier recorded keeps the old rule.
            var carries = !_completionCarriers.TryGetValue(npCommunicationId, out var carrier)
                          || carrier == def.TrophyId;
            var celebration = UnlockCelebrations.Label(
                UnlockCelebrations.Decide(row?.IsCompleted == true && carries, def.Type, state.RarityPercent),
                state.RarityPercent);
            var tier = def.Type.Length > 0
                ? $"{TierEmoji(def.Type)} {char.ToUpperInvariant(def.Type[0])}{def.Type[1..]} trophy"
                : "";
            var description = tier.Length > 0 ? $"{def.Detail}  ({tier})" : def.Detail;
            Views.NotificationWindow.ShowUnlock(new UnlockedAchievement(
                0, new AchievementDef(def.TrophyId.ToString(), def.Name, description, def.Hidden, def.IconUrl, def.IconUrl),
                earnedAt), celebration: celebration);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current.WriteException(
                "Application", "Notification.PlayStation", ex,
                severity: "Warning");
            // Toast failure must never break the watcher chain.
        }
    }

    internal static string TierEmoji(string type) => type.ToLowerInvariant() switch
    {
        "platinum" => "💎",
        "gold" => "🥇",
        "silver" => "🥈",
        _ => "🥉",
    };

    internal void OnTitlesRefreshed(IReadOnlyList<PsnGame> titles)
    {
        MarkAccountRefreshed();
        List<PsnGame>? refreshed = null;
        foreach (var title in titles)
        {
            // verify-psn finding 1 (30 July 2026, 0.48.31): this page is the same eventually-
            // consistent source CR-20 (0.48.24) declares untrustworthy for the ROW — but this
            // dictionary feeds the ACCOUNT roll-up persisted to settings.json, and the raw
            // assignment let one stale page lower the owner's stored trophy totals with nothing
            // to repair them. Per-tier MAX is RaiseCounts' rule applied to the roll-up's input.
            _earnedByTitle[title.NpCommunicationId] =
                _earnedByTitle.TryGetValue(title.NpCommunicationId, out var known)
                    ? PsnTrophyCounts.Max(known, title.Earned)
                    : title.Earned;
            var row = Games.FirstOrDefault(g =>
                g.NpCommunicationId.Equals(title.NpCommunicationId, StringComparison.OrdinalIgnoreCase));
            if (row is not null)
            {
                // Persist only titles whose activity genuinely advanced. This is now an
                // optimisation, NOT the protection: CR-16 moved the real rule into
                // CacheDb.UpsertPsnGames, whose activity columns merge monotonically. This gate
                // could never enforce anything on its own, because PsnWatcher.RunAsync writes the
                // same full list — stale entries included — a few statements after raising
                // TitlesRefreshed. Do not restore the belief that filtering here protects the cache.
                var advanced = (title.LastUpdated?.ToUnixTimeSeconds() ?? 0) > row.LastPlayedUnix;
                // CR-20 (audit finding #7): these two lines used to trust the page completely
                // while the line below judged it stale. Raising rather than assigning keeps them
                // consistent with AdvanceActivity — and is used INSTEAD of moving them inside
                // `advanced`, because presence advances LastPlayedUnix from a session clock, so
                // `advanced` reads false for the very title currently earning trophies and gating
                // on it would stop live updates exactly when they matter most.
                row.RaiseCounts(title.Earned.Total, title.Defined.Total);
                if (title.Earned.Platinum > 0) row.HasPlatinum = true;
                row.AdvanceActivity(title.LastUpdated?.ToUnixTimeSeconds() ?? 0);
                if (advanced) (refreshed ??= []).Add(title);
            }
            else
            {
                Games.Add(new PsnGameItemViewModel(title));
                (refreshed ??= []).Add(title);
            }
        }
        if (refreshed is not null && _cache is not null && _settings.PsnAccountId is { } accountId)
            _cache.UpsertPsnGames(accountId, refreshed);
        PublishAccountTrophyTotals();

        // A game already running at app start reaches the matcher only once the library
        // rows exist (the 0.48.6 startup-race family) — re-snapshot the fast-lane target
        // whenever the list changes so the lane engages within one poll of matchability.
        if (IsGameRunning)
        {
            ReconcileStubSession();
            var matched = FindActivePresenceGame();
            _fastPollTarget = matched is not null
                ? new FastPollTarget(matched.NpCommunicationId, matched.NpServiceName)
                : null;
        }
    }

    /// <summary>
    /// The only way the account trophy totals are published (verify-psn finding 3, 0.48.31):
    /// summing the cache-reconciled per-title view keeps Sync and the watcher on ONE source.
    /// LoadLibraryAsync previously summed the raw live list while this dictionary held the
    /// cache's high-water values, so the two writers could disagree and take turns rewriting
    /// settings.json.
    /// </summary>
    private void PublishAccountTrophyTotals() =>
        UpdateTrophyCounts(SumTrophyCounts(_earnedByTitle.Values));

    private PsnTrophyCounts? LoadStoredTrophyCounts()
    {
        if (_settings.PsnBronzeTrophies is not { } bronze ||
            _settings.PsnSilverTrophies is not { } silver ||
            _settings.PsnGoldTrophies is not { } gold ||
            _settings.PsnPlatinumTrophies is not { } platinum)
            return null;
        return new PsnTrophyCounts(bronze, silver, gold, platinum);
    }

    private static PsnTrophyCounts SumTrophyCounts(IEnumerable<PsnTrophyCounts> counts) =>
        counts.Aggregate(PsnTrophyCounts.Zero, (total, next) => new PsnTrophyCounts(
            total.Bronze + next.Bronze,
            total.Silver + next.Silver,
            total.Gold + next.Gold,
            total.Platinum + next.Platinum));

    /// <summary>
    /// Refreshes the account trophy level/% from the trophy summary once per library
    /// load — the Xbox account-summary precedent: one cheap authenticated call on the
    /// user-driven Sync path, fail-soft so a rate limit cannot break the sync. The
    /// tier-count pipeline is deliberately untouched (library sums own those).
    /// </summary>
    private async Task RefreshAccountSummaryAsync(CancellationToken ct = default)
    {
        if (_client is null) return;
        try
        {
            var account = await _client.GetAccountAsync(ct);
            if (account.TrophyLevel is { } level)
            {
                TrophyLevel = level;
                _settings.PsnTrophyLevel = level;
                _settings.PsnTrophyLevelProgress = account.TrophyLevelProgress;
                SettingsStore.Save(_settings);
            }
        }
        catch (PsnApiException ex)
        {
            // Keep the successful title sync if this optional call is rate-limited.
            DiagnosticLog.Current.WriteException(
                "PlayStation", "AccountSummary.Refresh", ex, severity: "Warning");
        }
    }

    partial void OnTrophyLevelChanged(int? value) =>
        OnPropertyChanged(nameof(AccountSummaryText));

    private void UpdateTrophyCounts(PsnTrophyCounts counts)
    {
        if (EarnedTrophies == counts) return;
        EarnedTrophies = counts;
        _settings.PsnTrophyTotal = counts.Total;
        _settings.PsnBronzeTrophies = counts.Bronze;
        _settings.PsnSilverTrophies = counts.Silver;
        _settings.PsnGoldTrophies = counts.Gold;
        _settings.PsnPlatinumTrophies = counts.Platinum;
        SettingsStore.Save(_settings);
    }

    partial void OnEarnedTrophiesChanged(PsnTrophyCounts? value) =>
        OnPropertyChanged(nameof(AccountSummaryText));

    // Internal for checks (the XboxViewModel.OnStateRefreshed precedent).
    internal void OnStateRefreshed(PsnSnapshot snapshot)
    {
        MarkAchievementsRefreshed();
        var earned = snapshot.PlayerState.Values.Count(s => s.Earned);
        // Audit chunk 2 (2 August 2026) — the only known FALSE-FIRE route in the repo, and
        // the hard constraints forbid those outright. This assigned the row's counts RAW,
        // while PsnWatcher raises StateRefreshed BEFORE TrophyEarned on the same snapshot
        // and OnTrophyEarned reads `row.IsCompleted` to decide the celebration. So a
        // snapshot that dropped trophy rows lowered the DENOMINATOR, the row read complete,
        // and the trophy arriving a moment later celebrated a completion that had not
        // happened. RaiseCounts is the monotonic writer OnTitlesRefreshed already uses
        // (CR-20, 0.48.24): the defined total keeps its high-water mark, so a short snapshot
        // can no longer manufacture completion. Under-fire, never false-fire.
        Games.FirstOrDefault(g => g.NpCommunicationId.Equals(snapshot.NpCommunicationId, StringComparison.OrdinalIgnoreCase))
            ?.RaiseCounts(earned, snapshot.Defs.Count);

        if (SelectedGame?.NpCommunicationId != snapshot.NpCommunicationId || Achievements.Count == 0) return;

        var changed = false;
        foreach (var item in Achievements)
        {
            if (!int.TryParse(item.ApiName, out var trophyId) ||
                !snapshot.PlayerState.TryGetValue(trophyId, out var fresh)) continue;

            if (item.ProgressCurrent != fresh.ProgressCurrent)
            {
                item.ProgressCurrent = fresh.ProgressCurrent;
                changed = true;
            }
            // Only ever upgrade to earned from a live poll.
            if (fresh.Earned && !item.Unlocked)
            {
                item.Unlocked = true;
                item.UnlockTime = fresh.EarnedAt ?? item.UnlockTime;
                if (item.IsPinned)
                {
                    // Auto-unpin, immediate half (owner design 13 Aug 2026).
                    item.IsPinned = false;
                    if (_settings.PsnAccountId is { } pinAccount)
                        _cache?.SetPsnPinned(pinAccount, snapshot.NpCommunicationId, trophyId, false);
                }
                changed = true;
            }
        }
        if (changed)
        {
            RecalculateCounts();
            // Same rule as above: the open list may honestly render a short snapshot's fewer
            // rows, but the library row must not move backwards because of it.
            SelectedGame?.RaiseCounts(UnlockedCount, TotalCount);
            AchievementsView.Refresh();
        }
    }

    /// <summary>Shared by the view predicate and the loaded-count message (0.45.21).</summary>
    private bool IsGameVisible(PsnGameItemViewModel game)
    {
        if (ShowOnlyTrophyGames && game.HasNoAchievements) return false;
        if (HideInactiveGames && game.IsInactive) return false;
        return string.IsNullOrWhiteSpace(SearchText) ||
               game.Name.Contains(SearchText, StringComparison.OrdinalIgnoreCase);
    }

    partial void OnSearchTextChanged(string value) => GamesView.Refresh();

    partial void OnShowOnlyTrophyGamesChanged(bool value) => GamesView.Refresh();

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
        nameof(PsnGameItemViewModel.HasNoAchievements),
        nameof(PsnGameItemViewModel.LastPlayedUnix));

    // Re-sorts for the mode; the deferred swap ends in the one refresh that also
    // re-runs the predicate (0.54.22, proven by the runner).
    partial void OnFilterModeChanged(string value) => AchievementListSort.Apply(AchievementsView, value);

    partial void OnAchievementSearchTextChanged(string value) => AchievementsView.Refresh();

    partial void OnSelectedGameChanged(PsnGameItemViewModel? value)
    {
        // Back to All on every game switch (owner decision, 31 August 2026) —
        // unlike the state radios, which persist while browsing.
        TagFilter.Reset();
        AchievementSearchText = "";
        // Hours follow the selection immediately; the session line is nulled rather than
        // recomputed so the previous game's timer never flashes under the new name — the
        // main view model's next 1 s tick restores it when this IS the tracked game.
        SelectedGameHoursLine = HeaderPlaytime.TotalLine(value?.PlaytimeMinutes);
        SelectedGameSessionLine = null;
        Changes.Load(_cache, "PlayStation", _settings.PsnAccountId, value?.NpCommunicationId);
        _ = LoadTrophiesAsync(value);
    }

    /// <summary>Recomposes the header play-time lines; called by the main view model's
    /// clock with this platform's held session, if any.</summary>
    public void UpdateHeaderPlayLines(SessionRecorder.Active? session, DateTimeOffset now)
    {
        SelectedGameHoursLine = HeaderPlaytime.TotalLine(SelectedGame?.PlaytimeMinutes);
        // The freshness bound (`U-TIMERRUNSON`): live sessions re-stamp the heartbeat at
        // least every PresenceInterval, and a failing watcher retries within MaxBackoff —
        // silence beyond their sum means the feed died without saying so (a refusal
        // streak that never recovers, a wedged loop), and the line hides rather than
        // counting blind. Cadence-derived from this platform's own options.
        SelectedGameSessionLine = HeaderPlaytime.SessionLineFor(
            session, SelectedGame?.NpCommunicationId, now,
            maxSilence: PsnWatcherOptions.Default.MaxBackoff
                + PsnWatcherOptions.Default.PresenceInterval);
    }

    private static void RunOnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) action();
        else dispatcher.Invoke(action);
    }
}
