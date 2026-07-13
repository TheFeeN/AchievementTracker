using Microsoft.Win32;

namespace AchievementTracker.Core.Steam;

/// <summary>
/// Detects the currently running Steam game. The Steam client writes the active
/// App ID to HKCU\Software\Valve\Steam\RunningAppID (0 when no game is running).
/// </summary>
public static class SteamRunningGame
{
    public static uint? GetRunningAppId()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            var value = key?.GetValue("RunningAppID");
            if (value is int i && i > 0)
                return unchecked((uint)i);
            if (value is long l && l > 0)
                return (uint)l;
        }
        catch (Exception)
        {
            // Registry unavailable (e.g. Steam not installed) — treated as "no game running".
        }
        return null;
    }
}
