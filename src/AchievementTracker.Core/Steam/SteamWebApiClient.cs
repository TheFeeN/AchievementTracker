using System.Globalization;
using System.Net;
using System.Text.Json;
using AchievementTracker.Core.Models;
using AchievementTracker.Core.Services;

namespace AchievementTracker.Core.Steam;

/// <summary>
/// Thin client over the official Steam Web API (api.steampowered.com).
/// All endpoints used here are documented, stable, consumer-key endpoints.
/// </summary>
public sealed class SteamWebApiClient
{
    private const string BaseUrl = "https://api.steampowered.com";
    private readonly HttpClient _http;
    private readonly string _apiKey;
    private readonly ServiceHealthTracker _health;

    /// <summary><paramref name="health"/> is the outage-dot seam (FeatureRequests #3);
    /// production records into the app-wide <see cref="ServiceHealth.Current"/>.</summary>
    public SteamWebApiClient(HttpClient http, string apiKey, ServiceHealthTracker? health = null)
    {
        _http = http;
        _apiKey = apiKey.Trim();
        _health = health ?? ServiceHealth.Current;
    }

    /// <summary>Shared HttpClient, reused by the community-page progress scraper.</summary>
    internal HttpClient Http => _http;

    public Task<IReadOnlyList<OwnedGame>> GetOwnedGamesAsync(string steamId64, CancellationToken ct = default) =>
        ParseGuardAsync<IReadOnlyList<OwnedGame>>(() => GetOwnedGamesCoreAsync(steamId64, ct));

    /// <summary>
    /// Rethrows raw success-shape traversal failures as a classified
    /// <see cref="SteamApiException"/> (M-03). Caller cancellation and
    /// already-classified platform exceptions pass through untouched.
    /// </summary>
    private static async Task<T> ParseGuardAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (Exception ex) when (
            ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new SteamApiException(
                "Steam returned data in a shape the app couldn't read.",
                ApiFailureKind.MalformedResponse, inner: ex);
        }
    }

    private async Task<IReadOnlyList<OwnedGame>> GetOwnedGamesCoreAsync(string steamId64, CancellationToken ct)
    {
        using var doc = await GetAsync(
            "IPlayerService/GetOwnedGames/v1",
            $"key={_apiKey}&steamid={steamId64}&include_appinfo=1&include_played_free_games=1", ct)
            .ConfigureAwait(false);

        var games = new List<OwnedGame>();
        if (doc.RootElement.TryGetProperty("response", out var response) &&
            response.TryGetProperty("games", out var arr))
        {
            foreach (var g in arr.EnumerateArray())
            {
                var appId = g.GetProperty("appid").GetUInt32();
                var name = DisplayName.Clean(
                    g.TryGetProperty("name", out var n) ? n.GetString() : null);
                games.Add(new OwnedGame(
                    appId,
                    name.Length > 0 ? name : $"App {appId}",
                    g.TryGetProperty("playtime_forever", out var p) ? p.GetInt32() : 0,
                    g.TryGetProperty("img_icon_url", out var i) ? i.GetString() : null,
                    g.TryGetProperty("rtime_last_played", out var lp) ? lp.GetInt64() : 0));
            }
        }
        return games;
    }

    public Task<IReadOnlyList<AchievementDef>> GetSchemaForGameAsync(uint appId, CancellationToken ct = default) =>
        ParseGuardAsync<IReadOnlyList<AchievementDef>>(() => GetSchemaForGameCoreAsync(appId, ct));

    private async Task<IReadOnlyList<AchievementDef>> GetSchemaForGameCoreAsync(uint appId, CancellationToken ct)
    {
        using var doc = await GetAsync(
            "ISteamUserStats/GetSchemaForGame/v2",
            $"key={_apiKey}&appid={appId}&l=english", ct).ConfigureAwait(false);

        var defs = new List<AchievementDef>();
        if (doc.RootElement.TryGetProperty("game", out var game) &&
            game.TryGetProperty("availableGameStats", out var stats) &&
            stats.TryGetProperty("achievements", out var arr))
        {
            foreach (var a in arr.EnumerateArray())
            {
                defs.Add(new AchievementDef(
                    a.GetProperty("name").GetString() ?? "",
                    a.TryGetProperty("displayName", out var dn) ? dn.GetString() ?? "" : "",
                    a.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "",
                    a.TryGetProperty("hidden", out var h) && h.GetInt32() == 1,
                    a.TryGetProperty("icon", out var ic) ? ic.GetString() ?? "" : "",
                    a.TryGetProperty("icongray", out var ig) ? ig.GetString() ?? "" : ""));
            }
        }
        return defs;
    }

    /// <summary>
    /// Returns the player's locked/unlocked state per achievement.
    /// Games without achievements return an empty list rather than an error.
    /// </summary>
    public Task<IReadOnlyList<PlayerAchievement>> GetPlayerAchievementsAsync(
        string steamId64, uint appId, CancellationToken ct = default) =>
        ParseGuardAsync<IReadOnlyList<PlayerAchievement>>(() => GetPlayerAchievementsCoreAsync(steamId64, appId, ct));

    private async Task<IReadOnlyList<PlayerAchievement>> GetPlayerAchievementsCoreAsync(
        string steamId64, uint appId, CancellationToken ct)
    {
        using var doc = await GetAsync(
            "ISteamUserStats/GetPlayerAchievements/v1",
            $"key={_apiKey}&steamid={steamId64}&appid={appId}&l=english", ct,
            treatNoStatsAsEmpty: true).ConfigureAwait(false);

        var result = new List<PlayerAchievement>();
        if (!doc.RootElement.TryGetProperty("playerstats", out var ps))
            return result;

        if (ps.TryGetProperty("success", out var ok) && !ok.GetBoolean())
        {
            var error = ps.TryGetProperty("error", out var e) ? e.GetString() : null;
            if (IsNoStatsError(error)) return result;
            throw new SteamApiException(
                FriendlyError(error),
                error?.Contains("not public", StringComparison.OrdinalIgnoreCase) == true
                    ? ApiFailureKind.Privacy
                    : ApiFailureKind.Service);
        }

        if (ps.TryGetProperty("achievements", out var arr))
        {
            foreach (var a in arr.EnumerateArray())
            {
                var unlockTime = a.TryGetProperty("unlocktime", out var t) ? t.GetInt64() : 0;
                // The request always sends l=english, so Steam returns the display strings
                // beside the state. They cost nothing extra and are the only source of names
                // for a game whose schema has never been fetched. Absent or blank reads as
                // null ("this response did not say"), never as an empty name.
                result.Add(new PlayerAchievement(
                    a.GetProperty("apiname").GetString() ?? "",
                    a.TryGetProperty("achieved", out var ach) && ach.GetInt32() == 1,
                    unlockTime > 0 ? DateTimeOffset.FromUnixTimeSeconds(unlockTime) : null,
                    DisplayName: NonEmpty(a, "name"),
                    Description: NonEmpty(a, "description")));
            }
        }
        return result;
    }

    /// <summary>A trimmed string property, or null when absent, non-string, or blank.</summary>
    private static string? NonEmpty(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value) ||
            value.ValueKind != JsonValueKind.String)
        {
            return null;
        }
        var text = value.GetString();
        return string.IsNullOrWhiteSpace(text) ? null : DisplayName.Clean(text);
    }

    /// <summary>Global unlock percentage per achievement. No API key required by Steam for this one.</summary>
    public async Task<IReadOnlyDictionary<string, double>> GetGlobalPercentagesAsync(uint appId, CancellationToken ct = default)
    {
        var percents = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var doc = await GetAsync(
                "ISteamUserStats/GetGlobalAchievementPercentagesForApp/v2",
                $"gameid={appId}", ct).ConfigureAwait(false);

            if (doc.RootElement.TryGetProperty("achievementpercentages", out var root) &&
                root.TryGetProperty("achievements", out var arr))
            {
                foreach (var a in arr.EnumerateArray())
                {
                    var name = a.GetProperty("name").GetString() ?? "";
                    var pctEl = a.GetProperty("percent");
                    // v2 returns a number; be tolerant of the string form some versions use.
                    var pct = pctEl.ValueKind == JsonValueKind.String
                        ? double.Parse(pctEl.GetString() ?? "0", CultureInfo.InvariantCulture)
                        : pctEl.GetDouble();
                    percents[name] = pct;
                }
            }
        }
        catch (Exception ex) when (ex is SteamApiException
            or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            // Global percentages are a nice-to-have; neither a Steam failure nor an
            // unexpected response shape may block the schema view (M-03).
        }
        return percents;
    }

    public Task<PlayerSummary> GetPlayerSummaryAsync(string steamId64, CancellationToken ct = default) =>
        ParseGuardAsync(() => GetPlayerSummaryCoreAsync(steamId64, ct));

    private async Task<PlayerSummary> GetPlayerSummaryCoreAsync(string steamId64, CancellationToken ct)
    {
        using var doc = await GetAsync(
            "ISteamUser/GetPlayerSummaries/v2",
            $"key={_apiKey}&steamids={steamId64}", ct).ConfigureAwait(false);

        if (doc.RootElement.TryGetProperty("response", out var response) &&
            response.TryGetProperty("players", out var players))
        {
            foreach (var p in players.EnumerateArray())
            {
                uint? gameId = null;
                if (p.TryGetProperty("gameid", out var g) &&
                    uint.TryParse(g.GetString(), out var parsed))
                {
                    gameId = parsed;
                }
                return new PlayerSummary(
                    p.GetProperty("steamid").GetString() ?? steamId64,
                    p.TryGetProperty("personaname", out var n) ? n.GetString() ?? "" : "",
                    p.TryGetProperty("avatarfull", out var av) ? av.GetString() : null,
                    gameId,
                    p.TryGetProperty("gameextrainfo", out var ge) ? ge.GetString() : null);
            }
        }
        throw new SteamApiException(
            "Steam returned no profile for that SteamID. Double-check the ID or profile URL.",
            ApiFailureKind.Unsupported);
    }

    /// <summary>Resolves a custom profile name (vanity URL) to a SteamID64.</summary>
    public Task<string?> ResolveVanityUrlAsync(string vanityName, CancellationToken ct = default) =>
        ParseGuardAsync(() => ResolveVanityUrlCoreAsync(vanityName, ct));

    private async Task<string?> ResolveVanityUrlCoreAsync(string vanityName, CancellationToken ct)
    {
        using var doc = await GetAsync(
            "ISteamUser/ResolveVanityURL/v1",
            $"key={_apiKey}&vanityurl={Uri.EscapeDataString(vanityName)}", ct).ConfigureAwait(false);

        if (doc.RootElement.TryGetProperty("response", out var response) &&
            response.TryGetProperty("success", out var ok) && ok.GetInt32() == 1)
        {
            return response.GetProperty("steamid").GetString();
        }
        return null;
    }

    /// <summary>
    /// The client's single HTTP boundary, so recording here counts every caller —
    /// watcher polls, library sync, and manual refreshes alike (the outage dot's
    /// aggregation point, FeatureRequests #3). Caller cancellation passes through
    /// unrecorded: shutdown is not evidence about the service.
    /// </summary>
    private async Task<JsonDocument> GetAsync(string path, string query, CancellationToken ct,
        bool treatNoStatsAsEmpty = false)
    {
        try
        {
            var doc = await GetCoreAsync(path, query, ct, treatNoStatsAsEmpty).ConfigureAwait(false);
            _health.RecordSuccess(ServiceHealthTracker.Steam);
            return doc;
        }
        catch (SteamApiException ex)
        {
            _health.RecordFailure(ServiceHealthTracker.Steam, ex.Kind, ex.Message);
            throw;
        }
    }

    private async Task<JsonDocument> GetCoreAsync(string path, string query, CancellationToken ct,
        bool treatNoStatsAsEmpty = false)
    {
        HttpResponseMessage resp;
        string body;
        try
        {
            resp = await _http.GetAsync($"{BaseUrl}/{path}/?{query}", ct).ConfigureAwait(false);
            body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new SteamApiException(
                "The Steam Web API request timed out.", ApiFailureKind.Timeout, inner: ex);
        }
        catch (HttpRequestException ex)
        {
            throw new SteamApiException(
                "Could not reach the Steam Web API. Check your internet connection.",
                ApiFailureKind.TransientNetwork, inner: ex);
        }

        using (resp)
        {
            if (resp.IsSuccessStatusCode)
            {
                try
                {
                    return JsonDocument.Parse(body);
                }
                catch (JsonException ex)
                {
                    throw new SteamApiException(
                        "Steam returned a response the app could not parse.",
                        ApiFailureKind.MalformedResponse, inner: ex);
                }
            }

            // Steam often reports "expected" failures (private profile, no stats) as
            // 400/403 with a JSON body explaining why. Surface that explanation.
            string? apiError = TryExtractError(body);
            if (treatNoStatsAsEmpty && IsNoStatsError(apiError))
                return JsonDocument.Parse("""{"playerstats":{"success":false,"error":"Requested app has no stats"}}""");

            var message = resp.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                    apiError is not null
                        ? FriendlyError(apiError)
                        : "Steam rejected the request (403). Check that your API key is correct and that your " +
                          "profile's \"Game details\" privacy setting is set to Public.",
                HttpStatusCode.TooManyRequests =>
                    "Steam is rate-limiting requests. The app will retry automatically; consider a longer poll interval.",
                _ => apiError is not null
                    ? FriendlyError(apiError)
                    : $"Steam Web API error {(int)resp.StatusCode} ({resp.ReasonPhrase}) calling {path}.",
            };
            var kind = resp.StatusCode switch
            {
                HttpStatusCode.Unauthorized => ApiFailureKind.Authentication,
                HttpStatusCode.Forbidden when apiError?.Contains(
                    "not public", StringComparison.OrdinalIgnoreCase) == true => ApiFailureKind.Privacy,
                HttpStatusCode.Forbidden => ApiFailureKind.Authentication,
                HttpStatusCode.TooManyRequests => ApiFailureKind.RateLimited,
                >= HttpStatusCode.InternalServerError => ApiFailureKind.Service,
                _ => ApiFailureKind.Unknown,
            };
            // A past HTTP date or skewed clock must not yield a zero/negative or
            // multi-hour wait (M-10 parity, audit P2-M01): clamp, then fall back
            // to five minutes — the same policy as the Xbox/PlayStation clients.
            TimeSpan? retryAfter = resp.StatusCode == HttpStatusCode.TooManyRequests
                ? Services.RetryTiming.ClampRetryAfter(
                      resp.Headers.RetryAfter?.Delta
                      ?? (resp.Headers.RetryAfter?.Date is { } date
                          ? date - DateTimeOffset.UtcNow
                          : null))
                  ?? TimeSpan.FromMinutes(5)
                : null;
            throw new SteamApiException(message, kind, retryAfter);
        }
    }

    private static string? TryExtractError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.Object &&
                        prop.Value.TryGetProperty("error", out var err))
                    {
                        return err.GetString();
                    }
                }
            }
        }
        catch (JsonException) { }
        return null;
    }

    private static bool IsNoStatsError(string? error) =>
        error is not null && error.Contains("no stats", StringComparison.OrdinalIgnoreCase);

    private static string FriendlyError(string? error)
    {
        if (error is null) return "Steam Web API reported an unspecified error.";
        if (error.Contains("not public", StringComparison.OrdinalIgnoreCase))
        {
            return "Steam says this profile's game data is not public. Open Steam → your profile → Edit Profile → " +
                   "Privacy Settings and set \"Game details\" to Public, then try again.";
        }
        return $"Steam Web API error: {error}";
    }
}
