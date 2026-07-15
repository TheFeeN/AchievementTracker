using AchievementTracker.Core.Models;
using AchievementTracker.Core.Providers;
using AchievementTracker.Core.Steam;

namespace AchievementTracker.Core.Services;

/// <summary>
/// Background loop that watches which Steam game is running and detects
/// achievement unlocks two ways:
///
/// 1. LOCAL (near-instant): the Steam client rewrites its librarycache files
///    the moment an achievement pops. Watching those files (plus stats_log
///    activity) yields a provisional unlock within ~1 s, before the Web API
///    knows about it.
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
    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MinTriggerPollSpacing = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(2);

    private readonly SteamAchievementProvider _provider;
    private readonly Func<int> _pollIntervalSeconds;
    private readonly string _steamId64;
    private readonly SteamProvisionalUnlocks _provisionalUnlocks;
    private readonly Func<uint?> _runningAppId;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public UnlockWatcher(
        SteamAchievementProvider provider,
        Func<int> pollIntervalSeconds,
        string steamId64,
        SteamProvisionalUnlocks? provisionalUnlocks = null,
        Func<uint?>? runningAppId = null)
    {
        _provider = provider;
        _pollIntervalSeconds = pollIntervalSeconds;
        _steamId64 = steamId64;
        _provisionalUnlocks = provisionalUnlocks ?? new SteamProvisionalUnlocks();
        // Test seam: overridable so checks can drive the watcher without touching the
        // real HKCU\Software\Valve\Steam\RunningAppID registry value. Defaults to it.
        _runningAppId = runningAppId ?? SteamRunningGame.GetRunningAppId;
    }

    /// <summary>Fires with the new App ID when a game starts, or null when it stops.</summary>
    public event Action<uint?>? RunningGameChanged;

    /// <summary>A confirmed unlock the Web API reported that was NOT already announced locally.</summary>
    public event Action<UnlockedAchievement>? AchievementUnlocked;

    /// <summary>An unlock detected in Steam's local files, not yet confirmed by the Web API.</summary>
    public event Action<UnlockedAchievement>? AchievementProvisionallyUnlocked;

    /// <summary>
    /// Full player state for the running game. The <see cref="DataProvenance"/> says whether it came
    /// from a live API fetch or a cached fallback — a cached snapshot may still populate the list, but
    /// the consumer must not advance live achievement freshness for it (D-M02).
    /// </summary>
    public event Action<uint, IReadOnlyList<PlayerAchievement>, DataProvenance>? StateRefreshed;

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
        try { await (_loop ?? Task.CompletedTask); }
        catch (OperationCanceledException) { }
        _cts.Dispose();
        _cts = null;
        _loop = null;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var paths = LocalSteamFiles.TryLocate(_steamId64);

        GameAchievementSnapshot? snapshot = null;
        var unlockedBaseline = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var provisional = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lastPoll = DateTimeOffset.MinValue;
        var forcePoll = false;
        var backoff = TimeSpan.Zero;

        // Local trigger bookkeeping (reset per game session).
        var lastCacheWrite = DateTime.MinValue;
        var lastProgressWrite = DateTime.MinValue;
        long lastLogLength = -1;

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
                    forcePoll = false;
                    lastCacheWrite = DateTime.MinValue;
                    lastProgressWrite = DateTime.MinValue;
                    lastLogLength = -1;
                    RunningGameChanged?.Invoke(appId);
                }

                if (appId is { } id)
                {
                    if (snapshot is null)
                    {
                        var result = await _provider.GetGameAchievementsAsync(id, ct);
                        snapshot = result.Value;
                        if (!result.IsLive)
                        {
                            StatusChanged?.Invoke($"Steam watcher is using cached data: {result.Failure?.Message}");
                            if (result.Failure is { IsTransient: false })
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
                        }
                        lastPoll = DateTimeOffset.UtcNow;
                        // Cached fallbacks still populate the list, but carry their provenance so the
                        // UI does not report a cached read as a fresh live achievement sync (D-M02).
                        StateRefreshed?.Invoke(id, snapshot.PlayerState.Values.ToList(), result.Provenance);

                        if (paths is not null)
                        {
                            // Seed stamps so pre-existing writes don't fire triggers.
                            lastCacheWrite = SafeWriteTime(paths.AppCachePath(id));
                            lastProgressWrite = SafeWriteTime(paths.ProgressPath);
                            lastLogLength = SafeLength(paths.StatsLogPath);
                        }

                        if (snapshot.Defs.Count > 0)
                        {
                            var mode = paths is not null ? "local + API" : "API polling";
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
                                RaiseProvisionalUnlocks(id, snapshot, unlockedBaseline, provisional, paths);
                            }

                            var logLength = SafeLength(paths.StatsLogPath);
                            if (lastLogLength >= 0 && logLength > lastLogLength &&
                                SafeReadFrom(paths.StatsLogPath, lastLogLength).Contains($"[AppID {id}]"))
                            {
                                forcePoll = true;
                            }
                            if (logLength >= 0) lastLogLength = logLength;
                        }

                        // --- Web API poll (interval, or immediately on trigger) ---
                        var now = DateTimeOffset.UtcNow;
                        var due = now - lastPoll >= PollInterval();
                        var triggered = forcePoll && now - lastPoll >= MinTriggerPollSpacing;
                        if (due || triggered)
                        {
                            forcePoll = false;
                            lastPoll = now;
                            var state = await _provider.GetPlayerStateAsync(id, ct);
                            _provider.Cache.UpdatePlayerState(_steamId64, id, state);
                            _provisionalUnlocks.Confirm(id, state);
                            // A successful poll is a genuine live fetch — safe to advance freshness.
                            StateRefreshed?.Invoke(id, state, DataProvenance.Live);

                            foreach (var a in state)
                            {
                                if (!a.Unlocked || unlockedBaseline.Contains(a.ApiName)) continue;
                                unlockedBaseline.Add(a.ApiName);
                                var unlockedAt = a.UnlockTime ?? DateTimeOffset.Now;
                                var isNewUnlock = _provider.Cache.RecordUnlock(
                                    _steamId64, id, a.ApiName, unlockedAt);

                                // Already announced from the local files — the API
                                // fetch just confirmed it; don't toast twice.
                                if (provisional.Remove(a.ApiName)) continue;
                                // Durable history is the final notification gate,
                                // including across watcher resets and app restarts.
                                if (!isNewUnlock) continue;

                                var def = FindDef(snapshot, a.ApiName);
                                AchievementUnlocked?.Invoke(new UnlockedAchievement(id, def, unlockedAt));
                            }
                        }
                    }
                }

                backoff = TimeSpan.Zero;
                await Task.Delay(TickInterval, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                StatusChanged?.Invoke($"Unlock watcher: {ex.Message} (retrying)");
                backoff = backoff == TimeSpan.Zero
                    ? TimeSpan.FromSeconds(10)
                    : TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
                try { await Task.Delay(backoff, ct); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private void RaiseProvisionalUnlocks(
        uint appId,
        GameAchievementSnapshot snapshot,
        HashSet<string> unlockedBaseline,
        HashSet<string> provisional,
        LocalSteamPaths paths)
    {
        foreach (var local in LocalSteamFiles.ParseAppCache(paths.AppCachePath(appId)))
        {
            if (!local.Achieved ||
                unlockedBaseline.Contains(local.ApiName) ||
                !provisional.Add(local.ApiName))
            {
                continue;
            }

            var def = FindDef(snapshot, local.ApiName);
            // The local cache carries real text (even for hidden achievements)
            // that the schema may lack — prefer it when the schema is blank.
            if (def.Description.Length == 0 && local.Description.Length > 0)
                def = def with { Description = local.Description };
            if (def.DisplayName == def.ApiName && local.Name.Length > 0)
                def = def with { DisplayName = local.Name };
            if (def.IconUrl.Length == 0 && local.IconUrl.Length > 0)
                def = def with { IconUrl = local.IconUrl };

            var unlockedAt = local.UnlockedAt ?? DateTimeOffset.Now;
            bool isNewUnlock;
            try
            {
                isNewUnlock = _provider.Cache.RecordLocalSteamUnlock(
                    _steamId64, appId, local.ApiName, unlockedAt);
            }
            catch
            {
                // Allow API confirmation (or a later local rewrite) to deliver
                // the notification if the atomic local persistence failed.
                provisional.Remove(local.ApiName);
                throw;
            }
            _provisionalUnlocks.Mark(appId, local.ApiName, unlockedAt);
            if (!isNewUnlock) continue;

            AchievementProvisionallyUnlocked?.Invoke(
                new UnlockedAchievement(appId, def, unlockedAt));
        }
    }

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
