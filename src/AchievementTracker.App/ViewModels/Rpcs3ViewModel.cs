using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows.Data;
using AchievementTracker.Core.Models;
using AchievementTracker.Core.Rpcs3;
using AchievementTracker.Core.Services;
using AchievementTracker.Core.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AchievementTracker.App.ViewModels;

/// <summary>
/// Drives the RPCS3 tab (0.55.14; owner request 21 September 2026: <i>"its own tab, it should
/// not be linked to the playstation tab at all"</i>, and <i>"I want it to match the other
/// tabs"</i>). Same shape as the PlayStation view model and the same shared row templates, with
/// what a local emulator cannot supply left out: no rarity, no progress, no connection alert,
/// and no service behind "Rescan", which only re-reads the folder chosen in Settings.
/// The profile folder ("00000001") is this platform's account id.
/// </summary>
public partial class Rpcs3ViewModel : ObservableObject, IContentGroupSummarySource, IAsyncDisposable
{
    public const string StateKeyPrefix = "rpcs3:";

    private AppSettings _settings = new();
    private CacheDb? _cache;
    private int _loadGeneration;
    private Rpcs3Watcher? _watcher;

    /// <summary>A trophy was just earned: the main view model's feed, badge and banner hang off this.</summary>
    public event Action<InAppUnlockInfo>? InAppAchievementUnlocked;

    /// <summary>Test seam: builds the watcher. Production watches the real folder and the real rpcs3 process.</summary>
    internal Func<CacheDb, string, string, Rpcs3Watcher> WatcherFactory { get; set; } =
        static (cache, folder, profile) => new Rpcs3Watcher(cache, folder, profile);

    /// <summary>Test seam: shows the unlock pop-up. Production uses the app's notification window.</summary>
    internal Action<UnlockedAchievement, string> UnlockToastPresenter { get; set; } =
        static (unlock, celebration) => Views.NotificationWindow.ShowUnlock(unlock, celebration: celebration);

    /// <summary>The now-playing toast was clicked: the window brings this tab forward and views the game.</summary>
    public event Action? NowPlayingViewRequested;

    /// <summary>Once per play session, keyed by the disc serial, the rule every other tab uses.</summary>
    private readonly NowPlayingToastGate _nowPlayingGate = new();

    /// <summary>Test seam: shows the now-playing toast. Production uses the app's notification window.</summary>
    internal Action<string, string, string?, Action> NowPlayingToastPresenter { get; set; }
        = Views.NotificationWindow.ShowNowPlaying;

    // The session recorder's hooks (0.55.20, rung 6), the PlayStation shape. Null in the checks.

    /// <summary>MainViewModel's session-recorder hook: (gameKey, name), nulls when idle.</summary>
    internal Action<string?, string?>? ActiveGameObserved { get; set; }

    /// <summary>A session started under the disc serial (no linked row yet) is re-keyed to the row, not ended.</summary>
    internal Action<string, string, string?>? ActiveGameRekeyed { get; set; }

    /// <summary>The watcher is being torn down: the session clock stops without fabricating a quit.</summary>
    internal Action? TrackingSuspended { get; set; }

    /// <summary>A rescan replaced the rows: the recap cards re-render from them.</summary>
    internal Action? LibrarySynced { get; set; }

    /// <summary>The pane's "Game recap" button: the set id and name go to the main view model, which builds the card.</summary>
    internal Action<string, string>? GameRecapRequested { get; set; }

    /// <summary>
    /// Test seam: the manual link dialog (0.55.25). Given the set and the games RPCS3 lists, answers
    /// the disc chosen or null for Cancel. Production shows <see cref="Views.Rpcs3LinkWindow"/>.
    /// </summary>
    internal Func<Rpcs3LinkPrompt, Rpcs3GameLink?> LinkPresenter { get; set; } = Views.Rpcs3LinkWindow.Prompt;

    /// <summary>
    /// The wait between looks for an RPCS3 folder that could not be read at start-up (code
    /// review M18, owner decision D11: quietly, every minute, until it can). A seam for checks.
    /// </summary>
    internal Func<TimeSpan, CancellationToken, Task> FolderRetryDelay { get; set; } = Task.Delay;

    internal static readonly TimeSpan FolderRetryInterval = TimeSpan.FromMinutes(1);

    private CancellationTokenSource? _folderWait;

    /// <summary>How often a running game re-reports itself, so its banked time survives an app close.</summary>
    internal static readonly TimeSpan SessionHeartbeat = TimeSpan.FromSeconds(30);

    private string? _sessionKeyReported;
    private DateTimeOffset _lastHeartbeat = DateTimeOffset.MinValue;

    public Rpcs3ViewModel()
    {
        GamesView = CollectionViewSource.GetDefaultView(Games);
        GamesView.Filter = o => IsGameVisible((Rpcs3GameItemViewModel)o);
        ApplyGameSort();
        if (GamesView is ICollectionViewLiveShaping liveGames)
        {
            liveGames.LiveSortingProperties.Add(nameof(Rpcs3GameItemViewModel.HasNoAchievements));
            liveGames.LiveSortingProperties.Add(nameof(Rpcs3GameItemViewModel.LastPlayedUnix));
            liveGames.IsLiveSorting = true;
            liveGames.LiveFilteringProperties.Add(nameof(Rpcs3GameItemViewModel.IsInactive));
            liveGames.LiveFilteringProperties.Add(nameof(Rpcs3GameItemViewModel.Name));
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
            return stateMatches && TagFilter.Matches(item) && AchievementTextFilter.Matches(
                AchievementSearchText, item.DisplayNameText, item.DescriptionText);
        };
        TagFilter.Changed += () => AchievementsView.Refresh();
        ApplyTrophySort(FilterMode);
        if (AchievementsView is ICollectionViewLiveShaping liveAch)
        {
            AchievementListSort.RegisterLiveSortingProperties(liveAch);
            liveAch.IsLiveSorting = true;
            liveAch.LiveFilteringProperties.Add(nameof(AchievementItemViewModel.DisplayNameText));
            liveAch.LiveFilteringProperties.Add(nameof(AchievementItemViewModel.DescriptionText));
            liveAch.LiveFilteringProperties.Add(nameof(AchievementItemViewModel.IsPinned));
            foreach (var flagProperty in AchievementItemViewModel.FlagPropertyNames)
                liveAch.LiveFilteringProperties.Add(flagProperty);
            liveAch.IsLiveFiltering = true;
        }
    }

    public ObservableCollection<Rpcs3GameItemViewModel> Games { get; } = [];
    public ObservableCollection<AchievementItemViewModel> Achievements { get; } = [];
    public ICollectionView GamesView { get; }
    public ICollectionView AchievementsView { get; }

    /// <summary>This pane's tag filter; the popup binds to it.</summary>
    public TagFilterViewModel TagFilter { get; } = new();

    /// <summary>The selected game's change history (0.55.26): the Changes button beside Tags.</summary>
    public ContentChangeHistoryViewModel Changes { get; } = new();

    /// <summary>A folder is chosen in Settings. The tab's overlay and the hide-platforms rule read this.</summary>
    [ObservableProperty]
    private bool isConfigured;

    [ObservableProperty]
    private string statusMessage = "";

    [ObservableProperty]
    private bool isBusy;

    [ObservableProperty]
    private string searchText = "";

    [ObservableProperty]
    private bool hideInactiveGames;

    [ObservableProperty]
    private Rpcs3GameItemViewModel? selectedGame;

    [ObservableProperty]
    private string? selectedGameHoursLine;

    /// <summary>The live session line; null until the session rung gives it a source.</summary>
    [ObservableProperty]
    private string? selectedGameSessionLine;

    [ObservableProperty]
    private AchievementItemViewModel? selectedAchievement;

    [ObservableProperty]
    private string filterMode = "All";

    [ObservableProperty]
    private string achievementSearchText = "";

    /// <summary>False until the watcher rung; the header dot and the banner already bind to it.</summary>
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

    [ObservableProperty]
    private string lastRefreshText = "never";

    [ObservableProperty]
    private string lastRefreshToolTip = "Last rescan of your RPCS3 folder: never";

    [ObservableProperty]
    private bool sortByCompletion;

    [ObservableProperty]
    private bool completionSortByPercent;

    /// <summary>Bumped when earned state changes so group headers reconvert.</summary>
    [ObservableProperty]
    private int groupCountsVersion;

    private DateTimeOffset? _lastRescan;

    /// <summary>The profile whose trophies are tracked: this platform's account id.</summary>
    private string Profile => string.IsNullOrWhiteSpace(_settings.Rpcs3Profile)
        ? Rpcs3Install.DefaultProfile
        : _settings.Rpcs3Profile;

    public async Task InitializeAsync(AppSettings settings, CacheDb cache)
    {
        _cache = cache;
        await ConfigureAsync(settings);
    }

    /// <summary>Takes the freshly loaded settings object without rescanning (an app-only Save).</summary>
    internal void AdoptSettings(AppSettings settings) => _settings = settings;

    public Task ReconfigureAsync(AppSettings settings, CacheDb cache)
    {
        _cache = cache;
        return ConfigureAsync(settings);
    }

    private async Task ConfigureAsync(AppSettings settings)
    {
        _settings = settings;
        Rpcs3IconSource.Configure(settings); // the one folder icons may be read from (M9)
        HideInactiveGames = settings.Rpcs3HideInactiveGames;
        foreach (var row in Achievements) row.ShowHiddenName = settings.Rpcs3ShowHiddenNames;
        // Set before the first await, like every platform's initializer: startup settles the
        // tabs as soon as all four have answered (see MainViewModel.SettlePlatformTabs).
        IsConfigured = settings.IsRpcs3Configured;
        await StopWatcherAsync();
        if (!IsConfigured)
        {
            Games.Clear();
            Achievements.Clear();
            SelectedGame = null;
            StatusMessage = "RPCS3 not set up: open Settings and choose your RPCS3 folder.";
            return;
        }
        await RescanAsync();
        await StartWatcherAsync();
        // M18 / D11: a drive not ready yet (a USB or network drive at a Start-with-Windows
        // launch) used to mean no RPCS3 pop-ups, now-playing or sessions all day. Keep looking.
        if (_watcher is null) WaitForFolder();
    }

    /// <summary>
    /// After the rescan, never before: the watcher's baseline is what is on disk when it starts,
    /// and the rescan has just stored exactly that, so nothing already earned is announced.
    /// </summary>
    /// <remarks>
    /// PSR-17 (easy item 34, 15 November 2026): the folder check and the watcher's own start
    /// (it lists every set and reads each TROPUSR.DAT's write time) run on a worker. On the UI
    /// thread an RPCS3 folder on an unresponsive network share froze the window at every launch.
    /// </remarks>
    private async Task StartWatcherAsync(IReadOnlyDictionary<string, DateTime>? baseline = null)
    {
        // Idempotent: a rescan that finds the folder now starts tracking too (M18), and
        // configure's own call must not start a second watcher on top of it.
        if (_watcher is not null) return;
        if (_cache is not { } cache || _settings.Rpcs3Folder is not { Length: > 0 } folder) return;
        var generation = _watcherGeneration;
        if (!await Task.Run(() => FolderCheck(folder))) return;
        // A stop, a reconfigure or another start may have happened during the check.
        if (_watcher is not null || generation != _watcherGeneration
            || !string.Equals(_settings.Rpcs3Folder, folder, StringComparison.OrdinalIgnoreCase)) return;
        var watcher = WatcherFactory(cache, folder, Profile);
        // Every callback is dropped once this watcher has been replaced or stopped: a posted
        // action can still be in the queue when RPCS3 is switched off or the folder changes.
        void WhileCurrent(Action action) => RunOnUi(() =>
        {
            if (ReferenceEquals(_watcher, watcher)) action();
        });
        watcher.SetStored += name => WhileCurrent(() => OnSetStored(name));
        watcher.GameLinked += _ => WhileCurrent(RefreshRowsFromCache);
        watcher.TrophiesEarned += unlocks => WhileCurrent(() => OnTrophiesEarned(unlocks));
        watcher.PresenceChanged += presence => WhileCurrent(() => OnPresenceChanged(presence));
        watcher.PlaytimeUpdated += () => WhileCurrent(RefreshRowsFromCache);
        _watcher = watcher;
        // The start's own reads, off the UI thread; a stop waits for it before disposing.
        var start = Task.Run(() => WatcherStarter(watcher, baseline));
        _watcherStart = start;
        await start;
    }

    /// <summary>Test seam (PSR-17): the folder check the watcher start makes, on a worker.</summary>
    internal Func<string, bool> FolderCheck { get; set; } = Rpcs3Install.IsInstallFolder;

    /// <summary>Test seam (PSR-17): starts a watcher, on a worker.</summary>
    internal Action<Rpcs3Watcher, IReadOnlyDictionary<string, DateTime>?> WatcherStarter { get; set; } =
        static (watcher, baseline) => watcher.Start(baseline);

    /// <summary>Bumped by every stop, so a start whose folder check outlived it stands down.</summary>
    private int _watcherGeneration;

    /// <summary>The running watcher's start (PSR-17), awaited before the watcher is disposed.</summary>
    private Task? _watcherStart;

    /// <summary>
    /// Looks for the RPCS3 folder every <see cref="FolderRetryInterval"/> until it can be read,
    /// then rescans (which starts the watcher). Quiet: the status line already says the folder
    /// could not be read. Ends on a reconfigure or shutdown.
    /// </summary>
    private void WaitForFolder()
    {
        _folderWait?.Cancel();
        var wait = _folderWait = new CancellationTokenSource();
        var folder = _settings.Rpcs3Folder;
        _ = LoopAsync(wait.Token);

        async Task LoopAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested && _watcher is null)
                {
                    await FolderRetryDelay(FolderRetryInterval, ct);
                    if (ct.IsCancellationRequested) return;
                    var ready = await Task.Run(() => Rpcs3Install.IsInstallFolder(folder), ct);
                    if (ct.IsCancellationRequested || !ready) continue;
                    DiagnosticLog.Current.WriteNote("RPCS3", "Watcher.FolderReady",
                        "The RPCS3 folder can be read now; tracking starts.");
                    await RescanAsync();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
        }
    }

    private async Task StopWatcherAsync()
    {
        _folderWait?.Cancel();
        _folderWait = null;
        _watcherGeneration++;
        if (_watcher is not { } watcher) return;
        _watcher = null;
        if (_watcherStart is { } start)
        {
            _watcherStart = null;
            try { await start; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The start's failure was already the start's to report; disposing must go on.
            }
        }
        await watcher.DisposeAsync();
        // The old watcher's last word is not the new folder's: a stale presence would re-light
        // the banner at the next row refresh, and the next detection is a fresh session.
        _presence = null;
        _nowPlayingGate.Reset();
        IsGameRunning = false;
        CurrentlyPlayingText = "";
        // The session clock stops with the watcher (the PlayStation tear-down rule): a game
        // still running is revived by the rebuilt watcher's first presence pass.
        _sessionKeyReported = null;
        TrackingSuspended?.Invoke();
    }

    public ValueTask DisposeAsync() => new(StopWatcherAsync());

    /// <summary>Repaints the rows from the cache, in place. No file is read: the watcher already stored it.</summary>
    internal void RefreshRowsFromCache()
    {
        if (_cache is not { } cache || !IsConfigured) return;
        var profile = Profile;
        var root = _settings.Rpcs3Folder is { Length: > 0 } folder ? Rpcs3Install.TrophyRoot(folder, profile) : null;
        ReplaceGames(cache.GetRpcs3Games(profile), cache.GetInactiveRpcs3Ids(profile), root);
        // The header's hours line reads the selected row once, at selection; a play record that
        // landed since (the game just stopped) must reach it too.
        SelectedGameHoursLine = HeaderPlaytime.TotalLine(SelectedGame?.PlaytimeMinutes);
        OnPresenceChanged(_presence);
    }

    private void OnSetStored(string npCommId)
    {
        RefreshRowsFromCache();
        if (SelectedGame is { } selected && selected.NpCommId.Equals(npCommId, StringComparison.OrdinalIgnoreCase))
            LoadTrophies(selected, keepUnread: true);
    }

    private Rpcs3Presence? _presence;

    /// <summary>
    /// The banner and the header dot. The name is RPCS3's own from its window title, so it is
    /// right even for a set that has not been linked yet.
    /// </summary>
    private void OnPresenceChanged(Rpcs3Presence? presence)
    {
        _presence = presence;
        IsGameRunning = presence is not null;
        CurrentlyPlayingText = presence is null ? "" : $"Now playing: {presence.GameName}";
        if (presence is null)
        {
            _nowPlayingGate.ShouldToast(null); // nothing playing: re-arm for the next session
            ReportActiveGame(null, null);      // a witnessed stop: the recorder's session ends
            return;
        }
        var row = FindRunningGame();
        row?.AdvanceActivity(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        ReportActiveGame(row, presence);
        // Click-to-view toast on the first detection of a play session (0.55.18, the rule the
        // other tabs follow since 25 July 2026). Repeats stay silent: presence re-polls and the
        // row refresh both come back through here with the same serial.
        if (_nowPlayingGate.ShouldToast(presence.Serial))
            NowPlayingToastPresenter(presence.GameName, "RPCS3", row?.IconUrl, () => NowPlayingViewRequested?.Invoke());
    }

    /// <summary>
    /// The session recorder's view of what is running (0.55.20): the linked row's set id, or
    /// the disc serial while the set is not linked yet, so a session that starts before the
    /// link is learned still starts on time. When the row appears the session is RE-KEYED to
    /// it (the PlayStation rule of 0.54.8), never ended and restarted. Nothing is reported
    /// while "Record RPCS3 play sessions" is off.
    /// </summary>
    private void ReportActiveGame(Rpcs3GameItemViewModel? row, Rpcs3Presence? presence)
    {
        if (!_settings.Rpcs3RecordSessions) return;
        var key = row?.NpCommId ?? presence?.Serial;
        var name = row?.Name ?? presence?.GameName;
        if (row is not null && key is not null && presence is not null && _sessionKeyReported is { } prior
            && !prior.Equals(key, StringComparison.Ordinal)
            && prior.Equals(presence.Serial, StringComparison.OrdinalIgnoreCase))
        {
            ActiveGameRekeyed?.Invoke(prior, key, name);
        }
        ActiveGameObserved?.Invoke(key, name);
        _sessionKeyReported = key;
        _lastHeartbeat = DateTimeOffset.Now;
    }

    /// <summary>
    /// Re-reports the running game on a cadence (the Steam rule of 0.52.44): the watcher
    /// raises presence only on CHANGE, so without this a session would bank nothing for its
    /// whole life and a restart mid-game would lose it all. Called by the main view model's
    /// 1 s clock; gated here so the recorder is written to twice a minute, not once a second.
    /// </summary>
    internal void HeartbeatSession(DateTimeOffset now)
    {
        if (_presence is null || _sessionKeyReported is not { } key) return;
        if (now - _lastHeartbeat < SessionHeartbeat) return;
        _lastHeartbeat = now;
        // Name passed as null: a heartbeat is not new information about the title.
        ActiveGameObserved?.Invoke(key, null);
    }

    /// <summary>Recomposes the header play-time lines; called by the main view model's
    /// clock with this platform's held session, if any.</summary>
    public void UpdateHeaderPlayLines(SessionRecorder.Active? session, DateTimeOffset now)
    {
        SelectedGameHoursLine = HeaderPlaytime.TotalLine(SelectedGame?.PlaytimeMinutes);
        // The freshness bound: a live session is re-stamped by the heartbeat; silence well
        // beyond it means the watcher is gone, and the line hides rather than counting blind.
        SelectedGameSessionLine = HeaderPlaytime.SessionLineFor(
            session, SelectedGame?.NpCommId, now,
            maxSilence: SessionHeartbeat + Rpcs3Watcher.PresenceInterval + TimeSpan.FromMinutes(1));
    }

    [RelayCommand]
    private void ShowGameRecap()
    {
        if (SelectedGame is { } game) GameRecapRequested?.Invoke(game.NpCommId, game.Name);
    }

    /// <summary>One trophy's icon from the set's folder, by the narrow local route; null when RPCS3 is off.</summary>
    internal string? TrophyIconUrl(string npCommId, int trophyId) =>
        _settings.Rpcs3Folder is { Length: > 0 } folder
            ? Rpcs3IconSource.ToUrl(Path.Combine(Rpcs3Install.TrophyRoot(folder, Profile), npCommId,
                string.Create(CultureInfo.InvariantCulture, $"TROP{trophyId:000}.PNG")))
            : null;

    /// <summary>The row of the game RPCS3 is running, by disc serial; null while unlinked.</summary>
    private Rpcs3GameItemViewModel? FindRunningGame() => _presence is { } presence
        ? Games.FirstOrDefault(g => string.Equals(g.Serial, presence.Serial, StringComparison.OrdinalIgnoreCase))
        : null;

    /// <summary>
    /// The banner's "View" and the now-playing toast's click (0.55.18; the stub recorded at
    /// 0.55.14). An unlinked set has no row to show: the link is learned from RPCS3's log
    /// when the game sets up its trophies, so the honest answer is to say so and stay put.
    /// </summary>
    [RelayCommand]
    private void ViewRunningGame()
    {
        if (_presence is not { } presence) return;
        var game = FindRunningGame();
        if (game is null)
        {
            StatusMessage = $"{presence.GameName} has no linked trophy set yet; RPCS3 links it when the game sets up its trophies.";
            return;
        }

        SearchText = "";
        SelectedGame = game;
    }

    /// <summary>
    /// The row menu's "Link to a game…" (0.55.25, the manual route the 21 September design named
    /// last: log line, then folder-write pairing, then this). The dialog offers the discs RPCS3
    /// lists; the link is stored exactly as a learned one, the disc's recorded play time lands
    /// on the row at once, and the recap cards re-read the new name. Nothing happens on Cancel.
    /// </summary>
    [RelayCommand]
    private async Task LinkGame(object? row)
    {
        if (row is not Rpcs3GameItemViewModel game || _cache is not { } cache || !IsConfigured) return;
        var folder = _settings.Rpcs3Folder;
        var games = await Task.Run(() => Rpcs3InstalledGames.List(folder));
        var prompt = new Rpcs3LinkPrompt(game.TitleName, game.NpCommId, games, game.Serial, game.IsLinked ? game.Name : null);
        if (LinkPresenter(prompt) is not { } link) return;
        var profile = Profile;
        var changed = await Task.Run(() =>
        {
            if (!cache.LinkRpcs3Game(profile, game.NpCommId, link.Serial, link.GameName)) return false;
            if (Rpcs3Playtime.Read(folder) is { } records) cache.ApplyRpcs3Playtime(profile, records.Values);
            return true;
        });
        if (!changed) return;
        RefreshRowsFromCache();
        LibrarySynced?.Invoke();
        StatusMessage = $"Linked {game.TitleName} to {link.GameName} ({link.Serial}).";
    }

    /// <summary>The row menu's "Unlink from …": the set goes back to its own title and links itself on next play.</summary>
    [RelayCommand]
    private async Task UnlinkGame(object? row)
    {
        if (row is not Rpcs3GameItemViewModel game || _cache is not { } cache || !IsConfigured) return;
        var profile = Profile;
        var wasNamed = game.Name;
        if (!await Task.Run(() => cache.UnlinkRpcs3Game(profile, game.NpCommId))) return;
        RefreshRowsFromCache();
        LibrarySynced?.Invoke();
        StatusMessage = $"Unlinked {game.TitleName} from {wasNamed}; it links itself on next play.";
    }

    private void OnTrophiesEarned(IReadOnlyList<Rpcs3NewUnlock> unlocks)
    {
        // D3 (PSR-09): per set, one trophy of the batch carries the completion.
        var carriers = new HashSet<Rpcs3NewUnlock>(ReferenceEqualityComparer.Instance);
        foreach (var set in unlocks.GroupBy(u => u.Set.NpCommId, StringComparer.OrdinalIgnoreCase))
        {
            var batch = set.ToList();
            var index = UnlockCelebrations.CompletionCarrier(
                [.. batch.Select(u => (u.Trophy.Type, u.State.EarnedAt))]);
            if (index >= 0) carriers.Add(batch[index]);
        }
        foreach (var unlock in unlocks)
        {
            var row = Games.FirstOrDefault(g => g.NpCommId.Equals(unlock.Set.NpCommId, StringComparison.OrdinalIgnoreCase));
            var gameName = row?.Name ?? unlock.Set.TitleName;
            var earnedAt = unlock.State.EarnedAt ?? DateTimeOffset.Now;
            StatusMessage = $"Trophy earned: {unlock.Trophy.Name}!";
            InAppAchievementUnlocked?.Invoke(new InAppUnlockInfo(
                "RPCS3", unlock.Set.NpCommId, gameName,
                $"{PsnViewModel.TierEmoji(unlock.Trophy.Type)} {unlock.Trophy.Name}",
                null, 0, earnedAt));
            if (!_settings.Rpcs3UnlockPopups) continue;
            try
            {
                // OnSetStored ran first (the watcher raises it before this), so the row's counts
                // already include this trophy and "completed" is true of the right one.
                var celebration = UnlockCelebrations.Label(
                    UnlockCelebrations.Decide(row?.IsCompleted == true && carriers.Contains(unlock),
                        unlock.Trophy.Type, null), null);
                var type = unlock.Trophy.Type;
                var tier = type.Length > 0
                    ? $"{PsnViewModel.TierEmoji(type)} {char.ToUpperInvariant(type[0])}{type[1..]} trophy"
                    : "";
                var description = tier.Length > 0 ? $"{unlock.Trophy.Detail}  ({tier})" : unlock.Trophy.Detail;
                var icon = Rpcs3IconSource.ToUrl(unlock.Set.TrophyIconFile(unlock.Trophy.TrophyId)) ?? ""; // PSR-17: no drive read here
                UnlockToastPresenter(new UnlockedAchievement(
                    0, new AchievementDef(
                        unlock.Trophy.TrophyId.ToString(CultureInfo.InvariantCulture),
                        unlock.Trophy.Name, description, unlock.Trophy.Hidden, icon, icon),
                    earnedAt), celebration);
            }
            catch (Exception ex)
            {
                // A pop-up that fails must never break the watcher chain.
                DiagnosticLog.Current.WriteException("Application", "Notification.RPCS3", ex, severity: "Warning");
            }
        }
    }

    public void AddUnreadUnlock(string npCommId) =>
        Games.FirstOrDefault(g => g.NpCommId.Equals(npCommId, StringComparison.OrdinalIgnoreCase))?.AddUnreadUnlock();

    /// <summary>
    /// The watcher calls back on worker threads and everything it touches here is bound to the
    /// window, so the work is POSTED to the thread this view model was made on. Posted, never
    /// waited for: a worker parked inside Invoke while shutdown waits for that same worker is
    /// how a close hangs. Posting keeps the watcher's order (stored, then earned).
    /// </summary>
    private void RunOnUi(Action action)
    {
        if (_dispatcher.CheckAccess()) action();
        else _ = _dispatcher.BeginInvoke(action);
    }

    private readonly System.Windows.Threading.Dispatcher _dispatcher =
        System.Windows.Threading.Dispatcher.CurrentDispatcher;

    [RelayCommand]
    private Task RefreshLibrary() => RescanAsync(announce: true);

    [RelayCommand]
    private Task RefreshGame() => SelectedGame is { } game ? RescanAsync(game.NpCommId, announce: true) : Task.CompletedTask;

    [RelayCommand]
    private void SetFilter(string mode) => FilterMode = mode;

    [RelayCommand]
    private void ClearAchievementSearch() => AchievementSearchText = "";

    [RelayCommand]
    private void ClearLibrarySearch() => SearchText = "";

    [RelayCommand]
    private void ClearSelectedGame() => SelectedGame = null;

    /// <summary>
    /// "Rescan": re-reads the RPCS3 folder on a worker thread and repaints from what was stored.
    /// There is no service here and nothing to budget. A folder that is not there right now (a
    /// drive unplugged) keeps showing the cached library and says so.
    /// </summary>
    /// <param name="announce">
    /// True for a rescan he asked for (Rescan, the game's Refresh, the tray's Sync now): a trophy
    /// it stores first is announced like the watcher's (code review PSR-06, 29 September 2026;
    /// the watcher's later read then finds nothing new, so the pop-up, banner and badge were
    /// lost). False at start-up and when a missing folder appears: what is already on disk
    /// then is never announced. A set seen for the first time announces nothing either way.
    /// </param>
    internal async Task RescanAsync(string? reselect = null, bool announce = false)
    {
        if (_cache is not { } cache || !IsConfigured) return;
        var generation = ++_loadGeneration;
        var folder = _settings.Rpcs3Folder;
        var profile = Profile;
        IsBusy = true;
        StatusMessage = "Reading your RPCS3 trophy folder…";
        var perf = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            // PSR-07: the watcher this rescan may start takes its baseline from BEFORE the read,
            // so a trophy RPCS3 writes while the rescan runs is still read and announced.
            var baseline = _watcher is null && folder is { Length: > 0 }
                ? await Task.Run(() => Rpcs3Watcher.WriteTimes(folder, profile))
                : null;
            if (generation != _loadGeneration) return;
            // PSR-17: every read of the RPCS3 folder happens here, on a worker: vfs.yml again (the
            // UI thread then reads the remembered answer), the sets, and which game icons exist.
            var (result, iconRoot, withIcon) = await Task.Run(() =>
            {
                if (folder is { Length: > 0 }) Rpcs3Install.RefreshDevHdd0(folder);
                var read = Rpcs3LibrarySync.Run(cache, folder, profile);
                var root = read.FolderFound ? Rpcs3Install.TrophyRoot(folder!, profile) : null;
                var icons = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (root is not null)
                    foreach (var game in read.Games)
                        if (File.Exists(Path.Combine(root, game.NpCommId, "ICON0.PNG"))) icons.Add(game.NpCommId);
                return (read, root, icons);
            });
            if (generation != _loadGeneration) return;
            ReplaceGames(result.Games, cache.GetInactiveRpcs3Ids(profile), iconRoot, withIcon);
            if (announce && result.NewUnlocks.Count > 0) OnTrophiesEarned(result.NewUnlocks);
            if (result.FolderFound)
            {
                _lastRescan = DateTimeOffset.UtcNow;
                UpdateRefreshText();
                LibrarySynced?.Invoke();   // the recap cards re-render from these rows
                // M18: a folder that was not readable when tracking should have started (and a
                // Rescan or the tray's Sync that finds it) starts tracking now. No-op if running.
                await StartWatcherAsync(baseline);
            }
            StatusMessage = result switch
            {
                { FolderFound: false } => Games.Count > 0
                    ? "Your RPCS3 folder could not be read just now. Showing what was saved."
                    : "No RPCS3 trophy folder found there. Check the folder in Settings.",
                { Skipped.Count: > 0 } => $"{LoadedSummaryLine()} {result.Skipped.Count} could not be read yet.",
                _ => LoadedSummaryLine(),
            };
            DiagnosticLog.Current.WritePerf("RPCS3", "Library.Rescan", perf.Elapsed,
                string.Create(CultureInfo.InvariantCulture,
                    $"{result.Games.Count} sets, {result.NewUnlocks.Count} new, {result.Skipped.Count} skipped, found {result.FolderFound}"));
            foreach (var skipped in result.Skipped)
                DiagnosticLog.Current.WriteNote("RPCS3", "Library.Rescan.Skipped", $"{skipped.FolderName}: {skipped.Reason}");

            var wanted = reselect ?? SelectedGame?.NpCommId;
            if (wanted is not null && SelectedGame?.NpCommId == wanted) LoadTrophies(SelectedGame);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (generation != _loadGeneration) return;
            DiagnosticLog.Current.WriteException("RPCS3", "Library.Rescan", ex, severity: "Warning");
            StatusMessage = "Your RPCS3 folder could not be read just now.";
        }
        finally
        {
            if (generation == _loadGeneration) IsBusy = false;
        }
    }

    private string LoadedSummaryLine()
    {
        var visible = Games.Count(IsGameVisible);
        return visible == 1 ? "1 RPCS3 game with trophies." : $"{visible} RPCS3 games with trophies.";
    }

    /// <summary>Rows are updated IN PLACE so the selection, unread badges and scroll position survive a rescan.</summary>
    /// <param name="withIcon">The sets whose ICON0.PNG the rescan found on its worker (PSR-17), or
    /// null for a repaint from the cache, which reads no file: a new row then takes the icon's
    /// path as is, and a missing file simply draws no picture (the loader's business).</param>
    private void ReplaceGames(IReadOnlyList<Rpcs3Game> games, IReadOnlySet<string> inactive, string? trophyRoot,
        IReadOnlySet<string>? withIcon = null)
    {
        var existing = Games.ToDictionary(g => g.NpCommId, StringComparer.OrdinalIgnoreCase);
        var unobtainable = _cache?.GetRpcs3UnobtainableLockedCounts(Profile);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var game in games)
        {
            seen.Add(game.NpCommId);
            if (!existing.TryGetValue(game.NpCommId, out var row))
            {
                var icon = trophyRoot is null ? null : Path.Combine(trophyRoot, game.NpCommId, "ICON0.PNG");
                row = new Rpcs3GameItemViewModel(game,
                    icon is not null && (withIcon is null || withIcon.Contains(game.NpCommId)) ? icon : null);
                Games.Add(row);
            }
            else
            {
                row.Apply(game);
            }
            row.IsInactive = inactive.Contains(game.NpCommId);
            row.UnobtainableLockedCount =
                unobtainable is not null && unobtainable.TryGetValue(game.NpCommId, out var count) ? count : 0;
        }
        foreach (var gone in Games.Where(g => !seen.Contains(g.NpCommId)).ToList())
        {
            if (ReferenceEquals(SelectedGame, gone)) SelectedGame = null;
            Games.Remove(gone);
        }
    }

    /// <summary>The selected game's trophies, from the cache: a rescan has just stored the files.</summary>
    private void LoadTrophies(Rpcs3GameItemViewModel? game, bool keepUnread = false)
    {
        Achievements.Clear();
        if (game is null || _cache is not { } cache)
        {
            ApplyContentGrouping(false);
            RecalculateCounts();
            return;
        }
        // A repaint the watcher asked for is not the user opening the game: the badge stays.
        if (!keepUnread) game.ClearUnreadUnlocks();
        var stored = cache.TryLoadRpcs3Set(Profile, game.NpCommId);
        if (stored is null)
        {
            ApplyContentGrouping(false);
            RecalculateCounts();
            return;
        }
        var grouped = stored.Defs.Count > 0
            && stored.Defs.All(d => !string.IsNullOrEmpty(d.GroupId))
            && stored.Defs.Select(d => d.GroupId).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1;
        ApplyContentGrouping(grouped);
        foreach (var item in BuildItems(cache, game, stored, grouped)) Achievements.Add(item);
        RecalculateCounts();
    }

    private IEnumerable<AchievementItemViewModel> BuildItems(
        CacheDb cache, Rpcs3GameItemViewModel game, Rpcs3StoredSet stored, bool grouped)
    {
        var profile = Profile;
        var pins = cache.GetRpcs3Pins(profile, game.NpCommId);
        var flags = cache.GetRpcs3Flags(profile, game.NpCommId);
        var setFolder = _settings.Rpcs3Folder is { Length: > 0 } folder
            ? Path.Combine(Rpcs3Install.TrophyRoot(folder, profile), game.NpCommId)
            : null;
        var order = 0;
        foreach (var def in stored.Defs)
        {
            stored.States.TryGetValue(def.TrophyId, out var state);
            var earned = state?.Earned ?? false;
            var isPinned = pins.Contains(def.TrophyId);
            if (isPinned && earned)
            {
                cache.SetRpcs3Pinned(profile, game.NpCommId, def.TrophyId, false);
                isPinned = false;
            }

            // One colour icon per trophy; the row greys it itself while the trophy is locked.
            var icon = setFolder is null ? "" : Rpcs3IconSource.ToUrl(Path.Combine(
                setFolder, string.Create(CultureInfo.InvariantCulture, $"TROP{def.TrophyId:000}.PNG"))) ?? "";
            var item = new AchievementItemViewModel(
                def.TrophyId.ToString(CultureInfo.InvariantCulture), def.Name, def.Detail, def.Hidden,
                icon, icon, globalPercent: null,          // nothing local knows how rare a trophy is
                earned, state?.EarnedAt,
                progressCurrent: null, progressTarget: null,   // PS3 trophies carry no progress
                gamerscore: null, isPinnable: true)
            {
                GameName = game.Name,
                StateKey = $"{StateKeyPrefix}{def.TrophyId}",
                TrophyTier = def.Type,
                IsPinned = isPinned,
                ShowHiddenName = _settings.Rpcs3ShowHiddenNames,
                ContentGroupName = grouped ? GroupLabel(def.GroupId, stored.Groups) : "",
                ContentGroupRank = grouped ? GroupRank(def.GroupId) : 0,
                DefinitionOrder = order++,
            };
            if (flags.TryGetValue(def.TrophyId, out var rowFlags)) item.ApplyFlags(rowFlags);
            yield return item;
        }
    }

    internal static int GroupRank(string? groupId) =>
        groupId is null || groupId.Equals("default", StringComparison.OrdinalIgnoreCase) ? 0
        : int.TryParse(groupId, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n
        : int.MaxValue;

    internal static string GroupLabel(string? groupId, IReadOnlyDictionary<string, Rpcs3TrophyGroup> groups)
    {
        if (groupId is null || groupId.Equals("default", StringComparison.OrdinalIgnoreCase)) return "Base game";
        if (groups.TryGetValue(groupId, out var group) && !string.IsNullOrWhiteSpace(group.Name)) return group.Name;
        return int.TryParse(groupId, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? $"DLC {n}" : groupId;
    }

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

    public void TogglePin(AchievementItemViewModel item)
    {
        if (!item.IsPinnable || SelectedGame is null || _cache is null ||
            !int.TryParse(item.ApiName, NumberStyles.None, CultureInfo.InvariantCulture, out var trophyId))
            return;
        item.IsPinned = !item.IsPinned;
        _cache.SetRpcs3Pinned(Profile, SelectedGame.NpCommId, trophyId, item.IsPinned);
    }

    public void ToggleFlag(AchievementItemViewModel item, string flag)
    {
        if (SelectedGame is null || _cache is null ||
            !int.TryParse(item.ApiName, NumberStyles.None, CultureInfo.InvariantCulture, out var trophyId))
            return;
        var next = !item.HasFlag(flag);
        item.SetFlagState(flag, next);
        _cache.SetRpcs3Flag(Profile, SelectedGame.NpCommId, trophyId, flag, next);
        if (flag == AchievementFlags.Unobtainable && !item.Unlocked)
        {
            SelectedGame.UnobtainableLockedCount =
                Math.Max(0, SelectedGame.UnobtainableLockedCount + (next ? 1 : -1));
        }
    }

    private void RecalculateCounts()
    {
        TotalCount = Achievements.Count;
        UnlockedCount = Achievements.Count(a => a.Unlocked);
        CompletionPercent = TotalCount > 0 ? UnlockedCount * 100.0 / TotalCount : 0;
        GroupCountsVersion++;
    }

    /// <summary>Group header summary over the FULL row set, never the filtered view.</summary>
    public (string Text, bool Complete) GroupSummary(string groupName) =>
        ContentGroupSummary.Compose(Achievements
            .Where(a => a.ContentGroupName == groupName)
            .Select(a => (a.Unlocked, a.Gamerscore)));

    public void UpdateRefreshText()
    {
        LastRefreshText = TimeText.Ago(_lastRescan);
        LastRefreshToolTip = _lastRescan is { } at
            ? $"Last rescan of your RPCS3 folder: {at.LocalDateTime:HH:mm:ss}"
            : "Last rescan of your RPCS3 folder: never";
    }

    private bool IsGameVisible(Rpcs3GameItemViewModel game) =>
        (!HideInactiveGames || !game.IsInactive) &&
        (SearchText.Length == 0 ||
         game.Name.Contains(SearchText, StringComparison.OrdinalIgnoreCase) ||
         game.TitleName.Contains(SearchText, StringComparison.OrdinalIgnoreCase));

    partial void OnSearchTextChanged(string value) => GamesView.Refresh();

    partial void OnHideInactiveGamesChanged(bool value) => GamesView.Refresh();

    partial void OnSortByCompletionChanged(bool value) => ApplyGameSort();

    partial void OnCompletionSortByPercentChanged(bool value) => ApplyGameSort();

    private void ApplyGameSort() => GameListSort.Apply(
        GamesView, SortByCompletion, CompletionSortByPercent,
        nameof(Rpcs3GameItemViewModel.HasNoAchievements),
        nameof(Rpcs3GameItemViewModel.LastPlayedUnix));

    /// <summary>
    /// The shared ordering (pinned, then locked, then earned newest first), with the game's OWN
    /// list order as the last key: nothing else separates two locked PS3 trophies, and an
    /// unkeyed tie is whatever order the view happens to hold (owner pick, 21 September 2026).
    /// </summary>
    private void ApplyTrophySort(string mode)
    {
        AchievementListSort.Apply(AchievementsView, mode);
        AchievementsView.SortDescriptions.Add(new SortDescription(
            nameof(AchievementItemViewModel.DefinitionOrder), ListSortDirection.Ascending));
    }

    partial void OnFilterModeChanged(string value) => ApplyTrophySort(value);

    partial void OnAchievementSearchTextChanged(string value) => AchievementsView.Refresh();

    partial void OnSelectedGameChanged(Rpcs3GameItemViewModel? value)
    {
        TagFilter.Reset();
        AchievementSearchText = "";
        SelectedGameHoursLine = HeaderPlaytime.TotalLine(value?.PlaytimeMinutes);
        SelectedGameSessionLine = null;
        Changes.Load(_cache, "RPCS3", IsConfigured ? Profile : null, value?.NpCommId);
        LoadTrophies(value);
    }
}
