namespace AchievementTracker.Core.Xbox;

/// <summary>
/// Plans a monotonic library-row Gamerscore repair from the achievement snapshot already loaded
/// for a title. The returned totals are candidates for a raise-only UI/cache update; a partial
/// snapshot can never request a lower value.
/// </summary>
public static class XboxGamerscoreRepairPlanner
{
    public readonly record struct Totals(int Earned, int Total);

    /// <summary>
    /// Returns achievement-derived totals only when at least one would raise the stored row.
    /// </summary>
    public static Totals? PlanRaise(int currentEarned, int currentTotal, XboxSnapshot snapshot)
    {
        if (snapshot.Defs.Count == 0) return null;

        var earned = 0;
        var total = 0;
        foreach (var def in snapshot.Defs)
        {
            total += def.Gamerscore;
            snapshot.PlayerState.TryGetValue($"{def.Scid}:{def.Id}", out var state);
            if (state?.Unlocked == true) earned += def.Gamerscore;
        }

        return earned > currentEarned || total > currentTotal
            ? new Totals(earned, total)
            : null;
    }
}
