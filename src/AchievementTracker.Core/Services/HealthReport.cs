using AchievementTracker.Core.Storage;
using AchievementTracker.Core.Xbox;

namespace AchievementTracker.Core.Services;

/// <summary>One Health-page line; headers render bold with an empty value.</summary>
public sealed record HealthLine(string Label, string Value, bool IsHeader = false);

/// <summary>A platform's newest library and per-game sync stamps; null = never.</summary>
public sealed record HealthSyncStamp(
    string Platform, DateTimeOffset? LibrarySynced, DateTimeOffset? StateSynced);

/// <summary>
/// The data-health screen's content (owner request, 31 July 2026, approved
/// queue #4): one page answering "is the app healthy?" from cache, settings,
/// and diagnostics alone — zero service traffic, credentials shown as
/// present/absent only, never values.
/// </summary>
public static class HealthReport
{
    public const int RecentFailureCount = 5;

    /// <param name="presenceLine">
    /// The presence push channel's coverage (0.52.30). Optional so nothing that does not
    /// supply it changes; null omits the row entirely rather than showing a misleading
    /// "not connected" for a caller that simply never asked.
    /// </param>
    public static IReadOnlyList<HealthLine> Build(
        AppSettings settings, CacheDb cache, string? rtaLine, int steamProblemGames,
        ServiceHealthTracker? health = null, bool xboxRtaConnected = false,
        string? presenceLine = null)
    {
        var lines = new List<HealthLine>();
        void Header(string text) => lines.Add(new HealthLine(text, "", true));

        Header("Platform sync");
        var stamps = cache.GetSyncStamps(
            settings.SteamId64, settings.XboxXuid, settings.PsnAccountId);
        foreach (var stamp in stamps)
        {
            var configured = stamp.Platform switch
            {
                "Steam" => settings.SteamId64 is { Length: > 0 },
                "Xbox" => settings.XboxXuid is { Length: > 0 },
                _ => settings.PsnAccountId is { Length: > 0 },
            };
            if (!configured)
            {
                lines.Add(new HealthLine(stamp.Platform, "not connected"));
                continue;
            }

            var stateWord = stamp.Platform == "PlayStation" ? "trophies" : "achievements";
            var paused = stamp.Platform switch
            {
                "Xbox" when settings.XboxAutoSyncPaused => " · auto-sync paused",
                "PlayStation" when settings.PsnAutoSyncPaused => " · auto-sync paused",
                _ => "",
            };
            lines.Add(new HealthLine(stamp.Platform,
                $"library {TimeText.Ago(stamp.LibrarySynced)} · {stateWord} {TimeText.Ago(stamp.StateSynced)}{paused}"));
        }

        // The outage dots' state (FeatureRequests #3), one line per service. Labels
        // deliberately differ from the Platform sync section's ("Steam" etc.) —
        // duplicate labels would be ambiguous on the page and in the checks.
        Header("Service status");
        var tracker = health ?? ServiceHealth.Current;
        foreach (var (platform, label) in new[]
                 {
                     (ServiceHealthTracker.Steam, "Steam API"),
                     (ServiceHealthTracker.Xbox, "OpenXBL"),
                     (ServiceHealthTracker.PlayStation, "PlayStation Network"),
                 })
        {
            lines.Add(new HealthLine(label, ServiceOutageStatus.Line(
                platform, tracker.OutageFor(platform), tracker.TrippedCount,
                xboxRtaConnected) ?? "OK"));
        }

        // Directly under Service status, and ordered Steam / OpenXBL / Xbox Live sign-in /
        // PlayStation so a platform's entries sit together (owner request, 15 August 2026:
        // "keep each platform together, rather than spread out"). The two Xbox credentials are
        // adjacent for the same reason, even though the sign-in is the optional one.
        Header("Credentials");
        lines.Add(new HealthLine("Steam API key",
            settings.ApiKeyProtected is null ? "absent" : "present"));
        lines.Add(new HealthLine("OpenXBL key",
            settings.XboxApiKeyProtected is null ? "absent" : "present"));
        lines.Add(new HealthLine("Xbox Live sign-in",
            settings.XboxLiveRefreshTokenProtected is null ? "absent" : "present"));
        lines.Add(new HealthLine("PlayStation token",
            settings.PsnNpssoProtected is null ? "absent" : "present"));

        Header("Xbox service");
        lines.Add(new HealthLine("OpenXBL balance", XboxRateLimit.Latest is { } rate
            ? $"{rate.Remaining:N0} calls left this hour"
            : "shown after the app's first Xbox request"));
        lines.Add(new HealthLine("Real-time unlocks", rtaLine ?? "not connected"));
        if (presenceLine is { Length: > 0 })
            lines.Add(new HealthLine("Real-time presence", presenceLine));

        Header("Backups");
        lines.Add(new HealthLine("Last backup", DataBackup.DescribeLastBackup(
            settings.LastAutoBackupAt, settings.LastManualBackupAt)));
        lines.Add(new HealthLine("Weekly auto-backup", settings.BackupFolder is { Length: > 0 } folder
            ? $"armed → {folder}"
            : "off: no backup folder chosen"));

        Header("Cache");
        lines.Add(new HealthLine("Schema", $"v{cache.GetSchemaVersion()}"));
        lines.Add(new HealthLine("File size", File.Exists(AppPaths.CacheDbPath)
            ? $"{new FileInfo(AppPaths.CacheDbPath).Length / 1024.0 / 1024.0:0.0} MB"
            : "no cache file"));

        Header("Data quality");
        lines.Add(new HealthLine("Xbox degraded titles", settings.XboxXuid is { Length: > 0 } xuid
            ? cache.CountXboxDegradedTitles(xuid) is var degraded && degraded == 0
                ? "none"
                : $"{degraded} title(s) whose last read was incomplete"
            : "Xbox not connected"));
        lines.Add(new HealthLine("Steam problem games", steamProblemGames == 0
            ? "none"
            : $"{steamProblemGames} (Settings > Steam lists them)"));

        Header("Recent failures");
        var failures = DiagnosticLog.Current.ReadRecentFailures(RecentFailureCount);
        if (failures.Count == 0)
        {
            lines.Add(new HealthLine("None logged", ""));
        }
        else
        {
            foreach (var failure in failures)
            {
                lines.Add(new HealthLine(
                    failure.TimestampUtc.ToLocalTime().ToString(
                        "d MMM HH:mm", System.Globalization.CultureInfo.InvariantCulture),
                    $"{failure.Severity} · {failure.Platform} · {failure.Operation} (ref {failure.CorrelationId})"));
            }
        }

        return lines;
    }
}
