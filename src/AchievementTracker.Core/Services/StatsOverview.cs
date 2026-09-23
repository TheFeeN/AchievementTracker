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
/// platform so the stacked bars can colour each platform's share. RPCS3 is the fourth
/// share (0.55.23), defaulted so the older three-platform construction still reads.
/// </summary>
public sealed record MonthlyUnlocks(int Year, int Month, int Steam, int Xbox, int Psn, int Rpcs3 = 0)
{
    public int Count => Steam + Xbox + Psn + Rpcs3;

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

    /// <summary>
    /// The unlocked-over-total counts for a totals row. Until 0.54.28 this string also
    /// carried the percentage in brackets; the owner's request of 31 August 2026 promoted
    /// that figure to its own Account completion column, so the counts stand alone here.
    /// </summary>
    public static string UnlockedText(int unlocked, int total) =>
        total > 0
            ? string.Create(CultureInfo.CurrentCulture, $"{unlocked:N0} / {total:N0}")
            : "-";

    /// <summary>Account completion as a 0-100 figure for the bar; 0 when nothing is known.</summary>
    public static double CompletionPercent(int unlocked, int total) =>
        total > 0 ? Math.Clamp(100.0 * unlocked / total, 0, 100) : 0;

    /// <summary>
    /// Account completion to two decimals, the precision PSNProfiles shows (owner pick,
    /// 5 September 2026: "Two, like PSNProfiles"); empty when nothing is known, so the
    /// column stays blank rather than claiming 0%.
    /// </summary>
    public static string CompletionPercentText(int unlocked, int total) =>
        total > 0
            ? string.Create(CultureInfo.CurrentCulture, $"{CompletionPercent(unlocked, total):0.00}%")
            : "";

    /// <summary>The whole percent the next unlocks reach: 34 for anything from 33.00% to 33.99%.</summary>
    public static int NextWholePercent(int unlocked, int total) =>
        total <= 0 ? 0 : (int)(100L * unlocked / total) + 1;

    /// <summary>
    /// How many more unlocks lift the account to the next whole percent, the figure
    /// TrueAchievements puts in its hover ("44 more achievements required to reach 41%").
    /// Integer arithmetic throughout, so an account sitting exactly on a whole percent is
    /// told about the NEXT one rather than zero. Zero only when nothing is known or
    /// everything is already unlocked.
    /// </summary>
    public static int UnlocksToNextWholePercent(int unlocked, int total)
    {
        if (total <= 0 || unlocked >= total) return 0;
        var target = NextWholePercent(unlocked, total);
        var needed = (int)((target * (long)total + 99) / 100) - unlocked;
        return Math.Max(needed, 1);
    }

    /// <summary>
    /// The hover on a totals row's Account completion cell, and on that cell alone (owner,
    /// 5 September 2026: someone hovering Games and getting this "may get confused"). Null
    /// when nothing is known. <paramref name="platform"/> is empty for the Overall row, whose
    /// <paramref name="noun"/> is then "achievements and trophies".
    /// </summary>
    public static string? CompletionToolTip(int unlocked, int total, string platform, string noun)
    {
        if (total <= 0) return null;
        var subject = platform.Length > 0 ? $"{platform} {noun}" : noun;
        var sentence = $"{CompletionPercentText(unlocked, total)} of your {subject} are unlocked.";
        var more = UnlocksToNextWholePercent(unlocked, total);
        if (more == 0) return sentence;
        var verb = more == 1 ? "reaches" : "reach";
        return string.Create(CultureInfo.CurrentCulture,
            $"{sentence} {more:N0} more {verb} {NextWholePercent(unlocked, total)}%.");
    }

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
