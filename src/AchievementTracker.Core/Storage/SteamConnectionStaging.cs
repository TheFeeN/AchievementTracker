namespace AchievementTracker.Core.Storage;

/// <summary>
/// Pure representation of the Steam identity fields produced by Settings'
/// non-validating Save action. Keeping this decision outside WPF makes its
/// activation semantics deterministic and testable.
/// </summary>
public sealed record StagedSteamConnection(
    string? AccountInput,
    string? ActiveSteamId64,
    string? PersonaName);

public static class SteamConnectionStaging
{
    public static StagedSteamConnection ForValidated(
        string idInput, string activeSteamId64, string? personaName)
    {
        if (string.IsNullOrWhiteSpace(activeSteamId64))
            throw new ArgumentException("A validated Steam ID is required.", nameof(activeSteamId64));
        return new StagedSteamConnection(idInput, activeSteamId64, personaName);
    }

    public static StagedSteamConnection ForSaveOnly(
        string apiKey,
        string idInput,
        string? existingApiKey,
        string previousInput,
        string? activeSteamId64,
        string? personaName)
    {
        if (apiKey.Length == 0)
            return new StagedSteamConnection(null, null, null);

        var connectionUnchanged = apiKey == existingApiKey && idInput == previousInput;
        if (connectionUnchanged)
            return new StagedSteamConnection(idInput, activeSteamId64, personaName);

        // Save-only may persist edited input, but changed credentials are not
        // active until Test & Save has successfully validated the account.
        return new StagedSteamConnection(idInput, null, null);
    }
}
