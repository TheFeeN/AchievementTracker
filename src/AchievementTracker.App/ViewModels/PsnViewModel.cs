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
        _fullSyncCts?.Cancel(); // the one-time walk must not outlive its client
        _probeCts?.Cancel(); // nor may the propagation probe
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
            return stateMatches && AchievementTextFilter.Matches(
                AchievementSearchText, item.DisplayNameText, item.DescriptionText);
        };
        // Group rank leads so content groups order base-first with rows sorting
        // by the existing buckets INSIDE their group; on an ungrouped title every
        // rank is 0 and ordering is byte-identical to the pre-grouping list.
        AchievementsView.SortDescriptions.Add(new SortDescription(nameof(AchievementItemViewModel.ContentGroupRank), ListSortDirection.Ascending));
        AchievementsView.SortDescriptions.Add(new SortDescription(nameof(AchievementItemViewModel.SortBucket), ListSortDirection.Ascending));
        AchievementsView.SortDescriptions.Add(new SortDescription(nameof(AchievementItemViewModel.SortRank), ListSortDirection.Descending));
        if (AchievementsView is ICollectionViewLiveShaping liveAch)
        {
            liveAch.LiveSortingProperties.Add(nameof(AchievementItemViewModel.SortBucket));
            liveAch.LiveSortingProperties.Add(nameof(AchievementItemViewModel.SortRank));
            liveAch.IsLiveSorting = true;
            liveAch.LiveFilteringProperties.Add(nameof(AchievementItemViewModel.DisplayNameText));
            liveAch.LiveFilteringProperties.Add(nameof(AchievementItemViewModel.DescriptionText));
            // Unpinning under the Pinned filter removes the row live (0.49.22).
            liveAch.LiveFilteringProperties.Add(nameof(AchievementItemViewModel.IsPinned));
            liveAch.IsLiveFiltering = true;
        }
    }

    public ObservableCollection<PsnGameItemViewModel> Games { get; } = [];
    public ObservableCollection<AchievementItemViewModel> Achievements { get; } = [];
    public ICollectionView GamesView { get; }
    public ICollectionView AchievementsView { get; }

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
            StatusMessage = "PlayStation not connected — open Settings to link your account with an NPSSO token.";
        }
    }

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
            _fullSyncCts?.Cancel();
            _probeCts?.Cancel();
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
            UpdateRefreshText();
            _syncAccountId = _settings.PsnAccountId;
        }
        IsAutoSyncPaused = _settings.PsnAutoSyncPaused;
        ConnectionAlert = ""; // a fresh (re)configuration clears the renewal reminder
        _fullSyncCts?.Cancel(); // the one-time walk must not outlive its client
        _probeCts?.Cancel(); // nor may the propagation probe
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
        _watcher.TrophyEarned += (commId, def, state) => RunOnUi(() => OnTrophyEarned(commId, def, state));
        _watcher.StateRefreshed += s => RunOnUi(() => OnStateRefreshed(s));
        _watcher.TitlesRefreshed += titles => RunOnUi(() => OnTitlesRefreshed(titles));
        _watcher.PresenceChanged += presence => RunOnUi(() => OnPresenceChanged(presence));
        _watcher.StatusChanged += s => RunOnUi(() => StatusMessage = s);
        _watcher.AuthRequired += text => RunOnUi(() => ConnectionAlert = text);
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

    /// <summary>Raised when the one-time full trophy sync finishes without being
    /// cancelled; MainViewModel runs the offline cross-platform import sweep.</summary>
    public event Action? FullTrophySyncCompleted;

    private CancellationTokenSource? _fullSyncCts;

    /// <summary>
    /// The one-time full-library trophy sync (owner-triggered from Settings,
    /// 30 July 2026 — "the safe 90 minute version"). Guards re-entry; runs the
    /// paced Core walk off the dispatcher; progress lands in the status line;
    /// resumable by construction, so cancelling (Settings, disconnect, app
    /// close) is always safe.
    /// </summary>
    internal void RequestFullTrophySync()
    {
        if (_client is null || _cache is null || _settings.PsnAccountId is null)
        {
            StatusMessage = "Connect PlayStation first — the full trophy sync needs a working connection.";
            return;
        }
        if (_fullSyncCts is not null)
        {
            StatusMessage = "The full trophy sync is already running.";
            return;
        }
        _fullSyncCts = new CancellationTokenSource();
        _ = RunFullTrophySyncAsync(_client, _cache, _settings.PsnAccountId, _fullSyncCts.Token);
    }

    private async Task RunFullTrophySyncAsync(
        PsnClient client, CacheDb cache, string accountId, CancellationToken ct)
    {
        StatusMessage = "Full trophy sync started — pacing one title every 12 seconds; safe to keep using the app.";
        try
        {
            var walk = new PsnFullTrophySync
            {
                FetchTrophies = client.GetTrophiesAsync,
                FetchGroups = client.GetTrophyGroupsAsync,
            };
            var result = await Task.Run(() => walk.RunAsync(
                cache, accountId,
                tally => RunOnUi(() => StatusMessage = $"Full trophy sync: {tally.Line}…"),
                ct), ct);
            StatusMessage = $"Full trophy sync finished: {result.Line}.";
            FullTrophySyncCompleted?.Invoke();
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Full trophy sync stopped — already-synced titles are kept, so re-running resumes where it left off.";
        }
        catch (PsnApiException ex)
        {
            ShowAuthenticationReminder(ex);
            StatusMessage = ex.Unauthorized
                ? ex.Message
                : $"Full trophy sync stopped: {ex.Message} Re-run it to resume where it left off.";
        }
        finally
        {
            _fullSyncCts?.Dispose();
            _fullSyncCts = null;
        }
    }

    private CancellationTokenSource? _probeCts;

    /// <summary>
    /// The bounded read-only propagation probe (docs/RTA-PLAYSTATION.md, owner-scheduled
    /// 1 August 2026): measures how quickly Sony's REST surface changes after the console
    /// pop-up — the gate in front of any ~15 s fast-poll design. Requested from Settings;
    /// runs here so closing the drawer never touches it; progress and the final report
    /// land in the PlayStation tab's status line, the full-sync pattern exactly.
    /// </summary>
    internal void RequestPropagationProbe()
    {
        if (_client is null || _settings.PsnAccountId is null)
        {
            StatusMessage = "Connect PlayStation first — the propagation probe needs a working connection.";
            return;
        }
        if (_probeCts is not null)
        {
            StatusMessage = "The propagation probe is already running.";
            return;
        }
        var game = FindActivePresenceGame();
        if (game is null)
        {
            StatusMessage = "No active PlayStation game matched — start the game on the console, " +
                "wait for the Now-playing banner, then run the probe.";
            return;
        }
        _probeCts = new CancellationTokenSource();
        _ = RunPropagationProbeAsync(_client, game.NpCommunicationId, game.NpServiceName,
            game.Name, _probeCts.Token);
    }

    private async Task RunPropagationProbeAsync(
        PsnClient client, string npCommunicationId, string npServiceName,
        string gameName, CancellationToken ct)
    {
        StatusMessage = $"Propagation probe started on {gameName} — earn the trophy now; " +
            "polling every 5 s for up to 2 minutes.";
        try
        {
            var probe = new PsnPropagationProbe();
            var report = await Task.Run(() => probe.RunAsync(
                pollCt => client.GetTrophyEarnedStatesAsync(npCommunicationId, npServiceName, pollCt),
                async pollCt => (await client.GetTrophyTitlesAsync(25, pollCt))
                    .FirstOrDefault(t => t.NpCommunicationId.Equals(
                        npCommunicationId, StringComparison.OrdinalIgnoreCase))?.LastUpdated,
                line => RunOnUi(() => StatusMessage = $"{gameName}: {line}"),
                ct), ct);
            // Value-free by rule: outcome/timings/counts only — never title or account ids.
            DiagnosticLog.Current.WritePerf("Psn", "Probe.Propagation",
                report.Elapsed, report.DiagnosticSummary);
            StatusMessage = $"Propagation probe ({gameName}): {report.Line}";
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Propagation probe stopped.";
        }
        finally
        {
            _probeCts?.Dispose();
            _probeCts = null;
        }
    }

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
            StatusMessage = "PlayStation token saved but not validated — open Settings and use Test & Save to finish connecting.";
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
            await RefreshAccountSummaryAsync(operation.Token);
            if (!operation.IsCurrent) return;
            MarkAccountRefreshed();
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
    }

    private void LoadCachedLibraryWhilePaused()
    {
        if (_settings.PsnAccountId is not { } accountId) return;
        ReplaceGames(_cache!.GetPsnGames(accountId));
        StatusMessage = Games.Count > 0
            ? "PlayStation auto-sync paused — showing the cached library. Manual Sync and Refresh still work."
            : "PlayStation auto-sync paused — no cached library yet. Use Sync to load it manually.";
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
            StatusMessage = "PlayStation token saved but not validated — open Settings and use Test & Save to finish connecting.";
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

            foreach (var item in BuildItems(accountId, snapshot, game.Name, grouped, groups))
                Achievements.Add(item);
            RecalculateCounts();
            game.SetCounts(UnlockedCount, Math.Max(TotalCount, game.DefinedTotal));

            var cacheNote = "";
            if (fromCache)
            {
                var syncedAt = _cache.GetPsnLastSynced(accountId, game.NpCommunicationId);
                cacheNote = syncedAt is { } at
                    ? $" (cached {TimeText.Ago(at)} — Refresh to re-check)"
                    : " (cached — Refresh to re-check)";
            }

            // CR-12: the owner's only trace that this response could not be read in full. Paired
            // with the withheld freshness stamp, which makes the cached age keep climbing.
            var partialNote = SnapshotStatusText.PartialNote(snapshot.IsComplete);
            StatusMessage = liveFailure?.Unauthorized == true
                ? $"{liveFailure.Message} Showing cached trophies for {game.Name}."
                : snapshot.Defs.Count == 0
                    ? $"{game.Name} has no trophies."
                    : $"{game.Name}: {UnlockedCount}/{TotalCount} earned.{cacheNote}{partialNote}";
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

    private void ShowAuthenticationReminder(PsnApiException ex)
    {
        if (ex.Unauthorized)
            ConnectionAlert = PsnApiException.AuthRequiredMessage(ex.Message);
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
                IsPinned = pins.Contains(def.TrophyId),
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
                PsnWatcherOptions.Default.FastPollInterval);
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
        }

        // The session recorder (0.50.8): the key is the MATCHED trophy row's id
        // where possible — presence ids (CUSA/PPSA) never match NPWR, so the
        // name+platform matcher supplies the identity the library actually uses.
        var matched = IsGameRunning ? FindActivePresenceGame() : null;
        ActiveGameObserved?.Invoke(
            matched?.NpCommunicationId ?? (IsGameRunning ? _activePresenceTitleId : null),
            matched?.Name ?? _activePresenceGameName);

        // The fast lane's target (owner-approved 1 August 2026): the same matched row,
        // snapshotted into a reference-typed field the watcher thread can read safely.
        // Null when idle or ambiguous — the lane suspends itself (doc rule 7).
        _fastPollTarget = matched is not null
            ? new FastPollTarget(matched.NpCommunicationId, matched.NpServiceName)
            : null;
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
                PsnWatcherOptions.Default.FastPollInterval);
        }
    }

    /// <summary>MainViewModel's session-recorder hook (0.50.8): (gameKey, name), nulls when idle.</summary>
    internal Action<string?, string?>? ActiveGameObserved { get; set; }

    internal void ClearPresenceForReconfigure()
    {
        _activePresenceTitleId = null;
        _activePresenceGameName = null;
        _activePresencePlatform = null;
        _nowPlayingGate.Reset();
        IsGameRunning = false;
        CurrentlyPlayingText = "";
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
    private void OnTrophyEarned(string npCommunicationId, PsnTrophyDef def, PsnTrophyState state)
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
            var celebration = UnlockCelebrations.Label(
                UnlockCelebrations.Decide(row?.IsCompleted == true, def.Type, state.RarityPercent),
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

    private void OnStateRefreshed(PsnSnapshot snapshot)
    {
        MarkAchievementsRefreshed();
        var earned = snapshot.PlayerState.Values.Count(s => s.Earned);
        Games.FirstOrDefault(g => g.NpCommunicationId.Equals(snapshot.NpCommunicationId, StringComparison.OrdinalIgnoreCase))
            ?.SetCounts(earned, snapshot.Defs.Count);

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
                changed = true;
            }
        }
        if (changed)
        {
            RecalculateCounts();
            SelectedGame?.SetCounts(UnlockedCount, TotalCount);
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

    partial void OnFilterModeChanged(string value) => AchievementsView.Refresh();

    partial void OnAchievementSearchTextChanged(string value) => AchievementsView.Refresh();

    partial void OnSelectedGameChanged(PsnGameItemViewModel? value)
    {
        AchievementSearchText = "";
        _ = LoadTrophiesAsync(value);
    }

    private static void RunOnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) action();
        else dispatcher.Invoke(action);
    }
}
