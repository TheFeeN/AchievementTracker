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

    /// <summary>The well-known staged-restore location the next launch applies.</summary>
    public static string StagedRestorePath => Path.Combine(AppPaths.DataDir, "restore-staged.zip");

    /// <summary>
    /// Validates a backup zip and stages it for the next launch (owner design,
    /// 31 July 2026: a restore is settings + cache as ONE unit, applied only at
    /// startup — never a live swap under a running app). Throws with an
    /// owner-readable message when the zip is not a recognisable backup.
    /// </summary>
    public static void StageRestore(string zipPath)
    {
        using (var archive = ZipFile.OpenRead(zipPath))
        {
            var names = archive.Entries.Select(e => e.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!names.Contains("settings.json") && !names.Contains("cache.db"))
            {
                throw new InvalidDataException(
                    "This zip does not look like an Achievement Tracker backup " +
                    "(it contains neither settings.json nor cache.db).");
            }
        }

        AppPaths.EnsureDataDir();
        File.Copy(zipPath, StagedRestorePath, overwrite: true);
    }

    /// <summary>
    /// Applies a staged restore, if one exists. Called at startup BEFORE the
    /// settings load and before the cache opens, so nothing has the files open.
    /// The current files are kept beside the live ones as *.pre-restore safety
    /// copies, and the cache's WAL/SHM sidecars are deleted with it — a stale
    /// WAL against a replaced database is a corruption hazard. Fail-soft: any
    /// failure abandons the staged zip and keeps the current files.
    /// Returns an owner-readable notice, or null when nothing was staged.
    /// </summary>
    public static string? ApplyStagedRestoreIfPresent()
    {
        var staged = StagedRestorePath;
        if (!File.Exists(staged)) return null;
        try
        {
            var restored = new List<string>();
            using (var archive = ZipFile.OpenRead(staged))
            {
                foreach (var (entryName, livePath) in new[]
                {
                    ("settings.json", AppPaths.SettingsPath),
                    ("settings.json.bak", AppPaths.SettingsPath + ".bak"),
                    ("cache.db", AppPaths.CacheDbPath),
                    ("cache.db.bak", AppPaths.CacheDbPath + ".bak"),
                })
                {
                    var entry = archive.Entries.FirstOrDefault(e =>
                        e.Name.Equals(entryName, StringComparison.OrdinalIgnoreCase));
                    if (entry is null) continue;
                    if (File.Exists(livePath))
                        File.Copy(livePath, livePath + ".pre-restore", overwrite: true);
                    entry.ExtractToFile(livePath, overwrite: true);
                    restored.Add(entryName);
                }
            }

            // The replaced database must never see the old database's WAL.
            foreach (var sidecar in new[] { "-wal", "-shm" })
            {
                var path = AppPaths.CacheDbPath + sidecar;
                if (File.Exists(path)) File.Delete(path);
            }

            File.Delete(staged);
            return restored.Count > 0
                ? $"Backup restored ({string.Join(", ", restored)}). The replaced files were kept as *.pre-restore copies."
                : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(staged);
            }
            catch (IOException)
            {
            }

            return $"The staged backup restore could not be applied ({ex.Message}). Your current data was kept.";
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
