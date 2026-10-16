using System.Text.Json;

namespace AchievementTracker.Core.Steam;

/// <summary>
/// Achievement descriptions from Steam's public, keyless per-game schema
/// (<c>IPlayerService/GetGameAchievements</c>), hidden ("spoiler") achievements included.
/// It became the hidden-achievement reveal's first source in 0.55.97 (16 October 2026),
/// when the community XML feed <see cref="CommunityHiddenDetails"/> reads began redirecting
/// to Steam's new achievements page for some games (Valve's own TF2, Portal 2 and Half-Life 2
/// on a real profile; other games still answered XML). It needs no key and no public
/// profile. Valve does not document it, so callers must treat failures as "no data".
/// Deliberately outside <see cref="SteamWebApiClient"/>: a best-effort lookup must not count
/// toward the Steam outage indicator, and the API key must never be sent with it.
/// </summary>
public static class SteamKeylessSchema
{
    private static readonly IReadOnlyDictionary<string, string> Empty =
        new Dictionary<string, string>();

    /// <summary>Returns achievement API name → description. Empty on any failure.</summary>
    public static async Task<IReadOnlyDictionary<string, string>> FetchDescriptionsAsync(
        HttpClient http, uint appId, CancellationToken ct = default)
    {
        try
        {
            var url = $"https://api.steampowered.com/IPlayerService/GetGameAchievements/v1/?appid={appId}&language=english";
            var json = await http.GetStringAsync(url, ct).ConfigureAwait(false);
            return ParseDescriptions(json);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // A cancelled caller must observe its cancellation (M-03).
            throw;
        }
        catch (Exception)
        {
            // Network, an unknown app, an endpoint Valve retired: the caller falls back.
            return Empty;
        }
    }

    /// <summary>Parses the endpoint's answer; empty when it is not the expected shape.</summary>
    public static IReadOnlyDictionary<string, string> ParseDescriptions(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("response", out var response) ||
                response.ValueKind != JsonValueKind.Object ||
                !response.TryGetProperty("achievements", out var rows) ||
                rows.ValueKind != JsonValueKind.Array)
            {
                return Empty;
            }

            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object) continue;
                var apiName = Text(row, "internal_name");
                var description = Text(row, "localized_desc");
                if (apiName.Length > 0 && description.Length > 0)
                    result[apiName] = description;
            }
            return result;
        }
        catch (Exception)
        {
            // An error page or a changed shape must read as "no data".
            return Empty;
        }
    }

    private static string Text(JsonElement row, string property) =>
        row.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim() ?? ""
            : "";
}
