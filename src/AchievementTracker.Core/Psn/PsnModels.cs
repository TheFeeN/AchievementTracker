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

    /// <summary>
    /// Per-tier maximum — the merge rule for Sony's eventually-consistent trophy pages. Earned
    /// trophies never decrease, so the higher value per tier is always the truer one: the record
    /// analogue of the cache's per-column MAX and the row's RaiseCounts (verify-psn finding 1,
    /// 0.48.31).
    /// </summary>
    public static PsnTrophyCounts Max(PsnTrophyCounts a, PsnTrophyCounts b) => new(
        Math.Max(a.Bronze, b.Bronze),
        Math.Max(a.Silver, b.Silver),
        Math.Max(a.Gold, b.Gold),
        Math.Max(a.Platinum, b.Platinum));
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
    PsnTrophyCounts Defined)
{
    /// <summary>
    /// Minutes played, matched from Sony's game-list feed by name+platform. Null
    /// means no game-list entry matched — Sony only tracks playtime from the PS4
    /// era onward, so PS3/Vita titles stay null and show no playtime line.
    /// Trophy-library upserts never touch the stored value.
    /// </summary>
    public int? PlaytimeMinutes { get; init; }
}

/// <summary>
/// An entry from Sony's game-list feed (the PS App's "hours played" source).
/// TitleId is a CUSA/PPSA store id that never matches trophy NPWR ids — rows
/// are matched by name+platform instead (the presence-matching precedent).
/// </summary>
public sealed record PsnPlayedTitle(
    string TitleId,
    string Name,
    string Category,          // observed: ps4_game | ps5_native_game | pspc_game
    int PlaytimeMinutes,
    DateTimeOffset? LastPlayed);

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
    double? ProgressTarget,   // PS5 titles may define a numeric target
    string? GroupId = null);  // Sony's trophyGroupId ("default" = base, "001"… = DLC);
                              // null = fetched before v10 stored it — renders flat until re-fetched

/// <summary>
/// One of Sony's trophy groups for a title — the base set ("default") or a DLC
/// group ("001", "002", …). Names/icons come from the trophyGroups endpoint,
/// fetched lazily only for titles that actually have non-default groups
/// (owner decision A, 30 July 2026) and cached forever.
/// </summary>
public sealed record PsnTrophyGroup(string GroupId, string Name, string IconUrl);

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

    /// <summary>
    /// Fetches the account's played-titles list (play durations, PS4 era onward)
    /// from Sony's game-list feed. Titles Sony never tracked simply don't appear.
    /// </summary>
    Task<IReadOnlyList<PsnPlayedTitle>> GetPlayedTitlesAsync(CancellationToken ct = default);
}

public sealed class PsnApiException : Exception
{
    // Ends "paste it in" rather than "paste it into Settings" (0.53.10): the first-run wizard
    // shows this message beside its own token box, where sending the user to Settings would
    // point them at a screen they do not need. Owner-reported from the setup demo.
    public const string ExpiredNpssoMessage =
        "PlayStation connection expired, your NPSSO token is no longer valid. Sign in at " +
        "playstation.com, visit ca.account.sony.com/api/v1/ssocookie to obtain a fresh " +
        "64-character NPSSO token, then paste it in.";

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

    /// <summary>
    /// Persistent UI guidance shown after repeated authentication refusals. Worded
    /// "paused while the app retries" rather than "stopped" (0.52.10): the watcher
    /// keeps retrying on its backoff, because Sony refuses a valid NPSSO
    /// intermittently and a false "stopped" would train the owner to ignore it.
    /// </summary>
    public static string AuthRequiredMessage(string failureMessage) =>
        $"{failureMessage} Automatic PlayStation trophy syncing is paused while the app retries; cached data remains available.";
}
