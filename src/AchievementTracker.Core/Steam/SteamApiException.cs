namespace AchievementTracker.Core.Steam;

public enum SteamFailureKind
{
    Unknown,
    TransientNetwork,
    Timeout,
    RateLimited,
    Authentication,
    Privacy,
    Unsupported,
    MalformedResponse,
    Service,
}

/// <summary>A Steam Web API call failed in a classified, actionable way.</summary>
public sealed class SteamApiException : Exception
{
    public SteamApiException(string message) : this(message, SteamFailureKind.Unknown) { }

    public SteamApiException(string message, Exception inner)
        : this(message, SteamFailureKind.TransientNetwork, inner: inner) { }

    public SteamApiException(
        string message,
        SteamFailureKind kind,
        TimeSpan? retryAfter = null,
        Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind;
        RetryAfter = retryAfter;
    }

    public SteamFailureKind Kind { get; }

    public TimeSpan? RetryAfter { get; }

    public bool IsTransient => Kind is SteamFailureKind.TransientNetwork
        or SteamFailureKind.Timeout
        or SteamFailureKind.RateLimited
        or SteamFailureKind.Service;
}
