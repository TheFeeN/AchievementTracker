using AchievementTracker.Core.Models;
using Microsoft.Data.Sqlite;

namespace AchievementTracker.Core.Storage;

/// <summary>
/// Local SQLite cache so the library and previously synced achievements stay
/// browsable offline, and so the unlock watcher has a baseline to diff against.
/// </summary>
public sealed class CacheDb
{
    private readonly string _connectionString;

    public CacheDb(string dbPath, string? steamAccountIdForMigration = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString();

        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS games(
                app_id            INTEGER PRIMARY KEY,
                name              TEXT NOT NULL,
                playtime_minutes  INTEGER NOT NULL DEFAULT 0,
                icon_hash         TEXT,
                last_synced       INTEGER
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
                app_id      INTEGER NOT NULL,
                api_name    TEXT NOT NULL,
                unlocked    INTEGER NOT NULL DEFAULT 0,
                unlock_time INTEGER,
                PRIMARY KEY(app_id, api_name)
            );
            CREATE TABLE IF NOT EXISTS unlock_history(
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                app_id      INTEGER NOT NULL,
                api_name    TEXT NOT NULL,
                unlocked_at INTEGER NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();

        using (var pins = conn.CreateCommand())
        {
            pins.CommandText = """
                CREATE TABLE IF NOT EXISTS pinned_achievements(
                    app_id   INTEGER NOT NULL,
                    api_name TEXT NOT NULL,
                    PRIMARY KEY(app_id, api_name)
                );
                """;
            pins.ExecuteNonQuery();
        }

        using (var steam = conn.CreateCommand())
        {
            steam.CommandText = """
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
                """;
            steam.ExecuteNonQuery();
        }

        // Xbox lives in its own tables: title IDs and Steam App IDs are
        // different namespaces and must never share a primary key space.
        using (var xbox = conn.CreateCommand())
        {
            xbox.CommandText = """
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
                """;
            xbox.ExecuteNonQuery();
        }

        // PlayStation mirrors the Xbox account-scoped layout; trophy ids are
        // small integers unique within an npCommunicationId.
        using (var psn = conn.CreateCommand())
        {
            psn.CommandText = """
                CREATE TABLE IF NOT EXISTS psn_games(
                    account_id   TEXT NOT NULL,
                    np_comm_id   TEXT NOT NULL,
                    service      TEXT NOT NULL DEFAULT 'trophy',
                    name         TEXT NOT NULL,
                    icon_url     TEXT,
                    platform     TEXT NOT NULL DEFAULT '',
                    last_updated INTEGER,
                    checkpoint_updated INTEGER,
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
                """;
            psn.ExecuteNonQuery();
        }

        // Additive migrations for databases created by earlier builds.
        TryAddColumn(conn, "games", "last_played INTEGER");
        TryAddColumn(conn, "games", "ach_unlocked INTEGER");
        TryAddColumn(conn, "games", "ach_total INTEGER");
        TryAddColumn(conn, "games", "ach_synced INTEGER");
        TryAddColumn(conn, "games", "ach_attempted INTEGER");
        TryAddColumn(conn, "player_achievements", "progress_current REAL");
        TryAddColumn(conn, "player_achievements", "progress_target REAL");
        if (TryAddColumn(conn, "psn_games", "checkpoint_updated INTEGER"))
        {
            // Existing databases previously used last_updated as both library
            // metadata and the watcher checkpoint. Adopt that value once; new
            // writes keep the two concepts separate.
            using var backfill = conn.CreateCommand();
            backfill.CommandText = "UPDATE psn_games SET checkpoint_updated = last_updated";
            backfill.ExecuteNonQuery();
        }
        if (TryAddColumn(conn, "steam_games_v2", "ach_checked_last_played INTEGER"))
        {
            // Games whose last successful check happened after they were last
            // played have current counts: adopt their last_played as the checked
            // snapshot so the first launch doesn't re-walk the whole library.
            // Games played since their last check stay NULL and get one
            // baseline re-check.
            using var backfill = conn.CreateCommand();
            backfill.CommandText = """
                UPDATE steam_games_v2 SET ach_checked_last_played = last_played
                WHERE ach_synced IS NOT NULL AND last_played IS NOT NULL
                  AND ach_synced >= last_played
                """;
            backfill.ExecuteNonQuery();
        }
        MigrateLegacySteam(conn, steamAccountIdForMigration);
    }

    private static void MigrateLegacySteam(SqliteConnection conn, string? accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId)) return;
        using (var check = conn.CreateCommand())
        {
            check.CommandText = "SELECT 1 FROM cache_metadata WHERE key = 'steam_v2_migrated'";
            if (check.ExecuteScalar() is not null) return;
        }

        using var tx = conn.BeginTransaction();
        foreach (var sql in new[]
        {
            @"INSERT OR IGNORE INTO steam_games_v2(account_id, app_id, name, playtime_minutes,
                       icon_hash, last_synced, last_played, ach_unlocked, ach_total,
                       ach_synced, ach_attempted)
                SELECT $account, app_id, name, playtime_minutes, icon_hash, last_synced,
                       last_played, ach_unlocked, ach_total, ach_synced, ach_attempted FROM games",
            @"INSERT OR IGNORE INTO steam_achievement_defs_v2
                SELECT $account, app_id, api_name, display_name, description, hidden,
                       icon_url, icon_gray_url, global_percent FROM achievement_defs",
            @"INSERT OR IGNORE INTO steam_player_achievements_v2
                SELECT $account, app_id, api_name, unlocked, unlock_time,
                       progress_current, progress_target FROM player_achievements",
            @"INSERT OR IGNORE INTO steam_unlock_history_v2(account_id, app_id, api_name, unlocked_at)
                SELECT $account, app_id, api_name, unlocked_at FROM unlock_history",
            @"INSERT OR IGNORE INTO steam_pinned_achievements_v2
                SELECT $account, app_id, api_name FROM pinned_achievements",
        })
        {
            using var copy = conn.CreateCommand();
            copy.CommandText = sql;
            copy.Parameters.AddWithValue("$account", accountId);
            copy.ExecuteNonQuery();
        }
        using (var mark = conn.CreateCommand())
        {
            mark.CommandText = "INSERT INTO cache_metadata(key, value) VALUES ('steam_v2_migrated', $account)";
            mark.Parameters.AddWithValue("$account", accountId);
            mark.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private static bool TryAddColumn(SqliteConnection conn, string table, string columnDef)
    {
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"ALTER TABLE {table} ADD COLUMN {columnDef}";
            cmd.ExecuteNonQuery();
            return true;
        }
        catch (SqliteException ex) when (
            ex.SqliteErrorCode == 1 &&
            ex.Message.Contains("duplicate column name", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
    }

    private SqliteConnection Open()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        return conn;
    }

    public void UpsertOwnedGames(string accountId, IEnumerable<OwnedGame> games)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO steam_games_v2(account_id, app_id, name, playtime_minutes, icon_hash, last_played)
            VALUES ($account, $id, $name, $playtime, $icon, $played)
            ON CONFLICT(account_id, app_id) DO UPDATE SET
                name = excluded.name,
                playtime_minutes = excluded.playtime_minutes,
                icon_hash = excluded.icon_hash,
                last_played = excluded.last_played;
            """;
        var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
        var pName = cmd.Parameters.Add("$name", SqliteType.Text);
        var pPlay = cmd.Parameters.Add("$playtime", SqliteType.Integer);
        var pIcon = cmd.Parameters.Add("$icon", SqliteType.Text);
        var pPlayed = cmd.Parameters.Add("$played", SqliteType.Integer);
        cmd.Parameters.AddWithValue("$account", accountId);

        foreach (var g in games)
        {
            pId.Value = (long)g.AppId;
            pName.Value = g.Name;
            pPlay.Value = g.PlaytimeMinutes;
            pIcon.Value = (object?)g.IconHash ?? DBNull.Value;
            pPlayed.Value = g.LastPlayedUnix;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public IReadOnlyList<OwnedGame> GetOwnedGames(string accountId)
    {
        var games = new List<OwnedGame>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT app_id, name, playtime_minutes, icon_hash, last_played
            FROM steam_games_v2 WHERE account_id = $account ORDER BY last_played DESC
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            games.Add(new OwnedGame(
                (uint)reader.GetInt64(0),
                reader.GetString(1),
                reader.GetInt32(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? 0 : reader.GetInt64(4)));
        }
        return games;
    }

    public void SetPinned(string accountId, uint appId, string apiName, bool pinned)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = pinned
            ? "INSERT OR IGNORE INTO steam_pinned_achievements_v2(account_id, app_id, api_name) VALUES ($account, $id, $api)"
            : "DELETE FROM steam_pinned_achievements_v2 WHERE account_id = $account AND app_id = $id AND api_name = $api";
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$id", (long)appId);
        cmd.Parameters.AddWithValue("$api", apiName);
        cmd.ExecuteNonQuery();
    }

    public IReadOnlySet<string> GetPins(string accountId, uint appId)
    {
        var pins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT api_name FROM steam_pinned_achievements_v2 WHERE account_id = $account AND app_id = $id";
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$id", (long)appId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) pins.Add(reader.GetString(0));
        return pins;
    }

    public void SaveSnapshot(string accountId, GameAchievementSnapshot snapshot)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();

        if (snapshot.IsComplete)
        {
            using var del = conn.CreateCommand();
            del.CommandText = "DELETE FROM steam_achievement_defs_v2 WHERE account_id = $account AND app_id = $id";
            del.Parameters.AddWithValue("$account", accountId);
            del.Parameters.AddWithValue("$id", (long)snapshot.AppId);
            del.ExecuteNonQuery();
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO steam_achievement_defs_v2
                    (account_id, app_id, api_name, display_name, description, hidden, icon_url, icon_gray_url, global_percent)
                VALUES ($account, $id, $api, $name, $desc, $hidden, $icon, $gray, $pct)
                ON CONFLICT(account_id, app_id, api_name) DO UPDATE SET
                    display_name = excluded.display_name,
                    description = excluded.description,
                    hidden = excluded.hidden,
                    icon_url = excluded.icon_url,
                    icon_gray_url = excluded.icon_gray_url,
                    global_percent = COALESCE(excluded.global_percent, steam_achievement_defs_v2.global_percent);
                """;
            var pApi = cmd.Parameters.Add("$api", SqliteType.Text);
            var pName = cmd.Parameters.Add("$name", SqliteType.Text);
            var pDesc = cmd.Parameters.Add("$desc", SqliteType.Text);
            var pHidden = cmd.Parameters.Add("$hidden", SqliteType.Integer);
            var pIcon = cmd.Parameters.Add("$icon", SqliteType.Text);
            var pGray = cmd.Parameters.Add("$gray", SqliteType.Text);
            var pPct = cmd.Parameters.Add("$pct", SqliteType.Real);
            cmd.Parameters.AddWithValue("$id", (long)snapshot.AppId);
            cmd.Parameters.AddWithValue("$account", accountId);

            foreach (var d in snapshot.Defs)
            {
                pApi.Value = d.ApiName;
                pName.Value = d.DisplayName;
                pDesc.Value = d.Description;
                pHidden.Value = d.Hidden ? 1 : 0;
                pIcon.Value = d.IconUrl;
                pGray.Value = d.IconGrayUrl;
                pPct.Value = snapshot.GlobalPercent.TryGetValue(d.ApiName, out var pct) ? pct : DBNull.Value;
                cmd.ExecuteNonQuery();
            }
        }

        WritePlayerState(conn, accountId, snapshot.AppId, snapshot.PlayerState.Values, snapshot.IsComplete);

        using (var touch = conn.CreateCommand())
        {
            touch.CommandText = "UPDATE steam_games_v2 SET last_synced = $now WHERE account_id = $account AND app_id = $id";
            touch.Parameters.AddWithValue("$account", accountId);
            touch.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            touch.Parameters.AddWithValue("$id", (long)snapshot.AppId);
            touch.ExecuteNonQuery();
        }

        tx.Commit();
    }

    public void UpdatePlayerState(string accountId, uint appId, IEnumerable<PlayerAchievement> state)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        WritePlayerState(conn, accountId, appId, state, isComplete: true);
        tx.Commit();
    }

    private static void WritePlayerState(
        SqliteConnection conn, string accountId, uint appId,
        IEnumerable<PlayerAchievement> state, bool isComplete)
    {
        using var cmd = conn.CreateCommand();
        // COALESCE keeps previously scraped progress when a plain API poll
        // (which carries no progress data) refreshes the unlock state.
        cmd.CommandText = """
            INSERT INTO steam_player_achievements_v2
                (account_id, app_id, api_name, unlocked, unlock_time, progress_current, progress_target)
            VALUES ($account, $id, $api, $unlocked, $time, $cur, $target)
            ON CONFLICT(account_id, app_id, api_name) DO UPDATE SET
                unlocked = MAX(steam_player_achievements_v2.unlocked, excluded.unlocked),
                unlock_time = COALESCE(steam_player_achievements_v2.unlock_time, excluded.unlock_time),
                progress_current = COALESCE(excluded.progress_current, steam_player_achievements_v2.progress_current),
                progress_target = COALESCE(excluded.progress_target, steam_player_achievements_v2.progress_target);
            """;
        var pApi = cmd.Parameters.Add("$api", SqliteType.Text);
        var pUnlocked = cmd.Parameters.Add("$unlocked", SqliteType.Integer);
        var pTime = cmd.Parameters.Add("$time", SqliteType.Integer);
        var pCur = cmd.Parameters.Add("$cur", SqliteType.Real);
        var pTarget = cmd.Parameters.Add("$target", SqliteType.Real);
        cmd.Parameters.AddWithValue("$id", (long)appId);
        cmd.Parameters.AddWithValue("$account", accountId);

        var unlockedCount = 0;
        var total = 0;
        foreach (var a in state)
        {
            total++;
            if (a.Unlocked) unlockedCount++;
            pApi.Value = a.ApiName;
            pUnlocked.Value = a.Unlocked ? 1 : 0;
            pTime.Value = a.UnlockTime is { } t ? t.ToUnixTimeSeconds() : DBNull.Value;
            pCur.Value = (object?)a.ProgressCurrent ?? DBNull.Value;
            pTarget.Value = (object?)a.ProgressTarget ?? DBNull.Value;
            cmd.ExecuteNonQuery();
        }

        if (total > 0)
            WriteGameCounts(conn, accountId, appId, unlockedCount, total, isComplete);
    }

    private static void WriteGameCounts(
        SqliteConnection conn, string accountId, uint appId,
        int unlocked, int total, bool isComplete = true)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE steam_games_v2 SET
                ach_unlocked = MAX(COALESCE(ach_unlocked, 0), $unlocked),
                ach_total = CASE WHEN $complete = 1 THEN $total ELSE MAX(COALESCE(ach_total, 0), $total) END,
                ach_synced = $now, ach_attempted = $now,
                ach_checked_last_played = CASE WHEN $complete = 1
                    THEN last_played ELSE ach_checked_last_played END
            WHERE account_id = $account AND app_id = $id
            """;
        cmd.Parameters.AddWithValue("$unlocked", unlocked);
        cmd.Parameters.AddWithValue("$total", total);
        cmd.Parameters.AddWithValue("$complete", isComplete ? 1 : 0);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$id", (long)appId);
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Records the achievement counts for a game (total 0 = no achievement support).</summary>
    public void UpdateGameCounts(string accountId, uint appId, int unlocked, int total)
    {
        using var conn = Open();
        WriteGameCounts(conn, accountId, appId, unlocked, total);
    }

    /// <summary>Marks a failed/indeterminate achievement check so it is retried on a schedule, not every launch.</summary>
    public void MarkSyncAttempt(string accountId, uint appId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE steam_games_v2 SET ach_attempted = $now WHERE account_id = $account AND app_id = $id";
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$id", (long)appId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Per-game achievement-check metadata for every cached game (Total null = support unknown).</summary>
    public IReadOnlyDictionary<uint, Services.SteamGameSyncInfo> GetGameSyncInfo(string accountId)
    {
        var info = new Dictionary<uint, Services.SteamGameSyncInfo>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT app_id, ach_unlocked, ach_total, ach_synced, ach_attempted,
                   last_played, ach_checked_last_played
            FROM steam_games_v2 WHERE account_id = $account
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            info[(uint)reader.GetInt64(0)] = new Services.SteamGameSyncInfo(
                reader.IsDBNull(1) ? 0 : reader.GetInt32(1),
                reader.IsDBNull(2) ? null : reader.GetInt32(2),
                reader.IsDBNull(3) ? 0 : reader.GetInt64(3),
                reader.IsDBNull(4) ? 0 : reader.GetInt64(4),
                reader.IsDBNull(5) ? 0 : reader.GetInt64(5),
                reader.IsDBNull(6) ? null : reader.GetInt64(6));
        }
        return info;
    }

    public GameAchievementSnapshot? TryLoadSnapshot(string accountId, uint appId)
    {
        using var conn = Open();

        var defs = new List<AchievementDef>();
        var percents = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT api_name, display_name, description, hidden, icon_url, icon_gray_url, global_percent
                FROM steam_achievement_defs_v2 WHERE account_id = $account AND app_id = $id
                """;
            cmd.Parameters.AddWithValue("$id", (long)appId);
            cmd.Parameters.AddWithValue("$account", accountId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var apiName = reader.GetString(0);
                defs.Add(new AchievementDef(
                    apiName,
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetInt32(3) == 1,
                    reader.GetString(4),
                    reader.GetString(5)));
                if (!reader.IsDBNull(6))
                    percents[apiName] = reader.GetDouble(6);
            }
        }

        if (defs.Count == 0) return null;

        var state = new Dictionary<string, PlayerAchievement>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT api_name, unlocked, unlock_time, progress_current, progress_target
                FROM steam_player_achievements_v2 WHERE account_id = $account AND app_id = $id
                """;
            cmd.Parameters.AddWithValue("$id", (long)appId);
            cmd.Parameters.AddWithValue("$account", accountId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var apiName = reader.GetString(0);
                state[apiName] = new PlayerAchievement(
                    apiName,
                    reader.GetInt32(1) == 1,
                    reader.IsDBNull(2) ? null : DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(2)),
                    reader.IsDBNull(3) ? null : reader.GetDouble(3),
                    reader.IsDBNull(4) ? null : reader.GetDouble(4));
            }
        }

        return new GameAchievementSnapshot(appId, defs, state, percents, DateTimeOffset.MinValue);
    }

    public bool RecordUnlock(string accountId, uint appId, string apiName, DateTimeOffset unlockedAt)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT OR IGNORE INTO steam_unlock_history_v2(account_id, app_id, api_name, unlocked_at)
            VALUES ($account, $id, $api, $time)
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$id", (long)appId);
        cmd.Parameters.AddWithValue("$api", apiName);
        cmd.Parameters.AddWithValue("$time", unlockedAt.ToUnixTimeSeconds());
        return cmd.ExecuteNonQuery() == 1;
    }

    /// <summary>
    /// Atomically persists a locally detected Steam unlock and claims its one
    /// notification-history row. This deliberately does not stamp API sync
    /// timestamps: Steam's Web API still needs to confirm the provisional state.
    /// </summary>
    public bool RecordLocalSteamUnlock(
        string accountId, uint appId, string apiName, DateTimeOffset unlockedAt)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();

        using (var state = conn.CreateCommand())
        {
            state.CommandText = """
                INSERT INTO steam_player_achievements_v2
                    (account_id, app_id, api_name, unlocked, unlock_time)
                VALUES ($account, $id, $api, 1, $time)
                ON CONFLICT(account_id, app_id, api_name) DO UPDATE SET
                    unlocked = 1,
                    unlock_time = COALESCE(steam_player_achievements_v2.unlock_time, excluded.unlock_time);
                """;
            state.Parameters.AddWithValue("$account", accountId);
            state.Parameters.AddWithValue("$id", (long)appId);
            state.Parameters.AddWithValue("$api", apiName);
            state.Parameters.AddWithValue("$time", unlockedAt.ToUnixTimeSeconds());
            state.ExecuteNonQuery();
        }

        // Keep the library row monotonic without changing its known total or
        // pretending that a Web API sync has completed.
        using (var count = conn.CreateCommand())
        {
            count.CommandText = """
                UPDATE steam_games_v2 SET ach_unlocked = MAX(
                    COALESCE(ach_unlocked, 0),
                    (SELECT COUNT(*) FROM steam_player_achievements_v2
                     WHERE account_id = $account AND app_id = $id AND unlocked = 1))
                WHERE account_id = $account AND app_id = $id;
                """;
            count.Parameters.AddWithValue("$account", accountId);
            count.Parameters.AddWithValue("$id", (long)appId);
            count.ExecuteNonQuery();
        }

        int inserted;
        using (var history = conn.CreateCommand())
        {
            history.CommandText = """
                INSERT OR IGNORE INTO steam_unlock_history_v2(account_id, app_id, api_name, unlocked_at)
                VALUES ($account, $id, $api, $time)
                """;
            history.Parameters.AddWithValue("$account", accountId);
            history.Parameters.AddWithValue("$id", (long)appId);
            history.Parameters.AddWithValue("$api", apiName);
            history.Parameters.AddWithValue("$time", unlockedAt.ToUnixTimeSeconds());
            inserted = history.ExecuteNonQuery();
        }

        tx.Commit();
        return inserted == 1;
    }

    // ---------- Xbox ----------

    public void UpsertXboxGames(string accountId, IEnumerable<Xbox.XboxGame> games)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO xbox_games_v2(account_id, title_id, name, icon_url, last_played, ach_unlocked, ach_total, score_earned, score_total, last_synced)
            VALUES ($account, $id, $name, $icon, $played, $unlocked, $total, $earned, $scoreTotal, $now)
            ON CONFLICT(account_id, title_id) DO UPDATE SET
                name = excluded.name,
                icon_url = excluded.icon_url,
                last_played = excluded.last_played,
                ach_unlocked = excluded.ach_unlocked,
                ach_total = CASE WHEN excluded.ach_total > 0 THEN excluded.ach_total ELSE xbox_games_v2.ach_total END,
                score_earned = excluded.score_earned,
                score_total = excluded.score_total,
                last_synced = excluded.last_synced;
            """;
        var pId = cmd.Parameters.Add("$id", SqliteType.Text);
        var pName = cmd.Parameters.Add("$name", SqliteType.Text);
        var pIcon = cmd.Parameters.Add("$icon", SqliteType.Text);
        var pPlayed = cmd.Parameters.Add("$played", SqliteType.Integer);
        var pUnlocked = cmd.Parameters.Add("$unlocked", SqliteType.Integer);
        var pTotal = cmd.Parameters.Add("$total", SqliteType.Integer);
        var pEarned = cmd.Parameters.Add("$earned", SqliteType.Integer);
        var pScoreTotal = cmd.Parameters.Add("$scoreTotal", SqliteType.Integer);
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        foreach (var g in games)
        {
            pId.Value = g.TitleId;
            pName.Value = g.Name;
            pIcon.Value = (object?)g.IconUrl ?? DBNull.Value;
            pPlayed.Value = g.LastPlayed is { } lp ? lp.ToUnixTimeSeconds() : DBNull.Value;
            pUnlocked.Value = g.AchUnlocked;
            pTotal.Value = g.AchTotal;
            pEarned.Value = g.ScoreEarned;
            pScoreTotal.Value = g.ScoreTotal;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public IReadOnlyList<Xbox.XboxGame> GetXboxGames(string accountId)
    {
        var games = new List<Xbox.XboxGame>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT title_id, name, icon_url, last_played, ach_unlocked, ach_total, score_earned, score_total
            FROM xbox_games_v2 WHERE account_id = $account ORDER BY last_played DESC
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            games.Add(new Xbox.XboxGame(
                reader.GetString(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(3)),
                reader.GetInt32(4),
                reader.GetInt32(5),
                reader.GetInt32(6),
                reader.GetInt32(7)));
        }
        return games;
    }

    public void SetXboxPinned(string accountId, string titleId, string stateKey, bool pinned)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = pinned
            ? "INSERT OR IGNORE INTO xbox_pinned_achievements_v2(account_id, title_id, state_key) VALUES ($account, $title, $key)"
            : "DELETE FROM xbox_pinned_achievements_v2 WHERE account_id = $account AND title_id = $title AND state_key = $key";
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$title", titleId);
        cmd.Parameters.AddWithValue("$key", stateKey);
        cmd.ExecuteNonQuery();
    }

    public IReadOnlySet<string> GetXboxPins(string accountId, string titleId)
    {
        var pins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT state_key FROM xbox_pinned_achievements_v2 WHERE account_id = $account AND title_id = $title";
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$title", titleId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) pins.Add(reader.GetString(0));
        return pins;
    }

    // ---------- PlayStation ----------

    public void UpsertPsnGames(string accountId, IEnumerable<Psn.PsnGame> games)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO psn_games(account_id, np_comm_id, service, name, icon_url, platform, last_updated, progress,
                                  e_bronze, e_silver, e_gold, e_platinum, d_bronze, d_silver, d_gold, d_platinum, last_synced)
            VALUES ($account, $id, $service, $name, $icon, $platform, $updated, $progress,
                    $eb, $es, $eg, $ep, $db, $ds, $dg, $dp, $now)
            ON CONFLICT(account_id, np_comm_id) DO UPDATE SET
                service = excluded.service,
                name = excluded.name,
                icon_url = excluded.icon_url,
                platform = excluded.platform,
                last_updated = excluded.last_updated,
                progress = excluded.progress,
                e_bronze = excluded.e_bronze, e_silver = excluded.e_silver,
                e_gold = excluded.e_gold, e_platinum = excluded.e_platinum,
                d_bronze = excluded.d_bronze, d_silver = excluded.d_silver,
                d_gold = excluded.d_gold, d_platinum = excluded.d_platinum,
                last_synced = excluded.last_synced;
            """;
        var pId = cmd.Parameters.Add("$id", SqliteType.Text);
        var pService = cmd.Parameters.Add("$service", SqliteType.Text);
        var pName = cmd.Parameters.Add("$name", SqliteType.Text);
        var pIcon = cmd.Parameters.Add("$icon", SqliteType.Text);
        var pPlatform = cmd.Parameters.Add("$platform", SqliteType.Text);
        var pUpdated = cmd.Parameters.Add("$updated", SqliteType.Integer);
        var pProgress = cmd.Parameters.Add("$progress", SqliteType.Integer);
        var pEb = cmd.Parameters.Add("$eb", SqliteType.Integer);
        var pEs = cmd.Parameters.Add("$es", SqliteType.Integer);
        var pEg = cmd.Parameters.Add("$eg", SqliteType.Integer);
        var pEp = cmd.Parameters.Add("$ep", SqliteType.Integer);
        var pDb = cmd.Parameters.Add("$db", SqliteType.Integer);
        var pDs = cmd.Parameters.Add("$ds", SqliteType.Integer);
        var pDg = cmd.Parameters.Add("$dg", SqliteType.Integer);
        var pDp = cmd.Parameters.Add("$dp", SqliteType.Integer);
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        foreach (var g in games)
        {
            pId.Value = g.NpCommunicationId;
            pService.Value = g.NpServiceName;
            pName.Value = g.Name;
            pIcon.Value = (object?)g.IconUrl ?? DBNull.Value;
            pPlatform.Value = g.Platform;
            pUpdated.Value = g.LastUpdated is { } lu ? lu.ToUnixTimeSeconds() : DBNull.Value;
            pProgress.Value = g.ProgressPercent;
            pEb.Value = g.Earned.Bronze; pEs.Value = g.Earned.Silver;
            pEg.Value = g.Earned.Gold; pEp.Value = g.Earned.Platinum;
            pDb.Value = g.Defined.Bronze; pDs.Value = g.Defined.Silver;
            pDg.Value = g.Defined.Gold; pDp.Value = g.Defined.Platinum;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public IReadOnlyList<Psn.PsnGame> GetPsnGames(string accountId)
    {
        var games = new List<Psn.PsnGame>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT np_comm_id, service, name, icon_url, platform, last_updated, progress,
                   e_bronze, e_silver, e_gold, e_platinum, d_bronze, d_silver, d_gold, d_platinum
            FROM psn_games WHERE account_id = $account ORDER BY last_updated DESC
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            games.Add(new Psn.PsnGame(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetString(4),
                reader.IsDBNull(5) ? null : DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(5)),
                reader.GetInt32(6),
                new Psn.PsnTrophyCounts(reader.GetInt32(7), reader.GetInt32(8), reader.GetInt32(9), reader.GetInt32(10)),
                new Psn.PsnTrophyCounts(reader.GetInt32(11), reader.GetInt32(12), reader.GetInt32(13), reader.GetInt32(14))));
        }
        return games;
    }

    /// <summary>
    /// Returns only successfully committed activity watermarks. Library
    /// last_updated metadata may be newer while a detail refresh is pending.
    /// </summary>
    public IReadOnlyDictionary<string, DateTimeOffset> GetPsnActivityCheckpoints(string accountId)
    {
        var checkpoints = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT np_comm_id, checkpoint_updated FROM psn_games
            WHERE account_id = $account AND checkpoint_updated IS NOT NULL
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            checkpoints[reader.GetString(0)] = DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(1));
        return checkpoints;
    }

    public void CommitPsnActivityCheckpoint(
        string accountId, string npCommunicationId, DateTimeOffset updated)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE psn_games SET checkpoint_updated = $updated
            WHERE account_id = $account AND np_comm_id = $id
            """;
        cmd.Parameters.AddWithValue("$updated", updated.ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$id", npCommunicationId);
        if (cmd.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("Cannot commit a PSN checkpoint before its title metadata exists.");
    }

    public void SavePsnSnapshot(string accountId, Psn.PsnSnapshot snapshot)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();

        if (snapshot.IsComplete)
        {
            using var del = conn.CreateCommand();
            del.CommandText = "DELETE FROM psn_trophy_defs WHERE account_id = $account AND np_comm_id = $id";
            del.Parameters.AddWithValue("$account", accountId);
            del.Parameters.AddWithValue("$id", snapshot.NpCommunicationId);
            del.ExecuteNonQuery();
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO psn_trophy_defs(account_id, np_comm_id, trophy_id, type, name, detail, icon_url, hidden, progress_target)
                VALUES ($account, $comm, $id, $type, $name, $detail, $icon, $hidden, $target)
                ON CONFLICT(account_id, np_comm_id, trophy_id) DO UPDATE SET
                    type = excluded.type,
                    name = excluded.name,
                    detail = excluded.detail,
                    icon_url = excluded.icon_url,
                    hidden = excluded.hidden,
                    progress_target = COALESCE(excluded.progress_target, psn_trophy_defs.progress_target);
                """;
            var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
            var pType = cmd.Parameters.Add("$type", SqliteType.Text);
            var pName = cmd.Parameters.Add("$name", SqliteType.Text);
            var pDetail = cmd.Parameters.Add("$detail", SqliteType.Text);
            var pIcon = cmd.Parameters.Add("$icon", SqliteType.Text);
            var pHidden = cmd.Parameters.Add("$hidden", SqliteType.Integer);
            var pTarget = cmd.Parameters.Add("$target", SqliteType.Real);
            cmd.Parameters.AddWithValue("$account", accountId);
            cmd.Parameters.AddWithValue("$comm", snapshot.NpCommunicationId);

            foreach (var d in snapshot.Defs)
            {
                pId.Value = d.TrophyId;
                pType.Value = d.Type;
                pName.Value = d.Name;
                pDetail.Value = d.Detail;
                pIcon.Value = d.IconUrl;
                pHidden.Value = d.Hidden ? 1 : 0;
                pTarget.Value = (object?)d.ProgressTarget ?? DBNull.Value;
                cmd.ExecuteNonQuery();
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            // Never regress an earned trophy from a partial/failed response.
            cmd.CommandText = """
                INSERT INTO psn_player_trophies(account_id, np_comm_id, trophy_id, earned, earned_at, rarity, progress_current)
                VALUES ($account, $comm, $id, $earned, $at, $rarity, $progress)
                ON CONFLICT(account_id, np_comm_id, trophy_id) DO UPDATE SET
                    earned = MAX(psn_player_trophies.earned, excluded.earned),
                    earned_at = COALESCE(excluded.earned_at, psn_player_trophies.earned_at),
                    rarity = COALESCE(excluded.rarity, psn_player_trophies.rarity),
                    progress_current = COALESCE(excluded.progress_current, psn_player_trophies.progress_current);
                """;
            var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
            var pEarned = cmd.Parameters.Add("$earned", SqliteType.Integer);
            var pAt = cmd.Parameters.Add("$at", SqliteType.Integer);
            var pRarity = cmd.Parameters.Add("$rarity", SqliteType.Real);
            var pProgress = cmd.Parameters.Add("$progress", SqliteType.Real);
            cmd.Parameters.AddWithValue("$account", accountId);
            cmd.Parameters.AddWithValue("$comm", snapshot.NpCommunicationId);

            foreach (var s in snapshot.PlayerState.Values)
            {
                pId.Value = s.TrophyId;
                pEarned.Value = s.Earned ? 1 : 0;
                pAt.Value = s.EarnedAt is { } t ? t.ToUnixTimeSeconds() : DBNull.Value;
                pRarity.Value = (object?)s.RarityPercent ?? DBNull.Value;
                pProgress.Value = (object?)s.ProgressCurrent ?? DBNull.Value;
                cmd.ExecuteNonQuery();
            }
        }

        using (var touch = conn.CreateCommand())
        {
            touch.CommandText = """
                UPDATE psn_games SET last_synced = $now
                WHERE account_id = $account AND np_comm_id = $id
                """;
            touch.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            touch.Parameters.AddWithValue("$account", accountId);
            touch.Parameters.AddWithValue("$id", snapshot.NpCommunicationId);
            touch.ExecuteNonQuery();
        }

        tx.Commit();
    }

    public Psn.PsnSnapshot? TryLoadPsnSnapshot(string accountId, string npCommunicationId)
    {
        using var conn = Open();

        var defs = new List<Psn.PsnTrophyDef>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT trophy_id, type, name, detail, icon_url, hidden, progress_target
                FROM psn_trophy_defs WHERE account_id = $account AND np_comm_id = $id
                """;
            cmd.Parameters.AddWithValue("$account", accountId);
            cmd.Parameters.AddWithValue("$id", npCommunicationId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                defs.Add(new Psn.PsnTrophyDef(
                    reader.GetInt32(0), reader.GetString(1), reader.GetString(2),
                    reader.GetString(3), reader.GetString(4), reader.GetInt32(5) == 1,
                    reader.IsDBNull(6) ? null : reader.GetDouble(6)));
            }
        }
        if (defs.Count == 0) return null;

        var state = new Dictionary<int, Psn.PsnTrophyState>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT trophy_id, earned, earned_at, rarity, progress_current
                FROM psn_player_trophies WHERE account_id = $account AND np_comm_id = $id
                """;
            cmd.Parameters.AddWithValue("$account", accountId);
            cmd.Parameters.AddWithValue("$id", npCommunicationId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var s = new Psn.PsnTrophyState(
                    reader.GetInt32(0),
                    reader.GetInt32(1) == 1,
                    reader.IsDBNull(2) ? null : DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(2)),
                    reader.IsDBNull(3) ? null : reader.GetDouble(3),
                    reader.IsDBNull(4) ? null : reader.GetDouble(4));
                state[s.TrophyId] = s;
            }
        }

        return new Psn.PsnSnapshot(npCommunicationId, defs, state, DateTimeOffset.MinValue);
    }

    /// <summary>When this title's trophies were last fetched from the service (null = never).</summary>
    public DateTimeOffset? GetPsnLastSynced(string accountId, string npCommunicationId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT last_synced FROM psn_games WHERE account_id = $account AND np_comm_id = $id";
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$id", npCommunicationId);
        return cmd.ExecuteScalar() is long synced and > 0
            ? DateTimeOffset.FromUnixTimeSeconds(synced)
            : null;
    }

    /// <summary>Idempotent trophy unlock record. Returns false if already known.</summary>
    public bool RecordPsnUnlock(string accountId, string npCommunicationId, int trophyId, DateTimeOffset earnedAt)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT OR IGNORE INTO psn_unlock_history(account_id, np_comm_id, trophy_id, earned_at, detected_at)
            VALUES ($account, $comm, $id, $at, $now)
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$comm", npCommunicationId);
        cmd.Parameters.AddWithValue("$id", trophyId);
        cmd.Parameters.AddWithValue("$at", earnedAt.ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        return cmd.ExecuteNonQuery() > 0;
    }

    public void SetPsnPinned(string accountId, string npCommunicationId, int trophyId, bool pinned)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = pinned
            ? "INSERT OR IGNORE INTO psn_pinned_trophies(account_id, np_comm_id, trophy_id) VALUES ($account, $comm, $id)"
            : "DELETE FROM psn_pinned_trophies WHERE account_id = $account AND np_comm_id = $comm AND trophy_id = $id";
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$comm", npCommunicationId);
        cmd.Parameters.AddWithValue("$id", trophyId);
        cmd.ExecuteNonQuery();
    }

    public IReadOnlySet<int> GetPsnPins(string accountId, string npCommunicationId)
    {
        var pins = new HashSet<int>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT trophy_id FROM psn_pinned_trophies WHERE account_id = $account AND np_comm_id = $comm";
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$comm", npCommunicationId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) pins.Add(reader.GetInt32(0));
        return pins;
    }

    public void SaveXboxSnapshot(string accountId, Xbox.XboxSnapshot snapshot)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();

        if (snapshot.IsComplete)
        {
            using var del = conn.CreateCommand();
            del.CommandText = "DELETE FROM xbox_achievement_defs_v2 WHERE account_id = $account AND title_id = $id";
            del.Parameters.AddWithValue("$account", accountId);
            del.Parameters.AddWithValue("$id", snapshot.TitleId);
            del.ExecuteNonQuery();
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO xbox_achievement_defs_v2
                    (account_id, title_id, achievement_id, scid, name, description, locked_description, secret, icon_url, gamerscore, rarity)
                VALUES ($account, $title, $id, $scid, $name, $desc, $locked, $secret, $icon, $score, $rarity)
                ON CONFLICT(account_id, title_id, achievement_id, scid) DO UPDATE SET
                    name = excluded.name,
                    description = excluded.description,
                    locked_description = excluded.locked_description,
                    secret = excluded.secret,
                    icon_url = excluded.icon_url,
                    gamerscore = excluded.gamerscore,
                    rarity = COALESCE(excluded.rarity, xbox_achievement_defs_v2.rarity);
                """;
            var pId = cmd.Parameters.Add("$id", SqliteType.Text);
            var pScid = cmd.Parameters.Add("$scid", SqliteType.Text);
            var pName = cmd.Parameters.Add("$name", SqliteType.Text);
            var pDesc = cmd.Parameters.Add("$desc", SqliteType.Text);
            var pLocked = cmd.Parameters.Add("$locked", SqliteType.Text);
            var pSecret = cmd.Parameters.Add("$secret", SqliteType.Integer);
            var pIcon = cmd.Parameters.Add("$icon", SqliteType.Text);
            var pScore = cmd.Parameters.Add("$score", SqliteType.Integer);
            var pRarity = cmd.Parameters.Add("$rarity", SqliteType.Real);
            cmd.Parameters.AddWithValue("$title", snapshot.TitleId);
            cmd.Parameters.AddWithValue("$account", accountId);

            foreach (var d in snapshot.Defs)
            {
                pId.Value = d.Id;
                pScid.Value = d.Scid;
                pName.Value = d.Name;
                pDesc.Value = d.Description;
                pLocked.Value = d.LockedDescription;
                pSecret.Value = d.Secret ? 1 : 0;
                pIcon.Value = d.IconUrl;
                pScore.Value = d.Gamerscore;
                pRarity.Value = (object?)d.RarityPercent ?? DBNull.Value;
                cmd.ExecuteNonQuery();
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO xbox_player_achievements_v2(account_id, title_id, achievement_id, scid, state, unlock_time, progress_current, progress_target)
                VALUES ($account, $title, $id, $scid, $state, $time, $cur, $target)
                ON CONFLICT(account_id, title_id, achievement_id, scid) DO UPDATE SET
                    state = CASE
                        WHEN xbox_player_achievements_v2.state = 'achieved' AND excluded.state != 'achieved'
                        THEN xbox_player_achievements_v2.state  -- never regress an unlock from a partial response
                        ELSE excluded.state END,
                    unlock_time = COALESCE(excluded.unlock_time, xbox_player_achievements_v2.unlock_time),
                    progress_current = COALESCE(excluded.progress_current, xbox_player_achievements_v2.progress_current),
                    progress_target = COALESCE(excluded.progress_target, xbox_player_achievements_v2.progress_target);
                """;
            var pId = cmd.Parameters.Add("$id", SqliteType.Text);
            var pScid = cmd.Parameters.Add("$scid", SqliteType.Text);
            var pState = cmd.Parameters.Add("$state", SqliteType.Text);
            var pTime = cmd.Parameters.Add("$time", SqliteType.Integer);
            var pCur = cmd.Parameters.Add("$cur", SqliteType.Real);
            var pTarget = cmd.Parameters.Add("$target", SqliteType.Real);
            cmd.Parameters.AddWithValue("$title", snapshot.TitleId);
            cmd.Parameters.AddWithValue("$account", accountId);

            foreach (var s in snapshot.PlayerState.Values)
            {
                pId.Value = s.Id;
                pScid.Value = s.Scid;
                pState.Value = s.State;
                pTime.Value = s.UnlockTime is { } t ? t.ToUnixTimeSeconds() : DBNull.Value;
                pCur.Value = (object?)s.ProgressCurrent ?? DBNull.Value;
                pTarget.Value = (object?)s.ProgressTarget ?? DBNull.Value;
                cmd.ExecuteNonQuery();
            }
        }

        var unlockedCount = snapshot.PlayerState.Values.Count(s => s.Unlocked);
        using (var touch = conn.CreateCommand())
        {
            // A truncated snapshot (Xbox 360 titles can return earned-only
            // lists) must never shrink a known total from title history.
            touch.CommandText = """
                UPDATE xbox_games_v2 SET ach_unlocked = $unlocked,
                    ach_total = CASE WHEN $total >= ach_total THEN $total ELSE ach_total END,
                    last_synced = $now
                WHERE account_id = $account AND title_id = $id
                """;
            touch.Parameters.AddWithValue("$account", accountId);
            touch.Parameters.AddWithValue("$unlocked", unlockedCount);
            touch.Parameters.AddWithValue("$total", snapshot.Defs.Count);
            touch.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            touch.Parameters.AddWithValue("$id", snapshot.TitleId);
            touch.ExecuteNonQuery();
        }

        tx.Commit();
    }

    public Xbox.XboxSnapshot? TryLoadXboxSnapshot(string accountId, string titleId)
    {
        using var conn = Open();

        var defs = new List<Xbox.XboxAchievementDef>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT achievement_id, scid, name, description, locked_description, secret, icon_url, gamerscore, rarity
                FROM xbox_achievement_defs_v2 WHERE account_id = $account AND title_id = $id
                """;
            cmd.Parameters.AddWithValue("$account", accountId);
            cmd.Parameters.AddWithValue("$id", titleId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                defs.Add(new Xbox.XboxAchievementDef(
                    reader.GetString(0), reader.GetString(1), reader.GetString(2),
                    reader.GetString(3), reader.GetString(4), reader.GetInt32(5) == 1,
                    reader.GetString(6), reader.GetInt32(7),
                    reader.IsDBNull(8) ? null : reader.GetDouble(8)));
            }
        }
        if (defs.Count == 0) return null;

        var state = new Dictionary<string, Xbox.XboxAchievementState>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT achievement_id, scid, state, unlock_time, progress_current, progress_target
                FROM xbox_player_achievements_v2 WHERE account_id = $account AND title_id = $id
                """;
            cmd.Parameters.AddWithValue("$account", accountId);
            cmd.Parameters.AddWithValue("$id", titleId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var s = new Xbox.XboxAchievementState(
                    reader.GetString(0), reader.GetString(1), reader.GetString(2),
                    reader.IsDBNull(3) ? null : DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(3)),
                    reader.IsDBNull(4) ? null : reader.GetDouble(4),
                    reader.IsDBNull(5) ? null : reader.GetDouble(5));
                state[s.Key] = s;
            }
        }

        return new Xbox.XboxSnapshot(titleId, defs, state, DateTimeOffset.MinValue);
    }

    /// <summary>When this title's achievements were last fetched from the service (null = never).</summary>
    public DateTimeOffset? GetXboxLastSynced(string accountId, string titleId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT last_synced FROM xbox_games_v2 WHERE account_id = $account AND title_id = $id";
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$id", titleId);
        return cmd.ExecuteScalar() is long synced and > 0
            ? DateTimeOffset.FromUnixTimeSeconds(synced)
            : null;
    }

    /// <summary>Achievement total for one cached Xbox title (0 = unknown). Used as the truncation hint.</summary>
    public int GetXboxAchTotal(string accountId, string titleId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT ach_total FROM xbox_games_v2 WHERE account_id = $account AND title_id = $id";
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$id", titleId);
        return cmd.ExecuteScalar() is long total ? (int)total : 0;
    }

    /// <summary>Idempotent unlock record. Returns false if this unlock was already known.</summary>
    public bool RecordXboxUnlock(string accountId, string titleId, string achievementId, string scid, DateTimeOffset unlockedAt)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT OR IGNORE INTO xbox_unlock_history_v2(account_id, title_id, achievement_id, scid, unlocked_at, detected_at)
            VALUES ($account, $title, $id, $scid, $time, $now)
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$title", titleId);
        cmd.Parameters.AddWithValue("$id", achievementId);
        cmd.Parameters.AddWithValue("$scid", scid);
        cmd.Parameters.AddWithValue("$time", unlockedAt.ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        return cmd.ExecuteNonQuery() > 0;
    }
}
