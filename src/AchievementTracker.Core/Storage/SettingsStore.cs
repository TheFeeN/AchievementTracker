using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AchievementTracker.Core.Storage;

public sealed class AppSettings
{
    public const int MinUnlockBannerSeconds = 3;
    public const int MaxUnlockBannerSeconds = 60;
    public const int DefaultUnlockBannerSeconds = 10;
    public const int MinUiScalePercent = 100;
    public const int MaxUiScalePercent = 175;
    public const int DefaultUiScalePercent = 100;

    public string? SteamId64 { get; set; }
    public string? PersonaName { get; set; }

    /// <summary>The SteamID/profile input as entered in Settings; may be unvalidated.</summary>
    public string? SteamAccountInput { get; set; }

    /// <summary>Steam Web API key, DPAPI-encrypted for the current Windows user, base64-encoded.</summary>
    public string? ApiKeyProtected { get; set; }

    /// <summary>How often to poll for new unlocks while a game is running (min 15).</summary>
    public int PollIntervalSeconds { get; set; } = 20;

    /// <summary>How long the in-app unlock banner stays visible, in seconds (3–60).</summary>
    public int UnlockBannerSeconds { get; set; } = DefaultUnlockBannerSeconds;

    /// <summary>UI scale as a percentage; 100 is the standard size (100–175).</summary>
    public int UiScalePercent { get; set; } = DefaultUiScalePercent;

    /// <summary>Hide Steam games not confirmed to have achievements from the library list.</summary>
    public bool SteamShowOnlyAchievementGames { get; set; }

    /// <summary>Accent colour hex (e.g. "#F28C28"). Null = app default.</summary>
    public string? AccentColor { get; set; }

    /// <summary>Base background colour hex; panel/item shades derive from it. Null = app default.</summary>
    public string? BackgroundColor { get; set; }

    /// <summary>OpenXBL API key, DPAPI-encrypted (current user), base64. Null = Xbox not connected.</summary>
    public string? XboxApiKeyProtected { get; set; }

    public string? XboxXuid { get; set; }

    public string? XboxGamertag { get; set; }

    /// <summary>Last known Gamerscore, cached for the account-badge tooltip.</summary>
    public int? XboxGamerscore { get; set; }

    /// <summary>Xbox achievement poll interval while a title is active (min 60 — OpenXBL free-tier budget).</summary>
    public int XboxPollIntervalSeconds { get; set; } = 60;

    /// <summary>Persistently disables automatic Xbox API traffic. Manual Sync/Refresh remain available.</summary>
    public bool XboxAutoSyncPaused { get; set; }

    /// <summary>Hide Xbox titles with no achievements and no Gamerscore (apps, demos, betas).</summary>
    public bool XboxShowOnlyAchievementGames { get; set; }

    /// <summary>Sony NPSSO token, DPAPI-encrypted (current user), base64. Null = PlayStation not connected.</summary>
    public string? PsnNpssoProtected { get; set; }

    public string? PsnAccountId { get; set; }

    public string? PsnOnlineId { get; set; }

    /// <summary>Last known total earned trophies, cached for the account-badge tooltip.</summary>
    public int? PsnTrophyTotal { get; set; }

    public int? PsnBronzeTrophies { get; set; }
    public int? PsnSilverTrophies { get; set; }
    public int? PsnGoldTrophies { get; set; }
    public int? PsnPlatinumTrophies { get; set; }

    /// <summary>PSN activity poll interval (min 60 — Sony's unofficial API is rate-limited).</summary>
    public int PsnPollIntervalSeconds { get; set; } = 60;

    public bool PsnAutoSyncPaused { get; set; }

    /// <summary>Hide PlayStation titles reporting no trophies at all.</summary>
    public bool PsnShowOnlyTrophyGames { get; set; }

    public bool IsPsnConfigured =>
        !string.IsNullOrEmpty(PsnAccountId) && !string.IsNullOrEmpty(PsnNpssoProtected);

    public bool IsXboxConfigured =>
        !string.IsNullOrEmpty(XboxXuid) && !string.IsNullOrEmpty(XboxApiKeyProtected);

    public bool IsConfigured =>
        !string.IsNullOrEmpty(SteamId64) && !string.IsNullOrEmpty(ApiKeyProtected);

    public static int ClampUnlockBannerSeconds(int seconds) =>
        Math.Clamp(seconds, MinUnlockBannerSeconds, MaxUnlockBannerSeconds);

    public static int ClampUiScalePercent(int percent) =>
        Math.Clamp(percent, MinUiScalePercent, MaxUiScalePercent);
}

/// <summary>
/// Persists settings to %APPDATA%\AchievementTracker\settings.json.
/// The API key is never stored in plain text — it is protected with Windows
/// DPAPI (current-user scope), so only this Windows account can decrypt it.
/// </summary>
public static class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsPath))
            {
                var json = File.ReadAllText(AppPaths.SettingsPath);
                return JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
            }
        }
        catch (Exception)
        {
            // Corrupt settings fall back to a clean slate; the user just reconnects.
        }
        return new AppSettings();
    }

    public static void Save(AppSettings settings)
    {
        AppPaths.EnsureDataDir();
        File.WriteAllText(AppPaths.SettingsPath, JsonSerializer.Serialize(settings, JsonOptions));
    }

    public static void SetApiKey(AppSettings settings, string apiKey) =>
        settings.ApiKeyProtected = Protect(apiKey);

    public static string? TryGetApiKey(AppSettings settings) =>
        Unprotect(settings.ApiKeyProtected);

    public static void SetXboxApiKey(AppSettings settings, string apiKey) =>
        settings.XboxApiKeyProtected = Protect(apiKey);

    public static string? TryGetXboxApiKey(AppSettings settings) =>
        Unprotect(settings.XboxApiKeyProtected);

    public static void SetPsnNpsso(AppSettings settings, string npsso) =>
        settings.PsnNpssoProtected = Protect(npsso);

    public static string? TryGetPsnNpsso(AppSettings settings) =>
        Unprotect(settings.PsnNpssoProtected);

    private static string Protect(string secret) =>
        Convert.ToBase64String(ProtectedData.Protect(
            Encoding.UTF8.GetBytes(secret), optionalEntropy: null, DataProtectionScope.CurrentUser));

    private static string? Unprotect(string? protectedBase64)
    {
        if (string.IsNullOrEmpty(protectedBase64)) return null;
        try
        {
            var bytes = ProtectedData.Unprotect(
                Convert.FromBase64String(protectedBase64), null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch (Exception)
        {
            return null; // Different Windows user or corrupted value — force reconfiguration.
        }
    }
}
