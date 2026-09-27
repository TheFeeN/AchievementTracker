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
/// <summary>One entry of a game's store DLC list: app id, cleaned name, Steam release date.</summary>
public sealed record StoreDlc(uint Id, string Name, DateTimeOffset? Released);

/// <summary>One hit of the store's search (0.54.52): app id and cleaned name.</summary>
public sealed record SteamSearchHit(uint Id, string Name);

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
            foreach (var dlcId in NewestForLookup(dlcIds))
            {
                if (ParseNameAndDate(await FetchAsync(dlcId, ct).ConfigureAwait(false), dlcId)
                    is { } candidate)
                    candidates.Add(candidate);
            }
            return PickSuggestion(candidates, observedAt);
        }
        catch (Exception ex) when (IsFailSoft(ex))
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
        catch (Exception ex) when (IsFailSoft(ex))
        {
            return null; // fail-soft: the caller falls back to the legacy "App {id}" name
        }
    }

    /// <summary>
    /// What this class treats as "the store did not answer usefully" — never a reason to
    /// disturb the owner, and never a reason to end the process.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Audit round 2, `steam-local F1`.</b> Both entry points carried the same filter, and
    /// it named only the three exceptions the AUTHOR expected: transport, cancellation, and
    /// malformed JSON. It did not name the exception the parsers actually throw on WELL-FORMED
    /// JSON of an unexpected SHAPE — <see cref="InvalidOperationException"/> from
    /// <c>JsonElement</c>. The parsers above are now total for shape, so in principle nothing
    /// reaches here; this stays as the BACKSTOP, because the cost asymmetry is extreme.
    /// </para>
    /// <para>
    /// <b>What is being traded, stated plainly:</b> catching <c>InvalidOperationException</c>
    /// this broadly can also swallow a genuine programming error (a disposed object, a
    /// modified collection) and turn it into a missing suggestion. That is accepted here and
    /// ONLY here — this is an optional, best-effort name hint on a dialog that works fine
    /// without it, and the alternative outcome is the application closing while the owner is
    /// renaming a group. <c>DiagnosticLog</c> is deliberately not written from Core.
    /// </para>
    /// <para>
    /// <see cref="OperationCanceledException"/> is NOT swallowed beyond the
    /// <see cref="TaskCanceledException"/> the original filter already named, so a cancelled
    /// lookup keeps behaving exactly as it did.
    /// </para>
    /// </remarks>
    // STM-17 (code review 26 September 2026): FromUnixTimeSeconds throws outside years 1 to 9999,
    // and that ArgumentOutOfRangeException is not fail-soft, so one odd store date escaped the DLC
    // lookup and closed the app from the sorter menu. A date the calendar cannot hold is no date.
    internal static DateTimeOffset? ReleaseDate(long unixSeconds) =>
        unixSeconds < DateTimeOffset.MinValue.ToUnixTimeSeconds() || unixSeconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds()
            ? null
            : DateTimeOffset.FromUnixTimeSeconds(unixSeconds);

    private static bool IsFailSoft(Exception ex) =>
        ex is HttpRequestException or TaskCanceledException or JsonException
            or InvalidOperationException or KeyNotFoundException;

    /// <summary>The app's display name plus its https header image; null without a name.</summary>
    internal static (string Name, string? HeaderImageUrl)? ParseAppNameAndHeader(string json, uint appId)
    {
        using var doc = JsonDocument.Parse(json);
        if (!TryGetData(doc, appId, out var data) ||
            StringOrNull(data, "name") is not { Length: > 0 } rawName)
            return null;

        string? header = null;
        if (StringOrNull(data, "header_image") is { Length: > 0 } url &&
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
    /// <summary>
    /// The game's full DLC list from the store's <c>dlcforapp</c> endpoint (0.54.42, the DLC
    /// sorter): every purchasable entry with its name and Steam release date, in ONE keyless
    /// call — unlike <c>appdetails</c>, whose per-entry lookups this replaces for listing.
    /// Fail-soft: <b>null</b> on any failure (0.54.46), so a caller can tell a store that did
    /// not answer from a game the store lists no DLC for, which is an EMPTY list. Until 0.54.46
    /// both were an empty list, and the sorter opened blank, silently, on a throttled store.
    /// </summary>
    public async Task<IReadOnlyList<StoreDlc>?> GetDlcListAsync(uint appId, CancellationToken ct = default)
    {
        try
        {
            using var response = await http.GetAsync(
                new Uri($"https://store.steampowered.com/api/dlcforapp/?appid={appId}"), ct)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return ParseDlcForApp(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (IsFailSoft(ex))
        {
            return null;
        }
    }

    /// <summary>
    /// The store's short blurb for an app, tags stripped, or null. The sorter reads a DLC's
    /// blurb for the capitalised names it introduces ("The Huntress", "David King").
    /// </summary>
    public async Task<string?> GetShortDescriptionAsync(uint appId, CancellationToken ct = default)
    {
        try
        {
            return ParseShortDescription(await FetchAsync(appId, ct).ConfigureAwait(false), appId);
        }
        catch (Exception ex) when (IsFailSoft(ex))
        {
            return null;
        }
    }

    /// <summary>
    /// The store's search for a name (0.54.52, the DLC sorter's Xbox stage): the keyless
    /// <c>storesearch</c> endpoint behind the store's own search box, apps only, in the
    /// store's order. Fail-soft the 0.54.46 way: <b>null</b> when the store did not answer, an
    /// EMPTY list when it answered with nothing. The Xbox sorter uses it to find a title's
    /// Steam twin when the owner's own Steam library does not hold it.
    /// </summary>
    public async Task<IReadOnlyList<SteamSearchHit>?> SearchAsync(string term, CancellationToken ct = default)
    {
        try
        {
            using var response = await http.GetAsync(
                new Uri($"https://store.steampowered.com/api/storesearch/?term={Uri.EscapeDataString(term)}&l=english&cc=GB"), ct)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return ParseStoreSearch(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (IsFailSoft(ex))
        {
            return null;
        }
    }

    /// <summary>
    /// <c>{"total":2,"items":[{"type":"app","name":"Portal 2","id":620,…}]}</c>. Only entries
    /// typed <c>app</c> (a bundle or a sub is not a game) with a numeric id and a name.
    /// </summary>
    internal static IReadOnlyList<SteamSearchHit> ParseStoreSearch(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            return [];
        }
        var hits = new List<SteamSearchHit>();
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (StringOrNull(item, "type") is { } type && !type.Equals("app", StringComparison.OrdinalIgnoreCase)) continue;
            if (!item.TryGetProperty("id", out var idElement) || idElement.ValueKind != JsonValueKind.Number
                || !idElement.TryGetUInt32(out var id))
            {
                continue;
            }
            if (StringOrNull(item, "name") is not { Length: > 0 } rawName) continue;
            hits.Add(new SteamSearchHit(id, DisplayName.Clean(rawName)));
        }
        return hits;
    }

    /// <summary>
    /// <c>{"status":1,"dlc":[{"id":5060920,"name":"…","release_date":{"steam":"1756..."}}]}</c>.
    /// Entries without a numeric id or a name are skipped; a missing or odd release date
    /// leaves the date null rather than dropping the entry.
    /// </summary>
    internal static IReadOnlyList<StoreDlc> ParseDlcForApp(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("dlc", out var dlc) || dlc.ValueKind != JsonValueKind.Array)
        {
            return [];
        }
        var list = new List<StoreDlc>();
        foreach (var entry in dlc.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            if (!entry.TryGetProperty("id", out var idElement) || idElement.ValueKind != JsonValueKind.Number
                || !idElement.TryGetUInt32(out var id))
            {
                continue;
            }
            if (StringOrNull(entry, "name") is not { Length: > 0 } rawName) continue;
            DateTimeOffset? released = null;
            if (entry.TryGetProperty("release_date", out var release) && release.ValueKind == JsonValueKind.Object
                && release.TryGetProperty("steam", out var steamAt))
            {
                if (steamAt.ValueKind == JsonValueKind.String
                    && long.TryParse(steamAt.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var unixText))
                {
                    released = ReleaseDate(unixText);
                }
                else if (steamAt.ValueKind == JsonValueKind.Number && steamAt.TryGetInt64(out var unix))
                {
                    released = ReleaseDate(unix);
                }
            }
            list.Add(new StoreDlc(id, DisplayName.Clean(rawName), released));
        }
        return list;
    }

    /// <summary>The app's <c>short_description</c> with any HTML tags removed, or null.</summary>
    internal static string? ParseShortDescription(string json, uint appId)
    {
        using var doc = JsonDocument.Parse(json);
        if (!TryGetData(doc, appId, out var data) ||
            StringOrNull(data, "short_description") is not { Length: > 0 } raw)
        {
            return null;
        }
        var text = System.Text.RegularExpressions.Regex.Replace(raw, "<[^>]+>", " ");
        text = System.Net.WebUtility.HtmlDecode(text);
        return System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim();
    }

    /// <summary>
    /// The DLC entries worth looking up for a fresh batch: the newest
    /// <see cref="MaxDlcLookups"/> by app id, whatever order the store lists them in.
    /// </summary>
    /// <remarks>
    /// <b>Owner-reported 7 September 2026 (0.54.41): "I tried to rename and it does not auto
    /// suggest anything."</b> This used to take the LAST eight of the store's array on the
    /// belief that app ids ascend with registration and the tail holds the newest. App ids do
    /// ascend, but the store's <c>dlc</c> array is NEWEST FIRST — Dead by Daylight's 39 entries
    /// open with "Chorus of Sin" (25 August 2026) and end with the 2016 soundtrack — so the
    /// tail held the eight oldest chapters, none within 45 days of any fresh batch, and every
    /// game with more than eight DLC entries had been getting no suggestion since the feature
    /// shipped. Sorting by app id makes the pick right in either order.
    /// </remarks>
    internal static IReadOnlyList<uint> NewestForLookup(IReadOnlyList<uint> dlcIds)
    {
        ArgumentNullException.ThrowIfNull(dlcIds);
        return [.. dlcIds.OrderByDescending(id => id).Take(MaxDlcLookups)];
    }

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
            StringOrNull(data, "name") is not { Length: > 0 } rawName)
            return null;
        var name = DisplayName.Clean(rawName);

        DateTimeOffset? released = null;
        // `release_date` is a nested OBJECT in the healthy shape. StringOrNull's own
        // ValueKind guard covers the case where Steam sends a bare string or null there —
        // the second navigation was the other unguarded hop (`steam-local F1`).
        if (data.TryGetProperty("release_date", out var release) &&
            StringOrNull(release, "date") is { Length: > 0 } dateText &&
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

    /// <summary>
    /// Navigates to the app's <c>data</c> object, or answers false for ANY other shape.
    /// </summary>
    /// <remarks>
    /// <b>Audit round 2, `steam-local F1` (2026-08-11).</b> Every line here used to assume the
    /// shape it was about to read. <c>JsonElement.TryGetProperty</c> is only "try" about the
    /// PROPERTY — it throws <see cref="InvalidOperationException"/> when the element is not an
    /// object at all. So a body that is valid JSON but not an object — a bare scalar, which is
    /// the shape Steam is reported to return under throttling, or an array — parsed fine and
    /// then threw on the very first navigation, PAST a catch filter that named only
    /// <c>HttpRequestException</c>, <c>TaskCanceledException</c> and <c>JsonException</c>.
    /// The escape reached <c>App.OnDispatcherUnhandledException</c>, whose deliberate response
    /// is to log fatal and CLOSE THE APP — from a rename dialog's optional name suggestion.
    /// </remarks>
    private static bool TryGetData(JsonDocument doc, uint appId, out JsonElement data)
    {
        data = default;
        return doc.RootElement.ValueKind == JsonValueKind.Object &&
               doc.RootElement.TryGetProperty(
                   appId.ToString(CultureInfo.InvariantCulture), out var entry) &&
               entry.ValueKind == JsonValueKind.Object &&
               entry.TryGetProperty("success", out var success) &&
               success.ValueKind == JsonValueKind.True &&
               entry.TryGetProperty("data", out data) &&
               data.ValueKind == JsonValueKind.Object;
    }

    /// <summary>
    /// A string property's value, or null when it is absent OR present with any other type.
    /// </summary>
    /// <remarks>
    /// The second half is the point (`steam-local F1`): <c>GetString()</c> throws
    /// <see cref="InvalidOperationException"/> on a non-string element, so
    /// <c>"name": 123</c> — well-formed JSON from a well-formed request — used to escape the
    /// fail-soft boundary. Absent and wrong-typed are the same answer to this caller: no
    /// usable value, offer no suggestion.
    /// </remarks>
    private static string? StringOrNull(JsonElement owner, string property) =>
        owner.ValueKind == JsonValueKind.Object &&
        owner.TryGetProperty(property, out var element) &&
        element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : null;
}
