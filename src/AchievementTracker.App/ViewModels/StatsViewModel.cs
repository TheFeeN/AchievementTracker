using System.Collections.ObjectModel;
using AchievementTracker.Core.Services;
using AchievementTracker.Core.Storage;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AchievementTracker.App.ViewModels;

/// <summary>One row of the Stats tab totals table (a platform, or the Overall sum).</summary>
public sealed record StatsRowViewModel(
    string Name,
    string GamesText,
    string CompletionText,
    string CompletedText,
    bool IsOverall);

/// <summary>
/// One stacked bar of the unlocks-per-month chart: per-platform segment heights
/// (Steam sits at the bottom, then Xbox, then PlayStation) plus a breakdown tooltip.
/// </summary>
public sealed record MonthBarViewModel(
    string Label, int Count, double SteamHeight, double XboxHeight, double PsnHeight, string ToolTip)
{
    public string CountText => Count > 0 ? Count.ToString("N0") : "";
}

/// <summary>One Accounts-block line: the platform logo and the summary text.</summary>
public sealed record AccountLineViewModel(string LogoSource, string Text);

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
        ["All platforms", "Steam", "Xbox", "PlayStation"];

    [ObservableProperty]
    private string selectedPlatformFilter = "All platforms";

    partial void OnSelectedPlatformFilterChanged(string value) => _ = RefreshAsync();

    [ObservableProperty]
    private bool hasData;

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
        if (reconfigured) ReconfigureRefresh = RefreshAsync();
    }

    /// <summary>
    /// The repaint the latest re-configure fired; null until one runs. Fire-and-forget for the
    /// app, awaitable for the checks — polling a collection instead would race the refresh's own
    /// completion (the 0.46.10 lesson: a wall-clock race in the check itself).
    /// </summary>
    public Task? ReconfigureRefresh { get; private set; }

    public async Task RefreshAsync()
    {
        if (_cache is null || _loading) return;
        _loading = true;
        try
        {
            var cache = _cache;
            // The scope filter simply blanks the excluded platforms' account ids —
            // every query already treats a null account as "no rows".
            var filter = SelectedPlatformFilter;
            var all = filter == "All platforms";
            var steam = all || filter == "Steam" ? _settings.SteamId64 : null;
            var xbox = all || filter == "Xbox" ? _settings.XboxXuid : null;
            var psn = all || filter == "PlayStation" ? _settings.PsnAccountId : null;
            var stats = await Task.Run(() => cache.GetPlatformStats(steam, xbox, psn));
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
            var monthly = await Task.Run(() => cache.GetMonthlyUnlockCounts(steam, xbox, psn));
            // Latest unlocks (owner request, 25 July 2026): the unlock-history feed
            // already merges the in-scope platforms newest-first, so the first page
            // IS the answer — single platform and "All platforms" alike.
            var latest = await Task.Run(() => cache.GetUnlockHistoryFeed(
                steam, xbox, psn, StatsOverview.LatestCount, 0));

            var included = new[]
            {
                (Row: stats[0], Active: steam is { Length: > 0 }),
                (Row: stats[1], Active: xbox is { Length: > 0 }),
                (Row: stats[2], Active: psn is { Length: > 0 }),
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
                TotalRows.Add(new StatsRowViewModel(
                    row.Platform,
                    row.GamesWithAchievements.ToString("N0"),
                    StatsOverview.CompletionText(row.Unlocked, row.Total),
                    row.Completed100.ToString("N0"),
                    IsOverall: false));
            }
            if (all)
            {
                TotalRows.Add(new StatsRowViewModel(
                    "Overall",
                    overallGames.ToString("N0"),
                    StatsOverview.CompletionText(overallUnlocked, overallTotal),
                    overallCompleted.ToString("N0"),
                    IsOverall: true));
            }

            RarestUnlocks.Clear();
            foreach (var entry in rarest)
                RarestUnlocks.Add(new UnlockFeedItemViewModel(entry));

            LatestUnlocks.Clear();
            foreach (var entry in latest)
                LatestUnlocks.Add(new UnlockFeedItemViewModel(entry));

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
                    $"{month.Label} — Steam {month.Steam:N0} · Xbox {month.Xbox:N0} · " +
                    $"PlayStation {month.Psn:N0} (total {month.Count:N0})"));
            }

            AccountSummaries.Clear();
            var names = NamesProvider?.Invoke() ?? ("", "", "");
            if (steam is { Length: > 0 } && names.Steam is { Length: > 0 })
            {
                var s = stats[0];
                AccountSummaries.Add(new AccountLineViewModel("/Assets/platform-steam.png",
                    $"{names.Steam} — {s.Unlocked:N0} achievements across {s.GamesWithAchievements:N0} games"));
            }
            if (xbox is { Length: > 0 } && names.Xbox is { Length: > 0 })
            {
                var x = stats[1];
                AccountSummaries.Add(new AccountLineViewModel("/Assets/platform-xbox.png",
                    $"{names.Xbox} — {AccountGamerscore(x):N0} G · {x.Unlocked:N0} achievements"));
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
                    $"{names.Psn} — trophies: {_settings.PsnPlatinumTrophies ?? p.Platinum ?? 0:N0} Platinum · " +
                    $"{_settings.PsnGoldTrophies ?? p.Gold ?? 0:N0} Gold · " +
                    $"{_settings.PsnSilverTrophies ?? p.Silver ?? 0:N0} Silver · " +
                    $"{_settings.PsnBronzeTrophies ?? p.Bronze ?? 0:N0} Bronze{level}"));
            }

            HasData = TotalRows.Count > 0;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current.WriteException("App", "Stats.Refresh", ex, severity: "Warning");
        }
        finally
        {
            _loading = false;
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
