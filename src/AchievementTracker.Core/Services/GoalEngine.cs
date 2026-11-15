using System.Globalization;
using AchievementTracker.Core.Models;
using AchievementTracker.Core.Psn;
using AchievementTracker.Core.Storage;
using AchievementTracker.Core.Xbox;

namespace AchievementTracker.Core.Services;

/// <summary>
/// Account-level metric inputs for score-target goals, taken from the same
/// settings values the Stats Accounts block prefers (service-reported numbers;
/// the library-derived sums undercount when title history is incomplete). Null
/// falls back to the cache aggregate, mirroring the Accounts line exactly.
/// </summary>
public sealed record GoalMetricValues(
    long? Gamerscore, long? Platinum, long? Gold, long? Silver, long? Bronze);

/// <summary>One evaluated goal, ready for display.</summary>
public sealed record GoalCard(
    GoalRecord Goal,
    long Current,
    long Target,
    double Fraction,
    bool IsComplete,
    long? CompletedAtUnix,
    string ProgressLine,
    string StatusLine);

/// <summary>
/// The pure math and wording of the hunting-goal templates (the v12 pair,
/// docs/V12-FLAGS-GOALS-PLAN.md). No I/O so the checks drive it directly.
/// </summary>
public static class GoalProgress
{
    /// <summary>
    /// Complete-game: honest totals only. An inexact total (the Xbox lower
    /// bound) refuses completion the same way the row's ✔ does, and flags
    /// never shrink the target — "effectively complete" is a row courtesy,
    /// not a goal result.
    /// </summary>
    public static (long Current, long Target, bool Complete) CompleteGame(
        int unlocked, int total, bool totalIsExact) =>
        (unlocked, total, total > 0 && unlocked >= total && totalIsExact);

    public static (long Current, long Target, bool Complete) ScoreTarget(
        long current, long target) =>
        (current, target, target > 0 && current >= target);

    public static (long Current, long Target, bool Complete) FinishPinned(
        int unlockedItems, int snapshotSize) =>
        (unlockedItems, snapshotSize, snapshotSize > 0 && unlockedItems >= snapshotSize);

    public static double Fraction(long current, long target) =>
        target > 0 ? Math.Clamp((double)current / target, 0, 1) : 0;

    /// <summary>
    /// The card's status text. Deadlines are soft by owner decision: passing
    /// one quietly reads "Ended", never a warning, and completing after the
    /// deadline still reads completed.
    /// </summary>
    public static string StatusLine(
        bool complete, long? completedAtUnix, long? deadlineUnix, DateTimeOffset now)
    {
        if (complete)
        {
            var at = completedAtUnix is { } stamp
                ? DateTimeOffset.FromUnixTimeSeconds(stamp)
                : now;
            return $"✓ Completed {at.ToLocalTime():d MMM yyyy}";
        }
        if (deadlineUnix is { } deadline)
        {
            var date = DateTimeOffset.FromUnixTimeSeconds(deadline).ToLocalTime();
            return now.ToUnixTimeSeconds() > deadline
                ? $"Ended {date:d MMM yyyy}"
                : $"By {date:d MMM yyyy}";
        }
        return "";
    }

    /// <summary>Progress wording per template; PlayStation goals say trophies.</summary>
    public static string ProgressLine(GoalRecord goal, long current, long target)
    {
        var percent = target > 0
            ? string.Create(CultureInfo.InvariantCulture, $" ({Fraction(current, target) * 100:0}%)")
            : "";
        return goal.Kind switch
        {
            GoalKind.CompleteGame => GoalPlatforms.SaysTrophy(goal.Platform)
                ? $"{current:N0} / {target:N0} trophies{percent}"
                : $"{current:N0} / {target:N0} achievements{percent}",
            GoalKind.FinishPinned => $"{current:N0} / {target:N0} pinned{percent}",
            _ => goal.Metric switch
            {
                GoalMetrics.Gamerscore => $"{current:N0} / {target:N0} G{percent}",
                GoalMetrics.TrophiesPlatinum => $"{current:N0} / {target:N0} platinums{percent}",
                _ => $"{current:N0} / {target:N0} trophies{percent}",
            },
        };
    }
}

/// <summary>
/// Evaluates every stored goal against the cache and stamps first-observed
/// completions (stamp-once — the storage layer refuses to move or clear an
/// existing stamp, so later data regression never un-completes a goal; the
/// stamped goal keeps displaying complete).
/// </summary>
public static class GoalEvaluator
{
    /// <param name="rpcs3Account">The RPCS3 profile (0.55.23), the account key its rows carry;
    /// null when RPCS3 is not set up, and then its goals evaluate to nothing, like any other
    /// platform whose account is absent.</param>
    public static IReadOnlyList<GoalCard> Evaluate(
        CacheDb cache,
        string? steamAccount, string? xboxAccount, string? psnAccount,
        GoalMetricValues metrics,
        DateTimeOffset now,
        string? rpcs3Account = null)
    {
        var goals = cache.GetGoals();
        if (goals.Count == 0) return [];

        // Lazy per-platform data: fetched once, only when a goal needs it.
        IReadOnlyDictionary<uint, SteamGameSyncInfo>? steamCounts = null;
        Dictionary<string, XboxGame>? xboxGames = null;
        Dictionary<string, PsnGame>? psnGames = null;
        Dictionary<string, Rpcs3.Rpcs3Game>? rpcs3Games = null;

        var cards = new List<GoalCard>(goals.Count);
        foreach (var goal in goals)
        {
            // Code review STO-22, owner decision D22 (A): a goal set for a different account of
            // its platform is hidden (never evaluated against another account, never stamped by
            // it) and comes back on switching back. A platform with no account set up keeps
            // showing its goals as before.
            var currentAccount = goal.Platform switch
            {
                GoalPlatforms.Steam => steamAccount,
                GoalPlatforms.Xbox => xboxAccount,
                GoalPlatforms.Rpcs3 => rpcs3Account,
                _ => psnAccount,
            };
            if (!BelongsTo(goal, currentAccount)) continue;

            long current = 0;
            long target = 0;
            var complete = false;
            switch (goal.Kind)
            {
                case GoalKind.CompleteGame when goal.GameKey is { } gameKey:
                    switch (goal.Platform)
                    {
                        case GoalPlatforms.Steam when steamAccount is not null &&
                            uint.TryParse(gameKey, NumberStyles.None, CultureInfo.InvariantCulture, out var appId):
                            steamCounts ??= cache.GetGameSyncInfo(steamAccount);
                            if (steamCounts.TryGetValue(appId, out var sc) && sc.Total is { } total)
                            {
                                // 0.55.104: Steam's rule, the counted pair when set data exists.
                                (current, target, complete) = sc.CountedTotal is > 0 && sc.CountedUnlocked is { } cu
                                    ? GoalProgress.CompleteGame(cu, sc.CountedTotal.Value, totalIsExact: true)
                                    : GoalProgress.CompleteGame(sc.Unlocked, total, totalIsExact: true);
                            }
                            break;
                        case GoalPlatforms.Xbox when xboxAccount is not null:
                            xboxGames ??= cache.GetXboxGames(xboxAccount)
                                .ToDictionary(g => g.TitleId, StringComparer.OrdinalIgnoreCase);
                            if (xboxGames.TryGetValue(gameKey, out var xg))
                                (current, target, complete) = GoalProgress.CompleteGame(xg.AchUnlocked, xg.AchTotal, xg.DefsComplete);
                            break;
                        case GoalPlatforms.Psn when psnAccount is not null:
                            psnGames ??= cache.GetPsnGames(psnAccount)
                                .ToDictionary(g => g.NpCommunicationId, StringComparer.OrdinalIgnoreCase);
                            if (psnGames.TryGetValue(gameKey, out var pg))
                                (current, target, complete) = GoalProgress.CompleteGame(pg.Earned.Total, pg.Defined.Total, totalIsExact: true);
                            break;
                        case GoalPlatforms.Rpcs3 when rpcs3Account is not null:
                            rpcs3Games ??= cache.GetRpcs3Games(rpcs3Account)
                                .ToDictionary(g => g.NpCommId, StringComparer.OrdinalIgnoreCase);
                            if (rpcs3Games.TryGetValue(gameKey, out var rg))
                                (current, target, complete) = GoalProgress.CompleteGame(rg.Earned.Total, rg.Defined.Total, totalIsExact: true);
                            break;
                    }
                    break;

                case GoalKind.ScoreTarget when goal.Target is { } scoreTarget:
                    (current, target, complete) = GoalProgress.ScoreTarget(
                        CurrentMetricValue(cache, steamAccount, xboxAccount, psnAccount,
                            metrics, goal.Metric ?? GoalMetrics.TrophiesTotal),
                        scoreTarget);
                    break;

                case GoalKind.FinishPinned when goal.GameKey is { } pinnedKey:
                    var account = goal.Platform switch
                    {
                        GoalPlatforms.Steam => steamAccount,
                        GoalPlatforms.Xbox => xboxAccount,
                        GoalPlatforms.Rpcs3 => rpcs3Account,
                        _ => psnAccount,
                    };
                    if (account is not null)
                    {
                        var items = cache.GetGoalItems(goal.Id);
                        var unlockedKeys = cache.GetUnlockedItemKeys(goal.Platform, account, pinnedKey);
                        (current, target, complete) = GoalProgress.FinishPinned(
                            items.Count(unlockedKeys.Contains), items.Count);
                    }
                    break;
            }

            var completedAt = goal.CompletedAtUnix;
            if (complete && completedAt is null && cache.MarkGoalCompleted(goal.Id, now))
                completedAt = now.ToUnixTimeSeconds();
            var displayComplete = complete || completedAt is not null;

            cards.Add(new GoalCard(
                goal, current, target,
                GoalProgress.Fraction(current, target),
                displayComplete, completedAt,
                GoalProgress.ProgressLine(goal, current, target),
                GoalProgress.StatusLine(displayComplete, completedAt, goal.DeadlineUnix, now)));
        }
        return cards;
    }

    /// <summary>
    /// Whether a goal is shown for the platform's current account (STO-22 / D22): yes when no
    /// account is set up now, or the goal stores none, or the two are the same account.
    /// </summary>
    public static bool BelongsTo(GoalRecord goal, string? currentAccount)
    {
        ArgumentNullException.ThrowIfNull(goal);
        return string.IsNullOrEmpty(currentAccount) || string.IsNullOrEmpty(goal.AccountId)
            || string.Equals(goal.AccountId, currentAccount, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The current value of a score metric — the goal dialog uses this for the
    /// creation-time baseline so the card can show progress since the goal was set.
    /// </summary>
    public static long CurrentMetricValue(
        CacheDb cache, string? steamAccount, string? xboxAccount, string? psnAccount,
        GoalMetricValues metrics, string metric)
    {
        IReadOnlyList<PlatformStats>? stats = null;
        switch (metric)
        {
            case GoalMetrics.Gamerscore:
                if (metrics.Gamerscore is { } gamerscore) return gamerscore;
                stats = cache.GetPlatformStats(steamAccount, xboxAccount, psnAccount);
                return stats[1].GamerscoreEarned ?? 0;
            case GoalMetrics.TrophiesPlatinum:
                if (metrics.Platinum is { } platinum) return platinum;
                stats = cache.GetPlatformStats(steamAccount, xboxAccount, psnAccount);
                return stats[2].Platinum ?? 0;
            default:
                if (metrics is not { Platinum: not null, Gold: not null, Silver: not null, Bronze: not null })
                    stats = cache.GetPlatformStats(steamAccount, xboxAccount, psnAccount);
                var psnRow = stats?[2];
                return (metrics.Platinum ?? psnRow?.Platinum ?? 0)
                    + (metrics.Gold ?? psnRow?.Gold ?? 0)
                    + (metrics.Silver ?? psnRow?.Silver ?? 0)
                    + (metrics.Bronze ?? psnRow?.Bronze ?? 0);
        }
    }
}
