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

    /// <param name="save">
    /// Test seam. Production passes nothing and persists through <see cref="SettingsStore"/>;
    /// checks pass their own so a wizard outcome can be asserted without touching the real
    /// <c>settings.json</c>, and so "a refused connection saves nothing" is itself assertable.
    /// </param>
    internal static async Task<SetupResult> ConnectSteamAsync(
        AppSettings settings, HttpClient http, string apiKey, string accountInput,
        Action<AppSettings>? save = null)
    {
        if (apiKey.Length == 0) return new SetupResult(false, "Enter your API key to continue.");
        if (accountInput.Length == 0) return new SetupResult(false, "Enter your profile link or SteamID64.");

        try
        {
            var client = new SteamWebApiClient(http, apiKey);
            var steamId = await SteamIdResolver.ResolveAsync(client, accountInput);
            var summary = await client.GetPlayerSummaryAsync(steamId);

            // The probe that makes this step worth having (0.54.2), and it is the only call here
            // that can see the setting. Neither of the two above can: ResolveVanityURL and
            // GetPlayerSummaries both answer normally for a profile whose Game details are
            // private, and the summary parse never reads communityvisibilitystate. Steam signals
            // that setting by answering GetOwnedGames 200 with NO games array (CR-11, 0.48.7) —
            // never a 403 — so the Privacy catch below could not fire for it and the wizard
            // reported success for exactly the account it exists to warn.
            var games = await client.GetOwnedGamesAsync(steamId);
            if (games.Count == 0)
            {
                // Deliberately NOT asserted as private: an empty answer is that setting or a
                // genuinely empty account, and this endpoint cannot tell them apart (the same
                // ambiguity CR-11 records). Naming the likely cause without claiming it is what
                // the user can act on, and a key requires a purchase, so an empty library from a
                // key-holding account is almost always the setting. Corroborate before
                // generalising, the fourth instance of that lesson.
                return new SetupResult(false,
                    "Your key works, but Steam returned no games.",
                    "That is what a private Game details setting looks like. Set it to Public, then try again. " +
                    "If you would rather keep it private, skip Steam for now, connect it in Settings and turn on local mode there. Local mode is limited.",
                    SteamPrivacyUrl);
            }

            ApplySteam(settings, apiKey, accountInput, steamId, summary);
            (save ?? SettingsStore.Save)(settings);
            return new SetupResult(true,
                $"Connected as {summary?.PersonaName ?? "your Steam account"}.");
        }
        catch (SteamApiException ex) when (ex.Kind == ApiFailureKind.Privacy)
        {
            // Kept for the endpoints that DO report privacy as a 403 "not public" — the stats
            // endpoints do, and the shared HTTP handler classifies them here. It is not what
            // catches the case above, and treating it as such is what shipped a dead screen.
            return new SetupResult(false,
                "Your key works, but your game details are private.",
                "Achievements cannot load until that is public. Change it, then try again, " +
                "or connect in Settings and use local mode, which is limited.",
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

    /// <summary>
    /// RPCS3 has no credential and no service (0.55.15): "connecting" is checking the folder
    /// holds <c>rpcs3.exe</c> and saving it. A folder whose profile has no trophies yet is still
    /// accepted, and told so, because that is every fresh RPCS3 install.
    /// </summary>
    /// <param name="save">The same test seam as <see cref="ConnectSteamAsync"/>.</param>
    internal static SetupResult ConnectRpcs3(AppSettings settings, string folderInput, Action<AppSettings>? save = null)
    {
        var folder = folderInput.Trim().Trim('"');
        if (folder.Length == 0) return new SetupResult(false, "Choose your RPCS3 folder to continue.");
        if (!System.IO.Directory.Exists(folder))
            return new SetupResult(false, "That folder does not exist.", "Use Browse… to pick it, or paste the full path.");
        if (!Core.Rpcs3.Rpcs3Install.IsInstallFolder(folder))
            return new SetupResult(false, "rpcs3.exe is not in that folder.",
                "Pick the folder that holds rpcs3.exe itself, not one above or inside it.");

        settings.Rpcs3Folder = folder;
        (save ?? SettingsStore.Save)(settings);
        return new SetupResult(true, Core.Rpcs3.Rpcs3Install.Describe(folder, settings.Rpcs3Profile));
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

    /// <summary>
    /// What a completed Xbox real-time sign-in must write. Both callers save afterwards.
    /// </summary>
    /// <remarks>
    /// ⚠ Extracted in 0.54.4 because this existed TWICE and one copy was empty. The first-run
    /// wizard's <c>OfferXboxRealtimeAsync</c> showed Microsoft's device-code dialog, let the user
    /// approve the sign-in on their phone, and then persisted nothing at all: no token, no flag,
    /// no save. Real-time unlocks silently never started and the whole flow had to be repeated
    /// from Settings. It shipped that way in 0.53.8 and was never right. One definition is the
    /// point — a second copy is what made the first one's absence invisible.
    /// </remarks>
    internal static void ApplyXboxRealtime(AppSettings settings, string refreshToken)
    {
        SettingsStore.SetXboxLiveRefreshToken(settings, refreshToken);
        settings.XboxRtaWasConnected = true;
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
