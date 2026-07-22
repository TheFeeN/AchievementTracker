using System.Xml.Linq;

namespace AchievementTracker.Core.Steam;

/// <summary>
/// Best-effort fetch of hidden achievements' real descriptions. The Web API
/// schema omits a hidden achievement's description until it unlocks, but the
/// player's public community achievements XML feed reports every achievement
/// — locked hidden ones included — with its real text and API name (verified
/// live 22 July 2026; the app-wide global feed no longer serves XML, and the
/// local librarycache files omit locked hidden achievements entirely). Same
/// host and privacy dependency (public Game details) as
/// <see cref="CommunityProgress"/>. Callers must treat failures as "no data".
/// </summary>
public static class CommunityHiddenDetails
{
    private static readonly IReadOnlyDictionary<string, string> Empty =
        new Dictionary<string, string>();

    /// <summary>Returns achievement API name → real description. Empty on any failure.</summary>
    public static async Task<IReadOnlyDictionary<string, string>> FetchAsync(
        HttpClient http, string steamId64, uint appId, CancellationToken ct = default)
    {
        try
        {
            var url = $"https://steamcommunity.com/profiles/{steamId64}/stats/{appId}/achievements/?xml=1&l=english";
            var xml = await http.GetStringAsync(url, ct).ConfigureAwait(false);
            return Parse(xml);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // A cancelled caller must observe its cancellation (M-03).
            throw;
        }
        catch (Exception)
        {
            // Feed retired, privacy, network — the reveal keeps its placeholder.
            return Empty;
        }
    }

    /// <summary>Parses the feed payload; empty when it is not the expected XML.</summary>
    public static IReadOnlyDictionary<string, string> Parse(string xml)
    {
        try
        {
            var root = XDocument.Parse(xml).Root;
            if (root is null) return Empty;

            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var achievement in root.Descendants("achievement"))
            {
                var apiName = achievement.Element("apiname")?.Value.Trim();
                var description = achievement.Element("description")?.Value.Trim();
                if (!string.IsNullOrEmpty(apiName) && !string.IsNullOrEmpty(description))
                    result[apiName] = description;
            }
            return result;
        }
        catch (Exception)
        {
            // An HTML error page or a changed shape must read as "no data".
            return Empty;
        }
    }
}
