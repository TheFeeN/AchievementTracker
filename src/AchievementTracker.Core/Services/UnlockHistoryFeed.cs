using System.Globalization;

namespace AchievementTracker.Core.Services;

/// <summary>
/// One row of the cross-platform unlock history feed. Steam/Xbox rows are
/// achievements; PlayStation and RPCS3 rows are trophies (<see cref="TrophyTier"/> set;
/// RPCS3 never has a rarity).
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

/// <summary>One platform's dated-unlock count for one LOCAL calendar day (yyyy-MM-dd).</summary>
public sealed record UnlockDayCount(string Platform, string Day, int Count);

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
    /// The name shown for an unlock whose definition is not cached. The unlock itself is
    /// stored in the player-state row, but the display name lives in the definition tables,
    /// and those are only written when a game's achievement list is actually loaded — so on
    /// Steam most of the library has unlock rows and no definitions (live cache 27 July 2026:
    /// definitions for 63 of the 355 apps holding unlock rows). The feed previously inner-joined
    /// the definitions and silently dropped every such unlock; the player-state row is the
    /// authority for "this was earned", so the row is shown with the best identifier available.
    ///
    /// Steam api names are semi-readable ("RESCUE_ALL_HOSTAGES") and are shown verbatim; Xbox
    /// and PlayStation ids are opaque numbers, so they are labelled. The PlayStation wording
    /// matches the parser's own default for a nameless trophy (<c>PsnClient.ParseDef</c>).
    /// </summary>
    public static string FallbackName(string platform, string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier)) return "Unknown achievement";
        return platform switch
        {
            "PlayStation" or "RPCS3" => $"Trophy {identifier}",
            "Xbox" => $"Achievement {identifier}",
            _ => identifier,
        };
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
