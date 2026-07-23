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
    string ExtraText,
    bool IsOverall);

/// <summary>One bar of the unlocks-per-month chart.</summary>
public sealed record MonthBarViewModel(string Label, int Count, double BarHeight)
{
    public string CountText => Count > 0 ? Count.ToString("N0") : "";
}

/// <summary>
/// Drives the Stats tab: cache-only aggregates recomputed each time the tab is
/// selected (a handful of SQL aggregate reads, run off the dispatcher). Account
/// display names come from the owning view models via <see cref="NamesProvider"/>.
/// </summary>
public sealed partial class StatsViewModel : ObservableObject
{
    private const double MaxBarHeight = 110;

    private CacheDb? _cache;
    private AppSettings _settings = new();
    private bool _loading;

    /// <summary>Supplies (Steam persona, Xbox gamertag, PSN online id) at refresh time.</summary>
    public Func<(string Steam, string Xbox, string Psn)>? NamesProvider { get; set; }

    public ObservableCollection<StatsRowViewModel> TotalRows { get; } = [];
    public ObservableCollection<UnlockFeedItemViewModel> RarestUnlocks { get; } = [];
    public ObservableCollection<MonthBarViewModel> Months { get; } = [];
    public ObservableCollection<string> AccountSummaries { get; } = [];

    [ObservableProperty]
    private bool hasData;

    public void Configure(AppSettings settings, CacheDb cache)
    {
        _settings = settings;
        _cache = cache;
    }

    public async Task RefreshAsync()
    {
        if (_cache is null || _loading) return;
        _loading = true;
        try
        {
            var cache = _cache;
            var steam = _settings.SteamId64;
            var xbox = _settings.XboxXuid;
            var psn = _settings.PsnAccountId;
            var stats = await Task.Run(() => cache.GetPlatformStats(steam, xbox, psn));
            var rarest = await Task.Run(() => cache.GetRarestUnlocks(
                steam, xbox, psn, StatsOverview.RarestCount));
            var monthly = await Task.Run(() => cache.GetMonthlyUnlockCounts(steam, xbox, psn));

            TotalRows.Clear();
            var overallGames = 0;
            var overallUnlocked = 0;
            var overallTotal = 0;
            var overallCompleted = 0;
            foreach (var row in stats)
            {
                overallGames += row.GamesWithAchievements;
                overallUnlocked += row.Unlocked;
                overallTotal += row.Total;
                overallCompleted += row.Completed100;
                TotalRows.Add(new StatsRowViewModel(
                    row.Platform,
                    row.GamesWithAchievements.ToString("N0"),
                    StatsOverview.CompletionText(row.Unlocked, row.Total),
                    row.Completed100.ToString("N0"),
                    ExtraText(row),
                    IsOverall: false));
            }
            TotalRows.Add(new StatsRowViewModel(
                "Overall",
                overallGames.ToString("N0"),
                StatsOverview.CompletionText(overallUnlocked, overallTotal),
                overallCompleted.ToString("N0"),
                "",
                IsOverall: true));

            RarestUnlocks.Clear();
            foreach (var entry in rarest)
                RarestUnlocks.Add(new UnlockFeedItemViewModel(entry));

            Months.Clear();
            var filled = StatsOverview.FillMonths(
                monthly, DateTimeOffset.Now, StatsOverview.ChartMonths);
            var max = Math.Max(1, filled.Max(m => m.Count));
            foreach (var month in filled)
            {
                var height = month.Count == 0 ? 0 : Math.Max(3, MaxBarHeight * month.Count / max);
                Months.Add(new MonthBarViewModel(month.Label, month.Count, height));
            }

            AccountSummaries.Clear();
            var names = NamesProvider?.Invoke() ?? ("", "", "");
            if (names.Steam is { Length: > 0 })
            {
                var s = stats[0];
                AccountSummaries.Add(
                    $"S  {names.Steam} — {s.Unlocked:N0} achievements across {s.GamesWithAchievements:N0} games");
            }
            if (names.Xbox is { Length: > 0 })
            {
                var x = stats[1];
                AccountSummaries.Add(
                    $"X  {names.Xbox} — {x.GamerscoreEarned ?? 0:N0} G · {x.Unlocked:N0} achievements");
            }
            if (names.Psn is { Length: > 0 })
            {
                var p = stats[2];
                AccountSummaries.Add(
                    $"P  {names.Psn} — trophies: {p.Platinum ?? 0:N0} platinum · {p.Gold ?? 0:N0} gold · " +
                    $"{p.Silver ?? 0:N0} silver · {p.Bronze ?? 0:N0} bronze");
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

    private static string ExtraText(PlatformStats row)
    {
        if (row.GamerscoreEarned is { } score) return $"{score:N0} G";
        if (row.Platinum is not null)
        {
            return $"{row.Platinum:N0} P · {row.Gold:N0} G · {row.Silver:N0} S · {row.Bronze:N0} B";
        }
        return "";
    }
}
