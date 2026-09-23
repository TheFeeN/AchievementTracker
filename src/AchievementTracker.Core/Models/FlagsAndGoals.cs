namespace AchievementTracker.Core.Models;

/// <summary>
/// The fixed owner-authored achievement/trophy flag set (v12 pair, owner-approved
/// 31 July 2026; docs/V12-FLAGS-GOALS-PLAN.md). The set stays closed, but the
/// owner reopened the vocabulary on 31 August 2026 for the tag-filter feature:
/// Campaign, Multiplayer and the previously-declined Missable joined. Campaign
/// is an explicit tag by his decision — untagged does NOT mean campaign. Flags
/// survive an unlock (his reversal, same day: a tag stays useful when a friend
/// asks how an achievement is earned). Free-text notes remain a later follow-up.
/// The storage layer enforces membership because the flag column carries no
/// CHECK constraint (the content_batches.source precedent).
/// </summary>
public static class AchievementFlags
{
    public const string Unobtainable = "unobtainable";
    public const string Coop = "coop";
    public const string Glitched = "glitched";
    public const string Campaign = "campaign";
    public const string Multiplayer = "multiplayer";
    public const string Missable = "missable";

    public static readonly IReadOnlyList<string> All =
        [Unobtainable, Coop, Glitched, Campaign, Multiplayer, Missable];

    public static bool IsKnown(string flag) =>
        flag is Unobtainable or Coop or Glitched or Campaign or Multiplayer or Missable;
}

/// <summary>
/// The row-level "effectively complete" courtesy (owner-approved wording and
/// scope, 31 July 2026): when EVERY locked achievement of a game is flagged
/// unobtainable, the game row's count line appends
/// " · N unobtainable, effectively complete". Display-only by owner decision —
/// completion ticks, sort buckets, celebrations, and Stats never read it, so
/// Stats stays strictly honest.
/// </summary>
public static class EffectivelyComplete
{
    public static string Suffix(int unlocked, int total, int unobtainableLocked)
    {
        var locked = total - unlocked;
        return total > 0 && locked > 0 && unobtainableLocked >= locked
            ? $" · {locked} unobtainable, effectively complete"
            : "";
    }
}

/// <summary>The v1 hunting-goal templates (N-unlocks-in-a-month was not selected).</summary>
public enum GoalKind
{
    /// <summary>Reach 100% on one game (honest totals — flags never shrink the target).</summary>
    CompleteGame,

    /// <summary>Reach an absolute account-level metric value (see <see cref="GoalMetrics"/>).</summary>
    ScoreTarget,

    /// <summary>Finish the achievements pinned in one game when the goal was created.</summary>
    FinishPinned,
}

/// <summary>Storage ids for <see cref="GoalKind.ScoreTarget"/> metrics.</summary>
public static class GoalMetrics
{
    public const string Gamerscore = "gamerscore";
    public const string TrophiesTotal = "trophies-total";
    public const string TrophiesPlatinum = "trophies-platinum";

    public static bool IsKnown(string metric) =>
        metric is Gamerscore or TrophiesTotal or TrophiesPlatinum;
}

/// <summary>Storage ids for the platform a goal belongs to.</summary>
public static class GoalPlatforms
{
    public const string Steam = "steam";
    public const string Xbox = "xbox";
    public const string Psn = "psn";

    /// <summary>RPCS3 (0.55.23): its account id is the profile folder, and its goals are the
    /// two game-based kinds only, since it has no account-level trophy count to target.</summary>
    public const string Rpcs3 = "rpcs3";

    public static bool IsKnown(string platform) =>
        platform is Steam or Xbox or Psn or Rpcs3;

    /// <summary>The platforms whose goals count trophies rather than achievements.</summary>
    public static bool SaysTrophy(string platform) => platform is Psn or Rpcs3;
}

/// <summary>
/// One persisted hunting goal. GameKey is the platform's game identity
/// (app_id / title_id / np_comm_id) for the game-scoped kinds and null for
/// score targets; Metric/Target/Baseline are score-target-only. Deadlines are
/// soft by owner decision: passing one merely marks the goal "ended", never
/// warns. CompletedAtUnix is stamped once, on first observation, and later
/// data regression never clears it.
/// </summary>
public sealed record GoalRecord(
    long Id,
    GoalKind Kind,
    string Platform,
    string AccountId,
    string? GameKey,
    string? Metric,
    long? Target,
    long? Baseline,
    string Title,
    long CreatedAtUnix,
    long? DeadlineUnix,
    long? CompletedAtUnix);
