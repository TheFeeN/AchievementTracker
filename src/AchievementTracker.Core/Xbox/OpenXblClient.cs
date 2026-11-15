using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Collections.Concurrent;
using AchievementTracker.Core.Models;
using AchievementTracker.Core.Services;

namespace AchievementTracker.Core.Xbox;

/// <summary>
/// OpenXBL (xbl.io) implementation of <see cref="IXboxDataSource"/>. OpenXBL is
/// an independent third-party bridge to Xbox network data; the user supplies a
/// personal API key generated on their OpenXBL account. All JSON parsing here
/// is deliberately tolerant — fields may be strings or numbers, missing, or
/// renamed between service versions, and the app must degrade rather than crash.
/// </summary>
public sealed class OpenXblClient : IXboxDataSource
{
    // Official OpenXBL API host (matches xbl.io's own PHP client and docs
    // examples). api.xbl.io serves the docs site, not the account API — its
    // /api/v2/account endpoint returns HTTP 500, whereas xbl.io returns a
    // correct 401 for a missing/invalid key.
    private const string BaseUrl = "https://xbl.io/api/v2";
    private readonly HttpClient _http;
    private readonly string _apiKey;
    private readonly XboxRequestScheduler _requests;
    private readonly DiagnosticLog _diagnostics;
    private readonly ConcurrentDictionary<string, XboxSnapshot> _legacySnapshots =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Titles whose two legacy legs both answered EMPTY this process (0.54.49): no 360 list to find.</summary>
    private readonly ConcurrentDictionary<string, byte> _legacyEmpty = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Per-async-flow body retained only until the public operation finishes;
    /// concurrent requests cannot overwrite one another's diagnostic shape.
    /// </summary>
    private readonly AsyncLocal<ResponseCapture?> _responseCapture = new();

    private readonly ServiceHealthTracker _health;

    /// <summary><paramref name="health"/> is the outage-dot seam (FeatureRequests #3);
    /// production records into the app-wide <see cref="ServiceHealth.Current"/>.</summary>
    public OpenXblClient(HttpClient http, string apiKey, XboxRequestScheduler? requests = null,
        DiagnosticLog? diagnostics = null, ServiceHealthTracker? health = null)
    {
        _http = http;
        _apiKey = apiKey.Trim();
        _requests = requests ?? new XboxRequestScheduler();
        _diagnostics = diagnostics ?? DiagnosticLog.Current;
        _health = health ?? ServiceHealth.Current;
    }

    public Task<XboxAccount> GetAccountAsync(CancellationToken ct = default) =>
        ParseGuardAsync("Account", () => GetAccountCoreAsync(ct));

    /// <summary>
    /// Rethrows raw success-shape traversal failures as a classified
    /// <see cref="XboxApiException"/> after saving a value-free shape of the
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
            throw new XboxApiException(
                "OpenXBL returned Xbox data in a shape the app couldn't read. A redacted response-shape " +
                $"report was saved in the diagnostics folder (reference {correlationId}).",
                kind: ApiFailureKind.MalformedResponse, inner: ex);
        }
        finally
        {
            _responseCapture.Value = null;
        }
    }

    private async Task<XboxAccount> GetAccountCoreAsync(CancellationToken ct)
    {
        using var doc = await GetAsync("account", ct).ConfigureAwait(false);

        // OpenXBL's newer profile response is a compact object. Keep support
        // for the older Xbox profileUsers/settings payload below as the
        // service has returned both shapes over its lifetime.
        var directXuid = FlexString(doc.RootElement, "xuid")
                         ?? FlexString(doc.RootElement, "id");
        if (!string.IsNullOrWhiteSpace(directXuid))
        {
            var directGamertag = FlexString(doc.RootElement, "gamertag")
                                ?? FlexString(doc.RootElement, "displayName")
                                ?? "Xbox player";
            var directAvatar = FlexString(doc.RootElement, "profilePicture")
                               ?? FlexString(doc.RootElement, "avatarUrl")
                               ?? FlexString(doc.RootElement, "displayPicRaw");
            var directGamerscore = FlexInt(doc.RootElement, "gamerscore");
            return new XboxAccount(directXuid, directGamertag, directAvatar, directGamerscore);
        }

        if (doc.RootElement.TryGetProperty("profileUsers", out var users))
        {
            foreach (var user in users.EnumerateArray())
            {
                var xuid = FlexString(user, "id") ?? "";
                string gamertag = "", avatar = "";
                var gamerscore = 0;
                if (user.TryGetProperty("settings", out var settings))
                {
                    foreach (var setting in settings.EnumerateArray())
                    {
                        var settingId = FlexString(setting, "id");
                        var value = FlexString(setting, "value") ?? "";
                        switch (settingId)
                        {
                            case "Gamertag": gamertag = value; break;
                            case "GameDisplayPicRaw": avatar = value; break;
                            case "Gamerscore": int.TryParse(value, out gamerscore); break;
                        }
                    }
                }
                if (xuid.Length > 0)
                    return new XboxAccount(xuid, gamertag, avatar.Length > 0 ? avatar : null, gamerscore);
            }
        }

        if (doc.RootElement.TryGetProperty("content_code", out _))
        {
            throw new XboxApiException(
                "OpenXBL returned website content instead of Xbox account data. " +
                "The request did not reach the account API; update the app or try again shortly.",
                kind: ApiFailureKind.MalformedResponse);
        }

        var correlationId = DumpDiagnostic("Account.UnrecognizedShape");
        throw new XboxApiException(
            "OpenXBL accepted the key but returned an unrecognized account response. " +
            "A redacted response-shape report was saved in the diagnostics " +
            $"folder (reference {correlationId}).",
            kind: ApiFailureKind.MalformedResponse);
    }

    /// <summary>
    /// Saves only the structure of the most recent response. Values are removed
    /// before the report reaches disk; the returned ID correlates it to events.ndjson.
    /// </summary>
    private string DumpDiagnostic(string operation, Exception? exception = null) =>
        _diagnostics.WriteResponseShape("Xbox", operation, _responseCapture.Value?.Body, exception);

    public Task<IReadOnlyList<XboxGame>> GetTitleHistoryAsync(CancellationToken ct = default) =>
        ParseGuardAsync("TitleHistory", () => GetTitleHistoryCoreAsync(ct));

    public Task<IReadOnlyDictionary<string, int>> GetPlaytimeMinutesAsync(
        string xuid, IReadOnlyCollection<string> titleIds, CancellationToken ct = default) =>
        ParseGuardAsync("PlayerStats", () => GetPlaytimeMinutesCoreAsync(xuid, titleIds, ct));

    private async Task<IReadOnlyDictionary<string, int>> GetPlaytimeMinutesCoreAsync(
        string xuid, IReadOnlyCollection<string> titleIds, CancellationToken ct)
    {
        var minutes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        // One request accepted the owner's full 995-title library (proved by an
        // exact-count split test, 25 July 2026); the chunk size is a defensive
        // bound only, not an observed service limit.
        foreach (var chunk in titleIds.Where(t => !string.IsNullOrWhiteSpace(t)).Chunk(1000))
        {
            var body = JsonSerializer.Serialize(new
            {
                xuids = new[] { xuid },
                stats = chunk.Select(id => new { name = "MinutesPlayed", titleId = id }).ToArray(),
            });
            using var doc = await PostAsync("player/stats", body, ct).ConfigureAwait(false);
            if (!doc.RootElement.TryGetProperty("statlistscollection", out var collections) ||
                collections.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var collection in collections.EnumerateArray())
            {
                if (!collection.TryGetProperty("stats", out var stats) ||
                    stats.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var stat in stats.EnumerateArray())
                {
                    // A stat without a "value" property means "no playtime
                    // recorded"; titles the stats service does not know are
                    // omitted from the response entirely (both live-observed).
                    var titleId = FlexString(stat, "titleid");
                    if (string.IsNullOrWhiteSpace(titleId)) continue;
                    if (!stat.TryGetProperty("value", out _)) continue;
                    var value = FlexInt(stat, "value");
                    if (value > 0) minutes[titleId] = value;
                }
            }
        }

        return minutes;
    }

    private async Task<IReadOnlyList<XboxGame>> GetTitleHistoryCoreAsync(CancellationToken ct)
    {
        using var doc = await GetPagedAsync("player/titleHistory", "titles", ct).ConfigureAwait(false);
        var games = new List<XboxGame>();
        if (!doc.RootElement.TryGetProperty("titles", out var titles))
            return games;

        foreach (var title in titles.EnumerateArray())
        {
            var titleId = FlexString(title, "titleId");
            var name = DisplayName.Clean(FlexString(title, "name"));
            if (titleId is null || name.Length == 0) continue;

            // Skip non-game entries (apps etc.) when the type field is present.
            if (FlexString(title, "type") is { } type &&
                !type.Contains("Game", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            int achUnlocked = 0, achTotal = 0, scoreEarned = 0, scoreTotal = 0;
            if (title.TryGetProperty("achievement", out var ach))
            {
                achUnlocked = FlexInt(ach, "currentAchievements");
                achTotal = FlexInt(ach, "totalAchievements");
                scoreEarned = FlexInt(ach, "currentGamerscore");
                scoreTotal = FlexInt(ach, "totalGamerscore");
            }

            DateTimeOffset? lastPlayed = null;
            if (title.TryGetProperty("titleHistory", out var history) &&
                FlexString(history, "lastTimePlayed") is { } played &&
                DateTimeOffset.TryParse(played, CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal, out var playedAt))
            {
                lastPlayed = playedAt;
            }

            games.Add(new XboxGame(
                titleId, name, FlexString(title, "displayImage"),
                lastPlayed, achUnlocked, achTotal, scoreEarned, scoreTotal));
        }
        return games;
    }

    /// <summary>
    /// System shells that Xbox Live reports as active titles but are not games: no
    /// achievements to track, a dead View button, and no reason to spend the request
    /// budget polling them. The modern UI reports "Home"/"Online"; an Xbox 360 console
    /// idling on its menu reports "Xbox 360 Dashboard" (owner-observed 25 July 2026).
    /// </summary>
    private static readonly HashSet<string> SystemShellTitleNames =
        new(StringComparer.OrdinalIgnoreCase) { "Home", "Online", "Xbox 360 Dashboard" };

    public Task<XboxPresence> GetPresenceAsync(string xuid, CancellationToken ct = default) =>
        ParseGuardAsync("Presence", () => GetPresenceCoreAsync(xuid, ct));

    private async Task<XboxPresence> GetPresenceCoreAsync(string xuid, CancellationToken ct)
    {
        using var doc = await GetAsync($"{xuid}/presence", ct).ConfigureAwait(false);
        var root = doc.RootElement;
        var entries = root.ValueKind == JsonValueKind.Array
            ? root.EnumerateArray().ToList()
            : [root];

        var activeTitles = new List<XboxActiveTitle>();
        var notActive = new List<XboxListedTitle>();
        var anyOnline = false;

        foreach (var entry in entries)
        {
            var online = FlexString(entry, "state")?.Equals("Online", StringComparison.OrdinalIgnoreCase) == true;
            anyOnline |= online;
            if (!entry.TryGetProperty("devices", out var devices))
                continue;

            foreach (var device in devices.EnumerateArray())
            {
                var deviceType = FlexString(device, "type");
                if (!device.TryGetProperty("titles", out var titles)) continue;
                foreach (var title in titles.EnumerateArray())
                {
                    // The dashboard/home screen also reports as a title; a real
                    // game is Active with Full placement, and system shells are
                    // excluded by name (see SystemShellTitleNames).
                    var state = FlexString(title, "state");
                    var placement = FlexString(title, "placement");
                    var titleName = DisplayName.Clean(FlexString(title, "name"));
                    if (state?.Equals("Active", StringComparison.OrdinalIgnoreCase) == true &&
                        placement?.Equals("Full", StringComparison.OrdinalIgnoreCase) != false &&
                        !SystemShellTitleNames.Contains(titleName) &&
                        FlexString(title, "id") is { } titleId)
                    {
                        if (!activeTitles.Any(t => t.TitleId.Equals(titleId, StringComparison.OrdinalIgnoreCase)))
                            activeTitles.Add(new XboxActiveTitle(titleId, titleName, deviceType));
                    }
                    else if (!SystemShellTitleNames.Contains(titleName) &&
                             FlexString(title, "id") is { } listedId)
                    {
                        // 0.55.108: listed but not counted (Background, Snapped, not Active):
                        // kept so a drop's diagnostics line can say which case it was.
                        notActive.Add(new XboxListedTitle(listedId, state, placement));
                    }
                }
            }
        }
        return new XboxPresence(anyOnline || activeTitles.Count > 0, activeTitles)
        {
            NotActive = [.. notActive.Where(n => !activeTitles.Any(a =>
                a.TitleId.Equals(n.TitleId, StringComparison.OrdinalIgnoreCase)))],
        };
    }

    public Task<XboxSnapshot> GetAchievementsAsync(string xuid, string titleId, int expectedTotal = 0, CancellationToken ct = default) =>
        ParseGuardAsync("Achievements", () => GetAchievementsCoreAsync(xuid, titleId, expectedTotal, ct));

    /// <summary>
    /// <c>GET marketplace/title/{titleId}</c> (0.54.32): the store catalogue product for an Xbox
    /// title id, reduced to one display URL by <see cref="XboxTitleArt.Pick"/>. One request,
    /// through the shared scheduler like every other call; null when the catalogue has no
    /// usable image, which the caller treats as "leave the row artless".
    /// </summary>
    public Task<string?> GetTitleArtAsync(string titleId, CancellationToken ct = default) =>
        ParseGuardAsync("TitleArt", () => GetTitleArtCoreAsync(titleId, ct));

    private async Task<string?> GetTitleArtCoreAsync(string titleId, CancellationToken ct)
    {
        using var doc = await GetAsync($"marketplace/title/{Uri.EscapeDataString(titleId)}", ct)
            .ConfigureAwait(false);
        return XboxTitleArt.Pick(doc.RootElement);
    }

    private async Task<XboxSnapshot> GetAchievementsCoreAsync(string xuid, string titleId, int expectedTotal, CancellationToken ct)
    {
        var legacyKey = $"{xuid}:{titleId}";
        if (_legacySnapshots.TryGetValue(legacyKey, out var knownLegacy))
        {
            try
            {
                using var earnedDoc = await GetPagedAsync(
                    $"achievements/x360/{xuid}/title/{titleId}", "achievements", ct)
                    .ConfigureAwait(false);
                var earnedOverlay = ParseLegacyTitleList(earnedDoc, titleId);
                var refreshed = MergeLegacy(titleId, knownLegacy, earnedOverlay);
                // CR-12: memoize only a COMPLETE snapshot. The memo is the definition list this
                // process will keep re-serving, so caching an incomplete one would make every
                // later poll inherit that incompleteness and suppress pruning for the whole
                // session. Guarded here as well as at the fresh-walk write so a later edit
                // cannot poison it; today `knownLegacy` is already complete, so this is a no-op.
                if (refreshed.IsComplete) _legacySnapshots[legacyKey] = refreshed;
                return refreshed;
            }
            catch (XboxApiException ex) when (!ex.Unauthorized)
            {
                return knownLegacy;
            }
        }

        using var doc = await GetPagedAsync(
            $"achievements/player/{xuid}/{titleId}", "achievements", ct).ConfigureAwait(false);
        var modern = ParseModernAchievements(doc, titleId, out var modernDroppedEmptyId);
        // 0.55.28: the contract-6 group fields, IF OpenXBL forwards them (its July 2026 responses
        // already carried `groupIds: []`, and GetPagedAsync now keeps a top-level `completion`
        // block). Attached only when something group-shaped was present, so a response without
        // them leaves the snapshot exactly as before.
        var groups = XboxAchievementGroupParser.Parse(
            doc.RootElement, titleId, DateTimeOffset.UtcNow, XboxGroupReport.SourceOpenXbl);
        if (groups.GroupIdsPresent || groups.CompletionPresent)
            modern = modern with { Groups = groups };

        // CR-12 (MF3): route selection must stay byte-identical to before the empty-id rule.
        // Empty-id rows used to become definitions, so they counted here; adding them back keeps
        // a healthy modern title on the modern route. Without this a title that satisfies
        // `30 == 30` today would read `29 < 30` and fall into the 360 fallback on EVERY fetch.
        // Note `expectedTotal` (the stored ach_total) is read ONLY to pick the route — it must
        // never reach the completeness flag, which is round 1's fatal lock.
        var routeCount = modern.Defs.Count + modernDroppedEmptyId;
        var looksTruncated = routeCount == 0 || (expectedTotal > 0 && routeCount < expectedTotal);
        if (!looksTruncated)
            return modern;

        // 0.54.49 (owner-found 8 September 2026, Gears of War 4: 165 listed, 200 in title
        // history): a modern title whose list is shorter than the history's count takes this
        // detour on EVERY open — two paid OpenXBL calls and an "EmptyDefinitions" error each
        // time — and both legacy legs answer empty, so it ends in `return modern` regardless.
        // The detour itself stays (CR-13: a partial total must still arm it, because the title
        // leg can carry a fuller list for a truly truncated response); what is remembered, per
        // process, is a title whose BOTH legacy legs ANSWERED with nothing — never a leg that
        // failed, which must be retried. Such a title has no legacy list to find.
        if (modern.Defs.Count > 0 && _legacyEmpty.ContainsKey(legacyKey))
            return modern;

        // Xbox 360 titles (verified live against "Legendary"): the modern
        // endpoint returns nothing, the player/title legacy variant returns
        // the FULL definition list but with every entry marked locked, and the
        // x360 endpoint returns only the player's EARNED records with real
        // unlock times. Merge the last two.
        XboxSnapshot fullDefs;
        try
        {
            using var defsDoc = await GetPagedAsync(
                $"achievements/player/{xuid}/title/{titleId}", "achievements", ct)
                .ConfigureAwait(false);
            fullDefs = ParseLegacyTitleList(defsDoc, titleId);
        }
        catch (XboxApiException) when (modern.Defs.Count > 0)
        {
            return modern; // keep the partial modern list rather than fail
        }

        XboxSnapshot? earned = null;
        XboxApiException? earnedFailure = null;
        try
        {
            using var earnedDoc = await GetPagedAsync(
                $"achievements/x360/{xuid}/title/{titleId}", "achievements", ct)
                .ConfigureAwait(false);
            earned = ParseLegacyTitleList(earnedDoc, titleId);
        }
        catch (XboxApiException ex) when (!ex.Unauthorized)
        {
            // Earned overlay unavailable — definitions still render as locked. The failure is
            // KEPT: if the definitions leg also came back empty there is nothing to render at
            // all, and swallowing it would publish the outage as data (verify-xbox-cache
            // finding 2, 0.48.32).
            earnedFailure = ex;
        }

        if (fullDefs.Defs.Count == 0)
        {
            // 0.54.49: both legs answered, both empty — remembered so the next open of this
            // modern title does not pay for the same two answers. A failed leg is not remembered.
            if (earnedFailure is null && (earned is null || earned.Defs.Count == 0) && modern.Defs.Count > 0)
                _legacyEmpty[legacyKey] = 1;
            else
                DumpDiagnostic("Achievements.Xbox360.EmptyDefinitions");
            // CR-12: `earned` is the x360 EARNED-records endpoint — partial by the endpoint's
            // own identity (see the comment above), not by any stored-state comparison — yet it
            // carried the default complete flag, so saving it deleted every definition it does
            // not list. Marking it incomplete is safe from round 1's fatal lock precisely because
            // the judgement comes from which endpoint answered, never from ach_total.
            if (earned is { Defs.Count: > 0 }) return earned with { IsComplete = false };

            // verify-xbox-cache finding 2 (30 July 2026, 0.48.32): every leg is empty AND the
            // x360 leg actually FAILED — the observed shape of the 28 July envelope-503 wobble.
            // Swallowing that error returned the empty modern parse as a SUCCESS, which the view
            // model rendered as "{game} has no Xbox achievements", blanking the pane and dropping
            // the row's counts while the cache sat intact and unused (its own catch never ran).
            // Rethrow instead — symmetric with the fullDefs guard above (`when
            // (modern.Defs.Count > 0)`): a failure is only swallowed while something better
            // remains to show.
            if (earnedFailure is not null && modern.Defs.Count == 0) throw earnedFailure;

            // The `: modern` fallback stays for the no-error case: reaching it requires
            // looksTruncated, whose input IS ach_total, and forcing that false is the lock.
            return modern;
        }

        // openxbl-1 (audit round 2, CONFIRMED by both lenses, fixed 5 August 2026): on this route
        // the x360 EARNED leg is the ONLY source of unlock state. ParseLegacyTitleList reads
        // `unlocked`/`unlockedOnline`, and the definitions leg reports every entry LOCKED by
        // design (that is the whole reason the two legs are merged). So a walk whose earned leg
        // FAILED knows the definitions and nothing whatsoever about progress — merging it
        // publishes "0 of N unlocked" as data, with IsComplete carried from the definitions walk,
        // which then memoizes below, saves 'notStarted' for every row, and stamps state_synced.
        // For a title with no cached achieved rows nothing regresses to reveal it: defs_complete
        // = 1 makes NeedsRefetch false, so every later open serves the poisoned snapshot and
        // makes no request at all — a permanent 0/70 pane beside a 52/70 library row that
        // re-opening the game cannot clear.
        //
        // The rule is the one this method already applies twice: a leg failure is swallowed only
        // while something better remains to show, and "better" never means fabricated state.
        // Symmetric with the definitions-leg catch above (`when (modern.Defs.Count > 0)`) — a
        // partial MODERN list carries real per-achievement state, so it still wins over failing —
        // and identical to what the memo-warm branch at the top has always done, where the same
        // non-401 failure returns the previous snapshot WITH its unlocks rather than an all-locked
        // one. This is the cold path finally matching the warm path; it can only reach here on the
        // FIRST 360-route fetch of a title in the process.
        //
        // Failing is safe at every caller and is strictly better than the fabrication: the view
        // model's catch falls back to the cache (the real unlocks) and only messages when nothing
        // is cached; the polling watcher backs off; the RTA reconcile is explicitly fail-soft. An
        // earned leg that ANSWERS with an empty list is untouched — that is a title with nothing
        // earned yet, and all-locked is the correct answer for it.
        if (earnedFailure is not null)
        {
            if (modern.Defs.Count > 0) return modern;
            throw earnedFailure;
        }

        var merged = MergeLegacy(titleId, fullDefs, earned);
        if (merged.IsComplete) _legacySnapshots[legacyKey] = merged;
        return merged;
    }

    private static XboxSnapshot MergeLegacy(string titleId, XboxSnapshot fullDefs, XboxSnapshot? earned)
    {
        var defs = new List<XboxAchievementDef>(fullDefs.Defs);
        var state = new Dictionary<string, XboxAchievementState>(fullDefs.PlayerState, StringComparer.OrdinalIgnoreCase);

        if (earned is not null)
        {
            var known = defs.Select(d => d.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var extra in earned.Defs.Where(d => !known.Contains(d.Id)))
                defs.Add(extra);
            foreach (var earnedState in earned.PlayerState.Values.Where(s => s.Unlocked))
                state[earnedState.Key] = earnedState;
        }

        // CR-12: the merged flag follows the DEFINITIONS walk ALONE, and is deliberately NOT
        // AND-ed with the earned overlay's. The overlay can only ADD definitions — the loop above
        // has no removal path — so a row it could not read is no reason to withhold a prune.
        // AND-ing them would let noise on the x360 EARNED endpoint disable pruning for this title
        // on every route, in every process, with nothing that ever clears it: the exact
        // stale-forever shape this design exists to avoid. Do not "tidy" this into an AND.
        return new XboxSnapshot(titleId, defs, state, DateTimeOffset.UtcNow, fullDefs.IsComplete);
    }

    /// <summary>
    /// CR-12: a response is complete only when every row it shipped became a definition.
    /// The flag is derived ONLY from this response — never from stored state. A flag fed by a
    /// monotone database column (<c>ach_total</c> is a permanent high-water mark) could never
    /// clear, which would disable pruning forever on exactly the titles that need it.
    /// </summary>
    /// <param name="droppedEmptyId">
    /// Rows dropped ONLY by the new empty-id rule, reported separately so the caller can keep
    /// route selection byte-identical to before CR-12. <c>looksTruncated</c> compares the parsed
    /// count against the stored total, so silently shrinking that count would push healthy modern
    /// titles down the Xbox 360 fallback on every fetch — two extra metered calls per poll and a
    /// possible SCID flip to the hardcoded "x360", which rewrites every state key.
    /// </param>
    private static XboxSnapshot ParseModernAchievements(
        JsonDocument doc, string titleId, out int droppedEmptyId)
    {
        var defs = new List<XboxAchievementDef>();
        var state = new Dictionary<string, XboxAchievementState>(StringComparer.OrdinalIgnoreCase);
        var dropped = 0;
        droppedEmptyId = 0;

        if (doc.RootElement.TryGetProperty("achievements", out var achievements))
        {
            foreach (var a in achievements.EnumerateArray())
            {
                var id = FlexString(a, "id");
                // Emptiness matters as much as absence: FlexString returns "" for a JSON empty
                // string, so the old `id is null` test ACCEPTED `"id": ""` and stored the row
                // under the invented key "{scid}:", collapsing rows together via ON CONFLICT.
                // That was the one shape the parser demonstrably could not read, and it reported
                // a clean response while destroying cached definitions.
                if (string.IsNullOrWhiteSpace(id))
                {
                    dropped++;
                    if (id is not null) droppedEmptyId++;
                    continue;
                }
                // A row with an id but no serviceConfigId is NORMAL, not a drop — the legacy walk
                // hardcodes "x360" — so scid absence must never increment the counter.
                var scid = FlexString(a, "serviceConfigId") ?? "";

                var gamerscore = 0;
                if (a.TryGetProperty("rewards", out var rewards))
                {
                    foreach (var reward in rewards.EnumerateArray())
                    {
                        if (FlexString(reward, "type")?.Equals("Gamerscore", StringComparison.OrdinalIgnoreCase) == true)
                            gamerscore = FlexInt(reward, "value");
                    }
                }

                var icon = "";
                if (a.TryGetProperty("mediaAssets", out var media))
                {
                    foreach (var asset in media.EnumerateArray())
                    {
                        if (FlexString(asset, "type")?.Equals("Icon", StringComparison.OrdinalIgnoreCase) == true &&
                            FlexString(asset, "url") is { } url)
                        {
                            icon = url;
                            break;
                        }
                    }
                }

                double? rarity = null;
                if (a.TryGetProperty("rarity", out var rarityEl))
                {
                    var pct = FlexDouble(rarityEl, "currentPercentage");
                    if (pct > 0) rarity = pct;
                }

                DateTimeOffset? unlockTime = null;
                double? progressCurrent = null, progressTarget = null;
                string? progressKind = null;
                var sawRequirements = false;
                if (a.TryGetProperty("progression", out var progression))
                {
                    if (FlexString(progression, "timeUnlocked") is { } time &&
                        DateTimeOffset.TryParse(time, CultureInfo.InvariantCulture,
                            DateTimeStyles.AdjustToUniversal, out var unlocked) &&
                        unlocked.Year > 2000)
                    {
                        unlockTime = unlocked;
                    }
                    if (progression.TryGetProperty("requirements", out var requirements))
                    {
                        // 0.54.50: every requirement goes to the ONE shared picker, with the
                        // service's operationType — the zero-GUID pseudo-requirement is dropped
                        // there (owner-reported, probe-settled), a lone rule keeps its numbers
                        // (lower-is-better when the service says MINIMUM), several rules become
                        // met-of-total the way the game itself counts them.
                        var rules = new List<XboxProgressRequirements.Requirement>();
                        foreach (var req in requirements.EnumerateArray())
                        {
                            sawRequirements = true;
                            rules.Add(new XboxProgressRequirements.Requirement(
                                FlexString(req, "id"), FlexDouble(req, "current"), FlexDouble(req, "target"),
                                FlexString(req, "operationType")));
                        }
                        var picked = XboxProgressRequirements.Pick(rules);
                        progressCurrent = picked.Current;
                        progressTarget = picked.Target;
                        progressKind = picked.Kind;
                    }
                }
                // Requirements were present but none real: the response has
                // POSITIVELY said there is no tracking, so the save may clear a
                // stale fake bar written by earlier app versions.
                var progressKnownAbsent = sawRequirements && progressTarget is null;

                var progressState = FlexString(a, "progressState") ?? "unknown";
                defs.Add(new XboxAchievementDef(
                    id, scid,
                    FlexString(a, "name") ?? id,
                    FlexString(a, "description") ?? "",
                    FlexString(a, "lockedDescription") ?? "",
                    a.TryGetProperty("isSecret", out var secret) && secret.ValueKind == JsonValueKind.True,
                    icon, gamerscore, rarity));

                var key = $"{scid}:{id}";
                state[key] = new XboxAchievementState(
                    id, scid,
                    progressState.Equals("Achieved", StringComparison.OrdinalIgnoreCase) ? "achieved"
                        : progressState.Equals("InProgress", StringComparison.OrdinalIgnoreCase) ? "inProgress"
                        : progressState.Equals("NotStarted", StringComparison.OrdinalIgnoreCase) ? "notStarted"
                        : "unknown",
                    unlockTime, progressCurrent, progressTarget, progressKnownAbsent, progressKind);
            }
        }
        return new XboxSnapshot(titleId, defs, state, DateTimeOffset.UtcNow, dropped == 0);
    }

    /// <summary>
    /// Parses the legacy Xbox 360 achievement shape shared by
    /// achievements/player/{xuid}/title/{titleId} (full definitions, all
    /// flagged locked) and achievements/x360/{xuid}/title/{titleId} (earned
    /// records only). Shape captured from a live response on 12 July 2026:
    /// id (number), name, unlocked (bool), isSecret, gamerscore, description,
    /// lockedDescription, imageId, timeUnlocked (placeholder date when
    /// locked), rarity.currentPercentage.
    /// </summary>
    private static XboxSnapshot ParseLegacyTitleList(JsonDocument doc, string titleId)
    {
        var defs = new List<XboxAchievementDef>();
        var state = new Dictionary<string, XboxAchievementState>(StringComparer.OrdinalIgnoreCase);
        var dropped = 0;

        if (doc.RootElement.TryGetProperty("achievements", out var achievements))
        {
            foreach (var a in achievements.EnumerateArray())
            {
                var id = FlexString(a, "id");
                // Same emptiness rule as the modern parser — see ParseModernAchievements.
                if (string.IsNullOrWhiteSpace(id)) { dropped++; continue; }

                var unlocked =
                    (a.TryGetProperty("unlocked", out var u) && u.ValueKind == JsonValueKind.True) ||
                    (a.TryGetProperty("unlockedOnline", out var uo) && uo.ValueKind == JsonValueKind.True);

                // Locked entries carry a placeholder timestamp — trust it only
                // on unlocked rows.
                DateTimeOffset? unlockTime = null;
                if (unlocked &&
                    FlexString(a, "timeUnlocked") is { } time &&
                    DateTimeOffset.TryParse(time, CultureInfo.InvariantCulture,
                        DateTimeStyles.AdjustToUniversal, out var at) && at.Year > 2005)
                {
                    unlockTime = at;
                }

                // Classic 360 tile URL (verified live: returns image/png).
                var icon = "";
                var imageId = FlexInt(a, "imageId");
                if (imageId > 0 && uint.TryParse(titleId, out var titleNum))
                    icon = $"http://image.xboxlive.com/global/t.{titleNum:x}/ach/0/{imageId:x}";

                double? rarity = null;
                if (a.TryGetProperty("rarity", out var rarityEl))
                {
                    var pct = FlexDouble(rarityEl, "currentPercentage");
                    if (pct > 0) rarity = pct;
                }

                defs.Add(new XboxAchievementDef(
                    id, "x360",
                    FlexString(a, "name") ?? id,
                    FlexString(a, "description") ?? "",
                    FlexString(a, "lockedDescription") ?? "",
                    a.TryGetProperty("isSecret", out var secret) && secret.ValueKind == JsonValueKind.True,
                    icon,
                    FlexInt(a, "gamerscore"),
                    rarity));

                var entry = new XboxAchievementState(
                    id, "x360", unlocked ? "achieved" : "notStarted", unlockTime, null, null);
                state[entry.Key] = entry;
            }
        }
        return new XboxSnapshot(titleId, defs, state, DateTimeOffset.UtcNow, dropped == 0);
    }

    /// <summary>
    /// Mints a one-shot Microsoft RTA connect URI from OpenXBL's documented /rta endpoint
    /// (probe-verified 8 Aug 2026: the nonce-authorized socket accepts the account-level
    /// richpresence subscription that direct XSTS auth refuses). One budgeted request per
    /// call; the nonce is single-use, so every presence (re)connect mints afresh. Rides
    /// the same boundary as every other call — scheduler wait, rate-limit capture,
    /// envelope unwrap, outage recording — with zero special cases.
    /// </summary>
    public async Task<Uri> GetRtaConnectUriAsync(CancellationToken ct = default)
    {
        using var doc = await GetAsync("rta", ct).ConfigureAwait(false);
        var nonce = doc.RootElement.ValueKind == JsonValueKind.Object
            && doc.RootElement.TryGetProperty("nonce", out var el)
            && el.ValueKind == JsonValueKind.String
                ? el.GetString()
                : null;
        if (string.IsNullOrWhiteSpace(nonce))
        {
            throw new XboxApiException(
                "OpenXBL's RTA response carried no connection nonce.",
                kind: ApiFailureKind.MalformedResponse);
        }
        return new Uri($"wss://rta.xboxlive.com/connect?nonce={Uri.EscapeDataString(nonce)}");
    }

    private Task<JsonDocument> GetAsync(string path, CancellationToken ct) =>
        RequestAsync(HttpMethod.Get, path, jsonBody: null, ct);

    /// <summary>POST with a JSON body through the same scheduler, rate-limit capture,
    /// envelope unwrap, and error classification as every GET.</summary>
    private Task<JsonDocument> PostAsync(string path, string jsonBody, CancellationToken ct) =>
        RequestAsync(HttpMethod.Post, path, jsonBody, ct);

    /// <summary>
    /// The client's single HTTP boundary, so recording here counts every caller —
    /// watcher, RTA reconciles, library sync, and manual refreshes alike (the
    /// outage dot's aggregation point, FeatureRequests #3). Caller cancellation
    /// passes through unrecorded: shutdown is not evidence about the service.
    /// </summary>
    private async Task<JsonDocument> RequestAsync(
        HttpMethod method, string path, string? jsonBody, CancellationToken ct)
    {
        try
        {
            var doc = await RequestCoreAsync(method, path, jsonBody, ct).ConfigureAwait(false);
            _health.RecordSuccess(ServiceHealthTracker.Xbox);
            return doc;
        }
        catch (XboxApiException ex)
        {
            _health.RecordFailure(ServiceHealthTracker.Xbox, ex.Kind, ex.Message);
            throw;
        }
    }

    private async Task<JsonDocument> RequestCoreAsync(
        HttpMethod method, string path, string? jsonBody, CancellationToken ct)
    {
        await _requests.WaitAsync(ct).ConfigureAwait(false);
        using var request = new HttpRequestMessage(method, $"{BaseUrl}/{path}");
        request.Headers.Add("X-Authorization", _apiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (jsonBody is not null)
            request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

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
            throw new XboxApiException(
                "The OpenXBL request timed out.", kind: ApiFailureKind.Timeout, inner: ex);
        }
        catch (HttpRequestException ex)
        {
            throw new XboxApiException(
                "Could not reach OpenXBL (xbl.io). Check your internet connection.",
                kind: ApiFailureKind.TransientNetwork, inner: ex);
        }

        using (response)
        {
            // Every OpenXBL response carries the key's remaining hourly balance
            // (their documented X-RateLimit-Remaining header). Capture before any
            // status handling so successes, envelope errors, and 429s all count.
            if (response.Headers.TryGetValues("X-RateLimit-Remaining", out var rateValues) &&
                int.TryParse(rateValues.FirstOrDefault(), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var rateRemaining) &&
                rateRemaining >= 0)
            {
                XboxRateLimit.Record(rateRemaining, DateTimeOffset.UtcNow);
            }

            if (response.IsSuccessStatusCode)
            {
                JsonDocument doc;
                try { doc = JsonDocument.Parse(body); }
                catch (JsonException ex)
                {
                    var correlationId = DumpDiagnostic("Http.Parse", ex);
                    throw new XboxApiException(
                        "OpenXBL returned a response the app couldn't parse. A redacted response-shape " +
                        $"report was saved in the diagnostics folder (reference {correlationId}).",
                        kind: ApiFailureKind.MalformedResponse, inner: ex);
                }

                // OpenXBL wraps responses in an envelope: {"content": <payload>,
                // "code": <status>}. Verified against a real account response —
                // code 200 carries the actual data inside "content"; anything
                // else carries an explanation there instead.
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("code", out var codeEl) &&
                    doc.RootElement.TryGetProperty("content", out var contentEl))
                {
                    var code = codeEl.ValueKind == JsonValueKind.Number
                        ? codeEl.GetRawText()
                        : codeEl.GetString() ?? "?";
                    if (code == "200")
                    {
                        var inner = JsonDocument.Parse(contentEl.GetRawText());
                        doc.Dispose();
                        return inner;
                    }

                    var message = contentEl.ValueKind == JsonValueKind.String
                        ? DiagnosticLog.RedactText(
                            contentEl.GetString() ?? "unspecified error", 260)
                        : "structured error response";
                    doc.Dispose();
                    DumpDiagnostic("Http.EnvelopeError");

                    // Known envelope codes that mean the key/plan is dead and only the
                    // user can fix it (M-10): 28 = "Your API pass has expired." (live-
                    // observed), 401/403 = auth failures wrapped in a 200 envelope.
                    // These must stop automatic sync, not retry forever at max backoff.
                    if (code is "28" or "401" or "403")
                        throw new XboxApiException(
                            $"OpenXBL says: \"{message}\" (code {code}). Renew your API pass or " +
                            "regenerate the key at xbl.io, then use Test & Save in Settings.",
                            unauthorized: true);

                    // OpenXBL wraps UPSTREAM failures in the same 200 envelope, and those codes
                    // carry the same meaning as the HTTP equivalents handled below — so they must
                    // be classified the same way. Live-probed 28 July 2026: two Xbox 360 titles
                    // returned envelope code 503 intermittently (one of them answered normally
                    // once and then 503'd twice within a minute) while a modern title answered
                    // fully seconds later. Before this, every such code fell through to the
                    // credential advice below with kind Unknown, which was wrong twice over: it
                    // told the owner to regenerate a perfectly good key during someone else's
                    // outage, and Unknown is not in IsTransient, so the retry and circuit-breaker
                    // paths treated a passing wobble as a durable failure.
                    if (int.TryParse(code, CultureInfo.InvariantCulture, out var envelopeCode))
                    {
                        if (envelopeCode >= 500)
                            throw new XboxApiException(
                                $"OpenXBL is having trouble right now (code {envelopeCode}). This is " +
                                "on their side. Your key and your account are fine. Xbox data will " +
                                "refresh once the service recovers.",
                                kind: ApiFailureKind.Service);

                        if (envelopeCode == 429)
                            throw new XboxApiException(
                                "OpenXBL rate limit reached, pausing Xbox sync briefly.",
                                retryAfter: Services.RetryTiming.ClampRetryAfter(
                                    response.Headers.RetryAfter?.Delta) ?? TimeSpan.FromMinutes(5));
                    }

                    // Anything else really is most likely the key or the plan.
                    throw new XboxApiException($"OpenXBL says: \"{message}\" (code {code}). " +
                        "Check your OpenXBL profile at xbl.io. This usually means the API plan/pass " +
                        "isn't active or the key needs regenerating.");
                }

                return doc;
            }

            switch (response.StatusCode)
            {
                case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                    throw new XboxApiException(
                        "OpenXBL rejected the API key. Generate a new key at xbl.io and reconnect.",
                        unauthorized: true);
                case HttpStatusCode.TooManyRequests:
                    // A past HTTP date or skewed clock must not yield a negative or
                    // multi-hour wait (M-10): clamp, then fall back to five minutes.
                    var retryAfter = Services.RetryTiming.ClampRetryAfter(
                        response.Headers.RetryAfter?.Delta
                        ?? (response.Headers.RetryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : null));
                    throw new XboxApiException(
                        "OpenXBL rate limit reached, pausing Xbox sync briefly.",
                        retryAfter: retryAfter ?? TimeSpan.FromMinutes(5));
                case HttpStatusCode.NotFound:
                    throw new XboxApiException(
                        "OpenXBL has no data for this request (unsupported or legacy title).",
                        kind: ApiFailureKind.Unsupported);
                default:
                    throw new XboxApiException(
                        $"OpenXBL error {(int)response.StatusCode} ({response.ReasonPhrase}).",
                        kind: response.StatusCode >= HttpStatusCode.InternalServerError
                            ? ApiFailureKind.Service
                            : ApiFailureKind.Unknown);
            }
        }
    }

    private async Task<JsonDocument> GetPagedAsync(
        string basePath, string collectionProperty, CancellationToken ct)
    {
        const int maxPages = 100;
        var items = new List<JsonElement>();
        var seenTokens = new HashSet<string>(StringComparer.Ordinal);
        string? token = null;
        int? declaredTotal = null;
        // 0.55.28: a top-level `completion` block (the contract-6 group verdicts) rides along
        // from whichever page carries it. Before this the rebuilt document held ONLY the
        // collection, so any such block OpenXBL forwarded was dropped unread.
        JsonElement? completion = null;

        for (var page = 0; page < maxPages; page++)
        {
            var path = token is null
                ? basePath
                : $"{basePath}{(basePath.Contains('?') ? '&' : '?')}continuationToken={Uri.EscapeDataString(token)}";
            using var doc = await GetAsync(path, ct).ConfigureAwait(false);
            var root = doc.RootElement;
            if (root.TryGetProperty(collectionProperty, out var collection) &&
                collection.ValueKind == JsonValueKind.Array)
            {
                items.AddRange(collection.EnumerateArray().Select(item => item.Clone()));
            }
            if (completion is null && root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("completion", out var completionEl))
            {
                completion = completionEl.Clone();
            }

            var paging = root.TryGetProperty("pagingInfo", out var pagingInfo) &&
                         pagingInfo.ValueKind == JsonValueKind.Object
                ? pagingInfo
                : root;
            declaredTotal ??= FlexNullableInt(paging, "totalRecords")
                              ?? FlexNullableInt(root, "totalItemCount");
            var next = FlexString(paging, "continuationToken")
                       ?? FlexString(paging, "nextPageToken");
            if (string.IsNullOrWhiteSpace(next))
            {
                if (declaredTotal is { } total && items.Count < total)
                    throw new XboxApiException(
                        $"OpenXBL returned only {items.Count} of {total} {collectionProperty}; the complete cache was preserved.");
                return BuildCollectionDocument(collectionProperty, items, completion);
            }

            if (!seenTokens.Add(next))
                throw new XboxApiException(
                    $"OpenXBL repeated a continuation token while paging {collectionProperty}; the complete cache was preserved.");
            token = next;
        }

        throw new XboxApiException(
            $"OpenXBL exceeded the {maxPages}-page safety limit for {collectionProperty}; the complete cache was preserved.");
    }

    private static JsonDocument BuildCollectionDocument(
        string collectionProperty, IReadOnlyList<JsonElement> items, JsonElement? completion = null)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WritePropertyName(collectionProperty);
            writer.WriteStartArray();
            foreach (var item in items) item.WriteTo(writer);
            writer.WriteEndArray();
            if (completion is { } block)
            {
                writer.WritePropertyName("completion");
                block.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        return JsonDocument.Parse(stream.ToArray());
    }

    private static int? FlexNullableInt(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var number) => number,
            JsonValueKind.String when int.TryParse(value.GetString(), out var parsed) => parsed,
            _ => null,
        };
    }

    private static string? FlexString(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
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

    private static double FlexDouble(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value)) return 0;
        return value.ValueKind switch
        {
            JsonValueKind.Number => value.GetDouble(),
            JsonValueKind.String => double.TryParse(value.GetString(), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var parsed) ? parsed : 0,
            _ => 0,
        };
    }

    private sealed class ResponseCapture
    {
        internal string? Body { get; set; }
    }
}
