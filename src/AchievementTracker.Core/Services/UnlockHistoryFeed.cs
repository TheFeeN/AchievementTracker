using System.Globalization;

namespace AchievementTracker.Core.Services;

/// <summary>
/// One row of the cross-platform unlock history feed. Steam/Xbox rows are
/// achievements; PlayStation rows are trophies (<see cref="TrophyTier"/> set).
/// Field semantics follow the shared row rule: null means the platform has no
/// such concept, never "zero".
/// </summary>
public sealed record UnlockHistoryEntry(
    string Platform,
    string GameName,
    string Name,
    DateTimeOffset UnlockedAt,
    double? RarityPercent,
    int? Gamerscore,
    string? TrophyTier);

/// <summary>
/// Presentation rules for the unlock history feed, kept UI-free so the
/// deterministic runner can pin them.
/// </summary>
public static class UnlockHistoryFeed
{
    /// <summary>Entries fetched per batch; the panel appends another batch per "Show more".</summary>
    public const int BatchSize = 200;

    /// <summary>
    /// The day-group header for an unlock, judged in local calendar days:
    /// "Today", "Yesterday", or the full date.
    /// </summary>
    public static string DayLabel(DateTimeOffset unlockedAt, DateTimeOffset now)
    {
        var day = unlockedAt.ToLocalTime().Date;
        var today = now.ToLocalTime().Date;
        if (day == today) return "Today";
        if (day == today.AddDays(-1)) return "Yesterday";
        return day.ToString("d MMMM yyyy", CultureInfo.CurrentCulture);
    }

    /// <summary>
    /// The right-hand detail text for a feed row: trophy tier, Gamerscore, then
    /// rarity where the platform supplies them. Rarity is deliberately LAST on
    /// every platform so the values align down a mixed list (owner request,
    /// 23 July 2026 — Xbox rows previously ended in "· 10 G" while Steam and
    /// PlayStation ended in rarity). A PlayStation tier reads "Gold trophy"
    /// (mandatory trophy terminology).
    /// </summary>
    public static string DetailText(UnlockHistoryEntry entry)
    {
        var parts = new List<string>();
        if (entry.TrophyTier is { Length: > 0 } tier)
        {
            parts.Add(CultureInfo.CurrentCulture.TextInfo.ToTitleCase(
                tier.ToLowerInvariant()) + " trophy");
        }
        if (entry.Gamerscore is > 0) parts.Add($"{entry.Gamerscore} G");
        if (entry.RarityPercent is { } rarity) parts.Add($"{rarity:0.#}% rarity");
        return string.Join(" · ", parts);
    }
}
