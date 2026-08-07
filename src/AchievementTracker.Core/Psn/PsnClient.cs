using System.Globalization;
using System.Net;
using System.Text.Json;
using AchievementTracker.Core.Models;
using AchievementTracker.Core.Services;

namespace AchievementTracker.Core.Psn;

/// <summary>
/// Sony unofficial mobile-API implementation of <see cref="IPsnDataSource"/>
/// (endpoints verified against the psn-api reference library, 12 July 2026).
/// All parsing is tolerant — numbers may arrive as strings, fields may be
/// missing, and unexpected shapes dump to a local diagnostic file.
/// </summary>
public sealed class PsnClient : IPsnDataSource, IDisposable
{
    private const string TrophyBaseUrl = "https://m.np.playstation.com/api/trophy";
    private const string UserBaseUrl = "https://m.np.playstation.com/api/userProfile";
    private const string GameListBaseUrl = "https://m.np.playstation.com/api/gamelist";
    private const int PageLimit = 500; // service maximum is 800 for titles
    // Server-enforced: limit=250 answers 400 "allowed limit=200" (live, 25 July 2026).
    private const int GameListPageLimit = 200;

    private readonly HttpClient _http;
    private readonly PsnAuthenticator _auth;
    private readonly DiagnosticLog _diagnostics;
    // Per-async-flow retention prevents concurrent requests from mixing shapes;
    // ParseGuardAsync clears the body as soon as the public operation finishes.
    private readonly AsyncLocal<ResponseCapture?> _responseCapture = new();

    private readonly ServiceHealthTracker _health;

    /// <summary>Takes ownership of <paramref name="auth"/>; it is disposed with this client.
    /// <paramref name="health"/> is the outage-dot seam (FeatureRequests #3); production
    /// records into the app-wide <see cref="ServiceHealth.Current"/>.</summary>
    public PsnClient(HttpClient http, PsnAuthenticator auth, DiagnosticLog? diagnostics = null,
        ServiceHealthTracker? health = null)
    {
        _http = http;
        _auth = auth;
        _diagnostics = diagnostics ?? DiagnosticLog.Current;
        _health = health ?? ServiceHealth.Current;
    }

    public void Dispose() => _auth.Dispose();

    public Task<PsnAccount> GetAccountAsync(CancellationToken ct = default) =>
        ParseGuardAsync("Account", () => GetAccountCoreAsync(ct));

    /// <summary>
    /// Rethrows raw success-shape traversal failures as a classified
    /// <see cref="PsnApiException"/> after saving a value-free shape of the
    /// offending response (M-03). Caller cancellation and already-classified platform
    /// exceptions pass through untouched.
    /// </summary>
    private async Task<T> ParseGuardAsync<T>(string operation, Func<Task<T>> action)
    {
        _responseCapture.Value = new ResponseCapture();
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (Exception ex) when (
            ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            var correlationId = DumpDiagnostic(operation, ex);
            throw new PsnApiException(
                "PlayStation returned trophy data in a shape the app couldn't read. A redacted " +
                $"response-shape report was saved in the diagnostics folder (reference {correlationId}).",
                kind: ApiFailureKind.MalformedResponse, inner: ex);
        }
        finally
        {
            _responseCapture.Value = null;
        }
    }

    private async Task<PsnAccount> GetAccountCoreAsync(CancellationToken ct)
    {
        // The trophy summary is the cheapest authenticated call that returns
        // the numeric account id.
        using var doc = await GetAsync($"{TrophyBaseUrl}/v1/users/me/trophySummary", ct)
            .ConfigureAwait(false);
        var accountId = FlexString(doc.RootElement, "accountId")
            ?? throw new PsnApiException(
                "PlayStation's trophy summary did not include an account id.",
                kind: ApiFailureKind.MalformedResponse);
        var earnedTrophies = ParseCounts(doc.RootElement, "earnedTrophies");
        // Account trophy level and % progress through it (owner request, 25 July
        // 2026). Levels start at 1, so 0 reads as "not reported" -> null.
        var trophyLevel = FlexInt(doc.RootElement, "trophyLevel");
        var levelProgress = FlexInt(doc.RootElement, "progress");

        // The online id (display name) lives on a different service; treat it
        // as a nice-to-have so a profile-API change can't break connecting.
        var onlineId = "PlayStation user";
        try
        {
            using var profile = await GetAsync($"{UserBaseUrl}/v1/internal/users/{accountId}/profiles", ct)
                .ConfigureAwait(false);
            if (FlexString(profile.RootElement, "onlineId") is { Length: > 0 } id)
                onlineId = id;
        }
        catch (PsnApiException)
        {
        }

        return new PsnAccount(accountId, onlineId, earnedTrophies,
            trophyLevel > 0 ? trophyLevel : null,
            trophyLevel > 0 ? levelProgress : null);
    }

    public Task<PsnPresence> GetPresenceAsync(string accountId, CancellationToken ct = default) =>
        ParseGuardAsync("Presence", () => GetPresenceCoreAsync(accountId, ct));

    private async Task<PsnPresence> GetPresenceCoreAsync(string accountId, CancellationToken ct)
    {
        using var doc = await GetAsync(
            $"{UserBaseUrl}/v1/internal/users/{Uri.EscapeDataString(accountId)}/basicPresences?type=primary",
            ct,
            forbiddenMessage: "PlayStation presence is hidden by your privacy settings or unavailable while appearing offline.")
            .ConfigureAwait(false);

        var root = doc.RootElement;
        if (root.TryGetProperty("basicPresence", out var basic)) root = basic;

        var isOnline = false;
        string? platform = null;
        if (root.TryGetProperty("primaryPlatformInfo", out var primary) &&
            primary.ValueKind == JsonValueKind.Object)
        {
            isOnline = string.Equals(FlexString(primary, "onlineStatus"), "online",
                StringComparison.OrdinalIgnoreCase);
            platform = FlexString(primary, "platform");
        }

        string? titleId = null;
        string? gameName = null;
        string? iconUrl = null;
        if (root.TryGetProperty("gameTitleInfoList", out var titles) &&
            titles.ValueKind == JsonValueKind.Array && titles.GetArrayLength() > 0)
        {
            var title = titles[0];
            titleId = FlexString(title, "npTitleId");
            gameName = FlexString(title, "titleName") is { } rawName
                ? DisplayName.Clean(rawName)
                : null;
            iconUrl = FlexString(title, "conceptIconUrl") ?? FlexString(title, "npTitleIconUrl");
            platform = FlexString(title, "launchPlatform") ?? platform;
        }

        return new PsnPresence(isOnline, platform, titleId, gameName, iconUrl);
    }

    public Task<IReadOnlyList<PsnGame>> GetTrophyTitlesAsync(int maxTitles = int.MaxValue, CancellationToken ct = default) =>
        ParseGuardAsync<IReadOnlyList<PsnGame>>("TrophyTitles", () => GetTrophyTitlesCoreAsync(maxTitles, ct));

    private async Task<IReadOnlyList<PsnGame>> GetTrophyTitlesCoreAsync(int maxTitles, CancellationToken ct)
    {
        var games = new List<PsnGame>();
        var offset = 0;
        while (games.Count < maxTitles)
        {
            var limit = Math.Min(PageLimit, maxTitles - games.Count);
            using var doc = await GetAsync(
                $"{TrophyBaseUrl}/v1/users/me/trophyTitles?limit={limit}&offset={offset}", ct)
                .ConfigureAwait(false);

            var pageCount = 0;
            if (doc.RootElement.TryGetProperty("trophyTitles", out var titles))
            {
                foreach (var title in titles.EnumerateArray())
                {
                    pageCount++;
                    var npCommId = FlexString(title, "npCommunicationId");
                    var name = DisplayName.Clean(FlexString(title, "trophyTitleName"));
                    if (npCommId is null || name.Length == 0) continue;

                    DateTimeOffset? lastUpdated = null;
                    if (FlexString(title, "lastUpdatedDateTime") is { } updated &&
                        DateTimeOffset.TryParse(updated, CultureInfo.InvariantCulture,
                            DateTimeStyles.AdjustToUniversal, out var at))
                    {
                        lastUpdated = at;
                    }

                    games.Add(new PsnGame(
                        npCommId,
                        FlexString(title, "npServiceName") ?? "trophy",
                        name,
                        FlexString(title, "trophyTitleIconUrl"),
                        FlexString(title, "trophyTitlePlatform") ?? "",
                        lastUpdated,
                        FlexInt(title, "progress"),
                        ParseCounts(title, "earnedTrophies"),
                        ParseCounts(title, "definedTrophies")));
                }
            }

            offset += pageCount;
            var total = FlexInt(doc.RootElement, "totalItemCount");
            if (pageCount == 0 || (total > 0 && offset >= total))
                break;
        }
        return games;
    }

    public Task<IReadOnlyList<PsnPlayedTitle>> GetPlayedTitlesAsync(CancellationToken ct = default) =>
        ParseGuardAsync<IReadOnlyList<PsnPlayedTitle>>("PlayedTitles", () => GetPlayedTitlesCoreAsync(ct));

    private async Task<IReadOnlyList<PsnPlayedTitle>> GetPlayedTitlesCoreAsync(CancellationToken ct)
    {
        var titles = new List<PsnPlayedTitle>();
        var offset = 0;
        while (true)
        {
            using var doc = await GetAsync(
                $"{GameListBaseUrl}/v2/users/me/titles?limit={GameListPageLimit}&offset={offset}", ct)
                .ConfigureAwait(false);

            var pageCount = 0;
            if (doc.RootElement.TryGetProperty("titles", out var entries) &&
                entries.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in entries.EnumerateArray())
                {
                    pageCount++;
                    var titleId = FlexString(entry, "titleId");
                    var name = DisplayName.Clean(FlexString(entry, "name"));
                    if (titleId is null || name.Length == 0) continue;

                    DateTimeOffset? lastPlayed = null;
                    if (FlexString(entry, "lastPlayedDateTime") is { } played &&
                        DateTimeOffset.TryParse(played, CultureInfo.InvariantCulture,
                            DateTimeStyles.AdjustToUniversal, out var at))
                    {
                        lastPlayed = at;
                    }

                    titles.Add(new PsnPlayedTitle(
                        titleId,
                        name,
                        FlexString(entry, "category") ?? "",
                        PlayDurationToMinutes(FlexString(entry, "playDuration")),
                        lastPlayed));
                }
            }

            offset += pageCount;
            var total = FlexInt(doc.RootElement, "totalItemCount");
            // A short page also ends the walk: a missing totalItemCount must not
            // loop a feed that keeps answering.
            if (pageCount == 0 || pageCount < GameListPageLimit || (total > 0 && offset >= total))
                break;
        }
        return titles;
    }

    /// <summary>
    /// Sony's playDuration is an ISO-8601 duration (e.g. "PT135H11M25S").
    /// Tolerant: null, empty, or unparseable values are 0 minutes (no line).
    /// Positive sub-minute durations round UP to 1 so a real session stays
    /// visible — owner decision 25 July 2026, from the Spider-Man Remastered
    /// auto-pop (36 s of PS5 playtime is "1 min played", not a blank).
    /// </summary>
    public static int PlayDurationToMinutes(string? isoDuration)
    {
        if (string.IsNullOrWhiteSpace(isoDuration)) return 0;
        try
        {
            var duration = System.Xml.XmlConvert.ToTimeSpan(isoDuration);
            if (duration <= TimeSpan.Zero) return 0;
            var minutes = duration.TotalMinutes;
            return minutes >= int.MaxValue ? int.MaxValue : Math.Max(1, (int)minutes);
        }
        catch (FormatException)
        {
            return 0;
        }
    }

    public Task<PsnSnapshot> GetTrophiesAsync(string npCommunicationId, string npServiceName, CancellationToken ct = default) =>
        ParseGuardAsync("Trophies", () => GetTrophiesCoreAsync(npCommunicationId, npServiceName, ct));

    /// <summary>
    /// STATE-ONLY earned walk (propagation probe, and the basis of any future fast poll):
    /// requests only the users/me earned-state endpoint and never the definitions walk.
    /// docs/RTA-PLAYSTATION.md is explicit that a short-cadence poll paying for the full
    /// definitions endpoint would be irresponsible — this method existing separately is
    /// part of the design, not an optimization.
    /// </summary>
    public Task<IReadOnlyList<PsnTrophyState>> GetTrophyEarnedStatesAsync(
        string npCommunicationId, string npServiceName, CancellationToken ct = default) =>
        ParseGuardAsync("TrophyStates", async () =>
        {
            var stateWalk = await FetchTrophyPagesAsync(
                $"{TrophyBaseUrl}/v1/users/me/npCommunicationIds/{npCommunicationId}/trophyGroups/all/trophies",
                npServiceName, ParseState, s => s.TrophyId, ct).ConfigureAwait(false);
            return (IReadOnlyList<PsnTrophyState>)stateWalk.Items;
        });

    private async Task<PsnSnapshot> GetTrophiesCoreAsync(string npCommunicationId, string npServiceName, CancellationToken ct)
    {
        var defsWalk = await FetchTrophyPagesAsync(
            $"{TrophyBaseUrl}/v1/npCommunicationIds/{npCommunicationId}/trophyGroups/all/trophies",
            npServiceName, ParseDef, d => d.TrophyId, ct).ConfigureAwait(false);

        var stateWalk = await FetchTrophyPagesAsync(
            $"{TrophyBaseUrl}/v1/users/me/npCommunicationIds/{npCommunicationId}/trophyGroups/all/trophies",
            npServiceName, ParseState, s => s.TrophyId, ct).ConfigureAwait(false);

        var stateById = new Dictionary<int, PsnTrophyState>();
        foreach (var state in stateWalk.Items)
            stateById[state.TrophyId] = state;

        // CR-12. Completeness comes from the DEFINITIONS walk ALONE and is never AND-ed with the
        // state walk's: only the defs walk gates anything destructive, while the state write is a
        // pure monotone upsert that cannot shrink. AND-ing them would let noise in the harmless
        // walk permanently freeze definition pruning.
        //
        // Two independent reasons a response is incomplete:
        //   * a row was dropped because its id could not be read, and
        //   * the walk parsed fewer DISTINCT ids than the response itself declared — the
        //     counterpart of a guard Xbox already ships (GetPagedAsync) and PSN entirely lacked,
        //     and the reason a truncated walk could destroy definitions with no malformed row.
        //
        // A missing or zero declared total reads PERMISSIVE, deliberately: FlexInt yields 0 for
        // an absent totalItemCount, and FetchTrophyPagesAsync has no short-page stop and so
        // deliberately over-reads past the end. Treating "no total" as a shortfall would make
        // every total-less response unprunable forever.
        var complete = defsWalk.Dropped == 0 &&
                       (defsWalk.DeclaredTotal is not { } declared || declared <= 0 ||
                        defsWalk.DistinctIds >= declared);

        if (!complete)
            DumpDiagnostic("Trophies.PartialSnapshot");

        return new PsnSnapshot(
            npCommunicationId, defsWalk.Items, stateById, DateTimeOffset.UtcNow, complete);
    }

    /// <summary>
    /// One paged trophy walk. <paramref name="DistinctIds"/> counts distinct parsed ids across
    /// ALL pages and <paramref name="DeclaredTotal"/> is the largest non-zero
    /// <c>totalItemCount</c> the walk saw, so the shortfall test can run ONCE at the end.
    /// Comparing per response instead would mark every title with more than <c>PageLimit</c>
    /// (500) trophies incomplete forever — page 1 alone can never meet the declared total.
    /// </summary>
    private readonly record struct TrophyWalk<T>(
        List<T> Items, int Dropped, int DistinctIds, int? DeclaredTotal);

    private async Task<TrophyWalk<T>> FetchTrophyPagesAsync<T>(
        string baseUrl, string npServiceName, Func<JsonElement, T?> parse,
        Func<T, int> idOf, CancellationToken ct)
        where T : class
    {
        // Safety cap, mirroring the Xbox pager's. Without a declared totalItemCount the ONLY
        // stop below is an empty page, so an endpoint that keeps answering with rows would be
        // polled forever — proven while building this candidate, when a fixture doing exactly
        // that hung the check suite indefinitely. Sony terminates normally in practice, so this
        // never fires in production; it exists so a misbehaving endpoint cannot spin the walk
        // against a service whose real rate ceiling is unknown. 500 rows per page × 100 pages is
        // far above any real trophy set.
        const int maxPages = 100;
        var items = new List<T>();
        var seenIds = new HashSet<int>();
        var dropped = 0;
        int? declaredTotal = null;
        var offset = 0;
        for (var pageIndex = 0; pageIndex < maxPages; pageIndex++)
        {
            using var doc = await GetAsync(
                $"{baseUrl}?npServiceName={npServiceName}&limit={PageLimit}&offset={offset}", ct)
                .ConfigureAwait(false);

            var pageCount = 0;
            if (doc.RootElement.TryGetProperty("trophies", out var trophies))
            {
                foreach (var trophy in trophies.EnumerateArray())
                {
                    pageCount++;
                    if (parse(trophy) is { } item)
                    {
                        items.Add(item);
                        seenIds.Add(idOf(item));
                    }
                    else
                    {
                        dropped++;
                    }
                }
            }

            offset += pageCount;
            var total = FlexInt(doc.RootElement, "totalItemCount");
            if (total > 0 && total > (declaredTotal ?? 0)) declaredTotal = total;
            if (pageCount == 0 || (total > 0 && offset >= total))
                break;
        }
        return new TrophyWalk<T>(items, dropped, seenIds.Count, declaredTotal);
    }

    /// <summary>
    /// CR-12: a trophy id must be PRESENT AND PARSEABLE, not merely present.
    ///
    /// The old guard was <c>TryGetProperty("trophyId", out _)</c>, which passes for
    /// <c>null</c>, <c>"abc"</c> and <c>{}</c> — and <see cref="FlexInt"/> then yields **0**,
    /// which is a LEGITIMATE trophy id: Sony's platinum. So an unreadable row silently
    /// impersonated the platinum, overwriting its definition and its player state; with
    /// <c>"earned": true</c> that wrote a false platinum unlock through the state table's
    /// MAX(earned) merge and fired a false toast. **Nothing in this repo deletes player-trophy
    /// rows**, so no later clean response could ever undo it — the only irreversible harm in
    /// CR-12, and the reason this reader is shared by BOTH parsers rather than the defs one only.
    ///
    /// A parsed **0 is valid and must stay valid** — never "tidy" this into a <c>&gt; 0</c> test.
    /// Numeric strings are accepted because Sony ships numbers as JSON strings on this endpoint.
    /// </summary>
    private static bool TryReadTrophyId(JsonElement trophy, out int trophyId)
    {
        trophyId = 0;
        if (!trophy.TryGetProperty("trophyId", out var value)) return false;
        return value.ValueKind switch
        {
            JsonValueKind.Number => value.TryGetInt32(out trophyId),
            JsonValueKind.String => int.TryParse(value.GetString(), out trophyId),
            _ => false,
        };
    }

    private static PsnTrophyDef? ParseDef(JsonElement trophy)
    {
        if (!TryReadTrophyId(trophy, out var trophyId)) return null;
        return new PsnTrophyDef(
            trophyId,
            FlexString(trophy, "trophyType") ?? "bronze",
            FlexString(trophy, "trophyName") ?? $"Trophy {trophyId}",
            FlexString(trophy, "trophyDetail") ?? "",
            FlexString(trophy, "trophyIconUrl") ?? "",
            trophy.TryGetProperty("trophyHidden", out var hidden) && hidden.ValueKind == JsonValueKind.True,
            FlexNullableDouble(trophy, "trophyProgressTargetValue"),
            // Sony sends the owning group on every trophy of the /all walk for
            // free; absent (older shapes) stays null and the title renders flat.
            FlexString(trophy, "trophyGroupId"));
    }

    /// <summary>
    /// Sony's trophy-group metadata for one title (group names/icons). One
    /// request; called lazily only when cached defs name a group the cache
    /// has no metadata for (owner decision A, docs/DLC-SEPARATION-PLAN.md).
    /// </summary>
    public Task<IReadOnlyList<PsnTrophyGroup>> GetTrophyGroupsAsync(
        string npCommunicationId, string npServiceName, CancellationToken ct = default) =>
        ParseGuardAsync("TrophyGroups", async () =>
        {
            using var doc = await GetAsync(
                $"{TrophyBaseUrl}/v1/npCommunicationIds/{npCommunicationId}/trophyGroups" +
                $"?npServiceName={npServiceName}", ct).ConfigureAwait(false);

            var groups = new List<PsnTrophyGroup>();
            if (doc.RootElement.TryGetProperty("trophyGroups", out var array) &&
                array.ValueKind == JsonValueKind.Array)
            {
                foreach (var group in array.EnumerateArray())
                {
                    if (FlexString(group, "trophyGroupId") is not { Length: > 0 } id) continue;
                    groups.Add(new PsnTrophyGroup(
                        id,
                        DisplayName.Clean(FlexString(group, "trophyGroupName")),
                        FlexString(group, "trophyGroupIconUrl") ?? ""));
                }
            }
            return (IReadOnlyList<PsnTrophyGroup>)groups;
        });

    private static PsnTrophyState? ParseState(JsonElement trophy)
    {
        // The same strict read as ParseDef, and load-bearing HERE above all: an unreadable id
        // used to fall through to 0 and overwrite the platinum's state permanently.
        if (!TryReadTrophyId(trophy, out var trophyId)) return null;
        var earned = trophy.TryGetProperty("earned", out var e) && e.ValueKind == JsonValueKind.True;

        DateTimeOffset? earnedAt = null;
        if (earned && FlexString(trophy, "earnedDateTime") is { } time &&
            DateTimeOffset.TryParse(time, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal, out var at))
        {
            earnedAt = at;
        }

        return new PsnTrophyState(
            trophyId,
            earned,
            earnedAt,
            FlexNullableDouble(trophy, "trophyEarnedRate"),
            FlexNullableDouble(trophy, "progress"));
    }

    private static PsnTrophyCounts ParseCounts(JsonElement parent, string property)
    {
        if (!parent.TryGetProperty(property, out var counts) || counts.ValueKind != JsonValueKind.Object)
            return PsnTrophyCounts.Zero;
        return new PsnTrophyCounts(
            FlexInt(counts, "bronze"),
            FlexInt(counts, "silver"),
            FlexInt(counts, "gold"),
            FlexInt(counts, "platinum"));
    }

    /// <summary>
    /// The client's single HTTP boundary, so recording here counts every caller —
    /// watcher, presence, and manual refreshes alike (the outage dot's aggregation
    /// point, FeatureRequests #3). Deliberately wraps the token mint too: Sony's
    /// token service failing IS PlayStation being down for this app. Caller
    /// cancellation passes through unrecorded: shutdown is not evidence about the
    /// service.
    /// </summary>
    private async Task<JsonDocument> GetAsync(
        string url,
        CancellationToken ct,
        bool retryOn401 = true,
        string? forbiddenMessage = null)
    {
        try
        {
            var doc = await GetCoreAsync(url, ct, retryOn401, forbiddenMessage).ConfigureAwait(false);
            _health.RecordSuccess(ServiceHealthTracker.PlayStation);
            return doc;
        }
        catch (PsnApiException ex)
        {
            _health.RecordFailure(ServiceHealthTracker.PlayStation, ex.Kind, ex.Message);
            throw;
        }
    }

    private async Task<JsonDocument> GetCoreAsync(
        string url,
        CancellationToken ct,
        bool retryOn401 = true,
        string? forbiddenMessage = null)
    {
        var token = await _auth.GetAccessTokenAsync(ct).ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Authorization", $"Bearer {token}");

        HttpResponseMessage response;
        string body;
        try
        {
            response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (_responseCapture.Value is { } capture) capture.Body = body;
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            // An HttpClient timeout is a TaskCanceledException; only the caller's
            // token means shutdown/navigation. Everything else is a transient
            // timeout the watchers must retry, never a reason to stop (M-03).
            throw new PsnApiException(
                "The PlayStation Network request timed out.", kind: ApiFailureKind.Timeout, inner: ex);
        }
        catch (HttpRequestException ex)
        {
            throw new PsnApiException(
                "Could not reach the PlayStation Network API. Check your internet connection.",
                kind: ApiFailureKind.TransientNetwork, inner: ex);
        }

        using (response)
        {
            if (response.IsSuccessStatusCode)
            {
                try { return JsonDocument.Parse(body); }
                catch (JsonException ex)
                {
                    var correlationId = DumpDiagnostic("Http.Parse", ex);
                    throw new PsnApiException(
                        "PlayStation returned a response the app couldn't parse. A redacted " +
                        $"response-shape report was saved in the diagnostics folder (reference {correlationId}).",
                        kind: ApiFailureKind.MalformedResponse, inner: ex);
                }
            }

            switch (response.StatusCode)
            {
                case HttpStatusCode.Unauthorized when retryOn401:
                    // Access token may have just lapsed; force one refresh. Core, not
                    // the recording wrapper: one logical request must record ONE
                    // outcome, or a failed retry would double-count the streak.
                    _auth.InvalidateAccessToken();
                    return await GetCoreAsync(url, ct, retryOn401: false,
                        forbiddenMessage: forbiddenMessage).ConfigureAwait(false);
                case HttpStatusCode.Forbidden when forbiddenMessage is not null:
                    // Privacy is classified but NOT an authentication stop: presence
                    // privacy must never halt automatic trophy polling.
                    throw new PsnApiException(forbiddenMessage, kind: ApiFailureKind.Privacy);
                case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                    throw new PsnApiException(PsnApiException.ExpiredNpssoMessage, unauthorized: true);
                case HttpStatusCode.TooManyRequests:
                    // A past HTTP date or skewed clock must not yield a negative or
                    // multi-hour wait (M-10): clamp, then fall back to five minutes.
                    var retryAfter = Services.RetryTiming.ClampRetryAfter(
                        response.Headers.RetryAfter?.Delta
                        ?? (response.Headers.RetryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : null));
                    throw new PsnApiException(
                        "PlayStation is rate-limiting requests — pausing PSN sync briefly.",
                        retryAfter: retryAfter ?? TimeSpan.FromMinutes(5));
                case HttpStatusCode.NotFound:
                    throw new PsnApiException(
                        "PlayStation has no trophy data for this request.",
                        kind: ApiFailureKind.Unsupported);
                default:
                    DumpDiagnostic("Http.ErrorResponse");
                    throw new PsnApiException(
                        $"PlayStation API error {(int)response.StatusCode} ({response.ReasonPhrase}).",
                        kind: response.StatusCode >= HttpStatusCode.InternalServerError
                            ? ApiFailureKind.Service
                            : ApiFailureKind.Unknown);
            }
        }
    }

    /// <summary>
    /// Saves only the response structure; values are removed before disk. The
    /// returned ID correlates the report to the structured event log.
    /// </summary>
    private string DumpDiagnostic(string operation, Exception? exception = null) =>
        _diagnostics.WriteResponseShape(
            "PlayStation", operation, _responseCapture.Value?.Body, exception);

    private static string? FlexString(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
    }

    private static int FlexInt(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value)) return 0;
        return value.ValueKind switch
        {
            JsonValueKind.Number => value.TryGetInt32(out var i) ? i : (int)value.GetDouble(),
            JsonValueKind.String => int.TryParse(value.GetString(), out var parsed) ? parsed : 0,
            _ => 0,
        };
    }

    private static double? FlexNullableDouble(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.Number => value.GetDouble(),
            JsonValueKind.String => double.TryParse(value.GetString(), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var parsed) ? parsed : null,
            _ => null,
        };
    }

    private sealed class ResponseCapture
    {
        internal string? Body { get; set; }
    }
}
