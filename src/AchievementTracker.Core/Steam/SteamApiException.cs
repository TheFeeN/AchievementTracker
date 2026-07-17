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
}
