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
    /// <summary>
    /// When the app had previously checked this game's list before the batch appeared, or null
    /// for batches born before 0.54.42 recorded it and for imports. With
    /// <see cref="ObservedAt"/> it bounds when the rows were added, which is what lets the DLC
    /// sorter name a fresh batch from the store's release dates.
    /// </summary>
    public DateTimeOffset? WindowStart { get; init; }

    /// <summary>
    /// The position the owner gave this group in the sorter (0.54.48, schema v19), or null
    /// when no order was ever chosen; <see cref="Rank"/> is what the panes sort by.
    /// </summary>
    public long? SortRank { get; init; }

    /// <summary>The group's place in the list: the chosen order, else creation order.</summary>
    public long Rank => SortRank ?? BatchId;

    /// <summary>A dated batch the user has not named or sorted: "Title Update N" from a delta.</summary>
    public bool IsUnnamed => Source.Equals("delta", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Header text. Only a delta batch carries its observed date ("Title
    /// Update 1 · added 30 Jul 2026") — the date is WHEN THE APP SAW IT, which
    /// is honest for an observation but meaningless for an imported Sony group
    /// name or a manual label.
    /// </summary>
    public string DisplayLabel => Source.Equals("delta", StringComparison.OrdinalIgnoreCase)
        ? $"{Label} · added {ObservedAt.ToLocalTime():d MMM yyyy}"
        : Label;
}
