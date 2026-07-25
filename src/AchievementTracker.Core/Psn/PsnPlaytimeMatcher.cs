namespace AchievementTracker.Core.Psn;

/// <summary>
/// Matches Sony game-list entries (CUSA/PPSA ids, play durations) to trophy
/// library rows (NPWR ids). Sony's two catalogues share no ids — the same
/// reality behind the presence matcher — so rows match by normalized name plus
/// a platform gate, and only unambiguously: a game-list entry that could belong
/// to more than one row credits none of them. Wrong hours on the wrong game are
/// worse than no hours (owner accepted missing values, 25 July 2026).
/// </summary>
public static class PsnPlaytimeMatcher
{
    /// <summary>Total minutes per NpCommunicationId. Rows without an unambiguous
    /// match are absent; dual-generation rows ("PS4,PS5") sum their entries.</summary>
    public static IReadOnlyDictionary<string, int> Match(
        IReadOnlyList<PsnGame> library, IReadOnlyList<PsnPlayedTitle> played)
    {
        var byName = new Dictionary<string, List<PsnGame>>(StringComparer.Ordinal);
        foreach (var game in library)
        {
            var key = NormalizeName(game.Name);
            if (key.Length == 0) continue;
            if (!byName.TryGetValue(key, out var list)) byName[key] = list = [];
            list.Add(game);
        }

        var minutes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in played)
        {
            if (entry.PlaytimeMinutes <= 0) continue;
            if (!byName.TryGetValue(NormalizeName(entry.Name), out var candidates)) continue;

            var platform = CategoryToPlatform(entry.Category);
            var matches = platform is null
                ? candidates
                : candidates.Where(game => PlatformContains(game.Platform, platform)).ToList();
            if (matches.Count != 1) continue; // ambiguous or platform-mismatched: no credit

            var id = matches[0].NpCommunicationId;
            minutes[id] = minutes.GetValueOrDefault(id) + entry.PlaytimeMinutes;
        }
        return minutes;
    }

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
