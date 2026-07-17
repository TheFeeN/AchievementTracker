using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace AchievementTracker.Core.Steam;

/// <summary>
/// Best-effort scrape of the player's public community achievements page,
/// which renders "47 / 100" progress bars for achievements backed by a
/// progress stat. The Web API does not expose this mapping, so this is the
/// only automated source. Callers must treat failures as "no progress data".
/// </summary>
public static partial class CommunityProgress
{
    [GeneratedRegex(@"progressText[^""]*""\s*>\s*([\d,\.]+)\s*/\s*([\d,\.]+)", RegexOptions.Singleline)]
    private static partial Regex ProgressRegex();

    [GeneratedRegex(@"<h3[^>]*>(.*?)</h3>", RegexOptions.Singleline)]
    private static partial Regex NameRegex();

    /// <summary>Returns achievement display name → (current, target). Empty on any failure.</summary>
    public static async Task<IReadOnlyDictionary<string, (double Current, double Target)>> FetchAsync(
        HttpClient http, string steamId64, uint appId, CancellationToken ct = default)
    {
        var result = new Dictionary<string, (double, double)>(StringComparer.Ordinal);
        try
        {
            var url = $"https://steamcommunity.com/profiles/{steamId64}/stats/{appId}/achievements/?l=english";
            var html = await http.GetStringAsync(url, ct).ConfigureAwait(false);

            // Each achievement sits in an "achieveRow" block containing an
            // optional progressText and an <h3> display name.
            foreach (var block in html.Split("achieveRow").Skip(1))
            {
                var progress = ProgressRegex().Match(block);
                if (!progress.Success) continue;
                var name = NameRegex().Match(block);
                if (!name.Success) continue;

                var displayName = WebUtility.HtmlDecode(name.Groups[1].Value).Trim();
                if (displayName.Length == 0) continue;

                if (double.TryParse(progress.Groups[1].Value.Replace(",", ""), NumberStyles.Float,
                        CultureInfo.InvariantCulture, out var current) &&
                    double.TryParse(progress.Groups[2].Value.Replace(",", ""), NumberStyles.Float,
                        CultureInfo.InvariantCulture, out var target) &&
                    target > 0)
                {
                    result[displayName] = (current, target);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // A cancelled caller must observe its cancellation (M-03).
            throw;
        }
        catch (Exception)
        {
            // Page layout change, privacy, network — progress is a nice-to-have.
            result.Clear();
        }
        return result;
    }
}
