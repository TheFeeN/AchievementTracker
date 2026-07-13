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

        // This deliberately preserves the audited 0.30.3 behavior for the
        // Phase 0 baseline. H-03's expected-failure check requires Phase 1 to
        // stop promoting this syntactic ID before validation.
        var isId64 = idInput.Length == 17 && idInput.StartsWith("765", StringComparison.Ordinal) &&
                     ulong.TryParse(idInput, out _);
        return new StagedSteamConnection(idInput, isId64 ? idInput : null, null);
    }
}
