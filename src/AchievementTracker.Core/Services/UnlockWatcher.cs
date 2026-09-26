using AchievementTracker.Core.Models;
using AchievementTracker.Core.Providers;
using AchievementTracker.Core.Steam;

namespace AchievementTracker.Core.Services;

public sealed record UnlockWatcherOptions(
    TimeSpan TickInterval,
    TimeSpan MinTriggerPollSpacing,
    TimeSpan MinProgressRefreshSpacing,
    TimeSpan ProgressFallbackInterval,
    TimeSpan MaxBackoff,
    // Ticks to keep re-reading the local files after activity is seen. Defaulted so
    // existing callers are unaffected; see Default for the rationale. Values below
    // one are floored at one when used, so this can never disable local detection.
    int LocalReadAttempts = 10)
{
    public static UnlockWatcherOptions Default { get; } = new(
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(2),
        // Ticks to keep re-reading the local files after activity. At the default
        // one-second tick this watches for ~10 s, which covers a mid-write or
        // briefly-locked file without waiting for the next unlock to expose it.
        10);

    /// <summary>
    /// Pending-confirm sweep cadence (0.52.64): the first re-ask for a pending app is
    /// immediate on first sight, then delays double from this value to the cap. Steam's
    /// own server lags its client for idle games (per-title stat-upload rate limiting),
    /// so the cap keeps a long lag cheap (~6 calls/hour/app) without ever giving up.
    /// </summary>
    public TimeSpan ConfirmSweepInitialDelay { get; init; } = TimeSpan.FromMinutes(1);
    public TimeSpan ConfirmSweepMaxDelay { get; init; } = TimeSpan.FromMinutes(10);
}

/// <summary>
/// Background loop that watches which Steam game is running and detects
/// achievement unlocks two ways:
///
/// 1. LOCAL (near-instant): the Steam client rewrites its librarycache files
///    the moment an achievement pops. Watching those files (plus stats_log
///    activity and the binary UserGameStats stat store, which is written on
///    time even when the client rate-limits a stat-spamming title's uploads
///    and the librarycache rewrite lags by minutes) yields a provisional
///    unlock within ~1 s, before the Web API knows about it.
/// 2. WEB API (authoritative): interval polling, plus an immediate poll
///    whenever a local trigger fires. API results confirm provisional unlocks
///    and reconcile the cache.
///
/// If the local files are missing (different Steam layout, format change),
/// everything degrades gracefully to plain interval polling.
/// Events fire on a background thread — UI consumers must marshal.
/// </summary>
public sealed class UnlockWatcher : IAsyncDisposable
{
    private readonly SteamAchievementProvider _provider;
    private readonly Func<int> _pollIntervalSeconds;
    private readonly string _steamId64;
    private readonly SteamProvisionalUnlocks _provisionalUnlocks;
    private readonly Func<uint?> _runningAppId;
    private readonly UnlockWatcherOptions _options;
    private readonly Func<string, LocalSteamPaths?> _locateLocalFiles;
    private readonly DiagnosticLog _diagnostics;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public UnlockWatcher(
        SteamAchievementProvider provider,
        Func<int> pollIntervalSeconds,
        string steamId64,
        SteamProvisionalUnlocks? provisionalUnlocks = null,
        Func<uint?>? runningAppId = null,
        UnlockWatcherOptions? options = null,
        Func<string, LocalSteamPaths?>? locateLocalFiles = null,
        DiagnosticLog? diagnostics = null,
        Func<DateTimeOffset>? utcNow = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _provider = provider;
        _pollIntervalSeconds = pollIntervalSeconds;
        _steamId64 = steamId64;
        _provisionalUnlocks = provisionalUnlocks ?? new SteamProvisionalUnlocks();
        // Test seam: overridable so checks can drive the watcher without touching the
        // real HKCU\Software\Valve\Steam\RunningAppID registry value. Defaults to it.
        _runningAppId = runningAppId ?? SteamRunningGame.GetRunningAppId;
        _options = options ?? UnlockWatcherOptions.Default;
        _locateLocalFiles = locateLocalFiles ?? LocalSteamFiles.TryLocate;
        _diagnostics = diagnostics ?? DiagnosticLog.Current;
        // Test seams (M-13): the loop's scheduling clock and tick/backoff delays are
        // injectable so checks can single-step iterations against a virtual clock
        // instead of racing real short intervals. Unlock timestamps deliberately stay
        // on real time — they are user-visible data, not scheduling.
        _utcNow = utcNow ?? (static () => DateTimeOffset.UtcNow);
        _delay = delay ?? (static (duration, ct) => Task.Delay(duration, ct));
    }

    /// <summary>Fires with the new App ID when a game starts, or null when it stops.</summary>
    public event Action<uint?>? RunningGameChanged;

    /// <summary>A confirmed unlock the Web API reported that was NOT already announced locally.</summary>
    public event Action<UnlockedAchievement>? AchievementUnlocked;

    /// <summary>An unlock detected in Steam's local files, not yet confirmed by the Web API.</summary>
    public event Action<UnlockedAchievement>? AchievementProvisionallyUnlocked;

    /// <summary>
    /// A locally announced unlock the Web API has now confirmed. No new toast — the
    /// consumer uses this to retire "syncing to Steam" wording that would otherwise
    /// linger and read like a pending sync (owner-reported 23 July 2026).
    /// </summary>
    public event Action<UnlockedAchievement>? AchievementSyncConfirmed;

    /// <summary>
    /// Full player state for the running game. The <see cref="DataProvenance"/> says whether it came
    /// from a live API fetch or a cached fallback — a cached snapshot may still populate the list, but
    /// the consumer must not advance live achievement freshness for it (D-M02).
    /// </summary>
    public event Action<uint, IReadOnlyList<PlayerAchievement>, DataProvenance>? StateRefreshed;

    /// <summary>
    /// Fresh Steam Community counters for the running game. Raised only when at least one tracked
    /// value changed; the values have already been persisted to the local cache.
    /// </summary>
    public event Action<uint, IReadOnlyList<AchievementProgress>>? ProgressRefreshed;

    public event Action<string>? StatusChanged;

    public uint? CurrentAppId { get; private set; }

    public void Start()
    {
        if (_loop is not null) return;
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is null) return;
        _cts.Cancel();
        try { await (_loop ?? Task.CompletedTask).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        _cts.Dispose();
        _cts = null;
        _loop = null;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var paths = _locateLocalFiles(_steamId64);
        // The binary stat store's file names carry the short account id, not the SteamID64.
        var accountId = LocalSteamFiles.TryGetAccountId(_steamId64);

        GameAchievementSnapshot? snapshot = null;
        var unlockedBaseline = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var provisional = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var knownProgress = new Dictionary<string, (double Current, double Target)>(
            StringComparer.OrdinalIgnoreCase);
        var lastPoll = DateTimeOffset.MinValue;
        var lastProgressRefresh = DateTimeOffset.MinValue;
        var forcePoll = false;
        var forceProgressRefresh = false;
        var backoff = TimeSpan.Zero;

        // Pending-confirm sweep bookkeeping (0.52.64). App-level, NOT per-game session
        // state: it deliberately survives the running game changing, because its whole
        // job begins when the game that minted a provisional marker has quit.
        var confirmSweep = new Dictionary<uint, (DateTimeOffset NextAttempt, TimeSpan Delay)>();

        // Local trigger bookkeeping (reset per game session).
        var lastCacheWrite = DateTime.MinValue;
        var lastProgressWrite = DateTime.MinValue;
        var lastStatsWrite = DateTime.MinValue;
        long lastLogLength = -1;
        var pendingLocalReads = 0;
        IReadOnlyDictionary<(string StatId, int Bit), string>? statsSchema = null;
        // Local mode's first play of a game on this PC (review M16, owner decision D2): see
        // IsLocalReveal. Set per game session; null everywhere else.
        DateTimeOffset gameSeenAt = default;
        DateTimeOffset? localRevealBefore = null;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var appId = _runningAppId();

                if (appId != CurrentAppId)
                {
                    CurrentAppId = appId;
                    snapshot = null;
                    unlockedBaseline.Clear();
                    provisional.Clear();
                    knownProgress.Clear();
                    forcePoll = false;
                    forceProgressRefresh = false;
                    lastCacheWrite = DateTime.MinValue;
                    lastProgressWrite = DateTime.MinValue;
                    lastStatsWrite = DateTime.MinValue;
                    lastLogLength = -1;
                    pendingLocalReads = 0;
                    statsSchema = null;
                    gameSeenAt = _utcNow();
                    localRevealBefore = null;
                    RunningGameChanged?.Invoke(appId);
                }

                if (appId is { } id)
                {
                    if (snapshot is null)
                    {
                        var result = await _provider.GetGameAchievementsAsync(id, ct).ConfigureAwait(false);
                        snapshot = result.Value;
                        if (!result.IsLive)
                        {
                            if (result.Failure is { } failure)
                                _diagnostics.WriteException(
                                    "Steam", "UnlockWatcher.InitialSnapshot", failure,
                                    severity: failure.IsTransient ? "Warning" : "Error");
                            StatusChanged?.Invoke($"Steam watcher is using cached data: {result.Failure?.Message}");
                            // CR-14 (audit finding #1): ONLY a credential/permission fault may stop
                            // the loop. This tested IsTransient, which made every other kind
                            // terminal — including the deliberately soft MalformedResponse that
                            // SteamAchievementProvider raises for an incomplete snapshot, whose own
                            // message says the cache was preserved. Because this `return` sits
                            // inside the `while` loop and Start() refuses to re-enter (`_loop`
                            // stays non-null once RunAsync completes), one game whose schema and
                            // player-state counts disagreed silently ended unlock detection for
                            // EVERY game — API and local-file alike, plus RunningGameChanged — for
                            // the rest of the session, under a message blaming the owner's
                            // settings. Anything short of a configuration fault now falls through
                            // to the cached snapshot and keeps polling.
                            // Review M5 (26 Sept 2026): Privacy is NOT account-wide on Steam
                            // either. Steam refuses a single app with 403 "not public" on a
                            // public profile (bug SDHJ9Z), and stopping here ended unlock
                            // detection for every game until a restart, the same shape
                            // CR-14 fixed for the soft failure. The library walk corroborates
                            // privacy before generalising; the watcher cannot, so it keeps
                            // going on the cached snapshot and a genuinely private profile
                            // keeps backing off and saying so. Only a rejected key stops it.
                            if (result.Failure is { Kind: ApiFailureKind.Authentication })
                            {
                                StatusChanged?.Invoke(
                                    $"Steam watcher paused until Settings are corrected: {result.Failure.Message}");
                                return;
                            }
                        }
                        unlockedBaseline.Clear();
                        foreach (var a in snapshot.PlayerState.Values)
                        {
                            if (a.Unlocked) unlockedBaseline.Add(a.ApiName);
                            if (a.ProgressCurrent is { } current && a.ProgressTarget is { } target)
                                knownProgress[a.ApiName] = (current, target);
                        }
                        // Nothing known locally for this game yet ("? / N"): Steam writes the
                        // account's stats once the game starts, and what it reveals then was
                        // earned long ago, not now.
                        localRevealBefore = _provider.LocalMode && snapshot.PlayerState.Count == 0
                            ? gameSeenAt
                            : null;
                        lastPoll = _utcNow();
                        // The full snapshot just attempted the same Community page scrape, so the
                        // automatic progress loop can start from its normal cooldown.
                        lastProgressRefresh = lastPoll;
                        // Cached fallbacks still populate the list, but carry their provenance so the
                        // UI does not report a cached read as a fresh live achievement sync (D-M02).
                        StateRefreshed?.Invoke(id, snapshot.PlayerState.Values.ToList(), result.Provenance);

                        if (paths is not null)
                        {
                            // Seed stamps so pre-existing writes don't fire triggers.
                            lastCacheWrite = SafeWriteTime(paths.AppCachePath(id));
                            lastProgressWrite = SafeWriteTime(paths.ProgressPath);
                            lastLogLength = SafeLength(paths.StatsLogPath);
                            if (accountId is { } acct)
                            {
                                lastStatsWrite = SafeWriteTime(paths.UserGameStatsPath(acct, id));
                                // One schema parse per game session maps (stat, bit) to
                                // achievement API names; empty means the binary trigger
                                // simply never matches anything (fail-soft).
                                statsSchema = UserGameStatsFiles.ReadSchemaAchievementMap(
                                    paths.UserGameStatsSchemaPath(id));
                            }
                        }

                        if (snapshot.Defs.Count > 0)
                        {
                            var mode = _provider.LocalMode ? "local Steam data"
                                : paths is not null ? "local + API" : "API polling";
                            StatusChanged?.Invoke(
                                $"Watching for unlocks ({unlockedBaseline.Count}/{snapshot.Defs.Count} so far, {mode}).");
                        }
                    }
                    else if (snapshot.Defs.Count > 0)
                    {
                        // --- Local triggers (near-instant detection) ---
                        if (paths is not null)
                        {
                            var cacheWrite = SafeWriteTime(paths.AppCachePath(id));
                            var progressWrite = SafeWriteTime(paths.ProgressPath);
                            if (cacheWrite > lastCacheWrite || progressWrite > lastProgressWrite)
                            {
                                lastCacheWrite = cacheWrite;
                                lastProgressWrite = progressWrite;
                                forcePoll = true;
                                forceProgressRefresh = true;
                                // Open a re-read window rather than relying on this single read.
                                // Floored at one so a zero/negative option cannot silently disable
                                // local unlock detection outright (audit D3-L01) — one read is the
                                // pre-0.36.2 behaviour, which is the correct worst case.
                                pendingLocalReads = Math.Max(1, _options.LocalReadAttempts);
                            }

                            // Third local trigger: the binary stat store is written the moment
                            // an unlock is stored, even when the client's per-title rate limiter
                            // delays the librarycache rewrite by minutes (idle games).
                            if (accountId is { } acct)
                            {
                                var statsWrite = SafeWriteTime(paths.UserGameStatsPath(acct, id));
                                if (statsWrite > lastStatsWrite)
                                {
                                    lastStatsWrite = statsWrite;
                                    forcePoll = true;
                                    forceProgressRefresh = true;
                                    pendingLocalReads = Math.Max(1, _options.LocalReadAttempts);
                                }
                            }

                            // Steam bumps the file's write time when the achievement pops, but the
                            // row is not necessarily readable on the very next tick: the file can
                            // still be mid-write or briefly locked, and the timestamp can land
                            // before the content is flushed. Re-reading across a short window
                            // costs one small local JSON parse per tick and is idempotent
                            // (unlockedBaseline/provisional/durable history all de-duplicate).
                            // Without it the write event is consumed on the first read, so a
                            // missed unlock only surfaces on the *next* local write — i.e. the
                            // next achievement — or via a Web API poll that commonly lags Steam.
                            if (pendingLocalReads > 0)
                            {
                                pendingLocalReads--;
                                RaiseProvisionalUnlocks(
                                    id, snapshot, unlockedBaseline, provisional, paths,
                                    accountId, statsSchema, localRevealBefore);
                            }

                            var logLength = SafeLength(paths.StatsLogPath);
                            if (lastLogLength >= 0 && logLength > lastLogLength &&
                                SafeReadFrom(paths.StatsLogPath, lastLogLength).Contains($"[AppID {id}]"))
                            {
                                forcePoll = true;
                                forceProgressRefresh = true;
                            }
                            if (logLength >= 0) lastLogLength = logLength;
                        }

                        // --- Web API poll (interval, or immediately on trigger) ---
                        var now = _utcNow();
                        var due = now - lastPoll >= PollInterval();
                        var triggered = forcePoll && now - lastPoll >= _options.MinTriggerPollSpacing;
                        if (due || triggered)
                        {
                            forcePoll = false;
                            lastPoll = now;
                            var state = await _provider.GetPlayerStateAsync(id, ct).ConfigureAwait(false);
                            // Local mode's list leaves out locked hidden achievements: never a total (M2).
                            _provider.Cache.UpdatePlayerState(_steamId64, id, state, isComplete: !_provider.LocalMode);
                            _provisionalUnlocks.Confirm(id, state);
                            // A successful poll is a genuine live fetch — safe to advance freshness.
                            StateRefreshed?.Invoke(id, state, DataProvenance.Live);

                            foreach (var a in state)
                            {
                                if (!a.Unlocked || unlockedBaseline.Contains(a.ApiName)) continue;
                                unlockedBaseline.Add(a.ApiName);
                                if (IsLocalReveal(localRevealBefore, a.UnlockTime)) continue;
                                var unlockedAt = a.UnlockTime ?? DateTimeOffset.Now;
                                var isNewUnlock = _provider.Cache.RecordUnlock(
                                    _steamId64, id, a.ApiName, unlockedAt);

                                // Already announced from the local files — the API
                                // fetch just confirmed it; don't toast twice, but tell
                                // the UI so its "syncing to Steam" wording can retire.
                                if (provisional.Remove(a.ApiName))
                                {
                                    AchievementSyncConfirmed?.Invoke(new UnlockedAchievement(
                                        id, FindDef(snapshot, a.ApiName), unlockedAt));
                                    continue;
                                }
                                // Durable history is the final notification gate,
                                // including across watcher resets and app restarts.
                                if (!isNewUnlock) continue;

                                var def = FindDef(snapshot, a.ApiName);
                                AchievementUnlocked?.Invoke(new UnlockedAchievement(id, def, unlockedAt));
                            }
                        }

                        // Steam's local files do not contain per-achievement counters. They provide
                        // the low-latency activity signal; the Community page remains the numeric
                        // source. A one-minute fallback also catches games that emit no usable signal.
                        // LOCAL MODE: the community page sits behind the same privacy wall as the
                        // player API, so the scrape is pointless traffic — skipped outright.
                        var progressDue = !_provider.LocalMode &&
                                          now - lastProgressRefresh >= _options.ProgressFallbackInterval;
                        var progressTriggered = !_provider.LocalMode && forceProgressRefresh &&
                                                now - lastProgressRefresh >= _options.MinProgressRefreshSpacing;
                        if (progressDue || progressTriggered)
                        {
                            forceProgressRefresh = false;
                            lastProgressRefresh = now;
                            var fresh = await _provider.GetGameProgressAsync(id, snapshot.Defs, ct).ConfigureAwait(false);
                            var changed = new List<AchievementProgress>();
                            foreach (var item in fresh)
                            {
                                var value = (item.Current, item.Target);
                                if (knownProgress.TryGetValue(item.ApiName, out var existing) &&
                                    existing == value)
                                {
                                    continue;
                                }
                                knownProgress[item.ApiName] = value;
                                changed.Add(item);
                            }
                            if (changed.Count > 0)
                            {
                                _provider.Cache.UpdatePlayerProgress(_steamId64, id, changed);
                                ProgressRefreshed?.Invoke(id, changed);
                            }
                        }
                    }
                }

                // --- Pending-confirm sweep (0.52.64) ---
                // A locally detected unlock's API confirmation had NO owner once its game
                // stopped running: the interval poll above dies with the game, the
                // background walk only starts after the next account/library sync, and
                // Steam's own server can lag its client badly for idle games (their stat
                // uploads are rate-limited per title) — so "Unlocked — syncing to Steam…"
                // sat on the row indefinitely (owner-reported 13 Aug 2026, 30+ minutes).
                // While any OTHER app holds a pending marker, re-ask Steam for that app on
                // an escalating per-app cadence (immediate, then doubling to the cap)
                // until the confirmation arrives. Confirm-only by design: durable history
                // already owns announcements, so this path must never toast.
                if (confirmSweep.Count > 0)
                {
                    // Markers can retire through other evidence (the pane's live load,
                    // the background walk) — drop their bookkeeping so a later unlock
                    // in the same game starts a fresh cadence.
                    var tracked = new List<uint>(confirmSweep.Keys);
                    foreach (var app in tracked)
                    {
                        if (!_provisionalUnlocks.HasPending(app)) confirmSweep.Remove(app);
                    }
                }
                foreach (var pendingApp in _provisionalUnlocks.PendingAppIds())
                {
                    if (pendingApp == appId) continue; // the interval poll owns the running game
                    var sweepNow = _utcNow();
                    if (confirmSweep.TryGetValue(pendingApp, out var attempt) &&
                        sweepNow < attempt.NextAttempt)
                    {
                        continue;
                    }
                    // Schedule BEFORE fetching, so a throwing fetch still escalates the
                    // cadence instead of retrying every tick through the catch below.
                    var nextDelay = attempt.Delay == TimeSpan.Zero
                        ? _options.ConfirmSweepInitialDelay
                        : TimeSpan.FromTicks(Math.Min(
                            attempt.Delay.Ticks * 2, _options.ConfirmSweepMaxDelay.Ticks));
                    confirmSweep[pendingApp] = (sweepNow + nextDelay, nextDelay);

                    var pendingState = await _provider.GetPlayerStateAsync(pendingApp, ct)
                        .ConfigureAwait(false);
                    _provider.Cache.UpdatePlayerState(_steamId64, pendingApp, pendingState,
                        isComplete: !_provider.LocalMode);
                    _provisionalUnlocks.Confirm(pendingApp, pendingState);
                    StateRefreshed?.Invoke(pendingApp, pendingState, DataProvenance.Live);
                }

                backoff = TimeSpan.Zero;
                await _delay(_options.TickInterval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Only the caller's token means shutdown. A timeout that escaped
                // classification must fall through to the transient handler below
                // instead of silently killing the loop (M-03).
                break;
            }
            catch (Exception ex)
            {
                _diagnostics.WriteException(
                    "Steam", "UnlockWatcher.Poll", ex, severity: "Warning");
                // A privacy refusal is shown as written: wrapping it in the retry line is what
                // buried the one message the user could act on (0.55.3).
                StatusChanged?.Invoke(ex is SteamApiException { Kind: ApiFailureKind.Privacy }
                    ? ex.Message
                    : $"Unlock watcher: {ex.Message} (retrying)");
                backoff = backoff == TimeSpan.Zero
                    ? TimeSpan.FromTicks(Math.Min(
                        TimeSpan.FromSeconds(10).Ticks, _options.MaxBackoff.Ticks))
                    : TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, _options.MaxBackoff.Ticks));
                try { await _delay(backoff, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private void RaiseProvisionalUnlocks(
        uint appId,
        GameAchievementSnapshot snapshot,
        HashSet<string> unlockedBaseline,
        HashSet<string> provisional,
        LocalSteamPaths paths,
        long? accountId,
        IReadOnlyDictionary<(string StatId, int Bit), string>? statsSchema,
        DateTimeOffset? localRevealBefore = null)
    {
        foreach (var local in LocalSteamFiles.ParseAppCache(paths.AppCachePath(appId)))
        {
            if (!local.Achieved ||
                unlockedBaseline.Contains(local.ApiName) ||
                !provisional.Add(local.ApiName))
            {
                continue;
            }
            if (IsLocalReveal(localRevealBefore, local.UnlockedAt)) continue;

            var def = FindDef(snapshot, local.ApiName);
            // The local cache carries real text (even for hidden achievements)
            // that the schema may lack — prefer it when the schema is blank.
            if (def.Description.Length == 0 && local.Description.Length > 0)
                def = def with { Description = local.Description };
            if (def.DisplayName == def.ApiName && local.Name.Length > 0)
                def = def with { DisplayName = local.Name };
            if (def.IconUrl.Length == 0 && local.IconUrl.Length > 0)
                def = def with { IconUrl = local.IconUrl };

            RecordAndRaiseProvisional(
                appId, local.ApiName, def, local.UnlockedAt ?? DateTimeOffset.Now, provisional);
        }

        // Third source: the binary stat store knows about an unlock before the
        // librarycache rewrite when Steam is rate-limiting the title's stat uploads
        // (idle games). Same dedupe path — the baseline, the provisional set, and the
        // durable history all guard it, so overlapping with the read above is harmless.
        if (accountId is not { } acct || statsSchema is not { Count: > 0 }) return;
        foreach (var unlock in UserGameStatsFiles.ReadAchievedAchievements(
                     paths.UserGameStatsPath(acct, appId), statsSchema))
        {
            if (unlockedBaseline.Contains(unlock.ApiName) || !provisional.Add(unlock.ApiName))
                continue;
            if (IsLocalReveal(localRevealBefore, unlock.UnlockedAt)) continue;

            RecordAndRaiseProvisional(
                appId, unlock.ApiName, FindDef(snapshot, unlock.ApiName),
                unlock.UnlockedAt ?? DateTimeOffset.Now, provisional);
        }
    }

    private void RecordAndRaiseProvisional(
        uint appId,
        string apiName,
        AchievementDef def,
        DateTimeOffset unlockedAt,
        HashSet<string> provisional)
    {
        // LOCAL MODE (0.54.16): the local files ARE the source of truth — the Web API can
        // never confirm this unlock (the profile's game details are not public), so a
        // detection records durable history and raises the ordinary confirmed unlock, with
        // no provisional caveat that nothing could ever retire. The `provisional` set still
        // dedupes the re-read window, and durable history still gates the notification.
        if (_provider.LocalMode)
        {
            bool isNew;
            try
            {
                isNew = _provider.Cache.RecordUnlock(_steamId64, appId, apiName, unlockedAt);
            }
            catch
            {
                // Allow a later local rewrite to deliver the notification if the
                // atomic persistence failed.
                provisional.Remove(apiName);
                throw;
            }
            if (isNew)
                AchievementUnlocked?.Invoke(new UnlockedAchievement(appId, def, unlockedAt));
            return;
        }

        bool isNewUnlock;
        try
        {
            isNewUnlock = _provider.Cache.RecordLocalSteamUnlock(
                _steamId64, appId, apiName, unlockedAt);
        }
        catch
        {
            // Allow API confirmation (or a later local rewrite) to deliver
            // the notification if the atomic local persistence failed.
            provisional.Remove(apiName);
            throw;
        }
        _provisionalUnlocks.Mark(appId, apiName, unlockedAt);
        if (!isNewUnlock) return;

        AchievementProvisionallyUnlocked?.Invoke(
            new UnlockedAchievement(appId, def, unlockedAt));
    }

    /// <summary>
    /// True for an unlock that Steam's local files reveal on the first play of a game on this
    /// PC, stamped before the game was even running (review M16, owner decision D2, 26 Sept
    /// 2026: "record silently").
    /// </summary>
    /// <remarks>
    /// A local-mode game that has never been played here has no local data ("? / N"). When it
    /// starts, Steam writes the account's stats, and every achievement earned elsewhere looked
    /// new: a burst of toasts, unread badges, possibly a false "100% COMPLETED". Those are
    /// skipped here: no toast, no unread count, no celebration, and no unlock history either
    /// (local files never seed history, the 0.54.16 rule). They still reach the row through the
    /// poll's player state. An unlock stamped after the game was seen is live and announced as
    /// usual, and one with no stamp counts as live.
    /// </remarks>
    private static bool IsLocalReveal(DateTimeOffset? revealBefore, DateTimeOffset? unlockedAt) =>
        revealBefore is { } cut && unlockedAt is { } at && at < cut;

    private static AchievementDef FindDef(GameAchievementSnapshot snapshot, string apiName) =>
        snapshot.Defs.FirstOrDefault(d => string.Equals(d.ApiName, apiName, StringComparison.OrdinalIgnoreCase))
        ?? new AchievementDef(apiName, apiName, "", false, "", "");

    private TimeSpan PollInterval() =>
        TimeSpan.FromSeconds(Math.Max(15, _pollIntervalSeconds()));

    private static DateTime SafeWriteTime(string path)
    {
        try { return File.GetLastWriteTimeUtc(path); }
        catch (Exception) { return DateTime.MinValue; }
    }

    private static long SafeLength(string path)
    {
        try { return new FileInfo(path) is { Exists: true } fi ? fi.Length : -1; }
        catch (Exception) { return -1; }
    }

    private static string SafeReadFrom(string path, long offset)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            if (offset >= stream.Length) return "";
            stream.Seek(offset, SeekOrigin.Begin);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception)
        {
            return "";
        }
    }
}
