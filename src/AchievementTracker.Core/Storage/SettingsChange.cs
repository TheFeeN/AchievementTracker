using System.Text.Json;

namespace AchievementTracker.Core.Storage;

/// <summary>
/// Decides whether a settings Save needs the platforms reconfigured (0.54.55; owner report
/// 15 September 2026: a Save of the new Start with Windows option greyed the Settings button
/// for "close to 10 seconds", which the log showed to be the standard post-Save reload
/// awaiting a 12-second Xbox library sync, a PlayStation sync and the Steam reload). His
/// design: <i>"if nothing has been changed on them, then there is no need to have them
/// reconfigure."</i>
/// <para>
/// <b>The safe shape is an allowlist of app-only fields, never a list of platform fields.</b>
/// A Save skips the platform half only when EVERY field that changed is on
/// <see cref="AppOnlyFields"/>. A field missing from the list therefore costs one unnecessary
/// reconfigure (the old behaviour), never a platform running on stale settings. Fields the
/// platforms' own syncs write (Gamerscore, trophy counts, the artwork backfill stamp) are
/// listed too: a sync that lands while the drawer is open would otherwise force a reload of
/// the very platform that just wrote it.
/// </para>
/// </summary>
public static class SettingsChange
{
    public static readonly IReadOnlySet<string> AppOnlyFields = new HashSet<string>(StringComparer.Ordinal)
    {
        // Notifications and interface.
        nameof(AppSettings.UnlockBannerSeconds),
        nameof(AppSettings.UnlockSoundEnabled),
        nameof(AppSettings.RaiseWindowOnUnlock),
        nameof(AppSettings.ShowNowPlayingToast),
        nameof(AppSettings.UnlockToastPosition),
        nameof(AppSettings.UiScalePercent),
        nameof(AppSettings.AccentColor),
        nameof(AppSettings.BackgroundColor),
        nameof(AppSettings.StartWithWindows),
        nameof(AppSettings.StartupDelayMinutes),
        nameof(AppSettings.CloseToTray),
        nameof(AppSettings.HideUnconfiguredPlatforms),
        nameof(AppSettings.UpdateFolder),
        // Recaps and sessions.
        nameof(AppSettings.RecapAutoOpen),
        nameof(AppSettings.ShowRecapToast),
        nameof(AppSettings.AutoOpenTrackedGame),
        nameof(AppSettings.ScreenshotFolder),
        nameof(AppSettings.SessionResumeMinutes),
        nameof(AppSettings.LastSeenUnlockAt),
        nameof(AppSettings.StatsShowStreaks),
        // Backups, bug reports, what's new.
        nameof(AppSettings.BackupFolder),
        nameof(AppSettings.LastAutoBackupAt),
        nameof(AppSettings.LastManualBackupAt),
        nameof(AppSettings.InstallationId),
        nameof(AppSettings.LastSeenVersion),
        nameof(AppSettings.PreviousSeenVersion),
        // Written by a platform's own sync, never by the drawer; a reconfigure would only
        // re-read what the sync just wrote.
        nameof(AppSettings.XboxGamerscore),
        nameof(AppSettings.XboxArtBackfillCompletedAt),
        nameof(AppSettings.PsnTrophyTotal),
        nameof(AppSettings.PsnBronzeTrophies),
        nameof(AppSettings.PsnSilverTrophies),
        nameof(AppSettings.PsnGoldTrophies),
        nameof(AppSettings.PsnPlatinumTrophies),
        nameof(AppSettings.PsnTrophyLevel),
        nameof(AppSettings.PsnTrophyLevelProgress),
    };

    /// <summary>
    /// A value-for-value picture of the settings at one moment. Taken BEFORE the drawer opens,
    /// because the panel edits the live object in place; compared with a fresh load after.
    /// </summary>
    public static string Snapshot(AppSettings settings) => JsonSerializer.Serialize(settings);

    /// <summary>The names of every top-level field whose value differs between two snapshots.</summary>
    public static IReadOnlyList<string> ChangedFields(string before, string after)
    {
        using var beforeDoc = JsonDocument.Parse(before);
        using var afterDoc = JsonDocument.Parse(after);
        var beforeFields = beforeDoc.RootElement.EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.GetRawText(), StringComparer.Ordinal);
        var afterFields = afterDoc.RootElement.EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.GetRawText(), StringComparer.Ordinal);
        var changed = new List<string>();
        foreach (var name in beforeFields.Keys.Union(afterFields.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            beforeFields.TryGetValue(name, out var was);
            afterFields.TryGetValue(name, out var now);
            if (!string.Equals(was, now, StringComparison.Ordinal)) changed.Add(name);
        }
        return changed;
    }

    /// <summary>
    /// True unless every changed field is app-only. No change at all is app-only too: a Save
    /// that altered nothing has nothing for a platform to pick up.
    /// </summary>
    public static bool NeedsPlatformReconfigure(IReadOnlyList<string> changedFields) =>
        changedFields.Any(field => !AppOnlyFields.Contains(field));
}
