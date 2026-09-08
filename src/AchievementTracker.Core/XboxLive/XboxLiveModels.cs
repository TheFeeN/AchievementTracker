using AchievementTracker.Core.Models;

namespace AchievementTracker.Core.XboxLive;

/// <summary>
/// A pending login.live.com device-code sign-in: the user enters <see cref="UserCode"/> at
/// <see cref="VerificationUri"/> while the app polls for the resulting tokens.
/// </summary>
public sealed record XboxLiveDeviceCodeSession(
    string UserCode,
    string VerificationUri,
    string DeviceCode,
    int IntervalSeconds,
    DateTimeOffset ExpiresAt);

/// <summary>
/// One live partial-progress push (RTA V2), already accepted by the cache: the owner's
/// counter for a locked achievement moved to <see cref="Current"/> of <see cref="Target"/>
/// (evidence: the 26 July 2026 Forza Horizon 6 capture — percent-style achievements
/// carry target 100 with current equal to the visible percent).
/// </summary>
public sealed record XboxRtaProgressUpdate(
    string TitleId,
    string AchievementId,
    string Scid,
    double Current,
    double Target,
    string? Kind = null);

/// <summary>
/// Failure from the Xbox Live auth chain (MSA device-code/refresh → user token → XSTS),
/// classified with the shared <see cref="ApiFailureKind"/> taxonomy (audit M-03) exactly
/// like <see cref="Xbox.XboxApiException"/> and <see cref="Psn.PsnApiException"/>.
/// Messages are static text and never contain token material — callers write them to
/// diagnostics and status lines verbatim.
/// </summary>
public sealed class XboxLiveAuthException : Exception
{
    /// <summary>The persisted refresh chain is dead — stop retrying and ask the user to reconnect.</summary>
    public const string ReconnectMessage =
        "Xbox Live real-time connection expired. The saved sign-in is no longer valid. " +
        "Open Settings > Xbox and use Real-time unlocks > Connect to sign in again.";

    /// <summary>Signed into the wrong Microsoft account for this app's Xbox connection.</summary>
    public const string IdentityMismatchMessage =
        "The Microsoft account you signed in with is not the Xbox account this app is " +
        "connected to. Sign in with the account that owns the connected gamertag.";

    /// <summary>No refresh token yet — the device-code connect flow has not completed.</summary>
    public const string NotConnectedMessage =
        "Xbox Live real-time is not connected. Use Real-time unlocks > Connect in " +
        "Settings > Xbox first.";

    public XboxLiveAuthException(string message, bool unauthorized = false,
        ApiFailureKind kind = ApiFailureKind.Unknown, Exception? inner = null)
        : base(message, inner)
    {
        Kind = unauthorized ? ApiFailureKind.Authentication
            : kind != ApiFailureKind.Unknown ? kind
            : ApiFailureKind.Unknown;
    }

    /// <summary>Shared failure classification (audit M-03).</summary>
    public ApiFailureKind Kind { get; }

    /// <summary>The refresh chain or account is rejected — user action required to reconnect.</summary>
    public bool Unauthorized => Kind == ApiFailureKind.Authentication;

    public bool IsTransient => Kind is ApiFailureKind.TransientNetwork
        or ApiFailureKind.Timeout
        or ApiFailureKind.RateLimited
        or ApiFailureKind.Service;
}
