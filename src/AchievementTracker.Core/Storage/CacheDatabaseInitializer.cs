using System.Globalization;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Data.Sqlite;

namespace AchievementTracker.Core.Storage;

/// <summary>
/// A cache initialization failure that must not be mistaken for ordinary cache
/// corruption. The message deliberately explains that the database was not
/// reset, so lock, permission, disk, and forward-version problems stay visible.
/// </summary>
public sealed class CacheDatabaseException : InvalidOperationException
{
    public CacheDatabaseException() { }

    public CacheDatabaseException(string message) : base(message) { }

    public CacheDatabaseException(string message, Exception innerException)
        : base(message, innerException) { }
}

internal sealed record CacheDatabaseInitialization(
    string ConnectionString,
    string? RecoveryWarning);

/// <summary>
/// Owns the SQLite lifecycle policy for the personal cache: integrity check,
/// verified backup recovery, WAL/busy handling, and numbered schema migrations.
/// </summary>
internal static class CacheDatabaseInitializer
{
    internal const int CurrentSchemaVersion = 25;
    internal const int BusyTimeoutMilliseconds = 5_000;

    private static readonly string[] RequiredTables =
    [
        "games",
        "achievement_defs",
        "player_achievements",
        "unlock_history",
        "pinned_achievements",
        "steam_games_v2",
        "steam_achievement_defs_v2",
        "steam_player_achievements_v2",
        "steam_unlock_history_v2",
        "steam_pinned_achievements_v2",
        "cache_metadata",
        "xbox_games_v2",
        "xbox_achievement_defs_v2",
        "xbox_player_achievements_v2",
        "xbox_unlock_history_v2",
        "xbox_pinned_achievements_v2",
        "psn_games",
        "psn_trophy_defs",
        "psn_player_trophies",
        "psn_unlock_history",
        "psn_pinned_trophies",
        "psn_trophy_groups",
        "xbox_content_batches",
        "steam_content_batches",
        "steam_achievement_flags",
        "xbox_achievement_flags",
        "psn_trophy_flags",
        "goals",
        "goal_items",
        "steam_provisional_unlocks",
        "rpcs3_games",
        "rpcs3_trophy_defs",
        "rpcs3_player_trophies",
        "rpcs3_unlock_history",
        "rpcs3_pinned_trophies",
        "rpcs3_trophy_groups",
        "rpcs3_trophy_flags",
    ];

    internal static CacheDatabaseInitialization Initialize(
        string dbPath,
        string? steamAccountIdForMigration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dbPath);
        var fullPath = Path.GetFullPath(dbPath);
        var backupPath = fullPath + ".bak";

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            var existedAtStartup = File.Exists(fullPath);
            var recovery = RecoveryResult.None;

            if (existedAtStartup && !IsHealthy(fullPath, readOnly: false))
                recovery = RecoverCorruptDatabase(fullPath, backupPath);

            var connectionString = BuildConnectionString(
                fullPath, SqliteOpenMode.ReadWriteCreate, pooling: true);
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            ConfigureConnection(connection);

            // Reject a newer-schema cache before any mutation — including the WAL
            // journal-mode switch — so "not changed" below stays literally true
            // (audit P2-L01).
            var startingVersion = ReadUserVersion(connection);
            if (startingVersion > CurrentSchemaVersion)
            {
                throw new CacheDatabaseException(
                    $"The local cache schema is version {startingVersion}, but this build supports " +
                    $"only version {CurrentSchemaVersion}. Install a newer Achievement Tracker build; " +
                    "the cache was not changed or reset.");
            }

            RequireWal(connection);

            var hasPendingMigrations = startingVersion < CurrentSchemaVersion;
            if (hasPendingMigrations && existedAtStartup && recovery.Kind == RecoveryKind.None)
                CreateVerifiedBackup(connection, backupPath);

            ApplyMigrations(connection, startingVersion);
            ValidateRequiredSchema(connection);
            MigrateLegacySteam(connection, steamAccountIdForMigration);
            RequireHealthy(connection);

            // Preserve the pre-migration backup through the first upgraded run.
            // Fresh/recovered/current databases can safely refresh it now. Unlike
            // the pre-migration backup above (the rollback copy migrations depend
            // on), a failed *refresh* of the last-known-good backup must not block
            // startup on a verified-healthy main database (audit P2-L02) — warn
            // and continue instead.
            var warning = recovery.Warning;
            if (!hasPendingMigrations || !existedAtStartup || recovery.Kind != RecoveryKind.None)
            {
                try
                {
                    CreateVerifiedBackup(connection, backupPath);
                }
                catch (Exception ex) when (
                    ex is SqliteException or IOException or UnauthorizedAccessException
                        or CacheDatabaseException)
                {
                    Services.DiagnosticLog.Current.WriteException(
                        "Application", "Cache.BackupRefresh", ex, severity: "Warning");
                    var backupWarning =
                        "The local cache loaded normally, but its backup file could not be " +
                        $"refreshed ({Path.GetFileName(backupPath)}). If this keeps happening, " +
                        "security software that restores or locks files (for example an " +
                        "antivirus ransomware-protection feature) may be interfering with the " +
                        $"cache folder. Detail: {ex.Message}";
                    warning = warning is null ? backupWarning : warning + "\n\n" + backupWarning;
                }
            }

            return new CacheDatabaseInitialization(connectionString, warning);
        }
        catch (CacheDatabaseException)
        {
            throw;
        }
        catch (Exception ex) when (
            ex is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            throw new CacheDatabaseException(
                $"Achievement Tracker could not prepare its local cache database at '{fullPath}'. " +
                "The cache was not reset. Close any other copy of the app, then check free disk " +
                $"space and this folder's permissions before trying again. Detail: {ex.Message}", ex);
        }
    }

    internal static void ConfigureConnection(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA busy_timeout = 5000;";
        command.ExecuteNonQuery();
    }

    private static string BuildConnectionString(
        string path,
        SqliteOpenMode mode,
        bool pooling = false) =>
        new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Pooling = pooling,
            DefaultTimeout = BusyTimeoutMilliseconds / 1_000,
        }.ToString();

    private static void RequireWal(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode = WAL;";
        var actual = Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (!string.Equals(actual, "wal", StringComparison.OrdinalIgnoreCase))
        {
            throw new CacheDatabaseException(
                $"SQLite did not enable WAL mode for the local cache (reported '{actual ?? "unknown"}'). " +
                "The cache was not reset.");
        }
    }

    private static int ReadUserVersion(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    [SuppressMessage("Security", "CA2100", Justification =
        "Each user_version command is a compile-time literal selected from the private migration sequence.")]
    private static void ApplyMigrations(SqliteConnection connection, int startingVersion)
    {
        for (var targetVersion = startingVersion + 1;
             targetVersion <= CurrentSchemaVersion;
             targetVersion++)
        {
            using var transaction = connection.BeginTransaction();
            try
            {
                switch (targetVersion)
                {
                    case 1:
                        CreateBaselineSchema(connection, transaction);
                        break;
                    case 2:
                        AddPsnCheckpoint(connection, transaction);
                        break;
                    case 3:
                        AddSteamCheckedLastPlayed(connection, transaction);
                        break;
                    case 4:
                        AddPlatformStateSynced(connection, transaction);
                        break;
                    case 5:
                        AddSteamAchievementSkip(connection, transaction);
                        break;
                    case 6:
                        AddLibraryMembership(connection, transaction);
                        break;
                    case 7:
                        AddXboxPlaytime(connection, transaction);
                        break;
                    case 8:
                        AddPsnPlaytime(connection, transaction);
                        break;
                    case 9:
                        AddSnapshotCompleteness(connection, transaction);
                        break;
                    case 10:
                        AddContentGrouping(connection, transaction);
                        break;
                    case 11:
                        AddContentBatchSeen(connection, transaction);
                        break;
                    case 12:
                        AddFlagsAndGoals(connection, transaction);
                        break;
                    case 13:
                        AddPlaySessions(connection, transaction);
                        break;
                    case 14:
                        AddLastRecap(connection, transaction);
                        break;
                    case 15:
                        AddRecapHistory(connection, transaction);
                        break;
                    case 16:
                        AddPerSessionRecapsAndProvisionalMarker(connection, transaction);
                        break;
                    case 17:
                        AddContentBatchWindow(connection, transaction);
                        break;
                    case 18:
                        AddContentBatchSortOffer(connection, transaction);
                        break;
                    case 19:
                        AddContentBatchSortRank(connection, transaction);
                        break;
                    case 20:
                        AddXboxProgressKind(connection, transaction);
                        break;
                    case 21:
                        AddRpcs3(connection, transaction);
                        break;
                    case 22:
                        AddContentChanges(connection, transaction);
                        break;
                    case 23:
                        AddXboxAchievementGroups(connection, transaction);
                        break;
                    case 24:
                        AddSteamAchievementSets(connection, transaction);
                        break;
                    case 25:
                        AddSteamCountedCounts(connection, transaction);
                        break;
                    default:
                        throw new CacheDatabaseException(
                            $"No cache migration is registered for schema version {targetVersion}.");
                }

                using var advance = connection.CreateCommand();
                advance.Transaction = transaction;
                advance.CommandText = targetVersion switch
                {
                    1 => "PRAGMA user_version = 1;",
                    2 => "PRAGMA user_version = 2;",
                    3 => "PRAGMA user_version = 3;",
                    4 => "PRAGMA user_version = 4;",
                    5 => "PRAGMA user_version = 5;",
                    6 => "PRAGMA user_version = 6;",
                    7 => "PRAGMA user_version = 7;",
                    8 => "PRAGMA user_version = 8;",
                    9 => "PRAGMA user_version = 9;",
                    10 => "PRAGMA user_version = 10;",
                    11 => "PRAGMA user_version = 11;",
                    12 => "PRAGMA user_version = 12;",
                    13 => "PRAGMA user_version = 13;",
                    14 => "PRAGMA user_version = 14;",
                    15 => "PRAGMA user_version = 15;",
                    16 => "PRAGMA user_version = 16;",
                    17 => "PRAGMA user_version = 17;",
                    18 => "PRAGMA user_version = 18;",
                    19 => "PRAGMA user_version = 19;",
                    20 => "PRAGMA user_version = 20;",
                    21 => "PRAGMA user_version = 21;",
                    22 => "PRAGMA user_version = 22;",
                    23 => "PRAGMA user_version = 23;",
                    24 => "PRAGMA user_version = 24;",
                    25 => "PRAGMA user_version = 25;",
                    _ => throw new CacheDatabaseException(
                        $"No cache version pragma is registered for schema version {targetVersion}."),
                };
                advance.ExecuteNonQuery();
                transaction.Commit();
            }
            catch (Exception ex) when (ex is not CacheDatabaseException)
            {
                throw new CacheDatabaseException(
                    $"Cache schema migration {targetVersion} failed and was rolled back. " +
                    "The previous schema version remains intact.", ex);
            }
        }
    }

    private static void CreateBaselineSchema(SqliteConnection connection, SqliteTransaction transaction)
    {
        Execute(connection, transaction, """
            CREATE TABLE IF NOT EXISTS games(
                app_id            INTEGER PRIMARY KEY,
                name              TEXT NOT NULL,
                playtime_minutes  INTEGER NOT NULL DEFAULT 0,
                icon_hash         TEXT,
                last_synced       INTEGER,
                last_played       INTEGER,
                ach_unlocked      INTEGER,
                ach_total         INTEGER,
                ach_synced        INTEGER,
                ach_attempted     INTEGER
            );
            CREATE TABLE IF NOT EXISTS achievement_defs(
                app_id         INTEGER NOT NULL,
                api_name       TEXT NOT NULL,
                display_name   TEXT NOT NULL,
                description    TEXT NOT NULL DEFAULT '',
                hidden         INTEGER NOT NULL DEFAULT 0,
                icon_url       TEXT NOT NULL DEFAULT '',
                icon_gray_url  TEXT NOT NULL DEFAULT '',
                global_percent REAL,
                PRIMARY KEY(app_id, api_name)
            );
            CREATE TABLE IF NOT EXISTS player_achievements(
                app_id           INTEGER NOT NULL,
                api_name         TEXT NOT NULL,
                unlocked         INTEGER NOT NULL DEFAULT 0,
                unlock_time      INTEGER,
                progress_current REAL,
                progress_target  REAL,
                PRIMARY KEY(app_id, api_name)
            );
            CREATE TABLE IF NOT EXISTS unlock_history(
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                app_id      INTEGER NOT NULL,
                api_name    TEXT NOT NULL,
                unlocked_at INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS pinned_achievements(
                app_id   INTEGER NOT NULL,
                api_name TEXT NOT NULL,
                PRIMARY KEY(app_id, api_name)
            );

            CREATE TABLE IF NOT EXISTS steam_games_v2(
                account_id TEXT NOT NULL,
                app_id INTEGER NOT NULL,
                name TEXT NOT NULL,
                playtime_minutes INTEGER NOT NULL DEFAULT 0,
                icon_hash TEXT,
                last_synced INTEGER,
                last_played INTEGER,
                ach_unlocked INTEGER,
                ach_total INTEGER,
                ach_synced INTEGER,
                ach_attempted INTEGER,
                PRIMARY KEY(account_id, app_id)
            );
            CREATE TABLE IF NOT EXISTS steam_achievement_defs_v2(
                account_id TEXT NOT NULL,
                app_id INTEGER NOT NULL,
                api_name TEXT NOT NULL,
                display_name TEXT NOT NULL,
                description TEXT NOT NULL DEFAULT '',
                hidden INTEGER NOT NULL DEFAULT 0,
                icon_url TEXT NOT NULL DEFAULT '',
                icon_gray_url TEXT NOT NULL DEFAULT '',
                global_percent REAL,
                PRIMARY KEY(account_id, app_id, api_name)
            );
            CREATE TABLE IF NOT EXISTS steam_player_achievements_v2(
                account_id TEXT NOT NULL,
                app_id INTEGER NOT NULL,
                api_name TEXT NOT NULL,
                unlocked INTEGER NOT NULL DEFAULT 0,
                unlock_time INTEGER,
                progress_current REAL,
                progress_target REAL,
                PRIMARY KEY(account_id, app_id, api_name)
            );
            CREATE TABLE IF NOT EXISTS steam_unlock_history_v2(
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                account_id TEXT NOT NULL,
                app_id INTEGER NOT NULL,
                api_name TEXT NOT NULL,
                unlocked_at INTEGER NOT NULL,
                UNIQUE(account_id, app_id, api_name)
            );
            CREATE TABLE IF NOT EXISTS steam_pinned_achievements_v2(
                account_id TEXT NOT NULL,
                app_id INTEGER NOT NULL,
                api_name TEXT NOT NULL COLLATE NOCASE,
                PRIMARY KEY(account_id, app_id, api_name)
            );
            CREATE TABLE IF NOT EXISTS cache_metadata(
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS xbox_games_v2(
                account_id   TEXT NOT NULL,
                title_id     TEXT NOT NULL,
                name         TEXT NOT NULL,
                icon_url     TEXT,
                last_played  INTEGER,
                ach_unlocked INTEGER NOT NULL DEFAULT 0,
                ach_total    INTEGER NOT NULL DEFAULT 0,
                score_earned INTEGER NOT NULL DEFAULT 0,
                score_total  INTEGER NOT NULL DEFAULT 0,
                last_synced  INTEGER,
                PRIMARY KEY(account_id, title_id)
            );
            CREATE TABLE IF NOT EXISTS xbox_achievement_defs_v2(
                account_id     TEXT NOT NULL,
                title_id       TEXT NOT NULL,
                achievement_id TEXT NOT NULL,
                scid           TEXT NOT NULL DEFAULT '',
                name           TEXT NOT NULL,
                description    TEXT NOT NULL DEFAULT '',
                locked_description TEXT NOT NULL DEFAULT '',
                secret         INTEGER NOT NULL DEFAULT 0,
                icon_url       TEXT NOT NULL DEFAULT '',
                gamerscore     INTEGER NOT NULL DEFAULT 0,
                rarity         REAL,
                PRIMARY KEY(account_id, title_id, achievement_id, scid)
            );
            CREATE TABLE IF NOT EXISTS xbox_player_achievements_v2(
                account_id     TEXT NOT NULL,
                title_id       TEXT NOT NULL,
                achievement_id TEXT NOT NULL,
                scid           TEXT NOT NULL DEFAULT '',
                state          TEXT NOT NULL,
                unlock_time    INTEGER,
                progress_current REAL,
                progress_target  REAL,
                PRIMARY KEY(account_id, title_id, achievement_id, scid)
            );
            CREATE TABLE IF NOT EXISTS xbox_unlock_history_v2(
                id             INTEGER PRIMARY KEY AUTOINCREMENT,
                account_id     TEXT NOT NULL,
                title_id       TEXT NOT NULL,
                achievement_id TEXT NOT NULL,
                scid           TEXT NOT NULL DEFAULT '',
                unlocked_at    INTEGER NOT NULL,
                detected_at    INTEGER NOT NULL,
                UNIQUE(account_id, title_id, achievement_id, scid)
            );
            CREATE TABLE IF NOT EXISTS xbox_pinned_achievements_v2(
                account_id TEXT NOT NULL,
                title_id   TEXT NOT NULL,
                state_key  TEXT NOT NULL COLLATE NOCASE,
                PRIMARY KEY(account_id, title_id, state_key)
            );

            CREATE TABLE IF NOT EXISTS psn_games(
                account_id   TEXT NOT NULL,
                np_comm_id   TEXT NOT NULL,
                service      TEXT NOT NULL DEFAULT 'trophy',
                name         TEXT NOT NULL,
                icon_url     TEXT,
                platform     TEXT NOT NULL DEFAULT '',
                last_updated INTEGER,
                progress     INTEGER NOT NULL DEFAULT 0,
                e_bronze INTEGER NOT NULL DEFAULT 0,
                e_silver INTEGER NOT NULL DEFAULT 0,
                e_gold INTEGER NOT NULL DEFAULT 0,
                e_platinum INTEGER NOT NULL DEFAULT 0,
                d_bronze INTEGER NOT NULL DEFAULT 0,
                d_silver INTEGER NOT NULL DEFAULT 0,
                d_gold INTEGER NOT NULL DEFAULT 0,
                d_platinum INTEGER NOT NULL DEFAULT 0,
                last_synced  INTEGER,
                PRIMARY KEY(account_id, np_comm_id)
            );
            CREATE TABLE IF NOT EXISTS psn_trophy_defs(
                account_id  TEXT NOT NULL,
                np_comm_id  TEXT NOT NULL,
                trophy_id   INTEGER NOT NULL,
                type        TEXT NOT NULL DEFAULT 'bronze',
                name        TEXT NOT NULL,
                detail      TEXT NOT NULL DEFAULT '',
                icon_url    TEXT NOT NULL DEFAULT '',
                hidden      INTEGER NOT NULL DEFAULT 0,
                progress_target REAL,
                PRIMARY KEY(account_id, np_comm_id, trophy_id)
            );
            CREATE TABLE IF NOT EXISTS psn_player_trophies(
                account_id  TEXT NOT NULL,
                np_comm_id  TEXT NOT NULL,
                trophy_id   INTEGER NOT NULL,
                earned      INTEGER NOT NULL DEFAULT 0,
                earned_at   INTEGER,
                rarity      REAL,
                progress_current REAL,
                PRIMARY KEY(account_id, np_comm_id, trophy_id)
            );
            CREATE TABLE IF NOT EXISTS psn_unlock_history(
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                account_id  TEXT NOT NULL,
                np_comm_id  TEXT NOT NULL,
                trophy_id   INTEGER NOT NULL,
                earned_at   INTEGER NOT NULL,
                detected_at INTEGER NOT NULL,
                UNIQUE(account_id, np_comm_id, trophy_id)
            );
            CREATE TABLE IF NOT EXISTS psn_pinned_trophies(
                account_id TEXT NOT NULL,
                np_comm_id TEXT NOT NULL,
                trophy_id  INTEGER NOT NULL,
                PRIMARY KEY(account_id, np_comm_id, trophy_id)
            );
            """);

        // Very early cache shapes predate these columns. Schema discovery is
        // explicit; failures are never reclassified as "already exists".
        AddColumnIfMissing(connection, transaction, "games", "last_played", "INTEGER");
        AddColumnIfMissing(connection, transaction, "games", "ach_unlocked", "INTEGER");
        AddColumnIfMissing(connection, transaction, "games", "ach_total", "INTEGER");
        AddColumnIfMissing(connection, transaction, "games", "ach_synced", "INTEGER");
        AddColumnIfMissing(connection, transaction, "games", "ach_attempted", "INTEGER");
        AddColumnIfMissing(connection, transaction, "player_achievements", "progress_current", "REAL");
        AddColumnIfMissing(connection, transaction, "player_achievements", "progress_target", "REAL");
    }

    private static void AddPsnCheckpoint(SqliteConnection connection, SqliteTransaction transaction)
    {
        if (!AddColumnIfMissing(
                connection, transaction, "psn_games", "checkpoint_updated", "INTEGER"))
            return;

        Execute(connection, transaction,
            "UPDATE psn_games SET checkpoint_updated = last_updated;");
    }

    private static void AddSteamCheckedLastPlayed(
        SqliteConnection connection,
        SqliteTransaction transaction)
    {
        if (!AddColumnIfMissing(
                connection, transaction, "steam_games_v2", "ach_checked_last_played", "INTEGER"))
            return;

        Execute(connection, transaction, """
            UPDATE steam_games_v2 SET ach_checked_last_played = last_played
            WHERE ach_synced IS NOT NULL AND last_played IS NOT NULL
              AND ach_synced >= last_played;
            """);
    }

    private static void AddSteamAchievementSkip(
        SqliteConnection connection,
        SqliteTransaction transaction)
    {
        // Owner request (20 July 2026): Steam serves a permanent 500 for some broken/delisted
        // apps, so those games re-queued daily forever. ach_fail_count tracks consecutive
        // transient check failures (any successful check resets it); ach_skip_reason is NULL,
        // 'auto' (threshold reached), or 'manual' (Settings). Deliberately not backfilled:
        // existing failing games start at zero and either cross the threshold again or are
        // skipped manually from Settings > Steam.
        AddColumnIfMissing(
            connection, transaction, "steam_games_v2", "ach_fail_count", "INTEGER NOT NULL DEFAULT 0");
        AddColumnIfMissing(
            connection, transaction, "steam_games_v2", "ach_skip_reason", "TEXT");
    }

    private static void AddLibraryMembership(
        SqliteConnection connection,
        SqliteTransaction transaction)
    {
        // M-11: last_seen is stamped only when a COMPLETE library response includes the row;
        // inactive_since is set when a complete response omits a previously cached row and
        // cleared when it returns. Deliberately not backfilled: NULL last_seen means "not yet
        // observed in a complete response since this migration" — membership we did not see
        // must not be claimed. Rows are never deleted; the flag is display metadata only.
        foreach (var table in new[] { "steam_games_v2", "xbox_games_v2", "psn_games" })
        {
            AddColumnIfMissing(connection, transaction, table, "last_seen", "INTEGER");
            AddColumnIfMissing(connection, transaction, table, "inactive_since", "INTEGER");
        }
    }

    private static void AddXboxPlaytime(
        SqliteConnection connection,
        SqliteTransaction transaction)
    {
        // Hours played (owner request, 25 July 2026): total minutes from the bulk
        // MinutesPlayed stats fetch. Deliberately nullable and not backfilled:
        // NULL means the stats service has never reported the title (Xbox 360-era
        // titles are omitted from its responses) and the UI shows no playtime
        // line. Title-history upserts never touch this column; the dedicated
        // update is monotonic so a service hiccup can never shrink stored hours.
        AddColumnIfMissing(connection, transaction, "xbox_games_v2", "playtime_minutes", "INTEGER");
    }

    private static void AddPsnPlaytime(
        SqliteConnection connection,
        SqliteTransaction transaction)
    {
        // Hours played, PlayStation half (owner request, 25 July 2026): minutes
        // matched from Sony's game-list feed by name+platform. Nullable and not
        // backfilled: NULL = no unambiguous game-list match (Sony tracks playtime
        // from the PS4 era onward, so PS3/Vita rows stay NULL) and the UI shows
        // no playtime line. Trophy-library upserts never touch this column; the
        // dedicated update is monotonic.
        AddColumnIfMissing(connection, transaction, "psn_games", "playtime_minutes", "INTEGER");
    }

    private static void AddSnapshotCompleteness(
        SqliteConnection connection,
        SqliteTransaction transaction)
    {
        // CR-12 follow-up (27 July 2026): remember whether the LAST saved snapshot for a title
        // could be read in full. Until now that fact lived only on the in-memory snapshot, so
        // every cache-loaded snapshot inherited XboxSnapshot/PsnSnapshot's `IsComplete = true`
        // default and the app forgot it the moment it saved — which silently disabled the two
        // guards built on it: the owner-visible "(partial …)" note never appeared on the cache
        // path, and the inflated-total correction's IsComplete gate was dead there.
        //
        // Backfilled to 1 deliberately. Every existing row was written before this column
        // existed, under rules where a partial response was saved as if complete; marking them
        // unknown would flag the owner's entire library on first launch, which is exactly the
        // cry-wolf outcome that makes a warning worthless. A real incomplete save re-marks its
        // own title on the next sync.
        if (AddColumnIfMissing(
                connection, transaction, "xbox_games_v2", "defs_complete", "INTEGER"))
        {
            Execute(connection, transaction,
                "UPDATE xbox_games_v2 SET defs_complete = 1 WHERE defs_complete IS NULL;");
        }

        if (AddColumnIfMissing(
                connection, transaction, "psn_games", "defs_complete", "INTEGER"))
        {
            Execute(connection, transaction,
                "UPDATE psn_games SET defs_complete = 1 WHERE defs_complete IS NULL;");
        }
    }

    private static void AddPlatformStateSynced(
        SqliteConnection connection,
        SqliteTransaction transaction)
    {
        // M-02: per-game full-state fetch time, separate from the library-metadata
        // `last_synced` the upserts stamp. Deliberately NOT backfilled: existing
        // rows' last_synced reflects library syncs, so copying it would advertise
        // cached achievement/trophy data as fresher than it is. NULL renders as
        // the honest no-age cached note and heals on the next real fetch.
        AddColumnIfMissing(connection, transaction, "xbox_games_v2", "state_synced", "INTEGER");
        AddColumnIfMissing(connection, transaction, "psn_games", "state_synced", "INTEGER");
    }

    private static void AddContentGrouping(
        SqliteConnection connection,
        SqliteTransaction transaction)
    {
        // DLC-separated achievement/trophy structure, Phase 0 (owner-directed
        // 30 July 2026; design record docs/DLC-SEPARATION-PLAN.md). Storage only —
        // nothing writes or reads these yet; later phases fill them layer by layer.
        //
        // psn_trophy_defs.group_id is Sony's per-trophy trophyGroupId ("default",
        // "001", …). NULL — deliberately not backfilled — means "not yet observed":
        // the value arrives free in the trophy walk the app already makes, so rows
        // heal as titles are re-fetched, and a NULL row renders exactly as today
        // (flat, ungrouped). psn_trophy_groups carries Sony's group names/icons,
        // fetched lazily per the resolved plan decision A.
        //
        // The batch tables give Xbox/Steam their dated content groups (source:
        // launch-split | delta | psn-import | manual). batch_id is per-title and
        // referenced by the defs tables' nullable batch_id; NULL = unassigned =
        // display flat, which IS the fail-safe the plan requires, so no backfill.
        Execute(connection, transaction, """
            CREATE TABLE IF NOT EXISTS psn_trophy_groups(
                account_id TEXT NOT NULL,
                np_comm_id TEXT NOT NULL,
                group_id   TEXT NOT NULL,
                name       TEXT NOT NULL DEFAULT '',
                icon_url   TEXT NOT NULL DEFAULT '',
                PRIMARY KEY(account_id, np_comm_id, group_id)
            );
            CREATE TABLE IF NOT EXISTS xbox_content_batches(
                account_id  TEXT NOT NULL,
                title_id    TEXT NOT NULL,
                batch_id    INTEGER NOT NULL,
                label       TEXT NOT NULL DEFAULT '',
                source      TEXT NOT NULL,
                observed_at INTEGER NOT NULL,
                PRIMARY KEY(account_id, title_id, batch_id)
            );
            CREATE TABLE IF NOT EXISTS steam_content_batches(
                account_id  TEXT NOT NULL,
                app_id      INTEGER NOT NULL,
                batch_id    INTEGER NOT NULL,
                label       TEXT NOT NULL DEFAULT '',
                source      TEXT NOT NULL,
                observed_at INTEGER NOT NULL,
                PRIMARY KEY(account_id, app_id, batch_id)
            );
            """);
        AddColumnIfMissing(connection, transaction, "psn_trophy_defs", "group_id", "TEXT");
        AddColumnIfMissing(connection, transaction, "xbox_achievement_defs_v2", "batch_id", "INTEGER");
        AddColumnIfMissing(connection, transaction, "steam_achievement_defs_v2", "batch_id", "INTEGER");
    }

    private static void AddContentBatchWindow(
        SqliteConnection connection,
        SqliteTransaction transaction)
    {
        // Schema v17 (0.54.42, the DLC sorter): a delta batch records when the app had
        // previously checked the game, so the batch's rows are known to have appeared
        // between that check and the observation — the window the sorter matches store
        // release dates against. Nullable and unfilled for every batch that already exists:
        // an old batch simply has no window and is sorted by name matching alone.
        AddColumnIfMissing(connection, transaction, "steam_content_batches", "window_start", "INTEGER");
        AddColumnIfMissing(connection, transaction, "xbox_content_batches", "window_start", "INTEGER");
    }

    private static void AddSteamCountedCounts(
        SqliteConnection connection,
        SqliteTransaction transaction)
    {
        // Schema v25 (0.55.104, docs/STEAM-SETS-COUNTING-PLAN.md): "counts follow Steam". The raw
        // counts stay as they were (monotonic, what Steam lists); beside them a DERIVED pair, the
        // achievements Steam counts (not archived, in a set the player can earn), assigned by
        // CacheDb.RecountSteamGame. NULL = no set data, so every reader falls back to the raw
        // pair. Plus the community page's per-set verdict for the player. Additive only.
        AddColumnIfMissing(connection, transaction, "steam_games_v2", "counted_unlocked", "INTEGER");
        AddColumnIfMissing(connection, transaction, "steam_games_v2", "counted_total", "INTEGER");
        Execute(connection, transaction, """
            CREATE TABLE IF NOT EXISTS steam_set_progress(
                account_id  TEXT NOT NULL,
                app_id      INTEGER NOT NULL,
                group_id    INTEGER NOT NULL,
                achievable  INTEGER NOT NULL DEFAULT 0,
                completed   INTEGER NOT NULL DEFAULT 0,
                is_complete INTEGER NOT NULL DEFAULT 0,
                fetched_at  INTEGER NOT NULL,
                PRIMARY KEY(account_id, app_id, group_id)
            );
            """);
    }

    private static void AddSteamAchievementSets(
        SqliteConnection connection,
        SqliteTransaction transaction)
    {
        // Schema v24 (0.55.102): Steam's achievement sets (live for everyone from 11 November
        // 2026; docs/STEAM-ACHIEVEMENT-SETS-RESEARCH.md). Per game: when the keyless schema was
        // last read and whether the developer has named sets, the sets themselves, and each
        // achievement's set and archived flag. Replaced whole on every successful read; a
        // failed read writes nothing. Additive only; nothing existing is touched.
        Execute(connection, transaction, """
            CREATE TABLE IF NOT EXISTS steam_set_fetches(
                account_id     TEXT NOT NULL,
                app_id         INTEGER NOT NULL,
                fetched_at     INTEGER NOT NULL,
                has_named_sets INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY(account_id, app_id)
            );
            CREATE TABLE IF NOT EXISTS steam_achievement_sets(
                account_id  TEXT NOT NULL,
                app_id      INTEGER NOT NULL,
                group_id    INTEGER NOT NULL,
                name        TEXT NOT NULL DEFAULT '',
                dlc_app_id  INTEGER NOT NULL DEFAULT 0,
                ordinal     INTEGER NOT NULL DEFAULT 0,
                archived    INTEGER NOT NULL DEFAULT 0,
                total       INTEGER NOT NULL DEFAULT 0,
                needed      INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY(account_id, app_id, group_id)
            );
            CREATE TABLE IF NOT EXISTS steam_achievement_set_members(
                account_id TEXT NOT NULL,
                app_id     INTEGER NOT NULL,
                api_name   TEXT NOT NULL COLLATE NOCASE,
                group_id   INTEGER NOT NULL,
                archived   INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY(account_id, app_id, api_name)
            );
            """);
    }

    private static void AddXboxAchievementGroups(
        SqliteConnection connection,
        SqliteTransaction transaction)
    {
        // Schema v23 (0.55.28): the Xbox "Mythic" groundwork (docs/XBOX-MYTHIC-RESEARCH.md). A
        // per-title stamp of when group data was asked for and whether the server sent any,
        // the groups with Microsoft's own completion verdict (never recomputed here), and
        // their memberships. Replaced whole on every save; nothing displays from these tables
        // until the server sends real group data (owner decision, 24 September 2026).
        // Additive only; nothing existing is touched.
        Execute(connection, transaction, """
            CREATE TABLE IF NOT EXISTS xbox_group_fetches(
                account_id         TEXT NOT NULL,
                title_id           TEXT NOT NULL,
                fetched_at         INTEGER NOT NULL,
                source             TEXT NOT NULL,
                group_ids_present  INTEGER NOT NULL DEFAULT 0,
                completion_present INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY(account_id, title_id)
            );
            CREATE TABLE IF NOT EXISTS xbox_achievement_groups(
                account_id     TEXT NOT NULL,
                title_id       TEXT NOT NULL,
                group_id       TEXT NOT NULL,
                ordinal        INTEGER NOT NULL DEFAULT 0,
                group_type     TEXT NOT NULL DEFAULT '',
                is_complete    INTEGER NOT NULL DEFAULT 0,
                completed_time INTEGER,
                group_total    INTEGER NOT NULL DEFAULT 0,
                group_unlocked INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY(account_id, title_id, group_id)
            );
            CREATE TABLE IF NOT EXISTS xbox_achievement_group_members(
                account_id     TEXT NOT NULL,
                title_id       TEXT NOT NULL,
                group_id       TEXT NOT NULL,
                achievement_id TEXT NOT NULL,
                unlocked       INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY(account_id, title_id, group_id, achievement_id)
            );
            """);
    }

    private static void AddContentChanges(
        SqliteConnection connection,
        SqliteTransaction transaction)
    {
        // Schema v22 (0.55.26): the content-detection leftovers. One table for every platform
        // (the platform is a column, the way the unlock feed names them: Steam, Xbox,
        // PlayStation, RPCS3): what a sync found renamed, re-described, removed or added, with
        // the old and new texts, so the pane's Changes popup can say it and the unlock history
        // can keep naming a removed achievement. Additive only; nothing existing is touched.
        Execute(connection, transaction, """
            CREATE TABLE IF NOT EXISTS content_changes(
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                platform    TEXT NOT NULL,
                account_id  TEXT NOT NULL,
                game_key    TEXT NOT NULL,
                item_key    TEXT NOT NULL,
                item_name   TEXT NOT NULL,
                kind        TEXT NOT NULL,
                old_value   TEXT,
                new_value   TEXT,
                observed_at INTEGER NOT NULL,
                seen        INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS ix_content_changes_game
                ON content_changes(platform, account_id, game_key, observed_at);
            """);
    }

    private static void AddRpcs3(
        SqliteConnection connection,
        SqliteTransaction transaction)
    {
        // Schema v21 (0.55.12): RPCS3 trophy tracking (owner request 21 September 2026: "its
        // own tab, it should not be linked to the playstation tab at all"). Its OWN seven
        // tables, the psn_* shapes minus what a local emulator cannot supply (no rarity, no
        // progress counters, no icon URLs: icons are files in the set's folder). Keeping them
        // apart is also what removes the NPWR collision: the same game can sit in psn_games
        // from a real console and here, and neither may touch the other's rows or totals.
        // account_id is the RPCS3 profile folder ("00000001"). A trophy set is keyed by its
        // folder name (NPWR00501_00). serial and game_name are NULL until the set is LINKED to
        // its disc serial: nothing on disk carries that link, it is learned while the game runs.
        // Additive only, so every existing row of every other table is untouched.
        Execute(connection, transaction, """
            CREATE TABLE IF NOT EXISTS rpcs3_games(
                account_id   TEXT NOT NULL,
                np_comm_id   TEXT NOT NULL,
                title_name   TEXT NOT NULL,
                serial       TEXT,
                game_name    TEXT,
                set_version  TEXT NOT NULL DEFAULT '',
                last_updated INTEGER,
                e_bronze INTEGER NOT NULL DEFAULT 0,
                e_silver INTEGER NOT NULL DEFAULT 0,
                e_gold INTEGER NOT NULL DEFAULT 0,
                e_platinum INTEGER NOT NULL DEFAULT 0,
                d_bronze INTEGER NOT NULL DEFAULT 0,
                d_silver INTEGER NOT NULL DEFAULT 0,
                d_gold INTEGER NOT NULL DEFAULT 0,
                d_platinum INTEGER NOT NULL DEFAULT 0,
                playtime_minutes INTEGER,
                last_played  INTEGER,
                last_synced  INTEGER,
                last_seen    INTEGER,
                inactive_since INTEGER,
                PRIMARY KEY(account_id, np_comm_id)
            );
            CREATE TABLE IF NOT EXISTS rpcs3_trophy_defs(
                account_id  TEXT NOT NULL,
                np_comm_id  TEXT NOT NULL,
                trophy_id   INTEGER NOT NULL,
                type        TEXT NOT NULL DEFAULT 'bronze',
                name        TEXT NOT NULL,
                detail      TEXT NOT NULL DEFAULT '',
                hidden      INTEGER NOT NULL DEFAULT 0,
                group_id    TEXT,
                PRIMARY KEY(account_id, np_comm_id, trophy_id)
            );
            CREATE TABLE IF NOT EXISTS rpcs3_player_trophies(
                account_id  TEXT NOT NULL,
                np_comm_id  TEXT NOT NULL,
                trophy_id   INTEGER NOT NULL,
                earned      INTEGER NOT NULL DEFAULT 0,
                earned_at   INTEGER,
                PRIMARY KEY(account_id, np_comm_id, trophy_id)
            );
            CREATE TABLE IF NOT EXISTS rpcs3_unlock_history(
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                account_id  TEXT NOT NULL,
                np_comm_id  TEXT NOT NULL,
                trophy_id   INTEGER NOT NULL,
                earned_at   INTEGER NOT NULL,
                detected_at INTEGER NOT NULL,
                UNIQUE(account_id, np_comm_id, trophy_id)
            );
            CREATE TABLE IF NOT EXISTS rpcs3_pinned_trophies(
                account_id TEXT NOT NULL,
                np_comm_id TEXT NOT NULL,
                trophy_id  INTEGER NOT NULL,
                PRIMARY KEY(account_id, np_comm_id, trophy_id)
            );
            CREATE TABLE IF NOT EXISTS rpcs3_trophy_groups(
                account_id TEXT NOT NULL,
                np_comm_id TEXT NOT NULL,
                group_id   TEXT NOT NULL,
                name       TEXT NOT NULL DEFAULT '',
                PRIMARY KEY(account_id, np_comm_id, group_id)
            );
            CREATE TABLE IF NOT EXISTS rpcs3_trophy_flags(
                account_id TEXT NOT NULL,
                np_comm_id TEXT NOT NULL,
                trophy_id  INTEGER NOT NULL,
                flag       TEXT NOT NULL,
                PRIMARY KEY(account_id, np_comm_id, trophy_id, flag)
            );
            CREATE INDEX IF NOT EXISTS ix_rpcs3_games_serial
                ON rpcs3_games(account_id, serial);
            """);
        // The serial index is deliberately NOT unique: one disc can carry several trophy sets
        // (a collection's games each have their own), so several rows may share a serial.
    }

    private static void AddXboxProgressKind(
        SqliteConnection connection,
        SqliteTransaction transaction)
    {
        // Schema v20 (0.54.50): how to read a row's progress pair — NULL = higher is better
        // (every row written before this), 'minimum' = lower is better (a par time against
        // the par, probe-settled on Halo: The Master Chief Collection, 8 September 2026),
        // 'count' = requirements met of requirements in all. Existing rows keep NULL and read
        // exactly as they always did until the next fetch rewrites them with the kind.
        AddColumnIfMissing(connection, transaction, "xbox_player_achievements_v2", "progress_kind", "TEXT");
    }

    private static void AddContentBatchSortRank(
        SqliteConnection connection,
        SqliteTransaction transaction)
    {
        // Schema v19 (0.54.48): the order the owner leaves the sorter's sections in is the
        // order the achievement list shows the groups (his ask, 8 September 2026: the oldest
        // DLC at the top, the newest at the bottom). NULL = no order chosen yet, and the list
        // falls back to the batch id, which is creation order — exactly what every existing
        // cache showed before, so the upgrade changes nothing on screen.
        AddColumnIfMissing(connection, transaction, "steam_content_batches", "sort_rank", "INTEGER");
        AddColumnIfMissing(connection, transaction, "xbox_content_batches", "sort_rank", "INTEGER");
    }

    private static void AddContentBatchSortOffer(
        SqliteConnection connection,
        SqliteTransaction transaction)
    {
        // Schema v18 (0.54.44): the DLC sorter's automatic offer is a per-batch state that
        // outlives a closed dialog (owner decision, 8 September 2026: X and "Not now" only
        // postpone). 0 = the sorter still owes the user a look at this batch when the game
        // opens; 1 = settled, by Confirm, by "Don't ask for this game", by a rename, or by
        // predating the rule. Backfilled to 1 on upgrade for the reason `seen` was: every
        // "Title Update" batch that already exists was offered once under the old rule or
        // predates the sorter, and the right-click menus reach it; only batches CREATED from
        // here on are born pending, so the upgrade opens the sorter on nothing.
        if (AddColumnIfMissing(connection, transaction, "steam_content_batches", "sort_settled", "INTEGER"))
        {
            Execute(connection, transaction,
                "UPDATE steam_content_batches SET sort_settled = 1 WHERE sort_settled IS NULL;");
        }
        if (AddColumnIfMissing(connection, transaction, "xbox_content_batches", "sort_settled", "INTEGER"))
        {
            Execute(connection, transaction,
                "UPDATE xbox_content_batches SET sort_settled = 1 WHERE sort_settled IS NULL;");
        }
    }

    private static void AddContentBatchSeen(
        SqliteConnection connection,
        SqliteTransaction transaction)
    {
        // DLC separation follow-up (owner question, 30 July 2026: "what happens
        // if i miss the toast?"): a durable per-batch `seen` flag drives the
        // game-row glow. Backfilled to 1 on upgrade — batches that already
        // existed before the glow shipped must not light up the whole library
        // retroactively; only batches CREATED unseen (new deltas) glow. The
        // unseen predicate everywhere is COALESCE(seen, 1) != 1, so only an
        // explicit 0 ever glows.
        if (AddColumnIfMissing(connection, transaction, "steam_content_batches", "seen", "INTEGER"))
        {
            Execute(connection, transaction,
                "UPDATE steam_content_batches SET seen = 1 WHERE seen IS NULL;");
        }
        if (AddColumnIfMissing(connection, transaction, "xbox_content_batches", "seen", "INTEGER"))
        {
            Execute(connection, transaction,
                "UPDATE xbox_content_batches SET seen = 1 WHERE seen IS NULL;");
        }
    }

    private static void AddLastRecap(
        SqliteConnection connection,
        SqliteTransaction transaction)
    {
        // The finished recap card survives a restart (owner request, 2 August 2026, straight
        // after v13: "if the recap isn't saved then yes i want that to persist just incase").
        // v13 made in-flight SESSIONS durable; the completed card was still memory-only, so
        // closing the app emptied the Recap tab even though the session had ended properly.
        //
        // ONE row, enforced by a constant primary key: the tab shows the last session and
        // only the last, so a second row could only ever be stale.
        //
        // Only the SESSION facts are stored, not the rendered card. Everything else the card
        // shows — lifetime counts, artwork, the platform label, the platinum — is rebuilt
        // from the library on load, so a card restored tomorrow reflects the library as it is
        // then rather than a frozen copy, and nothing here has to be migrated when the card
        // gains a field.
        Execute(connection, transaction, """
            CREATE TABLE IF NOT EXISTS last_recap(
                id INTEGER NOT NULL PRIMARY KEY CHECK (id = 1),
                platform TEXT NOT NULL,
                game_key TEXT,
                game_name TEXT NOT NULL,
                started_at INTEGER NOT NULL,
                ended_at INTEGER NOT NULL,
                duration_seconds INTEGER NOT NULL,
                unlocks INTEGER NOT NULL,
                score INTEGER,
                completion_before REAL NOT NULL,
                completion_after REAL NOT NULL,
                platinum_earned INTEGER NOT NULL,
                groups_completed TEXT
            );
            """);
    }

    private static void AddRecapHistory(
        SqliteConnection connection,
        SqliteTransaction transaction)
    {
        // A short history of recaps (owner request, 2 August 2026: "say i play Destiny for a
        // bit, then jump to Halo, the Destiny recap will be gone, so can we keep like 3 as a
        // backup?"). v14's single row was deliberate — the tab showed the last session and
        // only the last — so this replaces it rather than extending it.
        //
        // IDENTITY IS THE GAME, not the session: "platform|game_key" (falling back to the
        // name for a card recorded without a key). A newer session for the same game REPLACES
        // its own entry, which is the interaction that must not be missed — with the
        // 90-second provisional card (0.51.37), one evening of Destiny error-code restarts
        // would otherwise fill every slot with revisions of a single session and evict the
        // other games the owner actually wanted kept.
        //
        // `seen` is per entry, because the owner asked for this precisely so a card he never
        // opened is not lost; the tab dot stays until none are unseen.
        Execute(connection, transaction, """
            CREATE TABLE IF NOT EXISTS session_recaps(
                identity TEXT NOT NULL PRIMARY KEY,
                platform TEXT NOT NULL,
                game_key TEXT,
                game_name TEXT NOT NULL,
                started_at INTEGER NOT NULL,
                ended_at INTEGER NOT NULL,
                duration_seconds INTEGER NOT NULL,
                unlocks INTEGER NOT NULL,
                score INTEGER,
                completion_before REAL NOT NULL,
                completion_after REAL NOT NULL,
                platinum_earned INTEGER NOT NULL,
                groups_completed TEXT,
                seen INTEGER NOT NULL DEFAULT 0
            );
            """);

        // Carry the stored card across rather than starting empty: the owner may have a
        // session waiting he has not looked at. It arrives SEEN, because v14's restore path
        // deliberately did not re-arm the dot for a card that had already been presented.
        if (HasTable(connection, "last_recap"))
        {
            Execute(connection, transaction, """
                INSERT OR IGNORE INTO session_recaps(
                    identity, platform, game_key, game_name, started_at, ended_at,
                    duration_seconds, unlocks, score, completion_before, completion_after,
                    platinum_earned, groups_completed, seen)
                SELECT platform || '|' || COALESCE(game_key, game_name),
                       platform, game_key, game_name, started_at, ended_at,
                       duration_seconds, unlocks, score, completion_before, completion_after,
                       platinum_earned, groups_completed, 1
                FROM last_recap;
                """);
            // Dropped, not left behind: a table nothing reads is the orphaned-consumer shape
            // this project's own audit hunts for, and two stores for one card could disagree.
            Execute(connection, transaction, "DROP TABLE last_recap;");
        }
    }

    private static void AddPerSessionRecapsAndProvisionalMarker(
        SqliteConnection connection,
        SqliteTransaction transaction)
    {
        // The single v16 bump both 13 August designs share (owner order 14 Aug 2026:
        // "Go do items 22 and 23b").
        //
        // RECAP ARCHIVE (register item 22): the stored identity gains the session's start
        // stamp, so a second session of the same game takes its OWN row instead of
        // replacing the first — per-SESSION storage, unlimited retention (SaveRecap's
        // prune is gone; the PICKER now derives its old 3-plus-newest-per-platform view
        // per game at read time, so the Recap tab behaves exactly as before). Existing
        // rows carry over with rewritten identities — "start clean from ship day, current
        // recaps carried over; NO backfill", his chosen option. One row per game exists
        // pre-v16, so the rewrite cannot collide.
        Execute(connection, transaction, """
            UPDATE session_recaps
            SET identity = platform || '|' || COALESCE(game_key, game_name) || '|' || started_at;
            """);

        // FIX B (register item 23b, queued 13 Aug on his "queue B for later"): the durable
        // twin of SteamProvisionalUnlocks' in-memory pending set. A restart used to lose
        // only the CAVEAT — the unlock itself is durable and monotonic — so the row read
        // "Unlocked" with no "syncing to Steam…" note and the confirm sweep forgot it.
        // Rows are written atomically inside RecordLocalSteamUnlock's transaction and
        // deleted when an API response CONFIRMS the unlock; startup seeds the in-memory
        // set from here, which also re-arms the 0.52.64 sweep across restarts.
        Execute(connection, transaction, """
            CREATE TABLE IF NOT EXISTS steam_provisional_unlocks(
                account_id  TEXT    NOT NULL,
                app_id      INTEGER NOT NULL,
                api_name    TEXT    NOT NULL,
                unlocked_at INTEGER NOT NULL,
                PRIMARY KEY(account_id, app_id, api_name)
            );
            """);
    }

    private static void AddPlaySessions(
        SqliteConnection connection,
        SqliteTransaction transaction)
    {
        // Resumable play sessions (owner request, 2 August 2026). The session recorder was
        // in-memory only, so closing the app mid-session lost it — which is exactly what
        // happened when the app was closed for a build while he was playing.
        //
        // ONE row per platform, because the recorder holds one session per platform: the
        // primary key IS the platform, so a restore cannot resurrect a stale second session
        // and there is nothing to prune.
        //
        // The baseline counts are stored alongside, not just the timings. Without them a
        // restored session would report 0 unlocks and a 0% "before" however much was earned
        // while the app was shut — the 0.51.5 lesson, which is the whole reason the feature
        // is worth having. Nullable because a session that started before its library loaded
        // has no baseline yet and must be allowed to adopt one later.
        //
        // dormant_since NULL means active. accumulated_seconds banks the active stretches
        // already completed, so dormant gaps are excluded from the reported duration by
        // never being added rather than by being subtracted later.
        Execute(connection, transaction, """
            CREATE TABLE IF NOT EXISTS play_sessions(
                platform TEXT NOT NULL PRIMARY KEY,
                game_key TEXT NOT NULL,
                game_name TEXT NOT NULL,
                started_at INTEGER NOT NULL,
                accumulated_seconds INTEGER NOT NULL,
                active_since INTEGER,
                dormant_since INTEGER,
                base_unlocked INTEGER,
                base_total INTEGER,
                base_score INTEGER,
                base_has_platinum INTEGER,
                base_groups TEXT
            );
            """);
    }

    private static void AddFlagsAndGoals(
        SqliteConnection connection,
        SqliteTransaction transaction)
    {
        // The v12 pair (owner-approved 31 July 2026; design record
        // docs/V12-FLAGS-GOALS-PLAN.md): achievement flags + hunting goals share
        // this one migration by owner decision.
        //
        // The flag tables mirror the pin tables exactly — per-platform,
        // account-scoped, same identity keys and collations — because a flag is
        // owner-authored state with the same lifetime rules as a pin. `flag` is
        // one of 'unobtainable' / 'coop' / 'glitched', enforced in code (the
        // content_batches.source precedent); it is part of the primary key, so
        // an achievement carrying several flags at once is legal by construction.
        //
        // goals is cross-platform and lives whole-table (no account_id key
        // column split per platform): each row names its platform AND that
        // platform's account id, so account scoping holds row-by-row.
        // goal_items is the finish-the-pinned snapshot taken at creation
        // (owner decision 1 Aug 2026: the goal means "finish THESE" — later
        // pin/unpin never changes it). item_key stores api_name / state_key /
        // trophy_id-as-text; NOCASE matches the pin tables' key collation.
        // completed_at is stamped once, on first observation, and never cleared.
        //
        // No backfill anywhere: empty tables ARE the correct initial state.
        Execute(connection, transaction, """
            CREATE TABLE IF NOT EXISTS steam_achievement_flags(
                account_id TEXT NOT NULL,
                app_id     INTEGER NOT NULL,
                api_name   TEXT NOT NULL COLLATE NOCASE,
                flag       TEXT NOT NULL,
                PRIMARY KEY(account_id, app_id, api_name, flag)
            );
            CREATE TABLE IF NOT EXISTS xbox_achievement_flags(
                account_id TEXT NOT NULL,
                title_id   TEXT NOT NULL,
                state_key  TEXT NOT NULL COLLATE NOCASE,
                flag       TEXT NOT NULL,
                PRIMARY KEY(account_id, title_id, state_key, flag)
            );
            CREATE TABLE IF NOT EXISTS psn_trophy_flags(
                account_id TEXT NOT NULL,
                np_comm_id TEXT NOT NULL,
                trophy_id  INTEGER NOT NULL,
                flag       TEXT NOT NULL,
                PRIMARY KEY(account_id, np_comm_id, trophy_id, flag)
            );
            CREATE TABLE IF NOT EXISTS goals(
                id           INTEGER PRIMARY KEY AUTOINCREMENT,
                kind         TEXT NOT NULL,
                platform     TEXT NOT NULL,
                account_id   TEXT NOT NULL,
                game_key     TEXT,
                metric       TEXT,
                target       INTEGER,
                baseline     INTEGER,
                title        TEXT NOT NULL DEFAULT '',
                created_at   INTEGER NOT NULL,
                deadline     INTEGER,
                completed_at INTEGER
            );
            CREATE TABLE IF NOT EXISTS goal_items(
                goal_id  INTEGER NOT NULL,
                item_key TEXT NOT NULL COLLATE NOCASE,
                PRIMARY KEY(goal_id, item_key)
            );
            """);
    }

    private static bool AddColumnIfMissing(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string table,
        string column,
        string type)
    {
        if (HasColumn(connection, transaction, table, column)) return false;
        Execute(connection, transaction,
            $"ALTER TABLE {QuoteIdentifier(table)} ADD COLUMN {QuoteIdentifier(column)} {type};");
        return true;
    }

    [SuppressMessage("Security", "CA2100", Justification =
        "All SQL and identifiers are private migration constants; SQLite cannot parameterize DDL identifiers.")]
    private static void Execute(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static bool HasColumn(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string table,
        string column)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT 1 FROM pragma_table_info($table)
            WHERE name = $column COLLATE NOCASE LIMIT 1;
            """;
        command.Parameters.AddWithValue("$table", table);
        command.Parameters.AddWithValue("$column", column);
        return command.ExecuteScalar() is not null;
    }

    private static bool HasTable(SqliteConnection connection, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT 1 FROM sqlite_schema
            WHERE type = 'table' AND name = $table COLLATE NOCASE LIMIT 1;
            """;
        command.Parameters.AddWithValue("$table", table);
        return command.ExecuteScalar() is not null;
    }

    private static string QuoteIdentifier(string identifier) =>
        $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    private static void ValidateRequiredSchema(SqliteConnection connection)
    {
        foreach (var table in RequiredTables)
        {
            if (!HasTable(connection, table))
            {
                throw new CacheDatabaseException(
                    $"The cache reports schema version {CurrentSchemaVersion}, but required table " +
                    $"'{table}' is missing. The cache was not reset.");
            }
        }

        foreach (var (table, column) in new (string Table, string Column)[]
        {
            ("games", "last_played"),
            ("games", "ach_unlocked"),
            ("games", "ach_total"),
            ("games", "ach_synced"),
            ("games", "ach_attempted"),
            ("player_achievements", "progress_current"),
            ("player_achievements", "progress_target"),
            ("psn_games", "checkpoint_updated"),
            ("steam_games_v2", "ach_checked_last_played"),
            ("steam_games_v2", "ach_fail_count"),
            ("steam_games_v2", "ach_skip_reason"),
            ("xbox_games_v2", "state_synced"),
            ("psn_games", "state_synced"),
            ("steam_games_v2", "last_seen"),
            ("steam_games_v2", "inactive_since"),
            ("xbox_games_v2", "last_seen"),
            ("xbox_games_v2", "inactive_since"),
            ("psn_games", "last_seen"),
            ("psn_games", "inactive_since"),
            ("xbox_games_v2", "defs_complete"),
            ("psn_games", "defs_complete"),
            ("psn_trophy_defs", "group_id"),
            ("xbox_achievement_defs_v2", "batch_id"),
            ("steam_achievement_defs_v2", "batch_id"),
            ("steam_content_batches", "seen"),
            ("xbox_content_batches", "seen"),
            ("steam_content_batches", "sort_settled"),
            ("xbox_content_batches", "sort_settled"),
            ("steam_content_batches", "sort_rank"),
            ("xbox_content_batches", "sort_rank"),
            ("xbox_player_achievements_v2", "progress_kind"),
        })
        {
            if (!HasColumn(connection, null, table, column))
            {
                throw new CacheDatabaseException(
                    $"The cache reports schema version {CurrentSchemaVersion}, but required column " +
                    $"'{table}.{column}' is missing. The cache was not reset.");
            }
        }
    }

    [SuppressMessage("Security", "CA2100", Justification =
        "The command text is selected only from the private constant migration statements below; account data is parameterized.")]
    internal static void MigrateLegacySteam(SqliteConnection connection, string? accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId)) return;
        using (var check = connection.CreateCommand())
        {
            check.CommandText = "SELECT 1 FROM cache_metadata WHERE key = 'steam_v2_migrated'";
            if (check.ExecuteScalar() is not null) return;
        }

        using var transaction = connection.BeginTransaction();
        foreach (var sql in new[]
        {
            @"INSERT OR IGNORE INTO steam_games_v2(account_id, app_id, name, playtime_minutes,
                       icon_hash, last_synced, last_played, ach_unlocked, ach_total,
                       ach_synced, ach_attempted)
                SELECT $account, app_id, name, playtime_minutes, icon_hash, last_synced,
                       last_played, ach_unlocked, ach_total, ach_synced, ach_attempted FROM games",
            // Explicit column lists, no positional inserts: the v10 batch_id column
            // proved (30 July 2026, red suite) that a positional SELECT breaks the
            // moment a later migration widens the target table.
            @"INSERT OR IGNORE INTO steam_achievement_defs_v2(account_id, app_id, api_name,
                       display_name, description, hidden, icon_url, icon_gray_url, global_percent)
                SELECT $account, app_id, api_name, display_name, description, hidden,
                       icon_url, icon_gray_url, global_percent FROM achievement_defs",
            @"INSERT OR IGNORE INTO steam_player_achievements_v2(account_id, app_id, api_name,
                       unlocked, unlock_time, progress_current, progress_target)
                SELECT $account, app_id, api_name, unlocked, unlock_time,
                       progress_current, progress_target FROM player_achievements",
            @"INSERT OR IGNORE INTO steam_unlock_history_v2(account_id, app_id, api_name, unlocked_at)
                SELECT $account, app_id, api_name, unlocked_at FROM unlock_history",
            @"INSERT OR IGNORE INTO steam_pinned_achievements_v2(account_id, app_id, api_name)
                SELECT $account, app_id, api_name FROM pinned_achievements",
        })
        {
            using var copy = connection.CreateCommand();
            copy.Transaction = transaction;
            copy.CommandText = sql;
            copy.Parameters.AddWithValue("$account", accountId);
            copy.ExecuteNonQuery();
        }

        using (var mark = connection.CreateCommand())
        {
            mark.Transaction = transaction;
            mark.CommandText =
                "INSERT INTO cache_metadata(key, value) VALUES ('steam_v2_migrated', $account)";
            mark.Parameters.AddWithValue("$account", accountId);
            mark.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    private static bool IsHealthy(string path, bool readOnly)
    {
        try
        {
            var mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite;
            using var connection = new SqliteConnection(BuildConnectionString(path, mode));
            connection.Open();
            ConfigureConnection(connection);
            return IsHealthy(connection);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 11 or 26)
        {
            return false; // SQLITE_CORRUPT / SQLITE_NOTADB only
        }
    }

    private static bool IsHealthy(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA quick_check;";
        return string.Equals(
            Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture),
            "ok",
            StringComparison.OrdinalIgnoreCase);
    }

    private static void RequireHealthy(SqliteConnection connection)
    {
        if (!IsHealthy(connection))
        {
            throw new CacheDatabaseException(
                "SQLite quick_check failed after cache initialization. The database was not " +
                "accepted as healthy and its backup was not refreshed.");
        }
    }

    /// <summary>
    /// Test seam: invoked after the damaged main file has been moved to its
    /// evidence path and before the backup restore, so the deterministic checks
    /// can simulate external software re-creating the main file mid-recovery
    /// (live-observed with antivirus "automatic restore" on 18 July 2026).
    /// </summary>
    internal static Action<string>? AfterEvidenceMoveForTesting;

    private static RecoveryResult RecoverCorruptDatabase(string dbPath, string backupPath)
    {
        var backupIsHealthy = File.Exists(backupPath) && IsHealthy(backupPath, readOnly: true);
        var suffix = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
        var evidencePath = UniqueEvidencePath(dbPath + ".corrupt-" + suffix);

        SqliteConnection.ClearAllPools();
        MoveIfPresent(dbPath + "-wal", evidencePath + "-wal");
        MoveIfPresent(dbPath + "-shm", evidencePath + "-shm");
        File.Move(dbPath, evidencePath);
        AfterEvidenceMoveForTesting?.Invoke(dbPath);

        if (backupIsHealthy)
        {
            try
            {
                File.Copy(backupPath, dbPath, overwrite: false);
            }
            catch (IOException ex) when (File.Exists(dbPath))
            {
                throw new CacheDatabaseException(
                    "While recovering the damaged cache, another program re-created " +
                    $"'{Path.GetFileName(dbPath)}' before the verified backup could be restored. " +
                    "Security software that automatically restores files (for example an " +
                    "antivirus ransomware-protection feature such as Bitdefender's automatic " +
                    "restore) may be interfering with the cache folder. Temporarily disable " +
                    "that feature, then start Achievement Tracker again. The damaged file was " +
                    $"kept as {Path.GetFileName(evidencePath)} and the cache was not reset.", ex);
            }
            return new RecoveryResult(
                RecoveryKind.RestoredBackup,
                "The local cache database was damaged, so its last known-good backup was " +
                $"restored. The damaged files were kept as {Path.GetFileName(evidencePath)}. " +
                "Recent cache-only changes may need to sync again.");
        }

        if (File.Exists(backupPath))
            File.Move(backupPath, UniqueEvidencePath(backupPath + ".corrupt-" + suffix));

        return new RecoveryResult(
            RecoveryKind.CreatedFresh,
            "The local cache database was damaged and no usable backup existed, so a fresh " +
            $"cache was created. The damaged files were kept as {Path.GetFileName(evidencePath)}. " +
            "Steam/Xbox achievements and PlayStation trophies will repopulate when they next sync.");
    }

    private static string UniqueEvidencePath(string preferredPath)
    {
        if (!File.Exists(preferredPath)) return preferredPath;
        for (var attempt = 2; ; attempt++)
        {
            var candidate = preferredPath + "-" + attempt.ToString(CultureInfo.InvariantCulture);
            if (!File.Exists(candidate)) return candidate;
        }
    }

    private static void MoveIfPresent(string source, string destination)
    {
        if (File.Exists(source)) File.Move(source, destination);
    }

    private static void CreateVerifiedBackup(SqliteConnection source, string backupPath)
    {
        var temporaryPath = backupPath + ".tmp";
        DeleteIfPresent(temporaryPath);
        DeleteIfPresent(temporaryPath + "-wal");
        DeleteIfPresent(temporaryPath + "-shm");

        try
        {
            using (var destination = new SqliteConnection(
                       BuildConnectionString(temporaryPath, SqliteOpenMode.ReadWriteCreate)))
            {
                destination.Open();
                ConfigureConnection(destination);
                source.BackupDatabase(destination);
                using var journal = destination.CreateCommand();
                journal.CommandText = "PRAGMA journal_mode = DELETE;";
                journal.ExecuteScalar();
            }

            if (!IsHealthy(temporaryPath, readOnly: true))
                throw new CacheDatabaseException("The newly written cache backup failed quick_check.");

            DeleteIfPresent(backupPath + "-wal");
            DeleteIfPresent(backupPath + "-shm");
            File.Move(temporaryPath, backupPath, overwrite: true);
        }
        finally
        {
            DeleteIfPresent(temporaryPath);
            DeleteIfPresent(temporaryPath + "-wal");
            DeleteIfPresent(temporaryPath + "-shm");
        }
    }

    private static void DeleteIfPresent(string path)
    {
        if (File.Exists(path)) File.Delete(path);
    }

    private enum RecoveryKind
    {
        None,
        RestoredBackup,
        CreatedFresh,
    }

    private sealed record RecoveryResult(RecoveryKind Kind, string? Warning)
    {
        internal static RecoveryResult None { get; } = new(RecoveryKind.None, null);
    }
}
