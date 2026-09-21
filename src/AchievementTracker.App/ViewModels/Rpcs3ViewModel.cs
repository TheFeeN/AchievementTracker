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
public partial class Rpcs3ViewModel : ObservableObject, IContentGroupSummarySource
{
    public const string StateKeyPrefix = "rpcs3:";

    private AppSettings _settings = new();
    private CacheDb? _cache;
    private int _loadGeneration;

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
        HideInactiveGames = settings.Rpcs3HideInactiveGames;
        foreach (var row in Achievements) row.ShowHiddenName = settings.Rpcs3ShowHiddenNames;
        // Set before the first await, like every platform's initializer: startup settles the
        // tabs as soon as all four have answered (see MainViewModel.SettlePlatformTabs).
        IsConfigured = settings.IsRpcs3Configured;
        if (!IsConfigured)
        {
            Games.Clear();
            Achievements.Clear();
            SelectedGame = null;
            StatusMessage = "RPCS3 not set up: open Settings and choose your RPCS3 folder.";
            return;
        }
        await RescanAsync();
    }

    [RelayCommand]
    private Task RefreshLibrary() => RescanAsync();

    [RelayCommand]
    private Task RefreshGame() => SelectedGame is { } game ? RescanAsync(game.NpCommId) : Task.CompletedTask;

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
    internal async Task RescanAsync(string? reselect = null)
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
            var result = await Task.Run(() => Rpcs3LibrarySync.Run(cache, folder, profile));
            if (generation != _loadGeneration) return;
            var iconRoot = result.FolderFound ? Rpcs3Install.TrophyRoot(folder!, profile) : null;
            ReplaceGames(result.Games, cache.GetInactiveRpcs3Ids(profile), iconRoot);
            if (result.FolderFound)
            {
                _lastRescan = DateTimeOffset.UtcNow;
                UpdateRefreshText();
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
    private void ReplaceGames(IReadOnlyList<Rpcs3Game> games, IReadOnlySet<string> inactive, string? trophyRoot)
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
                row = new Rpcs3GameItemViewModel(game, icon is not null && File.Exists(icon) ? icon : null);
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
    private void LoadTrophies(Rpcs3GameItemViewModel? game)
    {
        Achievements.Clear();
        if (game is null || _cache is not { } cache)
        {
            ApplyContentGrouping(false);
            RecalculateCounts();
            return;
        }
        game.ClearUnreadUnlocks();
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
        LoadTrophies(value);
    }
}
