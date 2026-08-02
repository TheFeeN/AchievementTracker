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
    public static IReadOnlySet<string> CompleteGroups(
        IReadOnlyList<XboxAchievementDef> defs, IReadOnlySet<string> achieved)
    {
        ArgumentNullException.ThrowIfNull(defs);
        ArgumentNullException.ThrowIfNull(achieved);

        var complete = new HashSet<string>(StringComparer.Ordinal);
        if (XboxLaunchBoundary.LaunchSet(defs) is not { } launch) return complete;

        var launchTotal = 0;
        var launchDone = 0;
        var postTotal = 0;
        var postDone = 0;
        foreach (var def in defs)
        {
            var inLaunch = launch.Contains(def.Id);
            var done = achieved.Contains(def.Id);
            if (inLaunch)
            {
                launchTotal++;
                if (done) launchDone++;
            }
            else
            {
                postTotal++;
                if (done) postDone++;
            }
        }

        // An empty bucket is not a completed one — "you finished a group with nothing in it"
        // is exactly the false-fire this card refuses elsewhere.
        if (launchTotal > 0 && launchDone == launchTotal)
            complete.Add(XboxLaunchBoundary.BaseLabel);
        if (postTotal > 0 && postDone == postTotal)
            complete.Add(XboxLaunchBoundary.PostLaunchLabel);
        return complete;
    }
}
