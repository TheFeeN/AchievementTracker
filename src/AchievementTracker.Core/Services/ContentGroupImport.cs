using AchievementTracker.Core.Psn;
using AchievementTracker.Core.Storage;

namespace AchievementTracker.Core.Services;

/// <summary>
/// DLC separation Phase 4 (docs/DLC-SEPARATION-PLAN.md): imports Sony's NAMED
/// trophy groups onto the Xbox/Steam siblings of a cross-platform game — the
/// only source of real group names and back-catalog structure those platforms
/// have. Entirely offline: every input is cached data, zero API calls.
///
/// The ruling philosophy is the playtime matcher's "ambiguity credits nobody":
/// a title match, a trophy match, or a group assignment that is not unambiguous
/// assigns NOTHING, and rows that already carry a batch stamp are never
/// re-stamped (the import is an upgrade layer for unassigned rows only —
/// a dated delta observation or a future manual label always survives).
/// </summary>
public static class ContentGroupImport
{
    public readonly record struct ImportRow(string Key, string Name, string Description);

    /// <summary>
    /// The unique PSN library sibling for a game name, or null. Exact
    /// normalized equality wins; otherwise a UNIQUE name that differs only by
    /// edition words (D13: "Minecraft" ↔ "Minecraft: PlayStation®5 Edition",
    /// never "Doom" ↔ "DOOM Eternal"); two or
    /// more candidates mean nothing is chosen. Same-name PS4/PS5 duplicates
    /// count as one candidate — whichever row has grouped defs gets used by
    /// the caller, so preferring the one with more defined trophies is enough.
    /// </summary>
    public static PsnGame? FindPsnSibling(string gameName, IReadOnlyList<PsnGame> psnLibrary)
    {
        var target = NormalizeName(gameName);
        if (target.Length == 0) return null;

        var exact = new List<PsnGame>();
        var containing = new List<PsnGame>();
        foreach (var game in psnLibrary)
        {
            var candidate = NormalizeName(game.Name);
            if (candidate.Length == 0) continue;
            if (candidate.Equals(target, StringComparison.Ordinal)) exact.Add(game);
            else if (IsEditionOf(gameName, game.Name))
                containing.Add(game);
        }

        return PickUnique(exact) ?? PickUnique(containing);

        static PsnGame? PickUnique(List<PsnGame> candidates)
        {
            if (candidates.Count == 0) return null;
            // Same normalized name across PS4/PS5 rows is ONE game; prefer the
            // row with the larger defined set (the fuller trophy list).
            var first = NormalizeName(candidates[0].Name);
            foreach (var candidate in candidates.Skip(1))
            {
                if (!NormalizeName(candidate.Name).Equals(first, StringComparison.Ordinal))
                    return null; // genuinely different games — ambiguous
            }
            return candidates.OrderByDescending(c => c.Defined.Total).First();
        }
    }

    /// <summary>
    /// Plans the import: for each NON-default Sony group, the achievement row
    /// keys that match its trophies by normalized name (description as the
    /// tie-break). Duplicate names that the tie-break cannot resolve match
    /// nothing; the platinum and the base group are never imported.
    /// </summary>
    public static IReadOnlyList<(string Label, IReadOnlyList<string> Keys)> Plan(
        IReadOnlyList<ImportRow> rows,
        IReadOnlyList<PsnTrophyDef> trophies,
        IReadOnlyDictionary<string, PsnTrophyGroup> groupNames)
    {
        // Rows indexed by normalized name; a colliding name keeps ALL rows so
        // the description tie-break can try, and fails to null when it can't.
        var rowsByName = new Dictionary<string, List<ImportRow>>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var key = NormalizeName(row.Name);
            if (key.Length == 0) continue;
            if (!rowsByName.TryGetValue(key, out var list)) rowsByName[key] = list = [];
            list.Add(row);
        }

        var byGroup = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        foreach (var trophy in trophies)
        {
            if (trophy.GroupId is not { Length: > 0 } groupId) continue;
            if (groupId.Equals(PsnTrophyGrouping.DefaultGroupId, StringComparison.OrdinalIgnoreCase)) continue;
            if (trophy.Type.Equals("platinum", StringComparison.OrdinalIgnoreCase)) continue;

            var nameKey = NormalizeName(trophy.Name);
            if (nameKey.Length == 0 || !rowsByName.TryGetValue(nameKey, out var candidates)) continue;

            ImportRow? match = candidates.Count == 1
                ? candidates[0]
                : TieBreak(candidates, trophy.Detail);
            if (match is not { } chosen) continue;

            if (!byGroup.TryGetValue(groupId, out var keys))
            {
                byGroup[groupId] = keys = [];
                order.Add(groupId);
            }
            keys.Add(chosen.Key);
        }

        return [.. order.Select(groupId => (
            PsnTrophyGrouping.Label(groupId, groupNames),
            (IReadOnlyList<string>)byGroup[groupId]))];

        static ImportRow? TieBreak(List<ImportRow> candidates, string trophyDetail)
        {
            var detail = NormalizeName(trophyDetail);
            if (detail.Length == 0) return null;
            ImportRow? match = null;
            foreach (var candidate in candidates)
            {
                if (!NormalizeName(candidate.Description).Equals(detail, StringComparison.Ordinal))
                    continue;
                if (match is not null) return null; // two identical rows — nothing
                match = candidate;
            }
            return match;
        }
    }

    /// <summary>
    /// Imports onto an Xbox title from cached data. True when anything changed.
    /// </summary>
    public static bool ImportForXbox(
        CacheDb cache, string xboxAccount, string titleId, string gameName, string psnAccount)
    {
        var plan = PlanFor(cache, psnAccount, gameName, () =>
            cache.TryLoadXboxSnapshot(xboxAccount, titleId)?.Defs
                .Select(d => new ImportRow($"{d.Scid}:{d.Id}", d.Name, d.Description))
                .ToList());
        return plan is { Count: > 0 } &&
               cache.ApplyXboxImportBatches(xboxAccount, titleId, plan);
    }

    /// <summary>Imports onto a Steam app from cached data. True when anything changed.</summary>
    public static bool ImportForSteam(
        CacheDb cache, string steamAccount, uint appId, string gameName, string psnAccount)
    {
        var plan = PlanFor(cache, psnAccount, gameName, () =>
        {
            var snapshot = cache.TryLoadSnapshot(steamAccount, appId);
            return snapshot?.Defs
                .Select(d => new ImportRow(d.ApiName, d.DisplayName, d.Description))
                .ToList();
        });
        return plan is { Count: > 0 } &&
               cache.ApplySteamImportBatches(steamAccount, appId, plan);
    }

    private static IReadOnlyList<(string Label, IReadOnlyList<string> Keys)>? PlanFor(
        CacheDb cache, string psnAccount, string gameName, Func<List<ImportRow>?> loadRows)
    {
        var sibling = FindPsnSibling(gameName, cache.GetPsnGames(psnAccount));
        if (sibling is null) return null;
        var psnSnapshot = cache.TryLoadPsnSnapshot(psnAccount, sibling.NpCommunicationId);
        if (psnSnapshot is null || !PsnTrophyGrouping.ShouldGroup(psnSnapshot.Defs)) return null;
        var rows = loadRows();
        if (rows is null || rows.Count == 0) return null;
        var groupNames = cache.GetPsnTrophyGroups(psnAccount, sibling.NpCommunicationId);
        return Plan(rows, psnSnapshot.Defs, groupNames);
    }

    /// <summary>Lower-cased letters and digits only — the playtime matcher's rule,
    /// which survives ™/®, punctuation, and casing differences between services.</summary>
    internal static string NormalizeName(string? value) =>
        string.Concat((value ?? "").Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant));

    /// <summary>
    /// True when one name is the other plus EDITION words only (D13, code review 26 September
    /// 2026, STM-24): "Minecraft" and "Minecraft: PlayStation®5 Edition", "Sea of Thieves" and
    /// "Sea of Thieves: 2025 Edition". A plain containment also matched a SEQUEL ("Doom" in
    /// "DOOM Eternal", "Hitman" in "HITMAN 3"), which borrowed the sequel's DLC names.
    /// </summary>
    public static bool IsEditionOf(string? a, string? b)
    {
        var left = NameWords(a);
        var right = NameWords(b);
        if (left.Count == 0 || right.Count == 0) return false;
        var (small, big) = left.Count <= right.Count ? (left, right) : (right, left);
        for (var start = 0; start + small.Count <= big.Count; start++)
        {
            if (!big.Skip(start).Take(small.Count).SequenceEqual(small, StringComparer.Ordinal)) continue;
            if (big.Take(start).Concat(big.Skip(start + small.Count)).All(IsEditionWord)) return true;
        }
        return false;
    }

    private static readonly HashSet<string> EditionWords = new(StringComparer.Ordinal)
    {
        "edition", "remastered", "remaster", "definitive", "deluxe", "complete", "game", "of", "the",
        "year", "goty", "director", "directors", "s", "cut", "standard", "ultimate", "gold", "enhanced",
        "anniversary", "digital", "special", "premium", "legendary", "hd", "ps4", "ps5", "playstation4",
        "playstation5", "trophies", "trophy", "and", "version",
    };

    // A four-digit year counts ("2025 Edition"); any other number is a sequel or a different game.
    private static bool IsEditionWord(string word) =>
        EditionWords.Contains(word)
        || (word.Length == 4 && word.All(char.IsAsciiDigit) && (word.StartsWith("19", StringComparison.Ordinal) || word.StartsWith("20", StringComparison.Ordinal)));

    private static List<string> NameWords(string? value)
    {
        var words = new List<string>();
        var current = new System.Text.StringBuilder();
        foreach (var c in value ?? "")
        {
            if (char.IsLetterOrDigit(c)) current.Append(char.ToLowerInvariant(c));
            else if (current.Length > 0) { words.Add(current.ToString()); current.Clear(); }
        }
        if (current.Length > 0) words.Add(current.ToString());
        // "PlayStation 5" / "PS 5" is the platform, one edition word.
        for (var i = words.Count - 2; i >= 0; i--)
        {
            if (words[i] is "playstation" or "ps" && words[i + 1] is "4" or "5")
            {
                words[i] = "playstation" + words[i + 1];
                words.RemoveAt(i + 1);
            }
        }
        return words;
    }
}
