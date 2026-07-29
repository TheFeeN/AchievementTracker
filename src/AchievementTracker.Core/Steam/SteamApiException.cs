using AchievementTracker.Core.Models;

namespace AchievementTracker.Core.Steam;

/// <summary>A Steam Web API call failed in a classified, actionable way.</summary>
public sealed class SteamApiException : Exception
{
    public SteamApiException(string message) : this(message, ApiFailureKind.Unknown) { }

    public SteamApiException(string message, Exception inner)
        : this(message, ApiFailureKind.TransientNetwork, inner: inner) { }

    public SteamApiException(
        string message,
        ApiFailureKind kind,
        TimeSpan? retryAfter = null,
        Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind;
        RetryAfter = retryAfter;
    }

    public ApiFailureKind Kind { get; }

    public TimeSpan? RetryAfter { get; }

    public bool IsTransient => Kind is ApiFailureKind.TransientNetwork
        or ApiFailureKind.Timeout
        or ApiFailureKind.RateLimited
        or ApiFailureKind.Service;

    /// <summary>
    /// The owner has to change something before automatic Steam traffic can succeed — a rejected
    /// API key, or a profile whose game details are not public. Mirrors
    /// <c>XboxApiException.Unauthorized</c>: stop retrying and ask the user to fix it.
    /// </summary>
    /// <remarks>
    /// Deliberately NOT <c>!IsTransient</c>, and that distinction is the whole point (CR-14,
    /// audit finding #1, 29 July 2026). <see cref="IsTransient"/> answers "will waiting help?",
    /// which is a question about RETRY timing. Whether to abandon automatic syncing is a different
    /// question about the OWNER'S configuration, and treating the first as the second made every
    /// non-transient kind terminal — including <see cref="ApiFailureKind.MalformedResponse"/>,
    /// which <c>SteamAchievementProvider.GetGameAchievementsAsync</c> raises deliberately and
    /// softly for an incomplete snapshot ("the last complete cache was preserved") as a
    /// carry-on-with-the-cache signal. A single game whose schema and player-state counts disagreed
    /// therefore ended Steam unlock detection for EVERY game until the app was restarted.
    /// A per-response data problem must never be read as an account-level fault.
    /// </remarks>
    public bool StopsAutomaticSync => Kind is ApiFailureKind.Authentication
        or ApiFailureKind.Privacy;
}
