using System.Globalization;

namespace AchievementTracker.Core.Services;

/// <summary>
/// One platform's aggregate row for the Stats tab, computed entirely from the local
/// cache. Achievement counts cover only games whose totals the cache actually knows
/// (Steam/Xbox rows with a known positive total; PlayStation defined-trophy counts) —
/// unknown games are excluded rather than guessed. Nullable fields follow the shared
/// rule: null means the platform has no such concept.
/// </summary>
public sealed record PlatformStats(
    string Platform,
    int GamesWithAchievements,
    int Unlocked,
    int Total,
    int Completed100,
    long? GamerscoreEarned,
    int? Bronze,
    int? Silver,
    int? Gold,
    int? Platinum);

/// <summary>
/// A calendar month's unlock counts for the unlocks-over-time chart, split per
/// platform so the stacked bars can colour each platform's share.
/// </summary>
public sealed record MonthlyUnlocks(int Year, int Month, int Steam, int Xbox, int Psn)
{
    public int Count => Steam + Xbox + Psn;

    public string Label => new DateTime(Year, Month, 1)
        .ToString("MMM yy", CultureInfo.CurrentCulture);
}

/// <summary>UI-free presentation rules for the Stats tab, pinned by the runner.</summary>
public static class StatsOverview
{
    /// <summary>Months shown in the unlocks-over-time chart (newest at the right).</summary>
    public const int ChartMonths = 12;

    /// <summary>Rows in the rarest-unlocks showcase for a single-platform view.</summary>
    public const int RarestCount = 10;

    /// <summary>Rows in the latest-unlocks block (owner request, 25 July 2026):
    /// the newest dated unlocks, merged across the platforms in scope.</summary>
    public const int LatestCount = 10;

    /// <summary>
    /// Rows contributed per platform in the "All platforms" rarest showcase. A single
    /// merged top-10 tends to be monopolised by one platform's rarity scale
    /// (owner-observed: ten Xbox DOOM rows), so each platform shows its own rarest few.
    /// </summary>
    public const int RarestPerPlatform = 3;

    public static string CompletionText(int unlocked, int total) =>
        total > 0
            ? string.Create(CultureInfo.CurrentCulture, $"{unlocked:N0} / {total:N0} ({100.0 * unlocked / total:0.#}%)")
            : "—";

    /// <summary>
    /// Fills the gaps SQL grouping cannot: a continuous run of the last
    /// <paramref name="months"/> calendar months ending at <paramref name="now"/>,
    /// zero-counted where no unlocks happened.
    /// </summary>
    public static IReadOnlyList<MonthlyUnlocks> FillMonths(
        IReadOnlyList<MonthlyUnlocks> counts, DateTimeOffset now, int months)
    {
        var byKey = counts.ToDictionary(c => (c.Year, c.Month), c => c);
        var results = new List<MonthlyUnlocks>(months);
        var local = now.ToLocalTime();
        var cursor = new DateTime(local.Year, local.Month, 1).AddMonths(-(months - 1));
        for (var i = 0; i < months; i++)
        {
            results.Add(byKey.GetValueOrDefault((cursor.Year, cursor.Month))
                ?? new MonthlyUnlocks(cursor.Year, cursor.Month, 0, 0, 0));
            cursor = cursor.AddMonths(1);
        }
        return results;
    }
}
