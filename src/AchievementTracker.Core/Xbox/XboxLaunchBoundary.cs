using System.Globalization;

namespace AchievementTracker.Core.Xbox;

/// <summary>
/// The Xbox launch/post-launch split (DLC separation Phase 2,
/// docs/DLC-SEPARATION-PLAN.md). Xbox certification requires a modern title to
/// ship with exactly 1,000 G, and post-launch achievements append with higher
/// ids — so an EXACT cumulative-1,000 crossing in id order marks the launch
/// set. Probe-validated 30 July 2026 on the owner's cached library: 10 of 11
/// splittable titles had the exact boundary at a semantically correct place
/// (Fallout 4 → Automatron, Destiny → The Taken King, Starfield → Shattered
/// Space); the 11th (Gears of War: Reloaded, no exact crossing) is exactly why
/// anything inexact returns null. The split is LAUNCH vs POST-LAUNCH — free
/// title updates land in the same bucket as paid DLC, so the label must say
/// "Added after launch", never "DLC" (per-achievement DLC linkage does not
/// exist on Xbox: productId/groupIds/titleAssociations are all title-uniform,
/// probe-refuted the same day — do not go looking again).
/// </summary>
public static class XboxLaunchBoundary
{
    public const string BaseLabel = "Base game";
    public const string PostLaunchLabel = "Added after launch";

    /// <summary>
    /// The ids of the launch set, or null when no honest split exists — total
    /// at or under 1,000 G (nothing to split), no EXACT crossing, any
    /// non-numeric id, or an Xbox 360 title (retail launched at 1,000 but
    /// arcade at 200, so the rule is ambiguous there). Null renders flat.
    /// </summary>
    public static IReadOnlySet<string>? LaunchSet(IReadOnlyList<XboxAchievementDef> defs)
    {
        if (defs.Count < 2) return null;
        var ordered = new List<(long NumericId, string Id, int Gamerscore)>(defs.Count);
        foreach (var def in defs)
        {
            if (def.Scid.Equals("x360", StringComparison.OrdinalIgnoreCase)) return null;
            if (!long.TryParse(def.Id, NumberStyles.None, CultureInfo.InvariantCulture,
                    out var numericId))
                return null;
            ordered.Add((numericId, def.Id, def.Gamerscore));
        }
        ordered.Sort(static (a, b) => a.NumericId.CompareTo(b.NumericId));

        var cumulative = 0;
        for (var i = 0; i < ordered.Count; i++)
        {
            cumulative += ordered[i].Gamerscore;
            if (cumulative > 1000) return null;   // no exact boundary — stay flat
            if (cumulative < 1000) continue;
            // Exact crossing. Trailing 0 G rows at the boundary index belong to
            // whichever side their id says; a launch-complete title (nothing
            // after the boundary) has nothing to split.
            if (i == ordered.Count - 1) return null;
            var launch = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var j = 0; j <= i; j++) launch.Add(ordered[j].Id);
            return launch;
        }
        return null; // total under 1,000 G
    }
}
