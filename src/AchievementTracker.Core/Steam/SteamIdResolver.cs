using System.Text.RegularExpressions;

namespace AchievementTracker.Core.Steam;

/// <summary>
/// Accepts whatever the user pastes — a SteamID64, a /profiles/ URL, a /id/ vanity
/// URL, or a bare vanity name — and turns it into a SteamID64.
/// </summary>
public static partial class SteamIdResolver
{
    [GeneratedRegex(@"steamcommunity\.com/profiles/(\d{17})", RegexOptions.IgnoreCase)]
    private static partial Regex ProfileUrlRegex();

    [GeneratedRegex(@"steamcommunity\.com/id/([^/\s]+)", RegexOptions.IgnoreCase)]
    private static partial Regex VanityUrlRegex();

    [GeneratedRegex(@"^\d{17}$")]
    private static partial Regex SteamId64Regex();

    public static async Task<string> ResolveAsync(SteamWebApiClient client, string input, CancellationToken ct = default)
    {
        input = input.Trim();
        if (input.Length == 0)
            throw new SteamApiException("Enter your SteamID64 or profile URL.");

        if (SteamId64Regex().IsMatch(input))
            return input;

        var profileMatch = ProfileUrlRegex().Match(input);
        if (profileMatch.Success)
            return profileMatch.Groups[1].Value;

        var vanityMatch = VanityUrlRegex().Match(input);
        var vanityName = vanityMatch.Success ? vanityMatch.Groups[1].Value : input;

        var resolved = await client.ResolveVanityUrlAsync(vanityName, ct).ConfigureAwait(false);
        return resolved ?? throw new SteamApiException(
            $"Could not find a Steam profile named \"{vanityName}\". " +
            "Paste your full profile URL or 17-digit SteamID64 instead.");
    }
}
