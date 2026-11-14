using AchievementTracker.Core.Models;
using AchievementTracker.Core.Steam;
using AchievementTracker.Core.Storage;

namespace AchievementTracker.Core.Providers;

/// <summary>
/// Steam implementation of <see cref="IAchievementProvider"/>. Fetches live data
/// from the Steam Web API, mirrors it into the local cache, and falls back to
/// the cache when Steam is unreachable.
/// </summary>
public sealed class SteamAchievementProvider : IAchievementProvider
{
    private readonly SteamWebApiClient _client;
    private readonly string _steamId64;
    private readonly Services.SteamProvisionalUnlocks? _provisionalUnlocks;
    private readonly SteamLocalSource? _localSource;

    public SteamAchievementProvider(SteamWebApiClient client, CacheDb cache, string steamId64,
        Services.SteamProvisionalUnlocks? provisionalUnlocks = null,
        SteamLocalSource? localSource = null)
    {
        _client = client;
        Cache = cache;
        _steamId64 = steamId64;
        _provisionalUnlocks = provisionalUnlocks;
        _localSource = localSource;
    }

    public string PlatformId => "steam";

    /// <summary>
    /// Local mode (0.54.16): player state comes from this PC's Steam client files because
    /// the profile's game details are not public; the player endpoint and the community
    /// pages are never called. Definitions and rarity still come from the two public
    /// per-game endpoints.
    /// </summary>
    public bool LocalMode => _localSource is not null;

    public CacheDb Cache { get; }

    public async Task<ProviderResult<IReadOnlyList<OwnedGame>>> GetOwnedGamesAsync(CancellationToken ct = default)
    {
        try
        {
            var games = await _client.GetOwnedGamesAsync(_steamId64, ct).ConfigureAwait(false);
            // CR-11: Steam answers 200 with no `games` array when the profile's Game
            // details are private (and on some otherwise incomplete responses), which is
            // indistinguishable from a genuinely empty account. Publishing that as live
            // cleared the visible library, reported "Loaded 0 games", stamped Steam freshly
            // refreshed and started a background sync — and it did NOT clear on restart,
            // because startup takes this same path and gets the same answer. The rows on
            // disk were always safe (the membership stamp below refuses an empty set —
            // do NOT name that method in prose here: the M-11 check pins exactly one
            // textual occurrence of it in this file as "exactly one call site"), so the
            // view is now protected by the same rule: an empty live answer never
            // replaces a non-empty cache. Deliberately not keyed on an explicit
            // `game_count: 0` — Steam does not reliably supply one. A real zero-game
            // account still loads empty, because there is nothing cached to preserve.
            if (games.Count == 0)
            {
                var preserved = Cache.GetOwnedGames(_steamId64);
                if (preserved.Count > 0)
                {
                    return new ProviderResult<IReadOnlyList<OwnedGame>>(
                        preserved,
                        DataProvenance.CacheFallback,
                        new SteamApiException(
                            "Steam returned no games, which usually means the profile's " +
                            "Game details are not public.",
                            ApiFailureKind.Privacy));
                }
            }
            Cache.UpsertOwnedGames(_steamId64, games);
            // Membership marking is only valid here: this is the complete owned-games list
            // from a live response, never a partial page or a cached fallback (M-11).
            Cache.MarkSteamLibraryMembership(_steamId64, games.Select(g => g.AppId));
            return new ProviderResult<IReadOnlyList<OwnedGame>>(games, DataProvenance.Live);
        }
        catch (SteamApiException ex)
        {
            var cached = Cache.GetOwnedGames(_steamId64);
            if (cached.Count > 0)
                return new ProviderResult<IReadOnlyList<OwnedGame>>(cached, DataProvenance.CacheFallback, ex);
            throw;
        }
    }

    public async Task<ProviderResult<GameAchievementSnapshot>> GetGameAchievementsAsync(uint appId, CancellationToken ct = default)
    {
        if (_localSource is not null)
            return await GetLocalGameAchievementsAsync(appId, ct).ConfigureAwait(false);

        try
        {
            var schemaTask = _client.GetSchemaForGameAsync(appId, ct);
            var stateTask = _client.GetPlayerAchievementsAsync(_steamId64, appId, ct);
            var percentTask = _client.GetGlobalPercentagesAsync(appId, ct);
            var progressTask = CommunityProgress.FetchAsync(_client.Http, _steamId64, appId, ct);
            await Task.WhenAll(schemaTask, stateTask, percentTask, progressTask).ConfigureAwait(false);

            var state = stateTask.Result.ToDictionary(a => a.ApiName, StringComparer.OrdinalIgnoreCase);

            // 0.52.64's pane-load confirm, moved to the RAW boundary (found 14 Aug 2026 by
            // Fix B's own check): the confirm used to run in the view model against the
            // MERGED snapshot returned below — whose monotonic merge restores our own
            // durable local unlock — so a pending row confirmed ITSELF on any pane load,
            // with no evidence from Steam at all. Only this list, Steam's verbatim answer,
            // may retire a caveat; the merge two steps down exists precisely because this
            // list can lag it.
            _provisionalUnlocks?.Confirm(appId, stateTask.Result);

            // Attach the community page's counters, matched by API name (or, from the old
            // page, by display name, unique names only).
            foreach (var progress in MatchProgress(schemaTask.Result, progressTask.Result))
            {
                if (state.TryGetValue(progress.ApiName, out var existing))
                {
                    state[progress.ApiName] = existing with
                    {
                        ProgressCurrent = progress.Current,
                        ProgressTarget = progress.Target,
                    };
                }
            }

            var isComplete = schemaTask.Result.Count == state.Count;
            var snapshot = new GameAchievementSnapshot(
                appId,
                schemaTask.Result,
                state,
                percentTask.Result,
                DateTimeOffset.UtcNow,
                isComplete);

            if (snapshot.Defs.Count > 0)
            {
                Cache.SaveSnapshot(_steamId64, snapshot);
                // CacheDb applies the monotonic merge rules (an API response may
                // lag behind Steam's local unlock notification). Return that
                // persisted view so the UI cannot repaint a confirmed unlock as
                // locked even though storage correctly preserved it.
                if (Cache.TryLoadSnapshot(_steamId64, appId) is { } persisted)
                    snapshot = persisted with
                    {
                        FetchedAt = snapshot.FetchedAt,
                        IsComplete = snapshot.IsComplete,
                    };
            }
            if (!isComplete)
            {
                var failure = new SteamApiException(
                    "Steam returned an incomplete achievement snapshot; the last complete cache was preserved.",
                    ApiFailureKind.MalformedResponse);
                return new ProviderResult<GameAchievementSnapshot>(
                    Cache.TryLoadSnapshot(_steamId64, appId) ?? snapshot, DataProvenance.CacheFallback, failure);
            }
            return new ProviderResult<GameAchievementSnapshot>(snapshot, DataProvenance.Live);
        }
        catch (SteamApiException ex)
        {
            var cached = Cache.TryLoadSnapshot(_steamId64, appId);
            if (cached is not null)
                return new ProviderResult<GameAchievementSnapshot>(cached, DataProvenance.CacheFallback, ex);
            // A privacy refusal keeps wording the user can act on (0.55.3). The generic line
            // below used to replace it, so a friend saw the useful message for about thirty
            // minutes before the watcher's retry line buried it under "nothing is cached".
            throw new SteamApiException(
                ex.Kind == ApiFailureKind.Privacy
                    ? PrivacyRefusalMessage
                    : "Could not load achievements from Steam and nothing is cached for this game yet.",
                ex.Kind, ex.RetryAfter, ex);
        }
    }

    /// <summary>
    /// What the game pane and the watcher say when Steam refuses a game for privacy and nothing
    /// is cached. It reports Steam's claim rather than asserting it: Steam can answer 403
    /// "not public" for a single app on a public profile (bug SDHJ9Z), and this layer cannot
    /// corroborate either way.
    /// </summary>
    public const string PrivacyRefusalMessage =
        "Steam won't share this game's achievements. It says your Game details aren't public. " +
        "Set them to Public, or turn on local mode in Settings → Steam.";

    /// <summary>
    /// Local mode's snapshot (0.54.16): definitions and rarity from the two public per-game
    /// endpoints, state from this PC's Steam client files. The player endpoint and the
    /// community scrape sit behind the profile's privacy wall and are never called. A game
    /// with no local data returns a complete snapshot with EMPTY state — the pane renders
    /// the listed achievements in the ordinary locked style and the caller says progress is
    /// unknown (owner decision, 28 August 2026) — while a game with data returns the account
    /// truth this PC holds, persisted through the same monotonic merge as a live response,
    /// with the schema's count as the authoritative total (local files may list fewer).
    /// </summary>
    private async Task<ProviderResult<GameAchievementSnapshot>> GetLocalGameAchievementsAsync(
        uint appId, CancellationToken ct)
    {
        try
        {
            var schemaTask = _client.GetSchemaForGameAsync(appId, ct);
            var percentTask = _client.GetGlobalPercentagesAsync(appId, ct);
            await Task.WhenAll(schemaTask, percentTask).ConfigureAwait(false);
            var defs = schemaTask.Result;

            var localState = _localSource!.TryReadState(appId);
            var state = (localState ?? [])
                .ToDictionary(a => a.ApiName, StringComparer.OrdinalIgnoreCase);
            var snapshot = new GameAchievementSnapshot(
                appId, defs, state, percentTask.Result, DateTimeOffset.UtcNow);

            // Local files showing the unlock is the only confirmation this mode can ever
            // have — it retires a caveat left over from an API-mode session.
            if (localState is not null)
                _provisionalUnlocks?.Confirm(appId, localState);

            if (defs.Count > 0)
            {
                Cache.SaveSnapshot(_steamId64, snapshot);
                if (localState is not null)
                    Cache.UpdateGameCounts(_steamId64, appId,
                        localState.Count(a => a.Unlocked), defs.Count);
                else
                    Cache.UpdateGameTotalOnly(_steamId64, appId, defs.Count);
                // The persisted view carries the monotonic merge — an unlock cached from an
                // earlier public-profile sync survives a local read that no longer sees it.
                if (Cache.TryLoadSnapshot(_steamId64, appId) is { } persisted)
                    snapshot = persisted with
                    {
                        FetchedAt = snapshot.FetchedAt,
                        IsComplete = snapshot.IsComplete,
                    };
            }
            return new ProviderResult<GameAchievementSnapshot>(snapshot, DataProvenance.Live);
        }
        catch (SteamApiException ex)
        {
            var cached = Cache.TryLoadSnapshot(_steamId64, appId);
            if (cached is not null)
                return new ProviderResult<GameAchievementSnapshot>(cached, DataProvenance.CacheFallback, ex);
            throw new SteamApiException(
                "Could not load achievements from Steam and nothing is cached for this game yet.",
                ex.Kind, ex.RetryAfter, ex);
        }
    }

    /// <summary>
    /// Cached snapshot for the instant first paint (owner request, 21 July 2026): lets the
    /// Steam view match Xbox/PlayStation presentation. Null when the game was never synced.
    /// Purely a read — no freshness stamp, no API traffic.
    /// </summary>
    public GameAchievementSnapshot? GetCachedGameAchievements(uint appId) =>
        Cache.TryLoadSnapshot(_steamId64, appId);

    /// <summary>
    /// Real descriptions for hidden achievements whose schema entry has none, keyed by
    /// API name. Steam's public keyless schema first (0.55.97): it needs no profile, so it
    /// serves local mode too. The community XML feed is the fallback when that answers
    /// nothing; the feed sits behind the same privacy wall as the player API, so local mode
    /// never calls it. Best-effort: an empty map means the caller keeps its placeholder text.
    /// </summary>
    /// <summary>
    /// The game's Steam achievement sets from the public keyless schema (0.55.102), over the
    /// client's own HttpClient but never through its keyed request path: no key is sent and a
    /// failure does not count toward the Steam outage indicator. Null on any failure.
    /// </summary>
    public Task<SteamSetSchema?> GetAchievementSetsAsync(uint appId, CancellationToken ct = default) =>
        SteamAchievementSetParser.FetchAsync(_client.Http, appId, ct);

    /// <summary>
    /// Steam's per-set verdict for this player (0.55.104), from the community achievements page
    /// the counters already come from. Null when it cannot be read: local mode (the page sits
    /// behind the privacy wall), a private profile, a failure, or a page with no set block.
    /// </summary>
    public async Task<IReadOnlyList<SteamSetProgress>?> GetSetProgressAsync(uint appId, CancellationToken ct = default)
    {
        if (LocalMode) return null;
        var page = await CommunityProgress.FetchAsync(_client.Http, _steamId64, appId, ct).ConfigureAwait(false);
        return page.Sets;
    }

    public async Task<IReadOnlyDictionary<string, string>> GetHiddenAchievementDetailsAsync(
        uint appId, CancellationToken ct = default)
    {
        var keyless = await SteamKeylessSchema.FetchDescriptionsAsync(_client.Http, appId, ct)
            .ConfigureAwait(false);
        if (keyless.Count > 0 || LocalMode) return keyless;
        return await CommunityHiddenDetails.FetchAsync(_client.Http, _steamId64, appId, ct)
            .ConfigureAwait(false);
    }

    /// <summary>Lightweight poll of just the player's locked/unlocked state (used by the unlock
    /// watcher). Local mode reads this PC's Steam client files instead — an empty list means
    /// "nothing known locally", which the watcher's monotonic baseline handling absorbs.</summary>
    public Task<IReadOnlyList<PlayerAchievement>> GetPlayerStateAsync(uint appId, CancellationToken ct = default) =>
        _localSource is { } local
            ? Task.FromResult(local.TryReadState(appId) ?? (IReadOnlyList<PlayerAchievement>)[])
            : _client.GetPlayerAchievementsAsync(_steamId64, appId, ct);

    /// <summary>
    /// Reloads the Steam Community progress counters without refetching schema, rarity, or unlock
    /// state. The community page is best-effort and may return no counters when Steam has not
    /// published them yet or the game does not expose tracked progress.
    /// </summary>
    public async Task<IReadOnlyList<AchievementProgress>> GetGameProgressAsync(
        uint appId, IReadOnlyList<AchievementDef> defs, CancellationToken ct = default)
    {
        // Local mode: the community page is behind the privacy wall — no counters exist.
        if (LocalMode) return [];
        var progress = await CommunityProgress.FetchAsync(_client.Http, _steamId64, appId, ct)
            .ConfigureAwait(false);
        return MatchProgress(defs, progress);
    }

    private static IReadOnlyList<AchievementProgress> MatchProgress(
        IReadOnlyList<AchievementDef> defs, CommunityProgressData progress)
    {
        if (progress.IsEmpty) return [];

        var matched = new List<AchievementProgress>();

        // The current page (0.55.97) names each counter by API name; only counters for a
        // listed achievement are kept, under the schema's own spelling of the name.
        var apiNames = defs
            .GroupBy(d => d.ApiName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().ApiName, StringComparer.OrdinalIgnoreCase);
        foreach (var (apiName, (current, target)) in progress.ByApiName)
        {
            // A one-step counter says nothing "Locked" doesn't (owner request,
            // 31 July 2026) — the same target > 1 threshold as the Xbox
            // requirement rule, so the cache stops accumulating them.
            if (target <= 1) continue;
            if (apiNames.TryGetValue(apiName, out var listed))
                matched.Add(new AchievementProgress(listed, current, target));
        }

        // Duplicate display names cannot be mapped safely because the old page did not expose
        // Steam's API name. Ignore ambiguous rows rather than assigning a counter to the wrong item.
        var apiNameByDisplay = defs
            .GroupBy(d => d.DisplayName, StringComparer.Ordinal)
            .Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.First().ApiName, StringComparer.Ordinal);
        foreach (var (displayName, (current, target)) in progress.ByDisplayName)
        {
            if (target <= 1) continue;
            if (apiNameByDisplay.TryGetValue(displayName, out var apiName))
                matched.Add(new AchievementProgress(apiName, current, target));
        }
        return matched;
    }
}
