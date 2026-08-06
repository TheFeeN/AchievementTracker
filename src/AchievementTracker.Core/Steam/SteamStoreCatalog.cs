using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using AchievementTracker.Core.Services;

namespace AchievementTracker.Core.Steam;

/// <summary>
/// Steam store DLC lookup for batch-name suggestions (DLC separation Phase 3c,
/// owner decision B: fetched automatically, applied only on explicit confirm).
/// Keyless public endpoint; Steam has no request budget (owner rule,
/// 27 July 2026), but the lookup is still bounded — the base app plus at most
/// <see cref="MaxDlcLookups"/> of its NEWEST DLC entries — and a suggestion is
/// offered ONLY when a DLC released within the window around the batch's
/// observation date. No plausible candidate = no suggestion; a wrong name
/// pre-filled is worse than none.
/// </summary>
public sealed class SteamStoreCatalog(HttpClient http)
{
    private const int MaxDlcLookups = 8;
    private static readonly TimeSpan MatchWindow = TimeSpan.FromDays(45);

    public async Task<string?> SuggestDlcNameAsync(
        uint appId, DateTimeOffset observedAt, CancellationToken ct = default)
    {
        try
        {
            var dlcIds = ParseDlcIds(await FetchAsync(appId, ct).ConfigureAwait(false), appId);
            var candidates = new List<(string Name, DateTimeOffset? Released)>();
            // App ids ascend with registration time, so the tail holds the
            // newest DLC — the only plausible matches for a fresh batch.
            foreach (var dlcId in dlcIds.TakeLast(MaxDlcLookups))
            {
                if (ParseNameAndDate(await FetchAsync(dlcId, ct).ConfigureAwait(false), dlcId)
                    is { } candidate)
                    candidates.Add(candidate);
            }
            return PickSuggestion(candidates, observedAt);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null; // fail-soft: the dialog simply shows no suggestion
        }
    }

    /// <summary>
    /// The app's own display name and header image, for a running title the library APIs
    /// don't list (0.52.2 — GetOwnedGames lags brand-new free-to-play titles and never
    /// lists playtest ids, even with include_played_free_games=1). Fail-soft null.
    /// </summary>
    public async Task<(string Name, string? HeaderImageUrl)?> LookupAppAsync(
        uint appId, CancellationToken ct = default)
    {
        try
        {
            return ParseAppNameAndHeader(await FetchAsync(appId, ct).ConfigureAwait(false), appId);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null; // fail-soft: the caller falls back to the legacy "App {id}" name
        }
    }

    /// <summary>The app's display name plus its https header image; null without a name.</summary>
    internal static (string Name, string? HeaderImageUrl)? ParseAppNameAndHeader(string json, uint appId)
    {
        using var doc = JsonDocument.Parse(json);
        if (!TryGetData(doc, appId, out var data) ||
            !data.TryGetProperty("name", out var nameElement) ||
            nameElement.GetString() is not { Length: > 0 } rawName)
            return null;

        string? header = null;
        if (data.TryGetProperty("header_image", out var headerElement) &&
            headerElement.GetString() is { Length: > 0 } url &&
            Uri.TryCreate(url, UriKind.Absolute, out var parsed) &&
            parsed.Scheme == Uri.UriSchemeHttps)
        {
            header = url;
        }
        return (DisplayName.Clean(rawName), header);
    }

    private async Task<string> FetchAsync(uint appId, CancellationToken ct)
    {
        using var response = await http.GetAsync(
            new Uri($"https://store.steampowered.com/api/appdetails?appids={appId}"), ct)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The base app's DLC app ids, in store order; empty on any miss.</summary>
    internal static IReadOnlyList<uint> ParseDlcIds(string json, uint appId)
    {
        using var doc = JsonDocument.Parse(json);
        if (!TryGetData(doc, appId, out var data) ||
            !data.TryGetProperty("dlc", out var dlc) || dlc.ValueKind != JsonValueKind.Array)
            return [];
        var ids = new List<uint>();
        foreach (var entry in dlc.EnumerateArray())
        {
            if (entry.ValueKind == JsonValueKind.Number && entry.TryGetUInt32(out var id))
                ids.Add(id);
        }
        return ids;
    }

    /// <summary>A DLC's display name and best-effort release date.</summary>
    internal static (string Name, DateTimeOffset? Released)? ParseNameAndDate(string json, uint appId)
    {
        using var doc = JsonDocument.Parse(json);
        if (!TryGetData(doc, appId, out var data) ||
            !data.TryGetProperty("name", out var nameElement) ||
            nameElement.GetString() is not { Length: > 0 } rawName)
            return null;
        var name = DisplayName.Clean(rawName);

        DateTimeOffset? released = null;
        if (data.TryGetProperty("release_date", out var release) &&
            release.TryGetProperty("date", out var dateElement) &&
            dateElement.GetString() is { Length: > 0 } dateText &&
            DateTimeOffset.TryParse(
                dateText, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var parsed))
        {
            released = parsed;
        }
        return (name, released);
    }

    /// <summary>
    /// The single candidate whose release date sits closest to the observation
    /// inside the match window. Candidates without a parseable date never win.
    /// </summary>
    internal static string? PickSuggestion(
        IReadOnlyList<(string Name, DateTimeOffset? Released)> candidates,
        DateTimeOffset observedAt)
    {
        string? best = null;
        var bestDistance = MatchWindow;
        foreach (var (name, released) in candidates)
        {
            if (released is not { } date) continue;
            var distance = (observedAt - date).Duration();
            if (distance <= bestDistance)
            {
                best = name;
                bestDistance = distance;
            }
        }
        return best;
    }

    private static bool TryGetData(JsonDocument doc, uint appId, out JsonElement data)
    {
        data = default;
        return doc.RootElement.TryGetProperty(
                   appId.ToString(CultureInfo.InvariantCulture), out var entry) &&
               entry.TryGetProperty("success", out var success) &&
               success.ValueKind == JsonValueKind.True &&
               entry.TryGetProperty("data", out data) &&
               data.ValueKind == JsonValueKind.Object;
    }
}
