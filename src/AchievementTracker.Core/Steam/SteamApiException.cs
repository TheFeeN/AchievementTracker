namespace AchievementTracker.Core.Steam;

/// <summary>A Steam Web API call failed in a way we can explain to the user.</summary>
public sealed class SteamApiException : Exception
{
    public SteamApiException(string message) : base(message) { }
    public SteamApiException(string message, Exception inner) : base(message, inner) { }
}
