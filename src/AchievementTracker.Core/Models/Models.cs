namespace AchievementTracker.Core.Models;

/// <summary>A game in the user's library.</summary>
public sealed record OwnedGame(uint AppId, string Name, int PlaytimeMinutes, string? IconHash, long LastPlayedUnix = 0)
{
    public string? IconUrl => string.IsNullOrEmpty(IconHash)
        ? null
        : $"https://media.steampowered.com/steamcommunity/public/images/apps/{AppId}/{IconHash}.jpg";
}

/// <summary>An achievement definition from the game's schema (same for every player).</summary>
public sealed record AchievementDef(
    string ApiName,
    string DisplayName,
    string Description,
    bool Hidden,
    string IconUrl,
    string IconGrayUrl);

/// <summary>
/// One player's state for a single achievement. Progress values are best-effort
/// (scraped from the community page, since the Web API does not expose the
/// stat→achievement mapping) and null when the game doesn't track progress.
/// </summary>
/// <param name="DisplayName">
/// The achievement's localised name when the response carried one, else null. Steam's
/// GetPlayerAchievements returns name/description alongside the state whenever the request asks
/// for a language, which this app always does — so the walk that only wanted unlock state gets
/// the display strings for free. Null means "this response did not say", never "no name".
/// </param>
public sealed record PlayerAchievement(
    string ApiName,
    bool Unlocked,
    DateTimeOffset? UnlockTime,
    double? ProgressCurrent = null,
    double? ProgressTarget = null,
    string? DisplayName = null,
    string? Description = null);

/// <summary>
/// A fresh numeric progress value scraped for one Steam achievement. Steam's Web API exposes the
/// final locked/unlocked state but not the stat-to-achievement mapping required for these counters.
/// </summary>
public sealed record AchievementProgress(
    string ApiName,
    double Current,
    double Target);

/// <summary>Everything known about one game's achievements for one player at a point in time.</summary>
public sealed record GameAchievementSnapshot(
    uint AppId,
    IReadOnlyList<AchievementDef> Defs,
    IReadOnlyDictionary<string, PlayerAchievement> PlayerState,
    IReadOnlyDictionary<string, double> GlobalPercent,
    DateTimeOffset FetchedAt,
    bool IsComplete = true);

/// <summary>Basic profile info, including the game currently being played (if public).</summary>
public sealed record PlayerSummary(
    string SteamId,
    string PersonaName,
    string? AvatarUrl,
    uint? CurrentGameAppId,
    string? CurrentGameName);

/// <summary>Raised when the unlock watcher detects a newly unlocked achievement.</summary>
public sealed record UnlockedAchievement(uint AppId, AchievementDef Def, DateTimeOffset UnlockTime);

/// <summary>
/// The shared failure taxonomy for every platform API exception (audit M-03).
/// Caller cancellation is deliberately absent: a cancelled caller token always
/// propagates as <see cref="OperationCanceledException"/>, never as a platform
/// exception.
/// </summary>
public enum ApiFailureKind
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
