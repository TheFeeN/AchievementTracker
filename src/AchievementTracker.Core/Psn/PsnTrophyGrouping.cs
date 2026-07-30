using System.Globalization;

namespace AchievementTracker.Core.Psn;

/// <summary>
/// Pure decisions for the DLC-separated trophy structure (Phase 1,
/// docs/DLC-SEPARATION-PLAN.md). All policy lives here so it is checkable
/// without a view model; the PlayStation view model only consumes verdicts.
/// The fail-safe throughout: anything uncertain renders FLAT, exactly as the
/// list renders today.
/// </summary>
public static class PsnTrophyGrouping
{
    public const string DefaultGroupId = "default";

    /// <summary>
    /// A title renders grouped only when every definition carries a group id
    /// (a null means the cache predates v10 — mixed knowledge renders flat
    /// until a re-fetch heals it) and there are at least two distinct groups
    /// (a base-only title must look exactly as it always has, headerless).
    /// </summary>
    public static bool ShouldGroup(IReadOnlyList<PsnTrophyDef> defs)
    {
        if (defs.Count == 0) return false;
        string? first = null;
        var distinct = false;
        foreach (var def in defs)
        {
            if (string.IsNullOrEmpty(def.GroupId)) return false;
            first ??= def.GroupId;
            if (!def.GroupId.Equals(first, StringComparison.OrdinalIgnoreCase)) distinct = true;
        }
        return distinct;
    }

    /// <summary>
    /// True when the defs name a non-default group the cache holds no metadata
    /// for — the one condition that spends the lazy +1 group-names request
    /// (owner decision A). A title whose groups are all cached never re-spends
    /// it, and a NEW group appearing later (fresh DLC) re-arms it once.
    /// </summary>
    public static bool NeedsGroupFetch(
        IReadOnlyList<PsnTrophyDef> defs, IEnumerable<string> cachedGroupIds)
    {
        var cached = new HashSet<string>(cachedGroupIds, StringComparer.OrdinalIgnoreCase);
        foreach (var def in defs)
        {
            if (def.GroupId is not { Length: > 0 } id) continue;
            if (id.Equals(DefaultGroupId, StringComparison.OrdinalIgnoreCase)) continue;
            if (!cached.Contains(id)) return true;
        }
        return false;
    }

    /// <summary>
    /// True when a CACHED snapshot predates the v10 group storage entirely
    /// (every def groupless) — the one shape worth one self-healing live
    /// re-fetch on open, because it cannot say whether the title has DLC
    /// groups at all. Owner-reported 30 July 2026: legacy titles rendering
    /// flat until a manual Refresh read as "not working". A mixed or fully
    /// grouped snapshot never heals — it already carries its answer.
    /// </summary>
    public static bool NeedsGroupHeal(IReadOnlyList<PsnTrophyDef> defs)
    {
        if (defs.Count == 0) return false;
        foreach (var def in defs)
        {
            if (!string.IsNullOrEmpty(def.GroupId)) return false;
        }
        return true;
    }

    /// <summary>
    /// Group sort order: base first, then Sony's numeric group order. An
    /// unparseable id sinks to the end rather than guessing a position.
    /// </summary>
    public static int Rank(string? groupId) =>
        groupId is null || groupId.Equals(DefaultGroupId, StringComparison.OrdinalIgnoreCase) ? 0
        : int.TryParse(groupId, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n
        : int.MaxValue;

    /// <summary>
    /// Header text: "Base game" for the default group, Sony's cached group name
    /// when known, else a generic numbered label — never an invented name.
    /// </summary>
    public static string Label(
        string? groupId, IReadOnlyDictionary<string, PsnTrophyGroup> groups)
    {
        if (groupId is null || groupId.Equals(DefaultGroupId, StringComparison.OrdinalIgnoreCase))
            return "Base game";
        if (groups.TryGetValue(groupId, out var group) &&
            !string.IsNullOrWhiteSpace(group.Name))
            return group.Name;
        return int.TryParse(groupId, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            ? $"DLC {n}"
            : groupId;
    }
}
