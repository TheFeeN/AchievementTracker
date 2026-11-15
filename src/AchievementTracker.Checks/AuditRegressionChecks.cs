using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using AchievementTracker.App;
using AchievementTracker.App.ViewModels;
using AchievementTracker.App.Views;
using AchievementTracker.Core.Models;
using AchievementTracker.Core.Providers;
using AchievementTracker.Core.Psn;
using AchievementTracker.Core.Services;
using AchievementTracker.Core.Steam;
using AchievementTracker.Core.Storage;
using AchievementTracker.Core.Xbox;
using AchievementTracker.Core.XboxLive;
using Microsoft.Data.Sqlite;

namespace AchievementTracker.Checks;

internal static partial class Program
{
    private static (string Name, Func<Task> Run)[] AuditRegressionChecks => [];

    private static async Task CheckPsnFailedCheckpointRetryAsync()
    {
        await WithCacheAsync(async cache =>
        {
            var oldUpdated = DateTimeOffset.UtcNow.AddHours(-1);
            var newUpdated = oldUpdated.AddMinutes(10);
            var oldGame = PsnGameAt(oldUpdated, earnedBronze: 1);
            cache.UpsertPsnGames("acct", [oldGame]);
            cache.CommitPsnActivityCheckpoint("acct", "NPWR1_00", oldUpdated);
            cache.SavePsnSnapshot("acct", PsnSnapshotWith(secondEarned: false));

            var source = new FailOncePsnSource(newUpdated);
            var options = new PsnWatcherOptions(
                TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(50));
            await using var watcher = new PsnWatcher(source, cache, "acct", () => 0, options);
            var notifications = 0;
            watcher.TrophyEarned += (_, _, _) => Interlocked.Increment(ref notifications);
            watcher.Start();

            await WaitUntilAsync(() => Volatile.Read(ref source.SnapshotCalls) >= 1);
            try
            {
                await WaitUntilAsync(() => Volatile.Read(ref source.SnapshotCalls) >= 2);
            }
            catch (OperationCanceledException)
            {
                throw new InvalidOperationException(
                    "the unchanged title timestamp was not retried after its first detail fetch failed.");
            }

            await WaitUntilAsync(() => Volatile.Read(ref notifications) == 1);
            Equal(2, Volatile.Read(ref source.SnapshotCalls));
        });
    }

    private static async Task CheckPsnPendingCheckpointRestartAsync()
    {
        await WithCacheAsync(async cache =>
        {
            var oldUpdated = DateTimeOffset.UtcNow.AddHours(-1);
            var newUpdated = oldUpdated.AddMinutes(10);
            cache.UpsertPsnGames("acct", [PsnGameAt(oldUpdated, earnedBronze: 1)]);
            cache.CommitPsnActivityCheckpoint("acct", "NPWR1_00", oldUpdated);
            cache.SavePsnSnapshot("acct", PsnSnapshotWith(secondEarned: false));

            var slowRetry = new PsnWatcherOptions(
                TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(5), TimeSpan.FromSeconds(10));
            var failing = new FailOncePsnSource(newUpdated, failuresBeforeSuccess: int.MaxValue);
            await using (var first = new PsnWatcher(failing, cache, "acct", () => 0, slowRetry))
            {
                first.Start();
                await WaitUntilAsync(() => Volatile.Read(ref failing.SnapshotCalls) >= 1);
            }

            Equal(oldUpdated.ToUnixTimeSeconds(),
                cache.GetPsnActivityCheckpoints("acct")["NPWR1_00"].ToUnixTimeSeconds());

            var succeeding = new FailOncePsnSource(newUpdated, failuresBeforeSuccess: 0);
            var fastRetry = new PsnWatcherOptions(
                TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(50));
            await using var second = new PsnWatcher(succeeding, cache, "acct", () => 0, fastRetry);
            var notifications = 0;
            second.TrophyEarned += (_, _, _) => Interlocked.Increment(ref notifications);
            second.Start();
            await WaitUntilAsync(() => Volatile.Read(ref notifications) == 1);
            // The watcher raises TrophyEarned INSIDE the title refresh and commits the checkpoint
            // after it returns, so reading at the event raced the commit (the recorded 600 s
            // "flake", 27 September 2026: always exactly old vs new). Wait for the commit itself.
            await WaitUntilAsync(() => cache.GetPsnActivityCheckpoints("acct")["NPWR1_00"].ToUnixTimeSeconds()
                == newUpdated.ToUnixTimeSeconds());
            Equal(newUpdated.ToUnixTimeSeconds(),
                cache.GetPsnActivityCheckpoints("acct")["NPWR1_00"].ToUnixTimeSeconds());
        });
    }

    private static async Task CheckPsnCancelledCheckpointRestartAsync()
    {
        await WithCacheAsync(async cache =>
        {
            var oldUpdated = DateTimeOffset.UtcNow.AddHours(-1);
            var newUpdated = oldUpdated.AddMinutes(10);
            cache.UpsertPsnGames("acct", [PsnGameAt(oldUpdated, earnedBronze: 1)]);
            cache.CommitPsnActivityCheckpoint("acct", "NPWR1_00", oldUpdated);
            cache.SavePsnSnapshot("acct", PsnSnapshotWith(secondEarned: false));

            var options = new PsnWatcherOptions(
                TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(50));
            var blocking = new BlockingPsnSource(newUpdated);
            await using (var first = new PsnWatcher(blocking, cache, "acct", () => 0, options))
            {
                first.Start();
                await WaitUntilAsync(() => Volatile.Read(ref blocking.SnapshotCalls) >= 1);
            }

            Equal(oldUpdated.ToUnixTimeSeconds(),
                cache.GetPsnActivityCheckpoints("acct")["NPWR1_00"].ToUnixTimeSeconds());

            var succeeding = new FailOncePsnSource(newUpdated, failuresBeforeSuccess: 0);
            await using var second = new PsnWatcher(succeeding, cache, "acct", () => 0, options);
            var notifications = 0;
            second.TrophyEarned += (_, _, _) => Interlocked.Increment(ref notifications);
            second.Start();
            await WaitUntilAsync(() => Volatile.Read(ref notifications) == 1);
            // The watcher raises TrophyEarned INSIDE the title refresh and commits the checkpoint
            // after it returns, so reading at the event raced the commit (the recorded 600 s
            // "flake", 27 September 2026: always exactly old vs new). Wait for the commit itself.
            await WaitUntilAsync(() => cache.GetPsnActivityCheckpoints("acct")["NPWR1_00"].ToUnixTimeSeconds()
                == newUpdated.ToUnixTimeSeconds());
            Equal(newUpdated.ToUnixTimeSeconds(),
                cache.GetPsnActivityCheckpoints("acct")["NPWR1_00"].ToUnixTimeSeconds());
        });
    }

    private static Task CheckSteamSaveOnlyStagingAsync()
    {
        const string oldId = "76561198000000001";
        const string newId = "76561198000000002";
        var failures = new List<string>();

        var unchanged = SteamConnectionStaging.ForSaveOnly(
            "same-key", oldId, "same-key", oldId, oldId, "Old Player");
        if (unchanged.ActiveSteamId64 != oldId || unchanged.PersonaName != "Old Player")
            failures.Add("unchanged validated credentials were discarded");

        var changedId = SteamConnectionStaging.ForSaveOnly(
            "same-key", newId, "same-key", oldId, oldId, "Old Player");
        if (changedId.ActiveSteamId64 is not null) failures.Add("changed ID was activated");

        var changedKey = SteamConnectionStaging.ForSaveOnly(
            "new-key", oldId, "old-key", oldId, oldId, "Old Player");
        if (changedKey.ActiveSteamId64 is not null) failures.Add("changed key retained/activated an ID");

        var changedBoth = SteamConnectionStaging.ForSaveOnly(
            "new-key", newId, "old-key", oldId, oldId, "Old Player");
        if (changedBoth.ActiveSteamId64 is not null) failures.Add("changed key and ID were activated");

        var changedVanity = SteamConnectionStaging.ForSaveOnly(
            "same-key", "new-vanity", "same-key", oldId, oldId, "Old Player");
        if (changedVanity.ActiveSteamId64 is not null) failures.Add("changed vanity input retained an ID");

        var validated = SteamConnectionStaging.ForValidated("new-vanity", newId, "New Player");
        if (validated.AccountInput != "new-vanity" || validated.ActiveSteamId64 != newId ||
            validated.PersonaName != "New Player")
            failures.Add("successful validation was not promoted atomically");

        if (failures.Count > 0)
            throw new InvalidOperationException(string.Join("; ", failures) + ".");
        return Task.CompletedTask;
    }

    [SuppressMessage("Performance", "CA1849", Justification =
        "This deterministic check intentionally exercises the repository's synchronous SQLite policy.")]
    [SuppressMessage("Security", "CA2100", Justification =
        "The future user_version value is derived only from the compile-time schema constant.")]
    private static Task CheckCacheSchemaPolicyAsync()
    {
        var dir = Path.Combine(
            Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "cache.db");
        Directory.CreateDirectory(dir);
        try
        {
            var fresh = new CacheDb(path);
            Equal(null, fresh.RecoveryWarning);
            Equal(5_000, CacheDb.BusyTimeoutMilliseconds);
            True(File.Exists(path + ".bak"));

            fresh.UpsertOwnedGames("steam", [new OwnedGame(42, "Schema sentinel", 1, null)]);
            SqliteConnection.ClearAllPools();
            using (var connection = OpenUnpooledCache(path))
            {
                using var inspect = connection.CreateCommand();
                inspect.CommandText = """
                    SELECT
                        (SELECT user_version FROM pragma_user_version),
                        (SELECT journal_mode FROM pragma_journal_mode),
                        (SELECT quick_check FROM pragma_quick_check);
                    """;
                using var reader = inspect.ExecuteReader();
                True(reader.Read());
                Equal(CacheDb.CurrentSchemaVersion, reader.GetInt32(0));
                True(string.Equals("wal", reader.GetString(1), StringComparison.OrdinalIgnoreCase));
                True(string.Equals("ok", reader.GetString(2), StringComparison.OrdinalIgnoreCase));

                using var rewind = connection.CreateCommand();
                rewind.CommandText = """
                    CREATE TABLE legacy_extra(value INTEGER NOT NULL);
                    INSERT INTO legacy_extra(value) VALUES (7);
                    PRAGMA user_version = 0;
                    """;
                rewind.ExecuteNonQuery();
            }

            // Existing unversioned caches already contain later columns. They
            // are adopted without destructive rebuilds or repeated backfills.
            var adopted = new CacheDb(path);
            Equal("Schema sentinel", adopted.GetOwnedGames("steam").Single().Name);
            using (var connection = OpenUnpooledCache(path))
            {
                using var adoptedState = connection.CreateCommand();
                adoptedState.CommandText = """
                    SELECT
                        (SELECT user_version FROM pragma_user_version),
                        (SELECT value FROM legacy_extra);
                    """;
                using var reader = adoptedState.ExecuteReader();
                True(reader.Read());
                Equal(CacheDb.CurrentSchemaVersion, reader.GetInt32(0));
                Equal(7, reader.GetInt32(1));

                using var future = connection.CreateCommand();
                future.CommandText = $"PRAGMA user_version = {CacheDb.CurrentSchemaVersion + 1};";
                future.ExecuteNonQuery();
            }

            CacheDatabaseException? futureFailure = null;
            try
            {
                _ = new CacheDb(path);
            }
            catch (CacheDatabaseException ex)
            {
                futureFailure = ex;
            }

            var observedFutureFailure = futureFailure ?? throw new InvalidOperationException(
                "A future cache schema was accepted by an older build.");
            True(observedFutureFailure.Message.Contains(
                "supports only version", StringComparison.Ordinal));
            using (var connection = OpenUnpooledCache(path))
            using (var version = connection.CreateCommand())
            {
                version.CommandText = "PRAGMA user_version;";
                Equal(CacheDb.CurrentSchemaVersion + 1,
                    Convert.ToInt32(version.ExecuteScalar(), CultureInfo.InvariantCulture));
            }

            // P2-L01: a rejected newer-schema cache must be left literally
            // unchanged — including its journal mode. The database above is
            // already WAL, so prove it on a fresh delete-journal file too.
            var untouchedPath = Path.Combine(dir, "future-untouched.db");
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                   {
                       DataSource = untouchedPath,
                       Mode = SqliteOpenMode.ReadWriteCreate,
                       Pooling = false,
                   }.ToString()))
            {
                connection.Open();
                using var seed = connection.CreateCommand();
                seed.CommandText = $"PRAGMA user_version = {CacheDb.CurrentSchemaVersion + 1};";
                seed.ExecuteNonQuery();
            }
            try
            {
                _ = new CacheDb(untouchedPath);
                throw new InvalidOperationException(
                    "A future cache schema was accepted by an older build.");
            }
            catch (CacheDatabaseException)
            {
            }
            SqliteConnection.ClearAllPools();
            using (var connection = OpenUnpooledCache(untouchedPath))
            using (var journal = connection.CreateCommand())
            {
                journal.CommandText = "PRAGMA journal_mode;";
                True(string.Equals("delete",
                    Convert.ToString(journal.ExecuteScalar(), CultureInfo.InvariantCulture),
                    StringComparison.OrdinalIgnoreCase));
            }

            // P2-L02: a failed refresh of the last-known-good backup must not
            // block startup on a verified-healthy main database. A directory
            // occupying the backup name makes the refresh fail deterministically;
            // the cache must still construct, warn, and work.
            var blockedDir = Path.Combine(dir, "blocked-backup");
            var blockedPath = Path.Combine(blockedDir, "cache.db");
            Directory.CreateDirectory(blockedPath + ".bak");
            var blocked = new CacheDb(blockedPath);
            True(blocked.RecoveryWarning is not null && blocked.RecoveryWarning.Contains(
                "could not be refreshed", StringComparison.Ordinal));
            blocked.UpsertOwnedGames("steam", [new OwnedGame(7, "Backup-blocked sentinel", 1, null)]);
            Equal("Backup-blocked sentinel", blocked.GetOwnedGames("steam").Single().Name);
        }
        finally
        {
            DeleteCheckDirectory(dir);
        }

        return Task.CompletedTask;
    }

    [SuppressMessage("Performance", "CA1849", Justification =
        "This deterministic check intentionally exercises the repository's synchronous SQLite policy.")]
    private static Task CheckCacheMigrationRollbackAsync()
    {
        var dir = Path.Combine(
            Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "cache.db");
        Directory.CreateDirectory(dir);
        try
        {
            _ = new CacheDb(path);
            SqliteConnection.ClearAllPools();
            using (var connection = OpenUnpooledCache(path))
            using (var prepare = connection.CreateCommand())
            {
                prepare.CommandText = """
                    ALTER TABLE psn_games DROP COLUMN checkpoint_updated;
                    PRAGMA user_version = 1;
                    INSERT INTO psn_games(account_id, np_comm_id, name, last_updated)
                    VALUES ('acct', 'NPWR1_00', 'Migration sentinel', 1234);
                    CREATE TRIGGER block_checkpoint_backfill BEFORE UPDATE ON psn_games
                    BEGIN
                        SELECT RAISE(ABORT, 'forced migration failure');
                    END;
                    """;
                prepare.ExecuteNonQuery();
            }

            CacheDatabaseException? migrationFailure = null;
            try
            {
                _ = new CacheDb(path);
            }
            catch (CacheDatabaseException ex)
            {
                migrationFailure = ex;
            }

            var observedMigrationFailure = migrationFailure ?? throw new InvalidOperationException(
                "The forced cache migration failure was not surfaced.");
            True(observedMigrationFailure.Message.Contains("migration 2", StringComparison.Ordinal));
            True(observedMigrationFailure.Message.Contains("rolled back", StringComparison.Ordinal));

            using (var connection = OpenUnpooledCache(path))
            {
                using var inspect = connection.CreateCommand();
                inspect.CommandText = """
                    SELECT
                        (SELECT user_version FROM pragma_user_version),
                        (SELECT COUNT(*) FROM pragma_table_info('psn_games')
                         WHERE name = 'checkpoint_updated');
                    """;
                using var reader = inspect.ExecuteReader();
                True(reader.Read());
                Equal(1, reader.GetInt32(0));
                Equal(0, reader.GetInt32(1));

                using var unblock = connection.CreateCommand();
                unblock.CommandText = "DROP TRIGGER block_checkpoint_backfill;";
                unblock.ExecuteNonQuery();
            }

            _ = new CacheDb(path);
            using (var connection = OpenUnpooledCache(path))
            using (var inspect = connection.CreateCommand())
            {
                inspect.CommandText = """
                    SELECT user_version,
                           (SELECT checkpoint_updated FROM psn_games
                            WHERE account_id = 'acct' AND np_comm_id = 'NPWR1_00')
                    FROM pragma_user_version;
                    """;
                using var reader = inspect.ExecuteReader();
                True(reader.Read());
                Equal(CacheDb.CurrentSchemaVersion, reader.GetInt32(0));
                Equal(1234L, reader.GetInt64(1));
            }
        }
        finally
        {
            DeleteCheckDirectory(dir);
        }

        return Task.CompletedTask;
    }

    [SuppressMessage("Performance", "CA1849", Justification =
        "The check deliberately holds a synchronous write transaction while another repository writer waits.")]
    private static async Task CheckCacheBusyTimeoutAsync()
    {
        var dir = Path.Combine(
            Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "cache.db");
        Directory.CreateDirectory(dir);
        try
        {
            var cache = new CacheDb(path);
            using var blocker = OpenUnpooledCache(path);
            using var transaction = blocker.BeginTransaction();
            using (var lockWriter = blocker.CreateCommand())
            {
                lockWriter.Transaction = transaction;
                lockWriter.CommandText = """
                    INSERT OR REPLACE INTO cache_metadata(key, value)
                    VALUES ('busy-policy-sentinel', 'held');
                    """;
                lockWriter.ExecuteNonQuery();
            }

            var delayedWrite = Task.Run(() =>
                cache.UpsertOwnedGames("steam", [new OwnedGame(77, "Waited writer", 1, null)]));
            Thread.Sleep(150);
            True(!delayedWrite.IsCompleted);
            transaction.Commit();

            await delayedWrite.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            Equal("Waited writer", cache.GetOwnedGames("steam").Single().Name);
        }
        finally
        {
            DeleteCheckDirectory(dir);
        }
    }

    [SuppressMessage("Performance", "CA1849", Justification =
        "This deterministic check intentionally exercises synchronous startup and file recovery paths.")]
    private static Task CheckCacheRecoveryAsync()
    {
        var dir = Path.Combine(
            Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "cache.db");
        Directory.CreateDirectory(dir);
        try
        {
            var cache = new CacheDb(path);
            cache.UpsertOwnedGames("steam", [new OwnedGame(88, "Backup sentinel", 1, null)]);
            _ = new CacheDb(path); // Refresh the verified backup with the sentinel row.
            SqliteConnection.ClearAllPools();
            File.WriteAllBytes(path, "not a sqlite database"u8.ToArray());

            var restored = new CacheDb(path);
            True(restored.RecoveryWarning?.Contains(
                "last known-good backup was restored", StringComparison.Ordinal) == true);
            Equal("Backup sentinel", restored.GetOwnedGames("steam").Single().Name);
            True(Directory.GetFiles(dir, "cache.db.corrupt-*").Length >= 1);
            Equal(null, new CacheDb(path).RecoveryWarning); // Warning is one recovery event only.

            var resetDir = Path.Combine(dir, "without-backup");
            var resetPath = Path.Combine(resetDir, "cache.db");
            Directory.CreateDirectory(resetDir);
            File.WriteAllBytes(resetPath, "also not sqlite"u8.ToArray());
            var reset = new CacheDb(resetPath);
            True(reset.RecoveryWarning?.Contains(
                "no usable backup existed", StringComparison.Ordinal) == true);
            True(File.Exists(resetPath + ".bak"));
            True(Directory.GetFiles(resetDir, "cache.db.corrupt-*").Length == 1);
            Equal(0, reset.GetOwnedGames("steam").Count);

            var appRoot = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
            var mainViewModel = File.ReadAllText(
                Path.Combine(appRoot, "ViewModels", "MainViewModel.cs"));
            var mainWindow = File.ReadAllText(Path.Combine(appRoot, "MainWindow.xaml.cs"));
            True(mainViewModel.Contains(
                "CacheLoadWarning = _cache.RecoveryWarning", StringComparison.Ordinal));
            True(mainWindow.Contains(
                "Achievement Tracker - cache recovered", StringComparison.Ordinal));
        }
        finally
        {
            DeleteCheckDirectory(dir);
        }

        return Task.CompletedTask;
    }

    [SuppressMessage("Performance", "CA1849", Justification =
        "This deterministic check intentionally exercises synchronous startup and file recovery paths.")]
    private static Task CheckCacheRecoveryInterferenceAsync()
    {
        var dir = Path.Combine(
            Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "cache.db");
        Directory.CreateDirectory(dir);
        try
        {
            var cache = new CacheDb(path);
            cache.UpsertOwnedGames("steam", [new OwnedGame(11, "Interference sentinel", 1, null)]);
            _ = new CacheDb(path); // Refresh the verified backup with the sentinel row.
            SqliteConnection.ClearAllPools();
            File.WriteAllBytes(path, "not a sqlite database"u8.ToArray());

            // Simulate external software (live-observed: antivirus "automatic
            // restore") re-creating the main file between evidence preservation
            // and the backup restore.
            CacheDatabaseInitializer.AfterEvidenceMoveForTesting = dbPath =>
                File.WriteAllBytes(dbPath, "externally restored"u8.ToArray());
            try
            {
                CacheDatabaseException? failure = null;
                try
                {
                    _ = new CacheDb(path);
                }
                catch (CacheDatabaseException ex)
                {
                    failure = ex;
                }

                True(failure is not null);
                True(failure!.Message.Contains("re-created", StringComparison.Ordinal));
                True(failure.Message.Contains("Security software", StringComparison.Ordinal));
                True(failure.Message.Contains("automatic restore", StringComparison.Ordinal));
                True(failure.Message.Contains("cache was not reset", StringComparison.Ordinal));
            }
            finally
            {
                CacheDatabaseInitializer.AfterEvidenceMoveForTesting = null;
            }

            True(Directory.GetFiles(dir, "cache.db.corrupt-*").Length >= 1);
            True(File.Exists(path + ".bak")); // The verified backup was not consumed or damaged.

            // With the interference gone, the same startup recovers normally
            // from the retained backup.
            var recovered = new CacheDb(path);
            True(recovered.RecoveryWarning?.Contains(
                "last known-good backup was restored", StringComparison.Ordinal) == true);
            Equal("Interference sentinel", recovered.GetOwnedGames("steam").Single().Name);
        }
        finally
        {
            DeleteCheckDirectory(dir);
        }

        return Task.CompletedTask;
    }

    private static Task CheckSteamIconModernizationAsync()
    {
        // 0.52.43. Steam hands out a retired app-icon path that is NOT populated for a
        // brand-new title, so the location the schema itself supplies 404s indefinitely.
        // Live evidence (10 August 2026, the owner's whole library): community_assets
        // answered 200 on 81/81 games, the legacy path on 80/81 — the failure being the
        // appid and hash pinned below, still 404 twenty-one hours in. Where both answered,
        // Content-Length matched on 80/80: one asset, two paths.
        const string Hash = "f3ac3ff4d3eb7dfe6275a054dd75541598ada0fb.jpg";
        const string Modern =
            "https://shared.fastly.steamstatic.com/community_assets/images/apps/3812600/" + Hash;

        // The achievement-schema host, through the REAL boundary every image crosses.
        Equal(Modern, IconUrlPolicy.TryCreateDisplayUri(
            "https://steamcdn-a.akamaihd.net/steamcommunity/public/images/apps/3812600/" + Hash)!.AbsoluteUri);

        // The game-tile host — OwnedGame.IconUrl builds this form from img_icon_url, so
        // library tiles for a new title fail the same way and are fixed by the same remap.
        Equal("https://shared.fastly.steamstatic.com/community_assets/images/apps/440/abc.jpg",
            IconUrlPolicy.TryCreateDisplayUri(
                "https://media.steampowered.com/steamcommunity/public/images/apps/440/abc.jpg")!.AbsoluteUri);
        Equal("https://shared.fastly.steamstatic.com/community_assets/images/apps/7/d.jpg",
            IconUrlPolicy.TryCreateDisplayUri(
                "https://media.steamcommunity.com/steamcommunity/public/images/apps/7/d.jpg")!.AbsoluteUri);

        // The http upgrade composes with the remap rather than being lost to it.
        Equal("https://shared.fastly.steamstatic.com/community_assets/images/apps/8/e.jpg",
            IconUrlPolicy.TryCreateDisplayUri(
                "http://media.steampowered.com/steamcommunity/public/images/apps/8/e.jpg")!.AbsoluteUri);

        // ...and the remap upgrades the scheme ITSELF, not merely by arriving after the
        // policy's own upgrade. Driven directly, because through the policy this leg would
        // pass on a remap that preserved plaintext http.
        Equal("https://shared.fastly.steamstatic.com/community_assets/images/apps/9/f.jpg",
            SteamIconUrl.Modernize(
                new Uri("http://media.steampowered.com/steamcommunity/public/images/apps/9/f.jpg")).AbsoluteUri);

        // Idempotent: an already-modern location is returned untouched, never double-prefixed.
        Equal(Modern, IconUrlPolicy.TryCreateDisplayUri(Modern)!.AbsoluteUri);

        // The remap stays WITHIN the allow-list — the target host is allow-listed on its own,
        // so this can never widen what may be fetched.
        True(IconUrlPolicy.TryCreateDisplayUri(Modern) is not null);

        // A legacy location and its modern twin must validate to the SAME URI, because the
        // icon disk cache keys on exactly this value: one cache entry per asset, not two.
        Equal(IconUrlPolicy.TryCreateDisplayUri(Modern)!.AbsoluteUri,
            IconUrlPolicy.TryCreateDisplayUri(
                "https://steamcdn-a.akamaihd.net/steamcommunity/public/images/apps/3812600/" + Hash)!.AbsoluteUri);

        // NEGATIVE, and the reason the match is narrow: avatars live under the same legacy
        // prefix but have NO community_assets equivalent, so rewriting them would blank every
        // avatar to fix achievement icons. Anything that is not .../images/apps/ stays put.
        foreach (var untouched in new[]
        {
            "https://media.steampowered.com/steamcommunity/public/images/avatars/ab/abcdef.jpg",
            "https://media.steampowered.com/steamcommunity/public/images/items/440/x.png",
            "https://media.steampowered.com/icon.png",
        })
        {
            Equal(untouched, IconUrlPolicy.TryCreateDisplayUri(untouched)!.AbsoluteUri);
        }

        // The other platforms are not Steam's business: unchanged, path and query intact.
        foreach (var foreign in new[]
        {
            "https://images-eds-ssl.xboxlive.com/image?url=y",
            "https://image.api.playstation.com/vulcan/ap/rnd/202010/a.png",
            "https://cdn.cloudflare.steamstatic.com/steam/apps/400/header.jpg",
        })
        {
            Equal(foreign, IconUrlPolicy.TryCreateDisplayUri(foreign)!.AbsoluteUri);
        }

        return Task.CompletedTask;
    }

    private static Task CheckIconUrlPolicyAsync()
    {
        // Every live-observed host family passes (18 July 2026 cache inventory).
        foreach (var allowed in new[]
        {
            "https://steamcdn-a.akamaihd.net/steamcommunity/public/images/apps/1/a.jpg",
            "https://media.steampowered.com/steamcommunity/public/images/apps/2/b.jpg",
            "https://shared.fastly.steamstatic.com/community/images/apps/3/c.jpg",
            "https://images-eds-ssl.xboxlive.com/image?url=x",
            "https://image.api.playstation.com/vulcan/ap/rnd/202010/a.png",
            "https://psnobj.prod.dl.playstation.net/psnobj/NPWR00001_00/icon.png",
        })
        {
            var uri = IconUrlPolicy.TryCreateDisplayUri(allowed);
            True(uri is not null && uri.Scheme == Uri.UriSchemeHttps);
        }

        // Allowed hosts arriving as http are upgraded to https (800+ cached
        // Xbox rows), keeping path and query intact.
        var upgraded = IconUrlPolicy.TryCreateDisplayUri(
            "http://store-images.s-microsoft.com/image/apps.1234.abc?w=100");
        Equal("https://store-images.s-microsoft.com/image/apps.1234.abc?w=100",
            upgraded!.AbsoluteUri);

        // Two legacy Xbox hosts serve a certificate for a different name, so upgrading
        // them in place produces a request that always fails and renders blank — this
        // blanked 145 of the owner's Xbox 360 tiles. They must be remapped to the TLS
        // sibling Microsoft publishes, preserving path and query.
        Equal("https://images-eds-ssl.xboxlive.com/image?url=y",
            IconUrlPolicy.TryCreateDisplayUri("http://images-eds.xboxlive.com/image?url=y")!.AbsoluteUri);
        Equal("https://image-ssl.xboxlive.com/global/t.47a0dd3/ach/0/2c",
            IconUrlPolicy.TryCreateDisplayUri("http://image.xboxlive.com/global/t.47a0dd3/ach/0/2c")!.AbsoluteUri);
        // ...including when the caller already asked for https on the broken host.
        Equal("https://image-ssl.xboxlive.com/global/t.1/ach/0/2",
            IconUrlPolicy.TryCreateDisplayUri("https://image.xboxlive.com/global/t.1/ach/0/2")!.AbsoluteUri);

        // The TLS siblings themselves pass through untouched.
        Equal("https://images-eds-ssl.xboxlive.com/image?url=z",
            IconUrlPolicy.TryCreateDisplayUri("https://images-eds-ssl.xboxlive.com/image?url=z")!.AbsoluteUri);

        // No allowed location may now be requested over plaintext http.
        foreach (var any in new[]
        {
            "http://store-images.s-microsoft.com/a.png",
            "http://images-eds.xboxlive.com/b.png",
            "http://image.xboxlive.com/c.png",
            "http://media.steampowered.com/d.png",
        })
        {
            Equal(Uri.UriSchemeHttps, IconUrlPolicy.TryCreateDisplayUri(any)!.Scheme);
        }

        // Everything else is rejected: other schemes, unknown or look-alike
        // hosts, relative and malformed values.
        foreach (var rejected in new[]
        {
            "file:///C:/Windows/System32/config/sam.png",
            @"\\attacker\share\icon.png",
            "data:image/png;base64,AAAA",
            "pack://application:,,,/Assets/app.ico",
            "javascript:alert(1)",
            "https://evil.example.com/icon.png",
            "https://xboxlive.com.evil.example/icon.png",
            "https://notsteamstatic.com/icon.png",
            "https://akamaihd.net/icon.png",
            "https://user@media.steampowered.com/icon.png",
            "steamcdn-a.akamaihd.net/relative.jpg",
            "",
            "   ",
            "not a url",
        })
        {
            True(IconUrlPolicy.TryCreateDisplayUri(rejected) is null);
        }
        True(IconUrlPolicy.TryCreateDisplayUri(null) is null);
        Equal("https://media.steampowered.com/icon.png",
            IconUrlPolicy.TryCreateDisplayUri("https://media.steampowered.com:8443/icon.png")!.AbsoluteUri);

        // Wiring guard: no App path hands an external Uri directly to WPF. The reusable control
        // uses the Core downloader; list rows and the toast retain 32/48/64 decode bounds.
        var appRoot = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        var appXaml = File.ReadAllText(Path.Combine(appRoot, "App.xaml"));
        var converters = File.ReadAllText(Path.Combine(appRoot, "Converters.cs"));
        var safeImage = File.ReadAllText(Path.Combine(appRoot, "SafeRemoteImage.cs"));
        var downloader = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.Core", "Services", "SafeImageDownloader.cs"));
        var toastXaml = File.ReadAllText(Path.Combine(appRoot, "Views", "NotificationWindow.xaml"));
        var toast = File.ReadAllText(Path.Combine(appRoot, "Views", "NotificationWindow.xaml.cs"));
        // 0.55.100: the game row binds Url through a PriorityBinding (ArtUrl, then IconUrl), so the
        // 32px bound is pinned on that control's opening line.
        True(appXaml.Contains("<conv:SafeRemoteImage DecodePixelWidth=\"32\"\n", StringComparison.Ordinal)
            || appXaml.Contains("<conv:SafeRemoteImage DecodePixelWidth=\"32\"\r\n", StringComparison.Ordinal));
        True(appXaml.Contains("Url=\"{Binding DisplayIcon}\" DecodePixelWidth=\"48\"", StringComparison.Ordinal));
        True(toastXaml.Contains("<app:SafeRemoteImage", StringComparison.Ordinal));
        True(toastXaml.Contains("DecodePixelWidth=\"64\"", StringComparison.Ordinal));
        True(toast.Contains("IconImage.Url = unlock.Def.IconUrl", StringComparison.Ordinal));
        // Sweep 2026-08 P1 (0.52.55): the bare "App.Images.DownloadAsync" needle was satisfied
        // by EITHER fetch site — rewriting one branch to resolve its URL through WPF directly
        // kept the pin green off the other, over the shipped IconUrlPolicy hardening this claim
        // guards. Pin the PRIMARY fetch verbatim (the fallback walk's verbatim pin lives in the
        // 0.52.7 art checks), count both sites so a third fetch path cannot appear unvetted,
        // and deny the control the WPF URL-direct property outright — the negative pin the
        // converters and toast already had and this file did not.
        True(safeImage.Contains(
            "bytes = await App.Images.DownloadAsync(Url, cancellation.Token);",
            StringComparison.Ordinal));
        Equal(2, CountOf(safeImage, "App.Images.DownloadAsync("));
        True(!safeImage.Contains("UriSource", StringComparison.Ordinal));
        True(downloader.Contains("AllowAutoRedirect = false", StringComparison.Ordinal));
        True(!converters.Contains("SafeIconConverter", StringComparison.Ordinal));
        True(!converters.Contains("UriSource", StringComparison.Ordinal));
        True(!toast.Contains("UriSource", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    // CR-M02: initial-host validation is insufficient when a framework downloader follows 30x
    // responses automatically. The controlled downloader must validate each destination before a
    // second request, accept safe relative redirects, and bound both hops and response bytes.
    private static async Task CheckSafeImageRedirectsAsync()
    {
        var allowedHandler = new ScriptedImageHandler((request, call) =>
        {
            if (call == 1)
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("/final.png", UriKind.Relative);
                return redirect;
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([1, 2, 3]),
            };
        });
        using (var http = new HttpClient(allowedHandler))
        using (var downloader = new SafeImageDownloader(
            http, new SafeImageDownloadOptions(MaxRedirects: 2, MaxResponseBytes: 16)))
        {
            var bytes = await downloader.DownloadAsync("https://media.steampowered.com/start.png");
            True(bytes is [1, 2, 3]);
            Equal(2, allowedHandler.Requests.Count);
            Equal("https://media.steampowered.com/final.png",
                allowedHandler.Requests[1].AbsoluteUri);
        }

        var offListHandler = new ScriptedImageHandler((request, call) =>
        {
            if (call != 1) throw new InvalidOperationException("Off-list redirect was fetched.");
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("https://evil.example/final.png");
            return redirect;
        });
        using (var http = new HttpClient(offListHandler))
        using (var downloader = new SafeImageDownloader(http))
        {
            True(await downloader.DownloadAsync("https://media.steampowered.com/start.png") is null);
            Equal(1, offListHandler.Requests.Count);
        }

        var oversizedHandler = new ScriptedImageHandler((request, call) =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([1, 2, 3, 4, 5]),
            });
        using (var http = new HttpClient(oversizedHandler))
        using (var downloader = new SafeImageDownloader(
            http, new SafeImageDownloadOptions(MaxRedirects: 1, MaxResponseBytes: 4)))
        {
            True(await downloader.DownloadAsync("https://media.steampowered.com/large.png") is null);
            Equal(1, oversizedHandler.Requests.Count);
        }

        var noRedirectHandler = new ScriptedImageHandler((request, call) =>
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("/again.png", UriKind.Relative);
            return redirect;
        });
        using (var http = new HttpClient(noRedirectHandler))
        using (var downloader = new SafeImageDownloader(
            http, new SafeImageDownloadOptions(MaxRedirects: 0, MaxResponseBytes: 16)))
        {
            True(await downloader.DownloadAsync("https://media.steampowered.com/start.png") is null);
            Equal(1, noRedirectHandler.Requests.Count);
        }

        // PSR-14 (0.55.111): headers arrive, the body stalls forever. The deadline ends it as a
        // missing image; the caller's own cancellation still surfaces as cancellation.
        var stallingHandler = new ScriptedImageHandler((request, call) =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StallingImageStream()) });
        using (var http = new HttpClient(stallingHandler) { Timeout = Timeout.InfiniteTimeSpan })
        using (var downloader = new SafeImageDownloader(
            http, new SafeImageDownloadOptions(MaxRedirects: 1, MaxResponseBytes: 16) { Deadline = TimeSpan.FromMilliseconds(300) }))
        {
            var download = downloader.DownloadAsync("https://media.steampowered.com/stall.png");
            True(await Task.WhenAny(download, Task.Delay(TimeSpan.FromSeconds(10))) == download);
            True(await download is null);

            using var callerCancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
            var cancelled = false;
            try
            {
                await downloader.DownloadAsync("https://media.steampowered.com/stall2.png", callerCancel.Token);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }
            True(cancelled);
        }
        True(SafeImageDownloadOptions.Default.Deadline == TimeSpan.FromSeconds(20));
    }

    // Disk icon cache (0.46.2, extends CR-M02): the invisible cache may only ever hold bytes the
    // controlled download path produced, corruption must read as a miss, the size cap must evict
    // the oldest entries first (a hit refreshes age), and a miss must change nothing.
    private static async Task CheckIconDiskCacheAsync()
    {
        // Production wiring: the default directory derives from AppPaths.DataDir (here: the
        // runner quarantine), so no check or session can cache into the wrong data folder,
        // and CreateDefault attaches that cache.
        True(IconDiskCacheOptions.CreateDefault().Directory.StartsWith(
            AppPaths.DataDir, StringComparison.OrdinalIgnoreCase));
        var downloaderSource = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.Core", "Services", "SafeImageDownloader.cs"));
        True(downloaderSource.Contains(
            "new IconDiskCache(IconDiskCacheOptions.CreateDefault())", StringComparison.Ordinal));

        var dir = Path.Combine(AppPaths.DataDir, "icon-cache-check-" + Guid.NewGuid().ToString("N"));
        var handler = new ScriptedImageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([1, 2, 3]),
        });
        using var cache = new IconDiskCache(new IconDiskCacheOptions(dir, MaxTotalBytes: 1024));
        using var http = new HttpClient(handler);
        using var downloader = new SafeImageDownloader(
            http, new SafeImageDownloadOptions(MaxRedirects: 2, MaxResponseBytes: 16), cache);

        // First view downloads exactly as before and persists; repeats serve from disk with
        // zero requests — including through a fresh downloader and cache (a new app session).
        True(await downloader.DownloadAsync("https://media.steampowered.com/a.png") is [1, 2, 3]);
        Equal(1, handler.Requests.Count);
        True(await downloader.DownloadAsync("https://media.steampowered.com/a.png") is [1, 2, 3]);
        Equal(1, handler.Requests.Count);
        using (var freshCache = new IconDiskCache(new IconDiskCacheOptions(dir, 1024)))
        using (var freshHttp = new HttpClient(new ScriptedImageHandler((_, _) =>
            throw new InvalidOperationException("A cached icon must not be re-requested."))))
        using (var fresh = new SafeImageDownloader(freshHttp, cache: freshCache))
        {
            True(await fresh.DownloadAsync("https://media.steampowered.com/a.png") is [1, 2, 3]);
        }

        // A rejected URL touches neither the network nor the cache; a failed download and an
        // empty payload store nothing.
        True(await downloader.DownloadAsync("https://evil.example.com/icon.png") is null);
        Equal(1, handler.Requests.Count);
        Equal(1, Directory.GetFiles(dir, "*.bin").Length);
        var failingHandler = new ScriptedImageHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.NotFound));
        using (var failHttp = new HttpClient(failingHandler))
        using (var failDownloader = new SafeImageDownloader(failHttp, cache: cache))
        {
            True(await failDownloader.DownloadAsync("https://media.steampowered.com/missing.png") is null);
        }
        Equal(1, Directory.GetFiles(dir, "*.bin").Length);
        var another = IconUrlPolicy.TryCreateDisplayUri("https://media.steampowered.com/b.png")!;
        await cache.StoreAsync(another, []);
        True(!File.Exists(cache.EntryPath(another)));

        // Corruption reads as a miss: the flipped entry is dropped, re-downloaded, and heals;
        // a truncated entry is deleted outright.
        var validated = IconUrlPolicy.TryCreateDisplayUri("https://media.steampowered.com/a.png")!;
        var entryPath = cache.EntryPath(validated);
        var storedBytes = File.ReadAllBytes(entryPath);
        storedBytes[^1] ^= 0xFF;
        File.WriteAllBytes(entryPath, storedBytes);
        True(await downloader.DownloadAsync("https://media.steampowered.com/a.png") is [1, 2, 3]);
        Equal(2, handler.Requests.Count);
        True(await downloader.DownloadAsync("https://media.steampowered.com/a.png") is [1, 2, 3]);
        Equal(2, handler.Requests.Count);
        File.WriteAllBytes(entryPath, File.ReadAllBytes(entryPath)[..10]);
        True(await cache.TryReadAsync(validated) is null);
        True(!File.Exists(entryPath));

        // Size cap: the oldest last-write evicts first, and a read refreshes an entry's age
        // so the icons actually being shown outlive colder ones.
        var evictionDir = dir + "-eviction";
        using (var small = new IconDiskCache(new IconDiskCacheOptions(evictionDir, MaxTotalBytes: 200)))
        {
            var a = IconUrlPolicy.TryCreateDisplayUri("https://media.steampowered.com/1.png")!;
            var b = IconUrlPolicy.TryCreateDisplayUri("https://media.steampowered.com/2.png")!;
            var c = IconUrlPolicy.TryCreateDisplayUri("https://media.steampowered.com/3.png")!;
            await small.StoreAsync(a, Enumerable.Repeat((byte)1, 60).ToArray());
            await small.StoreAsync(b, Enumerable.Repeat((byte)2, 60).ToArray());
            File.SetLastWriteTimeUtc(small.EntryPath(a), DateTime.UtcNow.AddHours(-2));
            File.SetLastWriteTimeUtc(small.EntryPath(b), DateTime.UtcNow.AddHours(-1));
            True(await small.TryReadAsync(a) is not null);
            await small.StoreAsync(c, Enumerable.Repeat((byte)3, 60).ToArray());
            True(File.Exists(small.EntryPath(a)));
            True(!File.Exists(small.EntryPath(b)));
            True(File.Exists(small.EntryPath(c)));
        }
    }

    // Owner-reported (24 July 2026): PS3-era PlayStation game icons rendered blurry and showed
    // the banner's left edge. Sony ships every PS3/PS4/Vita trophyTitleIconUrl as a 320×176
    // widescreen banner (live probe: 383 of the owner's 452 titles; only PS5 gets 512×512
    // squares), and two presentation defects compounded: a fixed DecodePixelWidth=32 decoded
    // banners to 32×18 which the square tile upscaled blurry, and Image.Stretch=UniformToFill
    // anchors top-left so the crop showed the left slice, never the middle. Tile sources now
    // decode the limiting dimension to the tile size and centre-crop to square.
    private static async Task CheckIconTileDecodeAsync()
    {
        await RunOnStaAsync(() =>
        {
            // A 320×176 banner in thirds: red | green | blue. The centred window must keep
            // green at the centre and blue at the right edge — the old left-edge square
            // (source x 0-176 of 320) contained no blue at all, and the old decode produced
            // only 18 rows of height instead of the tile's 32.
            var banner = EncodePng(320, 176, x =>
                x < 107 ? ((byte)0, (byte)0, (byte)255)
                : x < 214 ? ((byte)0, (byte)255, (byte)0)
                : ((byte)255, (byte)0, (byte)0));
            var tile = SafeRemoteImage.CreateTileSource(banner, 32);
            Equal(32, tile.PixelWidth);
            Equal(32, tile.PixelHeight);
            var read = ReadBgra(tile);
            True(read(16, 16).G > 200);
            True(read(0, 16).R > 200);
            True(read(31, 16).B > 200);

            // A square source behaves exactly as before: decoded to the tile size, uncropped.
            var square = EncodePng(64, 64, _ => ((byte)10, (byte)200, (byte)30));
            var squareTile = SafeRemoteImage.CreateTileSource(square, 32);
            Equal(32, squareTile.PixelWidth);
            Equal(32, squareTile.PixelHeight);
            True(ReadBgra(squareTile)(16, 16).G > 150);

            // A portrait source crops vertically to its middle band.
            var tall = EncodePng(100, 300, _ => ((byte)200, (byte)10, (byte)10));
            var tallTile = SafeRemoteImage.CreateTileSource(tall, 32);
            Equal(32, tallTile.PixelWidth);
            Equal(32, tallTile.PixelHeight);

            // Wiring: the download path presents through the tile decoder — since 0.50.5 on
            // a worker thread (the owner-reported tab-re-entry freeze), with the dependency
            // property read on the dispatcher before the hop.
            var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
                "src", "AchievementTracker.App", "SafeRemoteImage.cs"));
            True(source.Contains("var tilePixels = DecodePixelWidth;", StringComparison.Ordinal));
            True(source.Contains("CreateTileSource(bytes, tilePixels)", StringComparison.Ordinal));
        });
    }

    private static byte[] EncodePng(int width, int height, Func<int, (byte B, byte G, byte R)> columnColour)
    {
        var stride = width * 4;
        var pixels = new byte[stride * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var (b, g, r) = columnColour(x);
                var i = (y * stride) + (x * 4);
                pixels[i] = b;
                pixels[i + 1] = g;
                pixels[i + 2] = r;
                pixels[i + 3] = 255;
            }
        }
        var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static Func<int, int, (byte B, byte G, byte R)> ReadBgra(BitmapSource source)
    {
        var bgra = source.Format == PixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var stride = bgra.PixelWidth * 4;
        var pixels = new byte[stride * bgra.PixelHeight];
        bgra.CopyPixels(pixels, stride, 0);
        return (x, y) => (
            pixels[(y * stride) + (x * 4)],
            pixels[(y * stride) + (x * 4) + 1],
            pixels[(y * stride) + (x * 4) + 2]);
    }

    // Owner report, 15 August 2026: "sometimes it will open with a single left click, most of
    // the time you have to double left click to get it to select the game, but you can also
    // right click and that appears to work everytime." The cause was a MouseAction="LeftClick"
    // InputBinding on the game row's content Border: a matched InputBinding marks the input
    // event handled, so ListBoxItem never saw the press and never selected. Selection only
    // happened when the click landed on the 1-2px of Grid margin OUTSIDE that Border, which is
    // exactly why it behaved randomly. Right-click was unaffected, so it always "worked".
    //
    // The single left click now belongs to selection alone, and the unread glow clears on
    // double-click or right-click (his wording: "1 left click will swap games, 2 left clicks
    // will remove the 'new achievement' highlight ... or a right click will do this as well").
    // Re-adding a LeftClick binding here silently restores the two-click bug, which no other
    // check would notice -- the template still compiles and every other row behaviour is intact.
    private static Task CheckGameRowClickOwnershipAsync()
    {
        var app = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.App", "App.xaml"));

        // Scope to the game row template: App.xaml has an unrelated LeftClick binding for the
        // achievement reveal, and that one is legitimate.
        var start = app.IndexOf("<DataTemplate x:Key=\"GameRowTemplate\">", StringComparison.Ordinal);
        True(start >= 0);
        var end = app.IndexOf("</DataTemplate>", start, StringComparison.Ordinal);
        True(end > start);
        var template = app[start..end];

        // Match the ELEMENT, not the bare attribute: the template's own comment names the
        // forbidden binding to explain why it must not come back, and a looser token counted
        // that prose as a violation.
        //
        // Nothing in the row may claim the single left click.
        Equal(0, CountOf(template, "<MouseBinding MouseAction=\"LeftClick\""));

        // Both clearing gestures the owner asked for, each carrying the row as its parameter.
        Equal(1, CountOf(template, "<MouseBinding MouseAction=\"LeftDoubleClick\""));
        Equal(1, CountOf(template, "<MouseBinding MouseAction=\"RightClick\""));
        Equal(2, CountOf(template,
            "Command=\"{Binding DataContext.MarkGameReadCommand, RelativeSource={RelativeSource AncestorType=Window}}\""));
        Equal(2, CountOf(template, "CommandParameter=\"{Binding}\""));

        return Task.CompletedTask;
    }

    // M-07 C1 (24 July 2026): the two mouse-only row actions gained keyboard equivalents.
    // Every platform's game list binds Enter to the shared mark-read command with the selected
    // game, and every achievement list tracks its selection and binds Enter to the selected
    // row's reveal command. The click paths are untouched — losing any of the six bindings
    // silently locks keyboard users out of unread-clearing or hidden-description reveal again.
    private static Task CheckKeyboardRowActivationAsync()
    {
        var mainWindow = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.App", "MainWindow.xaml"));
        Equal(4, CountOf(mainWindow,
            "Command=\"{Binding DataContext.MarkGameReadCommand, RelativeSource={RelativeSource AncestorType=Window}}\""));
        Equal(4, CountOf(mainWindow, "CommandParameter=\"{Binding SelectedGame}\""));
        Equal(4, CountOf(mainWindow, "SelectedItem=\"{Binding SelectedAchievement}\""));
        Equal(4, CountOf(mainWindow,
            "<KeyBinding Key=\"Enter\" Command=\"{Binding SelectedAchievement.RevealCommand}\" />"));

        foreach (var vm in new[] { typeof(MainViewModel), typeof(XboxViewModel), typeof(PsnViewModel) })
        {
            var property = vm.GetProperty("SelectedAchievement");
            True(property is not null && property.PropertyType == typeof(AchievementItemViewModel));
        }
        return Task.CompletedTask;
    }

    // M-07 C2 (24 July 2026): Settings inputs are programmatically labelled. The adjacent
    // TextBlocks are not associated for a screen reader, and the colour swatches have no text
    // at all (a ToolTip surfaces as HelpText, not the name), so every input carries an
    // AutomationProperties.Name mirroring its visible label. The rules are structural over the
    // parsed XAML, so any future Settings input must be named before the suite passes again.
    private static Task CheckSettingsAutomationNamesAsync()
    {
        var doc = XDocument.Parse(File.ReadAllText(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.App", "Views", "SettingsPanel.xaml")));
        XNamespace ns = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var automationName = XName.Get("AutomationProperties.Name");

        var textBoxes = doc.Descendants(ns + "TextBox").ToList();
        var passwordBoxes = doc.Descendants(ns + "PasswordBox").ToList();
        var sliders = doc.Descendants(ns + "Slider").ToList();
        True(textBoxes.Count >= 8);      // anti-vacuous: the parse actually found the inputs
        True(passwordBoxes.Count >= 3);
        True(sliders.Count >= 1);
        foreach (var input in textBoxes.Concat(passwordBoxes).Concat(sliders))
            True(!string.IsNullOrWhiteSpace((string?)input.Attribute(automationName)));

        var buttons = doc.Descendants(ns + "Button").ToList();
        True(buttons.Count >= 19);
        foreach (var button in buttons)
        {
            True(button.Attribute("Content") is not null
                || !string.IsNullOrWhiteSpace((string?)button.Attribute(automationName)));
        }
        foreach (var radio in doc.Descendants(ns + "RadioButton"))
            True(radio.Attribute("Content") is not null);

        // Platform terminology holds in accessible names too: nothing inside the
        // PlayStation tab may be named with "achievement".
        var psnTab = doc.Descendants(ns + "TabItem")
            .Single(tab => (string?)tab.Attribute("Header") == "PlayStation");
        foreach (var element in psnTab.Descendants())
        {
            var name = (string?)element.Attribute(automationName);
            True(name is null || !name.Contains("achievement", StringComparison.OrdinalIgnoreCase));
        }
        return Task.CompletedTask;
    }

    // M-07 C3 (24 July 2026): the unlock toast is announce-only by owner decision — it stays
    // non-activating (never steals focus from a game) and instead carries its full visible text
    // as the automation name of an assertive live region, raised once on show; the per-platform
    // status TextBlocks are polite live regions announcing their own text changes only while
    // visible. WPF never raises LiveRegionChanged by itself, so losing a RaiseAutomationEvent
    // call silently ends all screen-reader announcements.
    private static async Task CheckLiveRegionAnnouncementsAsync()
    {
        Equal("ACHIEVEMENT UNLOCKED: Ten Chest Hunts. Open ten chests.",
            NotificationWindow.ComposeAnnouncement(
                "ACHIEVEMENT UNLOCKED", "Ten Chest Hunts", "Open ten chests."));
        Equal("🏆 100% COMPLETED!: Final Trophy",
            NotificationWindow.ComposeAnnouncement("🏆 100% COMPLETED!", "Final Trophy", ""));

        var appRoot = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        var toastXaml = File.ReadAllText(Path.Combine(appRoot, "Views", "NotificationWindow.xaml"));
        var toastCode = File.ReadAllText(Path.Combine(appRoot, "Views", "NotificationWindow.xaml.cs"));
        var mainXaml = File.ReadAllText(Path.Combine(appRoot, "MainWindow.xaml"));
        var mainCode = File.ReadAllText(Path.Combine(appRoot, "MainWindow.xaml.cs"));
        True(toastXaml.Contains("AutomationProperties.LiveSetting=\"Assertive\"", StringComparison.Ordinal));
        True(toastXaml.Contains("ShowActivated=\"False\"", StringComparison.Ordinal));
        True(toastCode.Contains(
            "ComposeAnnouncement(HeaderText.Text, NameText.Text, DescText.Text)", StringComparison.Ordinal));
        True(toastCode.Contains(
            "RaiseAutomationEvent(AutomationEvents.LiveRegionChanged)", StringComparison.Ordinal));
        foreach (var status in new[] { "SteamStatusBarText", "XboxStatusBarText", "PsnStatusBarText" })
        {
            True(mainXaml.Contains($"x:Name=\"{status}\"", StringComparison.Ordinal));
            True(mainCode.Contains($"HookStatusAnnouncement({status})", StringComparison.Ordinal));
        }
        Equal(4, CountOf(mainXaml, "AutomationProperties.LiveSetting=\"Polite\""));
        True(mainCode.Contains("status.IsVisible", StringComparison.Ordinal));

        // The mechanism the announcements rely on: WPF surfaces the attached LiveSetting
        // through the element's automation peer.
        await RunOnStaAsync(() =>
        {
            var status = new TextBlock();
            AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
            var peer = UIElementAutomationPeer.CreatePeerForElement(status);
            Equal((int)AutomationLiveSetting.Polite, (int)peer.GetLiveSetting());
        });
    }

    // M-07 C4 (24 July 2026): the leftover-names sweep. The unlock banner button hosts a
    // TextBlock, so no automation name derives from its content — it now mirrors the banner
    // text — and the Stats platform filter ComboBox carries the name its visible "Show:"
    // label implies. Everything else in MainWindow already self-names from visible text.
    private static Task CheckRemainingAutomationNamesAsync()
    {
        var mainXaml = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.App", "MainWindow.xaml"));
        True(mainXaml.Contains(
            "AutomationProperties.Name=\"{Binding UnlockBannerText}\"", StringComparison.Ordinal));
        True(mainXaml.Contains(
            "AutomationProperties.Name=\"Show platform filter\"", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    // M-08 B1 (24 July 2026): owner-chosen theme colours pass a WCAG contrast gate before
    // anything applies — the fixed light text palette is never derived, so a light
    // background erases text and a dark accent vanishes as link text. Owner decision:
    // reject with the measured explanation, never auto-adjust. Every shipped swatch is
    // discovered from the Settings XAML and must validate against the default counterpart,
    // so a future swatch cannot ship unreadable.
    private static Task CheckThemeContrastGateAsync()
    {
        // WCAG maths anchors: black-on-white is ~21:1, identical colours are 1:1, symmetric.
        var white = System.Windows.Media.Color.FromRgb(255, 255, 255);
        var black = System.Windows.Media.Color.FromRgb(0, 0, 0);
        True(Math.Abs(ThemeContrast.ContrastRatio(white, black) - 21.0) < 0.05);
        True(Math.Abs(ThemeContrast.ContrastRatio(white, white) - 1.0) < 0.001);
        True(Math.Abs(ThemeContrast.ContrastRatio(white, black)
            - ThemeContrast.ContrastRatio(black, white)) < 0.0001);

        // The constant must mirror App.xaml's TextPrimary, or the gate validates a
        // palette the app no longer renders.
        var appXaml = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.App", "App.xaml"));
        True(appXaml.Contains("x:Key=\"TextPrimary\" Color=\"#E9F0F4\"", StringComparison.Ordinal));
        Equal("#FFE9F0F4", ThemeContrast.TextPrimary.ToString());

        // Defaults validate; every shipped swatch validates against the default counterpart.
        True(ThemeContrast.Validate(null, null) is null);
        True(ThemeContrast.Validate(ThemeManager.DefaultBackground, ThemeManager.DefaultAccent) is null);
        var settingsXaml = XDocument.Parse(File.ReadAllText(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.App", "Views", "SettingsPanel.xaml")));
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var swatches = settingsXaml.Descendants(presentation + "Button")
            .Where(button => (string?)button.Attribute("Click")
                is "Swatch_Click" or "BackgroundSwatch_Click")
            .Select(button => (Click: (string)button.Attribute("Click")!,
                Hex: (string)button.Attribute("Tag")!))
            .ToList();
        Equal(12, swatches.Count); // 0.54.30 added the Light background preset
        foreach (var (click, hex) in swatches)
        {
            var problem = click == "Swatch_Click"
                ? ThemeContrast.Validate(ThemeManager.DefaultBackground, hex)
                : ThemeContrast.Validate(hex, ThemeManager.DefaultAccent);
            True(problem is null);
        }

        // Unreadable pairings are rejected with the measured explanation; unparseable
        // values return the parse message so the Save paths have one gate. Since 0.54.30 a
        // WHITE background is readable (the brightness rule flips the text); what the gate
        // refuses is the mid-grey band where neither text colour reaches 4.5:1.
        True(ThemeContrast.Validate("#FFFFFF", ThemeManager.DefaultAccent) is null);
        True(ThemeContrast.Validate("#7A7A7A", ThemeManager.DefaultAccent) is { } midGrey
            && midGrey.Contains(":1", StringComparison.Ordinal)
            && midGrey.Contains("darker", StringComparison.Ordinal));
        True(ThemeContrast.Validate(ThemeManager.DefaultBackground, "#101010") is { } darkAccent
            && darkAccent.Contains("accent", StringComparison.OrdinalIgnoreCase)
            && darkAccent.Contains(":1", StringComparison.Ordinal));
        True(ThemeContrast.Validate("not a colour", null) is { } parseError
            && parseError.Contains("valid hex", StringComparison.Ordinal));

        // UIX-14 / D20 (A), 0.55.127: muted text is adjusted until it reads (3:1 on the control
        // shade), the default palettes untouched; a see-through colour is refused.
        static System.Windows.Media.Color Hex(string h) => (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(h);
        var defaultDark = ThemeManager.Derive(Hex(ThemeManager.DefaultBackground), Hex(ThemeManager.DefaultAccent));
        Equal(ThemeManager.DarkTextMuted, defaultDark.TextMuted);
        var defaultLight = ThemeManager.Derive(Hex("#F3F3F5"), Hex(ThemeManager.DefaultAccent));
        Equal(ThemeManager.LightTextMuted, defaultLight.TextMuted);
        foreach (var grey in new[] { "#B0B0B0", "#A8A8A8", "#C8C8C8", "#303036" })
        {
            var background = Hex(grey);
            if (ThemeContrast.Validate(grey, ThemeManager.DefaultAccent) is not null) continue;
            var palette = ThemeManager.Derive(background, Hex(ThemeManager.DefaultAccent));
            True(ThemeContrast.ContrastRatio(palette.TextMuted, palette.BgControl) >= ThemeContrast.MutedMinimum);
        }
        var b0 = ThemeManager.Derive(Hex("#B0B0B0"), Hex(ThemeManager.DefaultAccent));
        True(b0.TextMuted != ThemeManager.LightTextMuted);   // this one needed it
        True(ThemeContrast.Validate("#80121214", ThemeManager.DefaultAccent) is { } seeThrough
            && seeThrough.Contains("see-through", StringComparison.Ordinal));
        True(ThemeContrast.Validate(ThemeManager.DefaultBackground, "#80F28C28") is { } seeThroughAccent
            && seeThroughAccent.Contains("see-through", StringComparison.Ordinal));

        // Wiring: both Save paths gate on Validate before any TryApply call.
        var settingsCode = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.App", "Views", "SettingsPanel.xaml.cs"));
        Equal(2, CountOf(settingsCode,
            "ThemeContrast.Validate(BackgroundBox.Text, AccentBox.Text) is { } themeProblem"));
        return Task.CompletedTask;
    }

    // M-08 B2 / L-04 (24 July 2026): theme application is no longer a validation side
    // effect. A readable pair previews live as it is picked, closing Settings without a
    // save reverts to the persisted theme, and every successful save moves the revert
    // baseline. The apply calls exist ONLY in the preview and revert helpers — a TryApply
    // creeping back into a Save path reintroduces the exact L-04 leak.
    private static Task CheckThemePreviewRevertAsync()
    {
        var settingsXaml = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.App", "Views", "SettingsPanel.xaml"));
        Equal(2, CountOf(settingsXaml, "TextChanged=\"ThemeBox_TextChanged\""));

        var code = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.App", "Views", "SettingsPanel.xaml.cs"));
        True(code.Contains(
            "if (ThemeContrast.Validate(BackgroundBox.Text, AccentBox.Text) is not null) return;",
            StringComparison.Ordinal));
        // Since the panel extraction (0.49.19) the close-time revert is a pair: the
        // panel exposes the teardown hook, and every host must call it on close —
        // otherwise cancelling from that host leaks the previewed theme (L-04). The
        // host is the main-window drawer (0.49.20), whose close path runs the hook
        // however the drawer closed (buttons, scrim, Esc).
        True(code.Contains("internal void OnHostClosed() => RevertThemeToSaved();", StringComparison.Ordinal));
        var host = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.App", "MainWindow.xaml.cs"));
        True(host.Contains("panel.OnHostClosed();", StringComparison.Ordinal));
        Equal(2, CountOf(code, "ThemeManager.TryApplyAccent"));      // PreviewTheme + Revert only
        Equal(2, CountOf(code, "ThemeManager.TryApplyBackground"));
        Equal(2, CountOf(code, "_savedAccent = _settings.AccentColor ?? ThemeManager.DefaultAccent;"));
        return Task.CompletedTask;
    }

    private static int CountOf(string text, string token)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(token, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += token.Length;
        }
        return count;
    }

    // CR-L01: reconfiguration is also the pause/account-switch boundary. Presence must clear
    // synchronously and locally, before watcher disposal or any configured-platform branch can
    // await or issue traffic. These settings intentionally omit credentials, making the behavioral
    // transition offline while still driving changed account IDs with pause enabled.
    private static async Task CheckPresenceClearsOnReconfigureAsync()
    {
        await using (var xbox = new XboxViewModel())
        {
            xbox.NowPlayingToastPresenter = static (_, _, _, _) => { };
            await xbox.ReconfigureAsync(new AppSettings { XboxXuid = "account-a" });
            xbox.OnPresenceChanged(new XboxPresence(
                true, [new XboxActiveTitle("title-a", "Xbox Game", "Scarlett")]));
            True(xbox.IsGameRunning);
            True(xbox.CurrentlyPlayingText.Contains("Xbox Game", StringComparison.Ordinal));

            await xbox.ReconfigureAsync(new AppSettings
            {
                XboxXuid = "account-b",
                XboxAutoSyncPaused = true,
            });
            True(!xbox.IsGameRunning);
            Equal("", xbox.CurrentlyPlayingText);
        }

        await using (var psn = new PsnViewModel())
        {
            psn.NowPlayingToastPresenter = static (_, _, _, _) => { };
            await psn.ReconfigureAsync(new AppSettings { PsnAccountId = "account-a" });
            psn.OnPresenceChanged(new PsnPresence(
                true, "PS5", "NPWR00001_00", "PlayStation Game", null));
            True(psn.IsGameRunning);
            True(psn.CurrentlyPlayingText.Contains("PlayStation Game", StringComparison.Ordinal));

            await psn.ReconfigureAsync(new AppSettings
            {
                PsnAccountId = "account-b",
                PsnAutoSyncPaused = true,
            });
            True(!psn.IsGameRunning);
            Equal("", psn.CurrentlyPlayingText);
        }

        var viewModelRoot = Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "ViewModels");
        foreach (var file in new[] { "XboxViewModel.cs", "PsnViewModel.cs" })
        {
            var source = File.ReadAllText(Path.Combine(viewModelRoot, file));
            var reconfigure = source.IndexOf("public async Task ReconfigureAsync", StringComparison.Ordinal);
            var reset = source.IndexOf("ClearPresenceForReconfigure();", reconfigure, StringComparison.Ordinal);
            var firstAwait = source.IndexOf("await ", reconfigure, StringComparison.Ordinal);
            True(reconfigure >= 0 && reset > reconfigure && firstAwait > reset);
        }

        // Sweep 2026-08 P2 (0.52.57): each of these four needles occurs TWICE in its file —
        // ClearPresenceForReconfigure() AND the idle "nothing playing" branch of
        // OnPresenceChanged null the same fields — so deleting a field's line from the
        // reconfigure reset left the idle twin holding the bare pin green, while the stale
        // private field survived an account switch invisibly (the driven assertions above read
        // only the public IsGameRunning/CurrentlyPlayingText, which the reset sets
        // independently, and the stale ids/names feed the presence game-matching with no
        // IsGameRunning guard). Scope each pin INSIDE the reset method: search forward from
        // its declaration and bound the distance — the fields are the method's first
        // statements, and the idle twins sit hundreds of lines EARLIER in both files, so a
        // forward search cannot alias to them.
        var xboxSource = File.ReadAllText(Path.Combine(viewModelRoot, "XboxViewModel.cs"));
        var xboxReset = xboxSource.IndexOf(
            "internal void ClearPresenceForReconfigure()", StringComparison.Ordinal);
        True(xboxReset >= 0);
        var xboxTitleId = xboxSource.IndexOf(
            "_activeTitleId = null;", xboxReset, StringComparison.Ordinal);
        True(xboxTitleId >= 0 && xboxTitleId - xboxReset < 200);
        var psnSource = File.ReadAllText(Path.Combine(viewModelRoot, "PsnViewModel.cs"));
        var psnReset = psnSource.IndexOf(
            "internal void ClearPresenceForReconfigure()", StringComparison.Ordinal);
        True(psnReset >= 0);
        var psnTitleId = psnSource.IndexOf(
            "_activePresenceTitleId = null;", psnReset, StringComparison.Ordinal);
        True(psnTitleId >= 0 && psnTitleId - psnReset < 200);
        var psnGameName = psnSource.IndexOf(
            "_activePresenceGameName = null;", psnReset, StringComparison.Ordinal);
        True(psnGameName >= 0 && psnGameName - psnReset < 250);
        var psnPlatform = psnSource.IndexOf(
            "_activePresencePlatform = null;", psnReset, StringComparison.Ordinal);
        True(psnPlatform >= 0 && psnPlatform - psnReset < 300);
    }

    // M-11 Part 1 (Phase 3 Package E, 0.43.1): the PSN activity poll delivers the first
    // trophyTitles page — partial by design. It must advance a visible row's activity timestamp
    // monotonically (so live sorting re-orders the library in-session), persist the refreshed
    // titles so cached ordering survives a restart, and never move a row backwards from a stale
    // page. PsnGame upserts never remove rows, which is what makes persisting a partial page safe.
    // CR-16 (audit 2026-07 finding #3): PsnViewModel.OnTitlesRefreshed has a staleness gate, but
    // PsnWatcher.RunAsync writes the SAME full list to UpsertPsnGames unconditionally a few
    // statements after raising TitlesRefreshed — so the gate was inert and an eventually-consistent
    // activity page could regress last_updated, progress and the eight e_*/d_* columns. This upsert
    // is their only writer (SavePsnSnapshot touches state_synced/defs_complete only).
    //
    // Pinned at the SINK, and both directions are asserted: the existing
    // CheckPsnActivityRefreshAsync passes today only because it drives the view model with no
    // PsnWatcher present, which is exactly the isolation blind spot the audit found in nine of its
    // ten defects. Writing straight through the cache here is deliberate — it is the shape the
    // production co-writer uses, and it holds no matter which caller is added later.
    // CR-22 (audit 2026-07 finding #9): XboxRequestScheduler's doc comment promises that one shared
    // client "budgets watcher, library, and manual requests together", but nothing shared it — the
    // OpenXblClient constructor falls back to a NEW bucket at full burst. XboxViewModel.Configure
    // rebuilds the client on every settings save (then immediately loads the library), and the
    // Settings test-connection button builds its own, so saving Settings refilled the bucket that
    // paces a 150/hour allowance.
    private static async Task CheckXboxBudgetIsSharedAcrossClientsAsync()
    {
        long milliseconds = 0;
        var waits = 0;
        var shared = new XboxRequestScheduler(
            burstCapacity: 2,
            requestsPerHour: 135,
            getTimestamp: () => Volatile.Read(ref milliseconds),
            timestampFrequency: 1000,
            delay: (wait, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                Interlocked.Increment(ref waits);
                Interlocked.Add(ref milliseconds, Math.Max(1, (long)Math.Ceiling(wait.TotalMilliseconds)));
                return Task.CompletedTask;
            });

        const string account = """{"content":{"profileUsers":[{"id":"1","settings":[]}]},"code":200}""";
        var first = new OpenXblClient(new HttpClient(new StatusJsonHandler(HttpStatusCode.OK, account)),
            "key", shared);
        var second = new OpenXblClient(new HttpClient(new StatusJsonHandler(HttpStatusCode.OK, account)),
            "key", shared);

        // The first client spends the whole burst...
        await first.GetAccountAsync();
        await first.GetAccountAsync();
        Equal(0, waits);

        // ...so a client built afterwards — as every settings save does — must wait for a refill
        // rather than starting from a full bucket of its own.
        await second.GetAccountAsync();
        True(waits > 0);

        // Both App construction sites must hand over the shared instance. The Settings one is
        // written fully qualified, which is why a naive "new OpenXblClient" grep missed it.
        var appRoot = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        var xboxVm = File.ReadAllText(Path.Combine(appRoot, "ViewModels", "XboxViewModel.cs"));
        var settingsWindow = File.ReadAllText(Path.Combine(appRoot, "Views", "SettingsPanel.xaml.cs"));
        True(xboxVm.Contains("new OpenXblClient(App.Http, apiKey, App.XboxRequests)", StringComparison.Ordinal));
        True(settingsWindow.Contains("OpenXblClient(App.Http, xboxKey, App.XboxRequests)", StringComparison.Ordinal));
    }

    // CR-21 (audit 2026-07 finding #8): the Steam completion test counted every unlocked player row
    // against the cached definition count. The definitions table is rebuilt on every complete save;
    // the player-state table is never pruned. An api_name that left the schema kept contributing an
    // unlocked row forever, so the count could EXCEED the definitions and fire a permanent,
    // repeatable false "100% COMPLETED!" — despite the comment claiming the test could only
    // under-count.
    private static Task CheckSteamCompletionIgnoresOrphanUnlocksAsync()
    {
        // The surviving scenario: a developer removed 15 achievements. 35 defs remain, the owner has
        // 30 of them plus 15 orphan rows that no longer have a definition, and unlocks one more.
        string[] defs = [.. Enumerable.Range(1, 35).Select(i => $"ach{i}")];
        string[] unlocked = [
            .. Enumerable.Range(1, 30).Select(i => $"ach{i}"),
            .. Enumerable.Range(100, 15).Select(i => $"removed{i}")];
        True(!UnlockCelebrations.CompletesGame(defs, unlocked, "ach31"));

        // A genuine completion must still celebrate — 34 of 35, unlocking the last one.
        string[] almost = [.. Enumerable.Range(1, 34).Select(i => $"ach{i}")];
        True(UnlockCelebrations.CompletesGame(defs, almost, "ach35"));

        // The announced unlock may not have reached stored state yet, and duplicates must not
        // inflate the count either.
        True(!UnlockCelebrations.CompletesGame(defs, almost, "ach34"));
        True(!UnlockCelebrations.CompletesGame(defs, [.. almost, .. almost], "ach34"));

        // No definitions cached = nothing can be proven, so no celebration.
        True(!UnlockCelebrations.CompletesGame([], unlocked, "ach1"));

        // ...and the view model must route through the rule rather than counting raw rows again.
        var mainVm = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "ViewModels", "MainViewModel.cs"));
        True(mainVm.Contains("UnlockCelebrations.CompletesGame(", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    // CR-20 (audit 2026-07 finding #7): OnTitlesRefreshed judged a page stale for the TIMESTAMP and
    // then applied that same page's NUMBERS unclamped, on the same call and the same row — so an
    // eventually-consistent summary visibly took a trophy and the platinum glyph away, re-sorted
    // (the completion keys are live-sorting), and gave them back on the next good poll.
    private static async Task CheckPsnStalePageNeverLowersRowCountsAsync()
    {
        await WithCacheAsync(async cache =>
        {
            static PsnGame Page(long updatedUnix, int earnedBronze, int platinum) => new(
                "NPWR00001_00", "trophy2", "Game A", null, "PS5",
                DateTimeOffset.FromUnixTimeSeconds(updatedUnix), 50,
                new PsnTrophyCounts(earnedBronze, 0, 0, platinum), new PsnTrophyCounts(60, 0, 0, 1));

            await using var psn = new PsnViewModel();
            await psn.InitializeAsync(new AppSettings { PsnAccountId = "account-a" }, cache);

            psn.OnTitlesRefreshed([Page(2_000_000, earnedBronze: 47, platinum: 1)]);
            var row = psn.Games.Single(g => g.NpCommunicationId == "NPWR00001_00");
            Equal(48, row.EarnedTotal);    // 47 bronze + 1 platinum
            True(row.HasPlatinum);

            // The stale page: older timestamp, fewer trophies, no platinum.
            psn.OnTitlesRefreshed([Page(1_000_000, earnedBronze: 46, platinum: 0)]);
            Equal(48, row.EarnedTotal);    // never lowered
            True(row.HasPlatinum);         // and the glyph must not blink out

            // A genuinely newer page still moves the row forward, or the guard would be a freeze.
            psn.OnTitlesRefreshed([Page(3_000_000, earnedBronze: 49, platinum: 1)]);
            Equal(50, row.EarnedTotal);
        });
    }

    // verify-psn finding 1 (30 July 2026, CONFIRMED medium — 0.48.31): OnTitlesRefreshed assigned
    // _earnedByTitle[id] = title.Earned UNCLAMPED, then summed the dictionary into the account
    // trophy totals persisted to settings.json — so the exact page CR-20 (0.48.24) declares
    // untrustworthy for the ROW was fully trusted for the ACCOUNT, a lower page value was a
    // strict regression against the cache-seeded high-water values, and nothing repaired it
    // (RefreshAccountSummaryAsync deliberately discards Sony's own earned totals). The check
    // above reproduced this defect for three sessions while asserting only the row — this one
    // asserts the roll-up through the same composed drive.
    private static async Task CheckPsnStalePageNeverLowersAccountTotalsAsync()
    {
        await WithCacheAsync(async cache =>
        {
            static PsnGame Page(long updatedUnix, int earnedBronze, int platinum) => new(
                "NPWR00001_00", "trophy2", "Game A", null, "PS5",
                DateTimeOffset.FromUnixTimeSeconds(updatedUnix), 50,
                new PsnTrophyCounts(earnedBronze, 0, 0, platinum), new PsnTrophyCounts(60, 0, 0, 1));

            await using var psn = new PsnViewModel();
            await psn.InitializeAsync(new AppSettings { PsnAccountId = "account-a" }, cache);

            psn.OnTitlesRefreshed([Page(2_000_000, earnedBronze: 47, platinum: 1)]);
            Equal(48, psn.EarnedTrophies?.Total ?? 0);

            // The stale page: fewer trophies, no platinum. The row already holds (0.48.24);
            // the persisted account totals must hold WITH it, per tier.
            psn.OnTitlesRefreshed([Page(1_000_000, earnedBronze: 46, platinum: 0)]);
            Equal(48, psn.EarnedTrophies?.Total ?? 0);
            Equal(1, psn.EarnedTrophies?.Platinum ?? 0); // the platinum must not blink out here either

            // Genuine progress still lands, or the clamp would be a freeze rather than a floor.
            psn.OnTitlesRefreshed([Page(3_000_000, earnedBronze: 49, platinum: 1)]);
            Equal(50, psn.EarnedTrophies?.Total ?? 0);
        });
    }

    // CR-19 (audit 2026-07 finding #5): the app loads settings TWICE per launch — App.OnStartup
    // first, to theme the app before any window exists, discarding its warning — and a restore
    // REPAIRS settings.json in place, so the second load found a clean file and reported nothing.
    // MainWindow's "settings recovered" MessageBox, commented "Rare but must be unmissable", could
    // therefore never appear. Note the asymmetry the fix must preserve: the no-usable-backup branch
    // does not rewrite the file, so its warning always did re-derive.
    // 0.55.54 — code review M12, owner decision D16 (A): a MISSING settings.json beside a readable
    // settings.json.bak was treated as a first run, a silent full reset with everything still in
    // the backup. It is restored from the backup, durably, with one notice; a real first run (no
    // file, no usable backup) is unchanged.
    private static Task CheckMissingSettingsRestoredFromBackupAsync()
    {
        SettingsStore.TakeRememberedWarning();
        var dir = Path.Combine(Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "settings.json");
        try
        {
            Directory.CreateDirectory(dir);
            // A real first run: nothing at all.
            Equal(null, SettingsStore.Load(path, out var fresh).PersonaName);
            Equal(null, fresh);

            SettingsStore.Save(new AppSettings { PersonaName = "One" }, path);
            SettingsStore.Save(new AppSettings { PersonaName = "Two" }, path); // One is now the .bak
            File.Delete(path);

            var restored = SettingsStore.Load(path, out var warning);
            Equal("One", restored.PersonaName);
            Equal(SettingsStore.MissingRestoredMessage, warning);
            Equal("Your settings file was missing, so it was restored from its backup.", warning);
            True(File.Exists(path));                                 // durable: written back now
            Equal("One", SettingsStore.Load(path, out var second).PersonaName);
            Equal(null, second);                                     // told once
            Equal(SettingsStore.MissingRestoredMessage, SettingsStore.TakeRememberedWarning());
            Equal(null, SettingsStore.TakeRememberedWarning());

            // No usable backup beside the missing file: still a first run, no notice.
            File.Delete(path);
            File.WriteAllText(path + ".bak", "{ not json");
            Equal(null, SettingsStore.Load(path, out var none).PersonaName);
            Equal(null, none);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
        return Task.CompletedTask;
    }

    private static Task CheckSettingsRestoreWarningSurvivesFirstLoadAsync()
    {
        SettingsStore.TakeRememberedWarning(); // drain anything an earlier check left behind

        var dir = Path.Combine(Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "settings.json");
        try
        {
            Directory.CreateDirectory(dir);
            SettingsStore.Save(new AppSettings { PersonaName = "One" }, path);
            SettingsStore.Save(new AppSettings { PersonaName = "Two" }, path); // leaves One as .bak
            File.WriteAllText(path, File.ReadAllText(path)[..20]);             // main file truncated

            // Load #1 — App.OnStartup's equivalent. It repairs the file and its caller drops this.
            var restored = SettingsStore.Load(path, out var first);
            Equal("One", restored.PersonaName);
            True(first is not null);

            // Load #2 — MainViewModel.InitializeAsync's. The file is readable again, so it reports
            // nothing. That is the behaviour that hid the incident, and it is unchanged.
            SettingsStore.Load(path, out var second);
            Equal(null, second);

            // ...but the warning survived the discard, so the owner can still be told. Once.
            var remembered = SettingsStore.TakeRememberedWarning();
            True(remembered is not null);
            True(remembered!.Contains("restored", StringComparison.OrdinalIgnoreCase));
            Equal(null, SettingsStore.TakeRememberedWarning());

            // A clean load must never leave a warning lying around for the next consumer.
            SettingsStore.Load(path, out _);
            Equal(null, SettingsStore.TakeRememberedWarning());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }

        // The view model must actually consult it, and only as a FALLBACK — preferring its own
        // warning keeps the message describing this launch's load.
        var mainVm = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "ViewModels", "MainViewModel.cs"));
        True(mainVm.Contains("settingsWarning ?? SettingsStore.TakeRememberedWarning()", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    // CR-18 (audit 2026-07 finding #4): the cache-sufficiency test read ach_total as EXACT, but
    // since 0.48.16 it is a LOWER BOUND after a degraded save — and it is authored from the same
    // parsed count that produced the short cache, so `cachedDefs < rowTotal` compared a number
    // against itself and was false forever. Re-opening the game, which the code's own comment
    // promised would re-fetch, made no request. The persisted defs_complete flag is the honest
    // input. Both directions asserted: a fix that always re-fetched would destroy the cache-first
    // promise and must fail leg 3.
    private static Task CheckXboxDegradedCacheRefetchesAsync()
    {
        // The defect exactly: a degraded save stored 30 of 50 definitions and raised ach_total to
        // that same 30, so the count test sees 30 < 30 and serves the short list forever.
        True(XboxAchievementTotal.NeedsRefetch(cachedDefs: 30, rowTotal: 30, cachedComplete: false));

        // The pre-existing reason still stands on its own: title history knows about more
        // achievements than the cache holds, even for a snapshot that was read in full.
        True(XboxAchievementTotal.NeedsRefetch(cachedDefs: 30, rowTotal: 50, cachedComplete: true));

        // ...and a complete cache is still served without a request. This is the leg that stops
        // "just always re-fetch" from passing: cache-first is the whole point of the branch.
        True(!XboxAchievementTotal.NeedsRefetch(cachedDefs: 50, rowTotal: 50, cachedComplete: true));
        True(!XboxAchievementTotal.NeedsRefetch(cachedDefs: 50, rowTotal: 0, cachedComplete: true));

        // The view model must actually route through the rule, and must feed it the snapshot's own
        // persisted flag — reading completeness off anything else is how this drifted in the first
        // place.
        var xboxVm = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "ViewModels", "XboxViewModel.cs"));
        True(xboxVm.Contains("XboxAchievementTotal.NeedsRefetch(", StringComparison.Ordinal));
        True(xboxVm.Contains("snapshot.Defs.Count, game.AchievementTotal, snapshot.IsComplete",
            StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    // verify-xbox-cache finding 2 (30 July 2026, CONFIRMED medium — 0.48.32), client leg: when
    // the Xbox 360 fallback's definitions leg came back empty AND its x360 earned leg FAILED with
    // a non-401, the failure was swallowed and the EMPTY modern parse returned as a SUCCESS —
    // ParseModernAchievements marks an empty response complete (dropped == 0), so the view model
    // rendered "no achievements", blanked the pane and dropped the row's counts while its own
    // cache-fallback catch never ran. The trigger is documented-live: the 28 July envelope-503
    // wobble answered a healthy 360 title exactly this way. The failure now rethrows when there
    // is nothing better to show, symmetric with the definitions-leg guard.
    private static async Task CheckXbox360OutageDoesNotMasqueradeAsEmptyAsync()
    {
        // Leg 1 — modern empty, definitions empty, x360 dies with an upstream 503 envelope:
        // the fetch must FAIL (transiently — it is an outage), not succeed with nothing.
        var outage = new PathRoutedJsonHandler(static path =>
            path.Contains("/x360/", StringComparison.OrdinalIgnoreCase)
                ? """{"content":{},"code":503}"""
                : """{"content":{"achievements":[]},"code":200}""");
        var client = new OpenXblClient(new HttpClient(outage), "not-a-real-key");
        try
        {
            await client.GetAchievementsAsync("acct", "42");
            True(false); // must not be reached — an outage returned as an empty success
        }
        catch (XboxApiException ex)
        {
            True(!ex.Unauthorized);
            True(ex.IsTransient); // the 503's classification survives the rethrow
        }

        // Leg 2 — same empty modern and definitions legs, but the x360 leg ANSWERS with earned
        // records: the earned-only path must still return them, marked incomplete (CR-12), or
        // the rethrow would have traded one blanking for another.
        var earnedOnly = new PathRoutedJsonHandler(static path =>
            path.Contains("/x360/", StringComparison.OrdinalIgnoreCase)
                ? """
                  {"content":{"achievements":[
                    {"id":10,"name":"Kept 360","unlocked":true,"timeUnlocked":"2023-11-14T22:13:20Z",
                     "gamerscore":100,"description":"d","lockedDescription":"l","imageId":1}
                  ]},"code":200}
                  """
                : """{"content":{"achievements":[]},"code":200}""");
        var survivor = new OpenXblClient(new HttpClient(earnedOnly), "not-a-real-key");
        var snapshot = await survivor.GetAchievementsAsync("acct", "42");
        Equal(1, snapshot.Defs.Count);
        True(!snapshot.IsComplete);
    }

    // RTA-2 (audit round 2, CONFIRMED high, independently verified — 0.51.61). A rotated refresh
    // token that cannot be written used to throw out of the token store, back through the refresh
    // grant, and into RtaConnection.RunAsync ABOVE the socket, which invalidated the auth header
    // and re-minted next cycle — so Microsoft rotated again and invalidated the token before it.
    // Each lap burned a token, the disk copy was already dead, and none of it was an unauthorized
    // failure, so no banner ever appeared.
    //
    // Owner decision, 5 August 2026 (option 3 of three): KEEP the newest token in memory so the
    // session keeps working, SURFACE the failure on the amber banner, and RETRY the save later.
    // This drives the real production path — real DPAPI, real atomic save, a real destination
    // lock, exactly as another reader (an antivirus scan, a backup) holds it.
    //
    // Deliberate breaks, one at a time: rethrow instead of returning false (leg b throws);
    // assign the token only after a successful save, i.e. the rejected option 1 (leg b's
    // in-memory assertion); drop the retry from DisposeRtaAsync (leg d); clear the banner
    // unconditionally (leg d).
    private static Task CheckXboxRtaRotatedTokenSurvivesABlockedSaveAsync()
    {
        var dir = Path.Combine(Path.GetTempPath(), "AchievementTrackerChecks",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "settings.json");
        var settings = new AppSettings();

        // (a) A normal rotation persists, and marks the sign-in as having connected — 0.51.2's
        // banner truth table reads that flag, so losing it here would silence a real reconnect.
        True(XboxRtaTokenPersistence.TryPersistRotatedToken(settings, "token-one", path));
        var storedFirst = SettingsStore.Load(path, out _);
        Equal("token-one", SettingsStore.TryGetXboxLiveRefreshToken(storedFirst));
        True(storedFirst.XboxRtaWasConnected);

        // (b) THE DEFECT. The destination is held open, so File.Replace cannot proceed and every
        // attempt fails. There is deliberately NO try/catch here: an escaping exception IS the
        // regression — that is precisely what used to re-enter the auth chain and start the
        // rotate-and-lose loop.
        using (var blocker = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            True(!XboxRtaTokenPersistence.TryPersistRotatedToken(settings, "token-two", path));
        }

        // The owner's choice, pinned: the newest token is KEPT in memory, so real-time unlocks
        // keep working for the rest of the session. Rolling it back (option 1) would have made a
        // momentary file lock cost a reconnect, and this assertion is what forbids that.
        Equal("token-two", SettingsStore.TryGetXboxLiveRefreshToken(settings));
        // …while the file still holds the previous token, whole — never half-written.
        Equal("token-one", SettingsStore.TryGetXboxLiveRefreshToken(SettingsStore.Load(path, out _)));

        // (c) The retry lands it the moment the lock clears, which is the whole point of option 3:
        // the trigger is transient, so the common case ends with nothing lost at all. A retry is
        // the SAME call with the SAME held token — there is deliberately no no-token retry.
        True(XboxRtaTokenPersistence.TryPersistRotatedToken(settings, "token-two", path));
        Equal("token-two", SettingsStore.TryGetXboxLiveRefreshToken(SettingsStore.Load(path, out _)));

        // (c2) THE SETTINGS-INSTANCE SWAP (0.51.62, found by independent review). Opening Settings
        // loads a FRESH AppSettings and ReconfigureAsync assigns it before DisposeRtaAsync runs the
        // retry — so the retry meets an object that still holds the OLD token. Carrying the token
        // rather than a "pending" flag is what makes this safe; a no-token re-save of the new
        // object would persist token-one and report success.
        var reloaded = SettingsStore.Load(path, out _);
        SettingsStore.SetXboxLiveRefreshToken(reloaded, "token-one"); // the stale disk value
        using (var blocker = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            True(!XboxRtaTokenPersistence.TryPersistRotatedToken(settings, "token-three", path));
        }
        // The retry runs against the REPLACED object, carrying the token the caller held.
        True(XboxRtaTokenPersistence.TryPersistRotatedToken(reloaded, "token-three", path));
        Equal("token-three", SettingsStore.TryGetXboxLiveRefreshToken(SettingsStore.Load(path, out _)));
        // …and the swapped-in object itself now carries it, so nothing downstream rebuilds auth
        // from the stale value.
        Equal("token-three", SettingsStore.TryGetXboxLiveRefreshToken(reloaded));

        // (c3) There must be NO retry entry point that saves without a token. Both defects the
        // review found ended the same way — a cleared warning with no valid token on disk — and
        // deleting that API is what makes them unrepresentable rather than merely guarded.
        var persistenceSource = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.Core", "XboxLive",
            "XboxRtaTokenPersistence.cs"));
        True(!persistenceSource.Contains("public static bool TryRetryPendingSave", StringComparison.Ordinal));

        // (c4) The shared-banner rule (0.51.62). ConnectionAlert has several writers, so this
        // composer must yield to a foreign alert AND clear only its own — 0.51.41's rule in BOTH
        // directions. The first shape did only the second half, so a token warning buried an
        // OpenXBL authentication alert and the later successful retry cleared the survivor.
        const string foreign = "OpenXBL rejected the API key. Generate a new key at xbl.io and reconnect.";
        Equal(XboxRtaTokenPersistence.SaveFailedAlert,
            XboxRtaTokenPersistence.NextAlert("", persisted: false));
        Equal(XboxRtaTokenPersistence.SaveFailedAlert,
            XboxRtaTokenPersistence.NextAlert(XboxRtaTokenPersistence.SaveFailedAlert, persisted: false));
        Equal(foreign, XboxRtaTokenPersistence.NextAlert(foreign, persisted: false)); // never stomp
        Equal("", XboxRtaTokenPersistence.NextAlert(XboxRtaTokenPersistence.SaveFailedAlert, persisted: true));
        Equal(foreign, XboxRtaTokenPersistence.NextAlert(foreign, persisted: true));  // never clear
        Equal("", XboxRtaTokenPersistence.NextAlert("", persisted: true));

        // (d) The view-model wiring. UI-layer wiring has no behavioural coverage in this suite, so
        // these pins are the guard: the subscriber must route through the helper (a raw
        // SettingsStore.Save there re-opens the loop), the failure must reach the banner, the
        // banner must be cleared ONLY when it is our own line (0.51.41's rule — an unconditional
        // clear will one day wipe an outage warning), and shutdown must make a last attempt.
        var xboxVm = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "ViewModels", "XboxViewModel.cs"));
        // The SUBSCRIBER must be the thing routing through the helper — the identical call text
        // also exists in RetryPendingRtaTokenSave, so a whole-file Contains could not fail for
        // this site (sweep suspect, 6 Aug 2026): a raw save in the subscriber with the retry
        // intact would have stayed green, and the raw save is precisely the bug.
        var rotationSubscriber = xboxVm.IndexOf(
            "_rtaAuth.RefreshTokenUpdated +=", StringComparison.Ordinal);
        True(rotationSubscriber >= 0);
        var subscriberCall = xboxVm.IndexOf(
            "XboxRtaTokenPersistence.TryPersistRotatedToken(_settings, token)",
            rotationSubscriber, StringComparison.Ordinal);
        True(subscriberCall >= 0 && subscriberCall - rotationSubscriber < 250);
        // The pending state must carry the TOKEN, not a flag — a flag cannot survive the settings
        // instance being replaced (leg c2), which is how the retry came to persist the old token.
        True(xboxVm.Contains("private string? _pendingRtaRefreshToken;", StringComparison.Ordinal));
        True(xboxVm.Contains("if (_pendingRtaRefreshToken is not { } token) return;", StringComparison.Ordinal));
        // The banner goes through the shared rule rather than being assigned raw.
        True(xboxVm.Contains("ConnectionAlert = XboxRtaTokenPersistence.NextAlert(ConnectionAlert, persisted);",
            StringComparison.Ordinal));

        // Shutdown must actually REACH the Xbox pane's retry: MainViewModel saves settings first,
        // and its catch has to cover the same failures the persistence helper treats as retryable
        // or an UnauthorizedAccessException there skips every disposal below it (0.51.62).
        var mainVm = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "ViewModels", "MainViewModel.cs"));
        // SCOPED to DisposeAsync's own body, and that is not fussiness: the first version of this
        // pin was a whole-file Contains, and it stayed GREEN under the exact break it existed to
        // catch, because an unrelated `#if DEBUG` staged-update catch elsewhere in the file uses
        // the identical filter text. Found only by injecting the break — the third unfalsifiable
        // check found in one day, and the second of them mine.
        var mainDispose = mainVm.IndexOf("public async ValueTask DisposeAsync()", StringComparison.Ordinal);
        True(mainDispose > 0);
        True(mainVm.AsSpan(mainDispose, Math.Min(900, mainVm.Length - mainDispose))
            .Contains("catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)",
                StringComparison.Ordinal));

        var disposeRta = xboxVm.IndexOf("private async Task DisposeRtaAsync()", StringComparison.Ordinal);
        True(disposeRta > 0);
        // Pinned to the dispose method's own body, not merely to the file: a retry that exists
        // somewhere else entirely would leave the last-chance save unmade.
        True(xboxVm.AsSpan(disposeRta, Math.Min(700, xboxVm.Length - disposeRta))
            .Contains("RetryPendingRtaTokenSave();", StringComparison.Ordinal));

        try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        return Task.CompletedTask;
    }

    // openxbl-1 (audit round 2, CONFIRMED by both lenses — 0.51.60). The composition NO check
    // expressed: the definitions leg SUCCEEDS in full while the x360 earned leg FAILS. Every
    // existing fixture pairs a failing x360 leg with an EMPTY definitions leg (the check above,
    // legs 1 and 2) or gives the x360 leg a parse drop rather than a failure
    // (CheckXboxPartialSnapshotsAsync leg (e)), so the gap was real.
    //
    // Why it matters: on the 360 route the x360 leg is the ONLY source of unlock state — the
    // definitions leg reports every row locked by design. The old code assigned `earnedFailure`
    // and then read it ONLY inside `if (fullDefs.Defs.Count == 0)`, so a non-empty definitions
    // list fell straight through to MergeLegacy with `earned == null`: all-locked, IsComplete
    // carried from the definitions walk, memoized, saved as 'notStarted' for every row, and
    // stamped fresh. With no cached achieved rows to regress, defs_complete = 1 then makes
    // NeedsRefetch false forever — a permanent 0/N pane beside a real N/M library row.
    private static async Task CheckXbox360EarnedLegFailureCannotPublishAllLockedAsync()
    {
        // The live-shaped 360 pair: the /title/ leg carries the full list with everything locked,
        // the /x360/ leg carries only what was earned. Shared by the legs below so the ONLY thing
        // that varies is how the earned leg behaves.
        const string fullDefsLocked = """
            {"content":{"achievements":[
              {"id":10,"name":"Kept 360","unlocked":false,"gamerscore":100,
               "description":"d","lockedDescription":"l","imageId":1},
              {"id":11,"name":"Second 360","unlocked":false,"gamerscore":100,
               "description":"d","lockedDescription":"l","imageId":2}
            ]},"code":200}
            """;

        // (a) THE DEFECT. Definitions in full, earned leg dies on the 28 July envelope-503 wobble.
        // Unlock state is UNKNOWN, so the fetch must fail rather than answer "you have earned
        // none of these" — the view model's catch then serves the cache, which holds the truth.
        using (var h = new PathRoutedJsonHandler(path =>
                   path.Contains("/x360/", StringComparison.OrdinalIgnoreCase)
                       ? """{"content":{},"code":503}"""
                       : path.Contains("/title/", StringComparison.OrdinalIgnoreCase)
                           ? fullDefsLocked
                           : """{"content":{"achievements":[]},"code":200}"""))
        {
            var client = new OpenXblClient(new HttpClient(h), "not-a-real-key");
            try
            {
                await client.GetAchievementsAsync("acct", "42");
                True(false); // must not be reached — an outage published as "0 unlocked"
            }
            catch (XboxApiException ex)
            {
                True(!ex.Unauthorized);
                True(ex.IsTransient); // the 503's classification survives the rethrow
            }

            // All three legs were really walked, so this leg cannot pass by never reaching the
            // earned request at all.
            Equal(3, h.RequestCount);
            True(h.Paths.Any(p => p.Contains("/x360/", StringComparison.OrdinalIgnoreCase)));

            // And nothing was memoized on the way out: a second attempt must fail identically,
            // not serve a cached all-locked snapshot for the rest of the process.
            try
            {
                await client.GetAchievementsAsync("acct", "42");
                True(false);
            }
            catch (XboxApiException)
            {
            }
        }

        // (b) THE DISCRIMINATOR — an earned leg that ANSWERS with an empty list is data, not an
        // outage: a 360 title with nothing earned yet is genuinely all-locked, and that snapshot
        // must still be returned COMPLETE. A fix that keys off `earned` being empty rather than
        // the leg having FAILED breaks exactly here.
        //
        // The /x360/ test MUST come first: the earned path is
        // `achievements/x360/{xuid}/title/{titleId}`, so it contains "/title/" as well. Testing
        // "/title/" first fed the earned leg the full definitions body — the overlay was then
        // non-empty and this leg passed under the very break it exists to catch (found by
        // injecting that break, 5 August 2026).
        using (var h = new PathRoutedJsonHandler(path =>
                   path.Contains("/x360/", StringComparison.OrdinalIgnoreCase)
                       ? """{"content":{"achievements":[]},"code":200}"""
                       : path.Contains("/title/", StringComparison.OrdinalIgnoreCase)
                           ? fullDefsLocked
                           : """{"content":{"achievements":[]},"code":200}"""))
        {
            var snap = await new OpenXblClient(new HttpClient(h), "not-a-real-key")
                .GetAchievementsAsync("acct", "42");
            Equal(2, snap.Defs.Count);
            Equal(0, snap.PlayerState.Values.Count(s => s.Unlocked));
            True(snap.IsComplete);
        }

        // (c) The healthy merge is untouched: both legs answer, the earned overlay wins, and the
        // snapshot is complete. Guards against a fix that fails whenever the overlay is absent
        // from the merge for any reason.
        using (var h = new Xbox360SequenceHandler())
        {
            var snap = await new OpenXblClient(new HttpClient(h), "not-a-real-key")
                .GetAchievementsAsync("acct", "42");
            Equal(2, snap.Defs.Count);
            Equal(1, snap.PlayerState.Values.Count(s => s.Unlocked));
            True(snap.IsComplete);
        }

        // (d) Something better still wins. The 360 walk is also entered when a MODERN list came
        // back shorter than the stored total; that list carries real per-achievement state, so it
        // beats both failing and an all-locked merge — symmetric with the definitions-leg catch
        // (`when (modern.Defs.Count > 0)`). A fix that throws unconditionally breaks here.
        using (var h = new PathRoutedJsonHandler(path =>
                   path.Contains("/x360/", StringComparison.OrdinalIgnoreCase)
                       ? """{"content":{},"code":503}"""
                       : path.Contains("/title/", StringComparison.OrdinalIgnoreCase)
                           ? fullDefsLocked
                           : """
                             {"content":{"achievements":[
                               {"id":"1","serviceConfigId":"scid","name":"Modern","progressState":"Achieved"}
                             ]},"code":200}
                             """))
        {
            var snap = await new OpenXblClient(new HttpClient(h), "not-a-real-key")
                .GetAchievementsAsync("acct", "42", expectedTotal: 3);
            Equal(1, snap.Defs.Count);
            Equal(1, snap.PlayerState.Values.Count(s => s.Unlocked));

            // Sweep register item 15 (0.52.67) — the openxbl-1 residual, composed at
            // last. Codex (9 Aug 2026): the leg above proves the short modern snapshot
            // is returned but "never composes that result with SaveXboxSnapshot, so it
            // cannot detect the prune or freshness stamp". Composed here on a real
            // cache: the short IsComplete result DOES prune the stored list down to
            // itself — and the harm is bounded by exactly two things, both pinned,
            // because if either regresses the prune becomes PERMANENT: ach_total keeps
            // the high-water mark, and NeedsRefetch therefore re-fetches the title.
            True(snap.IsComplete); // the property that authorises the prune
            await WithCacheAsync(cache =>
            {
                cache.UpsertXboxGames("acct",
                    [new XboxGame("42", "Legacy", null, null, 0, 0, 0, 0)]);
                cache.SaveXboxSnapshot("acct", new XboxSnapshot(
                    "42",
                    [.. new[] { "10", "11", "12" }.Select(i =>
                        new XboxAchievementDef(i, "scid-1", $"Ach {i}", "", "", false, "", 100, null))],
                    new Dictionary<string, XboxAchievementState>(StringComparer.OrdinalIgnoreCase),
                    DateTimeOffset.UtcNow));
                Equal(3, cache.GetXboxGames("acct").Single(g => g.TitleId == "42").AchTotal);

                cache.SaveXboxSnapshot("acct", snap);      // the residual's composition
                var pruned = cache.TryLoadXboxSnapshot("acct", "42");
                True(pruned is not null);
                Equal(1, pruned!.Defs.Count);              // the prune is REAL — the residual
                var row = cache.GetXboxGames("acct").Single(g => g.TitleId == "42");
                Equal(3, row.AchTotal);                    // ...but the high-water mark held
                True(XboxAchievementTotal.NeedsRefetch(
                    pruned.Defs.Count, row.AchTotal, pruned.IsComplete)); // recovery guaranteed
                return Task.CompletedTask;
            });
        }

        // (e) The warm memo is the behaviour this fix copies, and it must keep working: once a
        // title has merged successfully, a later earned-leg failure returns the PREVIOUS snapshot
        // with its unlocks — it has never published fabricated locks, which is precisely why the
        // cold path now refuses to either.
        var earnedCalls = 0;
        using (var h = new PathRoutedJsonHandler(path =>
               {
                   if (path.Contains("/x360/", StringComparison.OrdinalIgnoreCase))
                   {
                       return ++earnedCalls == 1
                           ? """
                             {"content":{"achievements":[
                               {"id":10,"name":"Kept 360","unlocked":true,
                                "timeUnlocked":"2023-11-14T22:13:20Z","gamerscore":100,
                                "description":"d","lockedDescription":"l","imageId":1}
                             ]},"code":200}
                             """
                           : """{"content":{},"code":503}""";
                   }
                   return path.Contains("/title/", StringComparison.OrdinalIgnoreCase)
                       ? fullDefsLocked
                       : """{"content":{"achievements":[]},"code":200}""";
               }))
        {
            var client = new OpenXblClient(new HttpClient(h), "not-a-real-key");
            var first = await client.GetAchievementsAsync("acct", "42");
            Equal(1, first.PlayerState.Values.Count(s => s.Unlocked));

            var second = await client.GetAchievementsAsync("acct", "42");
            Equal(2, second.Defs.Count);
            Equal(1, second.PlayerState.Values.Count(s => s.Unlocked));
            Equal(2, earnedCalls); // the warm branch really did re-request and really did fail
        }
    }

    // verify-xbox-cache finding 2, view-model leg: an all-legs-empty fetch that FAILS nothing
    // reaches the view model as a success (at the client layer it is indistinguishable from a
    // title with no achievements) — only the layer holding the cache can tell an outage from
    // data. Cached definitions veto the empty answer; the freshness stamp is withheld. The rule
    // is Core and behavioural; the pins prove the view model routes through it with the honest
    // inputs, the same shape as the NeedsRefetch check above.
    private static Task CheckXboxEmptyLiveAnswerVetoedByCacheAsync()
    {
        // An empty live answer against cached definitions is contradicted...
        True(XboxAchievementTotal.EmptyLiveContradicted(liveDefs: 0, cachedDefs: 12));
        // ...but with nothing cached it is data (a genuinely achievement-less title stays one)...
        True(!XboxAchievementTotal.EmptyLiveContradicted(liveDefs: 0, cachedDefs: 0));
        // ...and a non-empty live answer is never vetoed, short or full: short lists are the
        // truncation/defs_complete machinery's concern, not this rule's.
        True(!XboxAchievementTotal.EmptyLiveContradicted(liveDefs: 12, cachedDefs: 12));
        True(!XboxAchievementTotal.EmptyLiveContradicted(liveDefs: 5, cachedDefs: 12));

        var xboxVm = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "ViewModels", "XboxViewModel.cs"));
        True(xboxVm.Contains("XboxAchievementTotal.EmptyLiveContradicted(", StringComparison.Ordinal));
        True(xboxVm.Contains("snapshot.Defs.Count, cached.Defs.Count", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    // verify-xbox-cache finding 3 (30 July 2026, CONFIRMED medium — 0.48.33): defs_complete
    // records whether the last SAVE was readable in full, but NeedsRefetch read it as "the
    // cached list is short". A degraded save prunes nothing, so the store frequently still held
    // the full prior list while the flag said 0 — and because only a clean response writes 1, a
    // permanently-degraded title paid a metered OpenXBL request on EVERY open, forever. The
    // WRITE cannot change (the flag suppresses three constructed false-100% celebrations via
    // XboxUnlockCompletion and arms the '+' marker), so the CONSUMER throttles the flag-only
    // reason to once per title per process. The count reason is never throttled: title history
    // knowing more than the cache holds is always worth a request.
    private static Task CheckXboxDegradedRefetchThrottledAsync()
    {
        // First encounter this session: the 0.48.22 behaviour, unchanged.
        True(XboxAchievementTotal.NeedsRefetch(cachedDefs: 30, rowTotal: 30, cachedComplete: false));
        // Second encounter: the flag-only reason is spent — serve the cache.
        True(!XboxAchievementTotal.NeedsRefetch(30, 30, cachedComplete: false, retriedThisSession: true));
        // The count reason survives the throttle in every flag state...
        True(XboxAchievementTotal.NeedsRefetch(30, 50, cachedComplete: false, retriedThisSession: true));
        True(XboxAchievementTotal.NeedsRefetch(30, 50, cachedComplete: true, retriedThisSession: true));
        // ...and a complete cache is still served without a request.
        True(!XboxAchievementTotal.NeedsRefetch(50, 50, cachedComplete: true, retriedThisSession: true));

        // The view model must feed the throttle its own session memo, and mark it only when the
        // flag (not the count) is what triggered the fetch.
        var xboxVm = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "ViewModels", "XboxViewModel.cs"));
        True(xboxVm.Contains("_degradedRefetchedTitles.Contains(game.TitleId)", StringComparison.Ordinal));
        True(xboxVm.Contains("if (!snapshot.IsComplete) _degradedRefetchedTitles.Add(game.TitleId);",
            StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    // The cross-cutting root findings 2 and 3 share: LoadAchievementsAsync assigned the row's
    // unlocked count RAW while OnStateRefreshed merges with Math.Max under a comment stating the
    // rule (CR-10) — so a degraded response's fewer rendered rows dragged a healthy row's count
    // backwards in-session. Both SetCounts call sites must obey the monotonic rule; the DB
    // already does (ach_unlocked is MAX-merged).
    private static Task CheckXboxLoadPathRowMonotonicAsync()
    {
        var xboxVm = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "ViewModels", "XboxViewModel.cs"));
        // The load path (the one raw caller until 0.48.33)...
        True(xboxVm.Contains("game.SetCounts(Math.Max(UnlockedCount, game.AchievementUnlocked),",
            StringComparison.Ordinal));
        // ...and the watcher path (the rule's original home) both merge monotonically.
        True(xboxVm.Contains("row?.SetCounts(Math.Max(unlocked, row.AchievementUnlocked),",
            StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    // CR-17 (audit 2026-07 finding #6): MainViewModel.OpenSettings reloads AppSettings (a FRESH
    // instance — AppSettings is a class and SettingsStore.Load never mutates in place) and opens a
    // NEW CacheDb, then re-pushes both into every consumer... except Stats, whose Configure was
    // called once at startup. StatsViewModel therefore read the startup objects for the rest of the
    // session, and because RefreshAsync re-runs on every visit to the tab, re-selecting it
    // reproduced the stale numbers rather than clearing them.
    private static async Task CheckStatsFollowsReloadedSettingsAsync()
    {
        await WithCacheAsync(async cache =>
        {
            const string xuid = "2533274800000001";
            cache.UpsertXboxGames(xuid, [new XboxGame("1234", "Xbox Game", null, null, 5, 10, 100, 200)]);

            var stats = new StatsViewModel();

            // Startup settings: no Xbox account, so the Xbox leg is not queried at all.
            stats.Configure(new AppSettings(), cache);
            await stats.RefreshAsync();
            True(!stats.TotalRows.Any(r => r.Name == "Xbox"));

            // The owner connects Xbox in Settings. OpenSettings hands every consumer a NEW
            // AppSettings instance; Stats must be re-pointed at it like everyone else. Since
            // 0.48.30 the re-configure fires its own repaint — await THAT task, because a manual
            // RefreshAsync here would early-return on the loading guard and race the disposal.
            stats.Configure(new AppSettings { XboxXuid = xuid }, cache);
            await stats.ReconfigureRefresh!;
            True(stats.TotalRows.Any(r => r.Name == "Xbox"));
        });

        // ...and the re-push must actually be wired into OpenSettings. Configure working in
        // isolation is exactly what made this defect invisible: the unit was correct and simply
        // never called again.
        var mainVm = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "ViewModels", "MainViewModel.cs"));
        // 0.54.55: the reload reads once into `reloaded` and assigns it on the full path; the
        // app-only path re-points Stats through AdoptAppOnlySettings instead.
        var openSettings = mainVm[mainVm.IndexOf("_settings = reloaded;", StringComparison.Ordinal)..];
        True(openSettings.IndexOf("Stats.Configure(_settings, _cache);", StringComparison.Ordinal) >= 0);
        var adopt = mainVm[mainVm.IndexOf("private void AdoptAppOnlySettings(AppSettings settings)", StringComparison.Ordinal)..];
        True(adopt.IndexOf("Stats.Configure(_settings, cache);", StringComparison.Ordinal) >= 0);
    }

    // verify-settings-stats finding 1 (30 July 2026, CONFIRMED medium — 0.48.30): 0.48.21
    // re-pointed Stats at the reloaded settings and cache, but nothing RE-RAN it, so when the
    // Stats tab was the selected tab during the Settings round trip the visible numbers stayed
    // stale — exactly the scenario the candidate was written for. Configure now repaints on a
    // RE-configure (the startup call keeps its do-nothing shape; the first tab visit refreshes).
    // This check MEASURES the trigger instead of pinning source text: OpenSettings calls
    // Configure and only Configure (pinned by the check above), so Configure itself repainting is
    // the composed guarantee.
    private static async Task CheckStatsReconfigureRepaintsAsync()
    {
        await WithCacheAsync(async cache =>
        {
            const string xuid = "2533274800000001";
            cache.UpsertXboxGames(xuid, [new XboxGame("1234", "Xbox Game", null, null, 5, 10, 100, 200)]);

            var stats = new StatsViewModel();
            stats.Configure(new AppSettings(), cache);
            await stats.RefreshAsync(); // the first tab visit
            True(!stats.TotalRows.Any(r => r.Name == "Xbox"));

            // The owner connects Xbox in Settings while the Stats tab is selected. OpenSettings
            // hands Stats the new objects through Configure alone — so Configure must repaint.
            // ReconfigureRefresh is awaited rather than polling the collection: the poll would
            // race the refresh's completion and the cache disposal below.
            stats.Configure(new AppSettings { XboxXuid = xuid }, cache);
            await stats.ReconfigureRefresh!;
            True(stats.TotalRows.Any(r => r.Name == "Xbox"));

            // The disconnect direction — the review's scenario in reverse: the row must leave
            // without a manual refresh too, not linger as a stale account.
            stats.Configure(new AppSettings(), cache);
            await stats.ReconfigureRefresh!;
            True(!stats.TotalRows.Any(r => r.Name == "Xbox"));
        });
    }

    private static async Task CheckPsnStaleActivityNeverRegressesRowAsync()
    {
        await WithCacheAsync(cache =>
        {
            const string account = "account-a";
            const string id = "NPWR00001_00";
            static PsnGame Page(long updatedUnix, int progress, int earnedBronze) => new(
                id, "trophy2", "Game A", null, "PS5",
                DateTimeOffset.FromUnixTimeSeconds(updatedUnix), progress,
                new PsnTrophyCounts(earnedBronze, 0, 0, 0), new PsnTrophyCounts(60, 0, 0, 0));

            // Sony's activity summary reports the title at T2 with 47 bronze.
            cache.UpsertPsnGames(account, [Page(2_000_000, progress: 80, earnedBronze: 47)]);

            // The next poll returns an eventually-consistent older view of the same title. The
            // watcher writes it unconditionally; nothing above the cache can stop it.
            cache.UpsertPsnGames(account, [Page(1_000_000, progress: 78, earnedBronze: 46)]);

            var stored = cache.GetPsnGames(account).First(g => g.NpCommunicationId == id);
            Equal(2_000_000, stored.LastUpdated?.ToUnixTimeSeconds() ?? 0); // and so keeps its sort position
            Equal(47, stored.Earned.Total);
            Equal(80, stored.ProgressPercent);

            // Genuine progress must still land, or the guard would be a freeze rather than a floor.
            cache.UpsertPsnGames(account, [Page(3_000_000, progress: 82, earnedBronze: 48)]);
            var advanced = cache.GetPsnGames(account).First(g => g.NpCommunicationId == id);
            Equal(3_000_000, advanced.LastUpdated?.ToUnixTimeSeconds() ?? 0);
            Equal(48, advanced.Earned.Total);
            Equal(82, advanced.ProgressPercent);

            return Task.CompletedTask;
        });
    }

    private static async Task CheckPsnActivityRefreshAsync()
    {
        await WithCacheAsync(async cache =>
        {
            static PsnGame Title(string id, string name, long updatedUnix, int earnedBronze) => new(
                id, "trophy2", name, null, "PS5",
                DateTimeOffset.FromUnixTimeSeconds(updatedUnix), 10,
                new PsnTrophyCounts(earnedBronze, 0, 0, 0), new PsnTrophyCounts(10, 0, 0, 0));

            await using var psn = new PsnViewModel();
            await psn.InitializeAsync(new AppSettings { PsnAccountId = "account-a" }, cache);

            // Initial page: B has the newest trophy activity.
            psn.OnTitlesRefreshed([
                Title("NPWR00001_00", "Game A", 1_000_000, earnedBronze: 1),
                Title("NPWR00002_00", "Game B", 2_000_000, earnedBronze: 1),
            ]);
            var rowA = psn.Games.First(g => g.NpCommunicationId == "NPWR00001_00");
            Equal(1_000_000, rowA.LastPlayedUnix);

            // Fresh activity on A must advance its row past B and persist to the cache.
            psn.OnTitlesRefreshed([Title("NPWR00001_00", "Game A", 3_000_000, earnedBronze: 2)]);
            Equal(3_000_000, rowA.LastPlayedUnix);
            psn.GamesView.Refresh();
            Equal("NPWR00001_00",
                psn.GamesView.Cast<PsnGameItemViewModel>().First().NpCommunicationId);
            var persisted = cache.GetPsnGames("account-a")
                .First(g => g.NpCommunicationId == "NPWR00001_00");
            Equal(3_000_000, persisted.LastUpdated?.ToUnixTimeSeconds() ?? 0);
            Equal(2, persisted.Earned.Total);

            // A stale page must never move the row or the cache backwards.
            psn.OnTitlesRefreshed([Title("NPWR00001_00", "Game A", 1_000_000, earnedBronze: 1)]);
            Equal(3_000_000, rowA.LastPlayedUnix);
            Equal(3_000_000, cache.GetPsnGames("account-a")
                .First(g => g.NpCommunicationId == "NPWR00001_00")
                .LastUpdated?.ToUnixTimeSeconds() ?? 0);

            // Wiring: the timestamp must be a live-sorting property — a SortDescription alone
            // only orders at refresh time, which is exactly the M-11 defect.
            var source = File.ReadAllText(Path.Combine(
                FindRepositoryRoot(), "src", "AchievementTracker.App", "ViewModels", "PsnViewModel.cs"));
            True(source.Contains(
                "LiveSortingProperties.Add(nameof(PsnGameItemViewModel.LastPlayedUnix))",
                StringComparison.Ordinal));
        });
    }

    // Owner request (25 July 2026): the Settings tabs show only short setting names —
    // every explanation lives behind a "?" help glyph's tooltip (owner-chosen over
    // label-hover), tab intros are one line that KEEPS the clickable connection links
    // (links cannot live inside a tooltip), and the trim applies across all four tabs.
    private static Task CheckSettingsHelpGlyphsAsync()
    {
        var xaml = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "Views", "SettingsPanel.xaml"));

        // The glyph style exists, tooltips wrap, and the glyphs are used throughout.
        True(xaml.Contains("x:Key=\"HelpGlyph\"", StringComparison.Ordinal));
        // Since 0.54.29 the wrap derives from the app-wide themed tooltip style.
        True(xaml.Contains(
            "<Style TargetType=\"ToolTip\" BasedOn=\"{StaticResource {x:Type ToolTip}}\">",
            StringComparison.Ordinal));
        var glyphUses = xaml.Split("Style=\"{StaticResource HelpGlyph}\"").Length - 1;
        True(glyphUses >= 18);

        // The old always-visible explanation pattern is gone: no checkbox carries an
        // em-dash prose Run any more (the exact clutter the owner asked to remove).
        True(!xaml.Contains("<Run Text=\" — ", StringComparison.Ordinal));

        // The connection links survived the intro trim on every platform tab.
        foreach (var link in new[]
        {
            "steamcommunity.com/dev/apikey",
            "steamcommunity.com/my/edit/settings",
            "https://xbl.io",
            "https://www.playstation.com",
            "ca.account.sony.com/api/v1/ssocookie",
        })
        {
            True(xaml.Contains(link, StringComparison.Ordinal));
        }
        return Task.CompletedTask;
    }

    /// <summary>Fixture returning fixed JSON with an optional X-RateLimit-Remaining header.</summary>
    private sealed class RateLimitJsonHandler(string json, string? remaining,
        HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(status)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
            if (remaining is not null)
                response.Headers.Add("X-RateLimit-Remaining", remaining);
            return Task.FromResult(response);
        }
    }

    // Owner request (25 July 2026): keep an eye on the OpenXBL hourly balance. Every
    // response carries X-RateLimit-Remaining (their documented header), so the app
    // records it with zero extra traffic and shows it in the Xbox sync-age tooltip
    // plus a Settings fallback beside the API key. The client-side token bucket is
    // untouched — this is observation, not pacing.
    private static async Task CheckXboxRateLimitDisplayAsync()
    {
        XboxRateLimit.Reset();
        try
        {
            const string profileJson =
                """{"profileUsers":[{"id":"123","settings":[{"id":"Gamertag","value":"Player"},{"id":"Gamerscore","value":"100"}]}]}""";

            // A successful response records the balance.
            var client = new OpenXblClient(
                new HttpClient(new RateLimitJsonHandler(profileJson, "87")), "not-a-real-key");
            await client.GetAccountAsync();
            Equal(87, XboxRateLimit.Latest?.Remaining);

            // A response without the header keeps the previous observation.
            var bare = new OpenXblClient(
                new HttpClient(new RateLimitJsonHandler(profileJson, null)), "not-a-real-key");
            await bare.GetAccountAsync();
            Equal(87, XboxRateLimit.Latest?.Remaining);

            // An exhausted key still records: the 429 itself says 0 remain.
            var limited = new OpenXblClient(
                new HttpClient(new RateLimitJsonHandler("""{"error":"limit"}""", "0",
                    HttpStatusCode.TooManyRequests)), "not-a-real-key");
            try { await limited.GetAccountAsync(); }
            catch (XboxApiException) { }
            Equal(0, XboxRateLimit.Latest?.Remaining);

            // The Xbox sync tooltip carries the balance line only when one exists.
            XboxRateLimit.Record(87, DateTimeOffset.FromUnixTimeSeconds(1_700_000_000));
            await using (var xbox = new XboxViewModel())
            {
                xbox.UpdateRefreshText();
                True(xbox.LastRefreshToolTip.Contains(
                    "OpenXBL API calls left this hour: 87", StringComparison.Ordinal));
                XboxRateLimit.Reset();
                xbox.UpdateRefreshText();
                True(!xbox.LastRefreshToolTip.Contains("OpenXBL", StringComparison.Ordinal));
            }

            // Settings fallback: the text sits beside the API key and names both states.
            var root = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
            var xaml = File.ReadAllText(Path.Combine(root, "Views", "SettingsPanel.xaml"));
            True(xaml.Contains("x:Name=\"XboxRateLimitText\"", StringComparison.Ordinal));
            var code = File.ReadAllText(Path.Combine(root, "Views", "SettingsPanel.xaml.cs"));
            True(code.Contains("OpenXBL API calls left this hour:", StringComparison.Ordinal));
            True(code.Contains("shown after the app's first Xbox request", StringComparison.Ordinal));
        }
        finally
        {
            XboxRateLimit.Reset(); // never leak an observation into other checks
        }
    }

    // Owner request (25 July 2026): a "Latest unlocks" block on the Stats tab beside
    // Rarest unlocks — the newest 10 dated unlocks, merged newest-first across the
    // platforms in scope (single platform = that platform's newest 10) — and the
    // monthly chart moved to its own full-width bottom row so it reads larger.
    private static async Task CheckStatsLatestUnlocksAsync()
    {
        await WithCacheAsync(async cache =>
        {
            var t0 = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);

            // Steam: 12 dated unlocks (minutes apart) to prove the 10-row cap.
            cache.UpsertOwnedGames("steam-acct", [new OwnedGame(42, "Steam Game", 0, null)]);
            var defs = new List<AchievementDef>();
            var state = new Dictionary<string, PlayerAchievement>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < 12; i++)
            {
                defs.Add(new($"a{i}", $"Ach {i}", "", false, "", ""));
                state[$"a{i}"] = new($"a{i}", true, t0.AddMinutes(i), null, null);
            }
            cache.SaveSnapshot("steam-acct", new GameAchievementSnapshot(42, defs, state,
                new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase), t0));

            // Xbox: one unlock newer than every Steam one.
            cache.UpsertXboxGames("xuid", [new XboxGame("title1", "Xbox Game", null, null, 1, 10, 100, 1000)]);
            var xstate = new XboxAchievementState("1", "scid", "achieved", t0.AddHours(5), null, null);
            cache.SaveXboxSnapshot("xuid", new XboxSnapshot("title1",
                [new XboxAchievementDef("1", "scid", "Xbox Newest", "", "", false, "", 100, 2.5)],
                new Dictionary<string, XboxAchievementState> { [xstate.Key] = xstate }, t0));

            // "All platforms": one merged newest-first list, capped at LatestCount.
            var stats = new StatsViewModel();
            stats.Configure(new AppSettings { SteamId64 = "steam-acct", XboxXuid = "xuid" }, cache);
            await stats.RefreshAsync();
            Equal(StatsOverview.LatestCount, stats.LatestUnlocks.Count);
            Equal("Xbox Newest", stats.LatestUnlocks[0].Name);
            Equal("Ach 11", stats.LatestUnlocks[1].Name);
            True(stats.LatestUnlocks.Zip(stats.LatestUnlocks.Skip(1))
                .All(pair => pair.First.UnlockedAt >= pair.Second.UnlockedAt));

            // A single-platform filter narrows the list to that platform. The filter
            // is set before Configure so its fire-and-forget refresh no-ops and the
            // awaited refresh below is the only one that runs (determinism).
            var xboxOnly = new StatsViewModel { SelectedPlatformFilter = "Xbox" };
            xboxOnly.Configure(new AppSettings { SteamId64 = "steam-acct", XboxXuid = "xuid" }, cache);
            await xboxOnly.RefreshAsync();
            Equal(1, xboxOnly.LatestUnlocks.Count);
            Equal("Xbox Newest", xboxOnly.LatestUnlocks[0].Name);

            // UIX-13 (0.55.126): the filter changed WHILE a refresh runs is not dropped: the
            // refresh runs again for the new scope, inside the task the caller awaits.
            var running = stats.RefreshAsync();
            stats.SelectedPlatformFilter = "Xbox";
            await running;
            Equal(1, stats.LatestUnlocks.Count);
            Equal("Xbox Newest", stats.LatestUnlocks[0].Name);
            // And back, the same way.
            running = stats.RefreshAsync();
            stats.SelectedPlatformFilter = "All platforms";
            await stats.RefreshAsync();   // a call mid-run returns the running task
            Equal(StatsOverview.LatestCount, stats.LatestUnlocks.Count);
            await running;
        });

        // Wiring: the block binds the new collection, and the chart spans both
        // columns on its own full-width row.
        var xaml = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "MainWindow.xaml"));
        True(xaml.Contains("Text=\"Latest unlocks\"", StringComparison.Ordinal));
        True(xaml.Contains("{Binding Stats.LatestUnlocks}", StringComparison.Ordinal));
        var chart = xaml.IndexOf("Unlocks over time", StringComparison.Ordinal);
        True(chart >= 0 && xaml.IndexOf("Grid.ColumnSpan=\"2\"", chart, StringComparison.Ordinal) > 0);

        // The legend appears only under "All platforms" (owner report, 25 July 2026:
        // a single-platform chart showed the other platforms' colour swatches).
        var legendStyle = xaml.IndexOf(
            "<DataTrigger Binding=\"{Binding Stats.SelectedPlatformFilter}\" Value=\"All platforms\">",
            StringComparison.Ordinal);
        True(legendStyle >= 0);
        True(xaml.LastIndexOf("<Setter Property=\"Visibility\" Value=\"Collapsed\" />",
            legendStyle, StringComparison.Ordinal) >= 0);
    }

    // Owner request (25 July 2026): the PlayStation top-bar hover shows the account
    // trophy level and platinum count only (the full tier counts live in Stats), and
    // the Stats account line carries "Level N (P%)". Level comes from the trophy
    // summary the app already fetches; it refreshes once per library Sync (the Xbox
    // account-summary precedent) and persists so a restart shows it immediately.
    private static async Task CheckPsnTrophyLevelDisplayAsync()
    {
        // Hover composition: all four level/count states.
        await using (var psn = new PsnViewModel())
        {
            Equal("Trophies earned: Sync to update", psn.AccountSummaryText);
            psn.EarnedTrophies = new PsnTrophyCounts(5207, 1534, 878, 133);
            Equal("P 133 · G 878 · S 1,534 · B 5,207", psn.AccountSummaryText);
            psn.TrophyLevel = 468;
            Equal("Level 468 · P 133", psn.AccountSummaryText);
            psn.EarnedTrophies = null;
            Equal("Level 468", psn.AccountSummaryText);
        }

        // The two settings fields round-trip.
        var json = JsonSerializer.Serialize(new AppSettings
        {
            PsnTrophyLevel = 468,
            PsnTrophyLevelProgress = 96,
        });
        var restored = JsonSerializer.Deserialize<AppSettings>(json)!;
        Equal(468, restored.PsnTrophyLevel);
        Equal(96, restored.PsnTrophyLevelProgress);

        // Wiring: the library load refreshes the summary, Test & Save persists the
        // level, and the Stats PSN account line composes "Level N (P%)".
        var root = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        var psnVm = File.ReadAllText(Path.Combine(root, "ViewModels", "PsnViewModel.cs"));
        True(psnVm.Contains("await RefreshAccountSummaryAsync(operation.Token);", StringComparison.Ordinal));
        var settingsView = File.ReadAllText(Path.Combine(root, "Views", "SettingsPanel.xaml.cs"));
        True(settingsView.Contains("_settings.PsnTrophyLevel = account?.TrophyLevel;", StringComparison.Ordinal));
        var statsVm = File.ReadAllText(Path.Combine(root, "ViewModels", "StatsViewModel.cs"));
        True(statsVm.Contains("$\" · Level {lvl:N0}\"", StringComparison.Ordinal));
        // Item-48 triage (14 Aug 2026): this pin's first OR-arm used to be "($pct}%)" — a
        // typo'd needle that matches NOTHING, so the assertion silently rested on the arm
        // below. The dead arm is deleted rather than "fixed": one honest needle.
        True(statsVm.Contains("({pct}%)", StringComparison.Ordinal));
    }

    // Owner-reported bug (26 July 2026, 0.48.6): launching Idle Slayer produced a
    // "NOW PLAYING / App 1353300" toast with a blank icon. Configure() starts each
    // platform watcher BEFORE its LoadLibraryAsync, so a game already running at app
    // start is announced while the in-memory library list is still empty. Steam
    // presence is ONLY a numeric app id — Xbox and PlayStation presence payloads carry
    // the title name — so Steam alone lost the name, and all three lost the icon. The
    // post-load recompute repairs the banner but never the toast: the session gate
    // correctly refuses to fire twice. The cure is a cache rung on the lookup.
    private static Task CheckNowPlayingCacheFallbackAsync()
    {
        var dir = Path.Combine(
            Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "cache.db");
        Directory.CreateDirectory(dir);
        try
        {
            var cache = new CacheDb(path);
            cache.UpsertOwnedGames("steam-a", [
                new OwnedGame(1353300, "Idle Slayer", 42, "icon-hash-a"),
                new OwnedGame(400, "Portal", 7, null)]);
            cache.UpsertOwnedGames("steam-b", [new OwnedGame(1353300, "Other account", 1, "hash-b")]);

            // The rung the Steam toast needs: name AND icon for a game the list
            // has not loaded yet. Without it the toast says "App 1353300".
            var running = cache.GetOwnedGame("steam-a", 1353300);
            True(running is not null);
            Equal("Idle Slayer", running!.Name);
            True(running.IconUrl is not null &&
                 running.IconUrl.Contains("1353300/icon-hash-a.jpg", StringComparison.Ordinal));

            // Account-scoped: another account's row must never answer for this one.
            Equal("Other account", cache.GetOwnedGame("steam-b", 1353300)!.Name);
            True(cache.GetOwnedGame("steam-c", 1353300) is null);

            // A genuinely unknown app stays null so the caller keeps its "App {id}"
            // last resort, and an artless row reports no icon rather than a broken URL.
            True(cache.GetOwnedGame("steam-a", 999999) is null);
            True(cache.GetOwnedGame("steam-a", 400)!.IconUrl is null);

            // Xbox needs only the icon rung — its presence payload carries the name.
            cache.UpsertXboxGames("xuid-a", [
                new XboxGame("111", "Forza", "https://example.test/forza.png", null, 1, 2, 10, 20),
                new XboxGame("222", "Artless", null, null, 0, 0, 0, 0)]);
            Equal("https://example.test/forza.png", cache.GetXboxTitleIconUrl("xuid-a", "111"));
            True(cache.GetXboxTitleIconUrl("xuid-a", "222") is null);   // no artwork stored
            True(cache.GetXboxTitleIconUrl("xuid-a", "333") is null);   // unknown title
            True(cache.GetXboxTitleIconUrl("xuid-b", "111") is null);   // account-scoped

            // The wiring that makes the rungs reachable: both view models must consult
            // the cache when the in-memory row is missing, and pass the resolved values
            // to the toast rather than re-deriving them from the (absent) row.
            var root = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
            var mainVm = File.ReadAllText(Path.Combine(root, "ViewModels", "MainViewModel.cs"));
            True(mainVm.Contains("_cache.GetOwnedGame(account, id)", StringComparison.Ordinal));
            // 0.52.2 added the store rung between the cache and the last-resort id.
            True(mainVm.Contains(
                "row?.Name ?? cached?.Name ?? storeKnown?.Name ?? $\"App {id}\"",
                StringComparison.Ordinal));
            True(mainVm.Contains("row?.IconUrl ?? cached?.IconUrl", StringComparison.Ordinal));
            True(mainVm.Contains("NowPlayingToastPresenter(name, \"Steam\",", StringComparison.Ordinal));
            var xboxVm = File.ReadAllText(Path.Combine(root, "ViewModels", "XboxViewModel.cs"));
            True(xboxVm.Contains("_cache.GetXboxTitleIconUrl(xuid, titleId)", StringComparison.Ordinal));
            True(xboxVm.Contains("row?.IconUrl ?? (_cache is not null", StringComparison.Ordinal));
        }
        finally
        {
            DeleteCheckDirectory(dir);
        }
        return Task.CompletedTask;
    }

    // Owner request (25 July 2026): a toast when a game is registered as playing —
    // on ANY detection including the first after app launch (owner decision), silent
    // (the unlock ping stays an unlock-only signal), once per play session (presence
    // re-polls and library-reload re-announcements must not re-toast), and clicking
    // it opens the app (even from minimized) at the running game on its platform tab.
    private static async Task CheckNowPlayingToastAsync()
    {
        // The session gate that makes "once per session" true on every platform.
        var gate = new NowPlayingToastGate();
        True(gate.ShouldToast("game-a"));   // first detection (incl. at app launch)
        True(!gate.ShouldToast("game-a"));  // same session re-poll stays silent
        True(!gate.ShouldToast("GAME-A"));  // service casing change is the same session
        True(gate.ShouldToast("game-b"));   // switching games toasts the new one
        True(!gate.ShouldToast(null));      // nothing playing never toasts...
        True(gate.ShouldToast("game-b"));   // ...and re-arms the same game's next session
        gate.Reset();
        True(gate.ShouldToast("game-b"));   // reconfigure counts as a fresh session
        True(!gate.ShouldToast(" "));       // blank keys never toast

        // The setting defaults on and round-trips off.
        True(new AppSettings().ShowNowPlayingToast);
        var json = JsonSerializer.Serialize(new AppSettings { ShowNowPlayingToast = false });
        True(!JsonSerializer.Deserialize<AppSettings>(json)!.ShowNowPlayingToast);

        // End-to-end through a real view model: presence drives the presenter seam
        // exactly once per session, with the switch/gap/reconfigure transitions.
        var toasts = new List<string>();
        await using (var xbox = new XboxViewModel())
        {
            xbox.NowPlayingToastPresenter = (name, _, _, _) => toasts.Add(name);
            XboxPresence Playing(string id, string name) =>
                new(true, [new XboxActiveTitle(id, name, "Scarlett")]);

            xbox.OnPresenceChanged(Playing("title-a", "Game A")); // first detection toasts
            xbox.OnPresenceChanged(Playing("title-a", "Game A")); // re-poll stays silent
            Equal(1, toasts.Count);
            Equal("Game A", toasts[0]);
            xbox.OnPresenceChanged(Playing("title-b", "Game B")); // switching toasts
            Equal(2, toasts.Count);
            xbox.OnPresenceChanged(new XboxPresence(true, []));   // gap re-arms
            xbox.OnPresenceChanged(Playing("title-b", "Game B"));
            Equal(3, toasts.Count);
        }

        // Wiring: all three platforms bind the seam to the real toast and gate it;
        // the toast itself is silent (no ping, no unlock-style raise) and its click
        // invokes the open action; MainWindow activates, selects the platform tab,
        // and shows the running game; Settings persists the checkbox; the
        // notification-preferences seam applies the enable flag.
        var root = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        foreach (var vm in new[] { "MainViewModel.cs", "XboxViewModel.cs", "PsnViewModel.cs" })
        {
            var vmSource = File.ReadAllText(Path.Combine(root, "ViewModels", vm));
            True(vmSource.Contains("_nowPlayingGate.ShouldToast(", StringComparison.Ordinal));
            True(vmSource.Contains("= Views.NotificationWindow.ShowNowPlaying;", StringComparison.Ordinal));
        }
        var toast = File.ReadAllText(Path.Combine(root, "Views", "NotificationWindow.xaml.cs"));
        var showNowPlaying = toast.IndexOf("public static void ShowNowPlaying", StringComparison.Ordinal);
        var nextMember = toast.IndexOf("public static void", showNowPlaying + 1, StringComparison.Ordinal);
        True(showNowPlaying >= 0 && nextMember > showNowPlaying);
        var body = toast[showNowPlaying..nextMember];
        True(!body.Contains("UnlockSound.Play", StringComparison.Ordinal));
        True(!body.Contains("UnlockWindowRaise.Raise", StringComparison.Ordinal));
        True(toast.Contains("_openGame?.Invoke();", StringComparison.Ordinal));
        var mainWindow = File.ReadAllText(Path.Combine(root, "MainWindow.xaml.cs"));
        // Sweep 2026-08 P3 (0.52.58): "Activate();" also appears in the recap-toast and
        // content-batch-toast handlers, so deleting it from OpenRunningGame — the method
        // this pin pair describes — left the toast handlers holding the pin green while
        // the now-playing click restored the window without fronting or focusing it.
        // Slice the method, the same technique the ShowNowPlaying assertions above use.
        var openRunning = mainWindow.IndexOf(
            "private void OpenRunningGame(", StringComparison.Ordinal);
        True(openRunning >= 0);
        var openActivate = mainWindow.IndexOf(
            "Activate();", openRunning, StringComparison.Ordinal);
        True(openActivate >= 0 && openActivate - openRunning < 500);
        var openTabSelect = mainWindow.IndexOf(
            "PlatformTabs.SelectedItem = platformTab;", openRunning, StringComparison.Ordinal);
        True(openTabSelect >= 0 && openTabSelect - openRunning < 500);
        var settingsView = File.ReadAllText(Path.Combine(root, "Views", "SettingsPanel.xaml.cs"));
        True(settingsView.Contains("_settings.ShowNowPlayingToast = NowPlayingToastBox.IsChecked == true;", StringComparison.Ordinal));
        var mainVm = File.ReadAllText(Path.Combine(root, "ViewModels", "MainViewModel.cs"));
        True(mainVm.Contains("SetNowPlayingEnabled(_settings.ShowNowPlayingToast)", StringComparison.Ordinal));
    }

    // Owner rework of 0.43.1 (25 July 2026, failed testing): playing TimeSplitters:
    // Future Perfect on PS5 left the game mid-list because the activity re-sort is
    // trophy-driven — Sony's lastUpdated advances only on trophy earns, never on play.
    // Presence must bump the playing game's row like Xbox/Steam do: resolved through
    // FindActivePresenceGame (Sony presence reports CUSA/PPSA title ids that never
    // match NPWR library ids, so name+platform matching does the work — the owner's
    // library holds same-name PS5 and PS4 rows of the same game), monotonic, and
    // session-only (Sony's activity value stays authoritative in the cache).
    private static async Task CheckPsnPresenceResortAsync()
    {
        await WithCacheAsync(async cache =>
        {
            static PsnGame Title(string id, string name, string platform, long updatedUnix) => new(
                id, "trophy2", name, null, platform,
                DateTimeOffset.FromUnixTimeSeconds(updatedUnix), 10,
                new PsnTrophyCounts(1, 0, 0, 0), new PsnTrophyCounts(10, 0, 0, 0));

            await using var psn = new PsnViewModel();
            psn.NowPlayingToastPresenter = static (_, _, _, _) => { };
            await psn.InitializeAsync(new AppSettings { PsnAccountId = "account-a" }, cache);
            psn.OnTitlesRefreshed([
                Title("NPWR00001_00", "TimeSplitters: Future Perfect", "PS5", 1_000_000),
                Title("NPWR00002_00", "TimeSplitters: Future Perfect", "PS4", 1_500_000),
                Title("NPWR00003_00", "Other Game", "PS5", 2_000_000),
            ]);
            var ps5Row = psn.Games.First(g => g.NpCommunicationId == "NPWR00001_00");
            var ps4Row = psn.Games.First(g => g.NpCommunicationId == "NPWR00002_00");

            // Playing the PS5 version: its row rises past everything; the same-name
            // PS4 row must not move (platform disambiguation).
            psn.PresenceNow = static () => DateTimeOffset.FromUnixTimeSeconds(3_000_000);
            psn.OnPresenceChanged(new PsnPresence(
                true, "PS5", "PPSA01234_00", "TimeSplitters: Future Perfect", null));
            Equal(3_000_000, ps5Row.LastPlayedUnix);
            Equal(1_500_000, ps4Row.LastPlayedUnix);
            psn.GamesView.Refresh();
            Equal("NPWR00001_00",
                psn.GamesView.Cast<PsnGameItemViewModel>().First().NpCommunicationId);

            // A stale presence report must never move the row backwards.
            psn.PresenceNow = static () => DateTimeOffset.FromUnixTimeSeconds(500_000);
            psn.OnPresenceChanged(new PsnPresence(
                true, "PS5", "PPSA01234_00", "TimeSplitters: Future Perfect", null));
            Equal(3_000_000, ps5Row.LastPlayedUnix);

            // Session-only by design: the cached activity value stays Sony's own.
            Equal(1_000_000, cache.GetPsnGames("account-a")
                .First(g => g.NpCommunicationId == "NPWR00001_00")
                .LastUpdated?.ToUnixTimeSeconds() ?? 0);
        });
    }

    // Owner request (25 July 2026): any game being played moves to the top of its
    // platform's list automatically. For Xbox that means every presence report advances
    // the active title's row timestamp (monotonically — a stale observation must never
    // move a row backwards), live sorting re-orders the library in-session, and a newly
    // active title touches the cached row once so the order survives a restart before
    // the next title-history sync.
    private static async Task CheckXboxPresenceResortAsync()
    {
        await WithCacheAsync(async cache =>
        {
            static XboxGame Game(string id, string name, long playedUnix) => new(
                id, name, null, DateTimeOffset.FromUnixTimeSeconds(playedUnix),
                AchUnlocked: 1, AchTotal: 10, ScoreEarned: 15, ScoreTotal: 1000);

            var gameA = Game("TITLE-A", "Game A", 1_000_000);
            var gameB = Game("TITLE-B", "Game B", 2_000_000);
            cache.UpsertXboxGames("xuid-a", [gameA, gameB]);

            // XboxXuid alone leaves the VM unconfigured (no key -> no client/watcher),
            // which is exactly what a deterministic check needs.
            await using var xbox = new XboxViewModel();
            xbox.NowPlayingToastPresenter = static (_, _, _, _) => { };
            await xbox.InitializeAsync(new AppSettings { XboxXuid = "xuid-a" }, cache);
            xbox.Games.Add(new XboxGameItemViewModel(gameA));
            xbox.Games.Add(new XboxGameItemViewModel(gameB));
            var rowA = xbox.Games.First(g => g.TitleId == "TITLE-A");

            // Playing A must advance its row past B and touch the cached row.
            xbox.PresenceNow = static () => DateTimeOffset.FromUnixTimeSeconds(3_000_000);
            xbox.OnPresenceChanged(new XboxPresence(true,
                [new XboxActiveTitle("TITLE-A", "Game A", "Xbox360")]));
            Equal(3_000_000, rowA.LastPlayedUnix);
            xbox.GamesView.Refresh();
            Equal("TITLE-A",
                xbox.GamesView.Cast<XboxGameItemViewModel>().First().TitleId);
            Equal(3_000_000, cache.GetXboxGames("xuid-a")
                .First(g => g.TitleId == "TITLE-A").LastPlayed?.ToUnixTimeSeconds() ?? 0);

            // A stale observation must never move the row or the cache backwards.
            xbox.PresenceNow = static () => DateTimeOffset.FromUnixTimeSeconds(500_000);
            xbox.OnPresenceChanged(new XboxPresence(true,
                [new XboxActiveTitle("TITLE-A", "Game A", "Xbox360")]));
            Equal(3_000_000, rowA.LastPlayedUnix);
            True(!cache.TouchXboxLastPlayed("xuid-a", "TITLE-A", 500_000));
            Equal(3_000_000, cache.GetXboxGames("xuid-a")
                .First(g => g.TitleId == "TITLE-A").LastPlayed?.ToUnixTimeSeconds() ?? 0);

            // Session end then a new session: the transition touches the cache again.
            xbox.OnPresenceChanged(new XboxPresence(true, []));
            xbox.PresenceNow = static () => DateTimeOffset.FromUnixTimeSeconds(4_000_000);
            xbox.OnPresenceChanged(new XboxPresence(true,
                [new XboxActiveTitle("TITLE-A", "Game A", "Xbox360")]));
            Equal(4_000_000, rowA.LastPlayedUnix);
            Equal(4_000_000, cache.GetXboxGames("xuid-a")
                .First(g => g.TitleId == "TITLE-A").LastPlayed?.ToUnixTimeSeconds() ?? 0);

            // Wiring: the timestamp must be a live-sorting property — a SortDescription
            // alone only orders at refresh time, which is exactly the reported defect.
            var source = File.ReadAllText(Path.Combine(
                FindRepositoryRoot(), "src", "AchievementTracker.App", "ViewModels", "XboxViewModel.cs"));
            True(source.Contains(
                "LiveSortingProperties.Add(nameof(XboxGameItemViewModel.LastPlayedUnix))",
                StringComparison.Ordinal));
        });
    }

    // Owner request (25 July 2026), Steam half: the locally running game moves to the
    // top of the Steam list in-session. The row advance is monotonic and session-only —
    // the next owned-games refresh carries Steam's authoritative rtime_last_played, so
    // no local stamp is persisted to fight the deliberately overwriting upsert.
    private static async Task CheckSteamRunningGameResortAsync()
    {
        await RunOnStaAsync(() =>
        {
            static GameItemViewModel Game(uint appId, string name, long played)
            {
                var row = new GameItemViewModel(new OwnedGame(appId, name, 30, null, played));
                row.SetCounts(1, 10);
                return row;
            }

            var rowA = Game(1, "Game A", 1_000_000);
            var rowB = Game(2, "Game B", 2_000_000);
            var view = new ListCollectionView(new List<GameItemViewModel> { rowA, rowB });
            // The exact MainViewModel games-view configuration under test.
            view.SortDescriptions.Add(new SortDescription(
                nameof(GameItemViewModel.HasNoAchievements), ListSortDirection.Ascending));
            view.SortDescriptions.Add(new SortDescription(
                nameof(GameItemViewModel.LastPlayedUnix), ListSortDirection.Descending));
            view.LiveSortingProperties.Add(nameof(GameItemViewModel.LastPlayedUnix));
            view.IsLiveSorting = true;
            Equal("Game B", view.Cast<GameItemViewModel>().First().Name);

            // Starting A must re-order the live view with no explicit Refresh —
            // a SortDescription alone only orders at refresh time, which is
            // exactly the reported defect. Live shaping queues on the dispatcher,
            // so drain it the way the running app's message loop would.
            rowA.AdvanceActivity(3_000_000);
            Equal(3_000_000, rowA.LastPlayedUnix);
            DrainDispatcherQueue();
            Equal("Game A", view.Cast<GameItemViewModel>().First().Name);

            // A stale observation must never move the row backwards.
            rowA.AdvanceActivity(500_000);
            Equal(3_000_000, rowA.LastPlayedUnix);

            static void DrainDispatcherQueue()
            {
                var frame = new System.Windows.Threading.DispatcherFrame();
                System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
                    System.Windows.Threading.DispatcherPriority.ContextIdle,
                    new Action(() => frame.Continue = false));
                System.Windows.Threading.Dispatcher.PushFrame(frame);
            }
        });

        // Wiring: the view model registers the live sort and the running-game
        // transition advances the playing row through the deterministic seam.
        var source = await File.ReadAllTextAsync(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "ViewModels", "MainViewModel.cs"));
        True(source.Contains(
            "LiveSortingProperties.Add(nameof(GameItemViewModel.LastPlayedUnix))",
            StringComparison.Ordinal));
        True(source.Contains(
            "row?.AdvanceActivity(RunningNow().ToUnixTimeSeconds());",
            StringComparison.Ordinal));
    }

    // Owner request (19 July 2026): a green dot beside a platform tab name while a game is being
    // tracked there. Presentation only — it must reuse the presence state each platform already
    // maintains for its Now playing banner, never introduce a new poll (Xbox's free-tier request
    // budget is tight), and must be absent rather than grey when nothing is playing.
    private static Task CheckNowPlayingTabDotWiringAsync()
    {
        var appRoot = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        var mainWindow = File.ReadAllText(Path.Combine(appRoot, "MainWindow.xaml"));
        var appXaml = File.ReadAllText(Path.Combine(appRoot, "App.xaml"));

        // A dedicated presence colour, distinct from the unlock/reward green.
        True(appXaml.Contains(@"x:Key=""PlayingGreen""", StringComparison.Ordinal));

        // Every now-playing indicator must share one brush so they cannot drift apart: three
        // tab-header dots plus three presence-banner dots. The owner reported (19 July 2026)
        // that the tab dots did not match the banner dots, which had reused the reward green.
        var playingFills = mainWindow.Split(
            @"Fill=""{DynamicResource PlayingGreen}""", StringSplitOptions.None).Length - 1;
        Equal(8, playingFills);
        // No presence dot may fall back to the reward colour again.
        True(!mainWindow.Contains(
            @"<Ellipse Width=""9"" Height=""9"" Fill=""{DynamicResource UnlockGreen}""",
            StringComparison.Ordinal));

        // One dot per platform, each bound to that platform's existing running-game state and
        // collapsed (not greyed) when nothing is playing. The STEAM dot's binding is the bare
        // form, which also matches all three presence BANNERS (sweep suspect #49, 6 Aug 2026)
        // — so it is pinned to the tab header's own neighbourhood, where deleting the dot's
        // binding cannot be satisfied by a banner a thousand characters away.
        var steamTabText = mainWindow.IndexOf(
            @"<TextBlock Text=""Steam"" FontSize=""14""", StringComparison.Ordinal);
        True(steamTabText >= 0);
        var steamDotBinding = mainWindow.IndexOf(
            @"Visibility=""{Binding IsGameRunning, Converter={StaticResource BoolToVis}}""",
            steamTabText, StringComparison.Ordinal);
        True(steamDotBinding >= 0 && steamDotBinding - steamTabText < 500);
        foreach (var binding in new[]
        {
            @"Visibility=""{Binding Xbox.IsGameRunning, Converter={StaticResource BoolToVis}}""",
            @"Visibility=""{Binding Psn.IsGameRunning, Converter={StaticResource BoolToVis}}""",
        })
        {
            True(mainWindow.Contains(binding, StringComparison.Ordinal));
        }

        // Hover text reuses the existing Now playing string rather than a second source of truth.
        foreach (var tip in new[]
        {
            @"ToolTip=""{Binding CurrentlyPlayingText}""",
            @"ToolTip=""{Binding Xbox.CurrentlyPlayingText}""",
            @"ToolTip=""{Binding Psn.CurrentlyPlayingText}""",
        })
        {
            True(mainWindow.Contains(tip, StringComparison.Ordinal));
        }

        // All three tab names survive the move from a string Header to a composed header, and
        // carry the explicit emphasis the owner asked for (19 July 2026). Composed header content
        // takes its fonts from the TabItem's logical tree, not the template ContentPresenter's
        // TextElement values, so without these attributes the tab text silently dropped from the
        // string-header 14px/SemiBold to the inherited default 12px/Normal.
        foreach (var name in new[] { "Steam", "Xbox", "PlayStation" })
        {
            True(mainWindow.Contains(
                $@"<TextBlock Text=""{name}"" FontSize=""14"" FontWeight=""Bold"" VerticalAlignment=""Center"" />",
                StringComparison.Ordinal));
        }
        return Task.CompletedTask;
    }

    // D3-L03: composed headers do not inherit the visible TextBlock text as a useful UI Automation
    // name. Read the production values from XAML, then verify those exact values through WPF's
    // TabItemAutomationPeer on an STA thread.
    private static async Task CheckTabHeaderAutomationNamesAsync()
    {
        var mainWindowPath = Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "MainWindow.xaml");
        var document = XDocument.Load(mainWindowPath);
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        // Only COMPOSED headers need the explicit attribute — a plain string header
        // becomes its own automation name natively. The Stats tab left the plain-
        // string exemption on 1 Aug 2026 when it gained the composed recap-dot
        // header. On 2 Aug 2026 the recap moved to its OWN tab and took the dot with
        // it, so Recap is now the composed one and Stats keeps a composed header for
        // its explicit emphasis. Five tabs, all named. Six since 0.55.10: Get started,
        // LAST so the five before it keep their positions.
        var names = document.Descendants(presentation + "TabItem")
            .Select(tab => tab.Attribute("AutomationProperties.Name")?.Value)
            .Where(name => name is not null)
            .ToArray();
        Equal(7, names.Length);   // seven since 0.55.14: RPCS3, after PlayStation
        True(names.SequenceEqual(new[] { "Steam", "Xbox", "PlayStation", "RPCS3", "Stats", "Recap", "Get started" }));

        await RunOnStaAsync(() =>
        {
            foreach (var name in names)
            {
                var header = new StackPanel { Orientation = Orientation.Horizontal };
                header.Children.Add(new TextBlock { Text = name });
                header.Children.Add(new System.Windows.Shapes.Ellipse { Width = 8, Height = 8 });
                var tab = new TabItem { Header = header };
                var tabControl = new TabControl();
                tabControl.Items.Add(tab);
                var tabControlPeer = new TabControlAutomationPeer(tabControl);

                var degradedPeer = new TabItemAutomationPeer(tab, tabControlPeer);
                True(!string.Equals(name, degradedPeer.GetName(), StringComparison.Ordinal));

                AutomationProperties.SetName(tab, name!);
                var namedPeer = new TabItemAutomationPeer(tab, tabControlPeer);
                Equal(name, namedPeer.GetName());
            }
        });
    }

    // M-11 Part 2 (0.43.3): library membership. A COMPLETE library response stamps last_seen,
    // marks previously cached rows it omits inactive (reversible — reappearance revives), and
    // an empty "complete" response is refused outright. Absence is decided by set membership in
    // one transaction, not clock comparison, so back-to-back same-second syncs reconcile.
    // Partial sources (the PSN activity-page upsert) must never mark anything inactive.
    private static Task CheckLibraryMembershipMarkingAsync()
    {
        WithCache(cache =>
        {
            static PsnGame Psn(string id) => new(
                id, "trophy2", $"Game {id}", null, "PS5",
                DateTimeOffset.FromUnixTimeSeconds(1_000_000), 10,
                new PsnTrophyCounts(1, 0, 0, 0), new PsnTrophyCounts(5, 0, 0, 0));

            // Steam: seed two, omit one, revive it, refuse an empty set.
            cache.UpsertOwnedGames("acct", [new OwnedGame(1, "One", 10, null), new OwnedGame(2, "Two", 10, null)]);
            cache.MarkSteamLibraryMembership("acct", [1u, 2u]);
            Equal(0, cache.GetInactiveSteamAppIds("acct").Count);
            cache.MarkSteamLibraryMembership("acct", [1u]);
            True(cache.GetInactiveSteamAppIds("acct").SetEquals(new[] { 2u }));
            cache.MarkSteamLibraryMembership("acct", [1u, 2u]);
            Equal(0, cache.GetInactiveSteamAppIds("acct").Count);
            cache.MarkSteamLibraryMembership("acct", []);
            Equal(0, cache.GetInactiveSteamAppIds("acct").Count);

            // Membership is account-scoped: another account's identical library is untouched.
            cache.UpsertOwnedGames("other", [new OwnedGame(2, "Two", 10, null)]);
            cache.MarkSteamLibraryMembership("acct", [1u]);
            Equal(0, cache.GetInactiveSteamAppIds("other").Count);

            // Xbox: same contract on title ids.
            cache.UpsertXboxGames("xuid", [
                XboxGameWith("t1", 100), XboxGameWith("t2", 100)]);
            cache.MarkXboxLibraryMembership("xuid", ["t1", "t2"]);
            Equal(0, cache.GetInactiveXboxTitleIds("xuid").Count);
            cache.MarkXboxLibraryMembership("xuid", ["t1"]);
            True(cache.GetInactiveXboxTitleIds("xuid").SetEquals(new[] { "t2" }));
            cache.MarkXboxLibraryMembership("xuid", ["t1", "t2"]);
            Equal(0, cache.GetInactiveXboxTitleIds("xuid").Count);

            // PlayStation: same contract, and the partial activity-page upsert never marks.
            cache.UpsertPsnGames("acct", [Psn("NPWR00001_00"), Psn("NPWR00002_00")]);
            cache.MarkPsnLibraryMembership("acct", ["NPWR00001_00", "NPWR00002_00"]);
            Equal(0, cache.GetInactivePsnIds("acct").Count);
            cache.UpsertPsnGames("acct", [Psn("NPWR00001_00")]); // partial page persisted
            Equal(0, cache.GetInactivePsnIds("acct").Count);
            cache.MarkPsnLibraryMembership("acct", ["NPWR00001_00"]);
            True(cache.GetInactivePsnIds("acct").SetEquals(new[] { "NPWR00002_00" }));
            cache.MarkPsnLibraryMembership("acct", ["NPWR00001_00", "NPWR00002_00"]);
            Equal(0, cache.GetInactivePsnIds("acct").Count);
        });

        // Wiring: exactly the three complete-response sites call the marking methods — the
        // Steam owned-games write, the Xbox full title-history sync, and the PSN full library
        // load. Partial paths (watcher polls, the activity page) must not gain a call site.
        var root = FindRepositoryRoot();
        var steamProvider = File.ReadAllText(Path.Combine(
            root, "src", "AchievementTracker.Core", "Providers", "SteamAchievementProvider.cs"));
        True(steamProvider.Contains("MarkSteamLibraryMembership", StringComparison.Ordinal));
        var xboxViewModel = File.ReadAllText(Path.Combine(
            root, "src", "AchievementTracker.App", "ViewModels", "XboxViewModel.cs"));
        True(xboxViewModel.Contains("MarkXboxLibraryMembership", StringComparison.Ordinal));
        var psnViewModel = File.ReadAllText(Path.Combine(
            root, "src", "AchievementTracker.App", "ViewModels", "PsnViewModel.cs"));
        // Exactly one call site each: the complete-response path, and nowhere else.
        Equal(1, psnViewModel.Split("MarkPsnLibraryMembership", StringSplitOptions.None).Length - 1);
        Equal(1, xboxViewModel.Split("MarkXboxLibraryMembership", StringSplitOptions.None).Length - 1);
        Equal(1, steamProvider.Split("MarkSteamLibraryMembership", StringSplitOptions.None).Length - 1);
        return Task.CompletedTask;
    }

    private static XboxGame XboxGameWith(string titleId, int total) => new(
        titleId, $"Title {titleId}", null,
        DateTimeOffset.FromUnixTimeSeconds(1_000_000), 1, total, 10, 1000);

    // M-11 Part 2 (0.43.4): inactive titles grey out via the shared row template, carry a
    // platform-worded tooltip note, and each platform's Settings filter can hide them; live
    // filtering must re-evaluate in place, or a hidden title would linger until a manual
    // refresh. Owner decision (21 July 2026): both grey-out and hide filter, default off.
    private static async Task CheckInactiveTitleUiAsync()
    {
        await WithCacheAsync(async cache =>
        {
            static PsnGame Title(string id) => new(
                id, "trophy2", $"Game {id}", null, "PS5",
                DateTimeOffset.FromUnixTimeSeconds(1_000_000), 10,
                new PsnTrophyCounts(1, 0, 0, 0), new PsnTrophyCounts(5, 0, 0, 0));

            await using var psn = new PsnViewModel();
            await psn.InitializeAsync(new AppSettings
            {
                PsnAccountId = "account-a",
                PsnHideInactiveGames = true,
            }, cache);
            psn.OnTitlesRefreshed([Title("NPWR00001_00"), Title("NPWR00002_00")]);
            Equal(2, psn.GamesView.Cast<PsnGameItemViewModel>().Count());

            // Live filtering must drop the row when it turns inactive. WPF processes live
            // shaping through the dispatcher, so drain it before asserting.
            var rowB = psn.Games.First(g => g.NpCommunicationId == "NPWR00002_00");
            rowB.IsInactive = true;
            DrainDispatcherQueue();
            Equal(1, psn.GamesView.Cast<PsnGameItemViewModel>().Count());
            True(rowB.ToolTipText.Contains(
                "No longer in your PlayStation trophy list", StringComparison.Ordinal));

            // With the filter off, the inactive row stays visible (greyed, not hidden).
            psn.HideInactiveGames = false;
            Equal(2, psn.GamesView.Cast<PsnGameItemViewModel>().Count());

            // Sweep 2026-08 C-class closure (register item 42, 14 Aug 2026): PlayStation was
            // the ONLY platform whose filter was ever DRIVEN — Steam's and Xbox's predicates
            // were exact-text pins below, so a predicate moved into dead code (text present,
            // filter inert) was suite-invisible on two of three platforms. Same legs, both
            // directions, through the real GamesView predicates.
            var steam = new MainViewModel();
            steam.Games.Add(new GameItemViewModel(new OwnedGame(1, "Alive", 10, null)));
            steam.Games.Add(new GameItemViewModel(new OwnedGame(2, "Gone", 10, null)));
            steam.HideInactiveGames = true;
            Equal(2, steam.GamesView.Cast<GameItemViewModel>().Count());
            steam.Games.First(g => g.AppId == 2).IsInactive = true;
            DrainDispatcherQueue();
            Equal(1, steam.GamesView.Cast<GameItemViewModel>().Count());
            steam.HideInactiveGames = false;
            Equal(2, steam.GamesView.Cast<GameItemViewModel>().Count());

            await using var xbox = new XboxViewModel();
            xbox.Games.Add(new XboxGameItemViewModel(XboxGameWith("t1", 10)));
            xbox.Games.Add(new XboxGameItemViewModel(XboxGameWith("t2", 10)));
            xbox.HideInactiveTitles = true;
            Equal(2, xbox.GamesView.Cast<XboxGameItemViewModel>().Count());
            xbox.Games.First(g => g.TitleId == "t2").IsInactive = true;
            DrainDispatcherQueue();
            Equal(1, xbox.GamesView.Cast<XboxGameItemViewModel>().Count());
            xbox.HideInactiveTitles = false;
            Equal(2, xbox.GamesView.Cast<XboxGameItemViewModel>().Count());
        });

        static void DrainDispatcherQueue()
        {
            var frame = new System.Windows.Threading.DispatcherFrame();
            System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.ContextIdle,
                new Action(() => frame.Continue = false));
            System.Windows.Threading.Dispatcher.PushFrame(frame);
        }

        // The other two platforms' row notes use their own platform wording.
        var steamRow = new GameItemViewModel(new OwnedGame(1, "One", 10, null)) { IsInactive = true };
        True(steamRow.ToolTipText.Contains("No longer in your Steam library", StringComparison.Ordinal));
        var xboxRow = new XboxGameItemViewModel(XboxGameWith("t1", 10)) { IsInactive = true };
        True(xboxRow.ToolTipText.Contains("No longer in your Xbox title history", StringComparison.Ordinal));

        // Wiring pins: the shared grey trigger, one live-filter registration per platform,
        // one filter line per platform, and the three Settings checkboxes with persistence.
        var root = FindRepositoryRoot();
        var appRoot = Path.Combine(root, "src", "AchievementTracker.App");
        var appXaml = File.ReadAllText(Path.Combine(appRoot, "App.xaml"));
        True(appXaml.Contains(
            "<DataTrigger Binding=\"{Binding IsInactive}\" Value=\"True\">", StringComparison.Ordinal));
        foreach (var (file, rowType, filterLine) in new (string, string, string)[]
        {
            ("MainViewModel.cs", "GameItemViewModel", "if (HideInactiveGames && game.IsInactive) return false;"),
            ("XboxViewModel.cs", "XboxGameItemViewModel", "if (HideInactiveTitles && game.IsInactive) return false;"),
            ("PsnViewModel.cs", "PsnGameItemViewModel", "if (HideInactiveGames && game.IsInactive) return false;"),
        })
        {
            var source = File.ReadAllText(Path.Combine(appRoot, "ViewModels", file));
            True(source.Contains(filterLine, StringComparison.Ordinal));
            True(source.Contains(
                $"LiveFilteringProperties.Add(nameof({rowType}.IsInactive));", StringComparison.Ordinal));
        }
        var settingsCs = File.ReadAllText(Path.Combine(appRoot, "Views", "SettingsPanel.xaml.cs"));
        foreach (var line in new[]
        {
            "_settings.SteamHideInactiveGames = SteamHideInactiveBox.IsChecked == true;",
            "_settings.XboxHideInactiveTitles = XboxHideInactiveBox.IsChecked == true;",
            "_settings.PsnHideInactiveGames = PsnHideInactiveBox.IsChecked == true;",
            "SteamHideInactiveBox.IsChecked = settings.SteamHideInactiveGames;",
            "XboxHideInactiveBox.IsChecked = settings.XboxHideInactiveTitles;",
            "PsnHideInactiveBox.IsChecked = settings.PsnHideInactiveGames;",
        })
        {
            True(settingsCs.Contains(line, StringComparison.Ordinal));
        }
    }

    // Live incident (21 July 2026, diagnostic d3ac85cf…): MainWindow's deferred-close handler
    // resumed synchronously when cleanup completed without yielding, so its Close() ran inside
    // the original InternalClose frame and WPF's VerifyNotClosing threw "Cannot … Close … while
    // a Window is closing" — which the fatal dispatcher handler rightly treated as
    // invariant-breaking and closed the app. The STA reproduction proves the WPF hazard both
    // ways; the wiring assertions pin the production defenses (a guaranteed yield before the
    // deferred Close, and a narrow already-closing catch for a racing concurrent close).
    private static async Task CheckDeferredCloseReentryAsync()
    {
        await RunOnStaAsync(() =>
        {
            var window = new System.Windows.Window
            {
                ShowInTaskbar = false,
                WindowStyle = System.Windows.WindowStyle.None,
            };
            var deferred = false;
            Exception? inFrame = null;
            window.Closing += (_, e) =>
            {
                if (deferred) return;
                e.Cancel = true;
                deferred = true;
                try { window.Close(); } // the synchronous-resume path the incident hit
                catch (Exception ex) { inFrame = ex; }
            };
            window.Close();
            True(inFrame is InvalidOperationException); // re-entrant Close inside Closing throws

            // After the canceled frame unwinds, the deferred Close must succeed normally.
            var closed = false;
            window.Closed += (_, _) => closed = true;
            window.Close();
            True(closed);
        });

        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "MainWindow.xaml.cs"));
        True(source.Contains("await Task.Yield();", StringComparison.Ordinal));
        True(source.Contains("catch (InvalidOperationException)", StringComparison.Ordinal));
    }

    // Sweep 2026-08 C-class closure, register item 42 (14 August 2026) — the settings whose
    // untested side was a CLAIM rather than a check:
    //
    // 1. RaiseWindowOnUnlock. The old check's comment says "the raise is gated on the
    //    setting" — and the gate was neither pinned nor driven, so deleting
    //    `if (!enabled) return;` left the suite green while every unlock Topmost-pulsed the
    //    window with the setting OFF. The rule now lives in UnlockWindowRaise.TryRaise,
    //    driven here at BOTH values with a real window; the return value is the observable.
    // 2. ShowNowPlayingToast. The toast check pins SetNowPlayingEnabled(...) — the APPLY
    //    side — while the flag's CONSUMPTION (`if (!_nowPlayingEnabled) return;`) was
    //    unpinned; deleting it showed toasts with the toggle off, suite green. Pinned here,
    //    sliced to the ShowNowPlaying body (driving it for real would spawn toast windows).
    // 3. PsnAutoSyncPaused. PsnWatcher.SetPaused had ZERO check-side callers — and the Xbox
    //    twin of exactly this gap hid the real 0.52.27 bug (pause that did not stop the
    //    spend). Driven both ways against the counting source; the resume leg is the
    //    positive signal that proves the paused silence was the gate, not a dead loop.
    //    Plus the settings→VM→watcher wiring pins and the streaks opt-in wiring pins
    //    (StatsShowStreaks: rule already tested both ways; only the wiring was loose).
    //
    // Deliberate breaks, one at a time: the TryRaise enabled-gate deleted; the
    // ShowNowPlaying gate line deleted; the PsnWatcher pause gate deleted; the streaks
    // load-wiring line deleted.
    private static async Task CheckSettingGatesBothWaysAsync()
    {
        await RunOnStaAsync(() =>
        {
            // A real window, shown off-screen: TryRaise's preconditions read live window
            // state, and a never-shown window is invisible to WPF (IsVisible false), which
            // would make the positive leg vacuously pass through the wrong branch.
            var window = new System.Windows.Window
            {
                WindowStartupLocation = System.Windows.WindowStartupLocation.Manual,
                Left = -32000,
                Top = -32000,
                Width = 1,
                Height = 1,
                ShowInTaskbar = false,
                ShowActivated = false,
                WindowStyle = System.Windows.WindowStyle.None,
                AllowsTransparency = false,
            };
            try
            {
                window.Show();
                True(window.IsVisible);

                // The gate itself, both ways — the leg the old check only claimed.
                True(!UnlockWindowRaise.TryRaise(enabled: false, window));
                True(UnlockWindowRaise.TryRaise(enabled: true, window));
                True(!window.Topmost); // the pulse must END lowered

                // The remaining preconditions: minimized, already-topmost, and no window.
                window.WindowState = System.Windows.WindowState.Minimized;
                True(!UnlockWindowRaise.TryRaise(enabled: true, window));
                window.WindowState = System.Windows.WindowState.Normal;
                window.Topmost = true;
                True(!UnlockWindowRaise.TryRaise(enabled: true, window));
                window.Topmost = false;
                True(!UnlockWindowRaise.TryRaise(enabled: true, window: null));
            }
            finally
            {
                window.Close();
            }
        });

        var appRoot = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");

        // The static Raise() must pass the REAL flag and the REAL window into the rule —
        // sliced to its own body so an alias elsewhere cannot satisfy it.
        var raiseSrc = File.ReadAllText(Path.Combine(appRoot, "UnlockWindowRaise.cs"));
        var raiseBody = raiseSrc.IndexOf("public static void Raise()", StringComparison.Ordinal);
        True(raiseBody >= 0);
        var passThrough = raiseSrc.IndexOf(
            "TryRaise(Volatile.Read(ref _enabled), Application.Current?.MainWindow);",
            raiseBody, StringComparison.Ordinal);
        True(passThrough >= 0 && passThrough - raiseBody < 400);

        // The now-playing toast's enable gate, sliced to ShowNowPlaying's body.
        var toastSrc = File.ReadAllText(Path.Combine(appRoot, "Views", "NotificationWindow.xaml.cs"));
        var showNowPlaying = toastSrc.IndexOf(
            "public static void ShowNowPlaying", StringComparison.Ordinal);
        True(showNowPlaying >= 0);
        var enableGate = toastSrc.IndexOf(
            "if (!_nowPlayingEnabled) return;", showNowPlaying, StringComparison.Ordinal);
        True(enableGate >= 0 && enableGate - showNowPlaying < 400);

        // PSN pause, both ways against the real watcher. Real (tiny) tick intervals, so the
        // paused assert alone would be the vacuous-silence trap — the resume leg after it is
        // the positive signal that the loop was alive and the GATE was what held it.
        await WithCacheAsync(async cache =>
        {
            var source = new FakePsnSource();
            await using var watcher = new PsnWatcher(
                source, cache, "acct", () => 0, FastLaneOptions());
            watcher.SetPaused(true);
            watcher.Start();

            // Ten-plus tick intervals of settled silence: nothing may be spent while paused.
            await Task.Delay(TimeSpan.FromMilliseconds(250));
            Equal(0, Volatile.Read(ref source.PresenceCalls));
            Equal(0, Volatile.Read(ref source.SnapshotCalls));

            // Resume: the same loop starts spending, proving the pause was the gate.
            watcher.SetPaused(false);
            await WaitForConditionAsync(
                () => Volatile.Read(ref source.PresenceCalls) > 0,
                "the resumed PlayStation watcher to make its first call");
        });

        // Wiring: the pause flows settings → view model → watcher, and the streaks opt-in
        // flows settings ↔ view model with the Stats tab binding both surfaces.
        var psnVm = File.ReadAllText(Path.Combine(appRoot, "ViewModels", "PsnViewModel.cs"));
        True(psnVm.Contains("IsAutoSyncPaused = _settings.PsnAutoSyncPaused;", StringComparison.Ordinal));
        True(psnVm.Contains("_watcher.SetPaused(IsAutoSyncPaused);", StringComparison.Ordinal));
        var statsVm = File.ReadAllText(Path.Combine(appRoot, "ViewModels", "StatsViewModel.cs"));
        True(statsVm.Contains("ShowStreaks = settings.StatsShowStreaks;", StringComparison.Ordinal));
        True(statsVm.Contains("_settings.StatsShowStreaks = value;", StringComparison.Ordinal));
        var mainXaml = File.ReadAllText(Path.Combine(appRoot, "MainWindow.xaml"));
        True(mainXaml.Contains("IsChecked=\"{Binding Stats.ShowStreaks}\"", StringComparison.Ordinal));
        True(mainXaml.Contains("Text=\"{Binding Stats.StreakText}\"", StringComparison.Ordinal));
    }

    private static Task RunOnStaAsync(Action action)
    {
        var completion = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                action();
                completion.SetResult(true);
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    // Owner-reported (19 July 2026): an Xbox achievement worth 0 G showed no badge at all, so the
    // Gamerscore column went blank part-way down the list. The cause was 0 doubling as the
    // "platform has no Gamerscore" sentinel — Steam and PlayStation rows passed 0 too, so the
    // `> 0` guard could not tell a genuine 0 G Xbox achievement from a Steam row. Gamerscore is
    // now nullable: null means the platform has no such concept, 0 means a real 0 G award.
    // Reverting any part of this silently blanks 0 G rows again, or stamps "0" on every Steam
    // achievement and PlayStation trophy.
    // Owner-reported (19 July 2026): Xbox 360 titles showed "0 / 1000" Gamerscore and per-game
    // Refresh could not fix it. Root cause: title history occasionally reports zero Gamerscore,
    // and score_earned/score_total were written unguarded — unlike ach_total right beside them,
    // which already had a no-shrink guard. The zero then stuck, because the row's Gamerscore was
    // only ever written by a full library sync. Cache evidence at the time: the definitions were
    // intact (50 defs summing to 1000) while the library row read 0.
    private static async Task CheckXboxGamerscoreSurvivesZeroReportAsync()
    {
        await WithCacheAsync(cache =>
        {
            const string account = "xuid";
            const string title = "title";

            // A good library sync establishes the score.
            cache.UpsertXboxGames(account, [new XboxGame(title, "Game", null, null, 10, 50, 140, 1000)]);
            var stored = cache.GetXboxGames(account).Single();
            Equal(140, stored.ScoreEarned);
            Equal(1000, stored.ScoreTotal);

            // A later response reporting zero Gamerscore must not wipe it...
            cache.UpsertXboxGames(account, [new XboxGame(title, "Game", null, null, 10, 50, 0, 0)]);
            stored = cache.GetXboxGames(account).Single();
            Equal(140, stored.ScoreEarned);
            Equal(1000, stored.ScoreTotal);

            // ...while a genuine increase still applies.
            cache.UpsertXboxGames(account, [new XboxGame(title, "Game", null, null, 11, 50, 160, 1000)]);
            Equal(160, cache.GetXboxGames(account).Single().ScoreEarned);

            // Repair path: a row left at zero is restored from per-achievement data...
            cache.UpsertXboxGames(account, [new XboxGame("t2", "Legacy", null, null, 2, 50, 0, 0)]);
            True(cache.RepairXboxGameScore(account, "t2", 10, 1000));
            var repaired = cache.GetXboxGames(account).Single(g => g.TitleId == "t2");
            Equal(10, repaired.ScoreEarned);
            Equal(1000, repaired.ScoreTotal);

            // ...but repair only ever raises: a truncated Xbox 360 list computing a lower
            // total must not overwrite the correct one, and reports no change.
            True(!cache.RepairXboxGameScore(account, "t2", 5, 200));
            repaired = cache.GetXboxGames(account).Single(g => g.TitleId == "t2");
            Equal(10, repaired.ScoreEarned);
            Equal(1000, repaired.ScoreTotal);
            return Task.CompletedTask;
        });
    }

    // CR-M01 (Codex independent review, 19 July 2026): the 0.37.2 guard rejected zero but still
    // accepted a smaller positive partial snapshot. The repair decision also ran only for exact
    // zero, so a positive legacy shrink could not be healed by opening the game.
    private static async Task CheckXboxLibraryRowsStayMonotonicAsync()
    {
        await WithCacheAsync(cache =>
        {
            const string account = "xuid";
            const string title = "legacy";
            var establishedPlayed = DateTimeOffset.FromUnixTimeSeconds(2_000);

            cache.UpsertXboxGames(account,
            [
                new XboxGame(title, "Game", null, establishedPlayed, 10, 50, 140, 1000),
            ]);

            // A partial response with non-zero values must preserve every richer accumulated field.
            cache.UpsertXboxGames(account,
            [
                new XboxGame(title, "Game", null,
                    DateTimeOffset.FromUnixTimeSeconds(1_000), 2, 20, 10, 200),
            ]);
            var stored = cache.GetXboxGames(account).Single();
            Equal(establishedPlayed, stored.LastPlayed);
            Equal(10, stored.AchUnlocked);
            Equal(50, stored.AchTotal);
            Equal(140, stored.ScoreEarned);
            Equal(1000, stored.ScoreTotal);

            // Genuine increases still apply independently.
            var laterPlayed = DateTimeOffset.FromUnixTimeSeconds(3_000);
            cache.UpsertXboxGames(account,
            [
                new XboxGame(title, "Game", null, laterPlayed, 12, 60, 160, 1200),
            ]);
            stored = cache.GetXboxGames(account).Single();
            Equal(laterPlayed, stored.LastPlayed);
            Equal(12, stored.AchUnlocked);
            Equal(60, stored.AchTotal);
            Equal(160, stored.ScoreEarned);
            Equal(1200, stored.ScoreTotal);
            return Task.CompletedTask;
        });

        var defs = new[]
        {
            new XboxAchievementDef("1", "scid", "One", "", "", false, "", 100, null),
            new XboxAchievementDef("2", "scid", "Two", "", "", false, "", 50, null),
        };
        var state = new Dictionary<string, XboxAchievementState>
        {
            ["scid:1"] = new("1", "scid", "achieved", null, null, null),
        };
        var snapshot = new XboxSnapshot("legacy", defs, state, DateTimeOffset.UtcNow);

        // The exact planner used by XboxViewModel repairs a smaller positive row...
        var repair = XboxGamerscoreRepairPlanner.PlanRaise(10, 20, snapshot);
        True(repair is { Earned: 100, Total: 150 });
        // ...but refuses to lower a richer row when this is an earned-only/truncated list.
        True(XboxGamerscoreRepairPlanner.PlanRaise(140, 1000, snapshot) is null);

        var vm = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "ViewModels", "XboxViewModel.cs"));
        True(vm.Contains("XboxGamerscoreRepairPlanner.PlanRaise", StringComparison.Ordinal));
    }

    // CR-10 (26 July 2026 external review): SaveXboxSnapshot's library-row touch used
    // to assign the incoming snapshot's achieved count directly, while the same
    // transaction's per-row merge kept every achieved row — so a stale response could
    // publish 9/10 above ten stored 'achieved' rows, and completion badges, sorting,
    // Stats sums, and celebrations followed the wrong number. The aggregate must merge
    // monotonically against BOTH the stored value (a title-history claim survives a
    // cold cache whose per-game rows haven't been fetched) and the achieved rows the
    // merge just produced (a snapshot union can exceed any single incoming count).
    private static async Task CheckXboxSnapshotUnlockedCountMonotonicAsync()
    {
        await WithCacheAsync(cache =>
        {
            const string account = "xuid";
            const string title = "title";
            var t0 = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
            static XboxAchievementDef Def(int i) =>
                new($"{i}", "scid", $"Ach {i}", "", "", false, "", 10, null);
            XboxAchievementState State(int i, bool achieved) =>
                new($"{i}", "scid", achieved ? "achieved" : "notStarted",
                    achieved ? t0 : null, null, null);

            // Cold cache: title history claims 3/4 before any per-game fetch.
            cache.UpsertXboxGames(account,
                [new XboxGame(title, "Game", null, null, 3, 4, 30, 40)]);

            // A partial snapshot holding ONE achieved row must not shrink that claim
            // (the rows simply haven't been fetched yet).
            cache.SaveXboxSnapshot(account, new XboxSnapshot(title, [Def(1)],
                new Dictionary<string, XboxAchievementState> { ["scid:1"] = State(1, true) },
                t0, IsComplete: false));
            Equal(3, cache.GetXboxGames(account).Single().AchUnlocked);

            // A complete all-achieved snapshot raises it normally.
            cache.SaveXboxSnapshot(account, new XboxSnapshot(title,
                [Def(1), Def(2), Def(3), Def(4)],
                new Dictionary<string, XboxAchievementState>
                {
                    ["scid:1"] = State(1, true),
                    ["scid:2"] = State(2, true),
                    ["scid:3"] = State(3, true),
                    ["scid:4"] = State(4, true),
                }, t0));
            Equal(4, cache.GetXboxGames(account).Single().AchUnlocked);

            // The CR-10 shape: a stale later response claims only one achieved. The
            // per-row merge rightly keeps all four earned — the summary must agree
            // with those rows instead of following the stale count back down.
            cache.SaveXboxSnapshot(account, new XboxSnapshot(title,
                [Def(1), Def(2), Def(3), Def(4)],
                new Dictionary<string, XboxAchievementState>
                {
                    ["scid:1"] = State(1, true),
                    ["scid:2"] = State(2, false),
                    ["scid:3"] = State(3, false),
                    ["scid:4"] = State(4, false),
                }, t0));
            var stored = cache.GetXboxGames(account).Single();
            Equal(4, stored.AchUnlocked);
            Equal(4, cache.TryLoadXboxSnapshot(account, title)!
                .PlayerState.Values.Count(s => s.Unlocked));
            return Task.CompletedTask;
        });
    }

    // CR-10, view half: OnStateRefreshed mirrors the cache rule. The visible library
    // row's achievement rows only ever upgrade to unlocked, so the row's summary
    // counts must be monotonic too — a stale in-flight snapshot arriving after a
    // fresher one must not repaint 4/4 as 1/4.
    private static async Task CheckXboxViewRowCountsStayMonotonicAsync()
    {
        var t0 = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
        static XboxAchievementDef Def(int i) =>
            new($"{i}", "scid", $"Ach {i}", "", "", false, "", 10, null);
        XboxAchievementState State(int i, bool achieved) =>
            new($"{i}", "scid", achieved ? "achieved" : "notStarted",
                achieved ? t0 : null, null, null);

        await using var xbox = new XboxViewModel();
        var row = new XboxGameItemViewModel(
            new XboxGame("title", "Game", null, null, 4, 4, 40, 40));
        xbox.Games.Add(row);

        // A stale refresh claiming 1/4 arrives after the row already knows 4/4.
        xbox.OnStateRefreshed(new XboxSnapshot("title",
            [Def(1), Def(2), Def(3), Def(4)],
            new Dictionary<string, XboxAchievementState>
            {
                ["scid:1"] = State(1, true),
                ["scid:2"] = State(2, false),
                ["scid:3"] = State(3, false),
                ["scid:4"] = State(4, false),
            }, t0));
        Equal(4, row.AchievementUnlocked);
        Equal(4, row.AchievementTotal);

        // Genuine growth still applies — monotonic, not frozen.
        var growing = new XboxGameItemViewModel(
            new XboxGame("t2", "Game 2", null, null, 2, 4, 20, 40));
        xbox.Games.Add(growing);
        xbox.OnStateRefreshed(new XboxSnapshot("t2",
            [Def(1), Def(2), Def(3), Def(4)],
            new Dictionary<string, XboxAchievementState>
            {
                ["scid:1"] = State(1, true),
                ["scid:2"] = State(2, true),
                ["scid:3"] = State(3, true),
                ["scid:4"] = State(4, true),
            }, t0));
        Equal(4, growing.AchievementUnlocked);
    }

    // CR-09 (26 July 2026 external review), cache half. Two properties the RTA push path
    // now depends on: the celebration count answers the same before and after the row is
    // promoted (so it cannot depend on write ordering), and the promotion itself is
    // direction-locked — UPDATE-only, account-scoped, refusing an already-achieved row,
    // and written in the lowercase casing SaveXboxSnapshot's no-regress guard requires.
    private static async Task CheckXboxRtaPushPromotionAsync()
    {
        await WithCacheAsync(cache =>
        {
            const string account = "u";
            const string title = "222";
            const string scid = "00000000-0000-0000-0000-0000000000de";
            var t0 = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
            var pushed = DateTimeOffset.FromUnixTimeSeconds(1_785_240_000);
            static XboxAchievementDef Def(int i, string s) =>
                new($"{i}", s, $"Ach {i}", "", "", false, "", 10, null);
            XboxAchievementState State(int i, string s, bool achieved) =>
                new($"{i}", s, achieved ? "achieved" : "notStarted", achieved ? t0 : null, null, null);

            cache.UpsertXboxGames(account, [new XboxGame(title, "Game", null, null, 1, 2, 10, 20)]);
            cache.SaveXboxSnapshot(account, new XboxSnapshot(title, [Def(1, scid), Def(2, scid)],
                new Dictionary<string, XboxAchievementState>
                {
                    [$"{scid}:1"] = State(1, scid, true),
                    [$"{scid}:2"] = State(2, scid, false),
                }, t0));
            var syncedBefore = cache.GetXboxLastSynced(account, title);

            // Path independence: the incoming unlock is counted in whether or not its row
            // has been written yet, and an already-achieved row is still counted once.
            Equal(2, cache.CountXboxUnlockedIncluding(account, title, "2"));
            Equal(1, cache.CountXboxUnlockedIncluding(account, title, "1"));

            // The promotion writes through and the aggregate follows in the same transaction.
            True(cache.PromoteXboxAchievementUnlocked(account, title, "2", scid, pushed));
            var promoted = cache.TryLoadXboxSnapshot(account, title)!;
            True(promoted.PlayerState[$"{scid}:2"].Unlocked);
            Equal(pushed, promoted.PlayerState[$"{scid}:2"].UnlockTime);
            Equal(2, cache.GetXboxGames(account).Single().AchUnlocked);
            Equal(2, cache.GetXboxGames(account).Single().AchTotal);
            // A socket frame is not a service achievement fetch (M-02).
            Equal(syncedBefore, cache.GetXboxLastSynced(account, title));

            // Same answer after the write — no phantom double count.
            Equal(2, cache.CountXboxUnlockedIncluding(account, title, "2"));

            // Already achieved: refused, and the service's unlock time is not overwritten.
            True(!cache.PromoteXboxAchievementUnlocked(account, title, "1", scid, pushed));
            Equal(t0, cache.TryLoadXboxSnapshot(account, title)!.PlayerState[$"{scid}:1"].UnlockTime);

            // UPDATE-only: an unknown achievement fabricates no row, and another account
            // is never touched.
            True(!cache.PromoteXboxAchievementUnlocked(account, title, "99", scid, pushed));
            Equal(2, cache.TryLoadXboxSnapshot(account, title)!.PlayerState.Count);
            True(!cache.PromoteXboxAchievementUnlocked("other", title, "2", scid, pushed));

            // The casing trap: a later stale snapshot claiming the row is locked must not
            // regress it. SaveXboxSnapshot's guard compares the STORED value against the
            // bare lowercase literal, so any other casing here would silently revert.
            cache.SaveXboxSnapshot(account, new XboxSnapshot(title, [Def(1, scid), Def(2, scid)],
                new Dictionary<string, XboxAchievementState>
                {
                    [$"{scid}:1"] = State(1, scid, true),
                    [$"{scid}:2"] = State(2, scid, false),
                }, t0));
            True(cache.TryLoadXboxSnapshot(account, title)!.PlayerState[$"{scid}:2"].Unlocked);
            Equal(2, cache.GetXboxGames(account).Single().AchUnlocked);

            // Orphan and duplicate-SCID rows cannot inflate the celebration count past the
            // real total — inflation is the false-fire direction.
            const string other = "00000000-0000-0000-0000-0000000000ff";
            cache.SaveXboxSnapshot(account, new XboxSnapshot(title,
                [Def(1, scid), Def(2, scid)],
                new Dictionary<string, XboxAchievementState>
                {
                    [$"{other}:1"] = State(1, other, true),
                    [$"{other}:9"] = State(9, other, true),
                }, t0, IsComplete: false));
            Equal(2, cache.CountXboxUnlockedIncluding(account, title, "2"));
            return Task.CompletedTask;
        });
    }

    // CR-09(a), view half: the unlock that completes a game must celebrate on the RTA push
    // path, where the cache row is still locked and no StateRefreshed has run.
    private static async Task CheckXboxCompletionCelebrationAsync()
    {
        // The pure rule first — no cache, no view.
        True(XboxUnlockCompletion.Completes(4, 4, true));
        True(XboxUnlockCompletion.Completes(5, 4, true));
        True(!XboxUnlockCompletion.Completes(3, 4, true));
        True(!XboxUnlockCompletion.Completes(9, 0, true));

        await WithCacheAsync(async cache =>
        {
            const string account = "u";
            const string scid = "scid";
            var t0 = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
            static XboxAchievementDef Def(int i) =>
                new($"{i}", scid, $"Ach {i}", "", "", false, "", 10, i == 9 ? 2.0 : null);
            XboxAchievementState State(int i, bool achieved) =>
                new($"{i}", scid, achieved ? "achieved" : "notStarted", achieved ? t0 : null, null, null);

            // The CR-09(a) shape: three of four achieved, the fourth still LOCKED in cache —
            // exactly what the RTA push leaves behind when it raises the unlock.
            cache.UpsertXboxGames(account, [new XboxGame("t1", "Game", null, null, 3, 4, 30, 40)]);
            cache.SaveXboxSnapshot(account, new XboxSnapshot("t1",
                [Def(1), Def(2), Def(3), Def(4)],
                new Dictionary<string, XboxAchievementState>
                {
                    [$"{scid}:1"] = State(1, true),
                    [$"{scid}:2"] = State(2, true),
                    [$"{scid}:3"] = State(3, true),
                    [$"{scid}:4"] = State(4, false),
                }, t0));

            await using var xbox = new XboxViewModel();
            xbox.NowPlayingToastPresenter = static (_, _, _, _) => { };
            await xbox.InitializeAsync(new AppSettings { XboxXuid = account }, cache);
            var row = new XboxGameItemViewModel(
                new XboxGame("t1", "Game", null, null, 3, 4, 30, 40));
            xbox.Games.Add(row);

            xbox.OnAchievementUnlocked("t1", Def(4), t0);
            Equal(4, row.AchievementUnlocked);   // healed without any StateRefreshed
            Equal(4, row.AchievementTotal);
            True(row.IsCompleted);

            // A non-final unlock in a second game must NOT celebrate as a completion.
            cache.UpsertXboxGames(account, [new XboxGame("t2", "Other", null, null, 0, 4, 0, 40)]);
            cache.SaveXboxSnapshot(account, new XboxSnapshot("t2",
                [Def(1), Def(2), Def(3), Def(4)],
                new Dictionary<string, XboxAchievementState>
                {
                    [$"{scid}:1"] = State(1, false),
                    [$"{scid}:2"] = State(2, false),
                    [$"{scid}:3"] = State(3, false),
                    [$"{scid}:4"] = State(4, false),
                }, t0));
            Equal(1, cache.CountXboxUnlockedIncluding(account, "t2", "1"));
            True(!XboxUnlockCompletion.Completes(
                cache.CountXboxUnlockedIncluding(account, "t2", "1"),
                cache.GetXboxAchTotal(account, "t2"),
                cache.AreXboxDefsComplete(account, "t2")));

            // Truncation guard: a title whose cache holds only an earned-only list must not
            // read as complete against its larger title-history total.
            cache.UpsertXboxGames(account, [new XboxGame("t3", "Legacy", null, null, 5, 20, 50, 200)]);
            cache.SaveXboxSnapshot(account, new XboxSnapshot("t3",
                [Def(1), Def(2), Def(3)],
                new Dictionary<string, XboxAchievementState>
                {
                    [$"{scid}:1"] = State(1, true),
                    [$"{scid}:2"] = State(2, true),
                    [$"{scid}:3"] = State(3, false),
                }, t0, IsComplete: false));
            True(!XboxUnlockCompletion.Completes(
                cache.CountXboxUnlockedIncluding(account, "t3", "3"),
                cache.GetXboxAchTotal(account, "t3"),
                cache.AreXboxDefsComplete(account, "t3")));
        });
    }

    private static Task CheckGamerscoreZeroIsShownAsync()
    {
        var vmRoot = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App", "ViewModels");
        var item = File.ReadAllText(Path.Combine(vmRoot, "AchievementItemViewModel.cs"));
        var psn = File.ReadAllText(Path.Combine(vmRoot, "PsnViewModel.cs"));

        // Nullable, so "not applicable" and "worth zero" are different states.
        True(item.Contains("public int? Gamerscore { get; }", StringComparison.Ordinal));
        True(item.Contains("int? gamerscore, bool isPinnable)", StringComparison.Ordinal));

        // The badge renders for any non-null value, including 0...
        True(item.Contains(
            "GamerscoreText => Gamerscore is { } score ?", StringComparison.Ordinal));
        // ...and the old sentinel test, which blanked genuine 0 G rows, must be gone.
        True(!item.Contains("Gamerscore > 0", StringComparison.Ordinal));

        // Platforms without a Gamerscore concept pass null, never 0.
        True(item.Contains("gamerscore: null", StringComparison.Ordinal));
        True(psn.Contains("gamerscore: null", StringComparison.Ordinal));
        True(!item.Contains("gamerscore: 0", StringComparison.Ordinal));
        True(!psn.Contains("gamerscore: 0", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    private static async Task CheckWindowIconWiringAsync()
    {
        var appRoot = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        var csproj = File.ReadAllText(Path.Combine(appRoot, "AchievementTracker.App.csproj"));
        var mainWindow = File.ReadAllText(Path.Combine(appRoot, "MainWindow.xaml"));
        // The icon must be embedded as a WPF resource and set explicitly on the app's
        // user-facing window. WPF documents Window.Icon for title-bar, taskbar-button, and
        // Alt-Tab imagery. Since the drawer conversion (0.49.20) the main window is the
        // ONLY window with a taskbar presence — Settings is a panel hosted inside it.
        True(csproj.Contains(@"<Resource Include=""Assets\app.ico"" />", StringComparison.Ordinal));
        True(mainWindow.Contains(@"Icon=""/Assets/app.ico""", StringComparison.Ordinal));

        // The exe must also carry a Win32 icon resource for shell surfaces that
        // read the file rather than the window.
        True(csproj.Contains(@"<ApplicationIcon>Assets\app.ico</ApplicationIcon>", StringComparison.Ordinal));

        // The explicit AppUserModelID separately makes Shell grouping deterministic. Without one,
        // Windows uses Shell heuristics; under the observed `dotnet run` Debug launch the window
        // grouped with dotnet.exe despite the correct Window.Icon. Claim it before any window is
        // created because Windows caches a window's identity when first shown.
        var appStartup = File.ReadAllText(Path.Combine(appRoot, "App.xaml.cs"));
        var identity = File.ReadAllText(Path.Combine(appRoot, "TaskbarIdentity.cs"));
        True(appStartup.Contains("TaskbarIdentity.Apply();", StringComparison.Ordinal));
        // Sweep 2026-08 P7 (0.52.61): the bare needle was also satisfied by the extern
        // DECLARATION at the bottom of the file, so repointing Apply() at a no-op
        // delegate — the identity never claimed, Shell grouping back on heuristics —
        // left the pin green. This pin is the last link of a deliberate chain (the
        // Apply() call and its before-the-window ordering are asserted around it); pin
        // the full wiring line so Apply() provably reaches the native call.
        True(identity.Contains(
            "public static void Apply() => Apply(SetCurrentProcessExplicitAppUserModelID);",
            StringComparison.Ordinal));

        // Native lookup stays pinned to System32 (CA5392, D-L01 precedent).
        // Sweep 2026-08 P7 (0.52.61): "stays pinned" quantifies over EVERY [DllImport]
        // in the file, but the bare needle was satisfied by any ONE surviving attribute —
        // stripping it from a single import reopened the D-L01 planting surface with the
        // pin green. Count the attributes against the imports instead.
        var dllImports = CountOf(identity, "[DllImport(");
        True(dllImports > 0);
        Equal(dllImports, CountOf(
            identity, "[DefaultDllImportSearchPaths(DllImportSearchPath.System32)]"));

        // The identity string is a taskbar pinning/grouping key — changing it
        // between releases silently breaks the user's pinned entry. Re-keyed ONCE,
        // 16 August 2026, to match the project's published identity; the previous
        // value must never come back.
        True(identity.Contains(@"""TheFeeN_.AchievementTracker""", StringComparison.Ordinal));

        // The identity must be claimed before the window is constructed.
        var applyIndex = appStartup.IndexOf("TaskbarIdentity.Apply();", StringComparison.Ordinal);
        var windowIndex = appStartup.IndexOf("new MainWindow()", StringComparison.Ordinal);
        True(applyIndex >= 0 && windowIndex > applyIndex);

        // D3-L02: any failure in this cosmetic pre-dispatcher hint must be swallowed and logged.
        TaskbarIdentity.Apply(static _ =>
            throw new InvalidOperationException("Simulated taskbar identity failure."));

        // CR-L02: exercise the production native setter and read back the check process's exact
        // identity. This is process-local and disappears when the offline runner exits.
        TaskbarIdentity.Apply();
        var result = GetCurrentProcessExplicitAppUserModelID(out var appIdPointer);
        Equal(0, result);
        try
        {
            Equal(TaskbarIdentity.AppUserModelId, Marshal.PtrToStringUni(appIdPointer));
        }
        finally
        {
            Marshal.FreeCoTaskMem(appIdPointer);
        }

        // 0.52.1: an explicit AppUserModelID with NO shortcut registered anywhere ALSO obliges
        // the app to declare the taskbar button's relaunch icon/name/command — the Shell
        // otherwise guesses from fallbacks, observed for two weeks as the recurring blank
        // taskbar icon (Alt-Tab correct throughout, because it reads Window.Icon) and a
        // jump-list header showing the raw assembly name. The declaration must run once the
        // window handle exists; the pin is scoped to OnSourceInitialized per the 6 Aug sweep
        // convention.
        var windowCode = File.ReadAllText(Path.Combine(appRoot, "MainWindow.xaml.cs"));
        var sourceInit = windowCode.IndexOf(
            "protected override void OnSourceInitialized", StringComparison.Ordinal);
        True(sourceInit >= 0);
        var declareAt = windowCode.IndexOf(
            "TaskbarIdentity.DeclareRelaunch(", sourceInit, StringComparison.Ordinal);
        True(declareAt >= 0 && declareAt - sourceInit < 600);
        // The friendly name also fixes fallback surfaces that read FileDescription.
        True(csproj.Contains(
            "<AssemblyTitle>Achievement Tracker</AssemblyTitle>", StringComparison.Ordinal));

        // Live probe, CR-L02's pattern at window scope: declare against a real (hidden)
        // window handle and read every property back through a fresh store instance.
        // KNOWN LIMIT (proven by an injected break that did NOT break, 6 Aug 2026): this
        // probe cannot falsify Commit's absence — uncommitted values still round-trip
        // through a fresh store while the window lives. Commit stays on API contract, not
        // on this probe's authority.
        await RunOnStaAsync(() =>
        {
            var probeWindow = new System.Windows.Window { ShowInTaskbar = false };
            try
            {
                var handle = new System.Windows.Interop.WindowInteropHelper(probeWindow)
                    .EnsureHandle();
                TaskbarIdentity.DeclareRelaunch(handle);
                Equal($"\"{Environment.ProcessPath}\"", TaskbarIdentity.ReadRelaunchProperty(
                    handle, TaskbarIdentity.RelaunchCommandPid));
                Equal($"{Environment.ProcessPath},0", TaskbarIdentity.ReadRelaunchProperty(
                    handle, TaskbarIdentity.RelaunchIconResourcePid));
                Equal(TaskbarIdentity.DisplayName, TaskbarIdentity.ReadRelaunchProperty(
                    handle, TaskbarIdentity.RelaunchDisplayNamePid));
            }
            finally
            {
                probeWindow.Close();
            }
        });
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GetCurrentProcessExplicitAppUserModelID(out IntPtr appId);

    private static Task CheckUserAgentPolicyAsync()
    {
        // L-02: the product token is stable and the version is derived from the running
        // assembly — a hard-coded literal drifts from the real version (it shipped as
        // "0.1" for eleven minor versions).
        True(AppUserAgent.Value.StartsWith("AchievementTracker/", StringComparison.Ordinal));
        True(!AppUserAgent.Value.Equals("AchievementTracker/0.1", StringComparison.Ordinal));
        True(Version.TryParse(
            AppUserAgent.Value["AchievementTracker/".Length..], out _));

        // Both outbound clients must use the shared value; no hard-coded token remains.
        var root = FindRepositoryRoot();
        var appStartup = File.ReadAllText(Path.Combine(
            root, "src", "AchievementTracker.App", "App.xaml.cs"));
        var downloader = File.ReadAllText(Path.Combine(
            root, "src", "AchievementTracker.Core", "Services", "SafeImageDownloader.cs"));
        True(appStartup.Contains("AppUserAgent.Value", StringComparison.Ordinal));
        True(downloader.Contains("AppUserAgent.Value", StringComparison.Ordinal));
        True(!appStartup.Contains("AchievementTracker/0.1", StringComparison.Ordinal));
        True(!downloader.Contains("AchievementTracker/0.1", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    private static Task CheckCertificateRevocationWiringAsync()
    {
        // L-06, completing the 0.38.7 image-client work: the PSN no-redirect authenticator and
        // the shared platform client also enable revocation checking. A revocation lookup
        // failure surfaces as a transient network failure through the normal ApiFailureKind
        // taxonomy and cached data stays browsable, so this cannot brick the app offline.
        var root = FindRepositoryRoot();
        var authenticator = File.ReadAllText(Path.Combine(
            root, "src", "AchievementTracker.Core", "Psn", "PsnAuthenticator.cs"));
        var appStartup = File.ReadAllText(Path.Combine(
            root, "src", "AchievementTracker.App", "App.xaml.cs"));
        var downloader = File.ReadAllText(Path.Combine(
            root, "src", "AchievementTracker.Core", "Services", "SafeImageDownloader.cs"));
        True(authenticator.Contains("CheckCertificateRevocationList = true", StringComparison.Ordinal));
        True(appStartup.Contains("CheckCertificateRevocationList = true", StringComparison.Ordinal));
        True(downloader.Contains("CheckCertificateRevocationList = true", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    /// <summary>
    /// Code review PSR-10 (29 September 2026). Rpcs3Install.Profiles enumerated dev_hdd0\home with
    /// no catch, unlike its sibling Describe, so a drive dropping or refusing access between the
    /// check and the listing threw out of a Settings click to the fatal handler. It now answers
    /// an empty list. The listing is injected to fail. Deliberate break: the catch removed.
    /// </summary>
    private static Task CheckRpcs3ProfilesNeverThrowsAsync()
    {
        var dir = Path.Combine(Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        try
        {
            var install = Path.Combine(dir, "rpcs3");
            Directory.CreateDirectory(Path.Combine(install, "dev_hdd0", "home", "00000001", "trophy"));
            // The real listing still works.
            True(AchievementTracker.Core.Rpcs3.Rpcs3Install.Profiles(install).SequenceEqual(["00000001"]));
            // The drive drops, or access is refused, mid-listing.
            True(AchievementTracker.Core.Rpcs3.Rpcs3Install.Profiles(install,
                _ => throw new IOException("The device is not ready.")).Count == 0);
            True(AchievementTracker.Core.Rpcs3.Rpcs3Install.Profiles(install,
                _ => throw new UnauthorizedAccessException("Access is denied.")).Count == 0);
        }
        finally { DeleteCheckDirectory(dir); }
        return Task.CompletedTask;
    }

    /// <summary>
    /// Code review PSR-09, owner decision D3 (29 September 2026). The row is updated with a whole
    /// batch before any toast, so every trophy of a set-completing batch read the row as complete
    /// and said "100% COMPLETED!" (RPCS3 routinely twice: the last trophy and its platinum land in
    /// one read). One carries it now: the platinum if in the batch, else the last by unlock time.
    /// The PlayStation watcher's order (carrier, then trophies) is pinned in the fast-lane check.
    /// Deliberate breaks, one at a time: RPCS3 ignoring the carrier; PlayStation ignoring it.
    /// </summary>
    private static Task CheckOneCompletionToastPerBatchAsync() => RunOnDispatcherAsync(async () =>
    {
        var t = new DateTimeOffset(2026, 9, 29, 12, 0, 0, TimeSpan.Zero);
        Equal(1, UnlockCelebrations.CompletionCarrier([("gold", t), ("platinum", t)]));
        Equal(0, UnlockCelebrations.CompletionCarrier([("platinum", t.AddSeconds(-1)), ("gold", t)]));   // platinum wins
        Equal(1, UnlockCelebrations.CompletionCarrier([("bronze", t), ("gold", t.AddSeconds(5))]));
        Equal(0, UnlockCelebrations.CompletionCarrier([("bronze", t.AddSeconds(5)), ("gold", t)]));
        Equal(1, UnlockCelebrations.CompletionCarrier([("bronze", t), ("gold", t)]));                     // a tie: the later one
        Equal(-1, UnlockCelebrations.CompletionCarrier([]));
        var complete = UnlockCelebrations.Label(UnlockCelebrationKind.GameComplete, null);

        // RPCS3: the last gold and the platinum in one read: one completion toast, on the platinum.
        const string xml = """
            <trophyconf><title-name>Wolverine Trophies</title-name>
              <trophy id="000" hidden="no" ttype="P"><name>Platinum</name><detail>all</detail></trophy>
              <trophy id="001" hidden="no" ttype="B"><name>First</name><detail>one</detail></trophy>
              <trophy id="002" hidden="no" ttype="G"><name>Last</name><detail>two</detail></trophy>
            </trophyconf>
            """;
        const ulong tick = 63925529818909904;
        var dir = Path.Combine(Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        try
        {
            var install = Path.Combine(dir, "rpcs3");
            var setFolder = Path.Combine(install, "dev_hdd0", "home", "00000001", "trophy", "NPWR00501_00");
            Directory.CreateDirectory(setFolder);
            File.WriteAllBytes(Path.Combine(install, "rpcs3.exe"), []);
            File.WriteAllBytes(Path.Combine(setFolder, "TROPCONF.SFM"), Rpcs3ConfBytes(xml));
            File.WriteAllBytes(Path.Combine(setFolder, "TROPUSR.DAT"),
                Rpcs3UserBytes([(0, false, 0, 0), (1, true, tick, tick), (2, false, 0, 0)]));
            var cache = new CacheDb(Path.Combine(dir, "cache.db"));
            var toasts = new List<(string Name, string Celebration)>();
            var vm = new Rpcs3ViewModel
            {
                WatcherFactory = static (c, folder, p) => new AchievementTracker.Core.Rpcs3.Rpcs3Watcher(c, folder, p,
                    delay: static (_, ct) => Task.Delay(Timeout.Infinite, ct), windowTitle: static () => null),
                UnlockToastPresenter = (unlock, celebration) => toasts.Add((unlock.Def.DisplayName, celebration)),
            };
            try
            {
                await vm.InitializeAsync(new AppSettings { Rpcs3Folder = install }, cache);
                File.WriteAllBytes(Path.Combine(setFolder, "TROPUSR.DAT"), Rpcs3UserBytes(
                    [(0, true, tick + 20_000_000, tick + 20_000_000), (1, true, tick, tick), (2, true, tick + 10_000_000, tick + 10_000_000)]));
                await vm.RefreshLibraryCommand.ExecuteAsync(null);
                Equal(2, toasts.Count);
                Equal(1, toasts.Count(x => x.Celebration == complete));
                Equal(complete, toasts.Single(x => x.Name == "Platinum").Celebration);
            }
            finally
            {
                await vm.DisposeAsync();
            }
        }
        finally { DeleteCheckDirectory(dir); }

        // PlayStation: the watcher names the carrier, and only that trophy says it.
        var celebrations = new List<(string Name, string Celebration)>();
        AchievementTracker.App.Views.NotificationWindow.UnlockPresenterForChecks =
            (unlock, _, celebration) => celebrations.Add((unlock.Def.DisplayName, celebration));
        try
        {
            var psn = new PsnViewModel();
            psn.Games.Add(new PsnGameItemViewModel(new PsnGame("NPWR1_00", "trophy2", "Done", null, "PS5",
                DateTimeOffset.Now, 100, new PsnTrophyCounts(1, 0, 1, 1), new PsnTrophyCounts(1, 0, 1, 1))));
            var now = DateTimeOffset.Now;
            psn.OnCompletionCarrierChosen("NPWR1_00", 3);
            psn.OnTrophyEarned("NPWR1_00", new PsnTrophyDef(2, "gold", "Last gold", "d", "", false, null),
                new PsnTrophyState(2, true, now, 30, null));
            psn.OnTrophyEarned("NPWR1_00", new PsnTrophyDef(3, "platinum", "The platinum", "d", "", false, null),
                new PsnTrophyState(3, true, now, 10, null));
            Equal(2, celebrations.Count);
            Equal(1, celebrations.Count(x => x.Celebration == complete));
            Equal(complete, celebrations.Single(x => x.Name == "The platinum").Celebration);
        }
        finally
        {
            AchievementTracker.App.Views.NotificationWindow.UnlockPresenterForChecks = null;
        }
    });

    /// <summary>
    /// Code review PSR-08 (29 September 2026). ParamSfoTitle's bounds test ran in uint arithmetic,
    /// so a crafted PARAM.SFO wrapped past it: Slice got negative arguments and "Link to a game"
    /// closed the app, or a wrap that landed inside the file returned garbage as the title. Both
    /// shapes now read as "no title". Deliberate break: the uint sums restored.
    /// </summary>
    private static Task CheckParamSfoOffsetsCannotWrapAsync()
    {
        static byte[] Sfo(uint dataOffset, uint length)
        {
            var bytes = new byte[100];
            bytes[1] = (byte)'P'; bytes[2] = (byte)'S'; bytes[3] = (byte)'F';
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), 36);    // key table
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12), 60);   // data table
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16), 1);    // one entry
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(22), 0x0204);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24), length);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(32), dataOffset);
            "TITLE\0"u8.CopyTo(bytes.AsSpan(36));
            "Wolverine\0"u8.CopyTo(bytes.AsSpan(60));
            return bytes;
        }
        var read = AchievementTracker.Core.Rpcs3.Rpcs3InstalledGames.ParamSfoTitle;
        Equal("Wolverine", read(Sfo(0, 10)));                                // a well-formed file still reads
        // dataStart = 0x80000000 and length = 0x80000000: their uint sum wrapped to 0.
        True(read(Sfo(0x80000000 - 60, 0x80000000)) is null);
        // dataStart wraps to 10, inside the file: garbage, not a title.
        True(read(Sfo(uint.MaxValue - 60 + 1 + 10, 5)) is null);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Code review PSR-07 (29 September 2026). The watcher took its baseline AFTER the start-up
    /// rescan, so a trophy RPCS3 wrote while the rescan ran (after it read that set) was marked
    /// seen: not stored, not announced until the set's next write. The baseline now comes from
    /// before the rescan, and a set that moved since is read at once. The fixture writes the
    /// trophy inside the watcher factory, which runs after the rescan's read and before the
    /// watcher starts: exactly the review's window. Deliberate break: the watcher started without
    /// the baseline.
    /// </summary>
    private static Task CheckRpcs3TrophyDuringRescanIsReadAsync() => RunOnDispatcherAsync(async () =>
    {
        const string xml = """
            <trophyconf><title-name>Wolverine Trophies</title-name>
              <trophy id="000" hidden="no" ttype="B"><name>First</name><detail>one</detail></trophy>
              <trophy id="001" hidden="no" ttype="G"><name>Second</name><detail>two</detail></trophy>
            </trophyconf>
            """;
        const ulong tick = 63925529818909904;
        var dir = Path.Combine(Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        try
        {
            var install = Path.Combine(dir, "rpcs3");
            var setFolder = Path.Combine(install, "dev_hdd0", "home", "00000001", "trophy", "NPWR00501_00");
            var userFile = Path.Combine(setFolder, "TROPUSR.DAT");
            Directory.CreateDirectory(setFolder);
            File.WriteAllBytes(Path.Combine(install, "rpcs3.exe"), []);
            File.WriteAllBytes(Path.Combine(setFolder, "TROPCONF.SFM"), Rpcs3ConfBytes(xml));
            File.WriteAllBytes(userFile, Rpcs3UserBytes([(0, true, tick, tick), (1, false, 0, 0)]));
            File.SetLastWriteTimeUtc(userFile, DateTime.UtcNow.AddMinutes(-5));
            var cache = new CacheDb(Path.Combine(dir, "cache.db"));
            // The set is known already (a previous run), so a new trophy in it is announced.
            AchievementTracker.Core.Rpcs3.Rpcs3LibrarySync.Run(cache, install, "00000001");
            var toasts = new List<string>();
            var vm = new Rpcs3ViewModel
            {
                WatcherFactory = (c, folder, p) =>
                {
                    // RPCS3 writes "Second" now: after the rescan read the set, before the watcher starts.
                    File.WriteAllBytes(userFile, Rpcs3UserBytes([(0, true, tick, tick), (1, true, tick + 10_000_000, tick + 10_000_000)]));
                    File.SetLastWriteTimeUtc(userFile, DateTime.UtcNow);
                    return new AchievementTracker.Core.Rpcs3.Rpcs3Watcher(c, folder, p,
                        delay: static (span, ct) => span == AchievementTracker.Core.Rpcs3.Rpcs3Watcher.Settle
                            ? Task.CompletedTask
                            : Task.Delay(Timeout.Infinite, ct),
                        windowTitle: static () => null);
                },
                UnlockToastPresenter = (unlock, _) => toasts.Add(unlock.Def.DisplayName),
            };
            try
            {
                await vm.InitializeAsync(new AppSettings { Rpcs3Folder = install }, cache);
                await WaitForConditionAsync(() => toasts.Count > 0, "the trophy written during the rescan");
                True(toasts.SequenceEqual(["Second"]));
            }
            finally
            {
                await vm.DisposeAsync();
            }
        }
        finally { DeleteCheckDirectory(dir); }
    });

    /// <summary>
    /// Code review PSR-06 (29 September 2026). A Rescan he asks for that stores a newly earned
    /// trophy before the watcher's settled read announced nothing: the watcher then found the
    /// trophy already stored, so the pop-up, the in-app banner and the unread badge were lost.
    /// A manual rescan now announces what it stores; the start-up rescan still announces nothing.
    /// The watcher is parked (its settle wait never ends) so only the rescan can store.
    /// Deliberate break: RefreshLibrary without announce.
    /// </summary>
    private static Task CheckRpcs3ManualRescanAnnouncesAsync() => RunOnDispatcherAsync(async () =>
    {
        const string xml = """
            <trophyconf><title-name>Wolverine Trophies</title-name>
              <trophy id="000" hidden="no" ttype="B"><name>First</name><detail>one</detail></trophy>
              <trophy id="001" hidden="no" ttype="G"><name>Second</name><detail>two</detail></trophy>
            </trophyconf>
            """;
        const ulong tick = 63925529818909904;
        var dir = Path.Combine(Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        try
        {
            var install = Path.Combine(dir, "rpcs3");
            var setFolder = Path.Combine(install, "dev_hdd0", "home", "00000001", "trophy", "NPWR00501_00");
            Directory.CreateDirectory(setFolder);
            File.WriteAllBytes(Path.Combine(install, "rpcs3.exe"), []);
            File.WriteAllBytes(Path.Combine(setFolder, "TROPCONF.SFM"), Rpcs3ConfBytes(xml));
            File.WriteAllBytes(Path.Combine(setFolder, "TROPUSR.DAT"), Rpcs3UserBytes([(0, true, tick, tick), (1, false, 0, 0)]));
            var cache = new CacheDb(Path.Combine(dir, "cache.db"));
            var toasts = new List<string>();
            var banners = new List<string>();
            var vm = new Rpcs3ViewModel
            {
                WatcherFactory = static (c, folder, p) => new AchievementTracker.Core.Rpcs3.Rpcs3Watcher(c, folder, p,
                    delay: static (_, ct) => Task.Delay(Timeout.Infinite, ct), windowTitle: static () => null),
                UnlockToastPresenter = (unlock, _) => toasts.Add(unlock.Def.DisplayName),
            };
            vm.InAppAchievementUnlocked += info => banners.Add(info.AchievementName);
            try
            {
                // Start-up: the set is new, and what is on disk is never announced.
                await vm.InitializeAsync(new AppSettings { Rpcs3Folder = install }, cache);
                Equal(0, toasts.Count);
                Equal(0, banners.Count);

                // He earns "Second" and presses Rescan before the watcher has read it.
                File.WriteAllBytes(Path.Combine(setFolder, "TROPUSR.DAT"),
                    Rpcs3UserBytes([(0, true, tick, tick), (1, true, tick + 10_000_000, tick + 10_000_000)]));
                await vm.RefreshLibraryCommand.ExecuteAsync(null);
                True(toasts.SequenceEqual(["Second"]));
                Equal(1, banners.Count);

                // Nothing new: a second Rescan announces nothing.
                await vm.RefreshLibraryCommand.ExecuteAsync(null);
                Equal(1, toasts.Count);
            }
            finally
            {
                await vm.DisposeAsync();
            }
        }
        finally { DeleteCheckDirectory(dir); }
    });

    /// <summary>
    /// Code review UIX-07 (easy item 45, 0.55.123): a dialog asked for while another is open
    /// waits its turn and gets its OWN answer; it used to receive the open one's. Deliberate
    /// breaks, each red alone: the second request handed the first's task; the queue skipped
    /// (nothing shown next); answers delivered out of order.
    /// </summary>
    private static async Task CheckDialogQueueAnswersEachDialogAsync()
    {
        var queue = new AchievementTracker.App.DialogQueue();
        var notice = new AchievementTracker.App.AppDialog("Notice", "Something happened", "OK", CancelText: null);
        var confirm = new AchievementTracker.App.AppDialog("Update", "Update now?", "Update and restart");
        var first = queue.Request(notice, out var showFirst);
        True(showFirst);
        var second = queue.Request(confirm, out var showSecond);
        True(!showSecond);                       // waits behind the notice
        True(!ReferenceEquals(first, second));
        Equal(notice, queue.Open);

        // OK on the notice answers the NOTICE only; the confirm comes up next, unanswered.
        Equal(confirm, queue.Answer(true));
        True(first.IsCompleted && await first);
        True(!second.IsCompleted);
        Equal(confirm, queue.Open);

        // Cancel on the confirm is the confirm's answer: never the notice's OK.
        True(queue.Answer(false) is null);
        True(second.IsCompleted && !await second);
        True(queue.Open is null);
        True(queue.Answer(true) is null);        // nothing open: nothing happens
    }

    /// <summary>
    /// Code review PSR-17 (easy item 34, 0.55.112): the RPCS3 folder is read off the UI thread.
    /// The watcher's folder check and start run on a worker, a stop waits for a start still
    /// running before disposing, and vfs.yml is remembered per folder until a rescan reads it
    /// again. Deliberate breaks, each red alone: the folder check on the UI thread; the start on
    /// the UI thread; the stop not waiting for the start; the memo bypassed; a rescan not
    /// refreshing it.
    /// </summary>
    private static Task CheckRpcs3FolderReadsLeaveTheUiThreadAsync() => RunOnDispatcherAsync(async () =>
    {
        const string xml = """
            <trophyconf version="1.1" policy="large"><npcommid>NPWR00501_00</npcommid><title-name>Set</title-name>
            <trophy id="000" hidden="no" ttype="B" pid="-1"><name>First</name><detail>d</detail></trophy></trophyconf>
            """;
        var dir = Path.Combine(Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        try
        {
            var install = Path.Combine(dir, "rpcs3");
            var setFolder = Path.Combine(install, "dev_hdd0", "home", "00000001", "trophy", "NPWR00501_00");
            Directory.CreateDirectory(setFolder);
            File.WriteAllBytes(Path.Combine(install, "rpcs3.exe"), []);
            File.WriteAllBytes(Path.Combine(setFolder, "TROPCONF.SFM"), Rpcs3ConfBytes(xml));
            File.WriteAllBytes(Path.Combine(setFolder, "TROPUSR.DAT"), Rpcs3UserBytes([(0, false, 0, 0)]));

            // The memo: a vfs.yml written after the first answer is read only by a refresh.
            var first = AchievementTracker.Core.Rpcs3.Rpcs3Install.DevHdd0(install);
            Equal(Path.Combine(install, "dev_hdd0"), first);
            Directory.CreateDirectory(Path.Combine(install, "config"));
            File.WriteAllText(Path.Combine(install, "config", "vfs.yml"), "/dev_hdd0/: $(EmulatorDir)moved/\n");
            Equal(first, AchievementTracker.Core.Rpcs3.Rpcs3Install.DevHdd0(install));
            True(AchievementTracker.Core.Rpcs3.Rpcs3Install.RefreshDevHdd0(install).EndsWith("moved" + Path.DirectorySeparatorChar, StringComparison.Ordinal));
            File.Delete(Path.Combine(install, "config", "vfs.yml"));

            var uiThread = Environment.CurrentManagedThreadId;
            var checkThread = -1;
            var startThread = -1;
            var releaseStart = new ManualResetEventSlim(false);
            var startEntered = new ManualResetEventSlim(false);
            var cache = new CacheDb(Path.Combine(dir, "cache.db"));
            var vm = new Rpcs3ViewModel
            {
                WatcherFactory = static (c, folder, p) => new AchievementTracker.Core.Rpcs3.Rpcs3Watcher(c, folder, p,
                    delay: static (_, ct) => Task.Delay(Timeout.Infinite, ct), windowTitle: static () => null),
                UnlockToastPresenter = static (_, _) => { },
                FolderCheck = folder =>
                {
                    checkThread = Environment.CurrentManagedThreadId;
                    return AchievementTracker.Core.Rpcs3.Rpcs3Install.IsInstallFolder(folder);
                },
                WatcherStarter = (watcher, baseline) =>
                {
                    startThread = Environment.CurrentManagedThreadId;
                    startEntered.Set();
                    releaseStart.Wait(TimeSpan.FromSeconds(10));
                    watcher.Start(baseline);
                },
            };
            Task? init = null;
            Task? stop = null;
            try
            {
                // The memo still says "moved" (that vfs.yml is gone): the rescan must read again.
                init = vm.InitializeAsync(new AppSettings { Rpcs3Folder = install }, cache);
                await WaitForConditionAsync(() => startEntered.IsSet, "the watcher start");
                True(checkThread > 0 && checkThread != uiThread);
                True(startThread > 0 && startThread != uiThread);
                Equal(1, vm.Games.Count);   // the rescan read the default folder again

                // A stop while the start still runs waits for it, then disposes.
                stop = vm.DisposeAsync().AsTask();
                await Task.Delay(200);
                True(!stop.IsCompleted);
                releaseStart.Set();
                await stop;
                await init;
            }
            finally
            {
                releaseStart.Set();
                if (init is not null) try { await init; } catch (ObjectDisposedException) { }
                if (stop is null) await vm.DisposeAsync();
            }
        }
        finally { DeleteCheckDirectory(dir); }
    });

    /// <summary>
    /// Code review PSR-04 (29 September 2026). The follower spotted an RPCS3 restart only by the
    /// log getting shorter. A new run whose log had already outgrown the old position was read
    /// from the middle: its own Title/Serial lines were skipped, and its trophy set was linked to
    /// the PREVIOUS game. The header (with its per-run "Current Time:" line) now identifies the
    /// run. Deliberate break: the header comparison ignored.
    /// </summary>
    private static Task CheckRpcs3LogFollowerSeesNewRunAsync()
    {
        static string Header(string time) =>
            "RPCS3 v0.0.42-20031-d08d568d Alpha | master\nArchitecture: x64\n" +
            $"Current Time: {time}\nInitialization times before main(): 0.261257\n";
        var filler = string.Concat(Enumerable.Repeat("·A 0:00:01.000000 RSX: filler line for the check\n", 20));
        var dir = Path.Combine(Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        try
        {
            var install = Path.Combine(dir, "rpcs3");
            var logPath = Path.Combine(install, "log", "RPCS3.log");
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            // Run 1: Killzone booted, no trophy context yet.
            File.WriteAllText(logPath, Header("2026-09-21T20:54:22") +
                "·! 0:00:25.174286 SYS: Title: Killzone®2\n" +
                "·! 0:00:25.174288 SYS: Serial: BCES00081\n" + filler);
            var follower = new AchievementTracker.Core.Rpcs3.Rpcs3LogFollower(install);
            Equal(0, follower.ReadNewLinks().Count);

            // Run 2, first seen after it has outgrown run 1's log: Wolverine, then its trophy set.
            File.WriteAllText(logPath, Header("2026-09-21T21:40:03") +
                "·! 0:13:07.578774 SYS: Title: X-Men Origins: Wolverine\n" +
                "·! 0:13:07.578784 SYS: Serial: BLES00150\n" + filler + filler +
                "·W 0:13:28.169382 {PPU[0x1000000] Thread (main_thread) [HLE:0x023b0bc4, LR:0x01a94dbc]} sceNpTrophy: sceNpTrophyCreateContext(): commId = { data='NPWR00501', term='' (0x0), num=0, dummy=0 }\n");
            var link = follower.ReadNewLinks().Single();
            Equal("NPWR00501_00", link.NpCommId);
            Equal("BLES00150", link.Serial);                 // NOT Killzone's
            Equal("X-Men Origins: Wolverine", link.GameName);

            // The same run growing is not a restart: nothing is re-read.
            File.AppendAllText(logPath, filler);
            Equal(0, follower.ReadNewLinks().Count);
        }
        finally { DeleteCheckDirectory(dir); }
        return Task.CompletedTask;
    }

    /// <summary>
    /// Code review PSR-02 (29 September 2026). The RPCS3 log follower runs every 5 seconds while
    /// RPCS3 is set up and allocated a fresh 1 MB block (Large Object Heap) every time, even with
    /// nothing appended: steady gen 2 pressure on the whole WPF heap. Idle reads now allocate
    /// next to nothing, and a read with new lines borrows the block from the pool. Measured on
    /// this thread's allocation counter. Deliberate breaks, one at a time: the nothing-appended
    /// return removed and the block back to `new byte[BlockSize]`.
    /// </summary>
    private static Task CheckRpcs3LogFollowerIdleIsCheapAsync()
    {
        var dir = Path.Combine(Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        try
        {
            var install = Path.Combine(dir, "rpcs3");
            var logPath = Path.Combine(install, "log", "RPCS3.log");
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            File.WriteAllText(logPath,
                "·! 0:00:25.174286 SYS: Title: Killzone®2\n" +
                "·! 0:00:25.174288 SYS: Serial: BCES00081\n");
            var follower = new AchievementTracker.Core.Rpcs3.Rpcs3LogFollower(install);
            Equal(0, follower.ReadNewLinks().Count);   // the first read takes the file

            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 20; i++) Equal(0, follower.ReadNewLinks().Count);
            var idle = GC.GetAllocatedBytesForCurrentThread() - before;
            // Twenty idle reads: a file handle and a list each, nowhere near one 1 MB block.
            True(idle < 1_000_000);

            // Reading still works, and a read with new lines no longer allocates a block of its own.
            File.AppendAllText(logPath,
                "·W 0:00:40.295141 {PPU[0x1000015] Thread (Trophy System Init Thread) [HLE:0x01220bc4, LR:0x00bcd3ac]} sceNpTrophy: sceNpTrophyCreateContext(): commId = { data='NPWR00153', term='' (0x0), num=0, dummy=0 }\n");
            before = GC.GetAllocatedBytesForCurrentThread();
            Equal("NPWR00153_00", follower.ReadNewLinks().Single().NpCommId);
            True(GC.GetAllocatedBytesForCurrentThread() - before < 1_000_000);
        }
        finally { DeleteCheckDirectory(dir); }
        return Task.CompletedTask;
    }

    /// <summary>
    /// Code review XBX-21, owner decision D9 (29 September 2026). Every game load began with a
    /// transient "no group" that reset the "Required for Mythic" filter to All, so the chosen
    /// radio never survived a switch, even to a game that has a group. Now the filter stays when
    /// the next game has a group and falls back to All only on the final answer. Deliberate
    /// break: the load's opening clear falling back again.
    /// </summary>
    private static Task CheckMythicFilterSurvivesSwitchAsync() => RunOnDispatcherAsync(() => WithCacheAsync(async cache =>
    {
        const string Xuid = "2533274800000021";
        const string Achv = """
            {"content":{"achievements":[
              {"id":"1","serviceConfigId":"s","name":"One","progressState":"Achieved","progression":{"timeUnlocked":"2026-09-01T10:00:00Z"},"rewards":[{"type":"Gamerscore","value":"10"}]},
              {"id":"2","serviceConfigId":"s","name":"Two","progressState":"NotStarted","progression":{"timeUnlocked":"0001-01-01T00:00:00Z"},"rewards":[{"type":"Gamerscore","value":"10"}]},
              {"id":"3","serviceConfigId":"s","name":"Three","progressState":"NotStarted","progression":{"timeUnlocked":"0001-01-01T00:00:00Z"},"rewards":[{"type":"Gamerscore","value":"10"}]}],
             "pagingInfo":{"continuationToken":null,"totalRecords":3}},"code":200}
            """;
        var handler = new PathRoutedJsonHandler(path =>
            path.Contains("/x360/", StringComparison.OrdinalIgnoreCase)
                ? """{"content":{"achievements":[]},"code":200}"""
                : path.Contains("/t4", StringComparison.Ordinal)
                    ? """{"content":"not a list","code":200}"""
                : path.Contains("achievements", StringComparison.OrdinalIgnoreCase)
                    ? Achv
                    : """{"content":{"titles":[]},"code":200}""");
        var when = new DateTimeOffset(2026, 9, 29, 12, 0, 0, TimeSpan.Zero);
        cache.UpsertXboxGames(Xuid,
        [
            new XboxGame("t1", "First", null, when, 1, 3, 10, 30),
            new XboxGame("t2", "Second", null, when, 1, 3, 10, 30),
            new XboxGame("t3", "No group", null, when, 1, 3, 10, 30),
            new XboxGame("t4", "Fails to load", null, when, 1, 3, 10, 30),
        ]);
        cache.SaveXboxGroupReport(Xuid, GroupReport("t1", XboxGroupReport.SourceXboxLive, when,
            new XboxAchievementGroup("g1", "BaseGame", ["1", "2"], ["1"], false, null)));
        cache.SaveXboxGroupReport(Xuid, GroupReport("t2", XboxGroupReport.SourceXboxLive, when,
            new XboxAchievementGroup("g1", "BaseGame", ["1", "3"], ["1"], false, null)));
        var settings = new AppSettings { XboxXuid = Xuid, XboxAutoSyncPaused = true };
        SettingsStore.SetXboxApiKey(settings, "key");
        await using var xbox = new XboxViewModel
        {
            ClientFactory = _ => new OpenXblClient(new HttpClient(handler), "key",
                new XboxRequestScheduler(burstCapacity: 1000, requestsPerHour: 1_000_000)),
            NowPlayingToastPresenter = static (_, _, _, _) => { },
        };
        await xbox.InitializeAsync(settings, cache);
        await WaitForConditionAsync(() => xbox.Games.Count == 4, "the cached library rows");
        XboxGameItemViewModel Row(string id) => xbox.Games.Single(g => g.TitleId == id);

        xbox.SelectedGame = Row("t1");
        await WaitForConditionAsync(() => xbox.Achievements.Count == 3 && xbox.HasMythicGroup && !xbox.IsBusy, "the first pane");
        xbox.SetFilterCommand.Execute(XboxMythic.FilterMode);

        // A game that has a group: the filter stays, and applies to the new group.
        xbox.SelectedGame = Row("t2");
        await WaitForConditionAsync(() => xbox.Achievements.Count == 3 && xbox.HasMythicGroup && !xbox.IsBusy, "the second pane");
        Equal(XboxMythic.FilterMode, xbox.FilterMode);
        var shown = xbox.AchievementsView.Cast<AchievementItemViewModel>().Select(a => a.ApiName).OrderBy(a => a).ToList();
        Equal("1,3", string.Join(",", shown));

        // A game with none: the hidden radio's filter falls back to All.
        xbox.SelectedGame = Row("t3");
        await WaitForConditionAsync(() => xbox.Achievements.Count == 3 && !xbox.IsBusy, "the group-less pane");
        True(!xbox.HasMythicGroup);
        Equal("All", xbox.FilterMode);

        // A load that fails before it can read a group still falls back (the load's finally).
        xbox.SelectedGame = Row("t1");
        await WaitForConditionAsync(() => xbox.Achievements.Count == 3 && xbox.HasMythicGroup && !xbox.IsBusy, "the first pane again");
        xbox.SetFilterCommand.Execute(XboxMythic.FilterMode);
        xbox.SelectedGame = Row("t4");
        await WaitForConditionAsync(() => !xbox.IsBusy && xbox.Achievements.Count == 0, "the failed load");
        Equal("All", xbox.FilterMode);
    }));

    /// <summary>
    /// Code review XBX-20 (29 September 2026). The Xbox unlock handler runs through
    /// Dispatcher.Invoke on the real-time receive thread and showed the toast LAST, after a
    /// settings-file save and the Gamerscore repair write (a concurrent sync can hold the write
    /// lock for seconds). Now it reads, toasts, then writes. The toast seam records what had been
    /// written when it fired. Deliberate break: the Gamerscore repair back in front of the toast.
    /// </summary>
    private static Task CheckXboxToastPrecedesWritesAsync() => RunOnDispatcherAsync(() => WithCacheAsync(async cache =>
    {
        const string xuid = "2533274800000020";
        var now = DateTimeOffset.UtcNow;
        static XboxAchievementDef Def(string id) => new(id, "scid", $"Ach {id}", "d", "l", false, "", 10, null);
        cache.UpsertXboxGames(xuid, [new XboxGame("t1", "Halo", null, now, 1, 2, 10, 20)]);
        cache.SaveXboxSnapshot(xuid, new XboxSnapshot("t1", [Def("1"), Def("2")],
            new Dictionary<string, XboxAchievementState>(StringComparer.OrdinalIgnoreCase)
            {
                ["scid:1"] = new("1", "scid", "achieved", now.AddDays(-1), null, null),
                ["scid:2"] = new("2", "scid", "notStarted", null, null, null),
            }, now));
        var settings = new AppSettings { XboxXuid = xuid, XboxAutoSyncPaused = true, XboxGamerscore = 1000 };
        SettingsStore.SetXboxApiKey(settings, "key");
        SettingsStore.Save(settings);
        var handler = new PathRoutedJsonHandler(path =>
            path.Contains("/x360/", StringComparison.OrdinalIgnoreCase)
                ? """{"content":{"achievements":[]},"code":200}"""
                : """{"content":{"titles":[]},"code":200}""");

        await using var xbox = new XboxViewModel
        {
            ClientFactory = _ => new OpenXblClient(new HttpClient(handler), "key",
                new XboxRequestScheduler(burstCapacity: 1000, requestsPerHour: 1_000_000)),
            NowPlayingToastPresenter = static (_, _, _, _) => { },
        };
        await xbox.InitializeAsync(settings, cache);
        if (!xbox.Games.Any(g => g.TitleId == "t1"))
            xbox.Games.Add(new XboxGameItemViewModel(new XboxGame("t1", "Halo", null, now, 1, 2, 10, 20)));

        int? scoreAtToast = null;
        int? gamerscoreOnDiskAtToast = null;
        AchievementTracker.App.Views.NotificationWindow.UnlockPresenterForChecks = (_, _, _) =>
        {
            scoreAtToast = cache.GetXboxGames(xuid).Single(g => g.TitleId == "t1").ScoreEarned;
            gamerscoreOnDiskAtToast = SettingsStore.Load().XboxGamerscore;
        };
        try
        {
            xbox.OnAchievementUnlocked("t1", Def("2"), DateTimeOffset.Now);
        }
        finally
        {
            AchievementTracker.App.Views.NotificationWindow.UnlockPresenterForChecks = null;
        }
        Equal(10, scoreAtToast ?? -1);              // nothing written before the toast
        Equal(1000, gamerscoreOnDiskAtToast ?? -1);
        Equal(20, cache.GetXboxGames(xuid).Single(g => g.TitleId == "t1").ScoreEarned);   // written after
        Equal(1010, SettingsStore.Load().XboxGamerscore ?? -1);
        SettingsStore.Save(new AppSettings());
    }));

    /// <summary>
    /// Code review XBX-15 (29 September 2026). A degraded snapshot's status line ends with CR-12's
    /// partial caveat, and the ownership rule required an exact tracking note, so the line read
    /// as foreign: a coverage change left "Tracking unlocks in real time." standing, and a newly
    /// covered title never upgraded "Checking … every 60 s.". The rule now looks past the caveat
    /// and a repaint keeps it (the snapshot on screen is still partial). Deliberate breaks, one
    /// at a time: IsTrackingNote without the strip; the repaint dropping the caveat.
    /// </summary>
    private static Task CheckPartialTrackingLineIsOwnedAsync()
    {
        var partial = SnapshotStatusText.PartialNote(false);
        const string neutral = "Xbox: neutral line";
        True(SnapshotStatusText.IsTrackingNote("Tracking unlocks in real time." + partial));
        True(SnapshotStatusText.IsTrackingNote("Checking for new unlocks every 60 s." + partial));
        True(!SnapshotStatusText.IsTrackingNote("Something else entirely." + partial));

        // Coverage arrives: the 60 s line becomes the real-time line, caveat kept.
        Equal("Tracking unlocks in real time." + partial,
            XboxPollStatus.CoverageRepaint("Checking for new unlocks every 60 s." + partial,
                "Tracking unlocks in real time.", neutral));
        // Coverage lost: the stale real-time claim goes, the caveat stays (the 0.52.66 rule).
        Equal(SnapshotStatusText.PartialCaveat,
            XboxPollStatus.CoverageRepaint("Tracking unlocks in real time." + partial, "", neutral));
        // That bare caveat is still ours: the next gain repaints it, caveat kept.
        True(SnapshotStatusText.IsTrackingNote(SnapshotStatusText.PartialCaveat));
        Equal("Tracking unlocks in real time." + partial,
            XboxPollStatus.CoverageRepaint(SnapshotStatusText.PartialCaveat, "Tracking unlocks in real time.", neutral));
        // Foreign text with the same tail is still foreign.
        True(XboxPollStatus.CoverageRepaint("Something else entirely." + partial, "Tracking unlocks in real time.", neutral) is null);
        // A complete snapshot's line gains no caveat.
        Equal("Tracking unlocks in real time.",
            XboxPollStatus.CoverageRepaint("Checking for new unlocks every 60 s.", "Tracking unlocks in real time.", neutral));
        return Task.CompletedTask;
    }

    /// <summary>
    /// Code review XBX-12 (29 September 2026). The contract-6 group client built a bare
    /// HttpClient (no revocation check, no User-Agent, cookies on) while carrying the XSTS
    /// header, and the revocation check above could not see it: it pins three named files. Now
    /// the client uses the sign-in's hardened factory, proven on the live object, and a sweep of
    /// every production source file makes any NEW client construction visible. Deliberate
    /// breaks, one at a time: the client back to a bare HttpClient; a new unhardened client in a
    /// file the old check never read.
    /// </summary>
    private static Task CheckEveryHttpClientIsHardenedAsync()
    {
        const System.Reflection.BindingFlags Private =
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var client = new XboxLiveAchievementsClient(_ => Task.FromResult("XBL3.0 x=u;t"));
        var http = (HttpClient)typeof(XboxLiveAchievementsClient).GetField("_http", Private)!.GetValue(client)!;
        True(http.DefaultRequestHeaders.UserAgent.ToString() == AppUserAgent.Value);
        var handler = typeof(HttpMessageInvoker).GetField("_handler", Private)?.GetValue(http) as HttpClientHandler;
        True(handler is { CheckCertificateRevocationList: true, UseCookies: false });

        // Every production file that builds an HttpClient enables revocation checking there or
        // takes the sign-in's factory. Checks-only code (fixtures) is out of scope.
        var root = FindRepositoryRoot();
        var construction = new System.Text.RegularExpressions.Regex(
            @"new\s+HttpClient\s*\(|HttpClient\s+\w+\s*=\s*new\s*\(");
        var unhardened = new List<string>();
        foreach (var project in new[] { "AchievementTracker.Core", "AchievementTracker.App" })
        {
            foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src", project), "*.cs", SearchOption.AllDirectories))
            {
                if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                    || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                    continue;
                var text = File.ReadAllText(file);
                if (!construction.IsMatch(text)) continue;
                if (!text.Contains("CheckCertificateRevocationList = true", StringComparison.Ordinal)
                    && !text.Contains("XboxLiveAuth.CreateDefaultHttp()", StringComparison.Ordinal))
                    unhardened.Add(Path.GetFileName(file));
            }
        }
        if (unhardened.Count > 0)
            throw new InvalidOperationException($"HttpClient built without revocation checking in: {string.Join(", ", unhardened)}");
        return Task.CompletedTask;
    }

    private static SqliteConnection OpenUnpooledCache(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ToString());
        connection.Open();
        return connection;
    }

    private static Task CheckSteamCacheScopingAsync()
    {
        WithCache(cache =>
        {
            const string accountA = "76561198000000001";
            const string accountB = "76561198000000002";
            const uint appId = 42;
            var unlockedAt = DateTimeOffset.UtcNow.AddHours(-1);
            var defA = new AchievementDef("shared", "Account A achievement", "", false, "", "");
            var defB = new AchievementDef("shared", "Account B achievement", "", false, "", "");

            cache.UpsertOwnedGames(accountA, [new OwnedGame(appId, "Account A game", 10, null)]);
            cache.UpsertOwnedGames(accountB, [new OwnedGame(appId, "Account B game", 20, null)]);
            Equal("Account A game", cache.GetOwnedGames(accountA).Single().Name);
            Equal("Account B game", cache.GetOwnedGames(accountB).Single().Name);

            cache.SaveSnapshot(accountA, new GameAchievementSnapshot(
                appId, [defA],
                new Dictionary<string, PlayerAchievement> { ["shared"] = new("shared", true, unlockedAt) },
                new Dictionary<string, double> { ["shared"] = 25 }, DateTimeOffset.UtcNow));
            cache.SaveSnapshot(accountB, new GameAchievementSnapshot(
                appId, [defB],
                new Dictionary<string, PlayerAchievement> { ["shared"] = new("shared", false, null) },
                new Dictionary<string, double> { ["shared"] = 75 }, DateTimeOffset.UtcNow));

            var a = cache.TryLoadSnapshot(accountA, appId)!;
            var b = cache.TryLoadSnapshot(accountB, appId)!;
            True(a.PlayerState["shared"].Unlocked);
            True(!b.PlayerState["shared"].Unlocked);
            Equal("Account A achievement", a.Defs.Single().DisplayName);
            Equal("Account B achievement", b.Defs.Single().DisplayName);

            cache.SetPinned(accountA, appId, "shared", true);
            True(cache.GetPins(accountA, appId).Contains("shared"));
            True(!cache.GetPins(accountB, appId).Contains("shared"));

            True(cache.RecordUnlock(accountA, appId, "shared", unlockedAt));
            True(!cache.RecordUnlock(accountA, appId, "shared", unlockedAt));
            True(cache.RecordUnlock(accountB, appId, "shared", unlockedAt));

            cache.UpdateGameCounts(accountA, appId, 1, 1);
            cache.UpdateGameCounts(accountB, appId, 0, 1);
            Equal(1, cache.GetGameSyncInfo(accountA)[appId].Unlocked);
            Equal(0, cache.GetGameSyncInfo(accountB)[appId].Unlocked);

            // Switching away and back must reveal the original account's data.
            Equal("Account A game", cache.GetOwnedGames(accountA).Single().Name);
            True(cache.TryLoadSnapshot(accountA, appId)!.PlayerState["shared"].Unlocked);
        });
        return Task.CompletedTask;
    }

    private static Task CheckSteamCacheMigrationAsync()
    {
        const string accountA = "76561198000000001";
        const string accountB = "76561198000000002";
        var dir = Path.Combine(Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "cache.db");
        Directory.CreateDirectory(dir);
        try
        {
            _ = new CacheDb(path); // Create the legacy schema without adopting it yet.
            using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString()))
            {
                conn.Open();
                using var seed = conn.CreateCommand();
                seed.CommandText = """
                    INSERT INTO games(app_id, name, playtime_minutes, last_synced, last_played, ach_unlocked, ach_total)
                        VALUES (42, 'Legacy game', 12, 100, 99, 1, 1);
                    INSERT INTO achievement_defs(app_id, api_name, display_name, description, hidden, icon_url, icon_gray_url, global_percent)
                        VALUES (42, 'legacy', 'Legacy achievement', '', 0, '', '', 50);
                    INSERT INTO player_achievements(app_id, api_name, unlocked, unlock_time)
                        VALUES (42, 'legacy', 1, 100);
                    INSERT INTO unlock_history(app_id, api_name, unlocked_at) VALUES (42, 'legacy', 100);
                    INSERT INTO pinned_achievements(app_id, api_name) VALUES (42, 'legacy');
                    """;
                seed.ExecuteNonQuery();
            }

            var migrated = new CacheDb(path, accountA);
            Equal("Legacy game", migrated.GetOwnedGames(accountA).Single().Name);
            True(migrated.TryLoadSnapshot(accountA, 42)!.PlayerState["legacy"].Unlocked);
            True(migrated.GetPins(accountA, 42).Contains("legacy"));
            True(!migrated.RecordUnlock(accountA, 42, "legacy", DateTimeOffset.UtcNow));

            // The one-time migration marker prevents legacy rows being claimed by a later account.
            var reopenedAsB = new CacheDb(path, accountB);
            Equal(0, reopenedAsB.GetOwnedGames(accountB).Count);
            Equal(null, reopenedAsB.TryLoadSnapshot(accountB, 42));
            Equal("Legacy game", reopenedAsB.GetOwnedGames(accountA).Single().Name);
        }
        finally
        {
            DeleteCheckDirectory(dir);
        }
        return Task.CompletedTask;
    }

    private static async Task CheckXbox360PhysicalRequestCostAsync()
    {
        const string modern =
            """{"content":{"achievements":[],"pagingInfo":{"continuationToken":null,"totalRecords":0}},"code":200}""";
        const string definitions = """
            {"content":{"achievements":[
              {"id":1,"titleId":42,"name":"One","unlocked":false,"unlockedOnline":false,
               "isSecret":false,"gamerscore":10,"description":"","lockedDescription":"","timeUnlocked":"2002-01-01T00:00:00Z"}
            ]},"code":200}
            """;
        const string earned = """{"content":{"achievements":[]},"code":200}""";
        var handler = new SequencedJsonHandler(modern, definitions, earned, modern, definitions, earned);
        var client = new OpenXblClient(new HttpClient(handler), "not-a-real-key");

        await client.GetAchievementsAsync("acct", "42", expectedTotal: 1);
        var afterDiscovery = handler.RequestedPaths.Count;
        await client.GetAchievementsAsync("acct", "42", expectedTotal: 1);
        var secondPollCost = handler.RequestedPaths.Count - afterDiscovery;

        Equal(1, secondPollCost);
    }

    private static async Task CheckXboxHourlyBudgetAsync()
    {
        long milliseconds = 0;
        var scheduler = new XboxRequestScheduler(
            burstCapacity: 10,
            requestsPerHour: 135,
            getTimestamp: () => Volatile.Read(ref milliseconds),
            timestampFrequency: 1000,
            delay: (wait, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                Interlocked.Add(ref milliseconds, Math.Max(1, (long)Math.Ceiling(wait.TotalMilliseconds)));
                return Task.CompletedTask;
            });

        var sends = new List<long>();
        for (var i = 0; i < 200; i++)
        {
            await scheduler.WaitAsync();
            sends.Add(Volatile.Read(ref milliseconds));
        }

        for (var i = 0; i < sends.Count; i++)
        {
            var windowStart = sends[i] - 3_600_000;
            var inWindow = sends.Count(at => at > windowStart && at <= sends[i]);
            True(inWindow <= 145);
        }
    }

    private static async Task CheckXboxPaginationAsync()
    {
        const string titlePage1 = """
            {"content":{"titles":[{"titleId":"1","name":"One","type":"Game"}],
             "pagingInfo":{"continuationToken":"title-next","totalRecords":2}},"code":200}
            """;
        const string titlePage2 = """
            {"content":{"titles":[{"titleId":"2","name":"Two","type":"Game"}],
             "pagingInfo":{"continuationToken":null,"totalRecords":2}},"code":200}
            """;
        var titlesHandler = new SequencedJsonHandler(titlePage1, titlePage2);
        var titles = await new OpenXblClient(new HttpClient(titlesHandler), "key").GetTitleHistoryAsync();
        Equal(2, titles.Count);
        True(titlesHandler.RequestedPaths[1].Contains("continuationToken=title-next", StringComparison.Ordinal));

        const string achievementPage1 = """
            {"content":{"achievements":[
              {"id":"1","serviceConfigId":"s","name":"One","progressState":"NotStarted","rewards":[]}
            ],"pagingInfo":{"continuationToken":"ach-next","totalRecords":2}},"code":200}
            """;
        const string achievementPage2 = """
            {"content":{"achievements":[
              {"id":"2","serviceConfigId":"s","name":"Two","progressState":"Achieved","rewards":[]}
            ],"pagingInfo":{"continuationToken":null,"totalRecords":2}},"code":200}
            """;
        var achievementsHandler = new SequencedJsonHandler(achievementPage1, achievementPage2);
        var snapshot = await new OpenXblClient(new HttpClient(achievementsHandler), "key")
            .GetAchievementsAsync("acct", "title", expectedTotal: 2);
        Equal(2, snapshot.Defs.Count);
        True(snapshot.IsComplete);

        const string incomplete = """
            {"content":{"titles":[{"titleId":"1","name":"One","type":"Game"}],
             "pagingInfo":{"continuationToken":null,"totalRecords":2}},"code":200}
            """;
        try
        {
            _ = await new OpenXblClient(new HttpClient(new SequencedJsonHandler(incomplete)), "key")
                .GetTitleHistoryAsync();
            throw new InvalidOperationException("Expected incomplete title history to be rejected.");
        }
        catch (XboxApiException ex) when (ex.Message.Contains("only 1 of 2", StringComparison.Ordinal))
        {
        }

        const string repeated = """
            {"content":{"titles":[{"titleId":"1","name":"One","type":"Game"}],
             "pagingInfo":{"continuationToken":"repeat","totalRecords":3}},"code":200}
            """;
        try
        {
            _ = await new OpenXblClient(
                    new HttpClient(new SequencedJsonHandler(repeated, repeated)), "key")
                .GetTitleHistoryAsync();
            throw new InvalidOperationException("Expected a repeated continuation token to be rejected.");
        }
        catch (XboxApiException ex) when (ex.Message.Contains("repeated", StringComparison.OrdinalIgnoreCase))
        {
        }
    }

    private static Task CheckSelectionCancellationGuardAsync()
    {
        var root = FindRepositoryRoot();
        var files = new[]
        {
            "src/AchievementTracker.App/ViewModels/MainViewModel.cs",
            "src/AchievementTracker.App/ViewModels/XboxViewModel.cs",
            "src/AchievementTracker.App/ViewModels/PsnViewModel.cs",
        };
        var missing = new List<string>();
        foreach (var relative in files)
        {
            var text = File.ReadAllText(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!text.Contains("LatestOperationCoordinator", StringComparison.Ordinal) ||
                !text.Contains("_foregroundLoad.Begin()", StringComparison.Ordinal) ||
                !text.Contains("operation.Token", StringComparison.Ordinal))
            {
                missing.Add(Path.GetFileName(relative));
            }
        }

        if (missing.Count > 0)
            throw new InvalidOperationException(
                $"no cancellable latest-selection pipeline exists in {string.Join(", ", missing)}.");

        var coordinator = new LatestOperationCoordinator();
        var leases = new List<LatestOperationCoordinator.Lease>();
        for (var i = 0; i < 5; i++) leases.Add(coordinator.Begin());
        for (var i = 0; i < 4; i++)
        {
            True(leases[i].Token.IsCancellationRequested);
            True(!leases[i].IsCurrent);
        }
        True(!leases[4].Token.IsCancellationRequested);
        True(leases[4].IsCurrent);
        for (var i = 0; i < 4; i++) leases[i].Dispose();
        True(leases[4].IsCurrent);
        coordinator.CancelCurrent();
        True(leases[4].Token.IsCancellationRequested);
        True(!leases[4].IsCurrent);
        leases[4].Dispose();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Code review XBX-10 (29 September 2026). Both real-time presence consumers answer every
    /// presence read (not only a change) by subscribing whatever is not yet subscribed, and did
    /// so with the socket down: each read retried every title and logged a Warning each, for
    /// the rest of the session after a refused sign-in. Now neither asks a closed socket; the
    /// watcher still tracks the title, and the reconnect subscribes it. Deliberate breaks, one
    /// at a time: the watcher's IsConnected gate; the per-title component's.
    /// </summary>
    private static async Task CheckRtaPresenceSkipsClosedSocketAsync()
    {
        await WithCacheAsync(async cache =>
        {
            var subscriber = new FakeRtaSubscriber { IsConnected = false };
            var watcher = new XboxRtaWatcher(subscriber, new FakeXboxSource(), cache, "u") { ReconcileSuspended = true };
            var presence = new XboxPresence(true, [new XboxActiveTitle("777", null, null)]);
            await watcher.NotifyPresenceAsync(presence);
            await watcher.NotifyPresenceAsync(presence);
            Equal(0, subscriber.Attempts);           // nothing asked of a closed socket
            subscriber.IsConnected = true;
            await watcher.HandleConnectedAsync();    // the reconnect subscribes the tracked title
            True(watcher.IsSubscribed("777"));
            Equal(1, subscriber.Attempts);
        });

        // The per-title component over a real, never-started connection.
        await using var connection = new RtaConnection(
            _ => Task.FromResult(new RtaConnectTicket(new Uri("wss://example.test/connect"), null)),
            socketFactory: () => new FakeRtaSocket(),
            delay: (_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct),
            jitterSample: () => 0);
        var titlePresence = new XboxTitlePresenceRta(connection, "123456", () => []);
        var log = Path.Combine(DiagnosticLog.Current.DirectoryPath, "events.ndjson");
        int Declines() => File.Exists(log)
            ? ReadSharedText(log).Split('\n').Count(line => line.Contains("Presence.TitleSubscribe", StringComparison.Ordinal))
            : 0;
        var before = Declines();
        await titlePresence.NotifyPresenceAsync(new XboxPresence(true, [new XboxActiveTitle("333", "New Game", "PC")]));
        await titlePresence.NotifyPresenceAsync(new XboxPresence(true, [new XboxActiveTitle("333", "New Game", "PC")]));
        Equal(before, Declines());
        Equal(0, titlePresence.SubscribedCount);
    }

    /// <summary>
    /// Code review XBX-09 (29 September 2026), three parts. (a) A group id repeated across
    /// completion blocks failed the whole save on the primary key; the parser keeps the first
    /// description and the save skips a repeat. (b) The membership loop added every achievement
    /// whose groupIds named a described group but whose list omitted it, inventing members
    /// ("45 / 46" against the server's 45, a Mythic that could never complete). (c) A
    /// SqliteException in the group fetch faulted the fire-and-forget task, unobserved and
    /// unlogged. Deliberate breaks, one at a time: the parser keeping every copy (a); the old
    /// membership skip test (b); SqliteException out of the fetch's catch filter (c).
    /// </summary>
    private static Task CheckXboxGroupSaveShapesAsync() => RunOnDispatcherAsync(async () =>
    {
        const string Xuid = "12345"; // must match the scripted XSTS xid: the identity guard is real
        var at = new DateTimeOffset(2026, 9, 29, 12, 0, 0, TimeSpan.Zero);

        // (a) Two completion blocks describe g1; achievement 3 names g1 in its groupIds only.
        const string Body = """
            {"achievements":[
               {"id":"1","groupIds":["g1"]},{"id":"2","groupIds":["g1"]},{"id":"3","groupIds":["g1"]}],
             "completion":[
               {"titleId":"t1","groups":{"g1":{"groupType":"BaseGame","achievementIds":["1","2"],"unlockedAchievementIds":["1"],"isComplete":false}}},
               {"titleId":"t1","groups":{"g1":{"groupType":"BaseGame","achievementIds":["1"],"unlockedAchievementIds":["1"],"isComplete":true}}}]}
            """;
        using var doc = System.Text.Json.JsonDocument.Parse(Body);
        var report = XboxAchievementGroupParser.Parse(doc.RootElement, "t1", at, XboxGroupReport.SourceXboxLive);
        Equal(1, report.Groups.Count);
        Equal(2, report.Groups[0].AchievementIds.Count); // the first description, in server order

        var dir = Path.Combine(Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "cache.db");
            var cache = new CacheDb(path);
            cache.SaveXboxGroupReport(Xuid, report);
            // The sink refuses a repeat even from a report built by hand.
            cache.SaveXboxGroupReport(Xuid, report with { Groups = [report.Groups[0], report.Groups[0]] });

            // (b) The server's list is the membership: 2, not 3.
            var baseGame = cache.GetXboxBaseGameGroup(Xuid, "t1")!;
            Equal(2, baseGame.Total);
            Equal(1, baseGame.Unlocked);

            // (c) A storage failure in the fetch is caught and logged, not an unobserved fault.
            const string PlainAchievements = """
                {"content":{"achievements":[
                  {"id":"1","serviceConfigId":"scid","name":"One","progressState":"Achieved",
                   "progression":{"timeUnlocked":"2026-09-01T10:00:00Z"},"isSecret":false,
                   "description":"d","lockedDescription":"l","rewards":[{"type":"Gamerscore","value":"10"}]}],
                  "pagingInfo":{"continuationToken":null,"totalRecords":1}},"code":200}
                """;
            var openXbl = new PathRoutedJsonHandler(p =>
                p.Contains("rta", StringComparison.OrdinalIgnoreCase)
                    ? """{"content":{"nonce":"NONCE-1"},"code":200}"""
                    : p.Contains("presence", StringComparison.OrdinalIgnoreCase)
                        ? """{"content":[{"state":"Offline","devices":[]}],"code":200}"""
                        : p.Contains("/x360/", StringComparison.OrdinalIgnoreCase)
                            ? """{"content":{"achievements":[]},"code":200}"""
                            : p.Contains("achievements", StringComparison.OrdinalIgnoreCase)
                                ? PlainAchievements
                                : """{"content":{"titles":[]},"code":200}""");
            var notAfter = DateTimeOffset.UtcNow.AddHours(8).ToString("o");
            var authHandler = new XboxLiveResponseHandler(
                (HttpStatusCode.OK, """{"expires_in":3600,"access_token":"FAKE-ACCESS","refresh_token":"NEW-REFRESH"}"""),
                (HttpStatusCode.OK, $$$"""{"NotAfter":"{{{notAfter}}}","Token":"FAKE-USER-TOKEN","DisplayClaims":{"xui":[{"uhs":"FAKEUHS"}]}}"""),
                (HttpStatusCode.OK, $$$"""{"NotAfter":"{{{notAfter}}}","Token":"FAKE-XSTS","DisplayClaims":{"xui":[{"xid":"12345","uhs":"FAKEUHS"}]}}"""));
            var settings = new AppSettings { XboxXuid = Xuid, XboxGamertag = "Tester", XboxRtaEnabled = true, XboxAutoSyncPaused = true };
            SettingsStore.SetXboxApiKey(settings, "key");
            SettingsStore.SetXboxLiveRefreshToken(settings, "OLD-REFRESH");
            var achievementSocket = new FakeRtaSocket();
            var presenceSocket = new FakeRtaSocket();
            using var acks = new CancellationTokenSource();
            StartAutoAck(achievementSocket, acks.Token);
            StartAutoAck(presenceSocket, acks.Token, firstId: 5000);
            var source = new FakeGroupSource(_ => GroupReport("t2", XboxGroupReport.SourceXboxLive, DateTimeOffset.UtcNow,
                new XboxAchievementGroup("g1", "BaseGame", ["1"], ["1"], true, null)));

            await using (var xbox = new XboxViewModel
            {
                ClientFactory = _ => new OpenXblClient(new HttpClient(openXbl), "key",
                    new XboxRequestScheduler(burstCapacity: 1000, requestsPerHour: 1_000_000)),
                PresenceSocketFactory = () => presenceSocket,
                AchievementSocketFactory = () => achievementSocket,
                AchievementAuthFactory = token => new XboxLiveAuth(token, expectedXuid: Xuid, http: new HttpClient(authHandler)),
                GroupSourceFactory = _ => source,
                NowPlayingToastPresenter = static (_, _, _, _) => { },
            })
            {
                await xbox.InitializeAsync(settings, cache);
                using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString()))
                {
                    conn.Open();
                    using var drop = conn.CreateCommand();
                    // Only the group save fails: the pane load still reads these tables.
                    drop.CommandText = "CREATE TRIGGER check_fault BEFORE INSERT ON xbox_group_fetches "
                        + "BEGIN SELECT RAISE(ABORT, 'check-injected storage fault'); END;";
                    drop.ExecuteNonQuery();
                }
                var game = new XboxGameItemViewModel(new XboxGame("t2", "Grouped", null, null, 1, 1, 10, 10));
                xbox.Games.Add(game);
                xbox.SelectedGame = game;
                await WaitForConditionAsync(() => xbox.Achievements.Count == 1, "the pane load");
                await WaitForConditionAsync(() => xbox.LastGroupFetch is { IsCompleted: true }, "the group fetch");
                Equal(1, source.Asked.Count);
                True(!xbox.LastGroupFetch!.IsFaulted);
                var events = ReadSharedText(Path.Combine(DiagnosticLog.Current.DirectoryPath, "events.ndjson"));
                True(events.Contains("check-injected storage fault", StringComparison.Ordinal));
            }
        }
        finally { DeleteCheckDirectory(dir); }
    });

    /// <summary>
    /// Code review XBX-08 (29 September 2026). One group fetch saves OpenXBL's forwarded groups
    /// when they are live, then asks the app's own contract-6 call and saved THAT answer even
    /// when it carried nothing, wiping the live groups and the Mythic star a moment after they
    /// appeared. A no-data direct answer now leaves OpenXBL's live report in place (a live
    /// direct answer still wins). Deliberate break: remove the HasLiveData guard.
    /// </summary>
    private static Task CheckXboxEmptyDirectGroupsKeepOpenXblAsync() => RunOnDispatcherAsync(() => WithCacheAsync(async cache =>
    {
        const string Xuid = "12345"; // must match the scripted XSTS xid: the identity guard is real
        const string GroupedAchievements = """
            {"content":{"achievements":[
              {"id":"1","serviceConfigId":"scid","name":"One","progressState":"Achieved","groupIds":["g1"],
               "progression":{"timeUnlocked":"2026-09-01T10:00:00Z"},"isSecret":false,
               "description":"d","lockedDescription":"l","rewards":[{"type":"Gamerscore","value":"10"}]}],
              "pagingInfo":{"continuationToken":null,"totalRecords":1},
              "completion":[{"titleId":"t1","groups":{"g1":{"groupType":"BaseGame","achievementIds":["1"],"unlockedAchievementIds":["1"],"isComplete":true,"completedTime":"2026-09-01T10:00:00Z"}}}]},
             "code":200}
            """;
        var openXbl = new PathRoutedJsonHandler(path =>
            path.Contains("rta", StringComparison.OrdinalIgnoreCase)
                ? """{"content":{"nonce":"NONCE-1"},"code":200}"""
                : path.Contains("presence", StringComparison.OrdinalIgnoreCase)
                    ? """{"content":[{"state":"Offline","devices":[]}],"code":200}"""
                    : path.Contains("/x360/", StringComparison.OrdinalIgnoreCase)
                        ? """{"content":{"achievements":[]},"code":200}"""
                        : path.Contains("achievements", StringComparison.OrdinalIgnoreCase)
                            ? GroupedAchievements
                            : """{"content":{"titles":[]},"code":200}""");
        var notAfter = DateTimeOffset.UtcNow.AddHours(8).ToString("o");
        var authHandler = new XboxLiveResponseHandler(
            (HttpStatusCode.OK, """{"expires_in":3600,"access_token":"FAKE-ACCESS","refresh_token":"NEW-REFRESH"}"""),
            (HttpStatusCode.OK, $$$"""{"NotAfter":"{{{notAfter}}}","Token":"FAKE-USER-TOKEN","DisplayClaims":{"xui":[{"uhs":"FAKEUHS"}]}}"""),
            (HttpStatusCode.OK, $$$"""{"NotAfter":"{{{notAfter}}}","Token":"FAKE-XSTS","DisplayClaims":{"xui":[{"xid":"12345","uhs":"FAKEUHS"}]}}"""));
        var settings = new AppSettings { XboxXuid = Xuid, XboxGamertag = "Tester", XboxRtaEnabled = true, XboxAutoSyncPaused = true };
        SettingsStore.SetXboxApiKey(settings, "key");
        SettingsStore.SetXboxLiveRefreshToken(settings, "OLD-REFRESH");
        var achievementSocket = new FakeRtaSocket();
        var presenceSocket = new FakeRtaSocket();
        using var acks = new CancellationTokenSource();
        StartAutoAck(achievementSocket, acks.Token);
        StartAutoAck(presenceSocket, acks.Token, firstId: 5000);
        // Today's direct shape: no groups, no completion block.
        var source = new FakeGroupSource(_ => GroupReport("t1", XboxGroupReport.SourceXboxLive, DateTimeOffset.UtcNow));

        await using var xbox = new XboxViewModel
        {
            ClientFactory = _ => new OpenXblClient(new HttpClient(openXbl), "key",
                new XboxRequestScheduler(burstCapacity: 1000, requestsPerHour: 1_000_000)),
            PresenceSocketFactory = () => presenceSocket,
            AchievementSocketFactory = () => achievementSocket,
            AchievementAuthFactory = token => new XboxLiveAuth(token, expectedXuid: Xuid, http: new HttpClient(authHandler)),
            GroupSourceFactory = _ => source,
            NowPlayingToastPresenter = static (_, _, _, _) => { },
        };
        await xbox.InitializeAsync(settings, cache);
        var game = new XboxGameItemViewModel(new XboxGame("t1", "Grouped", null, null, 1, 1, 10, 10));
        xbox.Games.Add(game);
        xbox.SelectedGame = game;
        await WaitForConditionAsync(() => xbox.Achievements.Count == 1, "the pane load");
        await WaitForConditionAsync(() => xbox.LastGroupFetch is { IsCompleted: true }, "the group fetch");
        Equal(1, source.Asked.Count); // the direct call still ran
        Equal(XboxGroupReport.SourceOpenXbl, cache.TryGetXboxGroupFetch(Xuid, "t1")!.Source);
        True(cache.GetXboxBaseGameGroup(Xuid, "t1") is { IsComplete: true });
        True(game.HasMythic);
    }));

    /// <summary>
    /// Code review XBX-07 (29 September 2026). OnStateRefreshed merged the library row
    /// monotonically, then wrote the open pane's counts over it RAW, so a pane painted from a
    /// short list (Gears of War 4, 165 of 200 listed) shrank the row's total to the pane's row
    /// count when an unlock landed. Drives a real pane over a 3-row list for a 5-achievement row.
    /// Deliberate break: the pane write back to SetCounts(UnlockedCount, TotalCount).
    /// </summary>
    private static Task CheckXboxOpenPaneKeepsRowTotalAsync() => RunOnDispatcherAsync(() => WithCacheAsync(async cache =>
    {
        const string xuid = "2533274800000007";
        const string Achv = """
            {"content":{"achievements":[
              {"id":"1","serviceConfigId":"scid","name":"One","progressState":"Achieved",
               "progression":{"timeUnlocked":"2026-09-01T10:00:00Z"},"isSecret":false,
               "description":"d","lockedDescription":"l","rewards":[{"type":"Gamerscore","value":"10"}]},
              {"id":"2","serviceConfigId":"scid","name":"Two","progressState":"NotStarted",
               "progression":{"timeUnlocked":"0001-01-01T00:00:00Z"},"isSecret":false,
               "description":"d","lockedDescription":"l","rewards":[{"type":"Gamerscore","value":"10"}]},
              {"id":"3","serviceConfigId":"scid","name":"Three","progressState":"NotStarted",
               "progression":{"timeUnlocked":"0001-01-01T00:00:00Z"},"isSecret":false,
               "description":"d","lockedDescription":"l","rewards":[{"type":"Gamerscore","value":"10"}]}
            ]},"code":200}
            """;
        // The /x360/ route is tested FIRST (the 5 Aug 2026 fixture-ordering rule).
        var handler = new PathRoutedJsonHandler(path =>
            path.Contains("/x360/", StringComparison.OrdinalIgnoreCase)
                ? """{"content":{"achievements":[]},"code":200}"""
                : path.Contains("achievements", StringComparison.OrdinalIgnoreCase) ? Achv
                : """{"content":{"titles":[]},"code":200}""");
        var settings = new AppSettings { XboxXuid = xuid, XboxAutoSyncPaused = true };
        SettingsStore.SetXboxApiKey(settings, "key");

        await using var xbox = new XboxViewModel
        {
            ClientFactory = _ => new OpenXblClient(new HttpClient(handler), "key",
                new XboxRequestScheduler(burstCapacity: 1000, requestsPerHour: 1_000_000)),
            NowPlayingToastPresenter = static (_, _, _, _) => { },
        };
        await xbox.InitializeAsync(settings, cache);
        // Title history says 5; the service lists 3 (a short list).
        var game = new XboxGameItemViewModel(new XboxGame("t1", "Short list", null, null, 1, 5, 10, 50));
        xbox.Games.Add(game);
        xbox.SelectedGame = game;
        await WaitForConditionAsync(() => xbox.Achievements.Count == 3, "the pane load");
        Equal(5, game.AchievementTotal);

        // An unlock lands while the pane is open. The keys are the pane's own: a list shorter
        // than the row's total takes the 360 detour first, so the rows may be keyed "x360:N".
        var scid = xbox.Achievements[0].StateKey.Split(':')[0];
        xbox.OnStateRefreshed(new XboxSnapshot("t1",
            [
                new XboxAchievementDef("1", scid, "One", "d", "l", false, "", 10, null),
                new XboxAchievementDef("2", scid, "Two", "d", "l", false, "", 10, null),
            ],
            new Dictionary<string, XboxAchievementState>(StringComparer.OrdinalIgnoreCase)
            {
                [$"{scid}:1"] = new("1", scid, "achieved", DateTimeOffset.UtcNow, null, null),
                [$"{scid}:2"] = new("2", scid, "achieved", DateTimeOffset.UtcNow, null, null),
            },
            DateTimeOffset.UtcNow));
        True(xbox.Achievements.Single(a => a.StateKey == $"{scid}:2").Unlocked);
        Equal(2, game.AchievementUnlocked); // the unlock still counts
        Equal(5, game.AchievementTotal);    // the total never shrinks to the pane's rows
    }));

    /// <summary>
    /// Code review XBX-02 (29 September 2026). A failed Mythic group fetch wrote no stamp, and the
    /// "once per title" memo only muted the log line, so every later open asked Microsoft again
    /// (a 401 also re-minting the sign-in the real-time socket shares). Now a failure waits an
    /// hour, or the server's Retry-After when longer, before the title is asked again, even on a
    /// live load. Drives a real pane with the clock seam. Deliberate breaks, one at a time: skip
    /// the memo check before the fetch (every Refresh asks); ignore Retry-After (a 3 h 429 is
    /// asked again after one hour).
    /// </summary>
    private static Task CheckXboxGroupFetchBacksOffAfterFailureAsync() => RunOnDispatcherAsync(() => WithCacheAsync(async cache =>
    {
        // The pure rule.
        var t = new DateTimeOffset(2026, 9, 29, 12, 0, 0, TimeSpan.Zero);
        Equal(t.AddHours(1), XboxGroupFetchPolicy.NextAttemptAfterFailure(t, null));
        Equal(t.AddHours(1), XboxGroupFetchPolicy.NextAttemptAfterFailure(t, TimeSpan.FromMinutes(1)));
        Equal(t.AddHours(3), XboxGroupFetchPolicy.NextAttemptAfterFailure(t, TimeSpan.FromHours(3)));

        const string Xuid = "12345"; // must match the scripted XSTS xid: the identity guard is real
        const string PlainAchievements = """
            {"content":{"achievements":[
              {"id":"1","serviceConfigId":"scid","name":"One","progressState":"Achieved",
               "progression":{"timeUnlocked":"2026-09-01T10:00:00Z"},"isSecret":false,
               "description":"d","lockedDescription":"l","rewards":[{"type":"Gamerscore","value":"10"}]}],
              "pagingInfo":{"continuationToken":null,"totalRecords":1}},"code":200}
            """;
        var openXbl = new PathRoutedJsonHandler(path =>
            path.Contains("rta", StringComparison.OrdinalIgnoreCase)
                ? """{"content":{"nonce":"NONCE-1"},"code":200}"""
                : path.Contains("presence", StringComparison.OrdinalIgnoreCase)
                    ? """{"content":[{"state":"Offline","devices":[]}],"code":200}"""
                    : path.Contains("/x360/", StringComparison.OrdinalIgnoreCase)
                        ? """{"content":{"achievements":[]},"code":200}"""
                        : path.Contains("achievements", StringComparison.OrdinalIgnoreCase)
                            ? PlainAchievements
                            : """{"content":{"titles":[]},"code":200}""");
        var notAfter = DateTimeOffset.UtcNow.AddHours(8).ToString("o");
        var authHandler = new XboxLiveResponseHandler(
            (HttpStatusCode.OK, """{"expires_in":3600,"access_token":"FAKE-ACCESS","refresh_token":"NEW-REFRESH"}"""),
            (HttpStatusCode.OK, $$$"""{"NotAfter":"{{{notAfter}}}","Token":"FAKE-USER-TOKEN","DisplayClaims":{"xui":[{"uhs":"FAKEUHS"}]}}"""),
            (HttpStatusCode.OK, $$$"""{"NotAfter":"{{{notAfter}}}","Token":"FAKE-XSTS","DisplayClaims":{"xui":[{"xid":"12345","uhs":"FAKEUHS"}]}}"""));

        var settings = new AppSettings { XboxXuid = Xuid, XboxGamertag = "Tester", XboxRtaEnabled = true, XboxAutoSyncPaused = true };
        SettingsStore.SetXboxApiKey(settings, "key");
        SettingsStore.SetXboxLiveRefreshToken(settings, "OLD-REFRESH");
        var achievementSocket = new FakeRtaSocket();
        var presenceSocket = new FakeRtaSocket();
        using var acks = new CancellationTokenSource();
        StartAutoAck(achievementSocket, acks.Token);
        StartAutoAck(presenceSocket, acks.Token, firstId: 5000);
        var liveReport = GroupReport("t1", XboxGroupReport.SourceXboxLive, DateTimeOffset.UtcNow,
            new XboxAchievementGroup("g1", "BaseGame", ["1"], ["1"], true, null));
        var fail = true;
        TimeSpan? retryAfter = null;
        var source = new FakeGroupSource(_ => fail
            ? throw new XboxApiException("Xbox Live refused an achievement group request (503).", retryAfter: retryAfter)
            : liveReport);
        var now = DateTimeOffset.UtcNow;

        await using var xbox = new XboxViewModel
        {
            ClientFactory = _ => new OpenXblClient(new HttpClient(openXbl), "key",
                new XboxRequestScheduler(burstCapacity: 1000, requestsPerHour: 1_000_000)),
            PresenceSocketFactory = () => presenceSocket,
            AchievementSocketFactory = () => achievementSocket,
            AchievementAuthFactory = token => new XboxLiveAuth(token, expectedXuid: Xuid, http: new HttpClient(authHandler)),
            GroupSourceFactory = _ => source,
            NowPlayingToastPresenter = static (_, _, _, _) => { },
            GroupFetchNow = () => now,
        };
        await xbox.InitializeAsync(settings, cache);
        var game = new XboxGameItemViewModel(new XboxGame("t1", "Grouped", null, null, 1, 1, 10, 10));
        xbox.Games.Add(game);
        xbox.SelectedGame = game;
        await WaitForConditionAsync(() => xbox.Achievements.Count == 1, "the pane load");

        async Task RefreshAsync(string what)
        {
            await xbox.RefreshGameCommand.ExecuteAsync(null);
            await WaitForConditionAsync(() => xbox.LastGroupFetch is { IsCompleted: true }, what);
        }

        await WaitForConditionAsync(() => xbox.LastGroupFetch is { IsCompleted: true }, "the first fetch");
        Equal(1, source.Asked.Count); // asked, refused

        await RefreshAsync("an immediate Refresh");
        Equal(1, source.Asked.Count); // a live load waits out the hour too

        now += TimeSpan.FromMinutes(59);
        await RefreshAsync("a Refresh at 59 minutes");
        Equal(1, source.Asked.Count);

        // Past the hour it asks again; this time Xbox Live answers 429 with Retry-After 3 h.
        now += TimeSpan.FromMinutes(2);
        retryAfter = TimeSpan.FromHours(3);
        await RefreshAsync("a Refresh at 61 minutes");
        Equal(2, source.Asked.Count);

        now += TimeSpan.FromHours(2);
        await RefreshAsync("a Refresh two hours into the Retry-After");
        Equal(2, source.Asked.Count);

        now += TimeSpan.FromHours(1) + TimeSpan.FromMinutes(1);
        fail = false;
        await RefreshAsync("a Refresh after the Retry-After");
        Equal(3, source.Asked.Count);
        True(cache.TryGetXboxGroupFetch(Xuid, "t1") is not null);
    }));

    /// <summary>
    /// Code review STM-28 (29 September 2026). A storage failure in the Steam library load (a
    /// SqliteException, busy past the timeout while the other platforms start) is not a
    /// SteamApiException, so it escaped to the fatal handler and closed the whole app. The same
    /// held for opening a game. Both now log it and say so in the status line. The fixture drops
    /// the table each load touches first, a real SqliteException from the real cache.
    /// Deliberate breaks, one at a time: remove the library catch (the refresh throws); remove the
    /// game-view catch (opening the game faults its load).
    /// </summary>
    private static Task CheckSteamStorageFaultIsNotFatalAsync() => RunOnDispatcherAsync(async () =>
    {
        var dir = Path.Combine(Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try { await SteamStorageFaultBodyAsync(Path.Combine(dir, "cache.db")); }
        finally { DeleteCheckDirectory(dir); }
    });

    private static async Task SteamStorageFaultBodyAsync(string path)
    {
        var cache = new CacheDb(path);
        const string account = "76561198000000028";
        const string owned = """{"response":{"game_count":1,"games":[{"appid":440,"name":"Portal","playtime_forever":10}]}}""";
        var handler = new PathRoutedJsonHandler(path => path.Contains("GetOwnedGames", StringComparison.OrdinalIgnoreCase)
            ? owned
            : """{"achievementpercentages":{"achievements":[]}}""");
        await using var main = new MainViewModel();
        main.UnlockToastPresenter = static (_, _, _) => { };
        main.NowPlayingToastPresenter = static (_, _, _, _) => { };
        main.ConfigureSteamForChecks(new AppSettings { SteamId64 = account }, cache,
            new AchievementTracker.Core.Steam.SteamWebApiClient(new HttpClient(handler), "key"));

        void Drop(string table)
        {
            using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString());
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"DROP TABLE {table};";
            cmd.ExecuteNonQuery();
        }

        // The game view first, while the library table still exists.
        var portal = new GameItemViewModel(new OwnedGame(440, "Portal", 10, null));
        main.Games.Add(portal);
        Drop("steam_content_batches");
        main.SelectedGame = portal;
        await WaitUntilAsync(() => main.StatusMessage == MainViewModel.SteamGameStorageFailureLine("Portal"),
            TimeSpan.FromSeconds(10));
        True(!main.IsBusy);

        // The library load (startup and Refresh library share it).
        Drop("steam_games_v2");
        await main.RefreshLibraryCommand.ExecuteAsync(null);
        Equal(MainViewModel.SteamLibraryStorageFailureLine, main.StatusMessage);
        True(!main.IsBusy);
    }

    /// <summary>
    /// Code review STM-27 (29 September 2026). A settings reload that leaves Steam unconfigured
    /// disposed the running-app watcher and left "Now playing" up, and the 30 s heartbeat kept
    /// the Steam session ACTIVE for the rest of the run. Now the presence clears and the session
    /// is SUSPENDED (held, clock stopped), never ended: the owner's 9 August rule for a known
    /// suspension. Drives the real reload. Deliberate breaks, one at a time: drop the call from
    /// the unconfigured branch (the banner stays up); end the session with ObserveSession(null)
    /// instead of suspending it (the session goes dormant, a fabricated quit).
    /// </summary>
    private static Task CheckSteamDisconnectClearsNowPlayingAsync() => RunOnDispatcherAsync(() => WithCacheAsync(async cache =>
    {
        const string account = "76561198000000027";
        SettingsStore.Save(new AppSettings { SteamId64 = account });
        await using var main = new MainViewModel();
        main.UnlockToastPresenter = static (_, _, _) => { };
        main.NowPlayingToastPresenter = static (_, _, _, _) => { };
        main.Xbox.NowPlayingToastPresenter = static (_, _, _, _) => { };
        main.Psn.NowPlayingToastPresenter = static (_, _, _, _) => { };
        main.ConfigureSteamForChecks(new AppSettings { SteamId64 = account }, cache,
            new AchievementTracker.Core.Steam.SteamWebApiClient(
                new HttpClient(new SteamFixtureHandler(playerUnlocked: false)), "key"));
        main.Games.Add(new GameItemViewModel(new OwnedGame(440, "Portal", 10, null)));
        main.OnRunningGameChanged(440);
        True(main.IsGameRunning);
        Equal("Now playing: Portal", main.CurrentlyPlayingText);
        True(main.Sessions.CurrentSession("Steam") is { ActiveSince: not null });

        // Settings saved with Steam disconnected (no key): the full reload's unconfigured branch.
        SettingsStore.Save(new AppSettings());
        await main.ReloadAfterSettingsChangeAsync();
        True(!main.IsGameRunning);
        Equal("", main.CurrentlyPlayingText);
        var held = main.Sessions.CurrentSession("Steam");
        True(held is { ActiveSince: null, DormantSince: null }); // suspended, not quit

        // Nothing keeps it alive afterwards: the heartbeat has no running game to report.
        main.HeartbeatRunningSteamSession(DateTimeOffset.Now.AddHours(1));
        True(main.Sessions.CurrentSession("Steam") is { ActiveSince: null, DormantSince: null });
        SettingsStore.Save(new AppSettings());
    }));

    /// <summary>
    /// Code review STM-25 (29 September 2026). The library load and the achievement load shared
    /// one latest-wins coordinator, so opening a game while "Refresh library" was running
    /// cancelled the refresh and nothing said so: no rows rebuilt, no stamp, no background sync.
    /// The library has its own lane now, and the busy indicator is the union of both lanes.
    /// Deliberate breaks, one at a time: the library load back on _foregroundLoad (the game list
    /// is never rebuilt); the achievements lane writing IsBusy alone (the spinner goes out while
    /// the library is still loading).
    /// </summary>
    private static Task CheckSteamRefreshSurvivesSelectionAsync() => RunOnDispatcherAsync(() => WithCacheAsync(async cache =>
    {
        const string account = "76561198000000025";
        var handler = new GatedLibraryHandler(new SteamFixtureHandler(playerUnlocked: true));
        var main = new MainViewModel();
        main.UnlockToastPresenter = static (_, _, _) => { };
        main.NowPlayingToastPresenter = static (_, _, _, _) => { };
        main.ConfigureSteamForChecks(new AppSettings { SteamId64 = account }, cache,
            new AchievementTracker.Core.Steam.SteamWebApiClient(new HttpClient(handler), "key"));
        var portal = new GameItemViewModel(new OwnedGame(440, "Portal", 10, null));
        main.Games.Add(portal);

        var refresh = main.RefreshLibraryCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => handler.LibraryRequested, TimeSpan.FromSeconds(10));
        True(main.IsBusy);

        // The owner opens a game while the library is still on its way.
        main.SelectedGame = portal;
        await WaitUntilAsync(() => main.Achievements.Count == 1, TimeSpan.FromSeconds(10));
        await WaitUntilAsync(() => !main.StatusMessage.StartsWith("Loading achievements", StringComparison.Ordinal),
            TimeSpan.FromSeconds(10));
        True(!handler.LibraryCancelled);
        True(main.IsBusy); // the library lane still holds the spinner

        handler.Release();
        await refresh;
        True(!handler.LibraryCancelled);
        Equal(2, main.Games.Count);
        True(main.Games.Any(game => game.AppId == 620));
        True(!main.IsBusy);
        True(main.StatusMessage.StartsWith("Loaded", StringComparison.Ordinal));
        await main.DisposeAsync();
    }));

    // Review item #5 (CR-11, 0.48.7). Steam answers 200 with no `games` array when the
    // profile's Game details are private — indistinguishable from a genuinely empty
    // account. That was published as LIVE: the visible library was cleared, "Loaded 0
    // games" reported, freshness stamped and a background sync started, and it did not
    // clear on restart because startup takes the same path. The rows on disk were always
    // safe (MarkSteamLibraryMembership refuses an empty set); the view now gets the same
    // rule — an empty live answer never replaces a non-empty cache.
    private static async Task CheckSteamEmptyResponseKeepsLibraryAsync()
    {
        const string account = "76561198000000001";
        const string emptyBody = """{"response":{}}""";

        // A populated cache plus a successful-but-empty response: the cached library
        // stays visible and is labelled as a fallback, so the view model's IsLive gate
        // withholds the freshness stamp and the background sync.
        await WithCacheAsync(async cache =>
        {
            cache.UpsertOwnedGames(account, [
                new OwnedGame(42, "Cached Game", 0, null),
                new OwnedGame(43, "Second Cached Game", 0, null)]);
            var provider = new SteamAchievementProvider(
                new SteamWebApiClient(
                    new HttpClient(new StatusJsonHandler(HttpStatusCode.OK, emptyBody)), "key"),
                cache, account);

            var result = await provider.GetOwnedGamesAsync();
            Equal(DataProvenance.CacheFallback, result.Provenance);
            True(!result.IsLive);                                   // no freshness, no sync
            Equal(ApiFailureKind.Privacy, result.Failure?.Kind);
            Equal(2, result.Value.Count);                           // library stays visible
            True(result.Value.Any(g => g.Name == "Cached Game"));
        });

        // A genuinely empty account must still load empty: with nothing cached there is
        // nothing to preserve, so the guard must not invent a failure.
        await WithCacheAsync(async cache =>
        {
            var provider = new SteamAchievementProvider(
                new SteamWebApiClient(
                    new HttpClient(new StatusJsonHandler(HttpStatusCode.OK, emptyBody)), "key"),
                cache, account);

            var result = await provider.GetOwnedGamesAsync();
            Equal(DataProvenance.Live, result.Provenance);
            Equal(0, result.Value.Count);
            True(result.Failure is null);
        });

        // The normal path is untouched: a populated response is live and replaces the
        // cached rows, so the guard cannot freeze a stale library.
        await WithCacheAsync(async cache =>
        {
            cache.UpsertOwnedGames(account, [new OwnedGame(42, "Cached Game", 0, null)]);
            var provider = new SteamAchievementProvider(
                new SteamWebApiClient(
                    new HttpClient(new StatusJsonHandler(HttpStatusCode.OK,
                        """{"response":{"game_count":1,"games":[{"appid":7,"name":"Live Game","playtime_forever":5}]}}""")),
                    "key"),
                cache, account);

            var result = await provider.GetOwnedGamesAsync();
            Equal(DataProvenance.Live, result.Provenance);
            Equal("Live Game", result.Value.Single().Name);
        });

        // The view model gate the fallback depends on: freshness and the background sync
        // must both stay behind IsLive, or a preserved library would still be stamped.
        var mainVm = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "ViewModels", "MainViewModel.cs"));
        True(mainVm.Contains("if (result.IsLive)\n            {\n                MarkSteamAccountRefreshed();",
                 StringComparison.Ordinal) ||
             mainVm.Contains("if (result.IsLive)\r\n            {\r\n                MarkSteamAccountRefreshed();",
                 StringComparison.Ordinal));
        // 0.55.104: the live-gated block also starts the set check; the gate is what is pinned.
        True(mainVm.Contains("if (result.IsLive)\n            {\n                StartLibrarySync();", StringComparison.Ordinal) ||
             mainVm.Contains("if (result.IsLive)\r\n            {\r\n                StartLibrarySync();", StringComparison.Ordinal));
    }

    private static async Task CheckSteamFallbackProvenanceAsync()
    {
        await WithCacheAsync(async cache =>
        {
            cache.UpsertOwnedGames("76561198000000001", [new OwnedGame(42, "Cached Game", 0, null)]);
            var client = new SteamWebApiClient(
                new HttpClient(new StatusJsonHandler(HttpStatusCode.Unauthorized, "{}")), "invalid-key");
            var provider = new SteamAchievementProvider(client, cache, "76561198000000001");

            var result = await provider.GetOwnedGamesAsync();
            Equal(DataProvenance.CacheFallback, result.Provenance);
            Equal(ApiFailureKind.Authentication, result.Failure?.Kind);
            Equal("Cached Game", result.Value.Single().Name);
        });
    }

    // 0.54.2, and what it pins is a shipped headline feature that never worked. 0.54.0's first-run
    // wizard carried a "your key works, but your game details are private" screen that
    // ConnectSteamAsync could not reach: it called ResolveVanityURL and GetPlayerSummaries only,
    // and Steam answers BOTH normally for a private profile. It signals the Game details setting
    // by returning GetOwnedGames 200 with no games array (CR-11, 0.48.7), never a 403, so the
    // Privacy catch was unreachable and the wizard reported "Connected as X" for exactly the
    // account it existed to warn. The library then loaded empty: the silent failure the feature
    // was built to remove, shipped inside the feature that claimed to remove it.
    //
    // ⚠ This asserts at the WIZARD's own boundary on purpose, because the suite stayed green
    // through the entire defect. Both nearby checks are aimed one layer away, which is the 0.53.9
    // lesson repeating a third time: CheckSteamEmptyResponseKeepsLibraryAsync pins the PROVIDER's
    // GetOwnedGames path, which the wizard never called, and the welcome-window check only asserts
    // that the source text CONTAINS "PlatformSetup.SteamPrivacyUrl". Both were true before the fix
    // and after it. Delete the probe from ConnectSteamAsync and the first block below goes red.
    private static async Task CheckSteamSetupDetectsPrivateGameDetailsAsync()
    {
        const string steamId = "76561198000000001";
        const string summaryBody =
            """{"response":{"players":[{"steamid":"76561198000000001","personaname":"Test User"}]}}""";
        // Exactly what Steam returns for a profile whose Game details are not public: HTTP 200, a
        // well-formed body, and no games array. Indistinguishable from a genuinely empty account,
        // which is why the message names the likely cause rather than asserting it.
        const string privateGames = """{"response":{}}""";
        const string populatedGames =
            """{"response":{"game_count":1,"games":[{"appid":7,"name":"A Game","playtime_forever":5}]}}""";

        // A 17-digit id resolves by regex with no request, so the only calls are the summary and
        // the owned-games probe. Routing by path is what lets one answer succeed and the other not.
        static HttpClient Serving(string gamesBody) => new(new PathRoutedJsonHandler(path =>
            path.Contains("GetOwnedGames", StringComparison.OrdinalIgnoreCase)
                ? gamesBody
                : summaryBody));

        var refusedSettings = new AppSettings();
        var refusedSaves = 0;
        var refused = await PlatformSetup.ConnectSteamAsync(
            refusedSettings, Serving(privateGames), "valid-key", steamId, _ => refusedSaves++);

        True(!refused.Connected);
        True(refused.Headline.Contains("no games", StringComparison.OrdinalIgnoreCase));
        True(refused.Detail?.Contains("Game details", StringComparison.OrdinalIgnoreCase) == true);
        // 0.55.3: the refusal also names the way in for someone keeping it private.
        True(refused.Detail?.Contains("local mode", StringComparison.OrdinalIgnoreCase) == true);
        // The fix link is the point of the screen: it has to land on the privacy page.
        Equal(PlatformSetup.SteamPrivacyUrl, refused.FixUrl);
        // A refused connection must persist nothing, or the next launch starts half-configured.
        Equal(0, refusedSaves);
        True(refusedSettings.SteamId64 is null);

        // ...and the ordinary case is untouched: a library that comes back still connects, still
        // saves, and still greets the user by name. Without this arm the probe could "pass" by
        // refusing everybody.
        var okSettings = new AppSettings();
        var okSaves = 0;
        var ok = await PlatformSetup.ConnectSteamAsync(
            okSettings, Serving(populatedGames), "valid-key", steamId, _ => okSaves++);

        True(ok.Connected);
        Equal(1, okSaves);
        Equal(steamId, okSettings.SteamId64);
        True(ok.Headline.Contains("Test User", StringComparison.Ordinal));
        True(ok.FixUrl is null);
    }

    // 0.54.4, and the SECOND first-run wizard step found to silently do nothing. The optional Xbox
    // real-time sign-in showed Microsoft's device-code dialog, let the user approve it on their
    // phone, and then threw the result away: MainWindow.OfferXboxRealtimeAsync never tested the
    // dialog result, never read RefreshToken, never persisted and never saved. It also passed a
    // null expected XUID, which disables XboxLiveAuth's wrong-account guard, since that comparison
    // only runs when it is given something to compare against. Shipped in 0.53.8 and never worked;
    // git log -S proves the method's body never contained a save.
    //
    // ⚠ Why it survived: the Settings copy of these writes WAS pinned (Program.cs, the
    // "SettingsPanel.xaml.cs contains SetXboxLiveRefreshToken" assertion) and the wizard copy was
    // not, so the suite proved the working path worked and said nothing about the broken one. The
    // fix gives the writes ONE definition (PlatformSetup.ApplyXboxRealtime) and pins both the
    // behaviour and the wizard's use of it. Revert either half and this goes red.
    private static Task CheckWizardXboxRealtimeSignInPersistsAsync()
    {
        // Behaviour: a completed sign-in writes the token (DPAPI round-trip) and the flag that
        // makes the "not connected" banner honest. Both, or the connection does not resume.
        var settings = new AppSettings();
        True(SettingsStore.TryGetXboxLiveRefreshToken(settings) is null);
        True(!settings.XboxRtaWasConnected);

        PlatformSetup.ApplyXboxRealtime(settings, "REFRESH-TOKEN-XYZ");

        Equal("REFRESH-TOKEN-XYZ", SettingsStore.TryGetXboxLiveRefreshToken(settings));
        True(settings.XboxRtaWasConnected);
        // Never in the clear: the stored form must be the protected blob, not the secret.
        True(settings.XboxLiveRefreshTokenProtected is not null);
        True(!settings.XboxLiveRefreshTokenProtected!.Contains("REFRESH-TOKEN-XYZ", StringComparison.Ordinal));

        // Wiring: the wizard must actually CALL it. This is the half that was missing, so assert
        // it against the real source, scoped to the method rather than the whole file.
        var mainWindow = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "MainWindow.xaml.cs"));
        var offer = mainWindow[mainWindow.IndexOf(
            "private Task OfferXboxRealtimeAsync", StringComparison.Ordinal)..];

        True(offer.Contains("PlatformSetup.ApplyXboxRealtime(settings, dialog.RefreshToken)",
            StringComparison.Ordinal));
        True(offer.Contains("SettingsStore.Save(settings)", StringComparison.Ordinal));
        // The result must be tested, or a cancelled dialog would persist a null token.
        True(offer.Contains("dialog.ShowDialog() != true || dialog.RefreshToken is null",
            StringComparison.Ordinal));
        // The identity guard is only armed when the dialog is given the connected account's XUID.
        True(mainWindow.Contains("new Views.XboxLiveConnectWindow(settings.XboxXuid)",
            StringComparison.Ordinal));
        // ...and the exact broken shape must never come back.
        True(!mainWindow.Contains("XboxLiveConnectWindow(null)", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    // Owner request (21 July 2026, 0.43.9): clicking a previously viewed Steam game paints the
    // cached achievements instantly — matching the Xbox/PlayStation presentation — while the
    // live re-check still always runs and repaints when it returns. Core: the cached read
    // returns the persisted snapshot with no API traffic, null for never-synced games.
    // Wiring: the cached paint precedes the live await, and the live result replaces it.
    private static async Task CheckSteamCachedPaintAsync()
    {
        await WithCacheAsync(async cache =>
        {
            const string account = "76561198000000001";
            const uint appId = 42;
            var def = new AchievementDef("one", "One", "", false, "", "");
            cache.UpsertOwnedGames(account, [new OwnedGame(appId, "Game", 0, null)]);
            cache.SaveSnapshot(account, new GameAchievementSnapshot(
                appId, [def],
                new Dictionary<string, PlayerAchievement> { ["one"] = new("one", true, DateTimeOffset.UtcNow) },
                new Dictionary<string, double> { ["one"] = 10 }, DateTimeOffset.UtcNow));

            // A handler that always fails proves the cached read makes no API request.
            var provider = new SteamAchievementProvider(
                new SteamWebApiClient(
                    new HttpClient(new StatusJsonHandler(HttpStatusCode.InternalServerError, "{}")), "key"),
                cache, account);
            var cached = provider.GetCachedGameAchievements(appId);
            True(cached is not null && cached.Defs.Count == 1 && cached.PlayerState["one"].Unlocked);
            True(provider.GetCachedGameAchievements(999) is null);
            await Task.CompletedTask;
        });

        var main = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "ViewModels", "MainViewModel.cs"));
        var paint = main.IndexOf("_provider.GetCachedGameAchievements(game.AppId)", StringComparison.Ordinal);
        var live = main.IndexOf("_provider.GetGameAchievementsAsync(game.AppId", StringComparison.Ordinal);
        var replace = main.IndexOf("Achievements.Clear(); // replace the cached paint", StringComparison.Ordinal);
        True(paint >= 0 && live > paint && replace > live);
    }

    private const string HiddenDetailsFeedFixture = """
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <playerstats>
          <game><gameName><![CDATA[Fixture Game]]></gameName></game>
          <achievements>
            <achievement closed="0">
              <name><![CDATA[Secret Ending]]></name>
              <apiname><![CDATA[SECRET_END]]></apiname>
              <description><![CDATA[Reach the hidden ending.]]></description>
            </achievement>
            <achievement closed="1">
              <name><![CDATA[First Step]]></name>
              <apiname><![CDATA[FIRST_STEP]]></apiname>
              <description><![CDATA[Finish the first level.]]></description>
              <unlockTimestamp>1734865613</unlockTimestamp>
            </achievement>
            <achievement closed="0">
              <name><![CDATA[No Description]]></name>
              <apiname><![CDATA[BLANK]]></apiname>
              <description><![CDATA[]]></description>
            </achievement>
          </achievements>
        </playerstats>
        """;

    private static async Task CheckSteamHiddenDetailsFeedAsync()
    {
        // The feed maps API name → real description, locked hidden entries included,
        // and skips entries whose description is genuinely absent.
        var parsed = CommunityHiddenDetails.Parse(HiddenDetailsFeedFixture);
        Equal(2, parsed.Count);
        Equal("Reach the hidden ending.", parsed["secret_end"]); // keys match case-insensitively
        Equal("Finish the first level.", parsed["FIRST_STEP"]);
        True(!parsed.ContainsKey("BLANK"));

        // The retired-feed shape (an HTML page) and garbage both fail soft to "no data".
        Equal(0, CommunityHiddenDetails.Parse("<html><body>Achievements</body></html>").Count);
        Equal(0, CommunityHiddenDetails.Parse("not xml at all").Count);

        // A served fixture parses end-to-end; a failing service yields an empty map.
        var fetched = await CommunityHiddenDetails.FetchAsync(
            new HttpClient(new StatusJsonHandler(HttpStatusCode.OK, HiddenDetailsFeedFixture)),
            "76561198000000001", 42);
        Equal(2, fetched.Count);
        var failing = await CommunityHiddenDetails.FetchAsync(
            new HttpClient(new StatusJsonHandler(HttpStatusCode.InternalServerError, "{}")),
            "76561198000000001", 42);
        Equal(0, failing.Count);
    }

    private static async Task CheckSteamProgressReadsNewAchievementsPageAsync()
    {
        const uint appId = 42;
        // 0.55.97: since 16 October 2026 the community page carries its data as JSON. Counters
        // come out by API name; an unlocked row's progress, a row with no target, and another
        // game's data on the same page are all left out.
        var page = SteamPageFixtures.AchievementsPage(appId,
            [(256, "one", 100), (257, "two", 200), (258, "three", 50), (259, "four", null)],
            [(256, null, 12), (257, null, 40), (258, true, 50), (259, null, 3)],
            otherAppId: 43);
        var parsed = CommunityProgress.Parse(page, appId);
        Equal(2, parsed.ByApiName.Count);
        Equal(12d, parsed.ByApiName["ONE"].Current); // keys match case-insensitively
        Equal(100d, parsed.ByApiName["one"].Target);
        Equal(40d, parsed.ByApiName["two"].Current);
        Equal(200d, parsed.ByApiName["two"].Target);
        True(!parsed.ByApiName.ContainsKey("three"));
        True(!parsed.ByApiName.ContainsKey("four"));
        Equal(0, parsed.ByDisplayName.Count);
        True(CommunityProgress.Parse(page, 7).IsEmpty); // the page holds nothing for game 7

        // The old page's rows are still recognised, by display name, should Steam serve them again.
        var legacy = CommunityProgress.Parse(
            """<div class="achieveRow"><h3>One</h3><div class="progressText">7 / 10</div></div>""", appId);
        Equal(0, legacy.ByApiName.Count);
        Equal(7d, legacy.ByDisplayName["One"].Current);

        // Anything else reads as no data.
        True(CommunityProgress.Parse("<html><body>Sign in</body></html>", appId).IsEmpty);
        True(CommunityProgress.Parse(
            """<script type="application/json" id="valve-ssr-data">{not json</script>""", appId).IsEmpty);

        // Through the provider: the request goes to the new address, and two achievements that
        // share a display name both get their counters (the old page keyed by name only, so it
        // had to drop both). A one-step counter is still dropped.
        await WithCacheAsync(async cache =>
        {
            const string account = "76561198000000001";
            var handler = new SteamCommunityFixtureHandler(page: SteamPageFixtures.AchievementsPage(appId,
                [(300, "SAME_A", 10), (301, "same_b", 20), (302, "single", 1)],
                [(300, null, 4), (301, null, 9), (302, null, 0)]));
            var provider = new SteamAchievementProvider(
                new SteamWebApiClient(new HttpClient(handler), "key"), cache, account);
            AchievementDef[] defs =
            [
                new("same_a", "Same", "", false, "", ""),
                new("same_b", "Same", "", false, "", ""),
                new("single", "Single", "", false, "", ""),
            ];
            var progress = await provider.GetGameProgressAsync(appId, defs);
            Equal(2, progress.Count);
            Equal(4d, progress.Single(p => p.ApiName == "same_a").Current); // the schema's spelling
            Equal(10d, progress.Single(p => p.ApiName == "same_a").Target);
            Equal(9d, progress.Single(p => p.ApiName == "same_b").Current);
            Equal(1, handler.PageRequests);
            Equal($"/profiles/{account}/achievements/{appId}", handler.LastPagePath);
            True(handler.LastPageQuery.Contains("l=english", StringComparison.Ordinal));
        });
    }

    private static async Task CheckSteamHiddenDetailsKeylessFirstAsync()
    {
        // 0.55.97: hidden descriptions come from Steam's public keyless schema first. Its text
        // differs from the feed fixture's on purpose, so every assertion below names its source.
        const string schema = """
            {"response":{"achievements":[
              {"internal_name":"SECRET_END","localized_name":"Secret Ending","localized_desc":"Find the door behind the waterfall.","hidden":true},
              {"internal_name":"PLAIN","localized_name":"Plain","localized_desc":"  Do the thing.  ","hidden":false},
              {"internal_name":"BLANK","localized_name":"Blank","localized_desc":"","hidden":true}
            ],"groups":[{"groupid":0,"localized_name":""}],"schema_hash":1,"schema_version":1}}
            """;
        var parsed = SteamKeylessSchema.ParseDescriptions(schema);
        Equal(2, parsed.Count);
        Equal("Find the door behind the waterfall.", parsed["secret_end"]); // case-insensitive keys
        Equal("Do the thing.", parsed["PLAIN"]);
        True(!parsed.ContainsKey("BLANK"));
        Equal(0, SteamKeylessSchema.ParseDescriptions("""{"response":{}}""").Count); // what an unknown app gets
        Equal(0, SteamKeylessSchema.ParseDescriptions("<html></html>").Count);

        await WithCacheAsync(async cache =>
        {
            const string account = "76561198000000001";
            const uint appId = 42;
            SteamAchievementProvider Provider(HttpMessageHandler handler, bool localMode = false) => new(
                new SteamWebApiClient(new HttpClient(handler), "secret-key"), cache, account,
                localSource: localMode ? new SteamLocalSource(account, _ => null) : null);

            // The keyless schema answers, so the community feed is never asked, and the API
            // key is never sent with the keyless request.
            var both = new SteamCommunityFixtureHandler(keylessSchema: schema, xmlFeed: HiddenDetailsFeedFixture);
            var details = await Provider(both).GetHiddenAchievementDetailsAsync(appId);
            Equal("Find the door behind the waterfall.", details["SECRET_END"]);
            Equal(1, both.KeylessRequests);
            Equal(0, both.FeedRequests);
            True(both.LastKeylessQuery.Contains("appid=42", StringComparison.Ordinal));
            True(!both.LastKeylessQuery.Contains("secret-key", StringComparison.Ordinal));

            // It answers nothing, so the feed is the fallback.
            var feedOnly = new SteamCommunityFixtureHandler(keylessSchema: """{"response":{}}""", xmlFeed: HiddenDetailsFeedFixture);
            details = await Provider(feedOnly).GetHiddenAchievementDetailsAsync(appId);
            Equal("Reach the hidden ending.", details["SECRET_END"]);
            Equal(1, feedOnly.FeedRequests);

            // Local mode: the keyless schema serves the reveal too; the feed, behind the
            // profile's privacy wall, is never asked, even when the schema has nothing.
            var local = new SteamCommunityFixtureHandler(keylessSchema: schema, xmlFeed: HiddenDetailsFeedFixture);
            details = await Provider(local, localMode: true).GetHiddenAchievementDetailsAsync(appId);
            Equal("Find the door behind the waterfall.", details["SECRET_END"]);
            Equal(0, local.FeedRequests);
            var localNothing = new SteamCommunityFixtureHandler(keylessSchema: null, xmlFeed: HiddenDetailsFeedFixture);
            details = await Provider(localNothing, localMode: true).GetHiddenAchievementDetailsAsync(appId);
            Equal(0, details.Count);
            Equal(1, localNothing.KeylessRequests);
            Equal(0, localNothing.FeedRequests);
        });
    }

    private static async Task CheckHiddenRevealMaskingAsync()
    {
        static AchievementItemViewModel HiddenRow(
            bool unlocked, Func<AchievementItemViewModel, Task>? resolver) => new(
            "SECRET_END", "Secret Ending", "", hidden: true, "", "", 3.5,
            unlocked, unlocked ? DateTimeOffset.UtcNow : null, null, null,
            gamerscore: null, isPinnable: true)
        {
            HiddenDetailsResolver = resolver,
        };

        // A fetched real description arriving on a still-masked row (the backfill path)
        // must not change what the row displays — or what search can match — until the
        // row's own explicit reveal.
        var resolves = 0;
        Func<AchievementItemViewModel, Task> resolver = item =>
        {
            resolves++;
            item.RevealedDescription = "Reach the hidden ending.";
            item.IsRevealPending = false;
            return Task.CompletedTask;
        };
        var backfilled = HiddenRow(unlocked: false, resolver);
        backfilled.RevealedDescription = "Reach the hidden ending.";
        True(backfilled.IsMasked);
        Equal("Hidden achievement", backfilled.DisplayNameText);
        Equal("Click to reveal what this achievement is.", backfilled.DescriptionText);
        True(!AchievementTextFilter.Matches(
            "hidden ending", backfilled.DisplayNameText, backfilled.DescriptionText));

        // Its reveal shows the stored text without another lookup.
        backfilled.RevealCommand.Execute(null);
        True(backfilled.IsRevealed && !backfilled.IsMasked);
        Equal("Secret Ending", backfilled.DisplayNameText);
        Equal("Reach the hidden ending.", backfilled.DescriptionText);
        Equal(0, resolves);

        // A row without a stored description resolves exactly once, even when clicked again.
        var fetchedRow = HiddenRow(unlocked: false, resolver);
        fetchedRow.RevealCommand.Execute(null);
        fetchedRow.RevealCommand.Execute(null);
        Equal(1, resolves);
        Equal("Reach the hidden ending.", fetchedRow.DescriptionText);

        // An unlocked hidden row is never masked; it invites the lookup and resolves on click.
        var unlockedRow = HiddenRow(unlocked: true, resolver);
        True(!unlockedRow.IsMasked);
        Equal("Click to look up the hidden description.", unlockedRow.DescriptionText);
        unlockedRow.RevealCommand.Execute(null);
        Equal(2, resolves);
        Equal("Reach the hidden ending.", unlockedRow.DescriptionText);

        // While a lookup is in flight the row says so; a lookup that finds nothing
        // falls back to the placeholder and stays clickable for a retry.
        var pendingRow = HiddenRow(unlocked: false, _ => Task.CompletedTask);
        pendingRow.RevealCommand.Execute(null);
        True(pendingRow.IsRevealPending);
        Equal("Looking up the hidden description…", pendingRow.DescriptionText);
        pendingRow.IsRevealPending = false;
        Equal("The description stays hidden until you unlock it. Try Find guide.",
            pendingRow.DescriptionText);

        // Rows with no resolver (Xbox/PlayStation, or a schema that has the text) never look up.
        var plainRow = HiddenRow(unlocked: false, resolver: null);
        plainRow.RevealCommand.Execute(null);
        Equal(2, resolves);
        await Task.CompletedTask;
    }

    private static async Task CheckHiddenNameTogglesAsync()
    {
        // The per-platform preference unmasks the NAME only: the description stays
        // click-to-reveal, so search gains the name but never the hidden text.
        var row = new AchievementItemViewModel(
            "SECRET_END", "Secret Ending", "", hidden: true, "", "", 3.5,
            unlocked: false, null, null, null, gamerscore: null, isPinnable: true);
        True(row.IsMasked && row.IsNameMasked);
        Equal("Hidden achievement", row.DisplayNameText);

        row.ShowHiddenName = true;
        True(row.IsMasked && !row.IsNameMasked);
        Equal("Secret Ending", row.DisplayNameText);
        Equal("Click to reveal what this achievement is.", row.DescriptionText);
        True(AchievementTextFilter.Matches("secret", row.DisplayNameText, row.DescriptionText));

        // Turning the preference back off re-masks a still-unrevealed name live.
        row.ShowHiddenName = false;
        Equal("Hidden achievement", row.DisplayNameText);

        // An Xbox-style secret row: the teaser is its Description while locked, the real
        // text is staged as RevealedDescription — masked first, genuine text on reveal.
        var xbox = new AchievementItemViewModel(
            "12", "MP 1000", "Keep playing to unlock this secret achievement.", hidden: true,
            "", "", 1.0, unlocked: false, null, null, null, gamerscore: 75, isPinnable: true)
        {
            RevealedDescription = "Participate in 1000 ranked Multiplayer games of any type.",
        };
        Equal("Click to reveal what this achievement is.", xbox.DescriptionText);
        // Even with the name shown, the staged real text is not searchable before reveal.
        xbox.ShowHiddenName = true;
        True(!AchievementTextFilter.Matches("1000 ranked", xbox.DisplayNameText, xbox.DescriptionText));
        xbox.RevealCommand.Execute(null);
        Equal("Participate in 1000 ranked Multiplayer games of any type.", xbox.DescriptionText);

        // Unlocked rows are never masked regardless of the preference.
        var unlockedRow = new AchievementItemViewModel(
            "A", "Armacham", "Completed Interval 7.", hidden: true, "", "", 24.3,
            unlocked: true, DateTimeOffset.UtcNow, null, null, gamerscore: 5, isPinnable: true);
        True(!unlockedRow.IsMasked && !unlockedRow.IsNameMasked);
        Equal("Armacham", unlockedRow.DisplayNameText);

        // Wiring: settings load/save, the three checkboxes, per-platform row assignment,
        // and live re-application when settings change.
        var root = FindRepositoryRoot();
        var settingsView = await File.ReadAllTextAsync(Path.Combine(
            root, "src", "AchievementTracker.App", "Views", "SettingsPanel.xaml.cs"));
        foreach (var pin in new[]
        {
            "SteamShowHiddenNamesBox.IsChecked = settings.SteamShowHiddenNames;",
            "XboxShowHiddenNamesBox.IsChecked = settings.XboxShowHiddenNames;",
            "PsnShowHiddenNamesBox.IsChecked = settings.PsnShowHiddenNames;",
            "_settings.SteamShowHiddenNames = SteamShowHiddenNamesBox.IsChecked == true;",
            "_settings.XboxShowHiddenNames = XboxShowHiddenNamesBox.IsChecked == true;",
            "_settings.PsnShowHiddenNames = PsnShowHiddenNamesBox.IsChecked == true;",
        })
        {
            True(settingsView.Contains(pin, StringComparison.Ordinal));
        }

        var settingsXaml = await File.ReadAllTextAsync(Path.Combine(
            root, "src", "AchievementTracker.App", "Views", "SettingsPanel.xaml"));
        True(settingsXaml.Contains("x:Name=\"SteamShowHiddenNamesBox\"", StringComparison.Ordinal));
        True(settingsXaml.Contains("x:Name=\"XboxShowHiddenNamesBox\"", StringComparison.Ordinal));
        True(settingsXaml.Contains("x:Name=\"PsnShowHiddenNamesBox\"", StringComparison.Ordinal));
        // Owner layout rule: the Steam checkbox sits above the problem-games expander.
        True(settingsXaml.IndexOf("x:Name=\"SteamShowHiddenNamesBox\"", StringComparison.Ordinal) <
             settingsXaml.IndexOf("x:Name=\"SteamProblemSection\"", StringComparison.Ordinal));
        // PlayStation terminology: the PlayStation checkbox says trophies, never achievements.
        // Sweep 2026-08 P7 (0.52.61): the bare needle was also satisfied by the checkbox's
        // AutomationProperties.Name mirror, so retitling the VISIBLE label to
        // "achievements" — the exact wording drift this pin exists to forbid — left it
        // green on the a11y string (which, per the recorded accessibility stance, is not
        // the guarded surface). Slice the PSN checkbox and assert the visible TextBlock.
        var psnHiddenBox = settingsXaml.IndexOf(
            "x:Name=\"PsnShowHiddenNamesBox\"", StringComparison.Ordinal);
        True(psnHiddenBox >= 0);
        var psnHiddenBoxEnd = settingsXaml.IndexOf(
            "</CheckBox>", psnHiddenBox, StringComparison.Ordinal);
        True(psnHiddenBoxEnd > psnHiddenBox);
        True(settingsXaml[psnHiddenBox..psnHiddenBoxEnd].Contains(
            "<TextBlock Text=\"Show hidden trophies' names\" />", StringComparison.Ordinal));

        foreach (var (file, setting) in new[]
        {
            ("MainViewModel.cs", "ShowHiddenName = _settings.SteamShowHiddenNames"),
            ("XboxViewModel.cs", "ShowHiddenName = _settings.XboxShowHiddenNames"),
            ("PsnViewModel.cs", "ShowHiddenName = _settings.PsnShowHiddenNames"),
        })
        {
            var source = await File.ReadAllTextAsync(Path.Combine(
                root, "src", "AchievementTracker.App", "ViewModels", file));
            True(source.Contains(setting, StringComparison.Ordinal));
            True(source.Contains("foreach (var row in Achievements) row.ShowHiddenName =",
                StringComparison.Ordinal));
        }

        // The guide link follows the NAME mask (it searches by real name).
        var appXaml = await File.ReadAllTextAsync(Path.Combine(
            root, "src", "AchievementTracker.App", "App.xaml"));
        True(appXaml.Contains(
            "Visibility=\"{Binding IsNameMasked, Converter={StaticResource InvBoolToVis}}\"",
            StringComparison.Ordinal));

        // Xbox stages the real description for locked secret rows.
        var xboxVm = await File.ReadAllTextAsync(Path.Combine(
            root, "src", "AchievementTracker.App", "ViewModels", "XboxViewModel.cs"));
        True(xboxVm.Contains("RevealedDescription = !unlocked && def.Secret && def.Description.Length > 0",
            StringComparison.Ordinal));
    }

    // Owner-found (22 July 2026): Murdered: Soul Suspect's Xbox 360 title history claims
    // 49 achievements while exactly 48 exist worth the full 1000 G, the 360 definitions
    // endpoint returns nothing to refute it, and the no-shrink guards preserved the
    // inflated total forever — a fully completed game showed as one-remaining and
    // re-fetched on every view. The evidence-gated correction is the one deliberate
    // exception to no-shrink; the upsert clamp keeps the stale total from bouncing back.
    private static async Task CheckXboxInflatedTotalCorrectionAsync()
    {
        static XboxSnapshot AllEarnedSnapshot(int count, int scoreEach) => new(
            "title",
            Enumerable.Range(1, count).Select(i => new XboxAchievementDef(
                i.ToString(), "scid", $"A{i}", "", "", false, "", scoreEach, null)).ToList(),
            Enumerable.Range(1, count).ToDictionary(
                i => $"scid:{i}",
                i => new XboxAchievementState(i.ToString(), "scid", "achieved", DateTimeOffset.UtcNow, null, null)),
            DateTimeOffset.UtcNow);

        // The gate fires only on airtight evidence: all earned, full score accounted for,
        // and a claimed total larger than what provably exists.
        var proven = AllEarnedSnapshot(48, 20); // 48 × 20 G = 960
        True(XboxCompletionCorrection.ShouldCorrect(proven, 960, 960, 49));
        True(!XboxCompletionCorrection.ShouldCorrect(proven, 960, 960, 48));  // nothing inflated
        True(!XboxCompletionCorrection.ShouldCorrect(proven, 940, 960, 49));  // score not fully earned
        True(!XboxCompletionCorrection.ShouldCorrect(proven, 1000, 1000, 49)); // score gap: a real 49th could hold the rest
        True(!XboxCompletionCorrection.ShouldCorrect(AllEarnedSnapshot(0, 0), 0, 0, 1));
        var oneLocked = proven with
        {
            PlayerState = proven.PlayerState.ToDictionary(
                p => p.Key,
                p => p.Key == "scid:48" ? p.Value with { State = "inProgress" } : p.Value),
        };
        True(!XboxCompletionCorrection.ShouldCorrect(oneLocked, 960, 960, 49));

        await WithCacheAsync(cache =>
        {
            const string account = "xuid";
            // The Murdered shape in miniature: 2 of a claimed 3, full score earned.
            cache.UpsertXboxGames(account, [new XboxGame("t", "Game", null, null, 2, 3, 100, 100)]);

            // Correction lowers the total to the proven earned count…
            True(cache.CorrectXboxAchTotal(account, "t", 2));
            var row = cache.GetXboxGames(account).Single();
            Equal(2, row.AchUnlocked);
            Equal(2, row.AchTotal);

            // …and the clamp stops the stale service total from re-raising it…
            cache.UpsertXboxGames(account, [new XboxGame("t", "Game", null, null, 2, 3, 100, 100)]);
            row = cache.GetXboxGames(account).Single();
            Equal(2, row.AchTotal);

            // …while genuine new content (Gamerscore total rises too) still raises.
            cache.UpsertXboxGames(account, [new XboxGame("t", "Game", null, null, 2, 3, 100, 150)]);
            row = cache.GetXboxGames(account).Single();
            Equal(3, row.AchTotal);
            Equal(150, row.ScoreTotal);

            // The correction itself refuses rows that are not provably complete.
            cache.UpsertXboxGames(account, [new XboxGame("u", "Other", null, null, 1, 3, 50, 100)]);
            True(!cache.CorrectXboxAchTotal(account, "u", 1));
            Equal(3, cache.GetXboxGames(account).First(g => g.TitleId == "u").AchTotal);

            // The ordinary no-shrink raise for incomplete rows is untouched.
            cache.UpsertXboxGames(account, [new XboxGame("u", "Other", null, null, 1, 4, 50, 100)]);
            Equal(4, cache.GetXboxGames(account).First(g => g.TitleId == "u").AchTotal);
            return Task.CompletedTask;
        });

        // Wiring: the view path runs the correction after the existing repairs.
        var xboxVm = await File.ReadAllTextAsync(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "ViewModels", "XboxViewModel.cs"));
        True(xboxVm.Contains("TryCorrectInflatedTotal(game, snapshot);", StringComparison.Ordinal));
        True(xboxVm.Contains("XboxCompletionCorrection.ShouldCorrect(", StringComparison.Ordinal));
    }

    // Audit 2026-07, the last carried "already-known" item, never observed live but
    // code-reachable. UpsertXboxGames' clamp exempts a "provably complete" row from the
    // no-shrink raise, but at ach_total = 0 both completeness tests are vacuous — 0 = 0
    // unlocked — so a title history reporting full Gamerscore with no achievement counts
    // satisfied every condition and the row refused EVERY later total unless the Gamerscore
    // total rose. A game TheFeeN_ has played would read "no achievements" permanently, and look
    // exactly like a game that genuinely has none.
    //
    // The fix is a TIGHTENING (a zero total is unknown, not complete), so the second and
    // third legs matter as much as the first: they prove the inflated-history protection
    // this clamp exists for is still intact.
    private static async Task CheckXboxZeroTotalIsUnknownNotCompleteAsync()
    {
        await WithCacheAsync(cache =>
        {
            const string account = "xuid";

            // The trap, then a later and better response. It must be adopted.
            cache.UpsertXboxGames(account, [new XboxGame("trap", "Trapped", null, null, 0, 0, 100, 100)]);
            cache.UpsertXboxGames(account, [new XboxGame("trap", "Trapped", null, null, 0, 12, 100, 100)]);
            Equal(12, cache.GetXboxGames(account).First(g => g.TitleId == "trap").AchTotal);

            // A row with a KNOWN complete total still refuses an inflated claim…
            cache.UpsertXboxGames(account, [new XboxGame("real", "Real", null, null, 2, 2, 100, 100)]);
            cache.UpsertXboxGames(account, [new XboxGame("real", "Real", null, null, 2, 3, 100, 100)]);
            Equal(2, cache.GetXboxGames(account).First(g => g.TitleId == "real").AchTotal);

            // …and genuine new content, which raises the Gamerscore total too, still lands.
            cache.UpsertXboxGames(account, [new XboxGame("real", "Real", null, null, 2, 3, 100, 150)]);
            var row = cache.GetXboxGames(account).First(g => g.TitleId == "real");
            Equal(3, row.AchTotal);
            Equal(150, row.ScoreTotal);
            return Task.CompletedTask;
        });
    }

    private static async Task CheckDataBackupAsync()
    {
        // Weekly cadence: due when never run or 7+ days old.
        var now = DateTimeOffset.Now;
        True(DataBackup.IsAutoBackupDue(null, now));
        True(DataBackup.IsAutoBackupDue(now.AddDays(-8), now));
        True(!DataBackup.IsAutoBackupDue(now.AddDays(-6), now));

        // End-to-end under the process quarantine: AppPaths is redirected, so fixture
        // data files stand in for the owner's real ones. Existing quarantine files are
        // restored afterwards so later checks see whatever they expect.
        Directory.CreateDirectory(AppPaths.DataDir);
        var preserved = new Dictionary<string, byte[]?>();
        foreach (var path in new[] { AppPaths.SettingsPath, AppPaths.SettingsPath + ".bak", AppPaths.CacheDbPath })
            preserved[path] = File.Exists(path) ? await File.ReadAllBytesAsync(path) : null;

        var dest = Path.Combine(Path.GetTempPath(),
            "AchievementTrackerChecks", "backup-" + Guid.NewGuid().ToString("N"));
        try
        {
            await File.WriteAllTextAsync(AppPaths.SettingsPath, "{\"fixture\":true}");
            await File.WriteAllTextAsync(AppPaths.SettingsPath + ".bak", "{}");
            if (File.Exists(AppPaths.CacheDbPath)) File.Delete(AppPaths.CacheDbPath);
            using (var db = new SqliteConnection($"Data Source={AppPaths.CacheDbPath};Pooling=False"))
            {
                db.Open();
                using var create = db.CreateCommand();
                create.CommandText = "CREATE TABLE fixture(x INTEGER); INSERT INTO fixture VALUES (42);";
                create.ExecuteNonQuery();
            }

            var zip = DataBackup.CreateBackup(dest, now);
            True(File.Exists(zip));
            True(Path.GetFileName(zip).StartsWith(DataBackup.FilePrefix, StringComparison.Ordinal));
            var restored = Path.Combine(dest, "restored-cache.db");
            using (var archive = System.IO.Compression.ZipFile.OpenRead(zip))
            {
                var names = archive.Entries.Select(e => e.FullName).ToList();
                True(names.Contains("settings.json"));
                True(names.Contains("settings.json.bak"));
                True(names.Contains("cache.db"));
                archive.Entries.First(e => e.FullName == "cache.db").ExtractToFile(restored);
            }
            // The archived database is a genuine, openable SQLite copy with the data.
            using (var check = new SqliteConnection($"Data Source={restored};Mode=ReadOnly;Pooling=False"))
            {
                check.Open();
                using var query = check.CreateCommand();
                query.CommandText = "SELECT x FROM fixture";
                Equal(42L, (long)query.ExecuteScalar()!);
            }
            File.Delete(restored);

            // Retention: distinct-stamp backups prune to the newest five, oldest deleted.
            for (var i = 1; i <= 6; i++)
                DataBackup.CreateBackup(dest, now.AddMinutes(i));
            var kept = Directory.GetFiles(dest, DataBackup.FilePrefix + "*.zip")
                .Select(Path.GetFileName).OrderBy(f => f, StringComparer.Ordinal).ToList();
            Equal(DataBackup.RetainedBackups, kept.Count);
            True(!kept.Contains(Path.GetFileName(zip))); // the original (oldest) was pruned
        }
        finally
        {
            foreach (var (path, bytes) in preserved)
            {
                if (bytes is null) File.Delete(path);
                else await File.WriteAllBytesAsync(path, bytes);
            }
            TryDeleteDirectory(dest);
        }

        // Wiring: the settings carry the folder + weekly clock, the Settings tab has the
        // section and both actions, and startup runs the weekly backup fail-soft.
        var root = FindRepositoryRoot();
        var settingsView = await File.ReadAllTextAsync(Path.Combine(
            root, "src", "AchievementTracker.App", "Views", "SettingsPanel.xaml.cs"));
        True(settingsView.Contains("BackupFolderBox.Text = settings.BackupFolder ?? \"\";", StringComparison.Ordinal));
        True(settingsView.Contains("_settings.BackupFolder = string.IsNullOrWhiteSpace(BackupFolderBox.Text)", StringComparison.Ordinal));
        True(settingsView.Contains("DataBackup.CreateBackup(folder, DateTimeOffset.Now)", StringComparison.Ordinal));
        // Owner-reported (22 July 2026): choosing a folder persists immediately — backing
        // out of Settings without Save must not lose it or leave the weekly backup unarmed.
        var choose = settingsView.IndexOf("ChooseBackupFolderButton_Click", StringComparison.Ordinal);
        var persist = settingsView.IndexOf("_settings.BackupFolder = dialog.FolderName;", StringComparison.Ordinal);
        var persistSave = settingsView.IndexOf("if (!TrySaveSettings()) return;", choose, StringComparison.Ordinal); // M23: a guarded save
        True(choose >= 0 && persist > choose && persistSave > persist);
        var settingsXaml = await File.ReadAllTextAsync(Path.Combine(
            root, "src", "AchievementTracker.App", "Views", "SettingsPanel.xaml"));
        True(settingsXaml.Contains("x:Name=\"BackupFolderBox\"", StringComparison.Ordinal));
        True(settingsXaml.Contains("x:Name=\"BackupNowButton\"", StringComparison.Ordinal));
        var main = await File.ReadAllTextAsync(Path.Combine(
            root, "src", "AchievementTracker.App", "ViewModels", "MainViewModel.cs"));
        True(main.Contains("_ = RunWeeklyBackupIfDueAsync();", StringComparison.Ordinal));
        True(main.Contains("DataBackup.IsAutoBackupDue(_settings.LastAutoBackupAt", StringComparison.Ordinal));
    }

    private static async Task CheckClosestToCompletionSortAsync()
    {
        // Row sort keys share one contract on all three platforms: bucket 0 = in
        // progress, 1 = counts not confirmed, 2 = completed (the bottom block).
        var steam = new GameItemViewModel(new OwnedGame(1, "Game", 0, null));
        Equal(1, steam.CompletionSortBucket); // counts still unknown (null)
        Equal(int.MaxValue, steam.CompletionRemaining);
        steam.SetCounts(8, 10);
        Equal(0, steam.CompletionSortBucket);
        Equal(2, steam.CompletionRemaining);
        Equal(0.8, steam.CompletionFraction);
        steam.SetCounts(10, 10);
        Equal(2, steam.CompletionSortBucket);

        var xbox = new XboxGameItemViewModel(new XboxGame("t1", "Title", null, null, 0, 0, 0, 0));
        Equal(1, xbox.CompletionSortBucket);
        xbox.SetCounts(1, 50);
        Equal(49, xbox.CompletionRemaining);
        var psn = new PsnGameItemViewModel(new PsnGame(
            "NPWR1", "trophy2", "Game", null, "PS5", null, 0,
            PsnTrophyCounts.Zero, PsnTrophyCounts.Zero));
        Equal(1, psn.CompletionSortBucket);
        psn.SetCounts(30, 31);
        Equal(0, psn.CompletionSortBucket);
        Equal(1, psn.CompletionRemaining);

        // The shared sorter really orders a live view: in-progress first (fewest
        // remaining, or highest percentage), unknown-count games next, completed last —
        // and switching back restores the default recently-played ordering.
        await RunOnStaAsync(() =>
        {
            GameItemViewModel Game(string name, long played, int? unlocked, int? total)
            {
                var row = new GameItemViewModel(new OwnedGame(1, name, 0, null, played));
                if (unlocked is { } u && total is { } t) row.SetCounts(u, t);
                return row;
            }

            var oneLeft = Game("one-left", 100, 9, 10);        // 1 remaining, 90%
            var richPercent = Game("rich", 200, 98, 100);      // 2 remaining, 98%
            var unknown = Game("unknown", 400, null, null);
            var done = Game("done", 300, 5, 5);
            var view = new ListCollectionView(
                new List<GameItemViewModel> { done, unknown, richPercent, oneLeft });

            GameListSort.Apply(view, byCompletion: true, byPercent: false,
                nameof(GameItemViewModel.HasNoAchievements), nameof(GameItemViewModel.LastPlayedUnix));
            Equal("one-left,rich,unknown,done",
                string.Join(",", view.Cast<GameItemViewModel>().Select(g => g.Name)));

            GameListSort.Apply(view, byCompletion: true, byPercent: true,
                nameof(GameItemViewModel.HasNoAchievements), nameof(GameItemViewModel.LastPlayedUnix));
            Equal("rich,one-left,unknown,done",
                string.Join(",", view.Cast<GameItemViewModel>().Select(g => g.Name)));

            GameListSort.Apply(view, byCompletion: false, byPercent: false,
                nameof(GameItemViewModel.HasNoAchievements), nameof(GameItemViewModel.LastPlayedUnix));
            Equal("unknown,done,rich,one-left",
                string.Join(",", view.Cast<GameItemViewModel>().Select(g => g.Name)));
        });

        // Wiring: all three tabs expose the mode + secondary toggle, and all three view
        // models apply the shared sorter.
        var root = FindRepositoryRoot();
        var xaml = await File.ReadAllTextAsync(Path.Combine(
            root, "src", "AchievementTracker.App", "MainWindow.xaml"));
        const string modeBox = "Content=\"Closest to 100%\" IsChecked=\"{Binding SortByCompletion}\"";
        Equal(4, (xaml.Length - xaml.Replace(modeBox, "", StringComparison.Ordinal).Length) / modeBox.Length);
        const string percentBox = "IsChecked=\"{Binding CompletionSortByPercent}\"";
        Equal(4, (xaml.Length - xaml.Replace(percentBox, "", StringComparison.Ordinal).Length) / percentBox.Length);
        True(xaml.Contains("fewest trophies remaining", StringComparison.Ordinal)); // PSN terminology

        foreach (var file in new[] { "MainViewModel.cs", "XboxViewModel.cs", "PsnViewModel.cs" })
        {
            var source = await File.ReadAllTextAsync(Path.Combine(
                root, "src", "AchievementTracker.App", "ViewModels", file));
            True(source.Contains("private void ApplyGameSort() => GameListSort.Apply(", StringComparison.Ordinal));
            True(source.Contains("GameListSort.RegisterLiveSortingProperties(liveGames);", StringComparison.Ordinal));
        }
    }

    private static async Task CheckUnlockCelebrationsAsync()
    {
        // Owner design (22 July 2026): celebrate 100% completion, platinum trophies, and
        // sub-5% rarity — in that priority order; styling only.
        Equal(UnlockCelebrationKind.GameComplete, UnlockCelebrations.Decide(true, "platinum", 0.5));
        Equal(UnlockCelebrationKind.Platinum, UnlockCelebrations.Decide(false, "Platinum", 0.5));
        Equal(UnlockCelebrationKind.UltraRare, UnlockCelebrations.Decide(false, "gold", 4.9));
        Equal(UnlockCelebrationKind.None, UnlockCelebrations.Decide(false, "", 5.0)); // exclusive bar
        Equal(UnlockCelebrationKind.None, UnlockCelebrations.Decide(false, "", null));
        Equal(UnlockCelebrationKind.None, UnlockCelebrations.Decide(false, "", 0)); // 0 = no data
        Equal(UnlockCelebrationKind.None, UnlockCelebrations.Decide(false, "bronze", 60));
        // 0.55.29 (owner pick, 24 September 2026): the Mythic outranks everything, including
        // the 100% it usually coincides with; absent, nothing else moves.
        Equal(UnlockCelebrationKind.Mythic, UnlockCelebrations.Decide(true, "", 0.5, completesMythic: true));
        Equal(UnlockCelebrationKind.Mythic, UnlockCelebrations.Decide(false, "platinum", 60, completesMythic: true));
        Equal(UnlockCelebrationKind.GameComplete, UnlockCelebrations.Decide(true, "", 0.5, completesMythic: false));
        True(UnlockCelebrations.Label(UnlockCelebrationKind.Mythic, null)
            .Contains("MYTHIC", StringComparison.Ordinal));

        // Labels: platform-safe wording (platinum says trophy), rarity carries its number,
        // and a normal unlock stays empty so the toast is untouched.
        True(UnlockCelebrations.Label(UnlockCelebrationKind.GameComplete, null)
            .Contains("100%", StringComparison.Ordinal));
        True(UnlockCelebrations.Label(UnlockCelebrationKind.Platinum, null)
            .Contains("TROPHY", StringComparison.Ordinal));
        True(UnlockCelebrations.Label(UnlockCelebrationKind.UltraRare, 1.2)
            .Contains($"{1.2:0.#}%", StringComparison.Ordinal));
        Equal("", UnlockCelebrations.Label(UnlockCelebrationKind.None, 1.0));

        // Wiring: all three platform toast sites decide a celebration, the window restyles
        // only (header + border), and the sound/duration lines are unchanged.
        var root = FindRepositoryRoot();
        var vmRoot = Path.Combine(root, "src", "AchievementTracker.App", "ViewModels");
        var main = await File.ReadAllTextAsync(Path.Combine(vmRoot, "MainViewModel.cs"));
        // 0.55.106: Steam's call also passes the SET COMPLETE verdict (the pin follows the change).
        True(main.Contains("UnlockCelebrations.Decide(completesGame, \"\", rarity, completesSet: completedSet is not null)", StringComparison.Ordinal));
        var xbox = await File.ReadAllTextAsync(Path.Combine(vmRoot, "XboxViewModel.cs"));
        // CR-09(a) (26 July 2026 review): Xbox deliberately no longer matches the other two
        // platforms here. Its RTA push raises the unlock BEFORE any state write and wins the
        // race against the poll by design, so the library row was permanently one unlock
        // short and the completing achievement never celebrated. The decision now comes from
        // a cache count that includes the incoming unlock. Steam and PlayStation genuinely
        // refresh state before raising (PsnWatcher.cs saves the snapshot then invokes
        // StateRefreshed), so their row tests are correct — do NOT "restore symmetry" here.
        // 0.55.29: the same call now also carries the server-group Mythic verdict.
        True(xbox.Contains("UnlockCelebrations.Decide(completesGame, \"\", def.RarityPercent, completesMythic)",
            StringComparison.Ordinal));
        True(xbox.Contains("XboxUnlockCompletion.Completes(", StringComparison.Ordinal));
        True(!xbox.Contains("Decide(row?.IsCompleted", StringComparison.Ordinal));
        var psn = await File.ReadAllTextAsync(Path.Combine(vmRoot, "PsnViewModel.cs"));
        // 0.55.93 (PSR-09, D3): the row test is gated on the batch's completion carrier.
        True(psn.Contains("UnlockCelebrations.Decide(row?.IsCompleted == true && carries, def.Type, state.RarityPercent)",
            StringComparison.Ordinal));

        var toast = await File.ReadAllTextAsync(Path.Combine(
            root, "src", "AchievementTracker.App", "Views", "NotificationWindow.xaml.cs"));
        True(toast.Contains("HeaderText.Text = celebration;", StringComparison.Ordinal));
        True(toast.Contains("TimeSpan.FromSeconds(7)", StringComparison.Ordinal)); // duration unchanged
        // Sweep 2026-08 P5 (0.52.59): "same sound path" means ShowUnlock's — but the bare
        // needle also matched the Settings preview toast (ShowTest), so deleting the ping
        // from the REAL funnel left every platform's unlocks silent, the pin green, and
        // the obvious manual test fooled too (the preview button still pinged). Slice the
        // funnel's body, the ShowNowPlaying technique from the now-playing check.
        var celebrationFunnel = toast.IndexOf(
            "public static void ShowUnlock", StringComparison.Ordinal);
        var celebrationFunnelEnd = toast.IndexOf(
            "public static void", celebrationFunnel + 1, StringComparison.Ordinal);
        True(celebrationFunnel >= 0 && celebrationFunnelEnd > celebrationFunnel);
        True(toast[celebrationFunnel..celebrationFunnelEnd].Contains(
            "UnlockSound.Play();", StringComparison.Ordinal));     // same sound path
    }

    private static async Task CheckMutedLockedIconsAsync()
    {
        // Xbox/PlayStation ship one image for both states, so their locked rows mute;
        // Steam's dedicated grey art keeps its normal presentation; unlocking un-mutes live.
        static AchievementItemViewModel Row(bool unlocked, string icon, string iconGray) => new(
            "a", "A", "", false, icon, iconGray, null, unlocked,
            unlocked ? DateTimeOffset.UtcNow : null, null, null, null, isPinnable: true);

        var xboxLocked = Row(unlocked: false, "https://img.example/one.png", "https://img.example/one.png");
        True(!xboxLocked.HasDistinctLockedIcon && xboxLocked.IsIconMuted);
        xboxLocked.Unlocked = true;
        True(!xboxLocked.IsIconMuted);

        var steamLocked = Row(unlocked: false, "https://img.example/colour.jpg", "https://img.example/grey.jpg");
        True(steamLocked.HasDistinctLockedIcon && !steamLocked.IsIconMuted);

        // A missing grey URL falls back to the colour icon, which mutes while locked.
        True(Row(unlocked: false, "https://img.example/one.png", "").IsIconMuted);
        True(!Row(unlocked: true, "https://img.example/one.png", "").IsIconMuted);

        // 0.52.6 (owner-reported: Steam's schema hands out grey URLs that 404 until Valve
        // generates the variants for a brand-new title, blanking every locked row): a
        // locked row with distinct grey art declares the colour icon as its LOAD-FAILURE
        // stand-in; rows already showing the colour icon declare nothing.
        Equal("https://img.example/colour.jpg", steamLocked.DisplayIconFallback);
        True(xboxLocked.DisplayIconFallback is null);        // unlocked by this point
        True(Row(unlocked: true, "https://img.example/colour.jpg",
            "https://img.example/grey.jpg").DisplayIconFallback is null);
        True(Row(unlocked: false, "https://img.example/one.png", "").DisplayIconFallback is null);
        // The wiring, scoped: the row template binds it, and SafeRemoteImage walks it only
        // after the primary yields nothing (per the sweep convention).
        var appRoot = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        var rowXaml = File.ReadAllText(Path.Combine(appRoot, "App.xaml"));
        var rowIcon = rowXaml.IndexOf(@"Url=""{Binding DisplayIcon}""", StringComparison.Ordinal);
        True(rowIcon >= 0);
        var rowFallback = rowXaml.IndexOf(
            @"FallbackUrl=""{Binding DisplayIconFallback}""", rowIcon, StringComparison.Ordinal);
        True(rowFallback >= 0 && rowFallback - rowIcon < 200);
        var safeImage = File.ReadAllText(Path.Combine(appRoot, "SafeRemoteImage.cs"));
        var primaryMiss = safeImage.IndexOf("if (bytes is null)", StringComparison.Ordinal);
        True(primaryMiss >= 0);
        var fallbackWalk = safeImage.IndexOf(
            "bytes = await App.Images.DownloadAsync(fallback, cancellation.Token);",
            primaryMiss, StringComparison.Ordinal);
        True(fallbackWalk >= 0 && fallbackWalk - primaryMiss < 700);
        // The card's chain gained the documented last resort the same way. Since
        // 0.52.7 the chain runs through the negative-art memo's walker, so the pin
        // is the rung ORDER handed to it — portrait, header, stored icon.
        var renderer = File.ReadAllText(Path.Combine(appRoot, "SessionCardRenderer.cs"));
        var artChain = renderer.IndexOf(
            "SafeRemoteImage.ArtMisses.WalkAsync(", StringComparison.Ordinal);
        True(artChain >= 0);
        var lastResort = renderer.IndexOf(
            "card.ArtUrl, card.ArtFallbackUrl, card.ArtLastResortUrl",
            artChain, StringComparison.Ordinal);
        True(lastResort >= 0 && lastResort - artChain < 200);

        // The greyscale copy: every pixel lands on R==G==B with alpha untouched.
        await RunOnStaAsync(() =>
        {
            var pixels = new byte[]
            {
                0, 0, 255, 255,     // opaque red
                255, 0, 0, 128,     // half-transparent blue
            };
            var source = BitmapSource.Create(2, 1, 96, 96, PixelFormats.Bgra32, null, pixels, 8);
            var muted = SafeRemoteImage.CreateMutedSource(source);
            Equal(PixelFormats.Bgra32, muted.Format);
            var result = new byte[8];
            muted.CopyPixels(result, 8, 0);
            True(result[0] == result[1] && result[1] == result[2]); // grey
            Equal((byte)255, result[3]);                            // alpha preserved
            True(result[4] == result[5] && result[5] == result[6]);
            Equal((byte)128, result[7]);
            True(result[2] != result[6]); // red and blue land on different luma
            True(muted.IsFrozen);
        });

        // Wiring: the achievement row binds the mute, and toggling Muted re-presents
        // without another download (only Url/DecodePixelWidth reload).
        var root = FindRepositoryRoot();
        var appXaml = await File.ReadAllTextAsync(Path.Combine(
            root, "src", "AchievementTracker.App", "App.xaml"));
        True(appXaml.Contains("Muted=\"{Binding IsIconMuted}\"", StringComparison.Ordinal));
        var control = await File.ReadAllTextAsync(Path.Combine(
            root, "src", "AchievementTracker.App", "SafeRemoteImage.cs"));
        True(control.Contains("new PropertyMetadata(false, OnMutedChanged)", StringComparison.Ordinal));
        True(control.Contains("image.ApplyPresentation();", StringComparison.Ordinal));
    }

    private static async Task CheckSteamArtAdoptsLateAsync()
    {
        // The art auto-heal (owner-approved 9 Aug 2026, after the class hit him a third
        // time — the Division twice, then ReStory): a brand-new Steam title's schema
        // ships without icon fields for ~1.5 h (the four-clocks fact), so rows built in
        // that window rendered blank squares and NOTHING re-attempted them — only a
        // manual Refresh or a restart healed the pane. Rows now adopt later-arriving
        // URLs in place: the adopt-late family's fourth member (baseline 0.51.5, name
        // 0.52.4, group label 0.52.12).
        static AchievementItemViewModel Row(bool unlocked, string icon, string iconGray) => new(
            "a", "A", "", false, icon, iconGray, null, unlocked,
            unlocked ? DateTimeOffset.UtcNow : null, null, null, null, isPinnable: true);

        // A blank locked row adopts both fields, and every icon-derived binding is
        // NOTIFIED — a silent adopt leaves the UI showing the blank it already painted,
        // which is the one-line bypass this leg exists to catch.
        var blank = Row(unlocked: false, "", "");
        True(blank.DisplayIcon is null);
        var raised = new List<string>();
        blank.PropertyChanged += (_, e) => raised.Add(e.PropertyName ?? "");
        True(blank.AdoptArt("https://img.example/colour.jpg", "https://img.example/grey.jpg"));
        Equal("https://img.example/grey.jpg", blank.DisplayIcon);
        Equal("https://img.example/colour.jpg", blank.DisplayIconFallback);
        True(blank.HasDistinctLockedIcon && !blank.IsIconMuted);
        True(raised.Contains(nameof(AchievementItemViewModel.DisplayIcon)));
        True(raised.Contains(nameof(AchievementItemViewModel.DisplayIconFallback)));
        True(raised.Contains(nameof(AchievementItemViewModel.IsIconMuted)));
        True(raised.Contains(nameof(AchievementItemViewModel.HasDistinctLockedIcon)));

        // Fill-gap ONLY (the 0.51.5 rule): a later snapshot may complete a row, never
        // rewrite it — and an unlocked blank row shows its colour icon on adoption.
        var partial = Row(unlocked: false, "https://img.example/c1.jpg", "");
        True(partial.AdoptArt("https://img.example/c2.jpg", "https://img.example/g.jpg"));
        Equal("https://img.example/c1.jpg", partial.IconUrl);
        Equal("https://img.example/g.jpg", partial.IconGrayUrl);
        var unlocked = Row(unlocked: true, "", "");
        True(unlocked.AdoptArt("https://img.example/colour.jpg", ""));
        Equal("https://img.example/colour.jpg", unlocked.DisplayIcon);

        // Empties are never adopted ("writing empties would look like data") and a
        // complete row is a silent no-op — no change, no events.
        var quiet = Row(unlocked: false, "", "");
        var quietRaised = 0;
        quiet.PropertyChanged += (_, _) => quietRaised++;
        True(!quiet.AdoptArt("", ""));
        True(!quiet.AdoptArt(null, null));
        Equal(0, quietRaised);
        True(!Row(unlocked: false, "https://img.example/c.jpg", "https://img.example/g.jpg")
            .AdoptArt("https://img.example/x.jpg", "https://img.example/y.jpg"));

        // The wiring (source pins — MainViewModel is not constructible in the runner,
        // the Configure seam gap's Steam sibling; the behaviour above is the real
        // assertion, these pin the hookup): the 1 s clock gates the probe, a finished
        // background sync adopts for the open game, the watch list is recomputed at the
        // single row-build choke point and cleared with the rows it tracks, the probe
        // fires only for a TRULY artless row (a grey-only gap must not probe forever —
        // the Division's grey variants lag the colour icons), and the pace is ten
        // minutes against Valve's ~1.5 h clock.
        var mainVm = await File.ReadAllTextAsync(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.App", "ViewModels", "MainViewModel.cs"));
        Equal(1, CountOf(mainVm, "TickSteamArtHeal();"));
        Equal(1, CountOf(mainVm, "if (appId == _artHealAppId) TryAdoptSelectedArt();"));
        Equal(1, CountOf(mainVm, "_artHealRows = Achievements.Where(a =>"));
        Equal(2, CountOf(mainVm, "_artHealRows = null;"));
        Equal(1, CountOf(mainVm, "if (!rows.Any(r => r.IconUrl.Length == 0)) return;"));
        Equal(1, CountOf(mainVm,
            "private static readonly TimeSpan SteamArtProbeInterval = TimeSpan.FromMinutes(10);"));
    }

    private static async Task CheckMissingArtMemoAsync()
    {
        // 0.52.7 (owner-reported: a brand-new title's 33-row pane took ~a minute —
        // every locked row paid a grey-art 404 round trip before its colour stand-in —
        // and the recap card re-spent its two dead store URLs on every render): a
        // session-scoped negative memo. Scope = the URL's directory, which for Steam
        // art is …/apps/{appid}/ — one scope per game, no platform-specific parsing.
        Equal("https://cdn.example/images/apps/123/",
            MissingArtMemo.Scope("https://cdn.example/images/apps/123/abc.jpg"));
        True(MissingArtMemo.Scope("https://cdn.example") is null);

        var memo = new MissingArtMemo();
        const string g1 = "https://cdn.example/images/apps/123/g1.jpg";
        const string g2 = "https://cdn.example/images/apps/123/g2.jpg";
        const string g3 = "https://cdn.example/images/apps/123/g3.jpg";

        // An exact recorded miss skips at once; an unseen sibling needs the threshold.
        memo.RecordMiss(g1);
        True(memo.ShouldSkip(g1));
        True(!memo.ShouldSkip(g2));   // one sibling miss is not yet a pattern
        memo.RecordMiss(g1);          // re-recording the same URL is not a second miss
        True(!memo.ShouldSkip(g2));
        memo.RecordMiss(g2);
        True(memo.ShouldSkip(g3));    // two distinct siblings: the game's greys are missing
        True(!memo.ShouldSkip("https://cdn.example/images/apps/999/g9.jpg")); // other games untouched

        // The capacity stop: a full memo silently refuses new entries rather than grow.
        var bounded = new MissingArtMemo(capacity: 2);
        bounded.RecordMiss("https://cap.example/a/1.jpg");
        bounded.RecordMiss("https://cap.example/a/2.jpg");
        bounded.RecordMiss("https://cap.example/b/3.jpg");
        True(!bounded.ShouldSkip("https://cap.example/b/3.jpg"));

        // The chain walker. A miss before a hit is recorded once the hit lands...
        var walkMemo = new MissingArtMemo();
        var attempts = new List<string>();
        Task<string?> Load(string url)
        {
            attempts.Add(url);
            return Task.FromResult(url.EndsWith("/ok.jpg", StringComparison.Ordinal)
                ? (string?)"loaded" : null);
        }

        var chain = new[] { "https://a.example/art/dead.jpg", "https://a.example/art/ok.jpg" };
        Equal("loaded", await walkMemo.WalkAsync(chain, Load));
        True(walkMemo.ShouldSkip("https://a.example/art/dead.jpg"));
        Equal(2, attempts.Count);

        // ...so the next walk skips straight to the rung that exists: one request.
        attempts.Clear();
        Equal("loaded", await walkMemo.WalkAsync(chain, Load));
        Equal(1, attempts.Count);
        Equal("https://a.example/art/ok.jpg", attempts[0]);

        // The FINAL candidate is never skipped — even when its scope has tripped, and
        // even when trailing null rungs would miscount it as non-final.
        var final = new MissingArtMemo();
        final.RecordMiss("https://b.example/apps/5/x.jpg");
        final.RecordMiss("https://b.example/apps/5/y.jpg");
        True(final.ShouldSkip("https://b.example/apps/5/z.jpg"));
        attempts.Clear();
        True(await final.WalkAsync(new[] { "https://b.example/apps/5/z.jpg", null }, Load) is null);
        Equal(1, attempts.Count);

        // An all-miss walk records nothing: that is what an outage looks like.
        var outage = new MissingArtMemo();
        True(await outage.WalkAsync(
            new[] { "https://c.example/art/a.jpg", "https://c.example/art/b.jpg" }, Load) is null);
        True(!outage.ShouldSkip("https://c.example/art/a.jpg"));

        // The wiring, scoped (sweep convention). SafeRemoteImage consults the memo only
        // for a primary with a distinct stand-in…
        var appRoot = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        var safeImage = await File.ReadAllTextAsync(Path.Combine(appRoot, "SafeRemoteImage.cs"));
        True(safeImage.Contains(
            "var skipPrimary = hasStandIn && ArtMisses.ShouldSkip(", StringComparison.Ordinal));
        // …records a miss only INSIDE the fallback-success window (after the download,
        // past the null/stale return)…
        var fallbackDownload = safeImage.IndexOf(
            "bytes = await App.Images.DownloadAsync(fallback, cancellation.Token);",
            StringComparison.Ordinal);
        True(fallbackDownload >= 0);
        var nullGuard = safeImage.IndexOf(
            "if (bytes is null || !ReferenceEquals(_loadCancellation, cancellation)) return;",
            fallbackDownload, StringComparison.Ordinal);
        True(nullGuard >= 0);
        var record = safeImage.IndexOf(
            "ArtMisses.RecordMiss(", fallbackDownload, StringComparison.Ordinal);
        True(record >= 0 && nullGuard < record && record - fallbackDownload < 700);
        // …and greyscales the stand-in at decode time, before the memo store, so a
        // tab-switch re-present is identical.
        var muteAtDecode = safeImage.IndexOf(
            "return muteStandIn ? CreateMutedSource(tile) : tile;", StringComparison.Ordinal);
        var memoStore = safeImage.IndexOf(
            "Memo.Set(DecodedImageMemo.Key(loadedUrl, tilePixels), image);", StringComparison.Ordinal);
        True(muteAtDecode >= 0 && memoStore >= 0 && muteAtDecode < memoStore);
        // The row template opts in beside its FallbackUrl binding.
        var rowXaml = await File.ReadAllTextAsync(Path.Combine(appRoot, "App.xaml"));
        var fallbackBinding = rowXaml.IndexOf(
            @"FallbackUrl=""{Binding DisplayIconFallback}""", StringComparison.Ordinal);
        True(fallbackBinding >= 0);
        var muteOptIn = rowXaml.IndexOf(
            @"MuteFallback=""True""", fallbackBinding, StringComparison.Ordinal);
        True(muteOptIn >= 0 && muteOptIn - fallbackBinding < 200);
    }

    private static async Task CheckHiddenRevealWiringAsync()
    {
        var root = FindRepositoryRoot();
        var main = await File.ReadAllTextAsync(Path.Combine(
            root, "src", "AchievementTracker.App", "ViewModels", "MainViewModel.cs"));
        // Only schema-blank hidden Steam rows get the resolver; the session map refills
        // rows across the live repaint; the fetch is lazy and shared per game.
        True(main.Contains("def.Hidden && def.Description.Length == 0", StringComparison.Ordinal));
        True(main.Contains("HiddenDetailsResolver = needsHiddenDetails", StringComparison.Ordinal));
        True(main.Contains("_hiddenDetailsByApp.TryGetValue(snapshot.AppId", StringComparison.Ordinal));
        True(main.Contains("GetHiddenAchievementDetailsAsync(", StringComparison.Ordinal));

        // The Core feed reader pins the exact community URL shape and the fail-soft parse.
        var core = await File.ReadAllTextAsync(Path.Combine(
            root, "src", "AchievementTracker.Core", "Steam", "CommunityHiddenDetails.cs"));
        True(core.Contains("achievements/?xml=1", StringComparison.Ordinal));
        True(core.Contains("steamcommunity.com/profiles/", StringComparison.Ordinal));

        // The masking rule stands: search receives displayed text only (0.33.5).
        True(main.Contains("AchievementSearchText, item.DisplayNameText, item.DescriptionText",
            StringComparison.Ordinal));
    }

    private static async Task CheckSteamLiveSnapshotPreservesUnlockAsync()
    {
        await WithCacheAsync(async cache =>
        {
            const string account = "76561198000000001";
            const uint appId = 42;
            var def = new AchievementDef("one", "One", "", false, "", "");
            var unlockedAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            cache.UpsertOwnedGames(account, [new OwnedGame(appId, "Game", 0, null)]);
            cache.SaveSnapshot(account, new GameAchievementSnapshot(
                appId, [def],
                new Dictionary<string, PlayerAchievement> { ["one"] = new("one", true, unlockedAt) },
                new Dictionary<string, double> { ["one"] = 10 }, DateTimeOffset.UtcNow));

            var handler = new SteamFixtureHandler(playerUnlocked: false);
            var provider = new SteamAchievementProvider(
                new SteamWebApiClient(new HttpClient(handler), "key"), cache, account);
            var result = await provider.GetGameAchievementsAsync(appId);

            Equal(DataProvenance.Live, result.Provenance);
            True(result.Value.PlayerState["one"].Unlocked);
            Equal(unlockedAt.ToUnixTimeSeconds(),
                result.Value.PlayerState["one"].UnlockTime!.Value.ToUnixTimeSeconds());
        });
    }

    private static Task CheckSteamProvisionalUnlockPersistenceAsync()
    {
        WithCache(cache =>
        {
            const string account = "76561198000000001";
            const uint appId = 42;
            var unlockedAt = DateTimeOffset.UtcNow.AddSeconds(-5);
            var defs = new[]
            {
                new AchievementDef("one", "One", "", false, "", ""),
                new AchievementDef("two", "Two", "", false, "", ""),
            };
            var staleState = new Dictionary<string, PlayerAchievement>(StringComparer.OrdinalIgnoreCase)
            {
                ["one"] = new("one", false, null, 4, 10),
                ["two"] = new("two", false, null),
            };
            cache.UpsertOwnedGames(account, [new OwnedGame(appId, "Game", 0, null)]);
            cache.SaveSnapshot(account, new GameAchievementSnapshot(
                appId, defs, staleState, new Dictionary<string, double>(), DateTimeOffset.UtcNow));

            var provisional = new SteamProvisionalUnlocks();
            True(cache.RecordLocalSteamUnlock(account, appId, "one", unlockedAt));
            provisional.Mark(appId, "one", unlockedAt);

            // Repeated local triggers and the later API confirmation must not
            // claim another notification-history row.
            True(!cache.RecordLocalSteamUnlock(account, appId, "one", unlockedAt));
            True(!cache.RecordUnlock(account, appId, "one", unlockedAt));

            var cached = cache.TryLoadSnapshot(account, appId)!;
            True(cached.PlayerState["one"].Unlocked);
            Equal(2, cache.GetGameSyncInfo(account)[appId].Total);
            Equal(1, cache.GetGameSyncInfo(account)[appId].Unlocked);

            // A full stale API snapshot cannot undo the local durable state.
            cache.SaveSnapshot(account, new GameAchievementSnapshot(
                appId, defs, staleState, new Dictionary<string, double>(), DateTimeOffset.UtcNow));
            True(cache.TryLoadSnapshot(account, appId)!.PlayerState["one"].Unlocked);

            // Even an already-materialized stale foreground result is overlaid
            // until a raw API response actually confirms the unlock.
            var overlaid = provisional.Overlay(appId, "one", staleState["one"]);
            True(overlaid.IsProvisional);
            True(overlaid.State!.Unlocked);
            Equal(4d, overlaid.State.ProgressCurrent);
            provisional.Confirm(appId, staleState.Values);
            True(provisional.IsPending(appId, "one"));
            provisional.Confirm(appId, [new PlayerAchievement("one", true, unlockedAt)]);
            True(!provisional.IsPending(appId, "one"));
        });
        return Task.CompletedTask;
    }

    private static async Task CheckSteamSyncPublishesStateAsync()
    {
        await WithCacheAsync(async cache =>
        {
            const string account = "76561198000000001";
            const uint appId = 42;
            var def = new AchievementDef("one", "One", "", false, "", "");
            cache.UpsertOwnedGames(account, [new OwnedGame(appId, "Game", 0, null)]);
            cache.SaveSnapshot(account, new GameAchievementSnapshot(
                appId, [def],
                new Dictionary<string, PlayerAchievement> { ["one"] = new("one", false, null) },
                new Dictionary<string, double>(), DateTimeOffset.UtcNow));

            var handler = new SteamFixtureHandler(playerUnlocked: true);
            var provisional = new SteamProvisionalUnlocks();
            provisional.Mark(appId, "one", DateTimeOffset.UtcNow);
            await using var sync = new LibrarySyncService(
                new SteamWebApiClient(new HttpClient(handler), "key"), cache, account,
                new LibrarySyncOptions(TimeSpan.Zero, TimeSpan.Zero, 3), provisional);
            var refreshed = new TaskCompletionSource<IReadOnlyList<PlayerAchievement>>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            sync.StateRefreshed += (id, state) =>
            {
                if (id == appId) refreshed.TrySetResult(state);
            };
            sync.Start([appId]);

            var state = await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await WaitUntilAsync(() => !sync.IsRunning);
            True(state.Single().Unlocked);
            True(cache.TryLoadSnapshot(account, appId)!.PlayerState["one"].Unlocked);
            True(!provisional.IsPending(appId, "one"));
            Equal(1, handler.PlayerRequestCount);
        });
    }

    // CR-15 (audit 2026-07 finding #2): the background walk's empty-response arm called
    // UpdateGameCounts(…, 0, 0), whose complete branch ASSIGNS ach_total = 0 over a known total and
    // stamps ach_checked_last_played = last_played — sealing the game against
    // LibrarySyncPlanner.ShouldSync until it is played again. A real game therefore read as
    // "No achievements" from one empty-but-successful response.
    //
    // Both directions are asserted deliberately, and the assertions are COMPOSED (cache write +
    // planner verdict together) because the audit's central lesson is that nine of ten defects
    // survived precisely by being checked one unit at a time.
    private static async Task CheckSteamSyncEmptyResponseKeepsKnownTotalAsync()
    {
        await WithCacheAsync(async cache =>
        {
            const string account = "76561198000000001";
            const uint knownGame = 42;   // has achievements already stored
            const uint emptyGame = 43;   // never had any
            const long playedEarly = 1_700_000_000;
            const long playedLater = 1_700_009_999;

            cache.UpsertOwnedGames(account, [
                new OwnedGame(knownGame, "Known Game", 0, null, playedEarly),
                new OwnedGame(emptyGame, "Empty Game", 0, null, playedLater)]);

            // The known game was checked once and really does have two achievements...
            cache.UpdateGameCounts(account, knownGame, 1, 2);
            // ...and has since been played again, so the walk legitimately re-checks it.
            cache.UpsertOwnedGames(account, [new OwnedGame(knownGame, "Known Game", 0, null, playedLater)]);

            // Steam answers both with a body carrying no achievements at all, and the schema
            // agrees for the empty game (0.52.54: a seal with no stored evidence now needs the
            // schema to corroborate "no achievements" — SchemaEmpty models the ~109 such titles).
            var handler = new SteamFixtureHandler(playerUnlocked: false)
            { PlayerStatsMissing = true, SchemaEmpty = true };
            await using var sync = new LibrarySyncService(
                new SteamWebApiClient(new HttpClient(handler), "key"), cache, account,
                new LibrarySyncOptions(TimeSpan.Zero, TimeSpan.Zero, 3));
            sync.Start([knownGame, emptyGame]);
            await WaitUntilAsync(() => !sync.IsRunning);

            var info = cache.GetGameSyncInfo(account);
            var now = DateTimeOffset.UtcNow;

            // The known total survives, and the game is NOT sealed away from the walk.
            Equal(2, info[knownGame].Total);
            True(LibrarySyncPlanner.ShouldSync(info[knownGame], now));

            // A game with nothing stored to contradict the answer is still recorded as having no
            // achievements and still stops being re-checked — the behaviour that stops the walk
            // re-asking about ~109 achievement-less titles every pass.
            Equal(0, info[emptyGame].Total);
            True(!LibrarySyncPlanner.ShouldSync(info[emptyGame], now));

            // The corroboration is paid ONLY on the seal path: once for the empty game, never
            // for the known game, whose stored total already contradicts the empty answer.
            Equal(1, handler.SchemaRequestCount);
        });
    }

    // 0.48.29 (self-review of 0.48.19, 29 July 2026): the guard above was INERT in its main case.
    // It probed only ach_total — but the routine trigger (a title whose per-user stats Steam has
    // not materialised) produces a SaveSnapshot with N definitions and an EMPTY player state, and
    // WritePlayerState's `if (total > 0)` gate then skips WriteGameCounts, so ach_total stays NULL.
    // The probe read 0 and sealed the row as "No achievements" anyway, with N cached definition
    // rows — evidence the game plainly has achievements — invisible to it.
    //
    // This check is deliberately COMPOSED: the real SaveSnapshot (defs, empty state) followed by
    // the real walk arm, in sequence. A unit check on RecordEmptyPlayerStateCheck alone, seeded
    // via UpdateGameCounts, is exactly what missed the defect — the seeding wrote the ach_total
    // the trigger condition guarantees is never written.
    private static async Task CheckSteamSyncCachedDefsBlockEmptySealAsync()
    {
        await WithCacheAsync(async cache =>
        {
            const string account = "76561198000000001";
            const uint appId = 42;

            cache.UpsertOwnedGames(account, [new OwnedGame(appId, "Game", 0, null)]);

            // The game was opened once: Steam's schema shipped two definitions, but the per-user
            // stats were not materialised, so the player state is empty. The provider computes
            // IsComplete = (Defs.Count == PlayerState.Count) = false and still saves, because
            // Defs.Count > 0. WriteGameCounts is skipped — ach_total stays NULL.
            cache.SaveSnapshot(account, new GameAchievementSnapshot(
                appId,
                [new AchievementDef("one", "One", "", false, "", ""),
                 new AchievementDef("two", "Two", "", false, "", "")],
                new Dictionary<string, PlayerAchievement>(),
                new Dictionary<string, double>(), DateTimeOffset.UtcNow, IsComplete: false));

            // The background walk then gets the same empty answer from Steam.
            var handler = new SteamFixtureHandler(playerUnlocked: false) { PlayerStatsMissing = true };
            await using var sync = new LibrarySyncService(
                new SteamWebApiClient(new HttpClient(handler), "key"), cache, account,
                new LibrarySyncOptions(TimeSpan.Zero, TimeSpan.Zero, 3));
            sync.Start([appId]);
            await WaitUntilAsync(() => !sync.IsRunning);

            var info = cache.GetGameSyncInfo(account);
            var now = DateTimeOffset.UtcNow;

            // The cached definitions contradict the empty answer: the row must NOT be sealed as
            // "No achievements" (the seal assigns ach_total = 0; the fix leaves it unknown)...
            True(info[appId].Total is null);
            // ...the stored evidence also short-circuits 0.52.54's schema corroboration — the
            // veto already knows the answer, so the extra call must not be paid...
            Equal(0, handler.SchemaRequestCount);
            // ...only the attempt is stamped, so the answer is retried on a schedule rather than
            // every launch...
            True(!LibrarySyncPlanner.ShouldSync(info[appId], now));
            // ...and the walk DOES come back to ask again. Under the seal it never would have:
            // ach_checked_last_played = last_played keeps ShouldSync false until the game is
            // played again, which for an unplayed title is forever.
            True(LibrarySyncPlanner.ShouldSync(info[appId], now + LibrarySyncPlanner.UnknownRetry));
        });
    }

    // 0.53.11 — a selected game row carries the app's accent, not Windows' blue (owner request,
    // 15 August 2026). The tint is DERIVED by ThemeManager so a custom accent follows it, rather
    // than being a fixed colour that would strand anyone who retheme the app.
    private static Task CheckSelectedGameRowUsesTheAccentAsync()
    {
        var app = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.App", "App.xaml"));
        var main = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.App", "MainWindow.xaml"));
        var theme = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.App", "ThemeManager.cs"));

        // All three game lists use it, or one platform keeps the system blue.
        Equal(4, CountOf(main, "ItemContainerStyle=\"{StaticResource GameListItem}\""));

        // Selection paints the accent, and DynamicResource so a retheme reaches it.
        True(app.Contains("Value=\"{DynamicResource AccentSelection}\"", StringComparison.Ordinal));
        True(app.Contains("Value=\"{DynamicResource Accent}\"", StringComparison.Ordinal));

        // The tint is re-derived whenever the accent changes; a literal-only brush would leave a
        // custom accent showing the default orange selection.
        True(theme.Contains("SetBrush(\"AccentSelection\"", StringComparison.Ordinal));
        True(theme.Contains("Alpha(accent, SelectionAlpha)", StringComparison.Ordinal));

        // Transparency lives in the BRUSH, never as Opacity on the row: Opacity on an ancestor
        // fades the text inside it, which is the trap the unlock glow hit on 13 August 2026.
        var style = app[app.IndexOf("<Style x:Key=\"GameListItem\"", StringComparison.Ordinal)..];
        style = style[..style.IndexOf("</Style>", StringComparison.Ordinal)];
        Equal(0, CountOf(style, "Opacity"));

        // Hovering must ANSWER. Owner-reported: the row gave no visible response because hover
        // painted BgItem, which is a few shades off the panel behind it. BgControl is the app's
        // raised surface and is the one that actually reads, so the trigger is pinned to it
        // rather than merely to "some hover trigger exists".
        True(style.Contains("Property=\"IsMouseOver\" Value=\"True\"", StringComparison.Ordinal));
        var hover = style[style.IndexOf("IsMouseOver", StringComparison.Ordinal)..];
        hover = hover[..hover.IndexOf("</Trigger>", StringComparison.Ordinal)];
        True(hover.Contains("{DynamicResource BgControl}", StringComparison.Ordinal));
        True(!hover.Contains("{DynamicResource BgItem}", StringComparison.Ordinal));

        // And the pointer says "clickable" before any colour does.
        True(style.Contains("Property=\"Cursor\" Value=\"Hand\"", StringComparison.Ordinal));

        return Task.CompletedTask;
    }

    // 0.53.11 — the Health page groups each platform's rows together (owner request,
    // 15 August 2026: "keep each platform together, rather than spread out"). Credentials moved
    // directly under Service status, and the two Xbox credentials became adjacent.
    //
    // Pinned because ORDER is the entire request and nothing else checked it: the existing
    // Health check only asserts that a "Service status" header EXISTS, so every section could be
    // shuffled back tomorrow and the suite would stay green.
    private static Task CheckHealthKeepsEachPlatformTogetherAsync()
    {
        var settings = new AppSettings
        {
            SteamId64 = "76561198000000001",
            ApiKeyProtected = "x",
            XboxXuid = "xuid-1",
            XboxApiKeyProtected = "x",
            XboxLiveRefreshTokenProtected = "x",
            PsnAccountId = "psn-1",
            PsnNpssoProtected = "x",
        };

        return WithCacheAsync(cache =>
        {
            var lines = HealthReport.Build(settings, cache, rtaLine: null, steamProblemGames: 0,
                health: new ServiceHealthTracker());
            var labels = lines.Select(l => l.Label).ToList();

            // Credentials sits directly after the Service status block, which ends on the last
            // of its three service rows.
            var lastService = labels.IndexOf("PlayStation Network");
            var credentials = labels.IndexOf("Credentials");
            True(lastService >= 0 && credentials == lastService + 1);

            // ...and inside it, a platform's rows are adjacent: Steam, then BOTH Xbox
            // credentials together, then PlayStation.
            Equal("Steam API key", labels[credentials + 1]);
            Equal("OpenXBL key", labels[credentials + 2]);
            Equal("Xbox Live sign-in", labels[credentials + 3]);
            Equal("PlayStation token", labels[credentials + 4]);

            // The old layout put the PlayStation token BETWEEN the two Xbox rows, which is the
            // spread-out shape this replaced.
            True(labels.IndexOf("OpenXBL key") + 1 == labels.IndexOf("Xbox Live sign-in"));

            return Task.CompletedTask;
        });
    }

    // 0.53.9 — the "add another platform" screen offered PlayStation TWICE after Steam and Xbox
    // were connected, and clicking the phantom one crashed the app.
    //
    // One root cause behind both. The buttons were filled with ElementAtOrDefault, and
    // WelcomeChoice is a VALUE type, so "or default" is WelcomeChoice.Skipped rather than null.
    // The second button therefore stayed visible; the label switch's catch-all arm named anything
    // unrecognised "PlayStation", which hid the mistake; and clicking it ran Begin(Skipped),
    // whose step list is empty, so RenderStep indexed [0] and threw
    // ArgumentOutOfRangeException straight into the fatal handler.
    //
    // Pinned as data rather than pixels: the button count follows from this list, so getting the
    // list right is what stops the screen lying.
    private static Task CheckWelcomeOffersEachRemainingPlatformOnceAsync()
    {
        // Four platforms since 0.55.15: RPCS3 is offered too, last, and counts as set up once a
        // folder is chosen.
        var none = new AppSettings();
        Equal(4, App.Views.WelcomeWindow.RemainingPlatforms(none).Count);
        Equal(App.Views.WelcomeChoice.Rpcs3, App.Views.WelcomeWindow.RemainingPlatforms(none)[3]);

        var steam = new AppSettings { SteamId64 = "76561198000000001", ApiKeyProtected = "x" };
        var afterSteam = App.Views.WelcomeWindow.RemainingPlatforms(steam);
        Equal(3, afterSteam.Count);
        True(!afterSteam.Contains(App.Views.WelcomeChoice.Steam));

        // The reported case, as it was: Steam, Xbox (and now RPCS3) done, so exactly ONE offer remains.
        var steamAndXbox = new AppSettings
        {
            SteamId64 = "76561198000000001",
            ApiKeyProtected = "x",
            XboxXuid = "2500000000000000",
            XboxApiKeyProtected = "x",
            Rpcs3Folder = @"F:\rpcs3",
        };
        var afterBoth = App.Views.WelcomeWindow.RemainingPlatforms(steamAndXbox);
        Equal(1, afterBoth.Count);
        Equal(App.Views.WelcomeChoice.PlayStation, afterBoth[0]);

        // All four connected offers nothing, and never Skipped.
        var all = new AppSettings
        {
            SteamId64 = "76561198000000001",
            ApiKeyProtected = "x",
            XboxXuid = "2500000000000000",
            XboxApiKeyProtected = "x",
            PsnAccountId = "1234567890",
            PsnNpssoProtected = "x",
            Rpcs3Folder = @"F:\rpcs3",
        };
        Equal(0, App.Views.WelcomeWindow.RemainingPlatforms(all).Count);

        // UIX-08 / UIX-20 (0.55.124): while a credential check runs, no step action is taken (a
        // second Enter, Back, Skip) and the window will not close; pinned by source because the
        // window cannot be built headlessly.
        True(App.Views.WelcomeWindow.AcceptsAction(checking: false));
        True(!App.Views.WelcomeWindow.AcceptsAction(checking: true));
        var wizard = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App", "Views", "WelcomeWindow.xaml.cs"));
        var next = wizard.IndexOf("private async void NextButton_Click(object sender, RoutedEventArgs e)", StringComparison.Ordinal);
        bool GuardedNear(int at, int within)
        {
            var guard = at < 0 ? -1 : wizard.IndexOf("if (!AcceptsAction(_checking)) return;", at, StringComparison.Ordinal);
            return guard > at && guard - at < within;
        }
        True(GuardedNear(next, 200));
        foreach (var handler in new[] { "private void BackButton_Click(", "private void SkipButton_Click(" })
            True(GuardedNear(wizard.IndexOf(handler, StringComparison.Ordinal), 120));
        True(wizard.Contains("if (_checking) e.Cancel = true;", StringComparison.Ordinal));
        var check = wizard.IndexOf("SetChecking(true);", StringComparison.Ordinal);
        True(check >= 0 && wizard.IndexOf("SetChecking(false);", check, StringComparison.Ordinal) > check);

        // Skipped is never offerable, which is the value that crashed it.
        foreach (var settings in new[] { none, steam, steamAndXbox, all })
            True(!App.Views.WelcomeWindow.RemainingPlatforms(settings)
                .Contains(App.Views.WelcomeChoice.Skipped));

        // ⚠ AND THE HALF THAT ACTUALLY BROKE. A first version of this check pinned only the list
        // above, which was correct BEFORE and AFTER the fix, so restoring the defect left it
        // green. The fault was in reading that list into two buttons, so that is what has to be
        // pinned: with one platform left the second button must be NULL, not a defaulted enum.
        var (firstOfOne, secondOfOne, thirdOfOne) = App.Views.WelcomeWindow.AddButtonChoices(afterBoth);
        Equal(App.Views.WelcomeChoice.PlayStation, firstOfOne);
        True(secondOfOne is null);
        True(thirdOfOne is null);

        var (firstOfNone, secondOfNone, thirdOfNone) = App.Views.WelcomeWindow.AddButtonChoices([]);
        True(firstOfNone is null);
        True(secondOfNone is null);
        True(thirdOfNone is null);

        // Three remain after Steam (0.55.15): all three buttons, all different, RPCS3 last.
        var (firstOfThree, secondOfThree, thirdOfThree) = App.Views.WelcomeWindow.AddButtonChoices(afterSteam);
        Equal(App.Views.WelcomeChoice.Xbox, firstOfThree);
        Equal(App.Views.WelcomeChoice.PlayStation, secondOfThree);
        Equal(App.Views.WelcomeChoice.Rpcs3, thirdOfThree);
        // Two remain: the THIRD slot is null, not a defaulted enum, which is the same trap one slot along.
        var (_, secondOfTwo, thirdOfTwo) = App.Views.WelcomeWindow.AddButtonChoices(
            [App.Views.WelcomeChoice.Xbox, App.Views.WelcomeChoice.Rpcs3]);
        Equal(App.Views.WelcomeChoice.Rpcs3, secondOfTwo);
        True(thirdOfTwo is null);

        // Connecting RPCS3 is a folder check, and a refusal saves NOTHING.
        var dir = Path.Combine(Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        try
        {
            var install = Path.Combine(dir, "rpcs3");
            Directory.CreateDirectory(install);
            var saves = 0;
            var target = new AppSettings();
            void Save(AppSettings _) => saves++;
            True(!App.PlatformSetup.ConnectRpcs3(target, "  ", Save).Connected);
            True(!App.PlatformSetup.ConnectRpcs3(target, Path.Combine(dir, "missing"), Save).Connected);
            var wrong = App.PlatformSetup.ConnectRpcs3(target, install, Save);
            True(!wrong.Connected);
            Equal("rpcs3.exe is not in that folder.", wrong.Headline);
            Equal(0, saves);
            True(target.Rpcs3Folder is null && target.HasNoPlatformConnected);
            File.WriteAllBytes(Path.Combine(install, "rpcs3.exe"), []);
            // A pasted path arrives quoted from Explorer's "Copy as path"; a fresh install has no trophies yet and is still accepted.
            var accepted = App.PlatformSetup.ConnectRpcs3(target, $"\"{install}\" ", Save);
            True(accepted.Connected);
            True(accepted.Headline.StartsWith("Found RPCS3, but profile 00000001 has no trophies yet.", StringComparison.Ordinal));
            Equal(1, saves);
            Equal(install, target.Rpcs3Folder);
            True(!target.HasNoPlatformConnected);
            True(!App.Views.WelcomeWindow.RemainingPlatforms(target).Contains(App.Views.WelcomeChoice.Rpcs3));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }

        // The wiring: four across (his pick A), a Browse… button only on a folder step, three
        // add-another buttons sharing one row, and the wizard's connect reaching the folder check.
        var viewsRoot = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App", "Views");
        var welcomeXaml = File.ReadAllText(Path.Combine(viewsRoot, "WelcomeWindow.xaml"));
        True(welcomeXaml.Contains("<UniformGrid Columns=\"4\"", StringComparison.Ordinal));
        True(welcomeXaml.IndexOf("x:Name=\"Rpcs3Button\"", StringComparison.Ordinal) > welcomeXaml.IndexOf("x:Name=\"PsnButton\"", StringComparison.Ordinal));
        True(welcomeXaml.Contains("Text=\"a folder on this PC\"", StringComparison.Ordinal));
        True(welcomeXaml.Contains("x:Name=\"BrowseButton\"", StringComparison.Ordinal));
        True(welcomeXaml.Contains("<UniformGrid x:Name=\"AddAnotherGrid\" Rows=\"1\"", StringComparison.Ordinal));
        True(welcomeXaml.Contains("x:Name=\"AddThirdButton\"", StringComparison.Ordinal));
        var welcomeCode = File.ReadAllText(Path.Combine(viewsRoot, "WelcomeWindow.xaml.cs"));
        True(welcomeCode.Contains("BrowseButton.Visibility = step.PicksFolder ? Visibility.Visible : Visibility.Collapsed;", StringComparison.Ordinal));
        True(welcomeCode.Contains("ConfigureAddButton(AddThirdButton, third);", StringComparison.Ordinal));
        True(welcomeCode.Contains("Rpcs3Button.Visibility = _settings.IsRpcs3Configured ? Visibility.Collapsed : Visibility.Visible;", StringComparison.Ordinal));
        var mainVmSource = File.ReadAllText(Path.Combine(viewsRoot, "..", "ViewModels", "MainViewModel.cs"));
        True(mainVmSource.Contains("Task.FromResult(PlatformSetup.ConnectRpcs3(_settings, secondInput)),", StringComparison.Ordinal));

        return Task.CompletedTask;
    }

    // 0.53.8 — the first-run wizard, and the defect the owner found smoking 0.53.7: the welcome
    // rendered with a LIGHT title bar against the dark app. WPF themes the content from dynamic
    // resources, but the window chrome belongs to Windows, and only the DWM call in
    // NativeTitleBar follows the app's theme. Every other window already called it; this one was
    // missed, and nothing but an eye on the screen would have caught it.
    //
    // The step content is pinned too. Each platform's steps are the only place the app tells a
    // newcomer where to go, so losing a link silently returns setup to "work it out yourself".
    private static Task CheckWelcomeWizardStepsAndTitleBarAsync()
    {
        var welcome = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.App", "Views", "WelcomeWindow.xaml.cs"));

        // Themed like every other window.
        True(welcome.Contains("NativeTitleBar.ApplyWhenReady(this)", StringComparison.Ordinal));

        // UIX-15 (0.55.128): the caption's dark mode follows the palette, so a light theme gets
        // dark caption glyphs (the brightness rule decides, like every derived brush).
        static System.Windows.Media.Color C(string h) => (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(h);
        Equal(1, App.NativeTitleBar.DarkModeFlag(C(ThemeManager.DefaultBackground)));
        Equal(0, App.NativeTitleBar.DarkModeFlag(C("#F3F3F5")));
        Equal(0, App.NativeTitleBar.DarkModeFlag(C("#FFFFFF")));
        var titleBar = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App", "NativeTitleBar.cs"));
        True(titleBar.Contains("var enabled = DarkModeFlag(ResourceColor(\"BgDark\"", StringComparison.Ordinal));
        True(!titleBar.Contains("var enabled = 1;", StringComparison.Ordinal));

        // Every page a newcomer is sent to, and the owner's decision that Steam's privacy step
        // exists at all: it is the silent failure that makes an empty library look like a bug.
        foreach (var url in new[]
                 {
                     "https://steamcommunity.com/dev/apikey",
                     "https://xbl.io",
                     "https://www.playstation.com",
                     "https://ca.account.sony.com/api/v1/ssocookie",
                 })
        {
            True(welcome.Contains(url, StringComparison.Ordinal));
        }
        True(welcome.Contains("PlatformSetup.SteamPrivacyUrl", StringComparison.Ordinal));

        // The Xbox real-time sign-in is offered on the Xbox path only, and stays optional.
        True(welcome.Contains("OffersXboxRealtime: true", StringComparison.Ordinal));

        // Validation happens on exactly one step per platform (four since 0.55.15, RPCS3's being
        // its folder check): any more would mean a platform asking twice, any fewer that one
        // never checks what it was given at all.
        Equal(4, CountOf(welcome, "Validates: true"));

        return Task.CompletedTask;
    }

    // 0.53.7 — first-run onboarding, stage 1. The welcome appears on a fresh install and never
    // nags: the owner chose on 15 August 2026 that "Skip for now" is REMEMBERED, because showing
    // it every launch until something connects would badger anyone who just wants to look around
    // an empty app.
    //
    // Driven through every combination, because the whole feature is one boolean rule and each
    // arm is a different way of getting it wrong: showing it to someone already set up, nagging
    // someone who skipped, or never showing it at all.
    private static Task CheckWelcomeAppearsOnlyOnAFreshInstallAsync()
    {
        // A genuinely fresh install: nothing connected, nothing skipped.
        var fresh = new AppSettings();
        True(fresh.HasNoPlatformConnected);
        True(MainViewModel.ShouldShowWelcome(fresh));

        // Skipped once, so never offered automatically again.
        var skipped = new AppSettings { OnboardingSkipped = true };
        True(!MainViewModel.ShouldShowWelcome(skipped));

        // Any ONE platform connected is enough to retire it. Checked per platform, because
        // HasNoPlatformConnected reads three separate flags and dropping any one of them from
        // the expression would still pass a Steam-only test.
        var steam = new AppSettings { SteamId64 = "76561198000000001", ApiKeyProtected = "x" };
        True(!steam.HasNoPlatformConnected);
        True(!MainViewModel.ShouldShowWelcome(steam));

        var xbox = new AppSettings { XboxXuid = "2500000000000000", XboxApiKeyProtected = "x" };
        True(!xbox.HasNoPlatformConnected);
        True(!MainViewModel.ShouldShowWelcome(xbox));

        var psn = new AppSettings { PsnAccountId = "1234567890", PsnNpssoProtected = "x" };
        True(!psn.HasNoPlatformConnected);
        True(!MainViewModel.ShouldShowWelcome(psn));

        return Task.CompletedTask;
    }

    // 0.53.6 — the bug-report dialog points at GitHub issues (owner instruction, 15 August
    // 2026). It used to say "Please send this file to TheFeeN_", which was right while he was
    // the only recipient and wrong the moment anyone else could file one.
    //
    // The search-first sentence is the load-bearing part, not decoration: the same failure
    // produces the same six-character fault code on everyone's machine, so a user who searches
    // before filing turns a duplicate report into a "me too" on the existing issue. Losing that
    // line loses the entire benefit of having fault codes, and nothing else would notice.
    private static Task CheckBugReportDialogPointsAtIssuesAsync()
    {
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.App", "Views", "SettingsPanel.xaml.cs"));

        // The URL lives in one named constant, and the dialog uses THAT rather than its own
        // copy: two hardcoded strings could drift apart and still both look right.
        True(source.Contains(
            "public const string BugReportIssuesUrl =\n        \"https://github.com/TheFeeN/AchievementTracker/issues\";",
            StringComparison.Ordinal)
            || source.Contains(
            "public const string BugReportIssuesUrl =\r\n        \"https://github.com/TheFeeN/AchievementTracker/issues\";",
            StringComparison.Ordinal));
        True(source.Contains("\"Please report this at \" + BugReportIssuesUrl", StringComparison.Ordinal));

        // The old personal instruction must be gone, not merely supplemented.
        Equal(0, CountOf(source, "Please send this file to TheFeeN_"));

        // And the fault-code search prompt must survive.
        True(source.Contains("Search the issues for your fault code first", StringComparison.Ordinal));

        return Task.CompletedTask;
    }

    // 0.53.5 — Xbox per-title isolation. Until this, XboxWatcher.RefreshTitleAsync ran BARE
    // inside the active-titles loop with no try/catch of its own, so one title's failure escaped
    // to the loop's handler and ended the entire poll cycle: every other running game stopped
    // being watched over a fault that had nothing to do with it. Fourth instance of the class
    // that also produced CR-14 (0.48.18), register item 3 (0.52.54) and bug SDHJ9Z (0.53.3).
    //
    // Driven both ways, because the distinction IS the fix: a per-title fault must be isolated
    // and counted, while a SERVICE-wide one (rate limit, outage, auth) must still reach the
    // loop's own handler — blaming individual games for the service being busy would put every
    // active title in the failing set and tell the user their games are broken.
    private static async Task CheckXboxTitleFailureIsIsolatedAsync()
    {
        await WithCacheAsync(async cache =>
        {
            cache.UpsertXboxGames("account", [
                new XboxGame("good", "Fine game", null, null, 1, 2, 10, 20),
                new XboxGame("bad", "Broken game", null, null, 1, 2, 10, 20)]);

            var source = new FakeXboxSource
            {
                CurrentSnapshot = new XboxSnapshot(
                    "good", [], new Dictionary<string, XboxAchievementState>(), DateTimeOffset.UtcNow),
                CurrentPresence = new XboxPresence(true,
                [
                    new XboxActiveTitle("good", "Fine game", "Scarlett"),
                    new XboxActiveTitle("bad", "Broken game", "Scarlett"),
                ]),
            };
            // A fault about THIS TITLE's data, not about the service.
            source.AchievementFailureByTitle["bad"] =
                new XboxApiException("That title's achievement list could not be read.");

            var options = new XboxWatcherOptions(
                TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(10),
                TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(10), TimeSpan.FromSeconds(1));
            await using var watcher = new XboxWatcher(source, cache, "account", () => 0, options);
            watcher.Start();

            // The healthy title keeps being polled REPEATEDLY. Before the fix the broken one
            // ended the cycle, so this is the assertion that actually pins the isolation.
            await WaitUntilAsync(() =>
                source.AchievementTitles.Count(t => t == "good") >= 3);

            // ...and the broken one is counted, exactly once, ready for the tab's banner.
            await WaitUntilAsync(() => watcher.FailingTitleCount == 1);
            True(watcher.FailingTitleIds.Contains("bad"));

            // Recovery clears it: the set is a live "not syncing right now", not a tally.
            source.AchievementFailureByTitle.TryRemove("bad", out _);
            await WaitUntilAsync(() => watcher.FailingTitleCount == 0);
        });

        // The other half of the distinction: a SERVICE fault is not a title's fault. A rate
        // limit hits whichever title happens to ask next, so counting it would put every active
        // game in the failing set and tell the user their games are broken when the service is
        // merely busy. It must rethrow to the loop's own handler, which owns backoff.
        await WithCacheAsync(async cache =>
        {
            cache.UpsertXboxGames("account", [
                new XboxGame("good", "Fine game", null, null, 1, 2, 10, 20)]);

            var source = new FakeXboxSource
            {
                CurrentSnapshot = new XboxSnapshot(
                    "good", [], new Dictionary<string, XboxAchievementState>(), DateTimeOffset.UtcNow),
                CurrentPresence = new XboxPresence(true,
                [new XboxActiveTitle("good", "Fine game", "Scarlett")]),
            };
            source.AchievementFailureByTitle["good"] = new XboxApiException(
                "Too many requests.", retryAfter: TimeSpan.Zero,
                kind: ApiFailureKind.RateLimited);

            var options = new XboxWatcherOptions(
                TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(10),
                TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(20));
            await using var watcher = new XboxWatcher(source, cache, "account", () => 0, options);
            watcher.Start();

            // The loop keeps trying (its own backoff owns the pacing)...
            await WaitUntilAsync(() => source.AchievementCalls >= 2);
            // ...and the title is never blamed for it.
            Equal(0, watcher.FailingTitleCount);
        });
    }

    // The sync-problem banner (owner request, 15 August 2026, out of bug SDHJ9Z). His friend's
    // two refused games produced only a sentence in the bottom-left corner that read as an
    // account-wide privacy failure — "if it's just a single game that is being flagged whilst
    // other games are showing correctly, then this can cause confusion."
    //
    // Every assertion here is a decision he made, not a detail of my choosing:
    //   - it appears only when a pass FINISHES with failures, never per failure;
    //   - it names how many failed AND how many succeeded, so a per-game fault cannot read as
    //     an account fault;
    //   - it says the account/privacy settings are not the cause — honest by construction,
    //     because an account-wide fault hard-stops and raises Paused instead of Finished;
    //   - it PERSISTS until dismissed (he overruled an auto-collapse: "they may miss the error");
    //   - and a later CLEAN pass retires it, because the problem it named is gone.
    private static Task CheckSteamSyncProblemBannerAsync()
    {
        var vm = new MainViewModel();

        // A clean pass says nothing and shows no banner.
        vm.OnSyncFinished(505, 0, 505);
        True(!vm.IsSyncProblemVisible);
        True(vm.StatusMessage.Contains("complete", StringComparison.OrdinalIgnoreCase));

        // A pass that finishes with failures raises it, naming BOTH counts.
        vm.OnSyncFinished(503, 2, 505);
        True(vm.IsSyncProblemVisible);
        True(vm.SyncProblemHeadline.Contains("2 games", StringComparison.Ordinal));
        True(vm.SyncProblemHeadline.Contains("503", StringComparison.Ordinal));
        // The reassurance that stops a per-game fault reading as an account fault.
        True(vm.SyncProblemDetail.Contains("privacy", StringComparison.OrdinalIgnoreCase));
        // The status bar carries the resting truth once the banner is gone.
        Equal("Synced 503 of 505 games.", vm.StatusMessage);

        // It PERSISTS: only an explicit dismissal takes it down.
        vm.DismissSyncProblemCommand.Execute(null);
        True(!vm.IsSyncProblemVisible);

        // One failure reads as one game, not "1 games".
        vm.OnSyncFinished(504, 1, 505);
        True(vm.IsSyncProblemVisible);
        True(vm.SyncProblemHeadline.StartsWith("1 game couldn't", StringComparison.Ordinal));
        True(!vm.SyncProblemHeadline.Contains("1 games", StringComparison.Ordinal));

        // A later clean pass retires a banner left over from an earlier one — leaving it up
        // would be a lie the user has to dismiss by hand.
        vm.OnSyncFinished(505, 0, 505);
        True(!vm.IsSyncProblemVisible);

        return Task.CompletedTask;
    }

    // Bug SDHJ9Z — reported by a friend of the owner on his FIRST Steam sync, 15 August 2026.
    // He saw "Steam background sync stopped: Steam says this profile's game data is not public",
    // and his profile was fine: the same diagnostics show a live 505-game library walk and
    // 520-row achievement loads, one of them NINETEEN SECONDS before the refusal. Steam simply
    // answers 403 "not public" for individual apps on a public profile, and the walk read that
    // per-app answer as an account verdict — ending his entire first sync and telling him to fix
    // a privacy setting that was already correct.
    //
    // Driven BOTH ways, because the whole fix is a distinction: a privacy 403 is per-game only
    // when something else in the pass has already succeeded. With no corroborating success it
    // still looks like a genuinely private profile and must still stop, or a real private profile
    // would spend the entire library on refusals.
    private static async Task CheckSteamPrivacyFailureIsPerGameWhenCorroboratedAsync()
    {
        // ARM 1 — a refusal AFTER a success is about that app. The walk carries on.
        await WithCacheAsync(async cache =>
        {
            const string account = "76561198000000001";
            cache.UpsertOwnedGames(account, [
                new OwnedGame(1, "Reads fine", 0, null),
                new OwnedGame(2, "Steam refuses this one", 0, null),
                new OwnedGame(3, "Also reads fine", 0, null)]);

            var handler = new SteamFixtureHandler(playerUnlocked: false) { PrivacyFailsForAppId = 2 };
            string? paused = null;
            await using var sync = new LibrarySyncService(
                new SteamWebApiClient(new HttpClient(handler), "key"), cache, account,
                new LibrarySyncOptions(TimeSpan.Zero, TimeSpan.Zero, 3) { MaxResumeAttempts = 0 });
            sync.Paused += reason => paused = reason;
            var blocked = false;
            sync.PrivacyBlocked += () => blocked = true;
            sync.Start([1, 2, 3]);
            await WaitUntilAsync(() => !sync.IsRunning);

            // Every game was attempted: game 3 proves the refusal did not end the walk.
            Equal(3, handler.PlayerRequestCount);
            // And nothing told the user their profile was private.
            True(paused is null);
            // Including the 0.55.3 banner: a corroborated refusal must never raise it.
            True(!blocked);
        });

        // ARM 2 — a genuinely private profile (every app refused) still stops automatic sync.
        // STM-07 (code review 26 September 2026): it now takes PrivacyCorroborationLimit refusals
        // with no success, not one, so the walk stops on the third game of five.
        await WithCacheAsync(async cache =>
        {
            const string account = "76561198000000001";
            cache.UpsertOwnedGames(account, [
                new OwnedGame(1, "Refused", 0, null), new OwnedGame(2, "Refused", 0, null),
                new OwnedGame(3, "Refused", 0, null), new OwnedGame(4, "Never reached", 0, null),
                new OwnedGame(5, "Never reached", 0, null)]);

            var handler = new SteamFixtureHandler(playerUnlocked: false) { PrivacyFailsForAll = true };
            string? paused = null;
            await using var sync = new LibrarySyncService(
                new SteamWebApiClient(new HttpClient(handler), "key"), cache, account,
                new LibrarySyncOptions(TimeSpan.Zero, TimeSpan.Zero, 3) { MaxResumeAttempts = 0 });
            sync.Paused += reason => paused = reason;
            var blocked = false;
            sync.PrivacyBlocked += () => blocked = true;
            sync.Start([1, 2, 3, 4, 5]);
            await WaitUntilAsync(() => !sync.IsRunning);

            Equal(LibrarySyncService.PrivacyCorroborationLimit, handler.PlayerRequestCount);
            True(paused is not null && paused.Contains("not public", StringComparison.OrdinalIgnoreCase));
            // 0.55.3: and it says so through the event the persistent banner hangs on, because
            // the Paused line lives in a status bar the next message overwrites.
            True(blocked);
        });

        // ARM 3 — STM-07 itself: the refused app is FIRST in the batch on a public profile. The
        // walk used to stop right there with the banner; now the next game's success proves the
        // profile public, the walk carries on, and the refused app is queued like any per-game
        // failure (it comes back in the tally as failed, not as "checked").
        await WithCacheAsync(async cache =>
        {
            const string account = "76561198000000001";
            cache.UpsertOwnedGames(account, [
                new OwnedGame(2, "Steam refuses this one", 0, null),
                new OwnedGame(1, "Reads fine", 0, null),
                new OwnedGame(3, "Also reads fine", 0, null)]);

            var handler = new SteamFixtureHandler(playerUnlocked: false) { PrivacyFailsForAppId = 2 };
            string? paused = null;
            (int ok, int failed, int total)? finished = null;
            await using var sync = new LibrarySyncService(
                new SteamWebApiClient(new HttpClient(handler), "key"), cache, account,
                new LibrarySyncOptions(TimeSpan.Zero, TimeSpan.Zero, 3) { MaxResumeAttempts = 0 });
            sync.Paused += reason => paused = reason;
            sync.Finished += (ok, failed, total) => finished = (ok, failed, total);
            var blocked = false;
            sync.PrivacyBlocked += () => blocked = true;
            sync.Start([2, 1, 3]);
            await WaitUntilAsync(() => !sync.IsRunning);

            Equal(3, handler.PlayerRequestCount);
            True(!blocked);
            True(paused is null || !paused.Contains("not public", StringComparison.OrdinalIgnoreCase));
            True(finished is (2, 1, 3));
        });

        // ARM 4 — a one-game batch refused with nothing else to try is still a verdict: nothing
        // could corroborate it, which is exactly the old uncorroborated case.
        await WithCacheAsync(async cache =>
        {
            const string account = "76561198000000001";
            cache.UpsertOwnedGames(account, [new OwnedGame(2, "Steam refuses this one", 0, null)]);

            var handler = new SteamFixtureHandler(playerUnlocked: false) { PrivacyFailsForAppId = 2 };
            await using var sync = new LibrarySyncService(
                new SteamWebApiClient(new HttpClient(handler), "key"), cache, account,
                new LibrarySyncOptions(TimeSpan.Zero, TimeSpan.Zero, 3) { MaxResumeAttempts = 0 });
            var blocked = false;
            sync.PrivacyBlocked += () => blocked = true;
            sync.Start([2]);
            await WaitUntilAsync(() => !sync.IsRunning);

            Equal(1, handler.PlayerRequestCount);
            True(blocked);
        });
    }

    // Task 2 (owner request 28 August 2026, wording approved 18 September 2026). His friend saw
    // the actionable privacy message for about thirty minutes before the watcher's retry line
    // buried it under "nothing is cached for this game yet". Two halves: the provider keeps the
    // privacy wording when nothing is cached, and the view model's banner names BOTH ways out
    // (Public, or local mode), persists like the sync-failure banner, and is retired by a
    // clean pass.
    private static async Task CheckSteamPrivacyRefusalKeepsItsWordingAsync()
    {
        await WithCacheAsync(async cache =>
        {
            var handler = new SteamFixtureHandler(playerUnlocked: false) { PrivacyFailsForAppId = 2 };
            var provider = new SteamAchievementProvider(
                new SteamWebApiClient(new HttpClient(handler), "key"), cache, "76561198000000001");
            SteamApiException? thrown = null;
            try { await provider.GetGameAchievementsAsync(2); }
            catch (SteamApiException ex) { thrown = ex; }

            True(thrown is not null);
            Equal(ApiFailureKind.Privacy, thrown!.Kind);
            Equal(SteamAchievementProvider.PrivacyRefusalMessage, thrown.Message);
            True(thrown.Message.Contains("local mode", StringComparison.OrdinalIgnoreCase));
            True(!thrown.Message.Contains("nothing is cached", StringComparison.OrdinalIgnoreCase));
        });

        var vm = new MainViewModel();
        vm.OnSteamPrivacyBlocked();
        True(vm.IsSyncProblemVisible);
        True(vm.SyncProblemHeadline.Contains("game details aren't public", StringComparison.OrdinalIgnoreCase));
        True(vm.SyncProblemDetail.Contains("Public", StringComparison.Ordinal));
        True(vm.SyncProblemDetail.Contains("local mode", StringComparison.OrdinalIgnoreCase));

        // Same persistence rule as the sync-failure banner: only a dismissal or a clean pass.
        vm.DismissSyncProblemCommand.Execute(null);
        True(!vm.IsSyncProblemVisible);
        vm.OnSteamPrivacyBlocked();
        vm.OnSyncFinished(505, 0, 505);
        True(!vm.IsSyncProblemVisible);

        // The wizard says it up front, and both refusals point at the way in for a private profile.
        var welcome = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.App", "Views", "WelcomeWindow.xaml.cs"));
        True(welcome.Contains("the most accurate tracking and the best functionality", StringComparison.Ordinal));
        True(welcome.Contains("local-only mode", StringComparison.Ordinal));
    }

    // Lead 6 (audit 2026-07, verify phase; owner decision 12 August 2026 — record the schema's
    // total, no definitions): the seal's input conflates "this REQUEST has no stats" — a per-user
    // answer — with "this GAME has no achievements". Both prior guards (0.48.19's stored total,
    // 0.48.29's cached definitions) share one blind spot: a NEVER-OPENED title has neither,
    // because the walk fetches no schema, so nothing stored can ever contradict the seal and a
    // real game reads "No achievements" until it is next played — for an unplayed title, forever.
    // The walk now corroborates with the per-game, user-independent schema before sealing.
    //
    // Composed deliberately (walk + cache + planner + UI event together), per the audit's lesson
    // that defects survive being checked one unit at a time.
    private static async Task CheckSteamSyncSchemaBacksNeverOpenedTitleAsync()
    {
        await WithCacheAsync(async cache =>
        {
            const string account = "76561198000000001";
            const uint appId = 42;
            cache.UpsertOwnedGames(account, [new OwnedGame(appId, "Never Opened", 0, null)]);

            // Steam answers the player call with the no-stats shape; the schema (fixture default)
            // carries one achievement — the game plainly HAS achievements this user hasn't touched.
            var handler = new SteamFixtureHandler(playerUnlocked: false) { PlayerStatsMissing = true };
            await using var sync = new LibrarySyncService(
                new SteamWebApiClient(new HttpClient(handler), "key"), cache, account,
                new LibrarySyncOptions(TimeSpan.Zero, TimeSpan.Zero, 3));
            var events = new List<(uint AppId, int Unlocked, int Total)>();
            sync.GameSynced += (id, u, t) => { lock (events) events.Add((id, u, t)); };
            sync.Start([appId]);
            await WaitUntilAsync(() => !sync.IsRunning);

            var info = cache.GetGameSyncInfo(account);
            var now = DateTimeOffset.UtcNow;

            // The row records the truthful 0-of-1 — the schema's total, no fabricated progress...
            Equal(1, info[appId].Total);
            Equal(0, info[appId].Unlocked);
            // ...the schema was consulted exactly once...
            Equal(1, handler.SchemaRequestCount);
            // ...and the UI event carries the same total — a listener must never be told
            // "no achievements" about a game the schema just said has them.
            (uint AppId, int Unlocked, int Total) evt;
            lock (events) evt = events.Single(e => e.AppId == appId);
            Equal(0, evt.Unlocked);
            Equal(1, evt.Total);

            // A successful check seals like any other: the walk does not re-ask an unplayed
            // title every pass...
            True(!LibrarySyncPlanner.ShouldSync(info[appId], now));
            // ...but playing the game re-opens it, exactly as for any synced game.
            cache.UpsertOwnedGames(account, [new OwnedGame(appId, "Never Opened", 0, null, 1_700_000_000)]);
            True(LibrarySyncPlanner.ShouldSync(cache.GetGameSyncInfo(account)[appId], now));

            // And the stored total is precisely the evidence the 0.48.19 veto always wanted:
            // a later empty answer takes the contradicted branch instead of resealing.
            cache.RecordEmptyPlayerStateCheck(account, appId);
            Equal(1, cache.GetGameSyncInfo(account)[appId].Total);
        });
    }

    // The corroborating call itself failing must fail toward RETRY, never toward sealing: the
    // total stays unknown (the UnknownRetry cadence applies) and the game is not charged a check
    // failure — its own player call succeeded; only the corroboration wobbled. Sealing on a
    // failed corroboration would re-open lead 6 through the error path, the same shape as
    // treatNoStatsAsEmpty reaching the seal from an HTTP failure.
    private static async Task CheckSteamSyncSchemaFailureDefersSealAsync()
    {
        await WithCacheAsync(async cache =>
        {
            const string account = "76561198000000001";
            const uint appId = 42;
            cache.UpsertOwnedGames(account, [new OwnedGame(appId, "Never Opened", 0, null)]);

            var handler = new SteamFixtureHandler(playerUnlocked: false)
            { PlayerStatsMissing = true, SchemaFails = true };
            await using var sync = new LibrarySyncService(
                new SteamWebApiClient(new HttpClient(handler), "key"), cache, account,
                new LibrarySyncOptions(TimeSpan.Zero, TimeSpan.Zero, 3));
            (int Succeeded, int Failed, int Total)? finished = null;
            sync.Finished += (s, f, t) => finished = (s, f, t);
            sync.Start([appId]);
            await WaitUntilAsync(() => !sync.IsRunning);

            var info = cache.GetGameSyncInfo(account);
            var now = DateTimeOffset.UtcNow;

            // The schema was attempted, and its failure did not seal the row...
            Equal(1, handler.SchemaRequestCount);
            True(info[appId].Total is null);
            // ...the attempt is stamped, so the walk retries on the schedule, not every launch...
            True(!LibrarySyncPlanner.ShouldSync(info[appId], now));
            True(LibrarySyncPlanner.ShouldSync(info[appId], now + LibrarySyncPlanner.UnknownRetry));
            // ...and the game was NOT queued as a failed check: the pass finished clean, with
            // no retry list and no circuit participation.
            Equal((1, 0, 1), finished);
        });
    }

    private static async Task CheckSteamSyncCircuitBreakerAsync()
    {
        await WithCacheAsync(async cache =>
        {
            var ids = Enumerable.Range(1, 8).Select(i => (uint)i).ToArray();
            cache.UpsertOwnedGames("76561198000000001", ids.Select(id => new OwnedGame(id, $"Game {id}", 0, null)));
            var handler = new StatusJsonHandler(HttpStatusCode.InternalServerError, "{}");
            var client = new SteamWebApiClient(new HttpClient(handler), "key");
            // MaxResumeAttempts 0 isolates the circuit: it must open after exactly
            // ConsecutiveFailureLimit requests and stop, not walk all 8 games.
            await using var sync = new LibrarySyncService(
                client, cache, "76561198000000001",
                new LibrarySyncOptions(TimeSpan.Zero, TimeSpan.Zero, 3) { MaxResumeAttempts = 0 });
            var paused = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            sync.Paused += reason => paused.TrySetResult(reason);
            sync.Start(ids);

            var reason = await paused.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await WaitUntilAsync(() => !sync.IsRunning);
            Equal(3, Volatile.Read(ref handler.RequestCount));
            True(reason.Contains("stopped", StringComparison.OrdinalIgnoreCase));
        });
    }

    // Audit 2026-07 — the finding chunk 1 deliberately left open and 2 August confirmed real.
    // RunPassAsync classified by IsTransient, which sweeps MalformedResponse and the client's
    // Unknown default arm (a plain 400 or 404 — one delisted app) in with auth and privacy, so
    // ONE unreadable app ended the ENTIRE library walk: no retry, no Finished, and a message
    // that reads as account-wide. Only auth and privacy actually are. This is the 0.48.18 shape
    // one layer up — 0.48.18 fixed the identical misclassification in UnlockWatcher and this
    // caller never got it.
    //
    // Deliberately BEHAVIOURAL. The old build answers every "is this kind classified right"
    // unit question correctly and still fails here, because the defect is what the WALK does
    // with the classification — the audit's own lesson that a check driving one unit in
    // isolation cannot see a two-collaborator bug.
    private static async Task CheckSteamSyncOneBadAppDoesNotStopWalkAsync()
    {
        const string account = "76561198000000001";
        var ids = new uint[] { 1, 2, 3, 4 };

        // Leg 1: app 2 is delisted (404). The other three must still sync, and the pass must
        // report an honest 3-of-4 instead of disappearing.
        await WithCacheAsync(async cache =>
        {
            cache.UpsertOwnedGames(account, ids.Select(id => new OwnedGame(id, $"Game {id}", 0, null)));
            var handler = new UnreadableAppHandler(HttpStatusCode.NotFound, new uint[] { 2 });
            await using var sync = new LibrarySyncService(
                new SteamWebApiClient(new HttpClient(handler), "key"), cache, account,
                new LibrarySyncOptions(TimeSpan.Zero, TimeSpan.Zero, 3) { MaxResumeAttempts = 0 });
            var synced = new HashSet<uint>();
            var finished = new TaskCompletionSource<(int Succeeded, int Failed, int Total)>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            sync.GameSynced += (id, _, _) => { lock (synced) synced.Add(id); };
            sync.Finished += (s, f, t) => finished.TrySetResult((s, f, t));
            sync.Start(ids);

            var tally = await finished.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await WaitUntilAsync(() => !sync.IsRunning);
            // Every app was reached, not just the ones ahead of the bad one.
            Equal(4, Volatile.Read(ref handler.PlayerRequestCount));
            lock (synced)
            {
                Equal(3, synced.Count);
                True(!synced.Contains(2u));
            }
            Equal(3, tally.Succeeded);
            Equal(1, tally.Failed);
            Equal(4, tally.Total);
        });

        // Leg 2: 401 IS account-wide and must still stop the walk on the first game. This is
        // the leg that fails if the fix merely deleted the hard stop instead of narrowing it.
        await WithCacheAsync(async cache =>
        {
            cache.UpsertOwnedGames(account, ids.Select(id => new OwnedGame(id, $"Game {id}", 0, null)));
            var handler = new UnreadableAppHandler(HttpStatusCode.Unauthorized, ids);
            await using var sync = new LibrarySyncService(
                new SteamWebApiClient(new HttpClient(handler), "key"), cache, account,
                new LibrarySyncOptions(TimeSpan.Zero, TimeSpan.Zero, 3) { MaxResumeAttempts = 0 });
            var finishedFired = false;
            var paused = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            sync.Finished += (_, _, _) => finishedFired = true;
            sync.Paused += reason => paused.TrySetResult(reason);
            sync.Start(ids);

            var reason = await paused.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await WaitUntilAsync(() => !sync.IsRunning);
            Equal(1, Volatile.Read(ref handler.PlayerRequestCount));
            True(reason.Contains("stopped", StringComparison.OrdinalIgnoreCase));
            True(!finishedFired);
        });

        // Leg 3: the owner's decision (4 August 2026), pinned. A CLUSTER of unreadable apps is
        // the signature of Steam itself misbehaving, so per-game failures count toward the
        // consecutive-failure circuit and the walk backs off at the limit instead of
        // failure-marking the whole library. Excluding them again would walk all four.
        await WithCacheAsync(async cache =>
        {
            cache.UpsertOwnedGames(account, ids.Select(id => new OwnedGame(id, $"Game {id}", 0, null)));
            var handler = new UnreadableAppHandler(HttpStatusCode.NotFound, ids);
            await using var sync = new LibrarySyncService(
                new SteamWebApiClient(new HttpClient(handler), "key"), cache, account,
                new LibrarySyncOptions(TimeSpan.Zero, TimeSpan.Zero, 2) { MaxResumeAttempts = 0 });
            var paused = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            sync.Paused += reason => paused.TrySetResult(reason);
            sync.Start(ids);

            await paused.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await WaitUntilAsync(() => !sync.IsRunning);
            Equal(2, Volatile.Read(ref handler.PlayerRequestCount));
        });
    }

    private static async Task CheckSteamSyncAutoResumeAsync()
    {
        await WithCacheAsync(async cache =>
        {
            var ids = new uint[] { 1, 2, 3 };
            cache.UpsertOwnedGames("76561198000000001", ids.Select(id => new OwnedGame(id, $"Game {id}", 0, null)));
            // Steam 500s the first three player-achievement calls (opening the
            // circuit), then recovers — the walk must resume and sync every game.
            var handler = new FlakyPlayerHandler(failFirst: 3);
            var client = new SteamWebApiClient(new HttpClient(handler), "key");
            await using var sync = new LibrarySyncService(
                client, cache, "76561198000000001",
                new LibrarySyncOptions(TimeSpan.Zero, TimeSpan.Zero, 3)
                {
                    MaxResumeAttempts = 3,
                    ResumeCooldown = TimeSpan.Zero,
                });
            var synced = new HashSet<uint>();
            var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            sync.GameSynced += (id, _, _) => { lock (synced) synced.Add(id); };
            sync.Paused += _ => paused.TrySetResult();
            sync.Start(ids);

            await paused.Task.WaitAsync(TimeSpan.FromSeconds(2)); // circuit opened, resuming
            await WaitUntilAsync(() => !sync.IsRunning);
            lock (synced) Equal(3, synced.Count); // all games synced after the auto-resume
            True(Volatile.Read(ref handler.PlayerRequestCount) >= 6); // 3 failed + 3 retried
        });
    }

    // D-H01: when the transient-error circuit opens on a 429, the auto-resume must
    // not fire before Steam's Retry-After deadline, even when Retry-After is longer
    // than the configured ResumeCooldown. ConsecutiveFailureLimit is 1 so the circuit
    // opens on the first failure of each pass — that isolates the resume cooldown from
    // the ordinary between-game spacing (which already honored Retry-After). With a zero
    // cooldown and a 400 ms Retry-After, the two circuit openings must each stall the
    // walk ~400 ms; a build that ignored Retry-After would finish in ~0 ms.
    private static async Task CheckSteamRetryAfterResumeAsync()
    {
        await WithCacheAsync(async cache =>
        {
            var ids = new uint[] { 1, 2, 3 };
            cache.UpsertOwnedGames("76561198000000001", ids.Select(id => new OwnedGame(id, $"Game {id}", 0, null)));
            var retryAfter = TimeSpan.FromMilliseconds(400);
            // First two player calls 429 with Retry-After (each opens the circuit at
            // once), then Steam recovers and the third pass syncs all three games.
            var handler = new RateLimitedPlayerHandler(failFirst: 2, retryAfter);
            var client = new SteamWebApiClient(new HttpClient(handler), "key");
            await using var sync = new LibrarySyncService(
                client, cache, "76561198000000001",
                new LibrarySyncOptions(TimeSpan.Zero, TimeSpan.Zero, ConsecutiveFailureLimit: 1)
                {
                    MaxResumeAttempts = 3,
                    ResumeCooldown = TimeSpan.Zero, // deliberately shorter than Retry-After
                });
            var synced = new HashSet<uint>();
            sync.GameSynced += (id, _, _) => { lock (synced) synced.Add(id); };

            var stopwatch = Stopwatch.StartNew();
            sync.Start(ids);
            await WaitUntilAsync(() => !sync.IsRunning);
            stopwatch.Stop();

            // Two enforced Retry-After stalls (~800 ms) must have elapsed; a build that
            // ignored Retry-After and waited the zero cooldown would return in ~0 ms.
            True(stopwatch.Elapsed >= TimeSpan.FromMilliseconds(500));
            lock (synced) Equal(3, synced.Count);
            Equal(5, Volatile.Read(ref handler.PlayerRequestCount)); // 2 failed, then 3 synced
        });
    }

    // D-H01 support: the rate-limit Retry-After the resume now depends on must be
    // parsed from both the delta (seconds) and HTTP-date header forms.
    // P2-M01: values are clamped like Xbox/PlayStation - a skewed far-future date
    // caps at RetryTiming.MaxRetryAfter and a past date falls back to five minutes,
    // so the background walk can never silently stall for hours or fault Task.Delay.
    private static async Task CheckSteamRetryAfterParsingAsync()
    {
        var deltaClient = new SteamWebApiClient(
            new HttpClient(new RetryAfterHandler(new RetryConditionHeaderValue(TimeSpan.FromSeconds(90)))), "key");
        Equal(TimeSpan.FromSeconds(90), await RateLimitRetryAfterAsync(deltaClient));

        var future = DateTimeOffset.UtcNow.AddSeconds(120);
        var dateClient = new SteamWebApiClient(
            new HttpClient(new RetryAfterHandler(new RetryConditionHeaderValue(future))), "key");
        var dated = await RateLimitRetryAfterAsync(dateClient);
        True(dated > TimeSpan.FromSeconds(60) && dated <= TimeSpan.FromSeconds(121));

        var skewedClient = new SteamWebApiClient(
            new HttpClient(new RetryAfterHandler(
                new RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddHours(2)))), "key");
        Equal(RetryTiming.MaxRetryAfter, await RateLimitRetryAfterAsync(skewedClient));

        var pastClient = new SteamWebApiClient(
            new HttpClient(new RetryAfterHandler(
                new RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddMinutes(-10)))), "key");
        Equal(TimeSpan.FromMinutes(5), await RateLimitRetryAfterAsync(pastClient));
    }

    private static async Task<TimeSpan> RateLimitRetryAfterAsync(SteamWebApiClient client)
    {
        try
        {
            await client.GetPlayerAchievementsAsync("76561198000000001", 1, CancellationToken.None);
        }
        catch (SteamApiException ex) when (ex.Kind == ApiFailureKind.RateLimited)
        {
            True(ex.RetryAfter is not null);
            return ex.RetryAfter!.Value;
        }
        throw new InvalidOperationException("Expected a rate-limited SteamApiException with a Retry-After.");
    }

    // D-M01: transient failures that don't open the circuit must still be retried, not
    // silently dropped, and the walk must not report "complete" while games remain.
    // Games 1/3/5 each fail once (first/middle/last), separated by successful 2/4, so the
    // consecutive-failure circuit never opens; all five must sync after one resume.
    private static async Task CheckSteamSyncRetriesScatteredFailuresAsync()
    {
        await WithCacheAsync(async cache =>
        {
            const string account = "76561198000000001";
            var ids = new uint[] { 1, 2, 3, 4, 5 };
            cache.UpsertOwnedGames(account, ids.Select(id => new OwnedGame(id, $"Game {id}", 0, null)));
            var handler = new MappedPlayerHandler(new Dictionary<uint, int> { [1] = 1, [3] = 1, [5] = 1 });
            await using var sync = new LibrarySyncService(
                new SteamWebApiClient(new HttpClient(handler), "key"), cache, account,
                new LibrarySyncOptions(TimeSpan.Zero, TimeSpan.Zero, 3)
                {
                    MaxResumeAttempts = 3,
                    ResumeCooldown = TimeSpan.Zero,
                });
            var synced = new HashSet<uint>();
            var paused = new List<string>();
            var finished = new TaskCompletionSource<(int Succeeded, int Failed, int Total)>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            sync.GameSynced += (id, _, _) => { lock (synced) synced.Add(id); };
            sync.Paused += message => { lock (paused) paused.Add(message); };
            sync.Finished += (s, f, t) => finished.TrySetResult((s, f, t));
            sync.Start(ids);

            var result = await finished.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await WaitUntilAsync(() => !sync.IsRunning);
            Equal((5, 0, 5), result); // every game checked, none left behind
            lock (synced) Equal(5, synced.Count);
            Equal(8, Volatile.Read(ref handler.PlayerRequestCount)); // 5 first pass + 3 retried

            // Owner request (20 July 2026): the retry banner names the attempt, so a failed
            // retry that re-posts an otherwise identical message is visibly a new attempt.
            lock (paused)
            {
                True(paused.Count >= 1);
                True(paused[0].Contains("retry 1 of 3", StringComparison.Ordinal));
                True(paused[0].Contains("couldn't be reached", StringComparison.Ordinal));
            }
        });
    }

    // D-M01: when some games keep failing after the retry budget is exhausted, the walk
    // must surface an honest partial result (succeeded/failed/total), never "complete".
    private static async Task CheckSteamSyncReportsExhaustedRetriesAsync()
    {
        await WithCacheAsync(async cache =>
        {
            const string account = "76561198000000001";
            var ids = new uint[] { 1, 2, 3 };
            cache.UpsertOwnedGames(account, ids.Select(id => new OwnedGame(id, $"Game {id}", 0, null)));
            // Game 1 always succeeds; games 2 and 3 fail every time.
            var handler = new MappedPlayerHandler(new Dictionary<uint, int> { [2] = 99, [3] = 99 });
            await using var sync = new LibrarySyncService(
                new SteamWebApiClient(new HttpClient(handler), "key"), cache, account,
                new LibrarySyncOptions(TimeSpan.Zero, TimeSpan.Zero, 3)
                {
                    MaxResumeAttempts = 2,
                    ResumeCooldown = TimeSpan.Zero,
                });
            var synced = new HashSet<uint>();
            var finished = new TaskCompletionSource<(int Succeeded, int Failed, int Total)>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            sync.GameSynced += (id, _, _) => { lock (synced) synced.Add(id); };
            sync.Finished += (s, f, t) => finished.TrySetResult((s, f, t));
            sync.Start(ids);

            var result = await finished.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await WaitUntilAsync(() => !sync.IsRunning);
            Equal((1, 2, 3), result); // 1 checked, 2 could not be reached
            lock (synced) Equal(1, synced.Count);
            Equal(7, Volatile.Read(ref handler.PlayerRequestCount)); // 3 + 2 + 2
        });
    }

    // D-M02: when the watcher's first snapshot for the running game is a cached fallback
    // (Steam erroring), it must label the state CacheFallback so the UI does not report a
    // cached read as a fresh live achievement sync — while the cached list stays usable.
    private static async Task CheckSteamWatcherCachedFallbackNotLiveAsync()
    {
        await WithCacheAsync(async cache =>
        {
            const string account = "76561198000000001";
            const uint appId = 42;
            var def = new AchievementDef("one", "One", "", false, "", "");
            cache.UpsertOwnedGames(account, [new OwnedGame(appId, "Game", 0, null)]);
            cache.SaveSnapshot(account, new GameAchievementSnapshot(
                appId, [def],
                new Dictionary<string, PlayerAchievement> { ["one"] = new("one", true, DateTimeOffset.UtcNow.AddMinutes(-5)) },
                new Dictionary<string, double>(), DateTimeOffset.UtcNow));

            // Steam 500s everything, so GetGameAchievementsAsync falls back to the cached snapshot.
            var provider = new SteamAchievementProvider(
                new SteamWebApiClient(
                    new HttpClient(new StatusJsonHandler(HttpStatusCode.InternalServerError, "{}")), "key"),
                cache, account);
            await using var watcher = new UnlockWatcher(provider, () => 3600, account, runningAppId: () => appId);

            var refreshed = new TaskCompletionSource<(DataProvenance Provenance, int Count)>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            watcher.StateRefreshed += (_, state, provenance) => refreshed.TrySetResult((provenance, state.Count));
            watcher.Start();

            var result = await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Equal(DataProvenance.CacheFallback, result.Provenance); // cached read must not claim liveness
            True(result.Count > 0);                                 // ...but the cached list is still usable
        });
    }

    // Owner report (13 Aug 2026, 0.52.64): an idle game's unlock was detected locally at
    // 16:54 and the row still read "Unlocked, syncing to Steam…" half an hour later. A
    // locally detected unlock's confirmation had NO owner once its game quit — the
    // interval poll dies with the game, the background walk waits for the next
    // account/library sync, and Steam's server itself lags its client for idle games
    // (per-title stat-upload rate limiting). The watcher now owns it: while any
    // NON-running app holds a pending marker, it re-asks Steam for that app on an
    // escalating per-app cadence until the answer arrives. Leg 2 pins that the cadence
    // GATES and escalates (the 11 Aug lesson: asserting a constant's value is not
    // asserting it gates); leg 1 pins the healing itself. The pane-load half — the
    // owner's own click-away-click-back test gesture — is source-pinned at the end.
    private static async Task CheckSteamPendingConfirmSweepAsync()
    {
        // Leg 1 — a pending marker for a quit game heals on the sweep's first pass once
        // Steam's API serves the unlock, and the confirm repaints through StateRefreshed.
        await WithCacheAsync(async cache =>
        {
            const string account = "76561198000000001";
            const uint appId = 42;
            cache.UpsertOwnedGames(account, [new OwnedGame(appId, "Game", 0, null)]);

            var pending = new SteamProvisionalUnlocks();
            pending.Mark(appId, "one", DateTimeOffset.UtcNow);

            var handler = new SteamFixtureHandler(playerUnlocked: true);
            var provider = new SteamAchievementProvider(
                new SteamWebApiClient(new HttpClient(handler), "key"), cache, account);
            using var clock = new DeterministicWatcherClock();
            await using var watcher = new UnlockWatcher(
                provider, () => 3600, account, pending,
                runningAppId: () => null,
                utcNow: clock.UtcNow, delay: clock.DelayAsync);

            var refreshed = new TaskCompletionSource<uint>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            watcher.StateRefreshed += (id, _, provenance) =>
            {
                if (provenance == DataProvenance.Live) refreshed.TrySetResult(id);
            };
            watcher.Start();
            await clock.WaitParkedAsync(); // first iteration: no game running, sweep fires

            Equal(appId, await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(2)));
            True(!pending.IsPending(appId, "one")); // the marker retired
            Equal(1, Volatile.Read(ref handler.PlayerRequestCount));
        });

        // Leg 2 — while Steam still answers locked, re-asks are GATED by the escalating
        // cadence: immediate on first sight, then +1 min, then +2 min. A tick landing
        // inside the window buys nothing; the marker retires the first due sweep after
        // the API catches up.
        await WithCacheAsync(async cache =>
        {
            const string account = "76561198000000001";
            const uint appId = 42;
            cache.UpsertOwnedGames(account, [new OwnedGame(appId, "Game", 0, null)]);

            var pending = new SteamProvisionalUnlocks();
            pending.Mark(appId, "one", DateTimeOffset.UtcNow);

            var handler = new SteamFixtureHandler(playerUnlocked: false);
            var provider = new SteamAchievementProvider(
                new SteamWebApiClient(new HttpClient(handler), "key"), cache, account);
            using var clock = new DeterministicWatcherClock();
            await using var watcher = new UnlockWatcher(
                provider, () => 3600, account, pending,
                runningAppId: () => null,
                utcNow: clock.UtcNow, delay: clock.DelayAsync);

            watcher.Start();
            await clock.WaitParkedAsync();                    // attempt 1, immediate
            Equal(1, Volatile.Read(ref handler.PlayerRequestCount));
            True(pending.IsPending(appId, "one"));            // API still stale — marker stays

            clock.Advance(TimeSpan.FromSeconds(10));          // inside the 1-minute window
            await clock.PumpAsync();
            Equal(1, Volatile.Read(ref handler.PlayerRequestCount)); // gated: no spend

            clock.Advance(TimeSpan.FromSeconds(51));          // past the 1-minute mark
            await clock.PumpAsync();
            Equal(2, Volatile.Read(ref handler.PlayerRequestCount)); // attempt 2

            clock.Advance(TimeSpan.FromSeconds(61));          // inside the DOUBLED window
            await clock.PumpAsync();
            Equal(2, Volatile.Read(ref handler.PlayerRequestCount)); // still gated

            clock.Advance(TimeSpan.FromSeconds(60));          // past the 2-minute mark
            await clock.PumpAsync();
            Equal(3, Volatile.Read(ref handler.PlayerRequestCount)); // attempt 3

            // Steam finally accepts the client's upload: the next due sweep confirms.
            handler.PlayerUnlocked = true;
            clock.Advance(TimeSpan.FromMinutes(4).Add(TimeSpan.FromSeconds(1)));
            await clock.PumpAsync();
            True(!pending.IsPending(appId, "one"));
        });

        // The pane-load half: opening (or re-opening) the game's pane does a live
        // player-state read, which is confirmation evidence too. Since v16 (Fix B,
        // 14 Aug 2026) that confirm lives INSIDE the provider against Steam's RAW
        // answer — the view-model version confirmed from the returned snapshot, whose
        // monotonic merge restores our own durable local unlock, so a pending row
        // confirmed ITSELF with no evidence at all (found by Fix B's restart check).
        // The pin is the ORDERING: the raw-boundary confirm must run BEFORE the merge
        // that would fabricate the evidence, and the view model must hand the provider
        // the shared store.
        var providerSrc = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.Core", "Providers",
            "SteamAchievementProvider.cs"));
        var rawConfirm = providerSrc.IndexOf(
            "_provisionalUnlocks?.Confirm(appId, stateTask.Result);", StringComparison.Ordinal);
        True(rawConfirm >= 0);
        var mergeAt = providerSrc.IndexOf(
            "if (Cache.TryLoadSnapshot(_steamId64, appId) is { } persisted)",
            StringComparison.Ordinal);
        True(mergeAt >= 0 && rawConfirm < mergeAt);
        var mainVm = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "ViewModels", "MainViewModel.cs"));
        // 0.54.16 widened the construction with the local-mode source; the pin's subject
        // is unchanged — the view model must hand the provider the SHARED provisional
        // store (not a fresh one), or the raw-boundary confirm retires nothing.
        True(mainVm.Contains(
            "_client, _cache!, _settings.SteamId64!, _provisionalSteamUnlocks, localSource);",
            StringComparison.Ordinal));
    }

    // CR-14 (audit 2026-07 finding #1): the Steam unlock watcher used to stop on ANY non-transient
    // failure, which included the provider's DELIBERATELY SOFT incomplete-snapshot signal
    // ("the last complete cache was preserved"). Because that `return` sits inside the watcher's
    // `while` loop and Start() refuses to re-enter, one game whose schema and player-state counts
    // disagreed ended unlock detection for EVERY game until the app restarted — while telling the
    // owner to correct his Settings. Both directions are asserted here on purpose: a fix that
    // simply never stopped would pass leg 1 and must still fail leg 2.
    private static async Task CheckSteamWatcherSurvivesIncompleteSnapshotAsync()
    {
        // Leg 1 — an incomplete snapshot must leave the loop running.
        await WithCacheAsync(async cache =>
        {
            const string account = "76561198000000001";
            const uint appId = 42;
            const uint otherAppId = 43;
            cache.UpsertOwnedGames(account, [
                new OwnedGame(appId, "Game", 0, null),
                new OwnedGame(otherAppId, "Other Game", 0, null)]);

            // Schema ships one definition; Steam has no per-user stats for the title, so the
            // player list comes back empty and isComplete is false.
            var handler = new SteamFixtureHandler(playerUnlocked: false) { PlayerStatsMissing = true };
            var provider = new SteamAchievementProvider(
                new SteamWebApiClient(new HttpClient(handler), "key"), cache, account);

            var running = appId;
            using var clock = new DeterministicWatcherClock();
            await using var watcher = new UnlockWatcher(
                provider, () => 3600, account,
                runningAppId: () => Volatile.Read(ref running),
                locateLocalFiles: _ => null,
                utcNow: clock.UtcNow, delay: clock.DelayAsync);

            DataProvenance? provenance = null;
            var paused = false;
            var seenGames = new List<uint?>();
            watcher.StateRefreshed += (_, _, p) => provenance = p;
            watcher.StatusChanged += s =>
            {
                if (s.Contains("paused until Settings", StringComparison.OrdinalIgnoreCase)) paused = true;
            };
            watcher.RunningGameChanged += id => seenGames.Add(id);
            watcher.Start();

            // Iteration 1 runs the degraded path, then parks on the delay seam.
            await clock.WaitParkedAsync();
            Equal(DataProvenance.CacheFallback, provenance); // the soft path really was exercised
            True(!paused);                                   // ...and was not read as a config fault

            // The loop must still be alive. WaitParkedAsync inside PumpAsync throws if it is not,
            // so a regression fails loudly instead of hanging the runner.
            Volatile.Write(ref running, otherAppId);
            await clock.PumpAsync();
            True(seenGames.Contains(otherAppId));
        });

        // Leg 2 — a rejected API key MUST still stop it. This is a Settings problem, and the
        // owner-facing message is correct for it.
        await WithCacheAsync(async cache =>
        {
            const string account = "76561198000000001";
            const uint appId = 42;
            var def = new AchievementDef("one", "One", "", false, "", "");
            cache.UpsertOwnedGames(account, [new OwnedGame(appId, "Game", 0, null)]);
            // A cached snapshot is required: without one the provider rethrows and merely backs off.
            cache.SaveSnapshot(account, new GameAchievementSnapshot(
                appId, [def],
                new Dictionary<string, PlayerAchievement> { ["one"] = new("one", true, DateTimeOffset.UtcNow.AddMinutes(-5)) },
                new Dictionary<string, double>(), DateTimeOffset.UtcNow));

            var provider = new SteamAchievementProvider(
                new SteamWebApiClient(
                    new HttpClient(new StatusJsonHandler(HttpStatusCode.Unauthorized, "{}")), "key"),
                cache, account);

            using var clock = new DeterministicWatcherClock();
            await using var watcher = new UnlockWatcher(
                provider, () => 3600, account, runningAppId: () => appId,
                locateLocalFiles: _ => null,
                utcNow: clock.UtcNow, delay: clock.DelayAsync);

            var paused = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            watcher.StatusChanged += s =>
            {
                if (s.Contains("paused until Settings", StringComparison.OrdinalIgnoreCase)) paused.TrySetResult(s);
            };
            watcher.Start();

            var message = await paused.Task.WaitAsync(TimeSpan.FromSeconds(5));
            True(message.Length > 0);
        });

        // Leg 3 — review M5 (26 Sept 2026): ONE game refused as "not public" on a public
        // profile (bug SDHJ9Z) must not stop the watcher for every game. Break: stop on
        // StopsAutomaticSync again.
        await WithCacheAsync(async cache =>
        {
            const string account = "76561198000000001";
            const uint appId = 42;
            const uint otherAppId = 43;
            var def = new AchievementDef("one", "One", "", false, "", "");
            cache.UpsertOwnedGames(account, [
                new OwnedGame(appId, "Game", 0, null),
                new OwnedGame(otherAppId, "Other Game", 0, null)]);
            cache.SaveSnapshot(account, new GameAchievementSnapshot(
                appId, [def],
                new Dictionary<string, PlayerAchievement> { ["one"] = new("one", true, DateTimeOffset.UtcNow.AddMinutes(-5)) },
                new Dictionary<string, double>(), DateTimeOffset.UtcNow));
            var handler = new SteamFixtureHandler(playerUnlocked: false) { PrivacyFailsForAppId = appId };
            var provider = new SteamAchievementProvider(
                new SteamWebApiClient(new HttpClient(handler), "key"), cache, account);

            var running = appId;
            using var clock = new DeterministicWatcherClock();
            await using var watcher = new UnlockWatcher(
                provider, () => 3600, account,
                runningAppId: () => Volatile.Read(ref running),
                locateLocalFiles: _ => null,
                utcNow: clock.UtcNow, delay: clock.DelayAsync);

            DataProvenance? provenance = null;
            var paused = false;
            var seenGames = new List<uint?>();
            watcher.StateRefreshed += (_, _, p) => provenance = p;
            watcher.StatusChanged += s =>
            {
                if (s.Contains("paused until Settings", StringComparison.OrdinalIgnoreCase)) paused = true;
            };
            watcher.RunningGameChanged += id => seenGames.Add(id);
            watcher.Start();

            await clock.WaitParkedAsync();
            Equal(DataProvenance.CacheFallback, provenance);   // the refusal really was hit
            True(!paused);
            Volatile.Write(ref running, otherAppId);
            await clock.PumpAsync();
            True(seenGames.Contains(otherAppId));               // still watching every game
        });
    }

    // D-M02: a genuinely live first snapshot must be labelled Live so the UI can advance freshness.
    private static async Task CheckSteamWatcherLiveSnapshotIsLiveAsync()
    {
        await WithCacheAsync(async cache =>
        {
            const string account = "76561198000000001";
            const uint appId = 42;
            cache.UpsertOwnedGames(account, [new OwnedGame(appId, "Game", 0, null)]);
            var provider = new SteamAchievementProvider(
                new SteamWebApiClient(new HttpClient(new SteamFixtureHandler(playerUnlocked: true)), "key"),
                cache, account);
            await using var watcher = new UnlockWatcher(provider, () => 3600, account, runningAppId: () => appId);

            var refreshed = new TaskCompletionSource<(DataProvenance Provenance, int Count)>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            watcher.StateRefreshed += (_, state, provenance) => refreshed.TrySetResult((provenance, state.Count));
            watcher.Start();

            var result = await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Equal(DataProvenance.Live, result.Provenance);
            True(result.Count > 0);
        });
    }

    // Owner-reported (19 July 2026): an unlock sometimes produced no notification, and the
    // missed one appeared to surface only when the *next* achievement unlocked. Root cause was
    // the local trigger being consumed on a single read: the loop stamped the file's write time
    // before parsing it, so a parse that came back empty — file mid-write, briefly locked, or
    // timestamp bumped ahead of the flushed content — burned the event permanently. The next
    // local read only happened on the next write, i.e. the next unlock, and the Web API fallback
    // commonly lags Steam. This drives that exact shape: the write time advances once while the
    // file still has no unlock, then the unlock lands *without* a further write-time bump.
    private static async Task CheckSteamLocalUnlockSurvivesUnreadableFirstReadAsync()
    {
        const string account = "76561198000000001";
        const uint appId = 42;
        var localDir = Path.Combine(Path.GetTempPath(), $"AchievementTracker-latewrite-{Guid.NewGuid():N}");
        var libraryCache = Path.Combine(localDir, "librarycache");
        var statsLog = Path.Combine(localDir, "stats_log.txt");
        var appCache = Path.Combine(libraryCache, $"{appId}.json");
        Directory.CreateDirectory(libraryCache);
        File.WriteAllText(appCache, """{"a":[{"strID":"one","bAchieved":false}]}""");
        File.WriteAllText(Path.Combine(libraryCache, "achievement_progress.json"), "{}");
        File.WriteAllText(statsLog, "");

        try
        {
            await WithCacheAsync(async cache =>
            {
                cache.UpsertOwnedGames(account, [new OwnedGame(appId, "Game", 0, null)]);
                // The API never reports the unlock, so only the local path can raise it.
                var handler = new SteamFixtureHandler(playerUnlocked: false);
                var provider = new SteamAchievementProvider(
                    new SteamWebApiClient(new HttpClient(handler), "key"), cache, account);
                // A generous re-read window: this proves the mechanism, not a specific duration.
                var options = new UnlockWatcherOptions(
                    TimeSpan.FromSeconds(1), TimeSpan.Zero, TimeSpan.FromHours(1),
                    TimeSpan.FromHours(1), TimeSpan.FromSeconds(1), LocalReadAttempts: 200);
                var paths = new LocalSteamPaths(localDir, libraryCache, statsLog);
                using var clock = new DeterministicWatcherClock();
                await using var watcher = new UnlockWatcher(
                    provider, () => 3600, account, runningAppId: () => appId,
                    options: options, locateLocalFiles: _ => paths,
                    utcNow: clock.UtcNow, delay: clock.DelayAsync);

                // Local detection raises the provisional ("detected locally — syncing") event;
                // AchievementUnlocked comes from the API path, which never sees it here.
                var unlocked = new TaskCompletionSource<UnlockedAchievement>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                watcher.AchievementProvisionallyUnlocked += u => unlocked.TrySetResult(u);
                watcher.Start();

                // Iteration 1: the first snapshot seeds the baseline and the file stamps.
                await clock.WaitParkedAsync();

                // Steam bumps the write time, but the achievement row is not readable yet.
                // The trigger tick's first read must come back empty — provably, since
                // events fire inside the iteration and the loop is parked again.
                var bumped = File.GetLastWriteTimeUtc(appCache).AddSeconds(5);
                File.SetLastWriteTimeUtc(appCache, bumped);
                await clock.PumpAsync();
                True(!unlocked.Task.IsCompleted);

                // The unlock lands one tick later. Pin the write time back to the value the
                // watcher already consumed, so nothing but the re-read window can find it.
                File.WriteAllText(appCache,
                    """{"a":[{"strID":"one","bAchieved":true,"rtUnlocked":1700000000,"strName":"One"}]}""");
                File.SetLastWriteTimeUtc(appCache, bumped);
                await clock.PumpAsync();

                var raised = await unlocked.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Equal("one", raised.Def.ApiName);
                Equal(appId, raised.AppId);
            });
        }
        finally
        {
            Directory.Delete(localDir, recursive: true);
        }
    }

    // Audit D3-L01: the re-read window made RaiseProvisionalUnlocks conditional on
    // pendingLocalReads > 0, so a zero LocalReadAttempts silently disabled Steam local
    // unlock detection entirely — a failure mode that did not exist before 0.36.2. The
    // value is now floored at one, which is the pre-0.36.2 behaviour: a single read on
    // the trigger tick. This drives the option at zero and requires an unlock anyway.
    private static async Task CheckSteamLocalReadAttemptsFlooredAsync()
    {
        const string account = "76561198000000001";
        const uint appId = 42;
        var localDir = Path.Combine(Path.GetTempPath(), $"AchievementTracker-floor-{Guid.NewGuid():N}");
        var libraryCache = Path.Combine(localDir, "librarycache");
        var statsLog = Path.Combine(localDir, "stats_log.txt");
        var appCache = Path.Combine(libraryCache, $"{appId}.json");
        Directory.CreateDirectory(libraryCache);
        File.WriteAllText(appCache, """{"a":[{"strID":"one","bAchieved":false}]}""");
        File.WriteAllText(Path.Combine(libraryCache, "achievement_progress.json"), "{}");
        File.WriteAllText(statsLog, "");

        try
        {
            await WithCacheAsync(async cache =>
            {
                cache.UpsertOwnedGames(account, [new OwnedGame(appId, "Game", 0, null)]);
                var handler = new SteamFixtureHandler(playerUnlocked: false);
                var provider = new SteamAchievementProvider(
                    new SteamWebApiClient(new HttpClient(handler), "key"), cache, account);
                // Zero attempts must still yield one read, not none.
                var options = new UnlockWatcherOptions(
                    TimeSpan.FromSeconds(1), TimeSpan.Zero, TimeSpan.FromHours(1),
                    TimeSpan.FromHours(1), TimeSpan.FromSeconds(1), LocalReadAttempts: 0);
                var paths = new LocalSteamPaths(localDir, libraryCache, statsLog);
                using var clock = new DeterministicWatcherClock();
                await using var watcher = new UnlockWatcher(
                    provider, () => 3600, account, runningAppId: () => appId,
                    options: options, locateLocalFiles: _ => paths,
                    utcNow: clock.UtcNow, delay: clock.DelayAsync);

                var unlocked = new TaskCompletionSource<UnlockedAchievement>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                watcher.AchievementProvisionallyUnlocked += u => unlocked.TrySetResult(u);
                watcher.Start();

                // Iteration 1 seeds the stamps; the unlock is already readable when the
                // write time advances, so the single floored read on the trigger tick
                // is enough to see it.
                await clock.WaitParkedAsync();
                File.WriteAllText(appCache,
                    """{"a":[{"strID":"one","bAchieved":true,"rtUnlocked":1700000000,"strName":"One"}]}""");
                File.SetLastWriteTimeUtc(appCache, DateTime.UtcNow.AddSeconds(5));
                await clock.PumpAsync();

                var raised = await unlocked.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Equal("one", raised.Def.ApiName);
            });
        }
        finally
        {
            Directory.Delete(localDir, recursive: true);
        }
    }

    // 0.45.6 (User Request #1): Steam's binary stat store
    // (appcache\stats\UserGameStats_<account>_<app>.bin) is the third local unlock
    // trigger — it is written on time even when Steam's client rate-limits an idle
    // game's stat uploads and the librarycache rewrite lags by minutes (the diagnosed
    // Idle Slayer incident). The fixtures mirror the real Valve binary-KeyValues layout
    // observed on the owner's machine (cache → stat → data bitfield + AchievementTimes;
    // schema → stats → bits → name), value-free.
    private static Task CheckUserGameStatsParserAsync()
    {
        var dir = Path.Combine(
            Path.GetTempPath(), $"AchievementTracker-ugstats-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var schemaPath = Path.Combine(dir, "UserGameStatsSchema_42.bin");
            var statsPath = Path.Combine(dir, "UserGameStats_39734273_42.bin");
            File.WriteAllBytes(schemaPath, UserGameStatsSchemaFixture());
            File.WriteAllBytes(statsPath, UserGameStatsFixture(thirtyAchieved: true));

            var map = UserGameStatsFiles.ReadSchemaAchievementMap(schemaPath);
            Equal(3, map.Count);
            Equal("one", map[("19", 30)]);
            Equal("zero_bit", map[("20", 0)]);
            Equal("one_bit", map[("20", 1)]);

            // Achieved via the data bitfield with a real time, and via a bit set
            // without a time (null unlock time); an unset mapped bit stays absent.
            var achieved = UserGameStatsFiles.ReadAchievedAchievements(statsPath, map);
            Equal(2, achieved.Count);
            var thirty = achieved.Single(a => a.ApiName == "one");
            Equal(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000), thirty.UnlockedAt!.Value);
            True(achieved.Single(a => a.ApiName == "zero_bit").UnlockedAt is null);

            // The same file with the bit clear no longer reports it.
            File.WriteAllBytes(statsPath, UserGameStatsFixture(thirtyAchieved: false));
            var cleared = UserGameStatsFiles.ReadAchievedAchievements(statsPath, map);
            Equal("zero_bit", cleared.Single().ApiName);

            // Fail-soft: a truncated (mid-write) file, a missing schema, and an empty
            // map all yield "no data" rather than throwing or misreading.
            var truncated = UserGameStatsFixture(thirtyAchieved: true);
            File.WriteAllBytes(statsPath, truncated[..(truncated.Length / 2)]);
            Equal(0, UserGameStatsFiles.ReadAchievedAchievements(statsPath, map).Count);
            Equal(0, UserGameStatsFiles.ReadSchemaAchievementMap(
                Path.Combine(dir, "missing.bin")).Count);
            Equal(0, UserGameStatsFiles.ReadAchievedAchievements(
                statsPath, new Dictionary<(string, int), string>()).Count);

            // 0.55.52 (review M17): a zero-filled or corrupt file (two zero bytes open one level)
            // is "no data", not a stack overflow. Without the depth cap this leg kills the runner.
            File.WriteAllBytes(statsPath, new byte[256 * 1024]);
            Equal(0, UserGameStatsFiles.ReadAchievedAchievements(statsPath, map).Count);
            File.WriteAllBytes(schemaPath, new byte[256 * 1024]);
            Equal(0, UserGameStatsFiles.ReadSchemaAchievementMap(schemaPath).Count);
            return Task.CompletedTask;
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // The end-to-end shape of the Idle Slayer incident: the librarycache JSON never
    // shows the unlock and the Web API never confirms it, yet the binary stat store
    // write must raise exactly one provisional unlock, backdated to the stored time.
    private static async Task CheckUserGameStatsTriggerAsync()
    {
        const string account = "76561198000000001"; // short account id 39734273
        const uint appId = 42;
        var localDir = Path.Combine(
            Path.GetTempPath(), $"AchievementTracker-ugstrigger-{Guid.NewGuid():N}");
        var libraryCache = Path.Combine(localDir, "librarycache");
        var statsLog = Path.Combine(localDir, "stats_log.txt");
        var statsDir = Path.Combine(localDir, "appcache", "stats");
        var statsBin = Path.Combine(statsDir, "UserGameStats_39734273_42.bin");
        Directory.CreateDirectory(libraryCache);
        Directory.CreateDirectory(statsDir);
        File.WriteAllText(Path.Combine(libraryCache, $"{appId}.json"),
            """{"a":[{"strID":"one","bAchieved":false}]}""");
        File.WriteAllText(Path.Combine(libraryCache, "achievement_progress.json"), "{}");
        File.WriteAllText(statsLog, "");
        File.WriteAllBytes(Path.Combine(statsDir, "UserGameStatsSchema_42.bin"),
            UserGameStatsSchemaFixture());
        File.WriteAllBytes(statsBin, UserGameStatsFixture(thirtyAchieved: false));

        try
        {
            await WithCacheAsync(async cache =>
            {
                cache.UpsertOwnedGames(account, [new OwnedGame(appId, "Game", 0, null)]);
                // The API never reports the unlock; only the stat store knows.
                var handler = new SteamFixtureHandler(playerUnlocked: false);
                var provider = new SteamAchievementProvider(
                    new SteamWebApiClient(new HttpClient(handler), "key"), cache, account);
                var options = new UnlockWatcherOptions(
                    TimeSpan.FromSeconds(1), TimeSpan.Zero, TimeSpan.FromHours(1),
                    TimeSpan.FromHours(1), TimeSpan.FromSeconds(1), LocalReadAttempts: 200);
                var paths = new LocalSteamPaths(localDir, libraryCache, statsLog);
                using var clock = new DeterministicWatcherClock();
                await using var watcher = new UnlockWatcher(
                    provider, () => 3600, account, runningAppId: () => appId,
                    options: options, locateLocalFiles: _ => paths,
                    utcNow: clock.UtcNow, delay: clock.DelayAsync);

                var raisedEvents = new System.Collections.Concurrent.ConcurrentQueue<UnlockedAchievement>();
                var unlocked = new TaskCompletionSource<UnlockedAchievement>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                watcher.AchievementProvisionallyUnlocked += u =>
                {
                    raisedEvents.Enqueue(u);
                    if (u.Def.ApiName == "one") unlocked.TrySetResult(u);
                };
                watcher.Start();

                // Iteration 1 seeds the write-time stamps and the schema map.
                await clock.WaitParkedAsync();

                // Steam stores the unlock in the binary stat store on time; nothing
                // else moves (the librarycache rewrite is minutes away).
                File.WriteAllBytes(statsBin, UserGameStatsFixture(thirtyAchieved: true));
                File.SetLastWriteTimeUtc(statsBin, DateTime.UtcNow.AddSeconds(5));
                await clock.PumpAsync();

                var raised = await unlocked.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Equal(appId, raised.AppId);
                // Backdated to the stored unlock time, not the detection time.
                Equal(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000), raised.UnlockTime);

                // The re-read window keeps parsing the same achieved bits on every
                // further tick; the provisional set must swallow every repeat, so each
                // achievement in the file raises exactly once. "zero_bit" was achieved
                // before the watch began and unknown to the API — surfacing it mirrors
                // how the librarycache trigger surfaces unlocks missed while the app
                // was off.
                await clock.PumpAsync();
                await clock.PumpAsync();
                await clock.PumpAsync();
                var names = raisedEvents.Select(u => u.Def.ApiName).OrderBy(n => n).ToList();
                Equal(2, names.Count);
                Equal("one", names[0]);
                Equal("zero_bit", names[1]);
            });
        }
        finally
        {
            Directory.Delete(localDir, recursive: true);
        }
    }

    // 0.45.7 (owner-reported 23 July 2026): the "(detected locally — syncing to Steam)"
    // status wording lingered after the Web API had long confirmed the unlock, reading
    // like a pending sync. The watcher now raises AchievementSyncConfirmed when a poll
    // confirms a provisional unlock — without a duplicate AchievementUnlocked toast —
    // and the shared wording rule only upgrades the still-current provisional text.
    private static async Task CheckUnlockSyncConfirmedAsync()
    {
        // The wording rule: upgrade the exact provisional message, never a newer status.
        True(UnlockStatusText.ShouldReplaceWithConfirmed(
            UnlockStatusText.ProvisionalUnlock("One"), "One"));
        True(!UnlockStatusText.ShouldReplaceWithConfirmed("Library achievement check complete", "One"));
        True(!UnlockStatusText.ShouldReplaceWithConfirmed(
            UnlockStatusText.ProvisionalUnlock("One"), "Two"));
        True(UnlockStatusText.ConfirmedUnlock("One").Contains("(synced to Steam)", StringComparison.Ordinal));

        const string account = "76561198000000001";
        const uint appId = 42;
        var localDir = Path.Combine(
            Path.GetTempPath(), $"AchievementTracker-syncconfirm-{Guid.NewGuid():N}");
        var libraryCache = Path.Combine(localDir, "librarycache");
        var statsLog = Path.Combine(localDir, "stats_log.txt");
        var appCache = Path.Combine(libraryCache, $"{appId}.json");
        Directory.CreateDirectory(libraryCache);
        File.WriteAllText(appCache, """{"a":[{"strID":"one","bAchieved":false}]}""");
        File.WriteAllText(Path.Combine(libraryCache, "achievement_progress.json"), "{}");
        File.WriteAllText(statsLog, "");

        try
        {
            await WithCacheAsync(async cache =>
            {
                cache.UpsertOwnedGames(account, [new OwnedGame(appId, "Game", 0, null)]);
                var handler = new SteamFixtureHandler(playerUnlocked: false);
                var provider = new SteamAchievementProvider(
                    new SteamWebApiClient(new HttpClient(handler), "key"), cache, account);
                var options = new UnlockWatcherOptions(
                    TimeSpan.FromSeconds(1), TimeSpan.Zero, TimeSpan.FromHours(1),
                    TimeSpan.FromHours(1), TimeSpan.FromSeconds(1), LocalReadAttempts: 200);
                var paths = new LocalSteamPaths(localDir, libraryCache, statsLog);
                using var clock = new DeterministicWatcherClock();
                await using var watcher = new UnlockWatcher(
                    provider, () => 3600, account, runningAppId: () => appId,
                    options: options, locateLocalFiles: _ => paths,
                    utcNow: clock.UtcNow, delay: clock.DelayAsync);

                var confirmedCount = 0;
                var toastCount = 0;
                var provisionalRaised = new TaskCompletionSource<UnlockedAchievement>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var confirmed = new TaskCompletionSource<UnlockedAchievement>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                watcher.AchievementProvisionallyUnlocked += u => provisionalRaised.TrySetResult(u);
                watcher.AchievementUnlocked += _ => Interlocked.Increment(ref toastCount);
                watcher.AchievementSyncConfirmed += u =>
                {
                    Interlocked.Increment(ref confirmedCount);
                    confirmed.TrySetResult(u);
                };
                watcher.Start();
                await clock.WaitParkedAsync();

                // The unlock pops locally while the API still says locked: the trigger
                // tick raises the provisional and its forced poll confirms nothing.
                File.WriteAllText(appCache,
                    """{"a":[{"strID":"one","bAchieved":true,"rtUnlocked":1700000000,"strName":"One"}]}""");
                File.SetLastWriteTimeUtc(appCache, DateTime.UtcNow.AddSeconds(5));
                await clock.PumpAsync();
                var provisional = await provisionalRaised.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Equal("one", provisional.Def.ApiName);
                Equal(0, Volatile.Read(ref confirmedCount));

                // Steam's servers accept it; the next forced poll must confirm quietly.
                handler.PlayerUnlocked = true;
                File.SetLastWriteTimeUtc(appCache, DateTime.UtcNow.AddSeconds(10));
                await clock.PumpAsync();

                var result = await confirmed.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Equal("one", result.Def.ApiName);
                Equal(appId, result.AppId);

                // Confirmation retires the wording exactly once and never re-toasts,
                // no matter how many further ticks re-read the same local state.
                await clock.PumpAsync();
                await clock.PumpAsync();
                Equal(1, Volatile.Read(ref confirmedCount));
                Equal(0, Volatile.Read(ref toastCount));
            });
        }
        finally
        {
            Directory.Delete(localDir, recursive: true);
        }
    }

    // 0.45.8 (User Request: unlock history feed): the unlock centre shows the full
    // cached account history across all three platforms, newest first, with
    // per-platform detail fields, undated unlocks omitted, and limit/offset paging
    // for "Show more". Also pins the UI-free day-label and detail-text rules.
    private static async Task CheckUnlockHistoryFeedAsync()
    {
        // Day labels are judged in local calendar days.
        var now = DateTimeOffset.Now;
        Equal("Today", UnlockHistoryFeed.DayLabel(now, now));
        Equal("Yesterday", UnlockHistoryFeed.DayLabel(now.AddDays(-1), now));
        var older = now.AddDays(-7);
        Equal(older.ToLocalTime().ToString("d MMMM yyyy", CultureInfo.CurrentCulture),
            UnlockHistoryFeed.DayLabel(older, now));

        // Detail text: trophy tier (mandatory trophy terminology), Gamerscore, then
        // rarity — rarity deliberately LAST on every platform so mixed rows align.
        Equal("Gold trophy · 5.5% rarity", UnlockHistoryFeed.DetailText(
            new UnlockHistoryEntry("PlayStation", "G", "N", now, 5.5, null, "gold")));
        Equal("100 G · 2.5% rarity", UnlockHistoryFeed.DetailText(
            new UnlockHistoryEntry("Xbox", "G", "N", now, 2.5, 100, null)));
        Equal("", UnlockHistoryFeed.DetailText(
            new UnlockHistoryEntry("Steam", "G", "N", now, null, null, null)));

        await WithCacheAsync(cache =>
        {
            var t0 = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);

            // Steam: dated unlock, older dated unlock, undated unlock, locked row.
            cache.UpsertOwnedGames("steam-acct", [new OwnedGame(42, "Steam Game", 0, null)]);
            var defs = new List<AchievementDef>
            {
                new("a_new", "Newest", "", false, "", ""),
                new("a_old", "Oldest", "", false, "", ""),
                new("a_undated", "Undated", "", false, "", ""),
                new("a_locked", "Locked", "", false, "", ""),
            };
            var state = new Dictionary<string, PlayerAchievement>(StringComparer.OrdinalIgnoreCase)
            {
                ["a_new"] = new("a_new", true, t0.AddHours(3), null, null),
                ["a_old"] = new("a_old", true, t0.AddHours(-30), null, null),
                ["a_undated"] = new("a_undated", true, null, null, null),
                ["a_locked"] = new("a_locked", false, null, null, null),
            };
            var percents = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            {
                ["a_new"] = 12.5,
            };
            cache.SaveSnapshot("steam-acct",
                new GameAchievementSnapshot(42, defs, state, percents, t0));

            cache.UpsertXboxGames("xuid", [new XboxGame("title1", "Xbox Game", null, null, 1, 10, 100, 1000)]);
            var xstate = new XboxAchievementState("1", "scid", "achieved", t0.AddHours(2), null, null);
            cache.SaveXboxSnapshot("xuid", new XboxSnapshot("title1",
                [new XboxAchievementDef("1", "scid", "Xbox Ach", "", "", false, "", 100, 2.5)],
                new Dictionary<string, XboxAchievementState> { [xstate.Key] = xstate }, t0));

            cache.UpsertPsnGames("psn-acct", [new PsnGame("NPWR1_00", "trophy2", "PSN Game", null,
                "PS5", t0, 50, new PsnTrophyCounts(1, 0, 1, 0), new PsnTrophyCounts(2, 1, 1, 1))]);
            cache.SavePsnSnapshot("psn-acct", new PsnSnapshot("NPWR1_00",
                [new PsnTrophyDef(1, "gold", "PSN Trophy", "", "", false, null)],
                new Dictionary<int, PsnTrophyState> { [1] = new(1, true, t0.AddHours(1), 5.5, null) }, t0));

            // Newest first across platforms; undated and locked rows never appear.
            var all = cache.GetUnlockHistoryFeed("steam-acct", "xuid", "psn-acct", null, 10, 0);
            Equal(4, all.Count);
            Equal("Newest", all[0].Name);
            Equal("Xbox Ach", all[1].Name);
            Equal("PSN Trophy", all[2].Name);
            Equal("Oldest", all[3].Name);
            Equal("Steam", all[0].Platform);
            Equal("Steam Game", all[0].GameName);
            Equal(12.5, all[0].RarityPercent!.Value);
            Equal(t0.AddHours(3), all[0].UnlockedAt);
            Equal(100, all[1].Gamerscore!.Value);
            Equal("gold", all[2].TrophyTier);
            Equal(5.5, all[2].RarityPercent!.Value);

            // Paging via limit/offset for the "Show more" batches.
            var page = cache.GetUnlockHistoryFeed("steam-acct", "xuid", "psn-acct", null, 2, 2);
            Equal(2, page.Count);
            Equal("PSN Trophy", page[0].Name);
            Equal("Oldest", page[1].Name);

            // Account scoping: unrelated or absent accounts contribute nothing.
            Equal(0, cache.GetUnlockHistoryFeed("other", null, null, null, 10, 0).Count);
            Equal(1, cache.GetUnlockHistoryFeed(null, "xuid", null, null, 10, 0).Count);
            return Task.CompletedTask;
        });
    }

    // 0.48.8: an unlock whose DEFINITION is not cached must still appear in the history
    // feed. The player-state row is the authority for "this was earned"; the definition
    // only supplies display data, and it is legitimately absent for most of the Steam
    // library because the background walk stores player state without fetching a schema
    // (measured 27 July 2026: 1,873 of 3,656 dated Steam unlocks were being dropped, while
    // the monthly chart counted all of them). The same inner join also erased any unlock
    // whose definition a later complete snapshot pruned.
    //
    // Deliberate break for this check: restore either definition join in
    // CacheDb.GetUnlockHistoryFeed to an inner JOIN — the definition-less rows vanish and
    // the counts below fail.
    private static async Task CheckUnlockHistoryKeepsUndefinedRowsAsync()
    {
        // The Core naming rule, pinned independently of any database.
        Equal("RESCUE_ALL_HOSTAGES",
            UnlockHistoryFeed.FallbackName("Steam", "RESCUE_ALL_HOSTAGES"));
        Equal("Achievement 77", UnlockHistoryFeed.FallbackName("Xbox", "77"));
        Equal("Trophy 3", UnlockHistoryFeed.FallbackName("PlayStation", "3"));
        Equal("Unknown achievement", UnlockHistoryFeed.FallbackName("Steam", ""));

        await WithCacheAsync(cache =>
        {
            var t0 = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);

            // Steam: the background-walk shape — player state written with NO definitions
            // ever saved for the app (CacheDb.UpdatePlayerState, the LibrarySyncService path).
            cache.UpsertOwnedGames("steam-acct", [new OwnedGame(42, "Walked Game", 0, null)]);
            cache.UpdatePlayerState("steam-acct", 42, [
                new PlayerAchievement("KILL_ENEMY_LOW", true, t0.AddHours(3)),
            ]);

            var feed = cache.GetUnlockHistoryFeed("steam-acct", null, null, null, 10, 0);
            Equal(1, feed.Count);
            Equal("KILL_ENEMY_LOW", feed[0].Name);
            Equal("Walked Game", feed[0].GameName);
            // Rarity lives on the definition and must not be invented for a row without one.
            True(feed[0].RarityPercent is null);
            True(feed[0].Gamerscore is null);

            // A definition arriving later replaces the fallback with the real name, and the
            // unlock is not duplicated.
            cache.SaveSnapshot("steam-acct", new GameAchievementSnapshot(42,
                [new AchievementDef("KILL_ENEMY_LOW", "Kill Enemy Low", "", false, "", "")],
                new Dictionary<string, PlayerAchievement>(StringComparer.OrdinalIgnoreCase)
                {
                    ["KILL_ENEMY_LOW"] = new("KILL_ENEMY_LOW", true, t0.AddHours(3)),
                },
                new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
                t0));
            var healed = cache.GetUnlockHistoryFeed("steam-acct", null, null, null, 10, 0);
            Equal(1, healed.Count);
            Equal("Kill Enemy Low", healed[0].Name);

            // Xbox and PlayStation: the pruned-definition shape. Save a complete snapshot,
            // then save a complete snapshot that no longer contains that achievement — the
            // definition is deleted while the achieved player row survives (nothing in the
            // repo deletes player rows). The unlock must still be listed.
            cache.UpsertXboxGames("xuid",
                [new XboxGame("title1", "Xbox Game", null, null, 2, 10, 100, 1000)]);
            var gone = new XboxAchievementState("77", "scid", "achieved", t0.AddHours(2), null, null);
            var kept = new XboxAchievementState("78", "scid", "achieved", t0.AddHours(1), null, null);
            cache.SaveXboxSnapshot("xuid", new XboxSnapshot("title1",
                [new XboxAchievementDef("77", "scid", "Retired Ach", "", "", false, "", 100, 2.5),
                 new XboxAchievementDef("78", "scid", "Kept Ach", "", "", false, "", 50, 4.0)],
                new Dictionary<string, XboxAchievementState> { [gone.Key] = gone, [kept.Key] = kept },
                t0));
            cache.SaveXboxSnapshot("xuid", new XboxSnapshot("title1",
                [new XboxAchievementDef("78", "scid", "Kept Ach", "", "", false, "", 50, 4.0)],
                new Dictionary<string, XboxAchievementState> { [kept.Key] = kept }, t0));

            var xbox = cache.GetUnlockHistoryFeed(null, "xuid", null, null, 10, 0);
            Equal(2, xbox.Count);
            // 0.55.26: the complete save that pruned the definition RECORDED the removal with its
            // last name, so the history names the unlock; the api-key fallback remains for a
            // definition that was never cached at all (the Steam leg above).
            Equal("Retired Ach", xbox[0].Name);   // newest, definition pruned, name kept
            Equal("Kept Ach", xbox[1].Name);
            True(xbox[0].Gamerscore is null);

            cache.UpsertPsnGames("psn-acct", [new PsnGame("NPWR1_00", "trophy2", "PSN Game", null,
                "PS5", t0, 50, new PsnTrophyCounts(1, 0, 1, 0), new PsnTrophyCounts(2, 1, 1, 1))]);
            var earned = new Dictionary<int, PsnTrophyState>
            {
                [3] = new(3, true, t0.AddHours(1), 5.5, null),
            };
            cache.SavePsnSnapshot("psn-acct", new PsnSnapshot("NPWR1_00",
                [new PsnTrophyDef(3, "gold", "Retired Trophy", "", "", false, null)], earned, t0));
            cache.SavePsnSnapshot("psn-acct", new PsnSnapshot("NPWR1_00",
                [new PsnTrophyDef(4, "bronze", "Other Trophy", "", "", false, null)],
                new Dictionary<int, PsnTrophyState>(), t0));

            var psn = cache.GetUnlockHistoryFeed(null, null, "psn-acct", null, 10, 0);
            Equal(1, psn.Count);
            Equal("Retired Trophy", psn[0].Name);   // 0.55.26: the removal kept its name
            True(psn[0].TrophyTier is null);
            // PlayStation keeps rarity on the PLAYER row, so a definition-less trophy is still
            // rankable and must appear in Rarest — the one place that list changes. The rarest
            // list has no removal lookup, so there the fallback name still shows.
            var rarest = cache.GetRarestUnlocks(null, null, "psn-acct", 10);
            Equal(1, rarest.Count);
            Equal("Trophy 3", rarest[0].Name);
            Equal(5.5, rarest[0].RarityPercent!.Value);
            return Task.CompletedTask;
        });
    }

    // 0.48.9: the background walk stores the display names Steam already sends, and the
    // one-time catch-up that reaches the games no other rule would ever visit. Four legs,
    // each with its own break:
    //   (a) the parser keeps name/description from GetPlayerAchievements (they arrive because
    //       the request sends l=english) — break: stop reading "name";
    //   (b) FillMissingAchievementNames is FILL-ONLY — break: make the upsert overwrite
    //       unconditionally, which would blank a real schema's icons on the next walk;
    //   (c) LibrarySyncPlanner visits a names-less game once even when finished/unplayed —
    //       break: delete the NeedsNames clause;
    //   (d) the cache reports NeedsNames and stops once names exist — break: hardcode false.
    private static async Task CheckSteamWalkHarvestsNamesAsync()
    {
        // (c) The planner rule, pinned without a database. A 100%-completed, never-replayed
        // game is refused by every other rule — that is exactly the population holding the
        // missing names, so NeedsNames must override.
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var finished = new SteamGameSyncInfo(
            Unlocked: 10, Total: 10, SyncedAt: 1, AttemptedAt: 1,
            LastPlayed: 500, CheckedLastPlayed: 500);
        True(!LibrarySyncPlanner.ShouldSync(finished, now));
        True(LibrarySyncPlanner.ShouldSync(finished with { NeedsNames = true }, now));
        // ...but a game skipped for repeated failures stays skipped: the catch-up sits after
        // that gate deliberately.
        True(!LibrarySyncPlanner.ShouldSync(
            finished with { NeedsNames = true, Skipped = true }, now));

        // (a) The parser keeps the display strings the response already carries, cleans them
        // through the shared rule, and treats a blank one as "not said" rather than a name.
        using (var handler = new StatusJsonHandler(HttpStatusCode.OK, """
            {"playerstats":{"success":true,"achievements":[
              {"apiname":"KILL_ENEMY_LOW","achieved":1,"unlocktime":1700000000,
               "name":"Kill Enemy Low\n","description":"Kill an enemy."},
              {"apiname":"NO_NAME","achieved":0,"unlocktime":0,"name":"  "}
            ]}}
            """))
        {
            var client = new SteamWebApiClient(new HttpClient(handler), "key");
            var parsed = await client.GetPlayerAchievementsAsync("76561198000000001", 42);
            Equal(2, parsed.Count);
            // DisplayName.Clean strips the trailing newline Steam sometimes ships.
            Equal("Kill Enemy Low", parsed[0].DisplayName!);
            Equal("Kill an enemy.", parsed[0].Description!);
            True(parsed[1].DisplayName is null);
        }

        await WithCacheAsync(cache =>
        {
            var t0 = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
            cache.UpsertOwnedGames("steam-acct", [
                new OwnedGame(42, "Walked Game", 0, null),
                new OwnedGame(43, "Opened Game", 0, null),
            ]);

            // (d) A game with unlocks and no definitions is flagged for the catch-up.
            cache.UpdatePlayerState("steam-acct", 42, [
                new PlayerAchievement("KILL_ENEMY_LOW", true, t0, null, null,
                    "Kill Enemy Low", "Kill an enemy."),
            ]);
            True(cache.GetGameSyncInfo("steam-acct")[42].NeedsNames);

            // Storing the names clears the flag, so the catch-up is self-terminating and
            // never becomes a recurring cost.
            cache.FillMissingAchievementNames("steam-acct", 42, [
                new PlayerAchievement("KILL_ENEMY_LOW", true, t0, null, null,
                    "Kill Enemy Low", "Kill an enemy."),
            ]);
            True(!cache.GetGameSyncInfo("steam-acct")[42].NeedsNames);

            // The unlock now carries its real name instead of 0.48.8's api-name fallback.
            var feed = cache.GetUnlockHistoryFeed("steam-acct", null, null, null, 10, 0);
            Equal(1, feed.Count);
            Equal("Kill Enemy Low", feed[0].Name);

            // (b) FILL-ONLY. A real schema load carries icons; a later walk must never
            // replace its strings nor blank what it alone supplies (the 0.45.19 lesson).
            cache.SaveSnapshot("steam-acct", new GameAchievementSnapshot(43,
                [new AchievementDef("A_ONE", "Real Name", "Real description", false,
                    "http://icon", "http://icongray")],
                new Dictionary<string, PlayerAchievement>(StringComparer.OrdinalIgnoreCase)
                {
                    ["A_ONE"] = new("A_ONE", true, t0),
                },
                new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["A_ONE"] = 3.5 },
                t0));
            cache.FillMissingAchievementNames("steam-acct", 43, [
                new PlayerAchievement("A_ONE", true, t0, null, null, "Walk Name", "Walk description"),
            ]);

            var kept = cache.TryLoadSnapshot("steam-acct", 43)!;
            Equal(1, kept.Defs.Count);
            Equal("Real Name", kept.Defs[0].DisplayName);
            Equal("Real description", kept.Defs[0].Description);
            Equal("http://icon", kept.Defs[0].IconUrl);
            Equal("http://icongray", kept.Defs[0].IconGrayUrl);
            Equal(3.5, kept.GlobalPercent["A_ONE"]);

            // The fill is not a snapshot save: it must never prune another achievement.
            Equal(1, cache.TryLoadSnapshot("steam-acct", 42)!.Defs.Count);
            return Task.CompletedTask;
        });
    }

    // CR-12 foundation (0.48.10). THE POSITIVE ASSERTION THE REPO HAS NEVER HAD: a COMPLETE
    // snapshot must still prune definitions the service no longer returns.
    //
    // Why this exists before any CR-12 code changes. Every safeguard CR-12 proposes asserts that
    // data SURVIVES, which is the same direction as the bug — so a build with
    // CacheDb.cs's `if (snapshot.IsComplete)` changed to `if (false)`, i.e. pruning silently
    // disabled forever, passed every check in this suite. Only Steam had a prune assertion; Xbox
    // and PlayStation had none, and neither did the Xbox 360 legacy merge route, which is where
    // every stale-forever lock in that design review turned out to live. Landing this first means
    // the later CR-12 candidates cannot trade the bug for a permanent prune outage without the
    // suite noticing.
    //
    // Deliberate breaks, one at a time: change the Xbox definition DELETE gate to `if (false)`
    // (leg 1 + leg 2 fail together — expected, they share the route), then the PlayStation one
    // (leg 3). Both are the literal question the design review could not answer.
    private static async Task CheckCompleteSnapshotStillPrunesAsync()
    {
        await WithCacheAsync(async cache =>
        {
            var t0 = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);

            // Leg 1 — Xbox modern route. Two definitions cached, then a complete snapshot that
            // no longer carries the second: it must be gone.
            cache.UpsertXboxGames("xuid",
                [new XboxGame("title1", "Xbox Game", null, null, 1, 2, 100, 200)]);
            var keep = new XboxAchievementState("1", "scid", "achieved", t0, null, null);
            cache.SaveXboxSnapshot("xuid", new XboxSnapshot("title1",
                [new XboxAchievementDef("1", "scid", "Kept", "", "", false, "", 100, 2.5),
                 new XboxAchievementDef("2", "scid", "Retired", "", "", false, "", 100, 2.5)],
                new Dictionary<string, XboxAchievementState> { [keep.Key] = keep }, t0));
            Equal(2, cache.TryLoadXboxSnapshot("xuid", "title1")!.Defs.Count);

            cache.SaveXboxSnapshot("xuid", new XboxSnapshot("title1",
                [new XboxAchievementDef("1", "scid", "Kept", "", "", false, "", 100, 2.5)],
                new Dictionary<string, XboxAchievementState> { [keep.Key] = keep }, t0));
            var pruned = cache.TryLoadXboxSnapshot("xuid", "title1")!;
            Equal(1, pruned.Defs.Count);
            Equal("1", pruned.Defs[0].Id);

            // An INCOMPLETE snapshot must NOT prune — the safeguard's whole purpose, and the
            // other direction of the same gate.
            cache.SaveXboxSnapshot("xuid", new XboxSnapshot("title1",
                [new XboxAchievementDef("1", "scid", "Kept", "", "", false, "", 100, 2.5),
                 new XboxAchievementDef("3", "scid", "Extra", "", "", false, "", 100, 2.5)],
                new Dictionary<string, XboxAchievementState> { [keep.Key] = keep }, t0));
            Equal(2, cache.TryLoadXboxSnapshot("xuid", "title1")!.Defs.Count);
            cache.SaveXboxSnapshot("xuid", new XboxSnapshot("title1",
                [new XboxAchievementDef("1", "scid", "Kept", "", "", false, "", 100, 2.5)],
                new Dictionary<string, XboxAchievementState> { [keep.Key] = keep },
                t0, IsComplete: false));
            Equal(2, cache.TryLoadXboxSnapshot("xuid", "title1")!.Defs.Count);

            // Leg 2 — the Xbox 360 LEGACY MERGE route reaches the same prune. The modern
            // endpoint returns nothing, the legacy title list carries the full definitions, and
            // the x360 endpoint carries the earned records; the merged snapshot must still be
            // able to prune a definition the service dropped.
            using var handler = new Xbox360SequenceHandler();
            var client = new OpenXblClient(new HttpClient(handler), "key");
            var merged = await client.GetAchievementsAsync("xuid", "title2", expectedTotal: 2);
            True(merged.IsComplete);
            Equal(2, merged.Defs.Count);

            cache.UpsertXboxGames("xuid",
                [new XboxGame("title2", "X360 Game", null, null, 1, 2, 100, 200)]);
            cache.SaveXboxSnapshot("xuid", merged);
            Equal(2, cache.TryLoadXboxSnapshot("xuid", "title2")!.Defs.Count);

            var shrunk = new XboxAchievementState("10", "x360", "achieved", t0, null, null);
            cache.SaveXboxSnapshot("xuid", new XboxSnapshot("title2",
                [new XboxAchievementDef("10", "x360", "Kept 360", "", "", false, "", 100, null)],
                new Dictionary<string, XboxAchievementState> { [shrunk.Key] = shrunk }, t0));
            Equal(1, cache.TryLoadXboxSnapshot("xuid", "title2")!.Defs.Count);

            // Leg 3 — PlayStation.
            cache.UpsertPsnGames("psn-acct", [new PsnGame("NPWR1_00", "trophy2", "PSN Game", null,
                "PS5", t0, 50, new PsnTrophyCounts(1, 0, 1, 0), new PsnTrophyCounts(2, 1, 1, 1))]);
            cache.SavePsnSnapshot("psn-acct", new PsnSnapshot("NPWR1_00",
                [new PsnTrophyDef(1, "gold", "Kept", "", "", false, null),
                 new PsnTrophyDef(2, "bronze", "Retired", "", "", false, null)],
                new Dictionary<int, PsnTrophyState> { [1] = new(1, true, t0, 5.5, null) }, t0));
            Equal(2, cache.TryLoadPsnSnapshot("psn-acct", "NPWR1_00")!.Defs.Count);

            cache.SavePsnSnapshot("psn-acct", new PsnSnapshot("NPWR1_00",
                [new PsnTrophyDef(1, "gold", "Kept", "", "", false, null)],
                new Dictionary<int, PsnTrophyState> { [1] = new(1, true, t0, 5.5, null) }, t0));
            Equal(1, cache.TryLoadPsnSnapshot("psn-acct", "NPWR1_00")!.Defs.Count);

            // ...and the incomplete direction for PlayStation too.
            cache.SavePsnSnapshot("psn-acct", new PsnSnapshot("NPWR1_00",
                [new PsnTrophyDef(1, "gold", "Kept", "", "", false, null),
                 new PsnTrophyDef(3, "silver", "Extra", "", "", false, null)],
                new Dictionary<int, PsnTrophyState> { [1] = new(1, true, t0, 5.5, null) }, t0));
            Equal(2, cache.TryLoadPsnSnapshot("psn-acct", "NPWR1_00")!.Defs.Count);
            cache.SavePsnSnapshot("psn-acct", new PsnSnapshot("NPWR1_00",
                [new PsnTrophyDef(1, "gold", "Kept", "", "", false, null)],
                new Dictionary<int, PsnTrophyState> { [1] = new(1, true, t0, 5.5, null) },
                t0, IsComplete: false));
            Equal(2, cache.TryLoadPsnSnapshot("psn-acct", "NPWR1_00")!.Defs.Count);
        });
    }

    // CR-12 Xbox (0.48.11). A partial Xbox response must not authorise the definition prune,
    // and none of the guards may create a stale-forever lock. Six legs, each with its own break:
    //   (a) a row with no id makes the snapshot incomplete   — break: restore `if (id is null)`;
    //   (b) `"id": ""` does too — the shape that reported clean AND destroyed the cache
    //                                                        — break: weaken to `id is null`;
    //   (c) a row with an id but NO serviceConfigId is NOT a drop
    //                                                        — break: also drop on empty scid;
    //   (d) route selection is unchanged by (b)              — break: drop droppedEmptyId from
    //       the routeCount sum, and the empty-id title falls into the 3-request 360 fallback;
    //   (e) MergeLegacy does NOT AND the earned overlay's flag
    //                                                        — break: AND it, and a clean
    //       definitions walk stops pruning because the overlay had one bad row;
    //   (f) the earned-only x360 return is incomplete        — break: drop `with { IsComplete
    //       = false }`, and 48 cached definitions are deleted to leave the earned few.
    private static async Task CheckXboxPartialSnapshotsAsync()
    {
        const string clean = """
            {"achievements":[
              {"id":"1","serviceConfigId":"scid","name":"One","progressState":"Achieved"},
              {"id":"2","serviceConfigId":"scid","name":"Two","progressState":"NotStarted"}
            ]}
            """;

        // (a) An unreadable (absent) id marks the response incomplete.
        using (var h = new PathRoutedJsonHandler(_ => """
            {"achievements":[
              {"id":"1","serviceConfigId":"scid","name":"One","progressState":"Achieved"},
              {"serviceConfigId":"scid","name":"Nameless","progressState":"NotStarted"}
            ]}
            """))
        {
            var snap = await new OpenXblClient(new HttpClient(h), "key")
                .GetAchievementsAsync("xuid", "t1", expectedTotal: 1);
            Equal(1, snap.Defs.Count);
            True(!snap.IsComplete);
        }

        // (b) THE MUST-FIX: an empty-string id is not "present", it is unreadable. Before this,
        // FlexString returned "" and `id is null` accepted it, so the row landed under the
        // invented key "{scid}:" and the snapshot still reported COMPLETE — a clean-looking
        // response that authorised deleting the real definitions.
        using (var h = new PathRoutedJsonHandler(_ => """
            {"achievements":[
              {"id":"1","serviceConfigId":"scid","name":"One","progressState":"Achieved"},
              {"id":"","serviceConfigId":"scid","name":"Blank","progressState":"NotStarted"}
            ]}
            """))
        {
            // expectedTotal is 2 — one per row the service shipped — ON PURPOSE. With a lower
            // total the route test cannot notice the newly dropped row, and leg (d) below becomes
            // unfalsifiable: verified that at expectedTotal 1 the routing break passes silently.
            var snap = await new OpenXblClient(new HttpClient(h), "key")
                .GetAchievementsAsync("xuid", "t1", expectedTotal: 2);
            Equal(1, snap.Defs.Count);
            True(!snap.IsComplete);
            // (d) ...and route selection is UNCHANGED by that drop: still the modern route, a
            // single request, no /title/ and no /x360/ call. This is what stops a healthy title
            // from falling into the 3-request 360 fallback on every poll — and, because that
            // fallback hardcodes the "x360" SCID, from rewriting every one of its state keys.
            Equal(1, h.RequestCount);
            True(!h.Paths[0].Contains("/x360/", StringComparison.OrdinalIgnoreCase));
        }

        // (c) A row with a real id and NO serviceConfigId is normal (the legacy walk hardcodes
        // "x360"), so it must produce a definition and must NOT count as a drop.
        //
        // The request count is asserted deliberately. Without it this leg is UNFALSIFIABLE: if a
        // future edit dropped scid-less rows, the modern parse would return nothing, the client
        // would fall into the 360 fallback, and ParseLegacyTitleList — which never looks at scid
        // — would rebuild the same two definitions and report complete. The leg would pass while
        // the regression it exists to catch had shipped, silently costing two extra metered
        // requests per poll. Verified: with the drop injected, this leg goes red only because of
        // the count. Keep it.
        using (var h = new PathRoutedJsonHandler(_ => """
            {"achievements":[
              {"id":"1","name":"One","progressState":"Achieved"},
              {"id":"2","name":"Two","progressState":"NotStarted"}
            ]}
            """))
        {
            var snap = await new OpenXblClient(new HttpClient(h), "key")
                .GetAchievementsAsync("xuid", "t1", expectedTotal: 2);
            Equal(2, snap.Defs.Count);
            True(snap.IsComplete);
            Equal(1, h.RequestCount);
        }

        // A wholly clean response still reports complete — the positive direction, so a break
        // that marks everything incomplete cannot pass by simply never pruning.
        using (var h = new PathRoutedJsonHandler(_ => clean))
        {
            var snap = await new OpenXblClient(new HttpClient(h), "key")
                .GetAchievementsAsync("xuid", "t1", expectedTotal: 2);
            True(snap.IsComplete);
        }

        // (e) The earned overlay can only ADD definitions, so its own drop must NOT withhold the
        // prune. Definitions walk clean, x360 earned walk carries a blank id: still COMPLETE.
        using (var h = new PathRoutedJsonHandler(path =>
            path.Contains("/x360/", StringComparison.OrdinalIgnoreCase)
                ? """{"achievements":[{"id":"","name":"Bad","unlocked":true}]}"""
                : path.Contains("/title/", StringComparison.OrdinalIgnoreCase)
                    ? """
                      {"achievements":[
                        {"id":10,"name":"A","unlocked":false,"gamerscore":100},
                        {"id":11,"name":"B","unlocked":false,"gamerscore":100}
                      ]}
                      """
                    : """{"achievements":[]}"""))
        {
            var snap = await new OpenXblClient(new HttpClient(h), "key")
                .GetAchievementsAsync("xuid", "t360", expectedTotal: 2);
            Equal(2, snap.Defs.Count);
            True(snap.IsComplete);
        }

        // (f) When the definitions endpoint returns nothing, the x360 EARNED list is all that is
        // left — partial by the endpoint's identity — and must never authorise a prune.
        using (var h = new PathRoutedJsonHandler(path =>
            path.Contains("/x360/", StringComparison.OrdinalIgnoreCase)
                ? """{"achievements":[{"id":10,"name":"Earned","unlocked":true,"gamerscore":100}]}"""
                : """{"achievements":[]}"""))
        {
            var snap = await new OpenXblClient(new HttpClient(h), "key")
                .GetAchievementsAsync("xuid", "t360b", expectedTotal: 48);
            Equal(1, snap.Defs.Count);
            True(!snap.IsComplete);
        }
    }

    // CR-12 PlayStation (0.48.12). Five legs, each with its own break:
    //   (a) an unreadable trophyId is a DROP, not trophy 0    — break: make TryReadTrophyId
    //       presence-only, and the row impersonates the platinum;
    //   (b) trophy id 0 is VALID and must survive             — break: add a `> 0` test;
    //   (c) a walk shorter than its own declared total is incomplete
    //                                                          — break: drop the clause;
    //   (d) an ABSENT declared total reads permissive          — break: make it strict, and every
    //       total-less response becomes unprunable forever;
    //   (e) the declared-total test is walk-scoped, not per response
    //                                                          — break: compare per page, and any
    //       title with more than PageLimit trophies is incomplete forever.
    private static async Task CheckPsnPartialSnapshotsAsync()
    {
        // Sony ships numbers as JSON strings on this endpoint, so both forms must parse.
        const string cleanDefs = """
            {"totalItemCount":2,"trophies":[
              {"trophyId":0,"trophyType":"platinum","trophyName":"Plat"},
              {"trophyId":"1","trophyType":"gold","trophyName":"Gold"}
            ]}
            """;

        // (b) A clean response including trophy id 0 — Sony's platinum — is COMPLETE, and the
        // platinum survives as its own row. This leg is what stops anyone "tidying" the reader
        // into a `> 0` test.
        using (var h = new PathRoutedJsonHandler(_ => cleanDefs))
        {
            var snap = await new PsnClient(new HttpClient(h), new PsnAuthenticator("fake", new HttpClient(PsnAuthResponses()))).GetTrophiesAsync("NPWR1", "trophy2");
            True(snap.IsComplete);
            Equal(2, snap.Defs.Count);
            True(snap.Defs.Any(d => d.TrophyId == 0 && d.Type == "platinum"));
        }

        // (a) THE IRREVERSIBLE ONE. An unreadable id must be dropped, never fall through to 0:
        // trophy 0 is the platinum, nothing in the repo deletes player-trophy rows, and an
        // "earned": true row would have written a permanent false platinum unlock.
        using (var h = new PathRoutedJsonHandler(_ => """
            {"totalItemCount":2,"trophies":[
              {"trophyId":1,"trophyType":"gold","trophyName":"Gold"},
              {"trophyId":null,"trophyType":"platinum","trophyName":"Impostor","earned":true}
            ]}
            """))
        {
            var snap = await new PsnClient(new HttpClient(h), new PsnAuthenticator("fake", new HttpClient(PsnAuthResponses()))).GetTrophiesAsync("NPWR1", "trophy2");
            Equal(1, snap.Defs.Count);
            True(!snap.IsComplete);
            // The platinum was NOT impersonated: no definition and no state under id 0.
            True(!snap.Defs.Any(d => d.TrophyId == 0));
            True(!snap.PlayerState.ContainsKey(0));
        }

        // (c) A walk that parses fewer distinct ids than the response declared is incomplete,
        // even with no malformed row anywhere — the truncation shape that destroyed definitions.
        //
        // The second page must come back empty: FetchTrophyPagesAsync has NO short-page stop, so
        // a fixture that keeps serving the same page is re-read until offset reaches the declared
        // total (51 identical rows, first attempt at this leg). Ending the walk explicitly is
        // what makes the shortfall — 1 distinct id against a declared 51 — the thing under test.
        var truncatedPage = 0;
        using (var h = new PathRoutedJsonHandler(_ =>
            Interlocked.Increment(ref truncatedPage) == 1
                ? """
                  {"totalItemCount":51,"trophies":[
                    {"trophyId":1,"trophyType":"gold","trophyName":"Gold"}
                  ]}
                  """
                : """{"totalItemCount":51,"trophies":[]}"""))
        {
            var snap = await new PsnClient(new HttpClient(h), new PsnAuthenticator("fake", new HttpClient(PsnAuthResponses()))).GetTrophiesAsync("NPWR1", "trophy2");
            Equal(1, snap.Defs.Count);
            True(!snap.IsComplete);
        }

        // (d) An ABSENT declared total must read PERMISSIVE. FlexInt yields 0 for a missing
        // totalItemCount and the walk deliberately over-reads past the end, so treating "no
        // total" as a shortfall would make every total-less response unprunable forever.
        //
        // The second page is empty deliberately. With no declared total the walk's ONLY stop is
        // an empty page, so a fixture that keeps serving rows never terminates — this leg hung
        // the whole suite on its first attempt (the runner has no per-check timeout). That hang
        // is what surfaced the missing page cap now in FetchTrophyPagesAsync.
        var untotalledPage = 0;
        using (var h = new PathRoutedJsonHandler(_ =>
            Interlocked.Increment(ref untotalledPage) == 1
                ? """{"trophies":[{"trophyId":1,"trophyType":"gold","trophyName":"Gold"}]}"""
                : """{"trophies":[]}"""))
        {
            var snap = await new PsnClient(new HttpClient(h), new PsnAuthenticator("fake", new HttpClient(PsnAuthResponses()))).GetTrophiesAsync("NPWR1", "trophy2");
            Equal(1, snap.Defs.Count);
            True(snap.IsComplete);
        }

        // (e) The comparison is WALK-scoped. A first page that legitimately cannot meet the
        // declared total on its own must not read as incomplete once the walk finishes.
        var page = 0;
        using (var h = new PathRoutedJsonHandler(_ =>
            Interlocked.Increment(ref page) == 1
                ? """
                  {"totalItemCount":3,"trophies":[
                    {"trophyId":1,"trophyType":"gold","trophyName":"A"},
                    {"trophyId":2,"trophyType":"gold","trophyName":"B"}
                  ]}
                  """
                : """
                  {"totalItemCount":3,"trophies":[
                    {"trophyId":3,"trophyType":"gold","trophyName":"C"}
                  ]}
                  """))
        {
            var snap = await new PsnClient(new HttpClient(h), new PsnAuthenticator("fake", new HttpClient(PsnAuthResponses()))).GetTrophiesAsync("NPWR1", "trophy2");
            Equal(3, snap.Defs.Count);
            True(snap.IsComplete);
        }
    }

    // CR-12 consumers (0.48.13). Suppressing the prune is not enough on its own: the rest of the
    // app must also stop treating a knowingly-degraded save as a good one. Three legs, each with
    // its own break:
    //   (a) an incomplete snapshot does NOT advance the per-game freshness stamp, on either
    //       platform — break: restore `state_synced = $now` unconditionally;
    //   (b) it does not silence the stamp forever either — the next COMPLETE save advances it,
    //       so this is a trace, not a lock;
    //   (c) the owner-visible wording — break: change the string.
    // MF7 (the permanent ach_total gate) is pinned by the ShouldCorrect leg below: it is the one
    // path that lowers that column permanently, and 0.48.11's row-dropping newly enabled it.
    private static async Task CheckIncompleteSnapshotIsVisibleAsync()
    {
        // (c) Wording, pinned UI-free.
        Equal("", SnapshotStatusText.PartialNote(true));
        Equal(" (partial: some entries couldn't be read, so none were removed)",
            SnapshotStatusText.PartialNote(false));

        // MF7: a snapshot the app could not read in full must never reach the one path that
        // lowers ach_total permanently. ShouldCorrect itself is total-based, so the gate lives at
        // the call site — this pins the evidence rule it depends on, and that dropping a row
        // moves a snapshot ACROSS that gate (which is exactly why the caller must check
        // IsComplete first).
        var full = new XboxSnapshot("t", [
            new XboxAchievementDef("1", "s", "A", "", "", false, "", 500, null),
            new XboxAchievementDef("2", "s", "B", "", "", false, "", 500, null),
        ], new Dictionary<string, XboxAchievementState>
        {
            ["s:1"] = new("1", "s", "achieved", null, null, null),
            ["s:2"] = new("2", "s", "achieved", null, null, null),
        }, DateTimeOffset.UnixEpoch);
        // Two defs against a claimed three, all earned, full Gamerscore: correction fires.
        True(XboxCompletionCorrection.ShouldCorrect(full, 1000, 1000, 3));
        // The SAME title with one row dropped (worth 0 G) still satisfies it — proof that a
        // partial response can cross this gate, which is what the IsComplete check prevents.
        var dropped = new XboxSnapshot("t", [full.Defs[0]],
            new Dictionary<string, XboxAchievementState> { ["s:1"] = full.PlayerState["s:1"] },
            DateTimeOffset.UnixEpoch, IsComplete: false);
        True(XboxCompletionCorrection.ShouldCorrect(dropped, 500, 500, 2));
        True(!dropped.IsComplete);

        await WithCacheAsync(cache =>
        {
            var t0 = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);

            // (a) Xbox: a complete save stamps the freshness time; an incomplete one must not.
            cache.UpsertXboxGames("xuid",
                [new XboxGame("title1", "Xbox Game", null, null, 1, 2, 100, 200)]);
            var st = new XboxAchievementState("1", "scid", "achieved", t0, null, null);
            XboxSnapshot XboxSnap(bool complete) => new("title1",
                [new XboxAchievementDef("1", "scid", "One", "", "", false, "", 100, null)],
                new Dictionary<string, XboxAchievementState> { [st.Key] = st }, t0, complete);

            // The INCOMPLETE save runs FIRST, against a game that has never been stamped, so the
            // assertion is "still unstamped" rather than "unchanged". Comparing before/after two
            // saves cannot work here: both write DateTimeOffset.UtcNow to one-second resolution,
            // so they land on the same value and the check passes even with the guard removed —
            // verified, it did exactly that on the first attempt.
            True(cache.GetXboxLastSynced("xuid", "title1") is null);
            cache.SaveXboxSnapshot("xuid", XboxSnap(false));
            True(cache.GetXboxLastSynced("xuid", "title1") is null);

            // (b) ...and a COMPLETE save does stamp it: a trace, never a lock.
            cache.SaveXboxSnapshot("xuid", XboxSnap(true));
            True(cache.GetXboxLastSynced("xuid", "title1") is not null);

            // (a) PlayStation, same rule.
            cache.UpsertPsnGames("psn-acct", [new PsnGame("NPWR1_00", "trophy2", "PSN Game", null,
                "PS5", t0, 50, new PsnTrophyCounts(1, 0, 1, 0), new PsnTrophyCounts(1, 0, 1, 0))]);
            PsnSnapshot PsnSnap(bool complete) => new("NPWR1_00",
                [new PsnTrophyDef(1, "gold", "Kept", "", "", false, null)],
                new Dictionary<int, PsnTrophyState> { [1] = new(1, true, t0, 5.5, null) },
                t0, complete);

            True(cache.GetPsnLastSynced("psn-acct", "NPWR1_00") is null);
            cache.SavePsnSnapshot("psn-acct", PsnSnap(false));
            True(cache.GetPsnLastSynced("psn-acct", "NPWR1_00") is null);

            cache.SavePsnSnapshot("psn-acct", PsnSnap(true));
            True(cache.GetPsnLastSynced("psn-acct", "NPWR1_00") is not null);

            // An incomplete save still writes everything else — only the stamp and the prune are
            // withheld. The definition and the earned state must both be there.
            var loaded = cache.TryLoadPsnSnapshot("psn-acct", "NPWR1_00")!;
            Equal(1, loaded.Defs.Count);
            True(loaded.PlayerState[1].Earned);
            return Task.CompletedTask;
        });
    }

    // 0.48.14 (schema v9). The completeness flag must SURVIVE the cache round trip.
    //
    // This is the check that would have caught the hole in 0.48.13. Until v9 the flag lived only
    // on the in-memory snapshot: TryLoadXboxSnapshot/TryLoadPsnSnapshot constructed their result
    // WITHOUT the argument, so it inherited the record default `true` and every cache-loaded
    // snapshot claimed to be readable in full. Both guards built on the flag were therefore
    // inert on that path — the owner's "(partial …)" note never rendered, and
    // TryCorrectInflatedTotal's `if (!snapshot.IsComplete) return;` never fired. Both LOOKED
    // correct in review and in the 0.48.13 checks, because those only ever tested a snapshot
    // held in memory.
    //
    // Deliberate break: drop the completeness argument from either TryLoad*Snapshot call, i.e.
    // restore `new XboxSnapshot(titleId, defs, state, DateTimeOffset.MinValue)`.
    private static async Task CheckSnapshotCompletenessSurvivesTheCacheAsync()
    {
        await WithCacheAsync(cache =>
        {
            var t0 = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);

            cache.UpsertXboxGames("xuid",
                [new XboxGame("title1", "Xbox Game", null, null, 1, 2, 100, 200)]);
            var st = new XboxAchievementState("1", "scid", "achieved", t0, null, null);
            XboxSnapshot XboxSnap(bool complete) => new("title1",
                [new XboxAchievementDef("1", "scid", "One", "", "", false, "", 100, null)],
                new Dictionary<string, XboxAchievementState> { [st.Key] = st }, t0, complete);

            // A complete save round-trips as complete...
            cache.SaveXboxSnapshot("xuid", XboxSnap(true));
            True(cache.TryLoadXboxSnapshot("xuid", "title1")!.IsComplete);
            Equal("", SnapshotStatusText.PartialNote(
                cache.TryLoadXboxSnapshot("xuid", "title1")!.IsComplete));

            // ...and an INCOMPLETE save round-trips as incomplete, which is the whole point:
            // the owner's trace must survive a restart, not just the fetch that produced it.
            cache.SaveXboxSnapshot("xuid", XboxSnap(false));
            var reloaded = cache.TryLoadXboxSnapshot("xuid", "title1")!;
            True(!reloaded.IsComplete);
            Equal(" (partial: some entries couldn't be read, so none were removed)",
                SnapshotStatusText.PartialNote(reloaded.IsComplete));

            // ...and it clears again on the next clean save: a trace, never a lock.
            cache.SaveXboxSnapshot("xuid", XboxSnap(true));
            True(cache.TryLoadXboxSnapshot("xuid", "title1")!.IsComplete);

            // PlayStation, same rule.
            cache.UpsertPsnGames("psn-acct", [new PsnGame("NPWR1_00", "trophy2", "PSN Game", null,
                "PS5", t0, 50, new PsnTrophyCounts(1, 0, 1, 0), new PsnTrophyCounts(1, 0, 1, 0))]);
            PsnSnapshot PsnSnap(bool complete) => new("NPWR1_00",
                [new PsnTrophyDef(1, "gold", "Kept", "", "", false, null)],
                new Dictionary<int, PsnTrophyState> { [1] = new(1, true, t0, 5.5, null) },
                t0, complete);

            cache.SavePsnSnapshot("psn-acct", PsnSnap(false));
            True(!cache.TryLoadPsnSnapshot("psn-acct", "NPWR1_00")!.IsComplete);
            cache.SavePsnSnapshot("psn-acct", PsnSnap(true));
            True(cache.TryLoadPsnSnapshot("psn-acct", "NPWR1_00")!.IsComplete);

            // A title with no games row at all must read COMPLETE, not incomplete — otherwise
            // every unknown title would show the partial note (cry wolf, and the migration
            // backfills to 1 for exactly this reason).
            True(cache.TryLoadXboxSnapshot("xuid", "never-seen") is null
                 || cache.TryLoadXboxSnapshot("xuid", "never-seen")!.IsComplete);

            // 0.48.15 — the celebration refuses while the definitions are known-degraded.
            // An adversarial review constructed THREE reachable false 100% celebrations from
            // CR-12's conditional prune, and every one required the last save to be incomplete,
            // so this single flag closes all three. Deliberate break: drop the
            // `definitionsComplete &&` term from XboxUnlockCompletion.Completes.
            //
            // The arithmetic is deliberately set to FIRE on its own — 1 of 1 unlocked against a
            // known total of 1 — so the only thing suppressing it is the flag. Without that the
            // leg would pass for the wrong reason.
            cache.SaveXboxSnapshot("xuid", XboxSnap(false));
            True(!cache.AreXboxDefsComplete("xuid", "title1"));
            Equal(1, cache.CountXboxUnlockedIncluding("xuid", "title1", "1"));
            True(!XboxUnlockCompletion.Completes(
                cache.CountXboxUnlockedIncluding("xuid", "title1", "1"),
                1,
                cache.AreXboxDefsComplete("xuid", "title1")));

            // ...and it celebrates again once a clean response clears the flag: suppression,
            // not a permanent lock.
            cache.SaveXboxSnapshot("xuid", XboxSnap(true));
            True(cache.AreXboxDefsComplete("xuid", "title1"));
            True(XboxUnlockCompletion.Completes(
                cache.CountXboxUnlockedIncluding("xuid", "title1", "1"),
                1,
                cache.AreXboxDefsComplete("xuid", "title1")));
            return Task.CompletedTask;
        });
    }

    // ── CR-13 (0.48.16): an Xbox total the app could not read in full is a LOWER BOUND ──
    //
    // Context that must not be lost. SaveXboxSnapshot authors ach_total from the count it could
    // PARSE, so a degraded response can establish a short total and the row then reads 30 / 30
    // when 31 exist. The obvious fix — withhold the write unless the response was read in full —
    // was designed, chosen by two judges, and then REFUTED (28 July 2026): ach_total is also
    // expectedTotal, and looksTruncated's only ach_total-fed test is dead at 0, so withholding
    // the raise disarms the app's sole truncation detector and lets the NEXT clean-but-short
    // response author the total from itself and seal. These checks therefore pin the honest half
    // — the row stops CLAIMING what the number cannot support — plus the write's provenance, and
    // one of them (the 360-fallback leg) exists specifically to redden if anyone builds the
    // refuted gate later.
    //
    // Deliberate break: drop the `DefinitionsComplete` term from XboxAchievementTotal.
    // ProvesCompletion, i.e. restore `total > 0 && unlocked == total`.
    private static async Task CheckPartialXboxTotalIsALowerBoundAsync()
    {
        // Pure rules first, UI-free.
        Equal("30 / 30", XboxAchievementTotal.CountText(30, 30, true));
        Equal("30 / 30+", XboxAchievementTotal.CountText(30, 30, false));
        Equal("5", XboxAchievementTotal.CountText(5, 0, false));
        True(XboxAchievementTotal.ProvesCompletion(30, 30, true));
        True(!XboxAchievementTotal.ProvesCompletion(30, 30, false));
        True(!XboxAchievementTotal.ProvesCompletion(29, 30, true));

        await WithCacheAsync(cache =>
        {
            var t0 = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
            // 31 achievements, not 2: the defect is an off-by-one against the shipped count, so a
            // fixture must be large enough for "one short" to be distinguishable from "empty".
            XboxSnapshot Snap(string title, int defs, int achieved, bool complete)
            {
                var list = new List<XboxAchievementDef>();
                var state = new Dictionary<string, XboxAchievementState>();
                for (var i = 1; i <= defs; i++)
                {
                    list.Add(new XboxAchievementDef(i.ToString(), "scid", $"A{i}", "", "", false, "", 10, null));
                    state[$"scid:{i}"] = new XboxAchievementState(
                        i.ToString(), "scid", i <= achieved ? "achieved" : "notStarted", t0, null, null);
                }
                return new XboxSnapshot(title, list, state, t0, complete);
            }

            XboxGameItemViewModel Row(string title) =>
                new(cache.GetXboxGames("xuid").Single(g => g.TitleId == title));

            // POSITIVE FIRST: a clean response authors the total, marks complete, and the row
            // renders and badges exactly as it always has. Without this leg a "fix" that simply
            // never authors, or never badges, would pass.
            cache.UpsertXboxGames("xuid", [new XboxGame("clean", "Clean", null, null, 0, 0, 0, 0)]);
            cache.SaveXboxSnapshot("xuid", Snap("clean", 31, 31, complete: true));
            Equal(31, cache.GetXboxAchTotal("xuid", "clean"));
            True(Row("clean").DefinitionsComplete);
            Equal("🏆 31 / 31", Row("clean").AchievementText);
            True(Row("clean").IsCompleted);
            Equal(2, Row("clean").CompletionSortBucket);

            // DEGRADED: the count SURVIVES (owner preference — show the data, marked), but it is
            // presented as a floor and proves no completion. 30 of a real 31 read as achieved,
            // which is precisely the arithmetic that used to fire a false 100%.
            cache.UpsertXboxGames("xuid", [new XboxGame("part", "Partial", null, null, 0, 0, 0, 0)]);
            cache.SaveXboxSnapshot("xuid", Snap("part", 30, 30, complete: false));
            Equal(30, cache.GetXboxAchTotal("xuid", "part"));
            True(!Row("part").DefinitionsComplete);
            Equal("🏆 30 / 30+", Row("part").AchievementText);
            True(!Row("part").IsCompleted);
            Equal(0, Row("part").CompletionSortBucket);
            True(Row("part").ToolTipText.Contains(
                XboxAchievementTotal.PartialTotalNote, StringComparison.Ordinal));

            // RECOVERY: a trace, never a lock — the next clean save restores the claim.
            cache.SaveXboxSnapshot("xuid", Snap("part", 31, 31, complete: true));
            True(Row("part").DefinitionsComplete);
            True(Row("part").IsCompleted);

            // NULL LEG: a row from title history that has never been snapshot-saved reads
            // COMPLETE. UpsertXboxGames' INSERT never names defs_complete, so this is the normal
            // state of most of the library; reading NULL as degraded would mark all of it.
            cache.UpsertXboxGames("xuid", [new XboxGame("fresh", "Fresh", null, null, 5, 5, 0, 0)]);
            True(Row("fresh").DefinitionsComplete);
            Equal("🏆 5 / 5", Row("fresh").AchievementText);
            True(Row("fresh").IsCompleted);
            return Task.CompletedTask;
        });
    }

    // CR-13: the Gamerscore route to a completion badge, closed at the row.
    //
    // XboxGamerscoreRepairPlanner.PlanRaise sums Gamerscore over the snapshot's definitions
    // ALONE, so a degraded list whose unread row is worth 0 G computes earned == total and the
    // app raises the row to fully-earned from a response it admits it could not read. That lands
    // on IsCompleted's SECOND clause, which needs no achievement total at all. Pinned here rather
    // than at XboxViewModel.TryRepairGamerscore because that method is private and reachable only
    // through Configure — which builds a real OpenXblClient over the shared HttpClient and would
    // put live network traffic inside a runner that has no per-check timeout. The outcome is what
    // matters and it is public.
    //
    // Deliberate break: drop the `DefinitionsComplete &&` term from IsCompleted's second clause.
    private static Task CheckGamerscoreCompleteRowWithUnreadDefinitionsClaimsNothingAsync()
    {
        var game = new XboxGame("t", "G", null, null, 25, 0, 500, 500);
        True(new XboxGameItemViewModel(game).IsCompleted);          // positive: unchanged today
        True(!new XboxGameItemViewModel(game with { DefsComplete = false }).IsCompleted);
        return Task.CompletedTask;
    }

    // CR-13: "we could not read the list" must never be mistaken for "there is no list".
    //
    // HasNoAchievements drives a 40% opacity trigger, the "only games with achievements" filter
    // and last place in the default sort — so an ungated version would make a degraded title
    // DISAPPEAR from the owner's library, which is the opposite of the stated preference (show
    // the data, honestly marked).
    //
    // Deliberate break: drop the `DefinitionsComplete &&` term from HasNoAchievements.
    private static Task CheckDegradedXboxRowIsNotTreatedAsHavingNoAchievementsAsync()
    {
        var game = new XboxGame("t", "G", null, null, 0, 0, 0, 0);
        True(new XboxGameItemViewModel(game).HasNoAchievements);     // positive: apps/demos still hide
        True(!new XboxGameItemViewModel(game with { DefsComplete = false }).HasNoAchievements);
        return Task.CompletedTask;
    }

    // CR-13: Stats counts a title as 100% only when its definitions were read in full.
    //
    // The Xbox leg uses `ach_unlocked >= ach_total` where the row uses `==`, so without this the
    // two surfaces contradict each other on screen. Only the CLAIM is withheld: the title keeps
    // contributing to the game count, both sums and its Gamerscore.
    //
    // Deliberate break 1: change the new clause to `AND 1 = 1` — the degraded leg reddens.
    // Deliberate break 2 (inject SEPARATELY): change it to `AND defs_complete = 1` — the NULL leg
    // reddens, proving the permissive-NULL semantics are pinned rather than merely commented.
    private static async Task CheckXboxStatsWithholdsUnprovenCompletionsAsync()
    {
        await WithCacheAsync(cache =>
        {
            var t0 = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
            var defs = new List<XboxAchievementDef>
                { new("1", "scid", "One", "", "", false, "", 50, null) };
            var state = new Dictionary<string, XboxAchievementState>
                { ["scid:1"] = new("1", "scid", "achieved", t0, null, null) };
            XboxSnapshot Snap(bool complete) => new("t1", defs, state, t0, complete);

            cache.UpsertXboxGames("xuid", [new XboxGame("t1", "One", null, null, 1, 1, 50, 50)]);

            // POSITIVE: read in full, so the claim stands.
            cache.SaveXboxSnapshot("xuid", Snap(true));
            var stats = cache.GetPlatformStats(null, "xuid", null).Single(s => s.Platform == "Xbox");
            Equal(1, stats.Completed100);
            Equal(1, stats.GamesWithAchievements);
            Equal(50L, stats.GamerscoreEarned);

            // DEGRADED: the claim is withheld — and NOTHING ELSE is. The title must not vanish
            // from the aggregates, which is the point of withholding only this one column.
            cache.SaveXboxSnapshot("xuid", Snap(false));
            var degraded = cache.GetPlatformStats(null, "xuid", null).Single(s => s.Platform == "Xbox");
            Equal(0, degraded.Completed100);
            Equal(1, degraded.GamesWithAchievements);
            Equal(stats.Unlocked, degraded.Unlocked);
            Equal(stats.Total, degraded.Total);
            Equal(stats.GamerscoreEarned, degraded.GamerscoreEarned);

            // RECOVERY.
            cache.SaveXboxSnapshot("xuid", Snap(true));
            Equal(1, cache.GetPlatformStats(null, "xuid", null)
                .Single(s => s.Platform == "Xbox").Completed100);

            // NULL LEG: never snapshot-saved, so defs_complete is NULL and must still count.
            cache.UpsertXboxGames("xuid", [new XboxGame("t2", "Two", null, null, 5, 5, 0, 0)]);
            Equal(2, cache.GetPlatformStats(null, "xuid", null)
                .Single(s => s.Platform == "Xbox").Completed100);
            return Task.CompletedTask;
        });
    }

    // CR-13: the total counts the definitions actually STORED, not the rows parsed.
    //
    // snapshot.Defs is a List with an unconditional Add, while the defs table's PRIMARY KEY
    // collapses duplicate (achievement_id, scid) pairs — and there are three ways to get
    // duplicates (no cross-page dedupe in GetPagedAsync; MergeLegacy builds `known` once BEFORE
    // its append loop; both parsers key only `state`). An INFLATED total is the one shape that
    // provably harms routing: it becomes expectedTotal, pins looksTruncated true forever and
    // flips a healthy modern title onto the 3-request 360 fallback, whose parser hardcodes the
    // "x360" SCID and rewrites every state key.
    //
    // Deliberate break: revert the complete branch of the ach_total assignment to `$total`.
    // The duplicate leg goes red with "Expected '3', got '4'".
    private static async Task CheckXboxTotalCountsStoredDefinitionsAsync()
    {
        await WithCacheAsync(cache =>
        {
            var t0 = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
            XboxAchievementDef Def(string id) => new(id, "scid", $"A{id}", "", "", false, "", 10, null);

            // Four parsed rows, three DISTINCT: the same (id, scid) shipped twice.
            cache.UpsertXboxGames("xuid", [new XboxGame("dup", "Dup", null, null, 0, 0, 0, 0)]);
            cache.SaveXboxSnapshot("xuid", new XboxSnapshot("dup",
                [Def("1"), Def("2"), Def("3"), Def("2")],
                new Dictionary<string, XboxAchievementState>(), t0, true));
            Equal(3, cache.GetXboxAchTotal("xuid", "dup"));

            // POSITIVE: four distinct rows still author four.
            cache.UpsertXboxGames("xuid", [new XboxGame("ok", "Ok", null, null, 0, 0, 0, 0)]);
            cache.SaveXboxSnapshot("xuid", new XboxSnapshot("ok",
                [Def("1"), Def("2"), Def("3"), Def("4")],
                new Dictionary<string, XboxAchievementState>(), t0, true));
            Equal(4, cache.GetXboxAchTotal("xuid", "ok"));

            // ARMING PRESERVED. This leg exists to stop a future editor "finishing the job" by
            // gating the write on completeness: an INCOMPLETE save must STILL raise the column,
            // because ach_total is the truncation hint and the detector is dead at 0.
            cache.UpsertXboxGames("xuid", [new XboxGame("arm", "Arm", null, null, 0, 0, 0, 0)]);
            Equal(0, cache.GetXboxAchTotal("xuid", "arm"));
            cache.SaveXboxSnapshot("xuid", new XboxSnapshot("arm",
                [Def("1"), Def("2"), Def("3")],
                new Dictionary<string, XboxAchievementState>(), t0, false));
            Equal(3, cache.GetXboxAchTotal("xuid", "arm"));

            // NO-SHRINK: a larger known total from title history survives a smaller clean save.
            cache.UpsertXboxGames("xuid", [new XboxGame("ok", "Ok", null, null, 0, 40, 0, 0)]);
            cache.SaveXboxSnapshot("xuid", new XboxSnapshot("ok",
                [Def("1"), Def("2"), Def("3"), Def("4")],
                new Dictionary<string, XboxAchievementState>(), t0, true));
            Equal(40, cache.GetXboxAchTotal("xuid", "ok"));
            return Task.CompletedTask;
        });
    }

    // CR-13, THE MOST IMPORTANT CHECK IN THIS SET: a title whose total came from a PARTIAL
    // response must still be able to reach the Xbox 360 fallback.
    //
    // This is the property nobody knew ach_total had. GetXboxAchTotal is documented as "the
    // truncation hint"; it feeds expectedTotal, and looksTruncated is
    // `routeCount == 0 || (expectedTotal > 0 && routeCount < expectedTotal)`. At expectedTotal 0
    // that second disjunct is DEAD — the app performs no truncation check at all — so the short
    // write, wrong as it is, is the floor that ARMS the detector. This check fails loudly if
    // anyone builds the refuted "gate the write on $complete" design.
    //
    // The total is asserted BEFORE the route on purpose: under the break the total assertion
    // throws, and Program.Equal aborts the check at its first failure, so route legs placed
    // before it would never run.
    //
    // Deliberate break: gate the ach_total write on `$complete` (freeze on an incomplete save).
    // GetXboxAchTotal returns 0, looksTruncated stays false, the fallback never engages, and the
    // total, request-count and path assertions all redden.
    private static async Task CheckPartialTotalStillArmsThe360FallbackAsync()
    {
        await WithCacheAsync(async cache =>
        {
            var t0 = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
            // Title history reported no achievement count at all — the population that makes the
            // detector's arming load-bearing (199 such rows in the owner's live library,
            // measured 28 July 2026).
            cache.UpsertXboxGames("xuid", [new XboxGame("t360", "Legacy", null, null, 0, 0, 0, 0)]);
            Equal(0, cache.GetXboxAchTotal("xuid", "t360"));

            cache.SaveXboxSnapshot("xuid", new XboxSnapshot("t360",
                [new XboxAchievementDef("1", "scid", "A", "", "", false, "", 10, null),
                 new XboxAchievementDef("2", "scid", "B", "", "", false, "", 10, null),
                 new XboxAchievementDef("3", "scid", "C", "", "", false, "", 10, null)],
                new Dictionary<string, XboxAchievementState>(), t0, false));

            // ARMED: the partial total was recorded, so the detector has something to compare.
            Equal(3, cache.GetXboxAchTotal("xuid", "t360"));

            // Now a shorter modern response. Because expectedTotal is 3 and only 2 rows come
            // back, looksTruncated fires and the 360 fallback engages — three requests, and the
            // x360 earned path among them.
            using var h = new PathRoutedJsonHandler(path =>
                path.Contains("/x360/", StringComparison.OrdinalIgnoreCase)
                    ? """{"achievements":[{"id":10,"name":"Earned","unlocked":true,"gamerscore":10}]}"""
                    : path.Contains("/title/", StringComparison.OrdinalIgnoreCase)
                        ? """{"achievements":[{"id":10,"name":"A","unlocked":false,"gamerscore":10}]}"""
                        : """{"achievements":[{"id":"1","name":"A"},{"id":"2","name":"B"}]}""");

            await new OpenXblClient(new HttpClient(h), "key").GetAchievementsAsync(
                "xuid", "t360", expectedTotal: cache.GetXboxAchTotal("xuid", "t360"));

            Equal(3, h.RequestCount);
            True(h.Paths.Any(p => p.Contains("/x360/", StringComparison.OrdinalIgnoreCase)));
        });
    }

    // CR-13: the parser's completeness verdict must reach the library row an owner looks at.
    //
    // Every other check here hand-builds a snapshot with IsComplete set explicitly, so none of
    // them connects the production input (`dropped == 0` inside the parsers) to the rendered row.
    // A regression that made the parser report clean unconditionally — the 0.48.11 shape — would
    // leave all of them green.
    //
    // Deliberate break: remove the `dropped++` from ParseModernAchievements.
    private static async Task CheckParserCompletenessReachesTheRowAsync()
    {
        await WithCacheAsync(async cache =>
        {
            const string degraded = """
                {"achievements":[
                  {"id":"1","name":"A","progressState":"Achieved"},
                  {"id":"2","name":"B","progressState":"Achieved"},
                  {"id":"3","name":"C","progressState":"Achieved"},
                  {"id":"","name":"Unreadable","progressState":"NotStarted"}
                ]}
                """;
            const string clean = """
                {"achievements":[
                  {"id":"1","name":"A","progressState":"Achieved"},
                  {"id":"2","name":"B","progressState":"Achieved"},
                  {"id":"3","name":"C","progressState":"Achieved"},
                  {"id":"4","name":"D","progressState":"Achieved"}
                ]}
                """;

            cache.UpsertXboxGames("xuid", [new XboxGame("t", "Game", null, null, 0, 0, 0, 0)]);

            using (var h = new PathRoutedJsonHandler(_ => degraded))
            {
                var snap = await new OpenXblClient(new HttpClient(h), "key")
                    .GetAchievementsAsync("xuid", "t", expectedTotal: 4);
                True(!snap.IsComplete);
                // MF3 route preservation, re-asserted because this fix touches the row that
                // consumes the flag: the dropped empty-id row is added back for route selection,
                // so a healthy modern title stays on the single-request modern route.
                Equal(1, h.RequestCount);
                True(!h.Paths[0].Contains("/x360/", StringComparison.OrdinalIgnoreCase));

                cache.SaveXboxSnapshot("xuid", snap);
                var row = new XboxGameItemViewModel(cache.GetXboxGames("xuid").Single());
                True(!row.DefinitionsComplete);
                Equal("🏆 3 / 3+", row.AchievementText);
                True(!row.IsCompleted);
            }

            // POSITIVE counterpart: clean in, clean out, no marker.
            using (var h = new PathRoutedJsonHandler(_ => clean))
            {
                var snap = await new OpenXblClient(new HttpClient(h), "key")
                    .GetAchievementsAsync("xuid", "t", expectedTotal: 4);
                True(snap.IsComplete);
                cache.SaveXboxSnapshot("xuid", snap);
                var row = new XboxGameItemViewModel(cache.GetXboxGames("xuid").Single());
                True(row.DefinitionsComplete);
                Equal("🏆 4 / 4", row.AchievementText);
                True(row.IsCompleted);
            }
        });
    }

    // 0.45.9 (User Request: stats/overview tab): the Stats tab's cache-only
    // aggregates — per-platform totals with 100%'d counts, Gamerscore and trophy-tier
    // sums, the rarest-unlocks ordering (rarity ascending, unknown rarity excluded,
    // undated allowed), monthly unlock grouping, and the UI-free month-fill and
    // completion-text rules.
    private static async Task CheckStatsOverviewAsync()
    {
        // 0.54.28 split the old "2 / 3 (66.7%)" string: the counts stand alone and the
        // percentage has its own column, to two decimals.
        Equal("2 / 3", StatsOverview.UnlockedText(2, 3));
        Equal("66.67%", StatsOverview.CompletionPercentText(2, 3));
        Equal("-", StatsOverview.UnlockedText(0, 0));
        Equal("", StatsOverview.CompletionPercentText(0, 0));

        // Gap-filling: a continuous run ending at "now", zero-counted where silent,
        // with the per-platform split preserved for the stacked bars.
        var now = new DateTimeOffset(2024, 1, 15, 12, 0, 0, TimeSpan.Zero);
        var filled = StatsOverview.FillMonths(
            [new MonthlyUnlocks(2023, 11, 2, 1, 0), new MonthlyUnlocks(2023, 12, 0, 0, 1)], now, 3);
        Equal(3, filled.Count);
        Equal(3, filled[0].Count);
        Equal(2, filled[0].Steam);
        Equal(1, filled[0].Xbox);
        Equal(1, filled[1].Count);
        Equal(0, filled[2].Count);
        Equal(2024, filled[2].Year);
        Equal(1, filled[2].Month);

        await WithCacheAsync(cache =>
        {
            var t0 = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);

            // Steam: game 42 half done (1/2, one dated + one locked), game 43 complete.
            cache.UpsertOwnedGames("steam-acct",
                [new OwnedGame(42, "Steam Game", 0, null), new OwnedGame(43, "Done Game", 0, null)]);
            cache.SaveSnapshot("steam-acct", new GameAchievementSnapshot(42,
                [new AchievementDef("a_new", "Newest", "", false, "", ""),
                 new AchievementDef("a_locked", "Locked", "", false, "", "")],
                new Dictionary<string, PlayerAchievement>(StringComparer.OrdinalIgnoreCase),
                new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["a_new"] = 12.5 },
                t0));
            cache.UpdatePlayerState("steam-acct", 42,
                [new PlayerAchievement("a_new", true, t0.AddHours(3), null, null),
                 new PlayerAchievement("a_locked", false, null, null, null)]);
            cache.UpdatePlayerState("steam-acct", 43,
                [new PlayerAchievement("done_one", true, t0.AddHours(4), null, null)]);

            // Xbox: one complete game; the achieved row is deliberately UNDATED but
            // carries the lowest rarity — it must lead the rarest list and stay out
            // of the monthly counts.
            cache.UpsertXboxGames("xuid", [new XboxGame("title1", "Xbox Game", null, null, 1, 1, 100, 100)]);
            var xstate = new XboxAchievementState("1", "scid", "achieved", null, null, null);
            cache.SaveXboxSnapshot("xuid", new XboxSnapshot("title1",
                [new XboxAchievementDef("1", "scid", "Xbox Ach", "", "", false, "", 100, 2.5)],
                new Dictionary<string, XboxAchievementState> { [xstate.Key] = xstate }, t0));

            // PlayStation: 2 of 5 trophies earned (progress 50), one earned the next month.
            cache.UpsertPsnGames("psn-acct", [new PsnGame("NPWR1_00", "trophy2", "PSN Game", null,
                "PS5", t0, 50, new PsnTrophyCounts(1, 0, 1, 0), new PsnTrophyCounts(2, 1, 1, 1))]);
            cache.SavePsnSnapshot("psn-acct", new PsnSnapshot("NPWR1_00",
                [new PsnTrophyDef(1, "gold", "PSN Trophy", "", "", false, null)],
                new Dictionary<int, PsnTrophyState> { [1] = new(1, true, t0.AddDays(40), 5.5, null) }, t0));

            // RPCS3 (0.55.23): one set, 1 of 3 earned, the bronze dated in t0's month. The
            // profile is its account key; the files are the truth, so the counts come straight
            // from the saved set.
            const string rpcs3 = "00000001";
            cache.SaveRpcs3Set(rpcs3, new AchievementTracker.Core.Rpcs3.Rpcs3TrophySet(
                "NPWR00501_00", "Wolverine Trophies", "d", "01.00", "",
                [new AchievementTracker.Core.Rpcs3.Rpcs3TrophyDef(0, "platinum", "Platinum", "", false, null),
                 new AchievementTracker.Core.Rpcs3.Rpcs3TrophyDef(1, "bronze", "First blood", "", false, null),
                 new AchievementTracker.Core.Rpcs3.Rpcs3TrophyDef(2, "gold", "Gold one", "", false, null)],
                [],
                new Dictionary<int, AchievementTracker.Core.Rpcs3.Rpcs3TrophyState>
                {
                    [1] = new(1, true, t0.AddHours(5)),
                },
                t0));

            var stats = cache.GetPlatformStats("steam-acct", "xuid", "psn-acct", rpcs3);
            Equal(4, stats.Count);
            Equal("Steam", stats[0].Platform);
            Equal(2, stats[0].GamesWithAchievements);
            Equal(2, stats[0].Unlocked);
            Equal(3, stats[0].Total);
            Equal(1, stats[0].Completed100);
            True(stats[0].GamerscoreEarned is null);
            Equal("Xbox", stats[1].Platform);
            Equal(1, stats[1].GamesWithAchievements);
            Equal(1, stats[1].Completed100);
            Equal(100L, stats[1].GamerscoreEarned!.Value);
            Equal("PlayStation", stats[2].Platform);
            Equal(1, stats[2].GamesWithAchievements);
            Equal(2, stats[2].Unlocked);
            Equal(5, stats[2].Total);
            Equal(0, stats[2].Completed100);
            Equal(1, stats[2].Bronze!.Value);
            Equal(1, stats[2].Gold!.Value);
            Equal("RPCS3", stats[3].Platform);
            Equal(1, stats[3].GamesWithAchievements);
            Equal(1, stats[3].Unlocked);
            Equal(3, stats[3].Total);
            Equal(0, stats[3].Completed100);
            Equal(1, stats[3].Bronze!.Value);
            Equal(0, stats[3].Platinum!.Value);
            True(stats[3].GamerscoreEarned is null);

            // Absent accounts yield zeroed rows, not errors; the RPCS3 row is zeroed when the
            // profile is omitted (the three-argument callers) and when it is null alike.
            var empty = cache.GetPlatformStats(null, null, null);
            Equal(4, empty.Count);
            Equal(0, empty[0].GamesWithAchievements + empty[1].GamesWithAchievements
                + empty[2].GamesWithAchievements + empty[3].GamesWithAchievements);
            Equal(0, cache.GetPlatformStats(null, null, null, "00000002")[3].GamesWithAchievements);

            // Rarest: rarity ascending; the undated Xbox row leads; rows with no
            // cached rarity (a_locked, done_one) never appear.
            var rarest = cache.GetRarestUnlocks("steam-acct", "xuid", "psn-acct", 10);
            Equal(3, rarest.Count);
            Equal("Xbox Ach", rarest[0].Name);
            Equal(2.5, rarest[0].RarityPercent!.Value);
            Equal("PSN Trophy", rarest[1].Name);
            Equal("Newest", rarest[2].Name);
            Equal(1, cache.GetRarestUnlocks("steam-acct", "xuid", "psn-acct", 1).Count);

            // Monthly: the two dated Steam unlocks land in t0's month, the PSN trophy
            // the month after, the undated Xbox row nowhere — split per platform.
            var monthly = cache.GetMonthlyUnlockCounts("steam-acct", "xuid", "psn-acct");
            Equal(2, monthly.Count);
            Equal(2, monthly[0].Count);
            Equal(2, monthly[0].Steam);
            Equal(0, monthly[0].Xbox);
            Equal(0, monthly[0].Rpcs3);   // not asked for: the three-argument form binds no profile
            Equal(1, monthly[1].Count);
            Equal(1, monthly[1].Psn);
            // With the profile bound, the dated RPCS3 bronze is a fourth share of t0's month
            // and counts toward the month's total; the undated gold stays out.
            var withRpcs3 = cache.GetMonthlyUnlockCounts("steam-acct", "xuid", "psn-acct", rpcs3);
            Equal(3, withRpcs3[0].Count);
            Equal(1, withRpcs3[0].Rpcs3);
            Equal(2, withRpcs3[0].Steam);
            Equal(0, withRpcs3[1].Rpcs3);
            // The rarest list never ranks an RPCS3 row: it has no rarity to rank by.
            Equal(3, cache.GetRarestUnlocks("steam-acct", "xuid", "psn-acct", 10).Count);
            return Task.CompletedTask;
        });
    }

    // 0.45.14: the platform logos are embedded WPF resources, and a WPF resource that
    // fails to resolve fails SILENTLY (GetResourceStream returns null, nothing throws
    // — hard-won rule in AGENTS.md). This resolves every embedded image/audio resource
    // through the real pack-URI mechanism and decodes the PNGs, so a renamed or
    // dropped Resource item fails the suite instead of blanking the UI.
    private static async Task CheckEmbeddedResourcesResolveAsync()
    {
        await RunOnStaAsync(() =>
        {
            // Force pack-scheme registration; the assembly-qualified URI form works
            // no matter what ResourceAssembly an earlier check left behind.
            _ = System.IO.Packaging.PackUriHelper.UriSchemePack;
            foreach (var path in new[]
                     {
                         "Assets/platform-steam.png",
                         "Assets/platform-xbox.png",
                         "Assets/platform-psn.png",
                         "Assets/app.ico",
                         "Assets/unlock-ping.wav",
                     })
            {
                var resource = System.Windows.Application.GetResourceStream(
                    new Uri($"pack://application:,,,/AchievementTracker.App;component/{path}"));
                True(resource is not null);
                using var stream = resource!.Stream;
                if (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                {
                    var frame = BitmapFrame.Create(stream,
                        BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                    True(frame.PixelWidth > 0 && frame.PixelHeight > 0);
                }
                else
                {
                    True(stream.Length > 0);
                }
            }
        });
    }

    // 0.45.19: Xbox title history intermittently omits a title's artwork, and the
    // library upsert used to write icon_url unconditionally — an artless response
    // permanently wiped a stored icon (live-observed 23 July 2026: 39 blanked rows,
    // including recently played titles). Same no-shrink class as CR-M01. The guard
    // keeps the stored icon on empty/null and still accepts genuinely new artwork.
    //
    // BOTH LIBRARY SINKS, deliberately in ONE check (audit chunk 1 carried item, closed
    // 2 August 2026). PlayStation had the identical unconditional write and never got the
    // guard, so a Sony activity page that omitted artwork wiped the stored trophy-title
    // icon. Testing the two platforms in separate checks is what lets one drift for weeks
    // after the other is fixed — which is precisely what happened here.
    //
    // Deliberate breaks: revert either sink's icon_url to `excluded.icon_url`.
    private static Task CheckLibraryIconUrlNoShrinkAsync()
    {
        WithCache(cache =>
        {
            const string icon = "https://store-images.s-microsoft.com/a.png";
            cache.UpsertXboxGames("acct", [new XboxGame("t1", "Game", icon, null, 1, 10, 100, 1000)]);
            Equal(icon, cache.GetXboxGames("acct").Single().IconUrl);

            // An artless sync — empty or null — keeps the stored icon.
            cache.UpsertXboxGames("acct", [new XboxGame("t1", "Game", "", null, 1, 10, 100, 1000)]);
            Equal(icon, cache.GetXboxGames("acct").Single().IconUrl);
            cache.UpsertXboxGames("acct", [new XboxGame("t1", "Game", null, null, 1, 10, 100, 1000)]);
            Equal(icon, cache.GetXboxGames("acct").Single().IconUrl);

            // Genuinely new artwork still replaces the old.
            const string newer = "https://store-images.s-microsoft.com/b.png";
            cache.UpsertXboxGames("acct", [new XboxGame("t1", "Game", newer, null, 1, 10, 100, 1000)]);
            Equal(newer, cache.GetXboxGames("acct").Single().IconUrl);

            // PlayStation, same rule at its own sink.
            const string trophyIcon = "https://image.api.playstation.com/trophy/a.png";
            static PsnGame Psn(string? iconUrl) => new("NPWR1_00", "trophy2", "Game", iconUrl,
                "PS5", DateTimeOffset.UnixEpoch.AddDays(1), 10,
                new PsnTrophyCounts(1, 0, 0, 0), new PsnTrophyCounts(10, 0, 0, 0));

            cache.UpsertPsnGames("acct", [Psn(trophyIcon)]);
            Equal(trophyIcon, cache.GetPsnGames("acct").Single().IconUrl);

            cache.UpsertPsnGames("acct", [Psn("")]);
            Equal(trophyIcon, cache.GetPsnGames("acct").Single().IconUrl);
            cache.UpsertPsnGames("acct", [Psn(null)]);
            Equal(trophyIcon, cache.GetPsnGames("acct").Single().IconUrl);

            const string trophyNewer = "https://image.api.playstation.com/trophy/b.png";
            cache.UpsertPsnGames("acct", [Psn(trophyNewer)]);
            Equal(trophyNewer, cache.GetPsnGames("acct").Single().IconUrl);
        });
        return Task.CompletedTask;
    }

    // Minimal Valve binary-KeyValues writer for the fixtures above.
    private sealed class BinaryKvWriter
    {
        private readonly MemoryStream _stream = new();

        public BinaryKvWriter BeginObject(string key) { WriteHeader(0x00, key); return this; }

        public BinaryKvWriter End() { _stream.WriteByte(0x08); return this; }

        public BinaryKvWriter String(string key, string value)
        {
            WriteHeader(0x01, key);
            var bytes = Encoding.UTF8.GetBytes(value);
            _stream.Write(bytes, 0, bytes.Length);
            _stream.WriteByte(0);
            return this;
        }

        public BinaryKvWriter Int(string key, int value)
        {
            WriteHeader(0x02, key);
            var bytes = BitConverter.GetBytes(value);
            _stream.Write(bytes, 0, bytes.Length);
            return this;
        }

        public byte[] ToArray() => _stream.ToArray();

        private void WriteHeader(byte type, string key)
        {
            _stream.WriteByte(type);
            var bytes = Encoding.UTF8.GetBytes(key);
            _stream.Write(bytes, 0, bytes.Length);
            _stream.WriteByte(0);
        }
    }

    private static byte[] UserGameStatsSchemaFixture() =>
        new BinaryKvWriter()
            .BeginObject("42")
                .BeginObject("stats")
                    .BeginObject("19")
                        .BeginObject("bits")
                            .BeginObject("30")
                                .String("name", "one")
                                .BeginObject("display").String("name", "One").End()
                            .End()
                        .End()
                        .String("type", "ACHIEVEMENTS")
                    .End()
                    .BeginObject("20")
                        .BeginObject("bits")
                            .BeginObject("0").String("name", "zero_bit").End()
                            .BeginObject("1").String("name", "one_bit").End()
                        .End()
                        .String("type", "ACHIEVEMENTS")
                    .End()
                .End()
                .Int("version", 29)
            .End()
            .ToArray();

    private static byte[] UserGameStatsFixture(bool thirtyAchieved)
    {
        var writer = new BinaryKvWriter()
            .BeginObject("cache")
            .Int("crc", 123)
            .Int("PendingChanges", 0)
            .BeginObject("19");
        if (thirtyAchieved)
        {
            writer.Int("data", 1 << 30)
                .BeginObject("AchievementTimes").Int("30", 1_700_000_000).End();
        }
        else
        {
            writer.Int("data", 0);
        }
        return writer
            .End() // stat 19
            .BeginObject("20").Int("data", 1).End() // bit 0 achieved, no stored time
            .End() // cache
            .ToArray();
    }

    private static async Task CheckSteamLocalProgressRefreshAsync()
    {
        const string account = "76561198000000001";
        const uint appId = 42;
        var localDir = Path.Combine(Path.GetTempPath(), $"AchievementTracker-progress-{Guid.NewGuid():N}");
        var libraryCache = Path.Combine(localDir, "librarycache");
        var statsLog = Path.Combine(localDir, "stats_log.txt");
        Directory.CreateDirectory(libraryCache);
        File.WriteAllText(Path.Combine(libraryCache, $"{appId}.json"), "{}");
        File.WriteAllText(Path.Combine(libraryCache, "achievement_progress.json"), "{}");
        File.WriteAllText(statsLog, "");

        try
        {
            await WithCacheAsync(async cache =>
            {
                cache.UpsertOwnedGames(account, [new OwnedGame(appId, "Game", 0, null)]);
                var handler = new SteamProgressSequenceHandler((1, 5), (2, 6), (2, 6));
                var provider = new SteamAchievementProvider(
                    new SteamWebApiClient(new HttpClient(handler), "key"), cache, account);
                // Realistic spacing is affordable now: the clock is virtual, so the
                // cooldown maths run against advanced time, never a wall-clock race.
                var options = new UnlockWatcherOptions(
                    TimeSpan.FromSeconds(1), TimeSpan.Zero, TimeSpan.FromSeconds(10),
                    TimeSpan.FromHours(1), TimeSpan.FromSeconds(1));
                var paths = new LocalSteamPaths(localDir, libraryCache, statsLog);
                using var clock = new DeterministicWatcherClock();
                await using var watcher = new UnlockWatcher(
                    provider, () => 3600, account, runningAppId: () => appId,
                    options: options, locateLocalFiles: _ => paths,
                    utcNow: clock.UtcNow, delay: clock.DelayAsync);

                var refreshed = new TaskCompletionSource<IReadOnlyList<AchievementProgress>>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                watcher.ProgressRefreshed += (_, progress) => refreshed.TrySetResult(progress);
                watcher.Start();

                // Iteration 1: the initial snapshot scrapes the Community page once and
                // seeds the file offsets and the progress cooldown.
                await clock.WaitParkedAsync();
                Equal(1, Volatile.Read(ref handler.CommunityRequestCount));

                File.AppendAllText(statsLog, $"{Environment.NewLine}[AppID {appId}] StoreStats");
                clock.Advance(TimeSpan.FromSeconds(11)); // clear of the 10 s cooldown
                await clock.PumpAsync();

                var changed = await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(2));
                Equal(2, changed.Count); // every counter present on the Community page is published
                Equal(2d, changed.Single(p => p.ApiName == "one").Current);
                Equal(6d, changed.Single(p => p.ApiName == "two").Current);
                Equal(2, Volatile.Read(ref handler.CommunityRequestCount));

                var cached = cache.TryLoadSnapshot(account, appId)!;
                Equal(2d, cached.PlayerState["one"].ProgressCurrent);
                Equal(6d, cached.PlayerState["two"].ProgressCurrent);

                // A burst of local activity is coalesced into one rate-limited Community
                // request. The whole burst lands while the loop is parked, so it is seen
                // by exactly one tick — the coalescing claim is now deterministic.
                for (var i = 0; i < 5; i++)
                    File.AppendAllText(statsLog, $"{Environment.NewLine}[AppID {appId}] StoreStats burst {i}");
                clock.Advance(TimeSpan.FromSeconds(11));
                await clock.PumpAsync();
                Equal(3, Volatile.Read(ref handler.CommunityRequestCount));

                // Activity INSIDE the cooldown must be held back by the spacing gate…
                File.AppendAllText(statsLog, $"{Environment.NewLine}[AppID {appId}] StoreStats late");
                await clock.PumpAsync();
                Equal(3, Volatile.Read(ref handler.CommunityRequestCount));

                // …and the deferred refresh drains once the cooldown elapses.
                clock.Advance(TimeSpan.FromSeconds(11));
                await clock.PumpAsync();
                Equal(4, Volatile.Read(ref handler.CommunityRequestCount));

                // Idle ticks — with and without elapsed time — stay quiet.
                clock.Advance(TimeSpan.FromSeconds(11));
                await clock.PumpAsync();
                await clock.PumpAsync();
                Equal(4, Volatile.Read(ref handler.CommunityRequestCount));
            });
        }
        finally
        {
            Directory.Delete(localDir, recursive: true);
        }
    }

    private static async Task CheckSteamProgressFallbackRefreshAsync()
    {
        await WithCacheAsync(async cache =>
        {
            const string account = "76561198000000001";
            const uint appId = 42;
            cache.UpsertOwnedGames(account, [new OwnedGame(appId, "Game", 0, null)]);
            var handler = new SteamProgressSequenceHandler((10, 20), (11, 21));
            var provider = new SteamAchievementProvider(
                new SteamWebApiClient(new HttpClient(handler), "key"), cache, account);
            var options = new UnlockWatcherOptions(
                TimeSpan.FromSeconds(1), TimeSpan.Zero, TimeSpan.Zero,
                TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(1));
            using var clock = new DeterministicWatcherClock();
            await using var watcher = new UnlockWatcher(
                provider, () => 3600, account, runningAppId: () => appId,
                options: options, locateLocalFiles: _ => null,
                utcNow: clock.UtcNow, delay: clock.DelayAsync);

            var refreshed = new TaskCompletionSource<IReadOnlyList<AchievementProgress>>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            watcher.ProgressRefreshed += (_, progress) => refreshed.TrySetResult(progress);
            watcher.Start();

            // Iteration 1 scrapes once for the snapshot; with no local files at all,
            // only the elapsed fallback interval may drive the second refresh.
            await clock.WaitParkedAsync();
            Equal(1, Volatile.Read(ref handler.CommunityRequestCount));
            clock.Advance(TimeSpan.FromSeconds(61));
            await clock.PumpAsync();

            var changed = await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Equal(2, changed.Count);
            Equal(11d, changed.Single(p => p.ApiName == "one").Current);
            Equal(21d, changed.Single(p => p.ApiName == "two").Current);
            Equal(2, Volatile.Read(ref handler.CommunityRequestCount));
        });
    }

    // 0.46.12 (owner request, 25 July 2026): "just now" covered anything under 90 s,
    // which read as too generic beside services the app polls every few seconds. Ages
    // under a minute show real seconds on a one-second status clock, and the platform
    // logos replaced the "S:"/"X:"/"P:" letters — so the age TextBlocks must carry
    // automation names, or a screen reader loses which platform an age belongs to.
    private static Task CheckSyncAgeTextAsync()
    {
        var now = new DateTimeOffset(2026, 7, 25, 12, 0, 0, TimeSpan.Zero);
        Equal("never", TimeText.Ago(null, now));
        Equal("0 s ago", TimeText.Ago(now, now));
        Equal("0 s ago", TimeText.Ago(now.AddSeconds(5), now)); // future stamp clamps, never negative
        Equal("42 s ago", TimeText.Ago(now.AddSeconds(-42), now));
        Equal("59 s ago", TimeText.Ago(now.AddSeconds(-59), now));
        Equal("1 min ago", TimeText.Ago(now.AddSeconds(-60), now));
        Equal("1 min ago", TimeText.Ago(now.AddSeconds(-90), now)); // the old "just now" tail
        Equal("59 min ago", TimeText.Ago(now.AddMinutes(-59), now));
        Equal("1 h ago", TimeText.Ago(now.AddMinutes(-60), now));
        Equal("23 h ago", TimeText.Ago(now.AddHours(-23), now));
        Equal("1 d ago", TimeText.Ago(now.AddHours(-24), now));

        var xaml = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "MainWindow.xaml"));
        True(xaml.Contains(
            "AutomationProperties.Name=\"Steam last checked\"", StringComparison.Ordinal));
        True(xaml.Contains(
            "AutomationProperties.Name=\"Xbox last checked\"", StringComparison.Ordinal));
        True(xaml.Contains(
            "AutomationProperties.Name=\"PlayStation last checked\"", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    private static async Task CheckSteamProgressUiWiringAsync()
    {
        var root = FindRepositoryRoot();
        var mainViewModel = await File.ReadAllTextAsync(Path.Combine(
            root, "src", "AchievementTracker.App", "ViewModels", "MainViewModel.cs"));
        var mainWindow = await File.ReadAllTextAsync(Path.Combine(
            root, "src", "AchievementTracker.App", "MainWindow.xaml"));
        var watcher = await File.ReadAllTextAsync(Path.Combine(
            root, "src", "AchievementTracker.Core", "Services", "UnlockWatcher.cs"));

        True(mainViewModel.Contains("_watcher.ProgressRefreshed +=", StringComparison.Ordinal));
        True(mainViewModel.Contains("item.ProgressCurrent = fresh.Current", StringComparison.Ordinal));
        True(mainViewModel.Contains("item.ProgressTarget = fresh.Target", StringComparison.Ordinal));
        // Sweep 2026-08 P3 (0.52.58): the Refresh-button markup is duplicated once per
        // platform pane, so deleting the STEAM pane's button — this Steam-specific check's
        // subject — left the pin satisfied by the Xbox or PlayStation copy. Slice the
        // Steam TabItem (the first tab; it ends where the Xbox tab begins).
        var steamTabStart = mainWindow.IndexOf(
            "<TabItem x:Name=\"SteamTab\"", StringComparison.Ordinal);
        var steamTabEnd = mainWindow.IndexOf(
            "<TabItem x:Name=\"XboxTab\"", StringComparison.Ordinal);
        True(steamTabStart >= 0 && steamTabEnd > steamTabStart);
        True(mainWindow[steamTabStart..steamTabEnd].Contains(
            "Command=\"{Binding RefreshGameCommand}\"", StringComparison.Ordinal));
        True(watcher.Contains("ProgressFallbackInterval", StringComparison.Ordinal));
        True(watcher.Contains("forceProgressRefresh = true", StringComparison.Ordinal));

        // P2-L03: a counters-only refresh must not advance the "last achievement
        // sync" age — only live unlock-state fetches mark freshness (D-M02 gate).
        var handlerStart = mainViewModel.IndexOf(
            "private void OnProgressRefreshed", StringComparison.Ordinal);
        True(handlerStart >= 0);
        var handlerEnd = mainViewModel.IndexOf(
            "private ", handlerStart + 1, StringComparison.Ordinal);
        True(handlerEnd > handlerStart);
        var handlerBody = mainViewModel[handlerStart..handlerEnd];
        True(!handlerBody.Contains("MarkSteamAchievementsRefreshed", StringComparison.Ordinal));
    }

    private static async Task CheckSingleInstanceCoordinatorAsync()
    {
        var id = $"AchievementTrackerChecks-{Guid.NewGuid():N}";
        var mutex = $"Local\\{id}";
        var pipe = id;

        using (var primary = new SingleInstanceCoordinator(mutex, pipe))
        using (var secondary = new SingleInstanceCoordinator(mutex, pipe))
        {
            True(primary.IsPrimary);
            True(!secondary.IsPrimary);
            var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            primary.ActivationRequested += () => activated.TrySetResult();
            primary.StartListening();
            True(await secondary.SignalPrimaryAsync(TimeSpan.FromSeconds(2)));
            await activated.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }

        using var replacement = new SingleInstanceCoordinator(mutex, pipe);
        True(replacement.IsPrimary);
    }

    private static Task CheckPartialSnapshotPreservationAsync()
    {
        WithCache(cache =>
        {
            cache.UpsertOwnedGames("steam", [new OwnedGame(42, "Game", 0, null)]);
            var first = new AchievementDef("first", "First", "", false, "", "");
            var second = new AchievementDef("second", "Second", "", false, "", "");
            var unlockedAt = DateTimeOffset.UtcNow.AddDays(-1);
            cache.SaveSnapshot("steam", new GameAchievementSnapshot(
                42, [first, second],
                new Dictionary<string, PlayerAchievement>(StringComparer.OrdinalIgnoreCase)
                {
                    ["first"] = new("first", true, unlockedAt),
                    ["second"] = new("second", false, null),
                },
                new Dictionary<string, double>(), DateTimeOffset.UtcNow.AddMinutes(-1)));

            cache.SaveSnapshot("steam", new GameAchievementSnapshot(
                42, [second],
                new Dictionary<string, PlayerAchievement>(StringComparer.OrdinalIgnoreCase)
                {
                    ["first"] = new("first", false, null),
                    ["second"] = new("second", false, null),
                },
                new Dictionary<string, double>(), DateTimeOffset.UtcNow, IsComplete: false));

            var loaded = cache.TryLoadSnapshot("steam", 42)
                         ?? throw new InvalidOperationException("the snapshot disappeared.");
            var failures = new List<string>();
            if (loaded.Defs.Count != 2) failures.Add("a missing definition was deleted");
            if (!loaded.PlayerState["first"].Unlocked) failures.Add("a prior unlock regressed");

            var xboxFirst = new XboxAchievementDef("1", "scid", "First", "", "", false, "", 10, null);
            var xboxSecond = new XboxAchievementDef("2", "scid", "Second", "", "", false, "", 10, null);
            cache.UpsertXboxGames("acct", [new XboxGame("title", "Game", null, null, 1, 2, 10, 20)]);
            cache.SaveXboxSnapshot("acct", new XboxSnapshot(
                "title", [xboxFirst, xboxSecond],
                new Dictionary<string, XboxAchievementState>
                {
                    ["scid:1"] = new("1", "scid", "achieved", unlockedAt, null, null),
                    ["scid:2"] = new("2", "scid", "notStarted", null, null, null),
                }, DateTimeOffset.UtcNow.AddMinutes(-1)));
            cache.SaveXboxSnapshot("acct", new XboxSnapshot(
                "title", [xboxSecond],
                new Dictionary<string, XboxAchievementState>
                {
                    ["scid:1"] = new("1", "scid", "notStarted", null, null, null),
                    ["scid:2"] = new("2", "scid", "notStarted", null, null, null),
                }, DateTimeOffset.UtcNow, IsComplete: false));
            var xboxLoaded = cache.TryLoadXboxSnapshot("acct", "title")!;
            if (xboxLoaded.Defs.Count != 2) failures.Add("Xbox partial definitions replaced the complete set");
            if (!xboxLoaded.PlayerState["scid:1"].Unlocked) failures.Add("an Xbox unlock regressed");

            var psnFirst = new PsnTrophyDef(1, "bronze", "First", "", "", false, null);
            var psnSecond = new PsnTrophyDef(2, "bronze", "Second", "", "", false, null);
            cache.UpsertPsnGames("acct", [PsnGameAt(DateTimeOffset.UtcNow, earnedBronze: 1)]);
            cache.SavePsnSnapshot("acct", new PsnSnapshot(
                "NPWR1_00", [psnFirst, psnSecond],
                new Dictionary<int, PsnTrophyState>
                {
                    [1] = new(1, true, unlockedAt, 10, null),
                    [2] = new(2, false, null, 20, null),
                }, DateTimeOffset.UtcNow.AddMinutes(-1)));
            cache.SavePsnSnapshot("acct", new PsnSnapshot(
                "NPWR1_00", [psnSecond],
                new Dictionary<int, PsnTrophyState>
                {
                    [1] = new(1, false, null, null, null),
                    [2] = new(2, false, null, 20, null),
                }, DateTimeOffset.UtcNow, IsComplete: false));
            var psnLoaded = cache.TryLoadPsnSnapshot("acct", "NPWR1_00")!;
            if (psnLoaded.Defs.Count != 2) failures.Add("PSN partial definitions replaced the complete set");
            if (!psnLoaded.PlayerState[1].Earned) failures.Add("a PSN unlock regressed");

            if (failures.Count > 0)
                throw new InvalidOperationException(string.Join("; ", failures) + ".");

            // A proven-complete schema is allowed to remove obsolete definitions.
            cache.SaveSnapshot("steam", new GameAchievementSnapshot(
                42, [second],
                new Dictionary<string, PlayerAchievement>(StringComparer.OrdinalIgnoreCase)
                {
                    ["second"] = new("second", false, null),
                },
                new Dictionary<string, double>(), DateTimeOffset.UtcNow, IsComplete: true));
            Equal(1, cache.TryLoadSnapshot("steam", 42)!.Defs.Count);
        });
        return Task.CompletedTask;
    }

    // M-01: window close runs disposal with an upper bound — completes promptly,
    // never hangs on a stalled cleanup, and failures never block exit.
    private static async Task CheckBoundedShutdownAsync()
    {
        // Fast cleanup completes inside the bound and reports success.
        True(await BoundedShutdown.RunAsync(() => ValueTask.CompletedTask, TimeSpan.FromSeconds(5)));

        // A stalled disposal times out instead of keeping the window open.
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopwatch = Stopwatch.StartNew();
        True(!await BoundedShutdown.RunAsync(
            () => new ValueTask(stalled.Task), TimeSpan.FromMilliseconds(200)));
        True(stopwatch.Elapsed < TimeSpan.FromSeconds(5));
        stalled.TrySetResult(); // release the orphaned cleanup

        // Synchronous and asynchronous dispose failures are swallowed.
        True(await BoundedShutdown.RunAsync(
            () => throw new InvalidOperationException("sync failure"), TimeSpan.FromSeconds(5)));
        True(await BoundedShutdown.RunAsync(async () =>
        {
            await Task.Yield();
            throw new InvalidOperationException("async failure");
        }, TimeSpan.FromSeconds(5)));
    }

    // M-01: the services the view models drain at shutdown must tolerate a second
    // DisposeAsync (settings reconfigure and window close can both dispose).
    private static async Task CheckShutdownDisposalIdempotenceAsync()
    {
        await WithCacheAsync(async cache =>
        {
            const string account = "76561198000000001";
            cache.UpsertOwnedGames(account, [new OwnedGame(1, "Game", 0, null)]);

            var provider = new SteamAchievementProvider(
                new SteamWebApiClient(
                    new HttpClient(new SteamFixtureHandler(playerUnlocked: false)), "key"),
                cache, account);
            var watcher = new UnlockWatcher(provider, () => 3600, account,
                runningAppId: () => (uint?)null);
            watcher.Start();
            await watcher.DisposeAsync();
            await watcher.DisposeAsync(); // second dispose must be a safe no-op

            var sync = new LibrarySyncService(
                new SteamWebApiClient(
                    new HttpClient(new SteamFixtureHandler(playerUnlocked: false)), "key"),
                cache, account, new LibrarySyncOptions(TimeSpan.Zero, TimeSpan.Zero, 3));
            sync.Start([1u]);
            await sync.DisposeAsync();
            await sync.DisposeAsync();
            True(!sync.IsRunning);
        });
    }

    // M-01: source-level guard that the App layer stays wired for coordinated
    // shutdown (the runner cannot reference WPF types directly).
    private static Task CheckShutdownWiringAsync()
    {
        var app = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        var main = File.ReadAllText(Path.Combine(app, "ViewModels", "MainViewModel.cs"));
        var xbox = File.ReadAllText(Path.Combine(app, "ViewModels", "XboxViewModel.cs"));
        var psn = File.ReadAllText(Path.Combine(app, "ViewModels", "PsnViewModel.cs"));
        var window = File.ReadAllText(Path.Combine(app, "MainWindow.xaml.cs"));

        // Every view model that owns watchers/services is asynchronously disposable.
        True(main.Contains("class MainViewModel : ObservableObject, IAsyncDisposable", StringComparison.Ordinal));
        True(xbox.Contains("class XboxViewModel : ObservableObject, IAsyncDisposable", StringComparison.Ordinal));
        True(psn.Contains("class PsnViewModel : ObservableObject, IAsyncDisposable", StringComparison.Ordinal));

        // MainViewModel's dispose stops both UI timers (the 30 s clock is a field now).
        // Sweep 2026-08 P4 (0.52.59): the banner-timer needle occurs at FOUR sites — the
        // tick's one-shot self-stop, two ordinary banner-lifecycle restarts, and dispose —
        // so removing the DISPOSE stop (the literal M-01 finding: timers surviving normal
        // window shutdown) left three lifecycle occurrences holding the bare pin green.
        // The refresh-clock stop is unique to dispose; the banner stop is tied to it, and
        // the bound is load-bearing — with the dispose stop deleted, the forward search
        // lands on a banner-lifecycle copy two thousand lines away.
        var disposeClockStop = main.IndexOf("_refreshClock.Stop();", StringComparison.Ordinal);
        True(disposeClockStop >= 0);
        var disposeBannerStop = main.IndexOf(
            "_unlockBannerTimer.Stop();", disposeClockStop, StringComparison.Ordinal);
        True(disposeBannerStop >= 0 && disposeBannerStop - disposeClockStop < 80);

        // The window defers its first close through the bounded shutdown helper.
        True(window.Contains("Closing +=", StringComparison.Ordinal));
        True(window.Contains("BoundedShutdown.RunAsync(", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    // M-10: an expired OpenXBL API pass arrives as a SUCCESSFUL HTTP envelope
    // (code 28). It must classify as unauthorized, stop the watcher's automatic
    // traffic, and raise the persistent renew prompt exactly once.
    private static async Task CheckXboxAuthRequiredStopsWatcherAsync()
    {
        var handler = new StatusJsonHandler(HttpStatusCode.OK,
            """{"code":28,"content":"Your API pass has expired."}""");
        var client = new OpenXblClient(new HttpClient(handler), "key");
        try
        {
            await client.GetAccountAsync();
            True(false); // the envelope error must throw
        }
        catch (XboxApiException ex)
        {
            True(ex.Unauthorized); // was: generic retryable → infinite watcher retries
            True(ex.Message.Contains("xbl.io", StringComparison.OrdinalIgnoreCase));
        }

        await WithCacheAsync(async cache =>
        {
            var source = new AuthFailingXboxSource();
            await using var watcher = new XboxWatcher(source, cache, "xuid", () => 60,
                new XboxWatcherOptions(TimeSpan.FromMilliseconds(10), TimeSpan.Zero,
                    TimeSpan.FromMilliseconds(10), TimeSpan.Zero, TimeSpan.FromMilliseconds(50)));
            var prompt = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var prompts = 0;
            watcher.AuthRequired += text =>
            {
                Interlocked.Increment(ref prompts);
                prompt.TrySetResult(text);
            };
            watcher.Start();

            var text = await prompt.Task.WaitAsync(TimeSpan.FromSeconds(2));
            True(text.Contains("stopped", StringComparison.OrdinalIgnoreCase));
            // Deliberately real time (M-13 classification): on a correct build the
            // loop has already exited, so nothing can change these counts and this
            // can never false-fail — the settle is purely a detection window for a
            // regressed still-running loop. The unauthorized catch exits without
            // parking on the delay seam, so a deterministic tick-pump has no
            // synchronization point here; do not convert this to the virtual clock.
            await Task.Delay(200); // the loop must exit, not keep polling at backoff
            True(watcher.AuthFailed);
            Equal(1, source.PresenceCalls);
            Equal(1, prompts);
        });

        // The stop condition must remain visible after transient status text changes and
        // give the user a direct way to repair the connection. Checks cannot reference
        // the WPF project, so pin the small App-layer wiring as source text.
        var root = FindRepositoryRoot();
        var xboxVm = await File.ReadAllTextAsync(Path.Combine(root,
            "src", "AchievementTracker.App", "ViewModels", "XboxViewModel.cs"));
        var mainWindow = await File.ReadAllTextAsync(Path.Combine(root,
            "src", "AchievementTracker.App", "MainWindow.xaml"));
        True(xboxVm.Contains("_watcher.AuthRequired +=", StringComparison.Ordinal));
        True(xboxVm.Contains("ConnectionAlert = text", StringComparison.Ordinal));
        // Sweep 2026-08 P3 (0.52.58): every MainWindow.xaml needle below had a structurally
        // identical twin elsewhere — the PlayStation tab carries the same alert banner,
        // FOUR buttons bind OpenSettingsCommand, and four unrelated grids carry
        // RowSpan="3" — so a regression confined to the XBOX banner (this check's subject)
        // kept each pin green off another tab's markup. Slice the Xbox TabItem and assert
        // inside it; the repair button's Command is additionally tied to the banner's
        // unique automation name, because the Xbox slice alone still holds the
        // connect-overlay CTA's copy of the same Command.
        var xboxTabStart = mainWindow.IndexOf(
            "<TabItem x:Name=\"XboxTab\"", StringComparison.Ordinal);
        var xboxTabEnd = mainWindow.IndexOf(
            "<TabItem x:Name=\"PsnTab\"", StringComparison.Ordinal);
        True(xboxTabStart >= 0 && xboxTabEnd > xboxTabStart);
        var xboxTab = mainWindow[xboxTabStart..xboxTabEnd];
        True(xboxTab.Contains("Visibility=\"{Binding HasConnectionAlert", StringComparison.Ordinal));
        True(xboxTab.Contains("Text=\"{Binding ConnectionAlert}\"", StringComparison.Ordinal));
        var alertButton = xboxTab.IndexOf(
            "AutomationProperties.Name=\"Open Xbox connection settings\"", StringComparison.Ordinal);
        True(alertButton >= 0);
        var alertCommand = xboxTab.IndexOf(
            "Command=\"{Binding DataContext.OpenSettingsCommand", alertButton, StringComparison.Ordinal);
        True(alertCommand >= 0 && alertCommand - alertButton < 200);
        True(xboxTab.Contains("Grid.RowSpan=\"3\"", StringComparison.Ordinal));
    }

    // M-10: server Retry-After values are clamped (a past HTTP date must never
    // produce a negative Task.Delay) and computed backoff jitter is bounded.
    private static Task CheckRetryTimingBoundsAsync()
    {
        Equal(null, RetryTiming.ClampRetryAfter(null));
        Equal(null, RetryTiming.ClampRetryAfter(TimeSpan.Zero));
        Equal(null, RetryTiming.ClampRetryAfter(TimeSpan.FromMinutes(-10))); // past HTTP date
        Equal((TimeSpan?)TimeSpan.FromSeconds(90), RetryTiming.ClampRetryAfter(TimeSpan.FromSeconds(90)));
        Equal((TimeSpan?)RetryTiming.MaxRetryAfter, RetryTiming.ClampRetryAfter(TimeSpan.FromHours(6))); // clock skew

        var baseDelay = TimeSpan.FromSeconds(20);
        Equal(baseDelay, RetryTiming.ApplyJitter(baseDelay, 0));
        Equal(TimeSpan.FromSeconds(25), RetryTiming.ApplyJitter(baseDelay, 1)); // +25% ceiling
        True(RetryTiming.ApplyJitter(baseDelay, 0.5) > baseDelay); // positive-only
        True(RetryTiming.ApplyJitter(baseDelay, 2) <= TimeSpan.FromSeconds(25)); // sample clamped
        Equal(baseDelay, RetryTiming.ApplyJitter(baseDelay, double.NaN)); // bad injection stays safe
        Equal(TimeSpan.Zero, RetryTiming.ApplyJitter(TimeSpan.Zero, 0.7));
        Equal(TimeSpan.Zero, RetryTiming.ApplyJitter(TimeSpan.FromSeconds(-5), 0.3));
        return Task.CompletedTask;
    }

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AchievementTracker.slnx"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate AchievementTracker.slnx for the source-level guard.");
    }

    internal static PsnGame PsnGameAt(DateTimeOffset updated, int earnedBronze) =>
        new("NPWR1_00", "trophy2", "Game", null, "PS5", updated, 50,
            new PsnTrophyCounts(earnedBronze, 0, 0, 0), new PsnTrophyCounts(3, 0, 0, 0));

    internal static PsnSnapshot PsnSnapshotWith(bool secondEarned)
    {
        var defs = new List<PsnTrophyDef>
        {
            new(1, "bronze", "First", "", "", false, null),
            new(2, "bronze", "Second", "", "", false, null),
            new(3, "bronze", "Third", "", "", false, null),
        };
        var state = new Dictionary<int, PsnTrophyState>
        {
            [1] = new(1, true, DateTimeOffset.UtcNow.AddDays(-2), 40, null),
            [2] = new(2, secondEarned, secondEarned ? DateTimeOffset.UtcNow : null, 20, null),
            [3] = new(3, false, null, 5, null),
        };
        return new PsnSnapshot("NPWR1_00", defs, state, DateTimeOffset.UtcNow);
    }

    // M-02: library/title-history upserts must not advance the per-game
    // achievement/trophy fetch time the cached note displays, and the v3 ? v4
    // migration must adopt existing rows as "age unknown" rather than invent one.
    [SuppressMessage("Performance", "CA1849", Justification =
        "This deterministic check intentionally exercises the repository's synchronous SQLite policy.")]
    private static Task CheckStateSyncedSeparationAsync()
    {
        var dir = Path.Combine(
            Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "cache.db");
        Directory.CreateDirectory(dir);
        try
        {
            var cache = new CacheDb(path);
            var xboxGame = new XboxGame("title", "Game", null, DateTimeOffset.UtcNow, 1, 3, 10, 100);
            cache.UpsertXboxGames("xuid", [xboxGame]);
            cache.UpsertPsnGames("acct", [PsnGameAt(DateTimeOffset.UtcNow, 1)]);

            // A library-metadata sync alone must not claim a per-game fetch.
            Equal(null, cache.GetXboxLastSynced("xuid", "title"));
            Equal(null, cache.GetPsnLastSynced("acct", "NPWR1_00"));

            // A real per-game snapshot save stamps the fetch time...
            cache.SaveXboxSnapshot("xuid", Snapshot("title", unlocked: false));
            cache.SavePsnSnapshot("acct", PsnSnapshotWith(secondEarned: false));
            var xboxSynced = cache.GetXboxLastSynced("xuid", "title");
            var psnSynced = cache.GetPsnLastSynced("acct", "NPWR1_00");
            True(xboxSynced is not null);
            True(psnSynced is not null);

            // ...and a later library/activity upsert must not advance it.
            cache.UpsertXboxGames("xuid", [xboxGame]);
            cache.UpsertPsnGames("acct", [PsnGameAt(DateTimeOffset.UtcNow, 1)]);
            Equal(xboxSynced, cache.GetXboxLastSynced("xuid", "title"));
            Equal(psnSynced, cache.GetPsnLastSynced("acct", "NPWR1_00"));

            // Rewind to the v3 shape (conflated last_synced only) and reopen: the
            // migration adds state_synced without backfilling a pretend fetch time,
            // while the library-metadata timestamps survive untouched.
            SqliteConnection.ClearAllPools();
            using (var connection = OpenUnpooledCache(path))
            using (var rewind = connection.CreateCommand())
            {
                rewind.CommandText = """
                    ALTER TABLE xbox_games_v2 DROP COLUMN state_synced;
                    ALTER TABLE psn_games DROP COLUMN state_synced;
                    PRAGMA user_version = 3;
                    """;
                rewind.ExecuteNonQuery();
            }

            var upgraded = new CacheDb(path);
            Equal(null, upgraded.GetXboxLastSynced("xuid", "title"));
            Equal(null, upgraded.GetPsnLastSynced("acct", "NPWR1_00"));
            SqliteConnection.ClearAllPools();
            using (var connection = OpenUnpooledCache(path))
            using (var inspect = connection.CreateCommand())
            {
                inspect.CommandText = """
                    SELECT
                        (SELECT user_version FROM pragma_user_version),
                        (SELECT last_synced FROM xbox_games_v2
                          WHERE account_id = 'xuid' AND title_id = 'title'),
                        (SELECT last_synced FROM psn_games
                          WHERE account_id = 'acct' AND np_comm_id = 'NPWR1_00');
                    """;
                using var reader = inspect.ExecuteReader();
                True(reader.Read());
                Equal(CacheDb.CurrentSchemaVersion, reader.GetInt32(0));
                True(!reader.IsDBNull(1));
                True(!reader.IsDBNull(2));
            }
        }
        finally
        {
            DeleteCheckDirectory(dir);
        }
        return Task.CompletedTask;
    }

    // M-03: an HttpClient timeout (TaskCanceledException while the caller token
    // is NOT cancelled) classifies as a transient Timeout and never kills the
    // Xbox watcher loop; a genuinely cancelled caller still sees cancellation.
    private static async Task CheckXboxTimeoutContinuesWatcherAsync()
    {
        var client = new OpenXblClient(new HttpClient(
            new ThrowingHandler(() => new TaskCanceledException("simulated timeout"))), "key");
        try
        {
            await client.GetAccountAsync();
            True(false); // the timeout must classify, not vanish
        }
        catch (XboxApiException ex)
        {
            Equal(ApiFailureKind.Timeout, ex.Kind);
            True(ex.IsTransient);
            True(!ex.Unauthorized);
        }

        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            try
            {
                await client.GetAccountAsync(cancelled.Token);
                True(false);
            }
            catch (OperationCanceledException)
            {
                // Caller cancellation is preserved, never re-labelled a timeout.
            }
        }

        await WithCacheAsync(async cache =>
        {
            var source = new TimeoutOnceXboxSource();
            await using var watcher = new XboxWatcher(source, cache, "xuid", () => 60,
                new XboxWatcherOptions(TimeSpan.FromMilliseconds(10), TimeSpan.Zero,
                    TimeSpan.FromMilliseconds(10), TimeSpan.Zero, TimeSpan.FromMilliseconds(20))
                { JitterSource = () => 0 });
            var prompts = 0;
            watcher.AuthRequired += _ => Interlocked.Increment(ref prompts);
            watcher.Start();
            // One un-normalized timeout tick, then healthy ticks: the loop must
            // keep polling instead of mistaking the timeout for shutdown.
            await WaitUntilAsync(() => Volatile.Read(ref source.PresenceCalls) >= 3);
            True(!watcher.AuthFailed);
            Equal(0, Volatile.Read(ref prompts));
        });
    }

    // M-03: the PlayStation authenticator, client, and watcher get the same
    // timeout classification and loop survival guarantees.
    private static async Task CheckPsnTimeoutContinuesWatcherAsync()
    {
        using (var auth = new PsnAuthenticator("fake", new HttpClient(
            new ThrowingHandler(() => new TaskCanceledException("simulated timeout")))))
        {
            try
            {
                await auth.GetAccessTokenAsync();
                True(false);
            }
            catch (PsnApiException ex)
            {
                Equal(ApiFailureKind.Timeout, ex.Kind);
                True(ex.IsTransient);
                True(!ex.Unauthorized);
            }
        }

        using (var client = new PsnClient(
            new HttpClient(new ThrowingHandler(() => new TaskCanceledException("simulated timeout"))),
            new PsnAuthenticator("fake", new HttpClient(PsnAuthResponses()))))
        {
            try
            {
                await client.GetAccountAsync();
                True(false);
            }
            catch (PsnApiException ex)
            {
                Equal(ApiFailureKind.Timeout, ex.Kind);
                True(!ex.Unauthorized);
            }
        }

        await WithCacheAsync(async cache =>
        {
            var source = new TimeoutOncePsnSource();
            var options = new PsnWatcherOptions(TimeSpan.FromMilliseconds(5),
                TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(20))
            { JitterSource = () => 0 };
            await using var watcher = new PsnWatcher(source, cache, "acct", () => 0, options);
            var prompts = 0;
            watcher.AuthRequired += _ => Interlocked.Increment(ref prompts);
            watcher.Start();
            await WaitUntilAsync(() => Volatile.Read(ref source.TitleCalls) >= 3);
            True(!watcher.AuthFailed);
            Equal(0, Volatile.Read(ref prompts));
        });
    }

    // M-03: unexpected success-shape traversal failures surface as classified
    // MalformedResponse platform exceptions, never raw JSON/shape exceptions
    // that no platform catch handler sees.
    private static async Task CheckMalformedResponsesClassifyAsync()
    {
        var steam = new SteamWebApiClient(new HttpClient(new StaticJsonHandler(
            """{"response":{"games":[{"appid":"not-a-number","name":"Broken"}]}}""")), "key");
        try
        {
            await steam.GetOwnedGamesAsync("76561198000000001");
            True(false);
        }
        catch (SteamApiException ex)
        {
            Equal(ApiFailureKind.MalformedResponse, ex.Kind);
        }

        // Global percentages stay a nice-to-have: malformed data degrades to
        // empty instead of blocking the schema view.
        var percents = new SteamWebApiClient(new HttpClient(new StaticJsonHandler(
            """{"achievementpercentages":{"achievements":[{"name":"A","percent":"abc"}]}}""")), "key");
        Equal(0, (await percents.GetGlobalPercentagesAsync(1)).Count);

        var xbox = new OpenXblClient(new HttpClient(new StatusJsonHandler(HttpStatusCode.OK,
            """{"code":200,"content":{"state":"Online","devices":"broken"}}""")), "key");
        try
        {
            await xbox.GetPresenceAsync("xuid");
            True(false);
        }
        catch (XboxApiException ex)
        {
            Equal(ApiFailureKind.MalformedResponse, ex.Kind);
            True(ex.Message.Contains("redacted response-shape", StringComparison.OrdinalIgnoreCase));
            True(ex.Message.Contains("reference", StringComparison.OrdinalIgnoreCase));
        }

        using var psn = new PsnClient(
            new HttpClient(new StaticJsonHandler("""{"trophyTitles":"broken"}""")),
            new PsnAuthenticator("fake", new HttpClient(PsnAuthResponses())));
        try
        {
            await psn.GetTrophyTitlesAsync();
            True(false);
        }
        catch (PsnApiException ex)
        {
            Equal(ApiFailureKind.MalformedResponse, ex.Kind);
            True(ex.Message.Contains("redacted response-shape", StringComparison.OrdinalIgnoreCase));
            True(ex.Message.Contains("reference", StringComparison.OrdinalIgnoreCase));
        }
    }

    // M-12: structured events are bounded NDJSON and free-text goes through the
    // same strict secret/header/URL redaction before reaching disk.
    [SuppressMessage("Performance", "CA1849", Justification =
        "The deterministic check intentionally inspects the synchronous local file sink API.")]
    // M-09 (0.43.8): the four batch SQLite writes the audit named — the Xbox/PSN library
    // upserts (with their M-11 membership marking) and the two per-game snapshot saves —
    // must hop off the dispatcher via an awaited Task.Run, with the write -> re-read ordering
    // preserved by the await. Steam's batch writes moved off-dispatcher via the Core
    // ConfigureAwait sweep (they live inside the provider).
    private static Task CheckViewModelWritesHopOffDispatcherAsync()
    {
        var viewModelRoot = Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "ViewModels");
        var xbox = File.ReadAllText(Path.Combine(viewModelRoot, "XboxViewModel.cs"));
        var psn = File.ReadAllText(Path.Combine(viewModelRoot, "PsnViewModel.cs"));

        True(xbox.Contains("await Task.Run(() => _cache.SaveXboxSnapshot", StringComparison.Ordinal));
        True(psn.Contains("await Task.Run(() => _cache.SavePsnSnapshot", StringComparison.Ordinal));

        // The library upsert and membership marking sit inside one awaited hop.
        // The hop measured is the NEAREST one before the upsert (0.49.12: the
        // view models gained earlier unrelated Task.Run hops, which the old
        // first-occurrence anchor mistook for this one).
        foreach (var (source, upsertCall) in new[]
        {
            (xbox, "_cache.UpsertXboxGames"),
            (psn, "_cache.UpsertPsnGames"),
        })
        {
            var upsert = source.IndexOf(upsertCall, StringComparison.Ordinal);
            True(upsert >= 0);
            var hop = source.LastIndexOf("await Task.Run(() =>", upsert, StringComparison.Ordinal);
            True(hop >= 0 && upsert - hop < 500);
        }
        return Task.CompletedTask;
    }

    // Owner-data incident (21 July 2026): checks driving real view models reached
    // SettingsStore.Save through production code and overwrote the live settings.json with
    // fixture data, destroying stored credentials. The runner now redirects AppPaths for the
    // whole process before any check executes; this check proves the quarantine holds and
    // that the production save path lands inside it.
    private static Task CheckOwnerDataQuarantineAsync()
    {
        var realDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "AchievementTracker");
        True(!AppPaths.DataDir.StartsWith(realDataDir, StringComparison.OrdinalIgnoreCase));
        True(AppPaths.SettingsPath.StartsWith(AppPaths.DataDir, StringComparison.Ordinal));
        True(AppPaths.CacheDbPath.StartsWith(AppPaths.DataDir, StringComparison.Ordinal));

        // The exact production write a real view model can reach must land in quarantine.
        Directory.CreateDirectory(AppPaths.DataDir);
        SettingsStore.Save(new AppSettings { PsnAccountId = "quarantine-probe" });
        True(File.Exists(AppPaths.SettingsPath));

        // Wiring: the redirect happens in Main before any check executes.
        var program = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.Checks", "Program.cs"));
        var redirect = program.IndexOf("AppPaths.RedirectDataDirForProcess(quarantineDir);", StringComparison.Ordinal);
        var checksList = program.IndexOf("var checks = new (string Name, Func<Task> Run)[]", StringComparison.Ordinal);
        True(redirect >= 0 && checksList > redirect);
        return Task.CompletedTask;
    }

    // M-09 (Phase 3 Package D, 0.43.5): perf timings are value-free Info events — duration,
    // counts, and fixed flags only — written through the same bounded/redacted event pipeline.
    // The wiring pins keep the measured operations stable so before/after numbers stay
    // comparable across candidates.
    private static Task CheckPerfTimingEventsAsync()
    {
        var dir = Path.Combine(
            Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        try
        {
            var diagnostics = new DiagnosticLog(
                dir, "0.43.5-check", maxEventLogBytes: 64 * 1024,
                maxEventArchives: 2, maxResponseReports: 2);
            diagnostics.WritePerf("Steam", "Library.Load", TimeSpan.FromMilliseconds(1234), "469 games, live=True");
            diagnostics.WritePerf("Application", "Startup.Initialize", TimeSpan.FromSeconds(2));

            var lines = File.ReadAllLines(Path.Combine(dir, "events.ndjson"));
            Equal(2, lines.Length);
            using var first = JsonDocument.Parse(lines[0]);
            Equal("Info", first.RootElement.GetProperty("severity").GetString());
            True(first.RootElement.GetProperty("message").GetString()!
                .StartsWith("Timed: 1234 ms (469 games", StringComparison.Ordinal));
            True(first.RootElement.GetProperty("exceptionType").ValueKind == JsonValueKind.Null);
            using var second = JsonDocument.Parse(lines[1]);
            True(second.RootElement.GetProperty("message").GetString()!
                .StartsWith("Timed: 2000 ms", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(dir, true);
        }

        // Wiring: the measured operations exist at their intended call sites.
        var viewModelRoot = Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "ViewModels");
        var main = File.ReadAllText(Path.Combine(viewModelRoot, "MainViewModel.cs"));
        True(main.Contains("WritePerf(\"Application\", \"Startup.Initialize\"", StringComparison.Ordinal));
        True(main.Contains("WritePerf(\"Steam\", \"Library.Load\"", StringComparison.Ordinal));
        True(main.Contains("WritePerf(\"Steam\", \"Achievements.Load\"", StringComparison.Ordinal));
        var xbox = File.ReadAllText(Path.Combine(viewModelRoot, "XboxViewModel.cs"));
        True(xbox.Contains("WritePerf(\"Xbox\", \"Library.Sync\"", StringComparison.Ordinal));
        True(xbox.Contains("WritePerf(\"Xbox\", \"Achievements.Load\"", StringComparison.Ordinal));
        var psn = File.ReadAllText(Path.Combine(viewModelRoot, "PsnViewModel.cs"));
        True(psn.Contains("WritePerf(\"PlayStation\", \"Library.Sync\"", StringComparison.Ordinal));
        True(psn.Contains("WritePerf(\"PlayStation\", \"Trophies.Load\"", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    private static Task CheckDiagnosticRedactionRotationAsync()
    {
        var dir = Path.Combine(
            Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        try
        {
            var diagnostics = new DiagnosticLog(
                dir, "0.35.4-check", maxEventLogBytes: 1024,
                maxEventArchives: 2, maxResponseReports: 2);
            for (var i = 0; i < 30; i++)
            {
                Exception failure;
                try
                {
                    throw new InvalidOperationException(
                        "Authorization: Bearer bearer-secret\n" +
                        "Cookie: session=cookie-secret\n" +
                        "api_key=api-secret npsso=npsso-secret " +
                        "access_token=access-secret " +
                        "https://service.example/private?token=url-secret " +
                        new string('x', 160) + i);
                }
                catch (InvalidOperationException ex)
                {
                    failure = ex;
                }
                diagnostics.WriteException("Xbox", "Watcher.Poll", failure, severity: "Warning");
            }

            var files = Directory.GetFiles(dir, "events*.ndjson");
            True(files.Length is >= 2 and <= 3);
            True(File.Exists(Path.Combine(dir, "events.2.ndjson")));
            var all = string.Join(Environment.NewLine, files.Select(File.ReadAllText));
            foreach (var secret in new[]
                     {
                         "bearer-secret", "cookie-secret", "api-secret", "npsso-secret",
                         "access-secret", "url-secret", "https://service.example",
                     })
            {
                True(!all.Contains(secret, StringComparison.Ordinal));
            }
            True(all.Contains("[redacted", StringComparison.Ordinal));

            foreach (var line in files.SelectMany(File.ReadAllLines)
                         .Where(line => !string.IsNullOrWhiteSpace(line)))
            {
                using var entry = JsonDocument.Parse(line);
                var root = entry.RootElement;
                True(root.GetProperty("timestampUtc").GetString()?.Length > 0);
                Equal("0.35.4-check", root.GetProperty("version").GetString());
                Equal("Warning", root.GetProperty("severity").GetString());
                Equal("Xbox", root.GetProperty("platform").GetString());
                Equal("Watcher.Poll", root.GetProperty("operation").GetString());
                Equal(32, root.GetProperty("correlationId").GetString()?.Length ?? 0);
                True(root.GetProperty("exceptionType").GetString()?.Contains(
                    nameof(InvalidOperationException), StringComparison.Ordinal) == true);
                True(root.GetProperty("stackTrace").GetString()?.Length > 0);
            }
        }
        finally
        {
            TryDeleteDirectory(dir);
        }
        return Task.CompletedTask;
    }

    // M-12: the real platform failure paths take an injected sink and persist
    // structure only. Owner/account/library values and credential-shaped fields
    // are absent, while a bounded number of correlated reports remains useful.
    [SuppressMessage("Reliability", "CA2000", Justification =
        "Short-lived fixture handlers and clients are owned for the duration of this isolated check process.")]
    [SuppressMessage("Reliability", "CA2007", Justification =
        "The console check runner has no synchronization context to preserve.")]
    [SuppressMessage("Performance", "CA1849", Justification =
        "The deterministic check intentionally inspects the synchronous local file sink API.")]
    private static async Task CheckResponseShapeDiagnosticsAsync()
    {
        var dir = Path.Combine(
            Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        try
        {
            var diagnostics = new DiagnosticLog(
                dir, "0.35.4-check", maxEventLogBytes: 16 * 1024,
                maxEventArchives: 1, maxResponseReports: 2);
            var xboxBody =
                "{\"code\":200,\"content\":{\"state\":\"Online\",\"devices\":\"PrivateXboxValue\"," +
                "\"xuid\":76561199999999999,\"authorization\":\"Bearer xbox-secret\"," +
                "\"76561199999999999\":\"dynamic-key-value\"}}";
            var xbox = new OpenXblClient(
                new HttpClient(new StatusJsonHandler(HttpStatusCode.OK, xboxBody)),
                "fixture-key", diagnostics: diagnostics);
            for (var i = 0; i < 4; i++)
            {
                try
                {
                    await xbox.GetPresenceAsync("fixture-xuid");
                    True(false);
                }
                catch (XboxApiException ex)
                {
                    Equal(ApiFailureKind.MalformedResponse, ex.Kind);
                    True(ex.Message.Contains("reference", StringComparison.OrdinalIgnoreCase));
                }
            }

            using var psn = new PsnClient(
                new HttpClient(new StaticJsonHandler(
                    "{\"trophyTitles\":\"PrivatePlayStationValue\",\"npsso\":\"psn-secret\"}")),
                new PsnAuthenticator("fake", new HttpClient(PsnAuthResponses())), diagnostics);
            for (var i = 0; i < 4; i++)
            {
                try
                {
                    await psn.GetTrophyTitlesAsync();
                    True(false);
                }
                catch (PsnApiException ex)
                {
                    Equal(ApiFailureKind.MalformedResponse, ex.Kind);
                    True(ex.Message.Contains("reference", StringComparison.OrdinalIgnoreCase));
                }
            }

            var xboxReports = Directory.GetFiles(dir, "xbox-response*.json");
            var psnReports = Directory.GetFiles(dir, "playstation-response*.json");
            Equal(2, xboxReports.Length);
            Equal(2, psnReports.Length);
            var reports = string.Join(Environment.NewLine,
                xboxReports.Concat(psnReports).Select(File.ReadAllText));
            foreach (var value in new[]
                     {
                         "PrivateXboxValue", "76561199999999999", "xbox-secret",
                         "dynamic-key-value", "PrivatePlayStationValue", "psn-secret",
                     })
            {
                True(!reports.Contains(value, StringComparison.Ordinal));
            }
            True(reports.Contains("devices", StringComparison.Ordinal));
            True(reports.Contains("trophyTitles", StringComparison.Ordinal));
            True(reports.Contains("[sensitive-property]", StringComparison.Ordinal));
            True(reports.Contains("[data-key]", StringComparison.Ordinal));

            var correlations = xboxReports.Concat(psnReports)
                .Select(File.ReadAllText)
                .Select(text => JsonDocument.Parse(text))
                .ToList();
            try
            {
                var events = File.ReadAllText(Path.Combine(dir, "events.ndjson"));
                foreach (var report in correlations)
                {
                    var correlation = report.RootElement.GetProperty("correlationId").GetString();
                    True(correlation is not null && events.Contains(correlation, StringComparison.Ordinal));
                }
            }
            finally
            {
                foreach (var report in correlations) report.Dispose();
            }
        }
        finally
        {
            TryDeleteDirectory(dir);
        }
    }

    // M-12 App-layer guard: a fatal dispatcher fault is correlated and enters
    // bounded graceful close; diagnostics are directly openable; no client can
    // regress to writing legacy raw-response files.
    [SuppressMessage("Reliability", "CA2007", Justification =
        "The console check runner has no synchronization context to preserve.")]
    // Audit 2026-08 `storage-3` (Tier 4 item 30, fixed 14 August 2026). The finding was
    // priced LOW because the headline scenario — the forward-version refusal, whose message
    // literally tells the owner "Install a newer Achievement Tracker build; the cache was
    // not changed or reset" — needed a cache newer than the build, unreachable then. The
    // v16 bump made it REAL: any pre-v16 exe opening the live cache throws exactly that,
    // and the generic fatal dialog ("A serious interface error occurred") swallowed the one
    // message written for the moment. The README's updating section promises the refusal
    // "says so plainly", so this check keeps that promise honest.
    //
    // Deliberate breaks, one at a time: the inner-chain walk removed (a wrapped refusal
    // falls to the generic text); the handler's call to FatalDialogContent bypassed.
    private static Task CheckFatalDialogNamesCacheRefusalAsync()
    {
        // The refusal's own words reach the dialog — bare, and wrapped the way dispatcher
        // plumbing delivers it.
        var refusal = new CacheDatabaseException(
            "The local cache schema is version 99, but this build supports only version 16. " +
            "Install a newer Achievement Tracker build; the cache was not changed or reset.");
        var (text, title) = App.App.FatalDialogContent(refusal, "ref-1234");
        True(text.Contains("Install a newer Achievement Tracker build", StringComparison.Ordinal));
        True(text.Contains("ref-1234", StringComparison.Ordinal));
        True(!text.Contains("serious interface error", StringComparison.Ordinal));
        Equal("Achievement Tracker - cannot open its local data", title);

        var wrapped = new InvalidOperationException(
            "outer", new System.Reflection.TargetInvocationException(refusal));
        (text, title) = App.App.FatalDialogContent(wrapped, "ref-5678");
        True(text.Contains("Install a newer Achievement Tracker build", StringComparison.Ordinal));
        Equal("Achievement Tracker - cannot open its local data", title);

        // Anything else keeps the generic sentence and the generic title.
        (text, title) = App.App.FatalDialogContent(
            new InvalidOperationException("some UI fault"), "ref-9999");
        True(text.Contains("serious interface error", StringComparison.Ordinal));
        True(!text.Contains("Install a newer", StringComparison.Ordinal));
        Equal("Achievement Tracker - closing after an error", title);

        // Wiring: the fatal handler composes its dialog through this rule — sliced to the
        // handler's body so the pin cannot be satisfied elsewhere.
        var appSrc = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.App", "App.xaml.cs"));
        var handlerAt = appSrc.IndexOf(
            "private void OnDispatcherUnhandledException(", StringComparison.Ordinal);
        True(handlerAt >= 0);
        var composeAt = appSrc.IndexOf(
            "FatalDialogContent(args.Exception, correlationId);", handlerAt,
            StringComparison.Ordinal);
        True(composeAt >= 0 && composeAt - handlerAt < 1200);
        return Task.CompletedTask;
    }

    private static async Task CheckDiagnosticAppWiringAsync()
    {
        var root = FindRepositoryRoot();
        var app = await File.ReadAllTextAsync(Path.Combine(
            root, "src", "AchievementTracker.App", "App.xaml.cs"));
        var mainWindow = await File.ReadAllTextAsync(Path.Combine(
            root, "src", "AchievementTracker.App", "MainWindow.xaml"));
        var mainViewModel = await File.ReadAllTextAsync(Path.Combine(
            root, "src", "AchievementTracker.App", "ViewModels", "MainViewModel.cs"));
        var folder = await File.ReadAllTextAsync(Path.Combine(
            root, "src", "AchievementTracker.App", "DiagnosticFolder.cs"));
        var xboxClient = await File.ReadAllTextAsync(Path.Combine(
            root, "src", "AchievementTracker.Core", "Xbox", "OpenXblClient.cs"));
        var psnClient = await File.ReadAllTextAsync(Path.Combine(
            root, "src", "AchievementTracker.Core", "Psn", "PsnClient.cs"));

        True(app.Contains("DiagnosticLog.ConfigureForProcess", StringComparison.Ordinal));
        // Sweep 2026-08 P1 (0.52.55): App.xaml.cs holds THREE WriteException sites, and the two
        // secondary catches (Dispatcher.OpenDiagnostics, Dispatcher.GracefulClose) held the bare
        // needle green while the PRIMARY write — the only one that persists the ORIGINAL fault
        // and mints the correlation id — could be replaced by a bare Guid, leaving the crash
        // dialog quoting a reference that matches nothing in the log. Pin the primary's two
        // halves (the correlated assignment; the Fatal-severity original-fault argument shape,
        // which the GracefulClose catch does not share) and the dialog line that quotes it.
        True(app.Contains(
            "var correlationId = DiagnosticLog.Current.WriteException(",
            StringComparison.Ordinal));
        True(app.Contains(
            "\"Application\", \"Dispatcher\", args.Exception, severity: \"Fatal\")",
            StringComparison.Ordinal));
        True(app.Contains("Diagnostic reference: {correlationId}", StringComparison.Ordinal));
        True(app.Contains("args.Handled = true", StringComparison.Ordinal));
        // Sweep 2026-08 P7 (0.52.61): the re-entrancy guard is only live if BOTH halves
        // exist — the read that short-circuits a second fatal fault to Shutdown(-1) and
        // the arming set after it — but the bare needle was satisfied by the field
        // DECLARATION alone, so either half could be deleted (the set: the guard never
        // fires; the read: re-entrancy protection gone) with the pin green. Pin the
        // guard read tied to its immediate shutdown, then the arming set after it.
        var fatalGuard = app.IndexOf(
            "if (_handlingFatalDispatcherException)", StringComparison.Ordinal);
        True(fatalGuard >= 0);
        var fatalGuardExit = app.IndexOf("Shutdown(-1);", fatalGuard, StringComparison.Ordinal);
        True(fatalGuardExit >= 0 && fatalGuardExit - fatalGuard < 120);
        var fatalArm = app.IndexOf(
            "_handlingFatalDispatcherException = true;", fatalGuard, StringComparison.Ordinal);
        True(fatalArm >= 0);
        True(app.Contains("window.Close()", StringComparison.Ordinal));
        True(app.Contains("Shutdown(-1)", StringComparison.Ordinal));
        True(app.Contains("must close to protect", StringComparison.Ordinal));
        // The direct Open diagnostics action lives only in Settings > App Settings
        // (owner request, 0.35.10) — the main top bar must not re-grow the button.
        True(!mainWindow.Contains("Open diagnostics", StringComparison.Ordinal));
        True(!mainViewModel.Contains("OpenDiagnostics()", StringComparison.Ordinal));
        var settingsXaml = await File.ReadAllTextAsync(Path.Combine(
            root, "src", "AchievementTracker.App", "Views", "SettingsPanel.xaml"));
        True(settingsXaml.Contains("Content=\"Open diagnostics\"", StringComparison.Ordinal));
        True(settingsXaml.Contains("OpenDiagnosticsButton_Click", StringComparison.Ordinal));
        True(folder.Contains("DiagnosticLog.Current", StringComparison.Ordinal));
        True(folder.Contains("UseShellExecute = true", StringComparison.Ordinal));

        foreach (var source in new[] { xboxClient, psnClient })
        {
            True(!source.Contains("File.WriteAllText", StringComparison.Ordinal));
            True(!source.Contains("last-response.json", StringComparison.Ordinal));
        }

        foreach (var relative in new[]
                 {
                     Path.Combine("Xbox", "XboxWatcher.cs"),
                     Path.Combine("Psn", "PsnWatcher.cs"),
                     Path.Combine("Services", "UnlockWatcher.cs"),
                     Path.Combine("Services", "LibrarySyncService.cs"),
                 })
        {
            var source = await File.ReadAllTextAsync(Path.Combine(
                root, "src", "AchievementTracker.Core", relative));
            True(source.Contains("_diagnostics.WriteException", StringComparison.Ordinal));
        }
    }

    // Step 3b hardening after a live near-loss: pooled connections held the only
    // copy of recent writes in the WAL sidecar across the whole app lifetime.
    // Coordinated shutdown must close the pools so the final checkpoint lands
    // everything in the main database file.
    [SuppressMessage("Performance", "CA1849", Justification =
        "This deterministic check intentionally exercises the repository's synchronous SQLite policy.")]
    private static async Task CheckShutdownWalCheckpointAsync()
    {
        var dir = Path.Combine(
            Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "cache.db");
        Directory.CreateDirectory(dir);
        try
        {
            var cache = new CacheDb(path);
            cache.UpsertOwnedGames("steam", [new OwnedGame(7, "Checkpoint sentinel", 1, null)]);
            True(File.Exists(path + "-wal")); // pooled writes sit in the sidecar

            CacheDb.CloseAllConnections();
            True(!File.Exists(path + "-wal")); // final checkpoint ran and cleaned up

            // The main file alone (no sidecar) must now hold the write.
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                   {
                       DataSource = path,
                       Mode = SqliteOpenMode.ReadOnly,
                       Pooling = false,
                   }.ToString()))
            {
                connection.Open();
                using var read = connection.CreateCommand();
                read.CommandText = "SELECT name FROM steam_games_v2 WHERE app_id = 7;";
                Equal("Checkpoint sentinel", (string?)read.ExecuteScalar());
            }

            // Pin the App-layer wiring: coordinated shutdown checkpoints after the
            // last cache user is drained.
            var root = FindRepositoryRoot();
            var mainViewModel = await File.ReadAllTextAsync(Path.Combine(root,
                "src", "AchievementTracker.App", "ViewModels", "MainViewModel.cs"));
            var disposeAt = mainViewModel.IndexOf("public async ValueTask DisposeAsync", StringComparison.Ordinal);
            var checkpointAt = mainViewModel.IndexOf("CacheDb.CloseAllConnections()", StringComparison.Ordinal);
            True(disposeAt >= 0);
            True(checkpointAt > disposeAt);
        }
        finally
        {
            DeleteCheckDirectory(dir);
        }
    }

    // Deferred M-01 item closed in step 3b: the PlayStation authenticator owns a
    // SemaphoreSlim and must be disposable through the client that owns it.
    private static async Task CheckPsnDisposalAsync()
    {
        var auth = new PsnAuthenticator("fake", new HttpClient(PsnAuthResponses()));
        var client = new PsnClient(new HttpClient(new StaticJsonHandler("{}")), auth);
        client.Dispose();
        client.Dispose(); // double dispose stays safe

        // A disposed gate hit by an already-cancelled caller surfaces as that
        // cancellation (reconfigure/shutdown race)...
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            try
            {
                await auth.GetAccessTokenAsync(cancelled.Token);
                True(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        // ...but without cancellation a lifetime bug must stay visible.
        try
        {
            await auth.GetAccessTokenAsync();
            True(false);
        }
        catch (ObjectDisposedException)
        {
        }

        // Keep the App-layer ownership wiring pinned as source text (same pattern as the M-01
        // guard); the behavioral App reference is used only where it materially strengthens a test.
        var root = FindRepositoryRoot();
        var viewModel = await File.ReadAllTextAsync(Path.Combine(root,
            "src", "AchievementTracker.App", "ViewModels", "PsnViewModel.cs"));
        True(viewModel.Contains("_client?.Dispose()", StringComparison.Ordinal));
        var settings = await File.ReadAllTextAsync(Path.Combine(root,
            "src", "AchievementTracker.App", "Views", "SettingsPanel.xaml.cs"));
        True(settings.Contains("using var psnClient", StringComparison.Ordinal));

        // Sweep 2026-08 side finding, register item 16 (0.52.68): "no check pins PSN
        // client disposal on the SHUTDOWN path specifically." The legs above prove the
        // client disposes correctly and the view model owns a `_client?.Dispose()` —
        // but nothing held MainViewModel's dispose to actually REACHING
        // Psn.DisposeAsync(), so dropping that one line orphaned the authenticator's
        // SemaphoreSlim on every ordinary close with the whole suite green. Sliced to
        // the dispose body, with the drain-then-checkpoint order pinned: PSN disposes
        // after Xbox and BEFORE the WAL checkpoint (a cache user disposed after the
        // checkpoint could strand writes in the sidecar).
        var mainVm = await File.ReadAllTextAsync(Path.Combine(root,
            "src", "AchievementTracker.App", "ViewModels", "MainViewModel.cs"));
        var disposeHead = mainVm.IndexOf(
            "public async ValueTask DisposeAsync()", StringComparison.Ordinal);
        True(disposeHead >= 0);
        var disposeCheckpoint = mainVm.IndexOf(
            "CacheDb.CloseAllConnections();", disposeHead, StringComparison.Ordinal);
        True(disposeCheckpoint > disposeHead);
        var disposeBody = mainVm[disposeHead..disposeCheckpoint];
        var xboxDispose = disposeBody.IndexOf("await Xbox.DisposeAsync();", StringComparison.Ordinal);
        var psnDispose = disposeBody.IndexOf("await Psn.DisposeAsync();", StringComparison.Ordinal);
        True(xboxDispose >= 0 && psnDispose > xboxDispose);
    }
}

internal sealed class FailOncePsnSource(DateTimeOffset updated, int failuresBeforeSuccess = 1) : IPsnDataSource
{
    public int SnapshotCalls;

    public Task<PsnAccount> GetAccountAsync(CancellationToken ct = default) =>
        Task.FromResult(new PsnAccount("acct", "Player"));

    public Task<PsnPresence> GetPresenceAsync(string accountId, CancellationToken ct = default) =>
        Task.FromResult(new PsnPresence(false, null, null, null, null));

    public Task<IReadOnlyList<PsnGame>> GetTrophyTitlesAsync(
        int maxTitles = int.MaxValue, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<PsnGame>>
        ([
            new PsnGame("NPWR1_00", "trophy2", "Game", null, "PS5", updated, 50,
                new PsnTrophyCounts(2, 0, 0, 0), new PsnTrophyCounts(3, 0, 0, 0)),
        ]);

    public Task<IReadOnlyList<PsnPlayedTitle>> GetPlayedTitlesAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<PsnPlayedTitle>>([]);

    public Task<PsnSnapshot> GetTrophiesAsync(
        string npCommunicationId, string npServiceName, CancellationToken ct = default)
    {
        if (Interlocked.Increment(ref SnapshotCalls) <= failuresBeforeSuccess)
            throw new PsnApiException("scripted transient detail failure");
        return Task.FromResult(CreateSuccessfulSnapshot());
    }

    private static PsnSnapshot CreateSuccessfulSnapshot()
    {
        var defs = new List<PsnTrophyDef>
        {
            new(1, "bronze", "First", "", "", false, null),
            new(2, "bronze", "Second", "", "", false, null),
            new(3, "bronze", "Third", "", "", false, null),
        };
        var state = new Dictionary<int, PsnTrophyState>
        {
            [1] = new(1, true, DateTimeOffset.UtcNow.AddDays(-2), 40, null),
            [2] = new(2, true, DateTimeOffset.UtcNow, 20, null),
            [3] = new(3, false, null, 5, null),
        };
        return new PsnSnapshot("NPWR1_00", defs, state, DateTimeOffset.UtcNow);
    }
}

/// <summary>
/// Drives the watcher's 0.52.10 refusal-streak semantics: while armed, presence,
/// activity-titles and trophy-detail calls ALL refuse authentication — mirroring
/// reality, where a failed NPSSO mint fails every call rather than one endpoint.
/// One refusal per loop iteration (the throw aborts the iteration), so
/// <see cref="AuthFailuresRemaining"/> counts failing ITERATIONS. Re-armable;
/// int.MaxValue means "refuse until disarmed" and never decrements.
/// </summary>
internal sealed class AuthFlappyPsnSource(DateTimeOffset updated) : IPsnDataSource
{
    public int AuthFailuresRemaining;
    public int AuthRefusals;

    private void MaybeRefuse()
    {
        while (true)
        {
            var remaining = Volatile.Read(ref AuthFailuresRemaining);
            if (remaining <= 0) return;
            if (remaining == int.MaxValue
                || Interlocked.CompareExchange(
                    ref AuthFailuresRemaining, remaining - 1, remaining) == remaining)
            {
                Interlocked.Increment(ref AuthRefusals);
                throw new PsnApiException(
                    PsnApiException.ExpiredNpssoMessage, unauthorized: true);
            }
        }
    }

    public Task<PsnAccount> GetAccountAsync(CancellationToken ct = default) =>
        Task.FromResult(new PsnAccount("acct", "Player"));

    public Task<PsnPresence> GetPresenceAsync(string accountId, CancellationToken ct = default)
    {
        MaybeRefuse();
        return Task.FromResult(new PsnPresence(false, null, null, null, null));
    }

    public Task<IReadOnlyList<PsnGame>> GetTrophyTitlesAsync(
        int maxTitles = int.MaxValue, CancellationToken ct = default)
    {
        MaybeRefuse();
        return Task.FromResult<IReadOnlyList<PsnGame>>
        ([
            new PsnGame("NPWR1_00", "trophy2", "Game", null, "PS5", updated, 50,
                new PsnTrophyCounts(2, 0, 0, 0), new PsnTrophyCounts(3, 0, 0, 0)),
        ]);
    }

    public Task<IReadOnlyList<PsnPlayedTitle>> GetPlayedTitlesAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<PsnPlayedTitle>>([]);

    public Task<PsnSnapshot> GetTrophiesAsync(
        string npCommunicationId, string npServiceName, CancellationToken ct = default)
    {
        MaybeRefuse();
        return Task.FromResult(new PsnSnapshot(
            "NPWR1_00",
            [new PsnTrophyDef(1, "bronze", "First", "", "", false, null)],
            new Dictionary<int, PsnTrophyState>
            {
                [1] = new(1, true, DateTimeOffset.UtcNow.AddDays(-2), 40, null),
            },
            DateTimeOffset.UtcNow));
    }
}

/// <summary>Throws a fresh exception from the factory on every request (M-03 timeout simulation).</summary>
internal sealed class ThrowingHandler(Func<Exception> factory) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken) =>
        throw factory();
}

internal sealed class ScriptedImageHandler(
    Func<HttpRequestMessage, int, HttpResponseMessage> responder) : HttpMessageHandler
{
    public List<Uri> Requests { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request.RequestUri!);
        return Task.FromResult(responder(request, Requests.Count));
    }
}

/// <summary>First presence poll throws an un-normalized timeout; later polls succeed (M-03).</summary>
internal sealed class TimeoutOnceXboxSource : IXboxDataSource
{
    public int PresenceCalls;

    public Task<XboxAccount> GetAccountAsync(CancellationToken ct = default) =>
        Task.FromResult(new XboxAccount("xuid", "Player", null, 0));

    public Task<IReadOnlyList<XboxGame>> GetTitleHistoryAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<XboxGame>>([]);

    public Task<IReadOnlyDictionary<string, int>> GetPlaytimeMinutesAsync(
        string xuid, IReadOnlyCollection<string> titleIds, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyDictionary<string, int>>(new Dictionary<string, int>());

    public Task<XboxPresence> GetPresenceAsync(string xuid, CancellationToken ct = default)
    {
        if (Interlocked.Increment(ref PresenceCalls) == 1)
            throw new TaskCanceledException("simulated un-normalized timeout");
        return Task.FromResult(new XboxPresence(false, []));
    }

    public Task<XboxSnapshot> GetAchievementsAsync(
        string xuid, string titleId, int expectedTotal = 0, CancellationToken ct = default) =>
        Task.FromResult(new XboxSnapshot(titleId, [],
            new Dictionary<string, XboxAchievementState>(), DateTimeOffset.UtcNow));
}

/// <summary>First activity poll throws an un-normalized timeout; later polls succeed (M-03).</summary>
internal sealed class TimeoutOncePsnSource : IPsnDataSource
{
    public int TitleCalls;

    public Task<PsnAccount> GetAccountAsync(CancellationToken ct = default) =>
        Task.FromResult(new PsnAccount("acct", "Player"));

    public Task<PsnPresence> GetPresenceAsync(string accountId, CancellationToken ct = default) =>
        Task.FromResult(new PsnPresence(false, null, null, null, null));

    public Task<IReadOnlyList<PsnGame>> GetTrophyTitlesAsync(
        int maxTitles = int.MaxValue, CancellationToken ct = default)
    {
        if (Interlocked.Increment(ref TitleCalls) == 1)
            throw new TaskCanceledException("simulated un-normalized timeout");
        return Task.FromResult<IReadOnlyList<PsnGame>>([]);
    }

    public Task<IReadOnlyList<PsnPlayedTitle>> GetPlayedTitlesAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<PsnPlayedTitle>>([]);

    public Task<PsnSnapshot> GetTrophiesAsync(
        string npCommunicationId, string npServiceName, CancellationToken ct = default) =>
        Task.FromResult(new PsnSnapshot(npCommunicationId, [],
            new Dictionary<int, PsnTrophyState>(), DateTimeOffset.UtcNow));
}

// Serves the three-request Xbox 360 fallback sequence: the modern endpoint returns nothing (which
// is what sends GetAchievementsCoreAsync down the legacy route), the legacy title list carries the
// FULL definition set with every entry locked, and the x360 endpoint carries only the earned
// records. Deliberately declares no totalRecords/totalItemCount, so GetPagedAsync's shortfall
// guard stays out of the way and the merge itself is what is under test.
// Routes each OpenXBL request to a body chosen by its path, and counts requests so a check can
// prove the client stayed on the modern route instead of falling into the 3-request 360 fallback.
internal sealed class PathRoutedJsonHandler(Func<string, string> bodyForPath) : HttpMessageHandler
{
    public int RequestCount;
    public readonly List<string> Paths = [];

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref RequestCount);
        var path = request.RequestUri!.AbsolutePath;
        lock (Paths) Paths.Add(path);
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(bodyForPath(path), Encoding.UTF8, "application/json"),
        });
    }
}

internal sealed class Xbox360SequenceHandler : HttpMessageHandler
{
    public int RequestCount;

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref RequestCount);
        var path = request.RequestUri!.AbsolutePath;
        string body;
        if (path.Contains("/x360/", StringComparison.OrdinalIgnoreCase))
        {
            body = """
                {"achievements":[
                  {"id":10,"name":"Kept 360","unlocked":true,"timeUnlocked":"2023-11-14T22:13:20Z",
                   "gamerscore":100,"description":"d","lockedDescription":"l","imageId":1}
                ]}
                """;
        }
        else if (path.Contains("/title/", StringComparison.OrdinalIgnoreCase))
        {
            body = """
                {"achievements":[
                  {"id":10,"name":"Kept 360","unlocked":false,"gamerscore":100,
                   "description":"d","lockedDescription":"l","imageId":1},
                  {"id":11,"name":"Retired 360","unlocked":false,"gamerscore":100,
                   "description":"d","lockedDescription":"l","imageId":2}
                ]}
                """;
        }
        else
        {
            body = """{"achievements":[]}""";
        }

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        });
    }
}

/// <summary>
/// Steam's community achievements page as served since 16 October 2026 (0.55.97): the data the
/// page renders sits in a <c>valve-ssr-data</c> script whose <c>queryData</c> is JSON serialised
/// inside a string, holding the game's schema and the player's achievements as separate
/// queries keyed by game id. Shapes copied from a real page; values invented.
/// </summary>
internal static class SteamPageFixtures
{
    public static string AchievementsPage(
        uint appId,
        IEnumerable<(long Key, string ApiName, int? MaxProgress)> schema,
        IEnumerable<(long Key, bool? Unlocked, int? Progress)> player,
        uint? otherAppId = null)
    {
        const string steamId = "76561198000000001";
        var queries = new List<object>
        {
            new { queryKey = new object[] { "AOWarningCookie" }, queryHash = "", state = new { data = (object?)null } },
        };
        queries.AddRange(GameQueries(appId, schema, player, steamId));
        // Another game's data on the same page comes AFTER the right one, so a parser that
        // ignored the game id would end up reading it.
        if (otherAppId is { } other)
            queries.AddRange(GameQueries(other, [(256, "one", 100)], [(256, null, 99)], steamId));

        var queryData = JsonSerializer.Serialize(new { mutations = Array.Empty<object>(), queries });
        var ssr = JsonSerializer.Serialize(new
        {
            route = "/profiles/:steamid/achievements/:appid",
            renderContext = new { localizationSettings = new { }, queryData },
        });
        return "<!DOCTYPE html><html><head>" +
               $"<script type=\"application/json\" id=\"valve-ssr-data\" nonce=\"fixture\">{ssr}</script>" +
               "<script type=\"module\" src=\"https://cdn.example/ssr/app.js\" async=\"\"></script>" +
               "</head><body><div id=\"root\"></div></body></html>";
    }

    private static IEnumerable<object> GameQueries(
        uint appId,
        IEnumerable<(long Key, string ApiName, int? MaxProgress)> schema,
        IEnumerable<(long Key, bool? Unlocked, int? Progress)> player,
        string steamId)
    {
        var rows = schema.Select(r => new Dictionary<string, object?>
        {
            ["internal_key"] = r.Key,
            ["api_name"] = r.ApiName,
            ["name"] = r.ApiName.ToUpperInvariant(),
            ["description"] = "",
            ["hidden"] = false,
            ["archived"] = false,
            ["groupid"] = 0,
            ["min_progress"] = r.MaxProgress is null ? null : 0,
            ["max_progress"] = r.MaxProgress,
        }).ToArray();
        var mine = player.ToDictionary(
            p => p.Key.ToString(CultureInfo.InvariantCulture),
            p =>
            {
                var entry = new Dictionary<string, object?> { ["internal_key"] = p.Key };
                if (p.Unlocked is true)
                {
                    entry["unlocked"] = true;
                    entry["unlock_time"] = 1792160000;
                }
                if (p.Progress is { } progress) entry["progress"] = progress;
                return entry;
            });
        yield return new
        {
            queryKey = new object[] { "achievements", appId, "schema" },
            queryHash = "",
            state = new
            {
                data = new
                {
                    appid = appId,
                    language = "english",
                    groups = new[]
                    {
                        new
                        {
                            id = 0, name = "", archived = false, ispublic = true, developeronly = false,
                            dlcappid = 0, order = 0, achievements = rows,
                        },
                    },
                    schema_hash = 1,
                    schema_version = 1,
                },
                status = "success",
            },
        };
        yield return new
        {
            queryKey = new object[] { "achievements", appId, "user_achievements", steamId },
            queryHash = "",
            state = new
            {
                data = new
                {
                    appid = appId,
                    steamid = steamId,
                    achievements = mine,
                    groups = new Dictionary<string, object>(),
                    schema_hash = 1,
                },
                status = "success",
            },
        };
    }
}

/// <summary>
/// Serves the Steam community page, its XML feed and the keyless per-game schema from
/// fixtures, counting each. A null fixture answers 500.
/// </summary>
internal sealed class SteamCommunityFixtureHandler(
    string? page = null, string? keylessSchema = null, string? xmlFeed = null) : HttpMessageHandler
{
    public int PageRequests;
    public int KeylessRequests;
    public int FeedRequests;
    public string LastPagePath = "";
    public string LastPageQuery = "";
    public string LastKeylessQuery = "";

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        string? body;
        if (uri.Host.Equals("steamcommunity.com", StringComparison.OrdinalIgnoreCase) &&
            uri.Query.Contains("xml=1", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref FeedRequests);
            body = xmlFeed;
        }
        else if (uri.Host.Equals("steamcommunity.com", StringComparison.OrdinalIgnoreCase))
        {
            Interlocked.Increment(ref PageRequests);
            LastPagePath = uri.AbsolutePath;
            LastPageQuery = uri.Query;
            body = page;
        }
        else if (uri.AbsolutePath.Contains("IPlayerService/GetGameAchievements", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref KeylessRequests);
            LastKeylessQuery = uri.Query;
            body = keylessSchema;
        }
        else
        {
            body = null;
        }

        return Task.FromResult(body is null
            ? new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("") }
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8) });
    }
}

internal sealed class StatusJsonHandler(HttpStatusCode statusCode, string json) : HttpMessageHandler
{
    public int RequestCount;

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref RequestCount);
        return Task.FromResult(new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        });
    }
}

internal sealed class FlakyPlayerHandler(int failFirst) : HttpMessageHandler
{
    public int PlayerRequestCount;

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri?.AbsolutePath ?? "";
        if (path.Contains("GetPlayerAchievements", StringComparison.OrdinalIgnoreCase))
        {
            var n = Interlocked.Increment(ref PlayerRequestCount);
            if (n <= failFirst)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json"),
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"playerstats":{"success":true,"achievements":[{"apiname":"one","achieved":1,"unlocktime":1700000000}]}}""",
                    Encoding.UTF8, "application/json"),
            });
        }
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        });
    }
}

// 429s the first `failFirst` GetPlayerAchievements calls with a Retry-After (delta
// form), then serves a normal unlocked payload. Used to prove the auto-resume waits
// out Retry-After (D-H01).
internal sealed class RateLimitedPlayerHandler(int failFirst, TimeSpan retryAfter) : HttpMessageHandler
{
    public int PlayerRequestCount;

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri?.AbsolutePath ?? "";
        if (path.Contains("GetPlayerAchievements", StringComparison.OrdinalIgnoreCase))
        {
            var n = Interlocked.Increment(ref PlayerRequestCount);
            if (n <= failFirst)
            {
                var throttled = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json"),
                };
                throttled.Headers.RetryAfter = new RetryConditionHeaderValue(retryAfter);
                return Task.FromResult(throttled);
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"playerstats":{"success":true,"achievements":[{"apiname":"one","achieved":1,"unlocktime":1700000000}]}}""",
                    Encoding.UTF8, "application/json"),
            });
        }
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        });
    }
}

// Always answers 429 with a caller-supplied Retry-After header value, so the client's
// delta- and HTTP-date-form parsing can both be asserted (D-H01 support).
internal sealed class RetryAfterHandler(RetryConditionHeaderValue retryAfter) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        response.Headers.RetryAfter = retryAfter;
        return Task.FromResult(response);
    }
}

// Fails a given appId's first N GetPlayerAchievements calls (HTTP 500 = transient
// Service), then succeeds. Lets a check pick exactly which games fail and how many
// times, to exercise scattered-failure retry and partial completion (D-M01).
internal sealed class MappedPlayerHandler(IReadOnlyDictionary<uint, int> failTimes) : HttpMessageHandler
{
    private readonly Dictionary<uint, int> _attempts = new();
    public int PlayerRequestCount;

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri?.AbsolutePath ?? "";
        if (path.Contains("GetPlayerAchievements", StringComparison.OrdinalIgnoreCase))
        {
            Interlocked.Increment(ref PlayerRequestCount);
            var appId = ParseAppId(request.RequestUri?.Query ?? "");
            int soFar;
            lock (_attempts)
            {
                _attempts.TryGetValue(appId, out soFar);
                _attempts[appId] = soFar + 1;
            }
            if (failTimes.TryGetValue(appId, out var n) && soFar < n)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json"),
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"playerstats":{"success":true,"achievements":[{"apiname":"one","achieved":1,"unlocktime":1700000000}]}}""",
                    Encoding.UTF8, "application/json"),
            });
        }
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        });
    }

    internal static uint ParseAppId(string query)
    {
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.StartsWith("appid=", StringComparison.OrdinalIgnoreCase)
                && uint.TryParse(part.AsSpan("appid=".Length), out var id))
                return id;
        }
        return 0;
    }
}

/// <summary>
/// Answers the nominated app ids with one status code — a delisted app's 404, or an
/// account-wide 401 — and every other app with a single unlocked achievement. The point is
/// the CONTRAST: 404 and 401 are both non-transient, and the walk must treat them
/// completely differently.
/// </summary>
internal sealed class UnreadableAppHandler(
    HttpStatusCode status, IReadOnlyCollection<uint> failingAppIds) : HttpMessageHandler
{
    public int PlayerRequestCount;

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri?.AbsolutePath ?? "";
        if (path.Contains("GetPlayerAchievements", StringComparison.OrdinalIgnoreCase))
        {
            Interlocked.Increment(ref PlayerRequestCount);
            var appId = MappedPlayerHandler.ParseAppId(request.RequestUri?.Query ?? "");
            if (failingAppIds.Contains(appId))
            {
                return Task.FromResult(new HttpResponseMessage(status)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json"),
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"playerstats":{"success":true,"achievements":[{"apiname":"one","achieved":1,"unlocktime":1700000000}]}}""",
                    Encoding.UTF8, "application/json"),
            });
        }
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        });
    }
}

internal sealed class SteamFixtureHandler(bool playerUnlocked) : HttpMessageHandler
{
    public int PlayerRequestCount;

    // Local mode (0.54.16) must never touch the community pages — they sit behind the
    // same privacy wall as the player endpoint — so its checks pin this at zero.
    public int CommunityRequestCount;

    // The schema is the per-game, user-independent record: 0.52.54's corroboration consults it
    // before sealing a title with no stored evidence, and these three members let checks pin all
    // sides of that decision — how often it is paid (the count), a game that genuinely has no
    // achievements (Empty), and the corroborating call itself breaking (Fails).
    public int SchemaRequestCount;
    public volatile bool SchemaEmpty;
    public volatile bool SchemaFails;

    // Mutable so a check can flip the API from locked to unlocked mid-run,
    // mirroring Steam's servers accepting a locally detected unlock.
    public volatile bool PlayerUnlocked = playerUnlocked;

    // Steam answers "Requested app has no stats" for an owned title whose per-user stats it has
    // not materialised yet (first launch, or the window before the client's first upload). The
    // client turns that into an EMPTY player list BY DESIGN, so the schema's definitions and the
    // player state disagree and the provider raises its soft incomplete-snapshot failure. That is
    // the real, routine shape behind CR-14 — not a malformed body.
    public volatile bool PlayerStatsMissing;

    // Steam genuinely answers HTTP 403 with "Profile is not public" for a SINGLE app on a
    // demonstrably public profile — bug SDHJ9Z (a friend's first sync, 15 August 2026), whose
    // diagnostics show a live 505-game library walk and 520-row achievement loads either side of
    // it. Setting this to an appid refuses that one game and serves every other normally, which
    // is the exact shape that used to end the whole walk under an account-wide message.
    // 0 disables it (no real appid is 0).
    public volatile uint PrivacyFailsForAppId;

    // A genuinely private profile: Steam refuses EVERY app (STM-07's other half).
    public volatile bool PrivacyFailsForAll;

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri?.AbsolutePath ?? "";
        string body;
        string mediaType;
        if (request.RequestUri?.Host.Equals("steamcommunity.com", StringComparison.OrdinalIgnoreCase) == true)
        {
            Interlocked.Increment(ref CommunityRequestCount);
            body = "<html></html>";
            mediaType = "text/html";
        }
        else if (path.Contains("GetSchemaForGame", StringComparison.OrdinalIgnoreCase))
        {
            Interlocked.Increment(ref SchemaRequestCount);
            if (SchemaFails)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("", Encoding.UTF8, "text/plain"),
                });
            }
            body = SchemaEmpty
                ? """{"game":{}}"""
                : """
                  {"game":{"availableGameStats":{"achievements":[
                    {"name":"one","displayName":"One","description":"","hidden":0,"icon":"","icongray":""}
                  ]}}}
                  """;
            mediaType = "application/json";
        }
        else if (path.Contains("GetPlayerAchievements", StringComparison.OrdinalIgnoreCase))
        {
            Interlocked.Increment(ref PlayerRequestCount);
            if (PrivacyFailsForAll || PrivacyFailsForAppId != 0 &&
                request.RequestUri?.Query.Contains(
                    $"appid={PrivacyFailsForAppId}", StringComparison.OrdinalIgnoreCase) == true)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    Content = new StringContent(
                        """{"playerstats":{"success":false,"error":"Profile is not public"}}""",
                        Encoding.UTF8, "application/json"),
                });
            }
            if (PlayerStatsMissing)
            {
                body = """{"playerstats":{"success":false,"error":"Requested app has no stats"}}""";
            }
            else
            {
                var achieved = PlayerUnlocked ? 1 : 0;
                var unlockTime = PlayerUnlocked ? 1700000000 : 0;
                body = $$$"""
                    {"playerstats":{"success":true,"achievements":[
                      {"apiname":"one","achieved":{{{achieved}}},"unlocktime":{{{unlockTime}}}}
                    ]}}
                    """;
            }
            mediaType = "application/json";
        }
        else
        {
            body = """{"achievementpercentages":{"achievements":[{"name":"one","percent":10}]}}""";
            mediaType = "application/json";
        }

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, mediaType),
        });
    }
}

/// <summary>
/// STM-25: holds GetOwnedGames until released (honouring cancellation, which is how a
/// cancelled refresh shows) and passes every other request to the inner handler.
/// </summary>
internal sealed class GatedLibraryHandler(HttpMessageHandler inner) : HttpMessageHandler
{
    private readonly HttpMessageInvoker _inner = new(inner);
    private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public volatile bool LibraryRequested;
    public volatile bool LibraryCancelled;

    public void Release() => _gate.TrySetResult();

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri?.AbsolutePath.Contains("GetOwnedGames", StringComparison.OrdinalIgnoreCase) != true)
            return await _inner.SendAsync(request, cancellationToken);
        LibraryRequested = true;
        try
        {
            await _gate.Task.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            LibraryCancelled = true;
            throw;
        }
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"response":{"game_count":2,"games":[{"appid":440,"name":"Portal","playtime_forever":10},{"appid":620,"name":"Portal 2","playtime_forever":20}]}}""",
                Encoding.UTF8, "application/json"),
        };
    }
}

internal sealed class SteamProgressSequenceHandler(params (int One, int Two)[] progress) : HttpMessageHandler
{
    public int CommunityRequestCount;

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri?.AbsolutePath ?? "";
        string body;
        string mediaType;
        if (request.RequestUri?.Host.Equals("steamcommunity.com", StringComparison.OrdinalIgnoreCase) == true)
        {
            var requestNumber = Interlocked.Increment(ref CommunityRequestCount);
            var value = progress[Math.Min(requestNumber - 1, progress.Length - 1)];
            // Steam's achievements page as served since 16 October 2026 (0.55.97). The game id
            // comes from the request's own address, so a request to the retired address finds
            // no counters and these checks go red.
            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var appId = segments.Length == 4 && segments[2] == "achievements" &&
                        uint.TryParse(segments[3], out var parsed) ? parsed : 0u;
            body = SteamPageFixtures.AchievementsPage(appId,
                [(256, "one", 100), (257, "two", 200)],
                [(256, null, value.One), (257, null, value.Two)]);
            mediaType = "text/html";
        }
        else if (path.Contains("GetSchemaForGame", StringComparison.OrdinalIgnoreCase))
        {
            body = """
                {"game":{"availableGameStats":{"achievements":[
                  {"name":"one","displayName":"One","description":"","hidden":0,"icon":"","icongray":""},
                  {"name":"two","displayName":"Two","description":"","hidden":0,"icon":"","icongray":""}
                ]}}}
                """;
            mediaType = "application/json";
        }
        else if (path.Contains("GetPlayerAchievements", StringComparison.OrdinalIgnoreCase))
        {
            body = """
                {"playerstats":{"success":true,"achievements":[
                  {"apiname":"one","achieved":0,"unlocktime":0},
                  {"apiname":"two","achieved":0,"unlocktime":0}
                ]}}
                """;
            mediaType = "application/json";
        }
        else
        {
            body = """
                {"achievementpercentages":{"achievements":[
                  {"name":"one","percent":10},{"name":"two","percent":20}
                ]}}
                """;
            mediaType = "application/json";
        }

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, mediaType),
        });
    }
}

internal sealed class BlockingPsnSource(DateTimeOffset updated) : IPsnDataSource
{
    public int SnapshotCalls;

    public Task<PsnAccount> GetAccountAsync(CancellationToken ct = default) =>
        Task.FromResult(new PsnAccount("acct", "Player"));

    public Task<PsnPresence> GetPresenceAsync(string accountId, CancellationToken ct = default) =>
        Task.FromResult(new PsnPresence(false, null, null, null, null));

    public Task<IReadOnlyList<PsnGame>> GetTrophyTitlesAsync(
        int maxTitles = int.MaxValue, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<PsnGame>>([Program.PsnGameAt(updated, earnedBronze: 2)]);

    public Task<IReadOnlyList<PsnPlayedTitle>> GetPlayedTitlesAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<PsnPlayedTitle>>([]);

    public async Task<PsnSnapshot> GetTrophiesAsync(
        string npCommunicationId, string npServiceName, CancellationToken ct = default)
    {
        Interlocked.Increment(ref SnapshotCalls);
        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        return Program.PsnSnapshotWith(secondEarned: true);
    }
}

// M-13 timing seam: deterministic time for watcher checks. The watcher's
// utcNow/delay constructor seams route here, so a check single-steps the loop —
// one PumpAsync is exactly one iteration — and time moves only when the check
// advances it. File writes made while the loop is parked can never straddle a
// tick, which is what made the wall-clock versions of these checks intermittent
// (the 'expected 3, got 4' Steam-counter flake). Declare the clock BEFORE the
// `await using` watcher so the watcher's disposal (which unblocks the parked
// delay via cancellation) runs before the semaphores are disposed.
internal sealed class DeterministicWatcherClock : IDisposable
{
    private long _utcTicks = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).UtcTicks;
    private readonly SemaphoreSlim _tickGate = new(0);
    private readonly SemaphoreSlim _parked = new(0);

    public DateTimeOffset UtcNow() => new(Volatile.Read(ref _utcTicks), TimeSpan.Zero);

    public void Advance(TimeSpan by) => Interlocked.Add(ref _utcTicks, by.Ticks);

    // The watcher's delay seam: report the iteration finished (the loop is now
    // parked), then hold until the check releases the next tick.
    public async Task DelayAsync(TimeSpan duration, CancellationToken ct)
    {
        _parked.Release();
        await _tickGate.WaitAsync(ct);
    }

    // Bounded so a dead loop fails the check loudly instead of hanging the runner.
    public async Task WaitParkedAsync()
    {
        if (!await _parked.WaitAsync(TimeSpan.FromSeconds(5)))
            throw new InvalidOperationException("The watcher loop never parked on the tick gate.");
    }

    /// <summary>Releases a tick without waiting — for loops expected to have exited.</summary>
    public void ReleaseTick() => _tickGate.Release();

    /// <summary>Runs exactly one loop iteration and waits for it to finish.</summary>
    public async Task PumpAsync()
    {
        ReleaseTick();
        await WaitParkedAsync();
    }

    public void Dispose()
    {
        _tickGate.Dispose();
        _parked.Dispose();
    }
}

// Always fails presence with the classified expired-pass error, so the watcher's
// stop-for-renewal behavior can be asserted without HTTP (M-10).
internal sealed class AuthFailingXboxSource : IXboxDataSource
{
    public int PresenceCalls;

    public Task<XboxAccount> GetAccountAsync(CancellationToken ct = default) =>
        Task.FromResult(new XboxAccount("xuid", "Player", null, 0));

    public Task<IReadOnlyList<XboxGame>> GetTitleHistoryAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<XboxGame>>([]);

    public Task<IReadOnlyDictionary<string, int>> GetPlaytimeMinutesAsync(
        string xuid, IReadOnlyCollection<string> titleIds, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyDictionary<string, int>>(new Dictionary<string, int>());

    public Task<XboxPresence> GetPresenceAsync(string xuid, CancellationToken ct = default)
    {
        Interlocked.Increment(ref PresenceCalls);
        throw new XboxApiException(
            "OpenXBL says: \"Your API pass has expired.\" (code 28). Renew your API pass or " +
            "regenerate the key at xbl.io, then use Test & Save in Settings.",
            unauthorized: true);
    }

    public Task<XboxSnapshot> GetAchievementsAsync(
        string xuid, string titleId, int expectedTotal = 0, CancellationToken ct = default) =>
        throw new XboxApiException("unexpected achievement call", unauthorized: true);
}

/// <summary>PSR-14: a response body that sends nothing and never ends until cancelled.</summary>
internal sealed class StallingImageStream : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => 0; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        return 0;
    }
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
}
