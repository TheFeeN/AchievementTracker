using System.Text.Json;
using AchievementTracker.Core.Services;

namespace AchievementTracker.Core.XboxLive;

/// <summary>
/// Per-title presence push over the ACHIEVEMENT socket's deterministic sign-in (owner
/// build order 8 Aug 2026 evening, after the third probe proved the route live:
/// `…/titles/{titleId}` subscriptions were accepted instantly on the owner's own XSTS
/// where the nonce route's account-wide subscription is a server-side lottery, and the
/// quit/launch events — plain <c>"ended:2015790908"</c> / <c>"started:2015790908"</c>
/// strings — arrived within seconds of the real transitions).
/// <para>
/// The subscription set is the recently played titles (the launch a push must catch is
/// by definition of a title we know) plus anything active. Events are TRIGGERS like
/// every presence push: one poke, one ordinary confirm poll — no state is parsed beyond
/// the started/ended shape, and each such event is material by definition, so no
/// fingerprint is needed. This layer is ADDITIVE: it changes no cadence rule — the
/// account-wide channel still owns the 5-minute idle relief when Microsoft accepts it,
/// and when that channel is refused these subscriptions keep recent-title transitions
/// instant while the polls run at the ordinary cadence.
/// </para>
/// </summary>
public sealed class XboxTitlePresenceRta
{
    /// <summary>How many recently played titles hold a presence subscription. Presence
    /// subscriptions are cheap (Microsoft's published cap is 2,500) — this bounds the
    /// resubscribe burst on every reconnect, not the service.</summary>
    public const int MaxSubscribedTitles = 20;

    /// <summary>
    /// Gap between bootstrap subscribes. Owner-observed 9 Aug 2026, one minute after the
    /// presence diagnostics shipped: Microsoft rejected a per-title subscribe with
    /// <c>(1001) The client has issued too many concurrent or consecutive operations.</c>
    /// The count bound above limits how MANY titles are subscribed; it does nothing about
    /// how FAST, and twenty back-to-back subscribes trip the service's rate limiter. A
    /// rejected title is swallowed fail-soft and simply never gets push coverage until the
    /// next reconnect — silently, which is why this went unnoticed until the log named it.
    /// <para>
    /// 250 ms puts a full twenty-title bootstrap at ~5 s. Nothing waits on it: the ordinary
    /// presence poll covers every title meanwhile, and a title that goes active before its
    /// subscribe lands is picked up by <see cref="NotifyPresenceAsync"/>.
    /// </para>
    /// </summary>
    public static readonly TimeSpan SubscribePacing = TimeSpan.FromMilliseconds(250);

    private readonly RtaConnection _connection;
    private readonly string _xuid;
    private readonly Func<IReadOnlyList<string>> _recentTitleIds;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly object _gate = new();
    private readonly Dictionary<int, string> _bySubscription = [];
    private readonly HashSet<string> _subscribed = new(StringComparer.OrdinalIgnoreCase);

    private readonly DiagnosticLog _diagnostics;

    public XboxTitlePresenceRta(RtaConnection connection, string xuid,
        Func<IReadOnlyList<string>> recentTitleIds,
        DiagnosticLog? diagnostics = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _connection = connection;
        _xuid = xuid;
        _recentTitleIds = recentTitleIds;
        _diagnostics = diagnostics ?? DiagnosticLog.Current;
        _delay = delay ?? (static (duration, ct) => Task.Delay(duration, ct));
    }

    /// <summary>A subscribed title started or ended: run one confirm poll now.</summary>
    public event Action? PokeRequested;

    /// <summary>
    /// A subscribed title started (true) or ended (false). While Xbox auto-sync is paused no
    /// presence is polled, so this is what tells the real-time unlock watcher which games are
    /// running (review XBX-19, owner decision D8).
    /// </summary>
    public event Action<bool, string>? TransitionObserved;

    /// <summary>How many titles currently hold a live presence subscription — the
    /// tooltip's honest "recent games connected" figure (0.52.25).</summary>
    public int SubscribedCount
    {
        get { lock (_gate) { return _subscribed.Count; } }
    }

    /// <summary>
    /// Answer to every (re)connect: server-side subscriptions died with the old socket,
    /// so the current recent-titles set subscribes afresh. Individual refusals are
    /// tolerated silently — a title Microsoft declines simply stays poll-covered, and
    /// the next reconnect tries again.
    /// </summary>
    public async Task HandleConnectedAsync(CancellationToken ct = default)
    {
        List<string> wanted;
        lock (_gate)
        {
            _bySubscription.Clear();
            _subscribed.Clear();
            wanted = _recentTitleIds().Take(MaxSubscribedTitles).ToList();
        }
        var first = true;
        foreach (var titleId in wanted)
        {
            // Paced, not just bounded — the service rejects a fast run of subscribes with
            // (1001) "too many concurrent or consecutive operations". No gap before the
            // first: a single-title bootstrap must stay instant.
            if (!first) await _delay(SubscribePacing, ct).ConfigureAwait(false);
            first = false;
            await TrySubscribeAsync(titleId, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The socket dropped: every subscription id is now meaningless.</summary>
    public void HandleDisconnected()
    {
        lock (_gate)
        {
            _bySubscription.Clear();
            _subscribed.Clear();
        }
    }

    /// <summary>
    /// The ordinary presence pass reported the active set: any running title not yet
    /// covered joins live, so a brand-new game gets push coverage for the REST of its
    /// session (its launch was caught by the poll; its quit will push).
    /// </summary>
    public async Task NotifyPresenceAsync(Xbox.XboxPresence presence, CancellationToken ct = default)
    {
        // XBX-10 (29 September 2026): this runs on every presence read, so with the socket down
        // it retried every active title and logged a Warning each time. The reconnect's bootstrap
        // and the first read after it cover the active set.
        if (!_connection.IsConnected) return;
        List<string> missing;
        lock (_gate)
        {
            missing = presence.ActiveTitles
                .Select(t => t.TitleId)
                .Where(id => !_subscribed.Contains(id))
                .ToList();
        }
        foreach (var titleId in missing)
        {
            await TrySubscribeAsync(titleId, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// One RTA event frame, shared with every other consumer of the socket: only frames
    /// on THIS component's subscription ids are considered, and only the started/ended
    /// shape pokes — each such event is material by definition.
    /// </summary>
    public void HandleEvent(int subscriptionId, JsonElement payload)
    {
        lock (_gate)
        {
            if (!_bySubscription.ContainsKey(subscriptionId)) return;
        }
        if (TryParseTransition(payload) is not { } transition) return;
        PokeRequested?.Invoke();
        TransitionObserved?.Invoke(transition.Started, transition.TitleId);
    }

    /// <summary>
    /// The probe-verified per-title event shape: a JSON string <c>"started:{titleId}"</c>
    /// or <c>"ended:{titleId}"</c>. Null for anything else — an unknown shape on a
    /// presence subscription is ignored rather than poked, because the 60 s active poll
    /// and the attention window already bound every miss.
    /// </summary>
    public static (bool Started, string TitleId)? TryParseTransition(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.String) return null;
        var text = payload.GetString();
        if (text is null) return null;
        if (text.StartsWith("started:", StringComparison.OrdinalIgnoreCase))
            return (true, text["started:".Length..]);
        if (text.StartsWith("ended:", StringComparison.OrdinalIgnoreCase))
            return (false, text["ended:".Length..]);
        return null;
    }

    private async Task TrySubscribeAsync(string titleId, CancellationToken ct)
    {
        try
        {
            var subId = await _connection.SubscribeAsync(
                $"https://userpresence.xboxlive.com/users/xuid({_xuid})/titles/{titleId}",
                ct).ConfigureAwait(false);
            lock (_gate)
            {
                _bySubscription[subId] = titleId;
                _subscribed.Add(titleId);
            }
        }
        catch (RtaException ex)
        {
            // Declined or unacknowledged: this title stays poll-covered; the next
            // reconnect (or a later active sighting) tries again. Never fatal.
            // 0.52.31: but no longer SILENT. One entry per title per connect attempt: a title
            // is subscribed on connect, or when a presence read first sees it active on an
            // OPEN socket (0.55.83, XBX-10: the reads used to retry it with the socket down).
            _diagnostics.WriteException("Xbox", "Presence.TitleSubscribe", ex, "Warning",
                "A per-title presence subscription was declined; that title stays " +
                "poll-covered and the next reconnect tries again.");
        }
        catch (OperationCanceledException)
        {
            // Shutdown/reconfigure — the caller owns lifecycle.
        }
    }
}
