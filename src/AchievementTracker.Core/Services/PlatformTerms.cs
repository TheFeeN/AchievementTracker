namespace AchievementTracker.Core.Services;

/// <summary>
/// The platform terminology rule in one place (0.55.20): PlayStation says trophy, and so
/// does RPCS3, which plays PlayStation 3 discs. Every card, toast and digest line that
/// picked its word by <c>== "PlayStation"</c> asks here instead, so a platform cannot be
/// half-converted.
/// </summary>
public static class PlatformTerms
{
    public static bool SaysTrophy(string? platform) => platform is "PlayStation" or "RPCS3";
}
