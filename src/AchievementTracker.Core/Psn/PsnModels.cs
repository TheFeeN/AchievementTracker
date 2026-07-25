using AchievementTracker.Core.Models;

namespace AchievementTracker.Core.Psn;

/// <summary>The connected PSN account (never contains credentials).</summary>
public sealed record PsnAccount(
    string AccountId,
    string OnlineId,
    PsnTrophyCounts? EarnedTrophies = null,
    int? TrophyLevel = null,
    int? TrophyLevelProgress = null)
{
    public int TrophyTotal => EarnedTrophies?.Total ?? 0;
}

/// <summary>Per-tier trophy counts (bronze/silver/gold/platinum).</summary>
public sealed record PsnTrophyCounts(int Bronze, int Silver, int Gold, int Platinum)
{
    public int Total => Bronze + Silver + Gold + Platinum;
    public static PsnTrophyCounts Zero { get; } = new(0, 0, 0, 0);
}

/// <summary>A title from the account's trophy list ("games with trophy data").</summary>
public sealed record PsnGame(
    string NpCommunicationId,
    string NpServiceName,     // "trophy" = PS3/PS4/Vita, "trophy2" = PS5
    string Name,
    string? IconUrl,
    string Platform,          // e.g. "PS5", "PS4", "PS3", "PSVITA" (may be comma-joined)
    DateTimeOffset? LastUpdated,
    int ProgressPercent,
    PsnTrophyCounts Earned,
    PsnTrophyCounts Defined);

/// <summary>Current primary PlayStation presence for the connected account.</summary>
public sealed record PsnPresence(
    bool IsOnline,
    string? Platform,
    string? TitleId,
    string? GameName,
    string? IconUrl);

public sealed record PsnTrophyDef(
    int TrophyId,
    string Type,              // bronze | silver | gold | platinum
    string Name,
    string Detail,
    string IconUrl,
    bool Hidden,
    double? ProgressTarget);  // PS5 titles may define a numeric target

public sealed record PsnTrophyState(
    int TrophyId,
    bool Earned,
    DateTimeOffset? EarnedAt,
    double? RarityPercent,    // trophyEarnedRate ("5.2" = 5.2% of players)
    double? ProgressCurrent); // PS5 progress toward ProgressTarget

public sealed record PsnSnapshot(
    string NpCommunicationId,
    IReadOnlyList<PsnTrophyDef> Defs,
    IReadOnlyDictionary<int, PsnTrophyState> PlayerState,
    DateTimeOffset FetchedAt,
    bool IsComplete = true);

/// <summary>
/// Abstracts where PlayStation data comes from (Sony's unofficial mobile API
/// today). The rest of the app only sees the normalized models above.
/// </summary>
public interface IPsnDataSource
{
    Task<PsnAccount> GetAccountAsync(CancellationToken ct = default);
    Task<PsnPresence> GetPresenceAsync(string accountId, CancellationToken ct = default);
    Task<IReadOnlyList<PsnGame>> GetTrophyTitlesAsync(int maxTitles = int.MaxValue, CancellationToken ct = default);
    Task<PsnSnapshot> GetTrophiesAsync(string npCommunicationId, string npServiceName, CancellationToken ct = default);
}

public sealed class PsnApiException : Exception
{
    public const string ExpiredNpssoMessage =
        "PlayStation connection expired — your NPSSO token is no longer valid. Sign in at " +
        "playstation.com, visit ca.account.sony.com/api/v1/ssocookie to obtain a fresh " +
        "64-character NPSSO token, then paste it into Settings.";

    public PsnApiException(string message, bool unauthorized = false, TimeSpan? retryAfter = null,
        ApiFailureKind kind = ApiFailureKind.Unknown, Exception? inner = null)
        : base(message, inner)
    {
        RetryAfter = retryAfter;
        Kind = unauthorized ? ApiFailureKind.Authentication
            : kind != ApiFailureKind.Unknown ? kind
            : retryAfter is not null ? ApiFailureKind.RateLimited
            : ApiFailureKind.Unknown;
    }

    /// <summary>Shared failure classification (audit M-03).</summary>
    public ApiFailureKind Kind { get; }

    /// <summary>The NPSSO/refresh chain is dead — stop retrying and ask the user to reconnect.</summary>
    public bool Unauthorized => Kind == ApiFailureKind.Authentication;

    /// <summary>Populated from Retry-After on 429 responses; honor it exactly.</summary>
    public TimeSpan? RetryAfter { get; }

    public bool IsTransient => Kind is ApiFailureKind.TransientNetwork
        or ApiFailureKind.Timeout
        or ApiFailureKind.RateLimited
        or ApiFailureKind.Service;

    /// <summary>Persistent UI guidance shown after an unrecoverable authentication failure.</summary>
    public static string AuthRequiredMessage(string failureMessage) =>
        $"{failureMessage} Automatic PlayStation trophy syncing is stopped; cached data remains available.";
}
