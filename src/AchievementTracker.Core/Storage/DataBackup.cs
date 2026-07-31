using System.Globalization;
using System.IO.Compression;
using Microsoft.Data.Sqlite;

namespace AchievementTracker.Core.Storage;

/// <summary>
/// Owner-data safety net (owner design, 22 July 2026; prompted by the 21 July
/// settings-wipe incident): zips the live data files — settings.json and cache.db
/// plus their .bak siblings — into an owner-chosen folder as a timestamped
/// archive, keeping the newest <see cref="RetainedBackups"/>. The open cache is
/// copied through SQLite's online backup API, never a naive file copy of a live
/// database. Source code is deliberately out of scope: git owns it.
/// </summary>
public static class DataBackup
{
    public const int RetainedBackups = 5;
    public const string FilePrefix = "AchievementTracker-DataBackup-";
    public static readonly TimeSpan AutoBackupInterval = TimeSpan.FromDays(7);

    /// <summary>A weekly backup is due when none has ever run or the last is 7+ days old.</summary>
    public static bool IsAutoBackupDue(DateTimeOffset? lastBackupAt, DateTimeOffset now) =>
        lastBackupAt is null || now - lastBackupAt >= AutoBackupInterval;

    /// <summary>
    /// The Settings label naming the newest backup and how it was made (owner
    /// request, 31 July 2026). Timestamps are formatted as given — callers pass
    /// the local-offset values the backup paths stored — with the invariant
    /// culture so the wording never shifts with machine locale. A tie reads as
    /// manual: the click is the more deliberate act.
    /// </summary>
    public static string DescribeLastBackup(DateTimeOffset? automatic, DateTimeOffset? manual)
    {
        if (automatic is null && manual is null) return "No backup has been created yet.";
        var isManual = manual is { } m && (automatic is not { } a || m >= a);
        var at = isManual ? manual!.Value : automatic!.Value;
        var kind = isManual ? "manual" : "automatic";
        return $"Last backup: {at.ToString("d MMM yyyy HH:mm", CultureInfo.InvariantCulture)} ({kind})";
    }

    /// <summary>Creates the archive and prunes old ones; returns the archive path.</summary>
    public static string CreateBackup(string destinationDir, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDir);
        Directory.CreateDirectory(destinationDir);

        var staging = Path.Combine(Path.GetTempPath(),
            "AchievementTrackerBackup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            CopyIfExists(AppPaths.SettingsPath, Path.Combine(staging, "settings.json"));
            CopyIfExists(AppPaths.SettingsPath + ".bak", Path.Combine(staging, "settings.json.bak"));
            CopyIfExists(AppPaths.CacheDbPath + ".bak", Path.Combine(staging, "cache.db.bak"));
            if (File.Exists(AppPaths.CacheDbPath))
                BackupLiveDatabase(AppPaths.CacheDbPath, Path.Combine(staging, "cache.db"));

            var stamp = now.ToLocalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var zipPath = Path.Combine(destinationDir, $"{FilePrefix}{stamp}.zip");
            if (File.Exists(zipPath)) File.Delete(zipPath); // same-second manual retry
            ZipFile.CreateFromDirectory(staging, zipPath,
                CompressionLevel.Optimal, includeBaseDirectory: false);
            Prune(destinationDir);
            return zipPath;
        }
        finally
        {
            try
            {
                Directory.Delete(staging, recursive: true);
            }
            catch (IOException)
            {
                // Never let staging cleanup mask a successful (or failed) backup.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static void CopyIfExists(string source, string destination)
    {
        if (File.Exists(source)) File.Copy(source, destination);
    }

    private static void BackupLiveDatabase(string sourcePath, string destinationPath)
    {
        // Pooling off so the copies close fully; ReadOnly so the backup can never
        // write to the live database it is protecting.
        using var source = new SqliteConnection($"Data Source={sourcePath};Mode=ReadOnly;Pooling=False");
        using var destination = new SqliteConnection($"Data Source={destinationPath};Pooling=False");
        source.Open();
        destination.Open();
        source.BackupDatabase(destination);
    }

    private static void Prune(string destinationDir)
    {
        // Timestamped names sort chronologically, so ordinal name order is age order.
        var stale = Directory.GetFiles(destinationDir, FilePrefix + "*.zip")
            .OrderByDescending(Path.GetFileName, StringComparer.Ordinal)
            .Skip(RetainedBackups);
        foreach (var file in stale) File.Delete(file);
    }
}
