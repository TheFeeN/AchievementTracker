using AchievementTracker.Core.Models;

namespace AchievementTracker.Core.Services;

/// <summary>A platform's tripped outage state: the latest failure's owner-facing
/// message and when the failing streak first tripped the indicator.</summary>
public sealed record ServiceOutage(string Message, DateTimeOffset Since);

/// <summary>
/// Per-platform service-health aggregator behind the tab-header outage dots
/// (FeatureRequests #3, owner-designed 8 August 2026). Every platform client
/// reports each request outcome from its single HTTP boundary, so watcher,
/// library-sync and manual traffic all count without per-call-site wiring.
///
/// The rule (owner-chosen): TWO CONSECUTIVE outage-class failures trip a
/// platform; the first proof of reachability clears it. Outage-class means the
/// service failed to answer usefully — <see cref="ApiFailureKind.Service"/>,
/// <see cref="ApiFailureKind.TransientNetwork"/>, <see cref="ApiFailureKind.Timeout"/>,
/// and <see cref="ApiFailureKind.MalformedResponse"/> (a service answering
/// garbage is not syncing either, and a genuine app-side parse bug on one
/// endpoint cannot pin the dot, because every other endpoint's success clears
/// it). Everything else proves the service ANSWERED — a success, or a
/// classified auth / privacy / rate-limit / unsupported / unknown response —
/// and resets the streak: those conditions have their own surfaces (the amber
/// banners, the budget wording) and must not read as an outage. One-off blips
/// therefore stay silent, and the dot never outlives recovery by more than one
/// request.
///
/// Thread-safe: clients record from watcher and sync threads while the UI
/// reads on its one-second clock.
/// </summary>
public sealed class ServiceHealthTracker
{
    public const string Steam = "Steam";
    public const string Xbox = "Xbox";
    public const string PlayStation = "PlayStation";

    public const int TripThreshold = 2;

    private sealed class PlatformState
    {
        public int ConsecutiveFailures;
        public ServiceOutage? Outage;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, PlatformState> _platforms = new(StringComparer.Ordinal);
    private readonly Func<DateTimeOffset> _utcNow;

    /// <summary><paramref name="utcNow"/> is the M-13 clock seam (production default: real time).</summary>
    public ServiceHealthTracker(Func<DateTimeOffset>? utcNow = null) =>
        _utcNow = utcNow ?? (static () => DateTimeOffset.UtcNow);

    /// <summary>Any successful request: the service answered, so the platform is healthy.</summary>
    public void RecordSuccess(string platform)
    {
        lock (_gate)
        {
            if (_platforms.TryGetValue(platform, out var state))
            {
                state.ConsecutiveFailures = 0;
                state.Outage = null;
            }
        }
    }

    /// <summary>
    /// A failed request, classified. Outage-class kinds advance the streak (and
    /// refresh the tripped message so the tooltip shows the LATEST error);
    /// every other kind is reachability evidence and clears it.
    /// </summary>
    public void RecordFailure(string platform, ApiFailureKind kind, string message)
    {
        var countsAsOutage = kind is ApiFailureKind.Service
            or ApiFailureKind.TransientNetwork
            or ApiFailureKind.Timeout
            or ApiFailureKind.MalformedResponse;
        lock (_gate)
        {
            if (!_platforms.TryGetValue(platform, out var state))
            {
                state = new PlatformState();
                _platforms[platform] = state;
            }

            if (!countsAsOutage)
            {
                state.ConsecutiveFailures = 0;
                state.Outage = null;
                return;
            }

            state.ConsecutiveFailures++;
            if (state.ConsecutiveFailures >= TripThreshold)
            {
                // Since is the FIRST trip of this streak; the message always tracks
                // the newest failure so a changing error is visible mid-outage.
                state.Outage = new ServiceOutage(message, state.Outage?.Since ?? _utcNow());
            }
        }
    }

    /// <summary>The platform's tripped outage, or null while it is healthy/untripped.</summary>
    public ServiceOutage? OutageFor(string platform)
    {
        lock (_gate)
        {
            return _platforms.TryGetValue(platform, out var state) ? state.Outage : null;
        }
    }

    /// <summary>How many platforms are tripped right now — 2+ is the cross-service
    /// corroboration that points at this side's connection, not the platforms.</summary>
    public int TrippedCount
    {
        get
        {
            lock (_gate)
            {
                return _platforms.Values.Count(s => s.Outage is not null);
            }
        }
    }
}

/// <summary>The app-wide tracker every client records into unless a check
/// injects its own (the <see cref="Xbox.XboxRateLimit"/> idiom).</summary>
public static class ServiceHealth
{
    public static ServiceHealthTracker Current { get; } = new();
}

/// <summary>
/// Owner-facing wording for the outage dot's tooltip and the Health page (the
/// 0.46.12 precedent: user-visible wording lives in Core and is check-pinned).
/// Null = no line, the dot stays hidden. The Xbox wording names which of its
/// three dependencies broke and what still works (owner-chosen over a blunt
/// "Xbox is down", which would be wrong often enough to train him to ignore
/// it); with 2+ platforms tripped at once the wording switches to the
/// connection-side explanation — three independent services failing together
/// is evidence about this side, not them.
/// </summary>
public static class ServiceOutageStatus
{
    public static string? Line(
        string platform, ServiceOutage? outage, int trippedPlatformCount,
        bool xboxRtaConnected = false)
    {
        if (outage is null) return null;
        var headline = trippedPlatformCount >= 2
            ? "Several services are failing at once — that usually means a connection " +
              "problem on this side, not the platforms. Cached data stays available; " +
              "syncing resumes automatically."
            : platform switch
            {
                ServiceHealthTracker.Steam =>
                    "Steam's API is having trouble. Unlocks are still detected from " +
                    "Steam's local files; online confirmation and library sync catch " +
                    "up automatically when it recovers.",
                ServiceHealthTracker.Xbox when xboxRtaConnected =>
                    "OpenXBL is having trouble. Real-time unlocks still arrive for the " +
                    "game being tracked, but game start/stop detection and library " +
                    "sync are paused until it recovers.",
                ServiceHealthTracker.Xbox =>
                    "OpenXBL is having trouble and real-time unlocks are not " +
                    "connected, so new Xbox unlocks will not be noticed until it " +
                    "recovers. Cached data stays available.",
                _ =>
                    "PlayStation Network is having trouble. Trophy sync is paused; " +
                    "trophies earned now are picked up automatically when it recovers.",
            };
        return $"{headline}\nLatest error: {outage.Message}";
    }
}
