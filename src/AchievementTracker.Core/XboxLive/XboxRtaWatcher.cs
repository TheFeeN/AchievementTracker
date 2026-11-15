using System.Globalization;
using System.Text.Json;
using AchievementTracker.Core.Services;
using AchievementTracker.Core.Storage;
using AchievementTracker.Core.Xbox;

namespace AchievementTracker.Core.XboxLive;

public sealed record XboxRtaWatcherOptions(int MaxTrackedTitles, long ProgressCaptureMaxBytes)
{
    public static readonly XboxRtaWatcherOptions Default = new(
        MaxTrackedTitles: 20, ProgressCaptureMaxBytes: 256 * 1024);

    /// <summary>
    /// How long after a (re)connect — or after a previous Resync pass — a [4] Resync frame
    /// is absorbed without reconciling. Mirrors Microsoft's SDK, which suppresses resync
    /// callbacks for five minutes after a fresh connection because the connect's own
    /// subscribe/reconcile already fetched current state; the same window coalesces
    /// repeated frames so a misbehaving service cannot drain the OpenXBL budget here.
    /// </summary>
    public TimeSpan ResyncSuppression { get; init; } = TimeSpan.FromMinutes(5);
}

/// <summary>
/// Turns RTA push frames into the same unlock funnel the polling <see cref="XboxWatcher"/>
/// feeds. Fully event-driven — no loop, no timers: presence updates arrive via
/// <see cref="NotifyPresenceAsync"/> (fed from the existing 1/min presence poll, zero new
/// presence traffic), connection lifecycle via <see cref="HandleConnectedAsync"/> /
/// <see cref="HandleDisconnected"/>, and event frames via <see cref="HandleEventAsync"/>.
/// The subscription set is presence-driven (plan decision 1): active titles subscribe,
/// titles keep their subscription for the rest of the session after they end, and the set
/// is capped with oldest-inactive eviction. RTA replays nothing across a drop, so every
/// (re)connect and every new subscription reconciles the title through the existing
/// OpenXBL snapshot path; <see cref="CacheDb.RecordXboxUnlock"/> INSERT-OR-IGNORE is the
/// cross-path dedupe that guarantees one toast per unlock no matter which path sees it
/// first. Non-Achieved progression frames are captured verbatim to a bounded file for the
/// committed V2 live-progress design (plan decision 3) and never touch the UI.
/// </summary>
public sealed class XboxRtaWatcher
{
    public const string ProgressCaptureFileName = "rta-progress-frames.jsonl";

    private readonly IRtaSubscriber _subscriber;
    private readonly IXboxDataSource _source;
    private readonly CacheDb _cache;
    private readonly string _xuid;
    private readonly XboxRtaWatcherOptions _options;
    private readonly DiagnosticLog _diagnostics;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, TrackedTitle> _titles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, string> _bySubscription = [];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _lastActivity =
        new(StringComparer.OrdinalIgnoreCase);
    private int _nextAddedIndex;

    /// <summary>
    /// When the last real-time achievement frame (progress or unlock) arrived for a title, or
    /// null (0.55.108). The polling watcher reads it to veto a quit while a title missing from
    /// presence is plainly still being played (Gears of War: E-Day, 4 October 2026).
    /// </summary>
    public DateTimeOffset? LastActivity(string titleId) =>
        _lastActivity.TryGetValue(titleId, out var at) ? at : null;

    // Resync suppression stamps (guarded by _gate): a fresh connect's reconcile already
    // covers the loss window, and repeated Resync frames coalesce to one pass.
    private DateTimeOffset _lastConnectedAt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastResyncAt = DateTimeOffset.MinValue;

    private sealed class TrackedTitle
    {
        public required string TitleId { get; init; }
        public required string Scid { get; init; }
        public required int AddedIndex { get; init; }
        public int? SubscriptionId { get; set; }
        public bool Active { get; set; }
        public DateTimeOffset LastActive { get; set; }
    }

    public XboxRtaWatcher(IRtaSubscriber subscriber, IXboxDataSource source, CacheDb cache,
        string xuid, XboxRtaWatcherOptions? options = null, DiagnosticLog? diagnostics = null,
        Func<DateTimeOffset>? utcNow = null)
    {
        _subscriber = subscriber;
        _source = source;
        _cache = cache;
        _xuid = xuid;
        _options = options ?? XboxRtaWatcherOptions.Default;
        _diagnostics = diagnostics ?? DiagnosticLog.Current;
        _utcNow = utcNow ?? (static () => DateTimeOffset.UtcNow);
    }

    /// <summary>Same shape as the polling watcher's event — one funnel in the view model.</summary>
    public event Action<string, XboxAchievementDef, DateTimeOffset>? AchievementUnlocked;

    /// <summary>Raised after each reconciliation snapshot save (rows heal in the UI).</summary>
    public event Action<XboxSnapshot>? StateRefreshed;

    /// <summary>
    /// RTA V2 (owner-directed 26 July 2026): raised for a live partial-progress push,
    /// but only AFTER the cache accepted it — the monotonic, locked-rows-only update in
    /// <see cref="CacheDb.UpdateXboxAchievementProgress"/> is the gate, so a stale or
    /// backwards frame never reaches the UI.
    /// </summary>
    public event Action<XboxRtaProgressUpdate>? ProgressUpdated;

    /// <summary>
    /// Raised with a title id whenever <see cref="IsSubscribed"/> would change answer for it —
    /// a subscription established, or cleared by a disconnect.
    /// </summary>
    /// <remarks>
    /// Owner-reported 29 July 2026: after launching the app it took "a few minutes" for a running
    /// game to admit it was tracked in real time. Coverage itself arrives sooner than that; what
    /// was slow was the app NOTICING — every surface re-read <see cref="IsSubscribed"/> only on the
    /// next 60-second presence tick, so a subscription that landed just after a tick stayed
    /// invisible for most of a minute on top of the connect and subscribe time. This event lets the
    /// view model repaint the moment coverage actually changes, in both directions.
    /// </remarks>
    public event Action<string>? CoverageChanged;

    /// <summary>
    /// True while Xbox auto-sync is paused (review XBX-19, owner decision D8, 26 Sept 2026):
    /// pushed unlocks still toast and record, but no OpenXBL catch-up runs, on subscribe,
    /// reconnect, Resync or after an unlock. Pausing is the owner's "stop spending" lever;
    /// real-time unlocks are free and keep working.
    /// </summary>
    public bool ReconcileSuspended { get; set; }

    public int TrackedTitleCount
    {
        get
        {
            lock (_titles) return _titles.Count;
        }
    }

    /// <summary>
    /// True while this title holds a live subscription on the current socket. Inherently
    /// connection-aware: subscription ids are cleared on every disconnect and reissued on
    /// reconnect, so a dropped socket reads as uncovered immediately. The polling
    /// watcher's candidate-5 poll relief keys off this.
    /// </summary>
    public bool IsSubscribed(string titleId)
    {
        lock (_titles)
        {
            return _titles.TryGetValue(titleId, out var tracked)
                && tracked.SubscriptionId is not null;
        }
    }

    /// <summary>Where non-Achieved progression frames are captured for the V2 design.</summary>
    public string ProgressCapturePath => Path.Combine(
        _diagnostics.DirectoryPath, ProgressCaptureFileName);

    /// <summary>
    /// Feed from the existing presence poll: new active titles join the tracked set (and
    /// subscribe + reconcile when the connection is up), ended titles stay subscribed for
    /// the session, and the cap evicts the oldest inactive title. Fail-soft — a subscribe
    /// failure leaves the title pending for the next presence tick or reconnect.
    /// </summary>
    public async Task NotifyPresenceAsync(XboxPresence presence, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(presence);
        List<string>? pending = null;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = _utcNow();
            var activeIds = presence.ActiveTitles
                .Select(t => t.TitleId)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var evicted = new List<TrackedTitle>();

            lock (_titles)
            {
                foreach (var tracked in _titles.Values)
                {
                    if (activeIds.Contains(tracked.TitleId))
                    {
                        tracked.Active = true;
                        tracked.LastActive = now;
                    }
                    else
                    {
                        tracked.Active = false;
                    }
                }

                foreach (var titleId in activeIds.Where(id => !_titles.ContainsKey(id)))
                {
                    if (ResolveScid(titleId) is not { } scid) continue; // unresolvable — skip

                    while (_titles.Count >= _options.MaxTrackedTitles)
                    {
                        var oldest = _titles.Values
                            .Where(t => !t.Active)
                            .OrderBy(t => t.LastActive)
                            .ThenBy(t => t.AddedIndex)
                            .FirstOrDefault();
                        if (oldest is null) break; // every slot is an active title
                        _titles.Remove(oldest.TitleId);
                        if (oldest.SubscriptionId is { } stale)
                            _bySubscription.Remove(stale);
                        evicted.Add(oldest);
                    }
                    if (_titles.Count >= _options.MaxTrackedTitles) continue;

                    _titles[titleId] = new TrackedTitle
                    {
                        TitleId = titleId,
                        Scid = scid,
                        AddedIndex = _nextAddedIndex++,
                        Active = true,
                        LastActive = now,
                    };
                }
            }

            foreach (var old in evicted.Where(t => t.SubscriptionId is not null))
            {
                await _subscriber.TryUnsubscribeAsync(old.SubscriptionId!.Value, ct)
                    .ConfigureAwait(false);
            }

            // XBX-10 (29 September 2026): only while the socket is open. PresenceChanged fires on
            // EVERY presence read, so with the socket down (including the permanent stop after a
            // refused sign-in) each read retried every tracked title and logged a Warning each,
            // flooding the Health page. The titles above stay tracked; the reconnect
            // (HandleConnectedAsync) subscribes all of them.
            if (_subscriber.IsConnected)
            {
                foreach (var tracked in SnapshotTitles().Where(t => t.SubscriptionId is null))
                {
                    // Reconcile newly-subscribed ACTIVE titles: this closes the launch window
                    // between game start and subscription (plan decision 1).
                    var due = await TrySubscribeAsync(tracked, reconcile: tracked.Active, ct)
                        .ConfigureAwait(false);
                    if (due is not null) (pending ??= []).Add(due);
                }
            }
        }
        finally
        {
            _gate.Release();
        }

        // Outside the gate deliberately — see TrySubscribeAsync (RTA-1).
        await ReconcilePendingAsync(pending, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Answer to every successful (re)connect: server-side subscriptions died with the old
    /// socket, so everything tracked resubscribes, and active titles reconcile because
    /// missed events never replay (probe-proven).
    /// </summary>
    public async Task HandleConnectedAsync(CancellationToken ct = default)
    {
        List<string>? pending = null;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _lastConnectedAt = _utcNow();
            ClearSubscriptions();
            foreach (var tracked in SnapshotTitles())
            {
                var due = await TrySubscribeAsync(tracked, reconcile: tracked.Active, ct)
                    .ConfigureAwait(false);
                if (due is not null) (pending ??= []).Add(due);
            }
        }
        finally
        {
            _gate.Release();
        }

        // Outside the gate deliberately — a reconnect resubscribes EVERY tracked title, so
        // holding it across each one's reconcile was the worst case of RTA-1: every frame
        // arriving during the catch-up queued behind the whole batch.
        await ReconcilePendingAsync(pending, ct).ConfigureAwait(false);
    }

    /// <summary>The socket dropped: every subscription id is now meaningless.</summary>
    public void HandleDisconnected() => ClearSubscriptions();

    /// <summary>
    /// Answer to the service's [4] Resync control frame — Microsoft's explicit "data may
    /// have been lost" signal (adopted 8 Aug 2026; before this the frame was silently
    /// dropped, leaving an announced loss unrepaired until the next reconnect or poll).
    /// Reconciles the ACTIVE subscribed titles through the existing bounded REST path;
    /// subscriptions themselves survive a Resync and are not rebuilt. Suppressed inside
    /// <see cref="XboxRtaWatcherOptions.ResyncSuppression"/> of a (re)connect (whose own
    /// reconcile already fetched current state) and of a previous Resync pass (repeated
    /// frames coalesce).
    /// </summary>
    public async Task HandleResyncAsync(CancellationToken ct = default)
    {
        List<string>? pending = null;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = _utcNow();
            if (now - _lastConnectedAt < _options.ResyncSuppression
                || now - _lastResyncAt < _options.ResyncSuppression)
            {
                return;
            }
            _lastResyncAt = now;
            var due = SnapshotTitles()
                .Where(t => t.Active && t.SubscriptionId is not null)
                .Select(t => t.TitleId)
                .ToList();
            if (due.Count > 0) pending = due;
        }
        finally
        {
            _gate.Release();
        }

        // Outside the gate deliberately (the RTA-1 rule shared by every reconcile caller).
        await ReconcilePendingAsync(pending, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// One RTA event frame. "Achieved" progression entries feed the shared unlock funnel
    /// (dedupe → toast → snapshot reconciliation heals cached state); anything else is
    /// captured verbatim for the V2 design and acted on not at all. Unknown subscription
    /// ids are stale leftovers and are ignored.
    /// </summary>
    public async Task HandleEventAsync(int subscriptionId, JsonElement payload,
        CancellationToken ct = default)
    {
        string? pending = null;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            TrackedTitle? tracked;
            lock (_titles)
            {
                if (!_bySubscription.TryGetValue(subscriptionId, out var titleId)
                    || !_titles.TryGetValue(titleId, out tracked))
                {
                    return;
                }
            }

            if (payload.ValueKind != JsonValueKind.Object
                || !payload.TryGetProperty("progression", out var progression)
                || progression.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            // 0.55.108: any well-formed frame for a tracked title is evidence of play.
            if (progression.EnumerateArray().Any(e => e.ValueKind == JsonValueKind.Object
                    && !string.IsNullOrEmpty(ReadString(e, "id"))))
            {
                _lastActivity[tracked.TitleId] = _utcNow();
            }

            var cached = _cache.TryLoadXboxSnapshot(_xuid, tracked.TitleId);
            var recordedNew = false;
            var sawOther = false;
            foreach (var entry in progression.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                var id = ReadString(entry, "id");
                if (string.IsNullOrEmpty(id)) continue;
                var state = ReadString(entry, "progressState") ?? "";
                if (!state.Equals("Achieved", StringComparison.OrdinalIgnoreCase))
                {
                    sawOther = true;
                    ApplyProgress(tracked, cached, id, entry);
                    continue;
                }

                var unlockedAt = ReadTime(entry, "timeUnlocked") ?? DateTimeOffset.Now;
                var def = FindDef(cached, id, tracked.Scid);
                // The cached def's SCID string matches what the polling path records, so
                // the INSERT-OR-IGNORE dedupe holds across both paths.
                var scid = def?.Scid ?? tracked.Scid;
                if (!_cache.RecordXboxUnlock(_xuid, tracked.TitleId, id, scid, unlockedAt))
                    continue; // another path saw it first — never a second toast

                recordedNew = true;
                AchievementUnlocked?.Invoke(tracked.TitleId,
                    def ?? new XboxAchievementDef(id, scid, id, "", "", false, "", 0, null),
                    unlockedAt);
                PromoteUnlock(tracked.TitleId, id, scid, unlockedAt);
            }

            if (sawOther) CaptureProgressFrame(payload);
            if (recordedNew)
            {
                // One snapshot fetch heals player state, counts, and Gamerscore through
                // the existing monotonic save path (no new cache write paths). Deferred to
                // outside the gate (RTA-1): the toast has already been raised by this point,
                // so holding the gate through a budget-paced round trip only delayed the NEXT
                // frame — which is precisely the second unlock of a burst.
                pending = tracked.TitleId;
            }
        }
        finally
        {
            _gate.Release();
        }

        if (pending is not null) await ReconcileTitleAsync(pending, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes the pushed unlock through to the cached player-state row — the
    /// "update the player-state row" step `docs/RTA-IMPLEMENTATION-PLAN.md` specified for
    /// this handler (CR-09(b)). Until it existed, a push left the row locked until a REST
    /// reconciliation landed, so a failed or empty reconciliation showed the achievement
    /// still locked beside its own toast until the next poll — up to five minutes once
    /// candidate 5 relief applies — and nothing survived a restart.
    ///
    /// Deliberately AFTER the unlock event, and fail-soft, for one reason each. After,
    /// because the roughly one-second toast is the entire point of this feature and must
    /// never queue behind a SQLite write: writers serialise, and a concurrent library sync
    /// or snapshot save can hold the write lock up to the five-second busy timeout.
    /// Fail-soft, because the dedupe row is already committed by this point — if a write
    /// surprise escaped here it would cost the toast AND the reconciliation, and the poll
    /// path could never re-toast the unlock because its own RecordXboxUnlock would return
    /// false forever. The celebration does not depend on this write either: it counts the
    /// incoming unlock in explicitly, so it reads the same before and after.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification =
        "Promotion is a durability improvement behind an already-raised toast: no cache " +
        "surprise may break the event chain or skip the reconciliation. Failures are logged.")]
    private void PromoteUnlock(string titleId, string id, string scid, DateTimeOffset unlockedAt)
    {
        try
        {
            _cache.PromoteXboxAchievementUnlocked(_xuid, titleId, id, scid, unlockedAt);
        }
        catch (Exception ex)
        {
            _diagnostics.WriteException("Xbox", "Rta.Promote", ex, severity: "Warning");
        }
    }

    /// <summary>Modern titles' SCID derives from the title id (probe-verified); null when
    /// the id is not the modern decimal form.</summary>
    public static string? DeriveModernScid(string titleId) =>
        uint.TryParse(titleId, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? string.Create(CultureInfo.InvariantCulture, $"00000000-0000-0000-0000-0000{value:x8}")
            : null;

    private List<TrackedTitle> SnapshotTitles()
    {
        lock (_titles) return [.. _titles.Values];
    }

    private void ClearSubscriptions()
    {
        List<string> cleared;
        lock (_titles)
        {
            _bySubscription.Clear();
            cleared = [.. _titles.Values.Where(t => t.SubscriptionId is not null).Select(t => t.TitleId)];
            foreach (var tracked in _titles.Values)
                tracked.SubscriptionId = null;
        }

        // Both directions, or the UI would keep promising real-time tracking after a socket drop —
        // the failure this event exists to prevent, inverted.
        foreach (var titleId in cleared)
            CoverageChanged?.Invoke(titleId);
    }

    private string? ResolveScid(string titleId)
    {
        // Cached defs are authoritative (legacy titles have real GUID SCIDs — Destiny);
        // the modern derivation covers titles the cache has never seen.
        var cached = _cache.TryLoadXboxSnapshot(_xuid, titleId);
        // The majority SCID, with a TIE-BREAK (audit chunk 2, 2 August 2026). Without one,
        // two SCIDs holding equally many definitions left the winner to whatever order the
        // cache happened to return — and this string becomes the RTA SUBSCRIPTION URL, so an
        // unstable answer means real-time unlocks silently attach to a different service
        // configuration between runs of the same title. Ordering by the id itself makes it
        // deterministic; which of a tied pair wins matters far less than that it is always
        // the same one.
        var fromDefs = cached?.Defs
            .Where(d => !string.IsNullOrEmpty(d.Scid))
            .GroupBy(d => d.Scid, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault()?.Key;
        return fromDefs ?? DeriveModernScid(titleId);
    }

    /// <summary>
    /// Subscribes the title and returns the title id that still needs reconciling, or null.
    /// </summary>
    /// <remarks>
    /// <b>It RETURNS the reconcile instead of performing it, and that is the whole point</b>
    /// (audit round 2, <c>RTA-1</c>). The reconcile is a budget-paced OpenXBL round trip, and
    /// every caller of this method holds <see cref="_gate"/> — so awaiting it here parked the
    /// shared watcher gate on the request scheduler, where at the hard floor it can wait the
    /// remainder of a FIVE-MINUTE probe interval. Later achievement frames, presence updates
    /// and reconnects all queue on that gate, so a second unlock in a burst could not be
    /// deduped, recorded or toasted until it released.
    /// </remarks>
    private async Task<string?> TrySubscribeAsync(TrackedTitle tracked, bool reconcile, CancellationToken ct)
    {
        int subscriptionId;
        try
        {
            subscriptionId = await _subscriber.SubscribeAsync(
                $"https://achievements.xboxlive.com/users/xuid({_xuid})/achievements/{tracked.Scid}",
                ct).ConfigureAwait(false);
        }
        catch (RtaException ex)
        {
            // Not connected or rejected — the next presence tick or reconnect retries.
            _diagnostics.WriteException("Xbox", "Rta.Subscribe", ex, severity: "Warning");
            return null;
        }

        lock (_titles)
        {
            tracked.SubscriptionId = subscriptionId;
            _bySubscription[subscriptionId] = tracked.TitleId;
        }

        // Raised outside the lock, and BEFORE the reconcile below: the reconcile costs a REST
        // round trip, and the owner-visible point of this event is that the app stops claiming a
        // stale cache the instant coverage is real.
        CoverageChanged?.Invoke(tracked.TitleId);

        return reconcile ? tracked.TitleId : null;
    }

    /// <summary>
    /// Runs the reconciles a handler collected, AFTER it has released <see cref="_gate"/>.
    /// </summary>
    /// <remarks>
    /// Safe outside the gate because <see cref="ReconcileTitleAsync"/> takes only a title id
    /// and touches the cache and the data source — never <c>_titles</c> or
    /// <c>_bySubscription</c>, which have their own <c>lock</c> anyway. Two reconciles landing
    /// on one title cannot corrupt anything either: the save path is monotonic and unlocks go
    /// through the shared dedupe, which is exactly why the polling watcher and this one have
    /// always been able to write concurrently. Distinct ids only avoid duplicate traffic.
    /// <para>
    /// The handler still awaits this before its own task completes, so callers see no change
    /// in contract — only the gate is released earlier.
    /// </para>
    /// </remarks>
    private async Task ReconcilePendingAsync(List<string>? titleIds, CancellationToken ct)
    {
        if (titleIds is null) return;
        foreach (var titleId in titleIds.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            await ReconcileTitleAsync(titleId, ct).ConfigureAwait(false);
        }
    }

    private async Task ReconcileTitleAsync(string titleId, CancellationToken ct)
    {
        if (ReconcileSuspended) return;
        // Reconciles are automatic catch-up traffic: they yield the shared
        // OpenXBL budget to interactive requests (0.49.14).
        using var _ = XboxRequestLanes.EnterBackground();
        // Mirrors the polling watcher's RefreshTitleAsync exactly: seed the baseline from
        // the cache, save monotonically, record through the shared dedupe, and never toast
        // history on a title's first-ever snapshot.
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hasBaseline = SeedKnownUnlocked(titleId, known);
        XboxSnapshot snapshot;
        try
        {
            var expectedTotal = _cache.GetXboxAchTotal(_xuid, titleId);
            snapshot = await _source.GetAchievementsAsync(_xuid, titleId, expectedTotal, ct)
                .ConfigureAwait(false);
        }
        catch (XboxApiException ex)
        {
            // Fail-soft: the untouched polling watcher covers the gap on its own cadence.
            _diagnostics.WriteException("Xbox", "Rta.Reconcile", ex, severity: "Warning");
            return;
        }
        if (snapshot.Defs.Count == 0) return;

        _cache.SaveXboxSnapshot(_xuid, snapshot);
        StateRefreshed?.Invoke(snapshot);

        foreach (var state in snapshot.PlayerState.Values)
        {
            if (!state.Unlocked || !known.Add(state.Key)) continue;
            var unlockedAt = state.UnlockTime ?? DateTimeOffset.Now;
            if (!_cache.RecordXboxUnlock(_xuid, titleId, state.Id, state.Scid, unlockedAt)) continue;
            if (!hasBaseline) continue;

            var def = snapshot.Defs.FirstOrDefault(d =>
                          d.Id.Equals(state.Id, StringComparison.OrdinalIgnoreCase) &&
                          d.Scid.Equals(state.Scid, StringComparison.OrdinalIgnoreCase))
                      ?? new XboxAchievementDef(
                          state.Id, state.Scid, state.Id, "", "", false, "", 0, null);
            AchievementUnlocked?.Invoke(titleId, def, unlockedAt);
        }
    }

    private bool SeedKnownUnlocked(string titleId, HashSet<string> known)
    {
        var cached = _cache.TryLoadXboxSnapshot(_xuid, titleId);
        if (cached is null) return false;
        foreach (var state in cached.PlayerState.Values)
        {
            if (state.Unlocked) known.Add(state.Key);
        }
        return true;
    }

    private static XboxAchievementDef? FindDef(XboxSnapshot? cached, string id, string scid) =>
        cached?.Defs.FirstOrDefault(d =>
            d.Id.Equals(id, StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrEmpty(scid)
             || d.Scid.Equals(scid, StringComparison.OrdinalIgnoreCase)));

    private void CaptureProgressFrame(JsonElement payload)
    {
        // Verbatim by owner decision (plan decision 3): these frames are the design input
        // for V2 live progress. Bounded — an oversized file starts a fresh window because
        // recent samples are the useful ones. Fail-soft: capture must never break the
        // unlock path. Size is read BEFORE any delete (FileInfo.Length after Delete throws).
        try
        {
            Directory.CreateDirectory(_diagnostics.DirectoryPath);
            var path = ProgressCapturePath;
            var info = new FileInfo(path);
            if (info.Exists && info.Length > _options.ProgressCaptureMaxBytes)
                File.Delete(path);
            File.AppendAllText(path,
                $"{_utcNow().ToString("O", CultureInfo.InvariantCulture)} {payload.GetRawText()}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort only.
        }
    }

    /// <summary>
    /// RTA V2: turns a non-Achieved progression entry into a cache update + UI event.
    /// The evidence shape (FH6 capture, 26 July 2026): requirements carry string
    /// current/target values. The first requirement with a positive target wins; a
    /// frame without one is capture-only. Everything is tolerant — progress display
    /// must never break the unlock path.
    /// </summary>
    private void ApplyProgress(TrackedTitle tracked, XboxSnapshot? cached,
        string id, JsonElement entry)
    {
        if (!entry.TryGetProperty("requirements", out var requirements)
            || requirements.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        // 0.54.50: the same picker as the REST parser (shared helper, hunt-B #4), fed every
        // requirement with the service's operation: the zero-GUID pseudo-requirement is dropped
        // there, a lone MINIMUM rule is lower-is-better, several rules are met-of-total.
        var rules = new List<Core.Xbox.XboxProgressRequirements.Requirement>();
        foreach (var requirement in requirements.EnumerateArray())
        {
            if (requirement.ValueKind != JsonValueKind.Object) continue;
            if (!TryReadNumber(requirement, "target", out var target) || target <= 0) continue;
            double? current = TryReadNumber(requirement, "current", out var value) ? value : null;
            rules.Add(new Core.Xbox.XboxProgressRequirements.Requirement(
                ReadString(requirement, "id"), current, target, ReadString(requirement, "operationType")));
        }
        var picked = Core.Xbox.XboxProgressRequirements.Pick(rules);
        if (picked.Current is not { } pickedCurrent || picked.Target is not { } pickedTarget) return;

        var scid = FindDef(cached, id, tracked.Scid)?.Scid ?? tracked.Scid;
        if (_cache.UpdateXboxAchievementProgress(
                _xuid, tracked.TitleId, id, scid, pickedCurrent, pickedTarget, picked.Kind))
        {
            ProgressUpdated?.Invoke(new XboxRtaProgressUpdate(
                tracked.TitleId, id, scid, pickedCurrent, pickedTarget, picked.Kind));
        }
    }

    /// <summary>Reads a numeric value the service ships as a JSON string ("47") or number.</summary>
    private static bool TryReadNumber(JsonElement element, string property, out double value)
    {
        value = 0;
        if (!element.TryGetProperty(property, out var raw)) return false;
        return raw.ValueKind switch
        {
            JsonValueKind.Number => raw.TryGetDouble(out value),
            JsonValueKind.String => double.TryParse(raw.GetString(),
                NumberStyles.Float, CultureInfo.InvariantCulture, out value),
            _ => false,
        };
    }

    private static string? ReadString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static DateTimeOffset? ReadTime(JsonElement element, string property) =>
        ReadString(element, property) is { } text
        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;
}
