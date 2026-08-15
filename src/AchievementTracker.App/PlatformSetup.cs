using System.Net.Http;
using AchievementTracker.Core.Models;
using AchievementTracker.Core.Steam;
using AchievementTracker.Core.Storage;

namespace AchievementTracker.App;

/// <summary>The outcome of trying to connect one platform.</summary>
/// <param name="Connected">True when the service accepted the credential and settings were saved.</param>
/// <param name="Headline">One line for the user. On failure, what went wrong.</param>
/// <param name="Detail">Optional second line, and on failure what to do about it.</param>
/// <param name="FixUrl">A page that fixes the failure, when one exists.</param>
internal readonly record struct SetupResult(
    bool Connected, string Headline, string? Detail = null, string? FixUrl = null);

/// <summary>
/// Validating a credential against its service and writing the result into settings, in one
/// place (0.53.8).
/// </summary>
/// <remarks>
/// Both the Settings panel's Test and Save and the first-run wizard connect platforms, and
/// before this they would have been two implementations of the same rules. The wizard calls
/// these directly; <c>SettingsPanel</c>'s Apply methods delegate here, so the "what gets written
/// when a credential is accepted" logic exists exactly once and the existing checks that drive
/// the Settings panel cover both callers.
/// </remarks>
internal static class PlatformSetup
{
    /// <summary>Steam's privacy failure has a specific fix, and naming it is the whole point.</summary>
    internal const string SteamPrivacyUrl = "https://steamcommunity.com/my/edit/settings";

    internal static async Task<SetupResult> ConnectSteamAsync(
        AppSettings settings, HttpClient http, string apiKey, string accountInput)
    {
        if (apiKey.Length == 0) return new SetupResult(false, "Enter your API key to continue.");
        if (accountInput.Length == 0) return new SetupResult(false, "Enter your profile link or SteamID64.");

        try
        {
            var client = new SteamWebApiClient(http, apiKey);
            var steamId = await SteamIdResolver.ResolveAsync(client, accountInput);
            var summary = await client.GetPlayerSummaryAsync(steamId);

            ApplySteam(settings, apiKey, accountInput, steamId, summary);
            SettingsStore.Save(settings);
            return new SetupResult(true,
                $"Connected as {summary?.PersonaName ?? "your Steam account"}.");
        }
        catch (SteamApiException ex) when (ex.Kind == ApiFailureKind.Privacy)
        {
            // The failure worth catching here: the key is fine, the profile is not public. The
            // app has always been able to tell these apart and has never said so at the moment
            // the user could act on it, which is what makes a silently empty library look like
            // a broken app.
            return new SetupResult(false,
                "Your key works, but your game details are private.",
                "Achievements cannot load until that is public. Change it, then try again.",
                SteamPrivacyUrl);
        }
        catch (Exception ex)
        {
            return new SetupResult(false, "Steam did not accept that.", ex.Message);
        }
    }

    internal static async Task<SetupResult> ConnectXboxAsync(
        AppSettings settings, HttpClient http, Core.Xbox.XboxRequestScheduler scheduler, string apiKey)
    {
        if (apiKey.Length == 0) return new SetupResult(false, "Enter your OpenXBL key to continue.");

        try
        {
            var client = new Core.Xbox.OpenXblClient(http, apiKey, scheduler);
            var account = await client.GetAccountAsync();
            ApplyXbox(settings, apiKey, account);
            SettingsStore.Save(settings);
            return new SetupResult(true, $"Connected as {account?.Gamertag ?? "your Xbox account"}.");
        }
        catch (Exception ex)
        {
            return new SetupResult(false, "OpenXBL did not accept that key.", ex.Message);
        }
    }

    internal static async Task<SetupResult> ConnectPsnAsync(
        AppSettings settings, HttpClient http, string npsso)
    {
        if (npsso.Length == 0) return new SetupResult(false, "Paste your NPSSO token to continue.");

        try
        {
            using var client = new Core.Psn.PsnClient(http, new Core.Psn.PsnAuthenticator(npsso));
            var account = await client.GetAccountAsync();
            ApplyPsn(settings, npsso, account);
            SettingsStore.Save(settings);
            return new SetupResult(true, $"Connected as {account?.OnlineId ?? "your PSN account"}.");
        }
        catch (Exception ex)
        {
            return new SetupResult(false, "Sony did not accept that token.", ex.Message);
        }
    }

    // The apply halves, shared with SettingsPanel. Validation has already succeeded by the time
    // any of these run, so they only handle the accepted case; the Settings panel keeps its own
    // clearing and untested branches, which exist for edits it allows and the wizard does not.

    internal static void ApplySteam(
        AppSettings settings, string apiKey, string accountInput, string steamId, PlayerSummary? summary)
    {
        settings.SteamAccountInput = accountInput;
        SettingsStore.SetApiKey(settings, apiKey);
        var validated = SteamConnectionStaging.ForValidated(accountInput, steamId, summary?.PersonaName);
        settings.SteamAccountInput = validated.AccountInput;
        settings.SteamId64 = validated.ActiveSteamId64;
        settings.PersonaName = validated.PersonaName;
    }

    internal static void ApplyXbox(AppSettings settings, string apiKey, Core.Xbox.XboxAccount? account)
    {
        SettingsStore.SetXboxApiKey(settings, apiKey);
        settings.XboxXuid = account?.Xuid;
        settings.XboxGamertag = account?.Gamertag;
        settings.XboxGamerscore = account?.Gamerscore;
    }

    internal static void ApplyPsn(AppSettings settings, string npsso, Core.Psn.PsnAccount? account)
    {
        SettingsStore.SetPsnNpsso(settings, npsso);
        settings.PsnAccountId = account?.AccountId;
        settings.PsnOnlineId = account?.OnlineId;
        settings.PsnTrophyLevel = account?.TrophyLevel;
        settings.PsnTrophyLevelProgress = account?.TrophyLevelProgress;
        settings.PsnBronzeTrophies = account?.EarnedTrophies?.Bronze;
        settings.PsnSilverTrophies = account?.EarnedTrophies?.Silver;
        settings.PsnGoldTrophies = account?.EarnedTrophies?.Gold;
        settings.PsnPlatinumTrophies = account?.EarnedTrophies?.Platinum;
    }
}
