namespace AchievementTracker.Core.Psn;

/// <summary>
/// Matches Sony game-list entries (CUSA/PPSA ids, play durations) to trophy
/// library rows (NPWR ids). Sony's two catalogues share no ids — the same
/// reality behind the presence matcher — so rows match by normalized name plus
/// a platform gate, and only unambiguously: a game-list entry that could belong
/// to more than one row credits none of them. Wrong hours on the wrong game are
/// worse than no hours (owner accepted missing values, 25 July 2026).
/// Two passes: exact names first, then leftover entries may credit an
/// uncredited row whose longer name contains theirs (game-list "Minecraft" vs
/// trophy "Minecraft: PlayStation®5 Edition", owner-reported the same day).
/// </summary>
public static class PsnPlaytimeMatcher
{
    /// <summary>Total minutes per NpCommunicationId. Rows without an unambiguous
    /// match are absent; dual-generation rows ("PS4,PS5") sum their entries.</summary>
    public static IReadOnlyDictionary<string, int> Match(
        IReadOnlyList<PsnGame> library, IReadOnlyList<PsnPlayedTitle> played)
    {
        var rows = library
            .Select(game => (Game: game, Key: NormalizeName(game.Name)))
            .Where(row => row.Key.Length > 0)
            .ToList();
        var byName = new Dictionary<string, List<PsnGame>>(StringComparer.Ordinal);
        foreach (var (game, key) in rows)
        {
            if (!byName.TryGetValue(key, out var list)) byName[key] = list = [];
            list.Add(game);
        }

        // Pass 1: exact normalized-name matches.
        var minutes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var leftovers = new List<(string Key, string? Platform, int Minutes)>();
        foreach (var entry in played)
        {
            if (entry.PlaytimeMinutes <= 0) continue;
            var key = NormalizeName(entry.Name);
            var platform = CategoryToPlatform(entry.Category);
            List<PsnGame> matches = byName.TryGetValue(key, out var candidates)
                ? Gate(candidates, platform)
                : [];
            if (matches.Count == 1) Credit(minutes, matches[0], entry.PlaytimeMinutes);
            else leftovers.Add((key, platform, entry.PlaytimeMinutes));
        }

        // Pass 2 (owner-reported same day: the game list ships "Minecraft" while
        // the trophy set is "Minecraft: PlayStation®5 Edition"): a still-unmatched
        // entry may credit a row whose LONGER name contains its own, but only
        // among rows pass 1 left uncredited — a franchise sibling's own entry has
        // already consumed its row — and never in the reverse direction (a
        // "Game 2" entry must not credit "Game"). Platform gate and
        // credit-nobody-on-ambiguity apply exactly as in pass 1.
        var uncredited = rows
            .Where(row => !minutes.ContainsKey(row.Game.NpCommunicationId))
            .ToList();
        foreach (var (key, platform, entryMinutes) in leftovers)
        {
            var containing = uncredited
                .Where(row => row.Key.Length > key.Length &&
                              row.Key.Contains(key, StringComparison.Ordinal))
                .Select(row => row.Game)
                .ToList();
            var matches = Gate(containing, platform);
            if (matches.Count == 1) Credit(minutes, matches[0], entryMinutes);
        }
        return minutes;
    }

    /// <summary>Ambiguous or platform-mismatched entries credit no row.</summary>
    private static List<PsnGame> Gate(List<PsnGame> candidates, string? platform) =>
        platform is null
            ? candidates
            : candidates.Where(game => PlatformContains(game.Platform, platform)).ToList();

    private static void Credit(Dictionary<string, int> minutes, PsnGame game, int entryMinutes) =>
        minutes[game.NpCommunicationId] =
            minutes.GetValueOrDefault(game.NpCommunicationId) + entryMinutes;

    /// <summary>Observed categories (25 July 2026). Unknown categories match by
    /// name alone rather than being dropped — new category names must not
    /// silently turn playtime off.</summary>
    private static string? CategoryToPlatform(string category) => category.ToLowerInvariant() switch
    {
        "ps4_game" => "PS4",
        "ps5_native_game" => "PS5",
        "pspc_game" => "PSPC",
        _ => null,
    };

    private static bool PlatformContains(string rowPlatform, string platform) =>
        rowPlatform.Split(',', StringSplitOptions.TrimEntries)
            .Any(token => token.Equals(platform, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Same letters-and-digits normalization as the presence matcher, then
    /// generation tokens are stripped from BOTH sides: the game list ships names
    /// like "It Takes Two PS4™ &amp; PS5™" and trophy sets ship "Game (PS5)".
    /// </summary>
    private static string NormalizeName(string? value) => string.Concat(
            (value ?? "").Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant))
        .Replace("ps5", "", StringComparison.Ordinal)
        .Replace("ps4", "", StringComparison.Ordinal);
}
