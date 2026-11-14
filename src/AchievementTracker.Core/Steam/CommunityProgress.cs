using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AchievementTracker.Core.Steam;

/// <summary>
/// Best-effort read of the player's tracked progress counters ("47 / 100" on an
/// achievement backed by a progress stat) from their public community achievements
/// page. The Web API does not expose this mapping, so this is the only automated
/// source. Callers must treat failures as "no progress data".
/// </summary>
/// <remarks>
/// 0.55.97 (16 October 2026): Steam replaced the page. The old
/// <c>/profiles/&lt;id&gt;/stats/&lt;app&gt;/achievements/</c> address now redirects, for every
/// game and every visitor, to a new page with none of the old <c>achieveRow</c> markup, so
/// the scrape had been returning nothing (verified on a real public profile for seven games).
/// The new page carries its data as JSON in its <c>valve-ssr-data</c> script: the game's
/// schema (API name, internal key, progress target) and the player's achievements (internal
/// key, unlocked, progress). Counters now come from that, keyed by API name, which also
/// maps achievements that share a display name. The old markup is still recognised in case
/// Steam serves it again.
/// </remarks>
public static partial class CommunityProgress
{
    private static readonly IReadOnlyDictionary<string, (double Current, double Target)> NoCounters =
        new Dictionary<string, (double, double)>();

    [GeneratedRegex(@"progressText[^""]*""\s*>\s*([\d,\.]+)\s*/\s*([\d,\.]+)", RegexOptions.Singleline)]
    private static partial Regex ProgressRegex();

    [GeneratedRegex(@"<h3[^>]*>(.*?)</h3>", RegexOptions.Singleline)]
    private static partial Regex NameRegex();

    [GeneratedRegex(@"<script\b[^>]*\bid=""valve-ssr-data""[^>]*>(.*?)</script>", RegexOptions.Singleline)]
    private static partial Regex PageDataRegex();

    /// <summary>The player's counters for one game. Empty on any failure.</summary>
    public static async Task<CommunityProgressData> FetchAsync(
        HttpClient http, string steamId64, uint appId, CancellationToken ct = default)
    {
        try
        {
            var url = $"https://steamcommunity.com/profiles/{steamId64}/achievements/{appId}?l=english";
            var html = await http.GetStringAsync(url, ct).ConfigureAwait(false);
            return Parse(html, appId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // A cancelled caller must observe its cancellation (M-03).
            throw;
        }
        catch (Exception)
        {
            // Privacy, network, a page Steam changed again: progress is a nice-to-have.
            return CommunityProgressData.Empty;
        }
    }

    /// <summary>
    /// Parses a fetched page: the current page's embedded JSON when present (counters by
    /// API name), otherwise the old HTML rows (counters by display name). Empty on any
    /// shape it does not recognise.
    /// </summary>
    public static CommunityProgressData Parse(string html, uint appId)
    {
        try
        {
            var pageData = PageDataRegex().Match(html);
            if (!pageData.Success) return new CommunityProgressData(NoCounters, ParseLegacyRows(html));
            var (counters, sets) = ParsePageData(pageData.Groups[1].Value, appId);
            return new CommunityProgressData(counters, NoCounters) { Sets = sets };
        }
        catch (Exception)
        {
            return CommunityProgressData.Empty;
        }
    }

    private static (IReadOnlyDictionary<string, (double Current, double Target)> Counters,
        IReadOnlyList<SteamSetProgress>? Sets) ParsePageData(string json, uint appId)
    {
        using var page = JsonDocument.Parse(json);
        if (!page.RootElement.TryGetProperty("renderContext", out var context) ||
            !context.TryGetProperty("queryData", out var queryData))
        {
            return (NoCounters, null);
        }

        // The page's query cache is itself serialised JSON inside a string (observed
        // 16 October 2026); an inline object is accepted too.
        using var cache = JsonDocument.Parse(queryData.ValueKind == JsonValueKind.String
            ? queryData.GetString() ?? ""
            : queryData.GetRawText());
        if (!cache.RootElement.TryGetProperty("queries", out var queries) ||
            queries.ValueKind != JsonValueKind.Array)
        {
            return (NoCounters, null);
        }

        // Queries are keyed like ["achievements", <appid>, "schema"] and
        // ["achievements", <appid>, "user_achievements", <steamid>].
        JsonElement? schema = null;
        JsonElement? player = null;
        foreach (var query in queries.EnumerateArray())
        {
            if (query.ValueKind != JsonValueKind.Object ||
                !query.TryGetProperty("queryKey", out var key) ||
                key.ValueKind != JsonValueKind.Array || key.GetArrayLength() < 3 ||
                key[0].ValueKind != JsonValueKind.String || key[0].GetString() != "achievements" ||
                key[1].ValueKind != JsonValueKind.Number || !key[1].TryGetUInt32(out var keyApp) ||
                keyApp != appId || key[2].ValueKind != JsonValueKind.String ||
                !query.TryGetProperty("state", out var state) ||
                !state.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            switch (key[2].GetString())
            {
                case "schema": schema = data; break;
                case "user_achievements": player = data; break;
            }
        }
        if (player is null) return (NoCounters, null);
        // 0.55.104: Steam's per-set verdict for this player, from the same page.
        var sets = ParseSetProgress(player.Value);
        if (schema is null) return (NoCounters, sets);

        // Internal key → (API name, target). The schema nests its rows inside their sets.
        var byKey = new Dictionary<long, (string ApiName, double Target)>();
        if (schema.Value.TryGetProperty("groups", out var groups) && groups.ValueKind == JsonValueKind.Array)
        {
            foreach (var group in groups.EnumerateArray())
            {
                if (group.ValueKind != JsonValueKind.Object ||
                    !group.TryGetProperty("achievements", out var rows) ||
                    rows.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }
                foreach (var row in rows.EnumerateArray())
                {
                    if (TryGetLong(row, "internal_key", out var internalKey) &&
                        row.TryGetProperty("api_name", out var apiName) &&
                        apiName.ValueKind == JsonValueKind.String &&
                        apiName.GetString() is { Length: > 0 } name &&
                        TryGetDouble(row, "max_progress", out var target) && target > 0)
                    {
                        byKey[internalKey] = (name, target);
                    }
                }
            }
        }

        var result = new Dictionary<string, (double Current, double Target)>(StringComparer.OrdinalIgnoreCase);
        if (!player.Value.TryGetProperty("achievements", out var mine) || mine.ValueKind != JsonValueKind.Object)
            return (result, sets);
        foreach (var entry in mine.EnumerateObject())
        {
            var value = entry.Value;
            if (value.ValueKind != JsonValueKind.Object) continue;
            // An unlocked achievement needs no counter.
            if (value.TryGetProperty("unlocked", out var unlocked) && unlocked.ValueKind == JsonValueKind.True)
                continue;
            if (TryGetLong(value, "internal_key", out var internalKey) &&
                TryGetDouble(value, "progress", out var current) &&
                byKey.TryGetValue(internalKey, out var def))
            {
                result[def.ApiName] = (current, def.Target);
            }
        }
        return (result, sets);
    }

    /// <summary>
    /// The player's per-set verdict (observed 14 November 2026 on a real profile): the
    /// <c>user_achievements</c> data's <c>groups</c>, an object keyed by group id, each
    /// <c>{groupid, is_achievable, completed_achievements, is_completed}</c>. Brotato listed its
    /// unowned DLC set with <c>is_achievable: false</c>; Call of Duty listed only its base set,
    /// so a set ABSENT from this list is one the player cannot earn (the caller applies that).
    /// Null when the page carries no such block: nothing is known.
    /// </summary>
    private static IReadOnlyList<SteamSetProgress>? ParseSetProgress(JsonElement player)
    {
        if (!player.TryGetProperty("groups", out var groups)) return null;
        var items = groups.ValueKind switch
        {
            JsonValueKind.Object => groups.EnumerateObject().Select(p => p.Value).ToList(),
            JsonValueKind.Array => groups.EnumerateArray().ToList(),
            _ => null,
        };
        if (items is null) return null;
        var result = new List<SteamSetProgress>();
        foreach (var group in items)
        {
            if (!TryGetLong(group, "groupid", out var id) || result.Any(s => s.GroupId == id)) continue;
            TryGetLong(group, "completed_achievements", out var completed);
            result.Add(new SteamSetProgress(
                (int)id,
                group.TryGetProperty("is_achievable", out var a) && a.ValueKind == JsonValueKind.True,
                (int)Math.Max(0, completed),
                group.TryGetProperty("is_completed", out var c) && c.ValueKind == JsonValueKind.True));
        }
        return result;
    }

    private static IReadOnlyDictionary<string, (double Current, double Target)> ParseLegacyRows(string html)
    {
        var result = new Dictionary<string, (double Current, double Target)>(StringComparer.Ordinal);

        // Each achievement sat in an "achieveRow" block containing an optional
        // progressText and an <h3> display name.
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
        return result;
    }

    private static bool TryGetLong(JsonElement element, string property, out long value)
    {
        value = 0;
        return element.ValueKind == JsonValueKind.Object &&
               element.TryGetProperty(property, out var found) &&
               found.ValueKind == JsonValueKind.Number &&
               found.TryGetInt64(out value);
    }

    private static bool TryGetDouble(JsonElement element, string property, out double value)
    {
        value = 0;
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(property, out var found) ||
            found.ValueKind != JsonValueKind.Number)
        {
            return false;
        }
        value = found.GetDouble();
        return true;
    }
}

/// <summary>
/// One game's progress counters from the community page: keyed by API name when they come
/// from the current page, by display name when they come from the old one. At most one of
/// the two is filled.
/// </summary>
public sealed record CommunityProgressData(
    IReadOnlyDictionary<string, (double Current, double Target)> ByApiName,
    IReadOnlyDictionary<string, (double Current, double Target)> ByDisplayName)
{
    public static CommunityProgressData Empty { get; } = new(
        new Dictionary<string, (double, double)>(), new Dictionary<string, (double, double)>());

    /// <summary>True when there are no counters (the per-set verdict is separate).</summary>
    public bool IsEmpty => ByApiName.Count == 0 && ByDisplayName.Count == 0;

    /// <summary>0.55.104: Steam's per-set verdict for the player, or null when the page gave none.</summary>
    public IReadOnlyList<SteamSetProgress>? Sets { get; init; }
}

/// <summary>Steam's verdict on one achievement set for one player (the community page).</summary>
public sealed record SteamSetProgress(int GroupId, bool Achievable, int Completed, bool IsComplete);
