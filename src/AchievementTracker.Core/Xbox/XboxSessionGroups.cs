namespace AchievementTracker.Core.Xbox;

/// <summary>
/// Which of a title's content groups are fully unlocked right now — the input the session
/// recorder diffs to say "you finished the base game in this session" (owner request,
/// 2 August 2026).
/// </summary>
/// <remarks>
/// <para>
/// <b>This rests on a heuristic, and the owner accepted that knowingly.</b> Xbox exposes no
/// per-achievement DLC linkage at all (<c>productId</c>, <c>groupIds</c> and
/// <c>titleAssociations</c> are title-uniform — probe-refuted 30 July 2026), so the only
/// split available is <see cref="XboxLaunchBoundary"/>'s exact-1,000 G launch crossing. It
/// was right for 10 of 11 splittable titles in the owner's library; on the twelfth it would
/// name the wrong boundary. He was told the card would occasionally be wrong and chose the
/// firm wording anyway.
/// </para>
/// <para>
/// The one protection kept is the one that matters: a title with NO honest split returns
/// nothing at all rather than guessing, and a title whose definitions were read incompletely
/// must not be asked — the caller gates on that, because "every achievement in the group is
/// unlocked" is meaningless when the group's membership is only partly known.
/// </para>
/// </remarks>
public static class XboxSessionGroups
{
    /// <summary>
    /// The labels of every group whose achievements are all unlocked. Empty for a title that
    /// does not split, which is the honest answer rather than a fallback.
    /// </summary>
    /// <param name="achieved">Ids currently unlocked, matched case-insensitively.</param>
    /// <param name="namedGroups">
    /// Achievement id → real group name, where one is known: a dated delta batch, an imported
    /// PlayStation DLC name, or the owner's own label. **These BEAT the launch heuristic**
    /// (owner request, 2 August 2026: "I do want per DLC names to apply one exists"), which
    /// mirrors the display's batch-beats-launch-split precedence — and means the card says
    /// "Forsaken complete" rather than "Added after launch complete" whenever it actually
    /// knows the name.
    /// </param>
    public static IReadOnlySet<string> CompleteGroups(
        IReadOnlyList<XboxAchievementDef> defs,
        IReadOnlySet<string> achieved,
        IReadOnlyDictionary<string, string>? namedGroups = null)
    {
        ArgumentNullException.ThrowIfNull(defs);
        ArgumentNullException.ThrowIfNull(achieved);

        var complete = new HashSet<string>(StringComparer.Ordinal);
        var launch = XboxLaunchBoundary.LaunchSet(defs);
        // Nothing to say about a title with neither a real grouping nor an honest split.
        if (launch is null && (namedGroups is null || namedGroups.Count == 0)) return complete;

        var total = new Dictionary<string, int>(StringComparer.Ordinal);
        var done = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var def in defs)
        {
            string? label = null;
            if (namedGroups is not null && namedGroups.TryGetValue(def.Id, out var named))
                label = named;
            else if (launch is not null)
                label = launch.Contains(def.Id) ? XboxLaunchBoundary.BaseLabel : XboxLaunchBoundary.PostLaunchLabel;

            // An achievement with no name and no split belongs to nothing, and must not be
            // swept into a bucket just to give it a home.
            if (label is null) continue;

            total[label] = total.GetValueOrDefault(label) + 1;
            if (achieved.Contains(def.Id)) done[label] = done.GetValueOrDefault(label) + 1;
        }

        foreach (var (label, count) in total)
        {
            // An empty bucket is not a completed one — "you finished a group with nothing in
            // it" is exactly the false-fire this card refuses elsewhere.
            if (count > 0 && done.GetValueOrDefault(label) == count) complete.Add(label);
        }

        return complete;
    }
}
