namespace AchievementTracker.Core.Models;

/// <summary>
/// A dated batch of achievements observed arriving together for one title —
/// the TrueAchievements mechanism at single-user scale (DLC separation Phase 3,
/// docs/DLC-SEPARATION-PLAN.md). Batches are created only at the defs-merge
/// sink in CacheDb, only for a title the cache already knew (first-ever defs
/// are baseline seeding), and only from a COMPLETE response — a degraded
/// partial must never invent content history.
/// </summary>
public sealed record ContentBatch(
    long BatchId,
    string Label,             // default "Title Update N" until the owner renames it
    string Source,            // launch-split | delta | psn-import | manual
    DateTimeOffset ObservedAt)
{
    /// <summary>Header text: the label plus the observed date, e.g.
    /// "Title Update 1 · added 30 Jul 2026".</summary>
    public string DisplayLabel =>
        $"{Label} · added {ObservedAt.ToLocalTime():d MMM yyyy}";
}
