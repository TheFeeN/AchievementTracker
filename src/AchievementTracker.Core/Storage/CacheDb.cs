using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using AchievementTracker.Core.Models;
using AchievementTracker.Core.Services;
using Microsoft.Data.Sqlite;

namespace AchievementTracker.Core.Storage;

/// <summary>
/// A Steam game whose achievement checks are unresolved: SkipReason is
/// 'auto' (failure threshold reached), 'manual' (Settings), or null while the
/// game is still failing but not yet skipped. FailCount is the consecutive
/// transient-failure count since the last successful check.
/// </summary>
public readonly record struct SteamUnresolvedGame(
    uint AppId, string Name, int FailCount, string? SkipReason);

/// <summary>
/// Local SQLite cache so the library and previously synced achievements stay
/// browsable offline, and so the unlock watcher has a baseline to diff against.
/// </summary>
public sealed partial class CacheDb
{
    private readonly string _connectionString;

    /// <summary>The latest numbered SQLite schema understood by this build.</summary>
    public const int CurrentSchemaVersion = CacheDatabaseInitializer.CurrentSchemaVersion;

    /// <summary>The bounded lock wait applied to every cache connection.</summary>
    public const int BusyTimeoutMilliseconds = CacheDatabaseInitializer.BusyTimeoutMilliseconds;

    /// <summary>
    /// Non-null only when startup preserved a corrupt cache and restored a
    /// verified backup (or created a fresh reconstructable cache).
    /// </summary>
    public string? RecoveryWarning { get; }

    public CacheDb(string dbPath, string? steamAccountIdForMigration = null)
    {
        var initialization =
            CacheDatabaseInitializer.Initialize(dbPath, steamAccountIdForMigration);
        _connectionString = initialization.ConnectionString;
        RecoveryWarning = initialization.RecoveryWarning;
    }

    /// <summary>
    /// Hands the pre-account legacy Steam tables to <paramref name="steamAccountId"/>, the one
    /// thing a settings reload used to re-open the whole cache for (code review STM-09 + STO-10,
    /// 27 September 2026). The re-open re-ran the full initializer on the UI thread: two
    /// quick_checks and a verified backup copy, 300 to 550 ms on the owner's 23 MB cache, on
    /// every platform Save. The migration is one-time (a metadata marker), so once done this is
    /// a single SELECT.
    /// </summary>
    public void AdoptLegacySteamCache(string? steamAccountId)
    {
        using var connection = Open();
        CacheDatabaseInitializer.MigrateLegacySteam(connection, steamAccountId);
    }

    /// <summary>
    /// Closes every pooled SQLite connection so the final WAL checkpoint runs and
    /// the main database file holds the complete state on disk. Must be called at
    /// coordinated shutdown after the last cache user is drained — a process exit
    /// with pooled connections still open can strand recent writes in the WAL
    /// sidecar, where an unclean end loses them from the main file (M-05/M-01).
    /// </summary>
    public static void CloseAllConnections() => SqliteConnection.ClearAllPools();

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        CacheDatabaseInitializer.ConfigureConnection(connection);
        return connection;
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

    /// <summary>
    /// One cached library row, or null when the account has never synced that app.
    /// The now-playing banner and toast use this while the in-memory library list is
    /// still empty: the Steam watcher starts before the first library load finishes,
    /// and Steam presence carries only a numeric app id — no name and no icon.
    /// </summary>
    public OwnedGame? GetOwnedGame(string accountId, uint appId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT app_id, name, playtime_minutes, icon_hash, last_played
            FROM steam_games_v2 WHERE account_id = $account AND app_id = $id
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$id", (long)appId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        return new OwnedGame(
            (uint)reader.GetInt64(0),
            reader.GetString(1),
            reader.GetInt32(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? 0 : reader.GetInt64(4));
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

        // DLC separation Phase 3: batch state is read BEFORE the complete-save
        // delete below, because that delete would otherwise erase every stamp.
        // A new dated batch is created only when this title already had defs
        // (first-ever defs are baseline seeding, never "new content") and the
        // response is COMPLETE (a degraded partial must not invent history).
        var priorBatches = ReadSteamDefBatchMap(conn, tx, accountId, snapshot.AppId);
        long? newBatch = null;
        var newRows = 0;
        if (priorBatches.Count > 0 && snapshot.IsComplete)
        {
            newRows = snapshot.Defs.Count(d => !priorBatches.ContainsKey(d.ApiName));
            if (newRows > 0)
                newBatch = CreateSteamDeltaBatch(conn, tx, accountId, snapshot.AppId);
        }
        // The content-change record (0.55.26): the prior texts and the earned set, read before
        // the complete-save delete below, under the batch detector's own guard (a known title,
        // a complete response), diffed after the inserts.
        var changes = new List<DetectedContentChange>();
        if (priorBatches.Count > 0 && snapshot.IsComplete)
        {
            var priorTexts = ReadDefTexts(conn, tx,
                "SELECT api_name, display_name, description FROM steam_achievement_defs_v2 WHERE account_id = $account AND app_id = $id",
                ("$account", accountId), ("$id", (long)snapshot.AppId));
            var earned = ReadEarnedKeys(conn, tx,
                "SELECT api_name FROM steam_player_achievements_v2 WHERE account_id = $account AND app_id = $id AND unlocked = 1",
                ("$account", accountId), ("$id", (long)snapshot.AppId));
            var currentTexts = new Dictionary<string, ContentItemText>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in snapshot.Defs) currentTexts[d.ApiName] = new ContentItemText(d.DisplayName, d.Description);
            changes.AddRange(ContentChangeDetector.Diff(priorTexts, currentTexts, earned));
        }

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
            // batch_id is set on INSERT only (prior stamp or the new batch) and
            // deliberately absent from the conflict clause: a later save must
            // never move an existing row between batches.
            cmd.CommandText = """
                INSERT INTO steam_achievement_defs_v2
                    (account_id, app_id, api_name, display_name, description, hidden, icon_url, icon_gray_url, global_percent, batch_id)
                VALUES ($account, $id, $api, $name, $desc, $hidden, $icon, $gray, $pct, $batch)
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
            var pBatch = cmd.Parameters.Add("$batch", SqliteType.Integer);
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
                pBatch.Value = priorBatches.TryGetValue(d.ApiName, out var stamped)
                    ? (object?)stamped ?? DBNull.Value
                    : (object?)newBatch ?? DBNull.Value;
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

        var steamGameKey = snapshot.AppId.ToString(CultureInfo.InvariantCulture);
        var recorded = RecordContentChanges(conn, tx, "Steam", accountId, steamGameKey, changes);
        tx.Commit();
        if (newBatch is { } createdBatch)
            ContentBatchCreated?.Invoke("steam", steamGameKey, createdBatch, newRows);
        if (recorded > 0) ContentChangesRecorded?.Invoke("Steam", steamGameKey, recorded);
    }

    /// <summary>
    /// Stores a player-state answer. <paramref name="isComplete"/> says whether the list names
    /// EVERY achievement the game has: only then may its length replace the stored total.
    /// </summary>
    /// <remarks>
    /// Steam local mode's list is not (review M2, 26 Sept 2026): the client's files leave out
    /// locked hidden achievements, so the watcher's every poll used to cut the schema's 50 down
    /// to the 44 listed, and a player holding all 44 read 44 / 44, a completion that was never
    /// earned, which the library walk then skipped as finished for good.
    /// </remarks>
    public void UpdatePlayerState(string accountId, uint appId, IEnumerable<PlayerAchievement> state,
        bool isComplete = true)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        WritePlayerState(conn, accountId, appId, state, isComplete);
        tx.Commit();
    }

    /// <summary>
    /// Raised AFTER a commit that created a new dated content batch (platform
    /// "steam"/"xbox", the title key, the batch id, and how many rows landed in
    /// it). Display/announcement layers subscribe; storage never depends on it.
    /// </summary>
    public event Action<string, string, long, int>? ContentBatchCreated;

    /// <summary>api_name → stamped batch id (null = base/unassigned) for one Steam title.</summary>
    private static Dictionary<string, long?> ReadSteamDefBatchMap(
        SqliteConnection conn, SqliteTransaction tx, string accountId, uint appId)
    {
        var map = new Dictionary<string, long?>(StringComparer.OrdinalIgnoreCase);
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT api_name, batch_id FROM steam_achievement_defs_v2 WHERE account_id = $account AND app_id = $id";
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$id", (long)appId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            map[reader.GetString(0)] = reader.IsDBNull(1) ? null : reader.GetInt64(1);
        return map;
    }

    private static long CreateSteamDeltaBatch(
        SqliteConnection conn, SqliteTransaction tx, string accountId, uint appId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        // seen = 0: a delta batch is BORN unseen — that is what drives the row glow.
        // window_start (v17, 0.54.42): the game's previous snapshot time, read BEFORE this
        // save touches it — the rows appeared between that check and now, which is the
        // window the DLC sorter matches the store's release dates against.
        cmd.CommandText = """
            INSERT INTO steam_content_batches(account_id, app_id, batch_id, label, source, observed_at, seen, window_start, sort_settled)
            SELECT $account, $id, COALESCE(MAX(batch_id), 0) + 1,
                   'Title Update ' || (COALESCE(MAX(batch_id), 0) + 1), 'delta', $now, 0,
                   (SELECT last_synced FROM steam_games_v2 WHERE account_id = $account AND app_id = $id), 0
            FROM steam_content_batches WHERE account_id = $account AND app_id = $id
            RETURNING batch_id;
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$id", (long)appId);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        return (long)cmd.ExecuteScalar()!;
    }

    /// <summary>
    /// Applies a PSN group import plan to one Steam title (Phase 4). Per label:
    /// find-or-create a 'psn-import' batch, then stamp ONLY rows whose batch_id
    /// is NULL — a dated delta stamp or a future manual label always survives.
    /// Idempotent: a re-run creates nothing and stamps nothing new.
    /// </summary>
    public bool ApplySteamImportBatches(
        string accountId, uint appId,
        IReadOnlyList<(string Label, IReadOnlyList<string> Keys)> plan)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        var changed = false;
        foreach (var (label, keys) in plan)
        {
            var batchId = FindOrCreateImportBatch(
                conn, tx, "steam_content_batches", "app_id", (long)appId, accountId, label);
            using var stamp = conn.CreateCommand();
            stamp.Transaction = tx;
            stamp.CommandText = """
                UPDATE steam_achievement_defs_v2 SET batch_id = $batch
                WHERE account_id = $account AND app_id = $id AND api_name = $api AND batch_id IS NULL
                """;
            stamp.Parameters.AddWithValue("$batch", batchId);
            stamp.Parameters.AddWithValue("$account", accountId);
            stamp.Parameters.AddWithValue("$id", (long)appId);
            var pApi = stamp.Parameters.Add("$api", SqliteType.Text);
            foreach (var key in keys)
            {
                pApi.Value = key;
                changed |= stamp.ExecuteNonQuery() > 0;
            }
        }
        tx.Commit();
        return changed;
    }

    /// <summary>Xbox mirror of <see cref="ApplySteamImportBatches"/>; keys are "{scid}:{id}".</summary>
    public bool ApplyXboxImportBatches(
        string accountId, string titleId,
        IReadOnlyList<(string Label, IReadOnlyList<string> Keys)> plan)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        var changed = false;
        foreach (var (label, keys) in plan)
        {
            var batchId = FindOrCreateImportBatch(
                conn, tx, "xbox_content_batches", "title_id", titleId, accountId, label);
            using var stamp = conn.CreateCommand();
            stamp.Transaction = tx;
            stamp.CommandText = """
                UPDATE xbox_achievement_defs_v2 SET batch_id = $batch
                WHERE account_id = $account AND title_id = $id AND scid = $scid
                  AND achievement_id = $ach AND batch_id IS NULL
                """;
            stamp.Parameters.AddWithValue("$batch", batchId);
            stamp.Parameters.AddWithValue("$account", accountId);
            stamp.Parameters.AddWithValue("$id", titleId);
            var pScid = stamp.Parameters.Add("$scid", SqliteType.Text);
            var pAch = stamp.Parameters.Add("$ach", SqliteType.Text);
            foreach (var key in keys)
            {
                var separator = key.IndexOf(':', StringComparison.Ordinal);
                if (separator <= 0) continue;
                pScid.Value = key[..separator];
                pAch.Value = key[(separator + 1)..];
                changed |= stamp.ExecuteNonQuery() > 0;
            }
        }
        tx.Commit();
        return changed;
    }

    /// <summary>Steam app ids with at least one batch born unseen (the row glow).
    /// Only an explicit seen = 0 counts — backfilled/import/manual rows never glow.</summary>
    public IReadOnlySet<uint> GetSteamAppsWithUnseenBatches(string accountId)
    {
        var apps = new HashSet<uint>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT app_id FROM steam_content_batches WHERE account_id = $account AND COALESCE(seen, 1) != 1";
        cmd.Parameters.AddWithValue("$account", accountId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) apps.Add((uint)reader.GetInt64(0));
        return apps;
    }

    /// <summary>
    /// Achievement id → the name of the content group it belongs to, for the achievements
    /// that have one. Empty for a title whose achievements were never grouped.
    /// </summary>
    /// <remarks>
    /// These are the REAL groups — a dated delta batch the app watched arrive, an imported
    /// PlayStation DLC name, or a label the owner typed — as opposed to the inferred
    /// launch/post-launch split. The recap card prefers these precisely because they are
    /// data rather than a guess (0.51.24), which mirrors the display's own
    /// batch-beats-launch-split precedence.
    /// </remarks>
    public IReadOnlyDictionary<string, string> GetXboxAchievementGroups(
        string? accountId, string titleId)
    {
        var groups = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(accountId) || string.IsNullOrEmpty(titleId)) return groups;

        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT d.achievement_id, b.label
            FROM xbox_achievement_defs_v2 d
            JOIN xbox_content_batches b
              ON b.account_id = d.account_id AND b.title_id = d.title_id
             AND b.batch_id = d.batch_id
            WHERE d.account_id = $account AND d.title_id = $title
              AND d.batch_id IS NOT NULL AND IFNULL(b.label, '') <> ''
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$title", titleId);
        using var reader = cmd.ExecuteReader();
        // The same achievement can be stored under two SCIDs; either row names the same
        // group, so last-one-wins is harmless and avoids a DISTINCT over two text columns.
        while (reader.Read()) groups[reader.GetString(0)] = reader.GetString(1);
        return groups;
    }

    /// <summary>
    /// The distinct non-empty labels of a title's content batches — "which real group
    /// names does this title have right now", for the recap chip's late adoption
    /// (0.52.12). Order is storage order; callers only branch on the COUNT.
    /// </summary>
    public IReadOnlyList<string> GetXboxContentBatchLabels(string? accountId, string titleId)
    {
        var labels = new List<string>();
        if (string.IsNullOrEmpty(accountId) || string.IsNullOrEmpty(titleId)) return labels;

        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT DISTINCT label FROM xbox_content_batches
            WHERE account_id = $account AND title_id = $title AND IFNULL(label, '') <> ''
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$title", titleId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) labels.Add(reader.GetString(0));
        return labels;
    }

    /// <summary>Xbox title ids with at least one batch born unseen (the row glow).</summary>
    public IReadOnlySet<string> GetXboxTitlesWithUnseenBatches(string accountId)
    {
        var titles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT title_id FROM xbox_content_batches WHERE account_id = $account AND COALESCE(seen, 1) != 1";
        cmd.Parameters.AddWithValue("$account", accountId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) titles.Add(reader.GetString(0));
        return titles;
    }

    /// <summary>Opening the game acknowledges its batches; the glow clears.</summary>
    public void MarkSteamContentBatchesSeen(string accountId, uint appId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE steam_content_batches SET seen = 1 WHERE account_id = $account AND app_id = $id";
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$id", (long)appId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// True while a "Title Update" batch of this game still owes the user the DLC sorter's
    /// automatic offer (0.54.44, schema v18): every delta batch is born pending; Confirm, the
    /// sorter's "Don't ask for this game", and a rename settle it; X and "Not now" leave it, so
    /// the game asks again on its next open. Batches from before v18 are settled by migration.
    /// </summary>
    public bool HasPendingSteamSortOffer(string accountId, uint appId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM steam_content_batches WHERE account_id = $account AND app_id = $id AND source = 'delta' AND COALESCE(sort_settled, 1) != 1 LIMIT 1";
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$id", (long)appId);
        return cmd.ExecuteScalar() is not null;
    }

    /// <summary>"Don't ask for this game": every batch of the game stops offering. True when any did.</summary>
    public bool SettleSteamSortOffers(string accountId, uint appId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE steam_content_batches SET sort_settled = 1 WHERE account_id = $account AND app_id = $id AND COALESCE(sort_settled, 1) != 1";
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$id", (long)appId);
        return cmd.ExecuteNonQuery() > 0;
    }

    /// <summary>Xbox mirror of <see cref="MarkSteamContentBatchesSeen"/>.</summary>
    public void MarkXboxContentBatchesSeen(string accountId, string titleId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE xbox_content_batches SET seen = 1 WHERE account_id = $account AND title_id = $id";
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$id", titleId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// The owner renames a batch (Phase 3c). The label becomes his and the
    /// source becomes 'manual' — the top of the precedence ladder, which no
    /// import or delta may ever overwrite, and DisplayLabel stops dating it.
    /// Renaming is also the strongest possible acknowledgement, so it marks
    /// the batch seen.
    /// </summary>
    public void RenameSteamContentBatch(string accountId, uint appId, long batchId, string label)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE steam_content_batches SET label = $label, source = 'manual', seen = 1, sort_settled = 1
            WHERE account_id = $account AND app_id = $id AND batch_id = $batch
            """;
        cmd.Parameters.AddWithValue("$label", label);
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$id", (long)appId);
        cmd.Parameters.AddWithValue("$batch", batchId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Xbox mirror of <see cref="RenameSteamContentBatch"/>.</summary>
    public void RenameXboxContentBatch(string accountId, string titleId, long batchId, string label)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        // 0.54.52: a rename settles the sorter's offer here too (the Steam mirror did from v18).
        cmd.CommandText = """
            UPDATE xbox_content_batches SET label = $label, source = 'manual', seen = 1, sort_settled = 1
            WHERE account_id = $account AND title_id = $id AND batch_id = $batch
            """;
        cmd.Parameters.AddWithValue("$label", label);
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$id", titleId);
        cmd.Parameters.AddWithValue("$batch", batchId);
        cmd.ExecuteNonQuery();
    }

    [SuppressMessage("Security", "CA2100", Justification =
        "Table/column names are private compile-time constants; values are parameterized.")]
    private static long FindOrCreateImportBatch(
        SqliteConnection conn, SqliteTransaction tx,
        string table, string keyColumn, object titleKey, string accountId, string label)
    {
        using (var find = conn.CreateCommand())
        {
            find.Transaction = tx;
            find.CommandText =
                $"SELECT batch_id FROM {table} WHERE account_id = $account AND {keyColumn} = $id " +
                "AND source = 'psn-import' AND label = $label";
            find.Parameters.AddWithValue("$account", accountId);
            find.Parameters.AddWithValue("$id", titleKey);
            find.Parameters.AddWithValue("$label", label);
            if (find.ExecuteScalar() is long existing) return existing;
        }
        using var create = conn.CreateCommand();
        create.Transaction = tx;
        // seen = 1: an import names existing content, it is not a new-content event.
        create.CommandText =
            $"INSERT INTO {table}(account_id, {keyColumn}, batch_id, label, source, observed_at, seen) " +
            $"SELECT $account, $id, COALESCE(MAX(batch_id), 0) + 1, $label, 'psn-import', $now, 1 " +
            $"FROM {table} WHERE account_id = $account AND {keyColumn} = $id RETURNING batch_id;";
        create.Parameters.AddWithValue("$account", accountId);
        create.Parameters.AddWithValue("$id", titleKey);
        create.Parameters.AddWithValue("$label", label);
        create.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        return (long)create.ExecuteScalar()!;
    }

    /// <summary>Dated content batches for one Steam title, keyed by batch id.</summary>
    public IReadOnlyDictionary<long, ContentBatch> GetSteamContentBatches(string accountId, uint appId)
    {
        var batches = new Dictionary<long, ContentBatch>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT batch_id, label, source, observed_at, window_start, sort_rank FROM steam_content_batches WHERE account_id = $account AND app_id = $id";
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$id", (long)appId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            batches[reader.GetInt64(0)] = new ContentBatch(
                reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(3)))
            {
                WindowStart = reader.IsDBNull(4) ? null : DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(4)),
                SortRank = reader.IsDBNull(5) ? null : reader.GetInt64(5),
            };
        }
        return batches;
    }

    /// <summary>
    /// Applies the DLC sorter's confirmed groups to one Steam title (0.54.42): each section
    /// becomes a batch — an existing batch with that exact label is reused, else a new
    /// <c>manual</c> one — and its rows are stamped into it, MOVING them from wherever they
    /// were. Batches left with no rows are removed, and the game's batches are marked seen.
    /// True when anything changed.
    /// </summary>
    /// <remarks>
    /// This is the one write that may re-stamp a row. The imports and the delta save never
    /// move a stamped row (their whole safety rests on it); a user pressing Confirm in the
    /// sorter is the owner of the grouping and may put any row anywhere. An emptied batch is
    /// deleted rather than kept, because a batch with no rows draws no header and would only
    /// resurface as a stale label in a later find-by-label.
    /// </remarks>
    public bool ApplySteamSortPlan(
        string accountId, uint appId,
        IReadOnlyList<(string Label, IReadOnlyList<string> Keys)> sections)
    {
        ArgumentNullException.ThrowIfNull(sections);
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        var changed = ApplySortPlanCore(conn, tx,
            "steam_content_batches", "steam_achievement_defs_v2", "app_id", (long)appId, accountId, sections,
            (c, t, batchId, keys) =>
            {
                using var stamp = c.CreateCommand();
                stamp.Transaction = t;
                stamp.CommandText = """
                    UPDATE steam_achievement_defs_v2 SET batch_id = $batch
                    WHERE account_id = $account AND app_id = $id AND api_name = $api
                      AND (batch_id IS NULL OR batch_id != $batch)
                    """;
                stamp.Parameters.AddWithValue("$batch", batchId);
                stamp.Parameters.AddWithValue("$account", accountId);
                stamp.Parameters.AddWithValue("$id", (long)appId);
                var pApi = stamp.Parameters.Add("$api", SqliteType.Text);
                var moved = false;
                foreach (var key in keys)
                {
                    pApi.Value = key;
                    moved |= stamp.ExecuteNonQuery() > 0;
                }
                return moved;
            });
        tx.Commit();
        return changed;
    }

    /// <summary>
    /// The sort plan's batch-table half, shared by both platforms (0.54.52): per section a
    /// find-or-create manual batch and the platform's own row stamp, then the prune of emptied
    /// batches, the seen/settled mark, and the ranks (0.54.48, v19). Only the batches the dialog
    /// showed are ranked; any other keeps its rank, and the panes fall back to the batch id for
    /// a rank never chosen. A rank already in place writes nothing.
    /// </summary>
    [SuppressMessage("Security", "CA2100", Justification =
        "Table/column names are private compile-time constants; values are parameterized.")]
    private static bool ApplySortPlanCore(
        SqliteConnection conn, SqliteTransaction tx,
        string batchTable, string defsTable, string keyColumn, object titleKey, string accountId,
        IReadOnlyList<(string Label, IReadOnlyList<string> Keys)> sections,
        Func<SqliteConnection, SqliteTransaction, long, IReadOnlyList<string>, bool> stampRows)
    {
        var changed = false;
        var order = new List<long>();
        foreach (var (label, keys) in sections)
        {
            if (string.IsNullOrWhiteSpace(label) || keys.Count == 0) continue;
            var batchId = FindOrCreateManualBatch(conn, tx, batchTable, keyColumn, titleKey, accountId, label.Trim());
            if (!order.Contains(batchId)) order.Add(batchId);
            changed |= stampRows(conn, tx, batchId, keys);
        }

        using (var prune = conn.CreateCommand())
        {
            prune.Transaction = tx;
            prune.CommandText =
                $"DELETE FROM {batchTable} WHERE account_id = $account AND {keyColumn} = $id AND batch_id NOT IN (" +
                $"SELECT DISTINCT batch_id FROM {defsTable} WHERE account_id = $account AND {keyColumn} = $id AND batch_id IS NOT NULL)";
            prune.Parameters.AddWithValue("$account", accountId);
            prune.Parameters.AddWithValue("$id", titleKey);
            changed |= prune.ExecuteNonQuery() > 0;
        }

        using (var seen = conn.CreateCommand())
        {
            seen.Transaction = tx;
            // 0.54.44: Confirm also settles the automatic offer (v18), even with rows left unsorted.
            seen.CommandText =
                $"UPDATE {batchTable} SET seen = 1, sort_settled = 1 WHERE account_id = $account AND {keyColumn} = $id " +
                "AND (COALESCE(seen, 1) != 1 OR COALESCE(sort_settled, 1) != 1)";
            seen.Parameters.AddWithValue("$account", accountId);
            seen.Parameters.AddWithValue("$id", titleKey);
            changed |= seen.ExecuteNonQuery() > 0;
        }

        using (var rank = conn.CreateCommand())
        {
            rank.Transaction = tx;
            rank.CommandText =
                $"UPDATE {batchTable} SET sort_rank = $rank WHERE account_id = $account AND {keyColumn} = $id " +
                "AND batch_id = $batch AND COALESCE(sort_rank, -1) != $rank";
            rank.Parameters.AddWithValue("$account", accountId);
            rank.Parameters.AddWithValue("$id", titleKey);
            var pBatch = rank.Parameters.Add("$batch", SqliteType.Integer);
            var pRank = rank.Parameters.Add("$rank", SqliteType.Integer);
            for (var i = 0; i < order.Count; i++)
            {
                pBatch.Value = order[i];
                pRank.Value = i + 1;
                changed |= rank.ExecuteNonQuery() > 0;
            }
        }
        return changed;
    }

    [SuppressMessage("Security", "CA2100", Justification =
        "Table/column names are private compile-time constants; values are parameterized.")]
    private static long FindOrCreateManualBatch(
        SqliteConnection conn, SqliteTransaction tx,
        string table, string keyColumn, object titleKey, string accountId, string label)
    {
        using (var find = conn.CreateCommand())
        {
            find.Transaction = tx;
            find.CommandText =
                $"SELECT batch_id FROM {table} WHERE account_id = $account AND {keyColumn} = $id AND label = $label";
            find.Parameters.AddWithValue("$account", accountId);
            find.Parameters.AddWithValue("$id", titleKey);
            find.Parameters.AddWithValue("$label", label);
            if (find.ExecuteScalar() is long existing) return existing;
        }
        using var create = conn.CreateCommand();
        create.Transaction = tx;
        create.CommandText =
            $"INSERT INTO {table}(account_id, {keyColumn}, batch_id, label, source, observed_at, seen) " +
            $"SELECT $account, $id, COALESCE(MAX(batch_id), 0) + 1, $label, 'manual', $now, 1 " +
            $"FROM {table} WHERE account_id = $account AND {keyColumn} = $id RETURNING batch_id;";
        create.Parameters.AddWithValue("$account", accountId);
        create.Parameters.AddWithValue("$id", titleKey);
        create.Parameters.AddWithValue("$label", label);
        create.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        return (long)create.ExecuteScalar()!;
    }

    /// <summary>api_name → batch id for one Steam title (stamped rows only).</summary>
    public IReadOnlyDictionary<string, long> GetSteamDefBatchIds(string accountId, uint appId)
    {
        var map = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT api_name, batch_id FROM steam_achievement_defs_v2 WHERE account_id = $account AND app_id = $id AND batch_id IS NOT NULL";
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$id", (long)appId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) map[reader.GetString(0)] = reader.GetInt64(1);
        return map;
    }

    /// <summary>
    /// Stores display names/descriptions the background walk received for free, for games whose
    /// schema has never been fetched. Steam's GetPlayerAchievements returns name/description
    /// beside the state whenever a language is requested (the app always does), so the walk that
    /// only wanted unlock state already holds the strings — before this, they were parsed and
    /// dropped, leaving the unlock history with no name to show (0.48.8's fallback).
    ///
    /// Deliberately FILL-ONLY, and deliberately NOT a snapshot save:
    /// <list type="bullet">
    /// <item>no DELETE — this is not a complete snapshot and must never authorise pruning;</item>
    /// <item>a value already stored is never replaced, so a real schema load (which alone carries
    /// icons, hidden flags and rarity) always wins and a later walk cannot blank it — the
    /// <c>0.45.19</c> no-shrink lesson, which is why this does not reuse
    /// <see cref="SaveSnapshot"/>'s upsert;</item>
    /// <item>icons, hidden and global_percent are left untouched entirely — the walk has none of
    /// them, and writing empties would look like data.</item>
    /// </list>
    /// Rows with no name in the response are skipped rather than stored blank.
    /// </summary>
    public void FillMissingAchievementNames(
        string accountId, uint appId, IEnumerable<PlayerAchievement> state)
    {
        var usable = state.Where(item =>
            !string.IsNullOrWhiteSpace(item.ApiName) &&
            !string.IsNullOrWhiteSpace(item.DisplayName)).ToList();
        if (usable.Count == 0) return;

        using var conn = Open();
        using var tx = conn.BeginTransaction();

        // Phase 3: this walk sees every achievement (locked included), so an
        // api name the cache has never stored for an already-known game IS new
        // content — the delta detector must cover this sink too, or rows sneak
        // in unbatched here and the later schema fetch treats them as old.
        var priorBatches = ReadSteamDefBatchMap(conn, tx, accountId, appId);
        long? newBatch = null;
        var newRows = 0;
        if (priorBatches.Count > 0)
        {
            newRows = usable.Count(item => !priorBatches.ContainsKey(item.ApiName));
            if (newRows > 0)
                newBatch = CreateSteamDeltaBatch(conn, tx, accountId, appId);
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO steam_achievement_defs_v2
                    (account_id, app_id, api_name, display_name, description, hidden, icon_url, icon_gray_url, batch_id)
                VALUES ($account, $id, $api, $name, $desc, 0, '', '', $batch)
                ON CONFLICT(account_id, app_id, api_name) DO UPDATE SET
                    display_name = CASE
                        WHEN IFNULL(TRIM(steam_achievement_defs_v2.display_name), '') = ''
                        THEN excluded.display_name ELSE steam_achievement_defs_v2.display_name END,
                    description = CASE
                        WHEN IFNULL(TRIM(steam_achievement_defs_v2.description), '') = ''
                        THEN excluded.description ELSE steam_achievement_defs_v2.description END;
                """;
            cmd.Parameters.AddWithValue("$account", accountId);
            cmd.Parameters.AddWithValue("$id", (long)appId);
            var pApi = cmd.Parameters.Add("$api", SqliteType.Text);
            var pName = cmd.Parameters.Add("$name", SqliteType.Text);
            var pDesc = cmd.Parameters.Add("$desc", SqliteType.Text);
            var pBatch = cmd.Parameters.Add("$batch", SqliteType.Integer);

            foreach (var item in usable)
            {
                pApi.Value = item.ApiName;
                pName.Value = item.DisplayName;
                pDesc.Value = item.Description ?? "";
                pBatch.Value = priorBatches.TryGetValue(item.ApiName, out var stamped)
                    ? (object?)stamped ?? DBNull.Value
                    : (object?)newBatch ?? DBNull.Value;
                cmd.ExecuteNonQuery();
            }
        }
        tx.Commit();
        if (newBatch is { } createdBatch)
            ContentBatchCreated?.Invoke("steam", appId.ToString(CultureInfo.InvariantCulture), createdBatch, newRows);
    }

    /// <summary>
    /// Persists a partial Steam Community progress refresh without claiming that the complete player
    /// state was checked. Rows already exist because the watcher loads a full snapshot before it can
    /// refresh progress; an unknown API name is deliberately ignored.
    /// </summary>
    public void UpdatePlayerProgress(
        string accountId, uint appId, IEnumerable<AchievementProgress> progress)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE steam_player_achievements_v2
            SET progress_current = $current, progress_target = $target
            WHERE account_id = $account AND app_id = $id AND api_name = $api;
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$id", (long)appId);
        var pApi = cmd.Parameters.Add("$api", SqliteType.Text);
        var pCurrent = cmd.Parameters.Add("$current", SqliteType.Real);
        var pTarget = cmd.Parameters.Add("$target", SqliteType.Real);
        foreach (var item in progress)
        {
            pApi.Value = item.ApiName;
            pCurrent.Value = item.Current;
            pTarget.Value = item.Target;
            cmd.ExecuteNonQuery();
        }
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
                ach_fail_count = 0, ach_skip_reason = NULL,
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
        // 0.55.104: every write of the raw pair re-derives the counted pair (one function).
        RecountSteamGame(conn, null, accountId, appId);
    }

    /// <summary>Records the achievement counts for a game (total 0 = no achievement support).</summary>
    public void UpdateGameCounts(string accountId, uint appId, int unlocked, int total)
    {
        using var conn = Open();
        WriteGameCounts(conn, accountId, appId, unlocked, total);
    }

    /// <summary>
    /// Local mode's schema-only record (0.54.16): stores the game's authoritative total while
    /// saying nothing about the player's unlocked count. <c>ach_unlocked</c> deliberately stays
    /// untouched — the column has been nullable since v2, and NULL is the honest value when no
    /// local Steam data for the game exists on this PC: a 0 would claim a fact the app cannot
    /// know, because unlocks may exist on another device the local files never saw. The stamps
    /// mirror a successful check so <c>LibrarySyncPlanner.ShouldSync</c> re-visits the game only
    /// when it is next played — which is also the only event that can create local data here.
    /// </summary>
    public void UpdateGameTotalOnly(string accountId, uint appId, int total)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE steam_games_v2 SET
                ach_total = $total,
                ach_synced = $now, ach_attempted = $now,
                ach_fail_count = 0, ach_skip_reason = NULL,
                ach_checked_last_played = last_played
            WHERE account_id = $account AND app_id = $id
            """;
        cmd.Parameters.AddWithValue("$total", total);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$id", (long)appId);
        cmd.ExecuteNonQuery();
        RecountSteamGame(conn, null, accountId, appId); // 0.55.104
    }

    /// <summary>
    /// Records a background player-state check that came back carrying NO achievements.
    /// </summary>
    /// <remarks>
    /// CR-15 (audit 2026-07 finding #2). "The response listed none" is a weaker claim than "this
    /// game has none", and the walk cannot tell them apart: <c>GetPlayerAchievementsAsync</c>
    /// returns an empty list for a genuine no-stats title AND for a 200 whose <c>playerstats</c>
    /// object simply carries no <c>achievements</c> array — the empty-but-successful shape
    /// <c>0.48.7</c> had to handle at the library level. Feeding both into
    /// <see cref="UpdateGameCounts"/> hard-overwrote <c>ach_total</c> with 0 (the complete branch
    /// assigns rather than MAXes) and stamped <c>ach_checked_last_played = last_played</c>, which
    /// makes <c>LibrarySyncPlanner.ShouldSync</c> return false until the owner plays the game
    /// again — so a real game silently read as "No achievements" and the walk would not revisit
    /// it to find out otherwise.
    ///
    /// So: seal the row as "no achievements" only when nothing already stored contradicts it. If a
    /// positive total IS stored, the response is contradicted by better evidence — keep the total,
    /// do NOT mark the game checked, and stamp only the attempt so the retry schedule still
    /// applies. Withholding the freshness stamp on an unusable answer follows the 0.48.13 rule.
    /// Note the sibling writer in <c>UpdatePlayerState</c> already guards its own call with
    /// <c>if (total > 0)</c>; this path was the one that did not.
    ///
    /// 0.48.29 (self-review, 29 July 2026): <c>ach_total</c> alone is NOT enough evidence, because
    /// the routine trigger for this path guarantees it was never written. A title whose per-user
    /// stats Steam has not materialised gets a <see cref="SaveSnapshot"/> with N definitions and an
    /// EMPTY player state — and <c>WritePlayerState</c>'s <c>if (total > 0)</c> gate then skips
    /// <c>WriteGameCounts</c>, so <c>ach_total</c> stays NULL while N definition rows sit in
    /// <c>steam_achievement_defs_v2</c> saying the game plainly has achievements. Probing only
    /// <c>ach_total</c> read 0 and sealed the row anyway — byte-for-byte the outcome this method
    /// exists to prevent, with the contradicting evidence invisible to it. Cached definitions are
    /// therefore the second contradiction signal: if EITHER says the game has achievements, skip
    /// the seal.
    ///
    /// 0.52.54 (audit 2026-07 lead 6, owner decision 12 August 2026): both signals share a blind
    /// spot the veto cannot close from inside this class — a NEVER-OPENED title has neither,
    /// because the walk fetches no schema, so nothing stored can ever contradict the seal. The
    /// walk's empty branch in <c>LibrarySyncService</c> therefore corroborates with the per-game
    /// schema BEFORE calling this on a title with no stored evidence (see
    /// <see cref="HasAchievementEvidence(string, uint)"/>). This method keeps its own probe as the
    /// last-line guard regardless: the seal must stay safe for any caller that skips the
    /// corroboration.
    /// </remarks>
    public void RecordEmptyPlayerStateCheck(string accountId, uint appId)
    {
        using var conn = Open();

        if (HasAchievementEvidence(conn, accountId, appId))
        {
            MarkSyncAttempt(conn, accountId, appId);
            return;
        }

        WriteGameCounts(conn, accountId, appId, 0, 0);
    }

    /// <summary>
    /// True when something already stored says this game HAS achievements: a positive
    /// stored total, or cached definition rows. Either contradicts an empty live answer.
    /// </summary>
    /// <remarks>
    /// The two signals deliberately cover each other's blind spot (0.48.29): a title whose
    /// per-user stats Steam has not materialised saves N definitions while
    /// <c>WritePlayerState</c>'s <c>if (total &gt; 0)</c> gate leaves <c>ach_total</c> NULL.
    /// Exposed for 0.52.54 so the library walk can tell an empty answer it can safely record
    /// from one that needs schema corroboration before it reaches the seal in
    /// <see cref="RecordEmptyPlayerStateCheck"/>.
    /// </remarks>
    public bool HasAchievementEvidence(string accountId, uint appId)
    {
        using var conn = Open();
        return HasAchievementEvidence(conn, accountId, appId);
    }

    private static bool HasAchievementEvidence(SqliteConnection conn, string accountId, uint appId)
    {
        using var probe = conn.CreateCommand();
        probe.CommandText = """
            SELECT COALESCE((SELECT ach_total FROM steam_games_v2
                             WHERE account_id = $account AND app_id = $id), 0) > 0
                OR EXISTS (SELECT 1 FROM steam_achievement_defs_v2
                           WHERE account_id = $account AND app_id = $id)
            """;
        probe.Parameters.AddWithValue("$account", accountId);
        probe.Parameters.AddWithValue("$id", (long)appId);
        return probe.ExecuteScalar() is long l && l != 0;
    }

    /// <summary>Marks a failed/indeterminate achievement check so it is retried on a schedule, not every launch.</summary>
    public void MarkSyncAttempt(string accountId, uint appId)
    {
        using var conn = Open();
        MarkSyncAttempt(conn, accountId, appId);
    }

    private static void MarkSyncAttempt(SqliteConnection conn, string accountId, uint appId)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE steam_games_v2 SET ach_attempted = $now WHERE account_id = $account AND app_id = $id";
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$id", (long)appId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Records a transient per-game check failure: stamps the attempt and grows the consecutive
    /// failure count; at <see cref="Services.LibrarySyncPlanner.AutoSkipFailureThreshold"/> the
    /// game is skipped from automatic checks (Steam serves a permanent 500 for some
    /// broken/delisted apps). Any successful check resets the count and clears the skip.
    /// </summary>
    public void MarkSyncFailure(string accountId, uint appId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE steam_games_v2 SET
                ach_attempted = $now,
                ach_fail_count = COALESCE(ach_fail_count, 0) + 1,
                ach_skip_reason = CASE
                    WHEN ach_skip_reason IS NULL AND COALESCE(ach_fail_count, 0) + 1 >= $threshold
                    THEN 'auto' ELSE ach_skip_reason END
            WHERE account_id = $account AND app_id = $id
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$threshold", Services.LibrarySyncPlanner.AutoSkipFailureThreshold);
        cmd.Parameters.AddWithValue("$id", (long)appId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Manually excludes a game from automatic achievement checks, or re-includes it.
    /// Re-including resets the failure count so the game gets a fresh run at the
    /// auto-skip threshold. Manual per-game view/Refresh always live-checks regardless.
    /// </summary>
    public void SetSteamAchievementSkip(string accountId, uint appId, bool skip)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = skip
            ? "UPDATE steam_games_v2 SET ach_skip_reason = 'manual' WHERE account_id = $account AND app_id = $id"
            : "UPDATE steam_games_v2 SET ach_skip_reason = NULL, ach_fail_count = 0 WHERE account_id = $account AND app_id = $id";
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$id", (long)appId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Games whose achievement checks are unresolved: skipped (auto or manual), or never
    /// successfully checked despite attempts. Feeds the Settings > Steam problem-games list.
    /// </summary>
    public IReadOnlyList<SteamUnresolvedGame> ListUnresolvedSteamGames(string accountId)
    {
        var games = new List<SteamUnresolvedGame>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT app_id, name, COALESCE(ach_fail_count, 0), ach_skip_reason
            FROM steam_games_v2
            WHERE account_id = $account AND (ach_skip_reason IS NOT NULL
                OR (ach_synced IS NULL AND ach_attempted IS NOT NULL))
            ORDER BY name COLLATE NOCASE
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            games.Add(new SteamUnresolvedGame(
                (uint)reader.GetInt64(0), reader.GetString(1), reader.GetInt32(2),
                reader.IsDBNull(3) ? null : reader.GetString(3)));
        }
        return games;
    }

    /// <summary>Per-game achievement-check metadata for every cached game (Total null = support unknown).</summary>
    public IReadOnlyDictionary<uint, Services.SteamGameSyncInfo> GetGameSyncInfo(string accountId)
    {
        var info = new Dictionary<uint, Services.SteamGameSyncInfo>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        // needs_names: this game has unlock rows but no cached definitions, so the app knows
        // something was earned and cannot name it. Drives the one-time catch-up in
        // Services.LibrarySyncPlanner.ShouldSync; clears itself once names are stored.
        cmd.CommandText = """
            SELECT g.app_id, g.ach_unlocked, g.ach_total, g.ach_synced, g.ach_attempted,
                   g.last_played, g.ach_checked_last_played, g.ach_skip_reason,
                   (EXISTS (SELECT 1 FROM steam_player_achievements_v2 p
                            WHERE p.account_id = g.account_id AND p.app_id = g.app_id
                              AND p.unlocked = 1)
                    AND NOT EXISTS (SELECT 1 FROM steam_achievement_defs_v2 d
                                    WHERE d.account_id = g.account_id AND d.app_id = g.app_id)),
                   g.counted_unlocked, g.counted_total,
            """ + BaseSetCompleteSql + """

            FROM steam_games_v2 g WHERE g.account_id = $account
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
                reader.IsDBNull(6) ? null : reader.GetInt64(6),
                !reader.IsDBNull(7),
                !reader.IsDBNull(8) && reader.GetInt64(8) != 0,
                // ach_unlocked NULL beside a known total is local mode's schema-only record
                // (UpdateGameTotalOnly): the total is fact, the unlocked count is unknown.
                UnlockedKnown: !reader.IsDBNull(1),
                CountedUnlocked: reader.IsDBNull(9) || reader.IsDBNull(10) ? null : reader.GetInt32(9),
                CountedTotal: reader.IsDBNull(9) || reader.IsDBNull(10) ? null : reader.GetInt32(10),
                BaseSetComplete: reader.GetInt64(11) != 0); // 0.55.106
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

    /// <summary>
    /// The cross-platform unlock history feed: every dated unlocked achievement/trophy
    /// the cache knows for the given accounts, newest first, with its cached definition
    /// and game names. A null/empty account contributes no rows. Undated unlocks (some
    /// Xbox 360 rows report no time) are deliberately omitted — the feed is chronological.
    /// Paged via limit/offset for the "Show more" batches.
    ///
    /// The definition join is a LEFT JOIN on purpose. The player-state row is the authority
    /// for "this was earned"; the definition only supplies display data, and it may legitimately
    /// be absent — the background library walk stores player state without ever fetching a
    /// schema (<c>LibrarySyncService</c> → <see cref="UpdatePlayerState"/>), so definitions
    /// exist only for games whose achievement list has been loaded. An inner join therefore
    /// hid most of the Steam history: measured against the live cache on 27 July 2026, 1,873
    /// of 3,656 dated Steam unlocks were dropped, while <see cref="GetMonthlyUnlockCounts"/>
    /// and <see cref="GetPlatformStats"/> counted all of them — the chart and the list below it
    /// disagreed on screen. The same join also erased any unlock whose definition was pruned by
    /// a later complete snapshot (CR-12 §8.6); that path had never fired in practice, but it is
    /// closed here too. Names for definition-less rows come from
    /// <see cref="Services.UnlockHistoryFeed.FallbackName"/>.
    ///
    /// The GAMES join stays inner deliberately: no code path deletes a game row, and a row with
    /// no game name has no context to show.
    /// </summary>
    /// <summary>The dated-unlock union shared by the feed, the calendar's day view, and the
    /// day-count aggregate (0.50.3) — one copy so they can never disagree about what counts as
    /// a dated unlock. RPCS3 joined it in 0.55.17 as its own platform row (owner decision,
    /// 22 September 2026: the history, the calendar and the away digest all show it, and it
    /// touches no PlayStation total). Its rows have no rarity, its game name falls back to
    /// the set's own title until the game is linked, and its definitions are written with the
    /// set, so a missing name only means a set folder without its TROPCONF.</summary>
    private const string UnlockFeedUnion = """
                SELECT 'Steam' AS platform, g.name AS game_name,
                       COALESCE(d.display_name, (SELECT c.item_name FROM content_changes c
                           WHERE c.platform = 'Steam' AND c.account_id = p.account_id
                             AND c.game_key = CAST(p.app_id AS TEXT) AND c.item_key = p.api_name COLLATE NOCASE
                             AND c.kind = 'removed' ORDER BY c.observed_at DESC, c.id DESC LIMIT 1)) AS item_name,
                       p.unlock_time AS unlocked_at, d.global_percent AS rarity,
                       NULL AS gamerscore, NULL AS trophy_type, p.api_name AS identifier
                FROM steam_player_achievements_v2 p
                LEFT JOIN steam_achievement_defs_v2 d
                  ON d.account_id = p.account_id AND d.app_id = p.app_id AND d.api_name = p.api_name
                JOIN steam_games_v2 g ON g.account_id = p.account_id AND g.app_id = p.app_id
                WHERE p.account_id = $steam AND p.unlocked = 1 AND IFNULL(p.unlock_time, 0) > 0
                UNION ALL
                SELECT 'Xbox', g.name,
                       COALESCE(d.name, (SELECT c.item_name FROM content_changes c
                           WHERE c.platform = 'Xbox' AND c.account_id = p.account_id
                             AND c.game_key = p.title_id AND c.item_key = p.scid || ':' || p.achievement_id
                             AND c.kind = 'removed' ORDER BY c.observed_at DESC, c.id DESC LIMIT 1)),
                       p.unlock_time, d.rarity, d.gamerscore, NULL,
                       p.achievement_id
                FROM xbox_player_achievements_v2 p
                LEFT JOIN xbox_achievement_defs_v2 d
                  ON d.account_id = p.account_id AND d.title_id = p.title_id
                 AND d.achievement_id = p.achievement_id AND d.scid = p.scid
                JOIN xbox_games_v2 g ON g.account_id = p.account_id AND g.title_id = p.title_id
                WHERE p.account_id = $xbox AND LOWER(p.state) = 'achieved'
                  AND IFNULL(p.unlock_time, 0) > 0
                UNION ALL
                SELECT 'PlayStation', g.name,
                       COALESCE(d.name, (SELECT c.item_name FROM content_changes c
                           WHERE c.platform = 'PlayStation' AND c.account_id = p.account_id
                             AND c.game_key = p.np_comm_id AND c.item_key = CAST(p.trophy_id AS TEXT)
                             AND c.kind = 'removed' ORDER BY c.observed_at DESC, c.id DESC LIMIT 1)),
                       p.earned_at, p.rarity, NULL, d.type,
                       CAST(p.trophy_id AS TEXT)
                FROM psn_player_trophies p
                LEFT JOIN psn_trophy_defs d
                  ON d.account_id = p.account_id AND d.np_comm_id = p.np_comm_id
                 AND d.trophy_id = p.trophy_id
                JOIN psn_games g ON g.account_id = p.account_id AND g.np_comm_id = p.np_comm_id
                WHERE p.account_id = $psn AND p.earned = 1 AND IFNULL(p.earned_at, 0) > 0
                UNION ALL
                SELECT 'RPCS3', COALESCE(NULLIF(g.game_name, ''), g.title_name),
                       COALESCE(d.name, (SELECT c.item_name FROM content_changes c
                           WHERE c.platform = 'RPCS3' AND c.account_id = p.account_id
                             AND c.game_key = p.np_comm_id AND c.item_key = CAST(p.trophy_id AS TEXT)
                             AND c.kind = 'removed' ORDER BY c.observed_at DESC, c.id DESC LIMIT 1)),
                       p.earned_at,
                       NULL, NULL, d.type, CAST(p.trophy_id AS TEXT)
                FROM rpcs3_player_trophies p
                LEFT JOIN rpcs3_trophy_defs d
                  ON d.account_id = p.account_id AND d.np_comm_id = p.np_comm_id
                 AND d.trophy_id = p.trophy_id
                JOIN rpcs3_games g ON g.account_id = p.account_id AND g.np_comm_id = p.np_comm_id
                WHERE p.account_id = $rpcs3 AND p.earned = 1 AND IFNULL(p.earned_at, 0) > 0
        """;

    public IReadOnlyList<UnlockHistoryEntry> GetUnlockHistoryFeed(
        string? steamAccountId, string? xboxAccountId, string? psnAccountId, string? rpcs3Profile,
        int limit, int offset)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT platform, game_name, item_name, unlocked_at, rarity, gamerscore, trophy_type,
                   identifier
            FROM ({UnlockFeedUnion})
            ORDER BY unlocked_at DESC, platform, game_name, item_name
            LIMIT $limit OFFSET $offset
            """;
        AddUnlockFeedAccounts(cmd, steamAccountId, xboxAccountId, psnAccountId, rpcs3Profile);
        cmd.Parameters.AddWithValue("$limit", limit);
        cmd.Parameters.AddWithValue("$offset", offset);
        return ReadFeedRows(cmd);
    }

    /// <summary>Dated unlocks inside [from, to) — the calendar's click-a-day view (0.50.3).</summary>
    public IReadOnlyList<UnlockHistoryEntry> GetUnlockHistoryRange(
        string? steamAccountId, string? xboxAccountId, string? psnAccountId, string? rpcs3Profile,
        long fromUnix, long toUnixExclusive)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT platform, game_name, item_name, unlocked_at, rarity, gamerscore, trophy_type,
                   identifier
            FROM ({UnlockFeedUnion})
            WHERE unlocked_at >= $from AND unlocked_at < $to
            ORDER BY unlocked_at, platform, game_name, item_name
            """;
        AddUnlockFeedAccounts(cmd, steamAccountId, xboxAccountId, psnAccountId, rpcs3Profile);
        cmd.Parameters.AddWithValue("$from", fromUnix);
        cmd.Parameters.AddWithValue("$to", toUnixExclusive);
        return ReadFeedRows(cmd);
    }

    /// <summary>
    /// Per-day per-platform dated-unlock counts since a cutoff, days rendered in
    /// LOCAL time as yyyy-MM-dd — a calendar is a wall-clock artefact (0.50.3).
    /// </summary>
    public IReadOnlyList<UnlockDayCount> GetUnlockDayCounts(
        string? steamAccountId, string? xboxAccountId, string? psnAccountId, string? rpcs3Profile,
        long fromUnix)
    {
        var results = new List<UnlockDayCount>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT platform, date(unlocked_at, 'unixepoch', 'localtime') AS day, COUNT(*)
            FROM ({UnlockFeedUnion})
            WHERE unlocked_at >= $from
            GROUP BY platform, day
            """;
        AddUnlockFeedAccounts(cmd, steamAccountId, xboxAccountId, psnAccountId, rpcs3Profile);
        cmd.Parameters.AddWithValue("$from", fromUnix);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            results.Add(new UnlockDayCount(
                reader.GetString(0), reader.GetString(1), reader.GetInt32(2)));
        }

        return results;
    }

    /// <summary>The four account keys <see cref="UnlockFeedUnion"/> binds; a null is "no rows".</summary>
    private static void AddUnlockFeedAccounts(SqliteCommand cmd,
        string? steamAccountId, string? xboxAccountId, string? psnAccountId, string? rpcs3Profile)
    {
        cmd.Parameters.AddWithValue("$steam", steamAccountId ?? "");
        cmd.Parameters.AddWithValue("$xbox", xboxAccountId ?? "");
        cmd.Parameters.AddWithValue("$psn", psnAccountId ?? "");
        cmd.Parameters.AddWithValue("$rpcs3", rpcs3Profile ?? "");
    }

    /// <summary>The cache schema version, straight from PRAGMA user_version (0.50.4).</summary>
    public int GetSchemaVersion()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA user_version";
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// SQLite quick_check on demand (the Health page's "Check now" — owner
    /// decision: never automatic, it briefly locks the database). Returns "ok"
    /// or the first reported problem.
    /// </summary>
    public string RunIntegrityCheck()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA quick_check(1)";
        return cmd.ExecuteScalar() as string ?? "no result";
    }

    /// <summary>Per-platform newest library (last_synced) and per-game state
    /// (state_synced) stamps for the Health page (0.50.4); null = never.</summary>
    public IReadOnlyList<HealthSyncStamp> GetSyncStamps(
        string? steamAccountId, string? xboxAccountId, string? psnAccountId)
    {
        var results = new List<HealthSyncStamp>();
        using var conn = Open();
        // Steam's per-game achievement stamp predates the v4 rename and is
        // ach_synced; Xbox/PSN gained state_synced in later migrations.
        foreach (var (platform, table, stateColumn, account) in new[]
        {
            ("Steam", "steam_games_v2", "ach_synced", steamAccountId),
            ("Xbox", "xbox_games_v2", "state_synced", xboxAccountId),
            ("PlayStation", "psn_games", "state_synced", psnAccountId),
        })
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                $"SELECT MAX(last_synced), MAX({stateColumn}) FROM {table} WHERE account_id = $account";
            cmd.Parameters.AddWithValue("$account", account ?? "");
            using var reader = cmd.ExecuteReader();
            reader.Read();
            results.Add(new HealthSyncStamp(
                platform,
                reader.IsDBNull(0) ? null : DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(0)),
                reader.IsDBNull(1) ? null : DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(1))));
        }

        return results;
    }

    /// <summary>Xbox titles whose last full read was incomplete (defs_complete = 0).</summary>
    public int CountXboxDegradedTitles(string? xboxAccountId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*) FROM xbox_games_v2
            WHERE account_id = $account AND COALESCE(defs_complete, 1) = 0
            """;
        cmd.Parameters.AddWithValue("$account", xboxAccountId ?? "");
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The wall-clock bookends of ONE game's unlocks, with the honesty flag the completion-span
    /// stat needs (0.52.49).
    /// </summary>
    /// <param name="FirstAt">Earliest dated unlock, or null when none is dated.</param>
    /// <param name="LastAt">
    /// The span's END. On PlayStation this is the PLATINUM's own stamp whenever the game
    /// defines one and it is earned — never the newest trophy — so DLC earned afterwards
    /// cannot stretch a finished platinum run (owner design, 8 August 2026). Everywhere else,
    /// and on a platinum-less trophy list, it is the newest dated unlock.
    /// </param>
    /// <param name="StampsComplete">
    /// True only when EVERY unlocked row carries a usable stamp. False is the fail-closed
    /// answer and includes the no-unlocks case. Xbox 360 legacy rows can be unlocked with no
    /// time at all, and one of those makes both bookends a guess — the caller hides rather
    /// than guesses.
    /// </param>
    public sealed record UnlockSpan(
        DateTimeOffset? FirstAt,
        DateTimeOffset? LastAt,
        bool StampsComplete);

    /// <summary>
    /// Both bookends and the stamp-completeness flag in ONE read per card (0.52.49).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This REPLACED <c>GetFirstUnlockAt</c> (0.51.10) rather than joining it.</b> The card
    /// needs the first unlock for its date line and both bookends for its completion chip; two
    /// accessors would have opened the database twice for facts one query already has, and —
    /// the real reason — would have kept two copies of the same row filters, which is the
    /// drift this codebase has already paid for elsewhere (see <c>XboxPollStatus</c>'s CR-22b
    /// note). Its "first unlock" behaviour is preserved exactly in <see cref="UnlockSpan.FirstAt"/>.
    /// </para>
    /// <para>
    /// Deliberately three targeted queries rather than a filter over <c>UnlockFeedUnion</c>:
    /// the union touches all three player tables on every call, and this runs per exported card
    /// for one game on one platform. The date filters match the union's exactly, so the card,
    /// the chip and the history feed can never disagree about what counts as a dated unlock.
    /// </para>
    /// <para>
    /// <b>The counts are the point.</b> <c>MIN</c>/<c>MAX</c> silently skip NULL stamps, so an
    /// unstamped legacy row does not spoil the aggregate — it just quietly stops being
    /// represented in it. Comparing the earned count against the stamped count is what turns
    /// that silence into a fact the caller can act on.
    /// </para>
    /// </remarks>
    /// <param name="platform">"Steam", "Xbox", or "PlayStation".</param>
    /// <param name="gameKey">Steam app id, Xbox title id, or PSN npCommunicationId.</param>
    public UnlockSpan GetUnlockSpan(string platform, string? accountId, string gameKey)
    {
        var empty = new UnlockSpan(null, null, false);
        if (string.IsNullOrEmpty(accountId) || string.IsNullOrEmpty(gameKey)) return empty;

        using var conn = Open();
        using var cmd = conn.CreateCommand();
        switch (platform)
        {
            case "Steam":
                // The column is INTEGER; a non-numeric key cannot match a row, so refuse
                // rather than binding a string SQLite would silently compare as text.
                if (!uint.TryParse(gameKey, NumberStyles.None, CultureInfo.InvariantCulture, out var appId))
                    return empty;
                cmd.CommandText = """
                    SELECT MIN(NULLIF(IFNULL(unlock_time, 0), 0)),
                           MAX(NULLIF(IFNULL(unlock_time, 0), 0)),
                           COUNT(*),
                           SUM(CASE WHEN IFNULL(unlock_time, 0) > 0 THEN 1 ELSE 0 END)
                    FROM steam_player_achievements_v2
                    WHERE account_id = $account AND app_id = $id AND unlocked = 1
                    """;
                cmd.Parameters.AddWithValue("$id", (long)appId);
                break;
            case "Xbox":
                cmd.CommandText = """
                    SELECT MIN(NULLIF(IFNULL(unlock_time, 0), 0)),
                           MAX(NULLIF(IFNULL(unlock_time, 0), 0)),
                           COUNT(*),
                           SUM(CASE WHEN IFNULL(unlock_time, 0) > 0 THEN 1 ELSE 0 END)
                    FROM xbox_player_achievements_v2
                    WHERE account_id = $account AND title_id = $id
                      AND LOWER(state) = 'achieved'
                    """;
                cmd.Parameters.AddWithValue("$id", gameKey);
                break;
            case "RPCS3":
                // Its own tables (0.55.20), the PlayStation shape: the key is the set folder.
                cmd.CommandText = """
                    SELECT MIN(NULLIF(IFNULL(earned_at, 0), 0)),
                           MAX(NULLIF(IFNULL(earned_at, 0), 0)),
                           COUNT(*),
                           SUM(CASE WHEN IFNULL(earned_at, 0) > 0 THEN 1 ELSE 0 END)
                    FROM rpcs3_player_trophies
                    WHERE account_id = $account AND np_comm_id = $id AND earned = 1
                    """;
                cmd.Parameters.AddWithValue("$id", gameKey);
                break;
            default:
                cmd.CommandText = """
                    SELECT MIN(NULLIF(IFNULL(earned_at, 0), 0)),
                           MAX(NULLIF(IFNULL(earned_at, 0), 0)),
                           COUNT(*),
                           SUM(CASE WHEN IFNULL(earned_at, 0) > 0 THEN 1 ELSE 0 END)
                    FROM psn_player_trophies
                    WHERE account_id = $account AND np_comm_id = $id AND earned = 1
                    """;
                cmd.Parameters.AddWithValue("$id", gameKey);
                break;
        }

        cmd.Parameters.AddWithValue("$account", accountId);

        DateTimeOffset? first, last;
        long earned, stamped;
        using (var reader = cmd.ExecuteReader())
        {
            // The aggregate always returns exactly one row, even over no matching rows.
            if (!reader.Read()) return empty;
            first = Stamp(reader, 0);
            last = Stamp(reader, 1);
            earned = reader.IsDBNull(2) ? 0 : reader.GetInt64(2);
            // SUM over zero rows is NULL, not 0.
            stamped = reader.IsDBNull(3) ? 0 : reader.GetInt64(3);
        }

        if (earned <= 0 || stamped != earned) return new UnlockSpan(first, last, false);

        // The platinum overrides the newest trophy as the span's end — see UnlockSpan.LastAt.
        // A game with no platinum DEFINED keeps the aggregate's MAX (that list completes at
        // 100% of its trophies); a platinum defined but NOT earned cannot reach here as a
        // completion at all, so leaving the MAX in place costs nothing.
        if (platform == "RPCS3")
        {
            if (GetRpcs3Platinum(accountId, gameKey) is { Earned: true, EarnedAt: { } rpcs3PlatinumAt })
                last = rpcs3PlatinumAt;
        }
        else if (platform is not "Steam" and not "Xbox"
            && GetPsnPlatinumEarnedAt(conn, accountId, gameKey) is { } platinumAt)
        {
            last = platinumAt;
        }

        return new UnlockSpan(first, last, true);

        static DateTimeOffset? Stamp(SqliteDataReader reader, int ordinal) =>
            !reader.IsDBNull(ordinal) && reader.GetInt64(ordinal) is var unix && unix > 0
                ? DateTimeOffset.FromUnixTimeSeconds(unix)
                : null;
    }

    /// <summary>
    /// When the game's platinum is earned AND dated, its own stamp. Null covers all three
    /// other answers — no platinum defined, defined but unearned, earned but undated — because
    /// every one of them means "do not move the span's end".
    /// </summary>
    private static DateTimeOffset? GetPsnPlatinumEarnedAt(
        SqliteConnection conn, string accountId, string npCommunicationId)
    {
        using var cmd = conn.CreateCommand();
        // MAX rather than LIMIT 1: Sony ships one platinum per set, but GetPsnPlatinum is
        // already defensive about a duplicate definition row and this must not disagree with it.
        cmd.CommandText = """
            SELECT MAX(NULLIF(IFNULL(p.earned_at, 0), 0))
            FROM psn_trophy_defs d
            JOIN psn_player_trophies p
              ON p.account_id = d.account_id AND p.np_comm_id = d.np_comm_id
             AND p.trophy_id = d.trophy_id
            WHERE d.account_id = $account AND d.np_comm_id = $comm
              AND LOWER(d.type) = 'platinum' AND p.earned = 1
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$comm", npCommunicationId);
        return cmd.ExecuteScalar() is long unix && unix > 0
            ? DateTimeOffset.FromUnixTimeSeconds(unix)
            : null;
    }

    /// <summary>
    /// A PlayStation game's platinum trophy: its icon and whether it is earned. Null when the
    /// game defines no platinum at all — which is a real answer, not a missing one, and the
    /// recap card renders nothing rather than a greyed platinum the game can never have.
    /// </summary>
    /// <remarks>
    /// Sony ships at most one platinum per trophy set, but the query is defensive about it:
    /// the earned state is aggregated with MAX so a duplicate definition row cannot make an
    /// earned platinum read as unearned.
    /// </remarks>
    public (string? IconUrl, bool Earned)? GetPsnPlatinum(string? accountId, string npCommunicationId)
    {
        if (string.IsNullOrEmpty(accountId) || string.IsNullOrEmpty(npCommunicationId)) return null;

        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT d.icon_url, MAX(COALESCE(p.earned, 0))
            FROM psn_trophy_defs d
            LEFT JOIN psn_player_trophies p
              ON p.account_id = d.account_id AND p.np_comm_id = d.np_comm_id
             AND p.trophy_id = d.trophy_id
            WHERE d.account_id = $account AND d.np_comm_id = $comm
              AND LOWER(d.type) = 'platinum'
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$comm", npCommunicationId);
        using var reader = cmd.ExecuteReader();
        // The aggregate always returns one row; a NULL icon means no platinum row matched.
        if (!reader.Read() || reader.IsDBNull(0)) return null;
        return (reader.GetString(0), !reader.IsDBNull(1) && reader.GetInt32(1) != 0);
    }

    /// <summary>
    /// Joins a session baseline's completed group names. ASCII unit separator: a real group
    /// name is DLC or update text ("Forsaken", "Title Update 3") and can legitimately contain
    /// commas, semicolons and pipes, so any printable delimiter could corrupt one.
    /// </summary>
    private const char GroupSeparator = '\u001f';

    /// <summary>
    /// Persists the recorder's sessions so a restart can pick them up (0.51.30). The table is
    /// replaced wholesale: the recorder is the authority on what exists, and a platform whose
    /// session has ended must not linger as a row nobody clears.
    /// </summary>
    public void SavePlaySessions(IReadOnlyDictionary<string, Services.SessionRecorder.Active> sessions)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using (var clear = conn.CreateCommand())
        {
            clear.Transaction = tx;
            clear.CommandText = "DELETE FROM play_sessions";
            clear.ExecuteNonQuery();
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO play_sessions(
                    platform, game_key, game_name, started_at, accumulated_seconds,
                    active_since, dormant_since,
                    base_unlocked, base_total, base_score, base_has_platinum, base_groups)
                VALUES ($platform, $key, $name, $started, $accumulated,
                        $active, $dormant, $bu, $bt, $bs, $bp, $bg)
                """;
            foreach (var (platform, s) in sessions)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("$platform", platform);
                cmd.Parameters.AddWithValue("$key", s.GameKey);
                cmd.Parameters.AddWithValue("$name", s.GameName);
                cmd.Parameters.AddWithValue("$started", s.StartedAt.ToUnixTimeSeconds());
                cmd.Parameters.AddWithValue("$accumulated", (long)s.Accumulated.TotalSeconds);
                cmd.Parameters.AddWithValue("$active",
                    s.ActiveSince is { } a ? a.ToUnixTimeSeconds() : DBNull.Value);
                cmd.Parameters.AddWithValue("$dormant",
                    s.DormantSince is { } d ? d.ToUnixTimeSeconds() : DBNull.Value);
                cmd.Parameters.AddWithValue("$bu", (object?)s.Baseline?.Unlocked ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$bt", (object?)s.Baseline?.Total ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$bs", (object?)s.Baseline?.Score ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$bp",
                    s.Baseline?.HasPlatinum is { } p ? (p ? 1 : 0) : DBNull.Value);
                cmd.Parameters.AddWithValue("$bg",
                    s.Baseline?.CompleteGroups is { } g ? string.Join(GroupSeparator, g) : DBNull.Value);
                cmd.ExecuteNonQuery();
            }
        }

        tx.Commit();
    }

    /// <summary>
    /// Stores a finished recap and prunes the history to what
    /// <see cref="Services.RecapRetention"/> keeps (0.51.39; one row until v15).
    /// </summary>
    /// <remarks>
    /// The entry is keyed by GAME, so a newer session for the same game REPLACES its own row
    /// rather than taking a second slot.
    /// <para>
    /// <b>Whether the replacement re-arms the dot depends on <see cref="Services.SessionRecap.IsRevision"/>
    /// (owner decision, 5 August 2026).</b> A REVISION keeps the flag — re-arming every ninety
    /// seconds through an evening of restarts is the thing being avoided, and it is the same rule
    /// that keeps revisions from toasting. A NEW SESSION clears it, because a fresh card for a
    /// game you played again tonight is news you have not seen.
    /// </para>
    /// <para>
    /// Until 0.51.63 the flag simply survived every replacement, so the second case was silent:
    /// play a game one evening, open its card, play it again the next — new card, new numbers, no
    /// dot. The doctrine was right and was applied by IDENTITY COLLISION, which cannot tell a
    /// revision from a new session; <c>IsRevision</c> was already the vocabulary for exactly that
    /// distinction and was already driving <c>SessionRecapAnnouncement.ShouldToast</c>, but was
    /// passed here and never used. The dot now agrees with the toast instead of contradicting it.
    /// An independent review read the old behaviour as a deliberate contract rather than a defect,
    /// which it was — so this is an owner-decided CHANGE, not a bug fix.
    /// </para>
    /// </remarks>
    public void SaveRecap(Services.SessionRecap recap)
    {
        ArgumentNullException.ThrowIfNull(recap);
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO session_recaps(
                    identity, platform, game_key, game_name, started_at, ended_at,
                    duration_seconds, unlocks, score, completion_before, completion_after,
                    platinum_earned, groups_completed, seen)
                VALUES ($identity, $platform, $key, $name, $started, $ended, $duration,
                        $unlocks, $score, $before, $after, $platinum, $groups, 0)
                ON CONFLICT(identity) DO UPDATE SET
                    platform = excluded.platform, game_key = excluded.game_key,
                    game_name = excluded.game_name, started_at = excluded.started_at,
                    ended_at = excluded.ended_at, duration_seconds = excluded.duration_seconds,
                    unlocks = excluded.unlocks, score = excluded.score,
                    completion_before = excluded.completion_before,
                    completion_after = excluded.completion_after,
                    platinum_earned = excluded.platinum_earned,
                    groups_completed = excluded.groups_completed,
                    -- 0.51.63 (owner decision): a NEW SESSION re-arms the dot, a REVISION does
                    -- not. The row is keyed by GAME, so both arrive here as the same identity
                    -- collision and the flag is the only thing that can tell them apart.
                    seen = CASE WHEN $revision = 1 THEN session_recaps.seen ELSE 0 END;
                """;
            cmd.Parameters.AddWithValue("$revision", recap.IsRevision ? 1 : 0);
            cmd.Parameters.AddWithValue("$identity", Services.RecapIdentity.For(recap));
            cmd.Parameters.AddWithValue("$platform", recap.Platform);
            cmd.Parameters.AddWithValue("$key", (object?)recap.GameKey ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$name", recap.GameName);
            cmd.Parameters.AddWithValue("$started", recap.StartedAt.ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("$ended", recap.EndedAt.ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("$duration", (long)recap.Duration.TotalSeconds);
            cmd.Parameters.AddWithValue("$unlocks", recap.UnlocksEarned);
            cmd.Parameters.AddWithValue("$score", (object?)recap.ScoreEarned ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$before", recap.CompletionBefore);
            cmd.Parameters.AddWithValue("$after", recap.CompletionAfter);
            cmd.Parameters.AddWithValue("$platinum", recap.PlatinumEarned ? 1 : 0);
            cmd.Parameters.AddWithValue("$groups", recap.GroupsCompleted.Count == 0
                ? DBNull.Value
                : string.Join(GroupSeparator, recap.GroupsCompleted));
            cmd.ExecuteNonQuery();
        }

        // v16 (register item 22): NO prune — retention is unlimited and the archive keeps
        // every session. The Recap tab's old 3-plus-newest-per-platform shape now lives in
        // RecapPicker.View at READ time, so the tab behaves exactly as it always did.
        tx.Commit();
    }

    /// <summary>
    /// Removes one stored recap by its identity ("Platform|GameKey|StartedAt" since v16).
    /// Deleting a row that does not exist is a no-op.
    /// </summary>
    public void DeleteRecap(string identity)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM session_recaps WHERE identity = $identity";
        cmd.Parameters.AddWithValue("$identity", identity);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Removes every stored session for one game — the 0.52.11 companion-app sweep's
    /// shape under v16's per-session rows, matching by the platform/key COLUMNS rather
    /// than identity strings (which now carry a per-session suffix the sweep cannot
    /// know). Deleting nothing is a no-op.
    /// </summary>
    public void DeleteRecapsForGame(string platform, string gameKey)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "DELETE FROM session_recaps WHERE platform = $platform AND game_key = $key";
        cmd.Parameters.AddWithValue("$platform", platform);
        cmd.Parameters.AddWithValue("$key", gameKey);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Applies a recap key migration plan (0.55.7): each row moves to its library key and the
    /// identity that follows from it. One transaction, so a failure part-way leaves every row
    /// where it was. A row that has gone, or whose new identity is somehow taken, is left
    /// alone rather than failing the rest. Returns how many rows actually moved.
    /// </summary>
    public int RekeyRecaps(IReadOnlyList<Services.RecapRekey> plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Count == 0) return 0;
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        var moved = 0;
        foreach (var step in plan)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE OR IGNORE session_recaps
                SET identity = $new, game_key = $key
                WHERE identity = $old
                """;
            cmd.Parameters.AddWithValue("$new", step.NewIdentity);
            cmd.Parameters.AddWithValue("$key", step.NewKey);
            cmd.Parameters.AddWithValue("$old", step.OldIdentity);
            moved += cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return moved;
    }

    /// <summary>Every stored recap, newest first.</summary>
    public IReadOnlyList<Services.StoredRecap> LoadRecaps()
    {
        using var conn = Open();
        return [.. ReadRecaps(conn, null).OrderByDescending(e => e.Recap.EndedAt)];
    }

    /// <summary>Marks one stored recap as looked at, so the tab dot can clear.</summary>
    public void MarkRecapSeen(string identity)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE session_recaps SET seen = 1 WHERE identity = $identity";
        cmd.Parameters.AddWithValue("$identity", identity);
        cmd.ExecuteNonQuery();
    }

    private static List<Services.StoredRecap> ReadRecaps(
        SqliteConnection conn, SqliteTransaction? tx)
    {
        var stored = new List<Services.StoredRecap>();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT platform, game_key, game_name, started_at, ended_at, duration_seconds,
                   unlocks, score, completion_before, completion_after, platinum_earned,
                   groups_completed, seen
            FROM session_recaps
            """;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var recap = new Services.SessionRecap(
                reader.GetString(0),
                reader.GetString(2),
                DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(3)),
                DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(4)),
                reader.GetInt32(6),
                reader.IsDBNull(7) ? null : reader.GetInt32(7),
                reader.GetDouble(8),
                reader.GetDouble(9))
            {
                Duration = TimeSpan.FromSeconds(reader.GetInt64(5)),
                GameKey = reader.IsDBNull(1) ? null : reader.GetString(1),
                PlatinumEarned = reader.GetInt32(10) != 0,
                GroupsCompleted = reader.IsDBNull(11)
                    ? []
                    : [.. reader.GetString(11).Split(GroupSeparator, StringSplitOptions.RemoveEmptyEntries)],
            };
            stored.Add(new Services.StoredRecap(recap, reader.GetInt32(12) != 0));
        }

        return stored;
    }

    /// <summary>The sessions a previous run left behind, keyed by platform.</summary>
    public IReadOnlyDictionary<string, Services.SessionRecorder.Active> LoadPlaySessions()
    {
        var sessions = new Dictionary<string, Services.SessionRecorder.Active>(StringComparer.Ordinal);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT platform, game_key, game_name, started_at, accumulated_seconds,
                   active_since, dormant_since,
                   base_unlocked, base_total, base_score, base_has_platinum, base_groups
            FROM play_sessions
            """;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            Services.SessionSnapshot? baseline = null;
            if (!reader.IsDBNull(7) && !reader.IsDBNull(8))
            {
                baseline = new Services.SessionSnapshot(
                    reader.GetInt32(7), reader.GetInt32(8),
                    reader.IsDBNull(9) ? null : reader.GetInt32(9),
                    reader.IsDBNull(10) ? null : reader.GetInt32(10) != 0,
                    reader.IsDBNull(11)
                        ? null
                        : new HashSet<string>(
                            reader.GetString(11).Split(GroupSeparator, StringSplitOptions.RemoveEmptyEntries),
                            StringComparer.Ordinal));
            }

            sessions[reader.GetString(0)] = new Services.SessionRecorder.Active(
                reader.GetString(1),
                reader.GetString(2),
                DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(3)),
                baseline,
                TimeSpan.FromSeconds(reader.GetInt64(4)),
                reader.IsDBNull(5) ? null : DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(5)),
                reader.IsDBNull(6) ? null : DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(6)));
        }

        return sessions;
    }

    private static List<UnlockHistoryEntry> ReadFeedRows(SqliteCommand cmd)
    {
        var results = new List<UnlockHistoryEntry>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var platform = reader.GetString(0);
            // A missing definition row means the name was never cached, not that the
            // unlock is unreal — the definition tables are only written when a game's
            // achievement list is loaded. Rarity/Gamerscore/tier stay null in that case:
            // they live on the definition and must not be invented (the shared row rule —
            // null is "not known", never "zero").
            results.Add(new UnlockHistoryEntry(
                platform,
                reader.GetString(1),
                reader.IsDBNull(2)
                    ? Services.UnlockHistoryFeed.FallbackName(
                        platform, reader.IsDBNull(7) ? "" : reader.GetString(7))
                    : reader.GetString(2),
                DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(3)),
                reader.IsDBNull(4) ? null : reader.GetDouble(4),
                reader.IsDBNull(5) ? null : reader.GetInt32(5),
                reader.IsDBNull(6) ? null : reader.GetString(6)));
        }

        return results;
    }

    /// <summary>
    /// Per-platform aggregate totals for the Stats tab, from the four games tables
    /// only (no per-achievement scan). Rows appear in Steam/Xbox/PlayStation/RPCS3 order;
    /// a null/empty account yields a zeroed row. Steam/Xbox count games with a known
    /// positive achievement total; PlayStation uses its defined-trophy counts and its
    /// service-reported 100% progress flag; RPCS3 (0.55.23) uses its own defined and earned
    /// tier counts, complete when every defined trophy is earned (the files are the truth, so
    /// there is no service flag to prefer).
    /// </summary>
    public IReadOnlyList<PlatformStats> GetPlatformStats(
        string? steamAccountId, string? xboxAccountId, string? psnAccountId,
        string? rpcs3Profile = null)
    {
        var results = new List<PlatformStats>();
        using var conn = Open();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                -- 0.55.104: counts follow Steam: the counted pair where set data exists
                -- (archived and unowned-DLC achievements left out), the raw pair otherwise.
                SELECT COUNT(*),
                       IFNULL(SUM(COALESCE(counted_unlocked, ach_unlocked)), 0),
                       IFNULL(SUM(COALESCE(counted_total, ach_total)), 0),
                       IFNULL(SUM(CASE WHEN COALESCE(counted_unlocked, ach_unlocked)
                                        >= COALESCE(counted_total, ach_total) THEN 1 ELSE 0 END), 0)
                FROM steam_games_v2
                WHERE account_id = $account AND IFNULL(ach_total, 0) > 0
                """;
            cmd.Parameters.AddWithValue("$account", steamAccountId ?? "");
            using var reader = cmd.ExecuteReader();
            reader.Read();
            results.Add(new PlatformStats("Steam", reader.GetInt32(0), reader.GetInt32(1),
                reader.GetInt32(2), reader.GetInt32(3), null, null, null, null, null));
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                -- CR-12 §8.5c: the completed-100% column is the only Xbox figure here that is a
                -- CLAIM rather than a count, so it is the only one withheld when the title's
                -- definitions were last read incompletely — ach_total is then a lower bound and
                -- `unlocked >= total` proves nothing. The title still contributes to every other
                -- aggregate (count, both sums, Gamerscore), matching the owner's stated
                -- preference for seeing the data, honestly marked, over having it removed.
                -- COALESCE(defs_complete, 1), never `defs_complete = 1`: a row upserted from
                -- title history and never snapshot-saved is NULL and must read complete.
                SELECT COUNT(*),
                       IFNULL(SUM(ach_unlocked), 0),
                       IFNULL(SUM(ach_total), 0),
                       IFNULL(SUM(CASE WHEN ach_unlocked >= ach_total
                                        AND COALESCE(defs_complete, 1) = 1 THEN 1 ELSE 0 END), 0),
                       IFNULL(SUM(score_earned), 0)
                FROM xbox_games_v2
                WHERE account_id = $account AND ach_total > 0
                """;
            cmd.Parameters.AddWithValue("$account", xboxAccountId ?? "");
            using var reader = cmd.ExecuteReader();
            reader.Read();
            results.Add(new PlatformStats("Xbox", reader.GetInt32(0), reader.GetInt32(1),
                reader.GetInt32(2), reader.GetInt32(3), reader.GetInt64(4), null, null, null, null));
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT COUNT(*),
                       IFNULL(SUM(e_bronze + e_silver + e_gold + e_platinum), 0),
                       IFNULL(SUM(d_bronze + d_silver + d_gold + d_platinum), 0),
                       IFNULL(SUM(CASE WHEN progress >= 100 THEN 1 ELSE 0 END), 0),
                       IFNULL(SUM(e_bronze), 0), IFNULL(SUM(e_silver), 0),
                       IFNULL(SUM(e_gold), 0), IFNULL(SUM(e_platinum), 0)
                FROM psn_games
                WHERE account_id = $account AND (d_bronze + d_silver + d_gold + d_platinum) > 0
                """;
            cmd.Parameters.AddWithValue("$account", psnAccountId ?? "");
            using var reader = cmd.ExecuteReader();
            reader.Read();
            results.Add(new PlatformStats("PlayStation", reader.GetInt32(0), reader.GetInt32(1),
                reader.GetInt32(2), reader.GetInt32(3), null,
                reader.GetInt32(4), reader.GetInt32(5), reader.GetInt32(6), reader.GetInt32(7)));
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT COUNT(*),
                       IFNULL(SUM(e_bronze + e_silver + e_gold + e_platinum), 0),
                       IFNULL(SUM(d_bronze + d_silver + d_gold + d_platinum), 0),
                       IFNULL(SUM(CASE WHEN (e_bronze + e_silver + e_gold + e_platinum)
                                        >= (d_bronze + d_silver + d_gold + d_platinum) THEN 1 ELSE 0 END), 0),
                       IFNULL(SUM(e_bronze), 0), IFNULL(SUM(e_silver), 0),
                       IFNULL(SUM(e_gold), 0), IFNULL(SUM(e_platinum), 0)
                FROM rpcs3_games
                WHERE account_id = $account AND (d_bronze + d_silver + d_gold + d_platinum) > 0
                """;
            cmd.Parameters.AddWithValue("$account", rpcs3Profile ?? "");
            using var reader = cmd.ExecuteReader();
            reader.Read();
            results.Add(new PlatformStats("RPCS3", reader.GetInt32(0), reader.GetInt32(1),
                reader.GetInt32(2), reader.GetInt32(3), null,
                reader.GetInt32(4), reader.GetInt32(5), reader.GetInt32(6), reader.GetInt32(7)));
        }

        return results;
    }

    /// <summary>
    /// The rarest earned achievements/trophies across all three platforms — lowest
    /// known global rarity first; rows without a cached rarity are excluded rather
    /// than treated as rare. Reuses the unlock-feed row shape (undated unlocks are
    /// allowed here: rarity, not chronology, is the point — UnlockedAt is epoch for
    /// them).
    ///
    /// The definition join is LEFT for the same reason as <see cref="GetUnlockHistoryFeed"/>,
    /// but it changes far less here, because the rarity filter does most of the excluding:
    /// Steam and Xbox keep rarity ON the definition, so a definition-less row has no rarity
    /// and is still (correctly) excluded. PlayStation is the one that changes — its rarity
    /// lives on the PLAYER row, so a trophy with known rarity and no cached definition used to
    /// be dropped by the join despite being rankable, and now appears under
    /// <see cref="Services.UnlockHistoryFeed.FallbackName"/>.
    /// </summary>
    public IReadOnlyList<UnlockHistoryEntry> GetRarestUnlocks(
        string? steamAccountId, string? xboxAccountId, string? psnAccountId, int limit)
    {
        var results = new List<UnlockHistoryEntry>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT platform, game_name, item_name, unlocked_at, rarity, gamerscore, trophy_type,
                   identifier
            FROM (
                SELECT 'Steam' AS platform, g.name AS game_name, d.display_name AS item_name,
                       IFNULL(p.unlock_time, 0) AS unlocked_at, d.global_percent AS rarity,
                       NULL AS gamerscore, NULL AS trophy_type, p.api_name AS identifier
                FROM steam_player_achievements_v2 p
                LEFT JOIN steam_achievement_defs_v2 d
                  ON d.account_id = p.account_id AND d.app_id = p.app_id AND d.api_name = p.api_name
                JOIN steam_games_v2 g ON g.account_id = p.account_id AND g.app_id = p.app_id
                WHERE p.account_id = $steam AND p.unlocked = 1 AND d.global_percent IS NOT NULL
                UNION ALL
                SELECT 'Xbox', g.name, d.name, IFNULL(p.unlock_time, 0), d.rarity, d.gamerscore, NULL,
                       p.achievement_id
                FROM xbox_player_achievements_v2 p
                LEFT JOIN xbox_achievement_defs_v2 d
                  ON d.account_id = p.account_id AND d.title_id = p.title_id
                 AND d.achievement_id = p.achievement_id AND d.scid = p.scid
                JOIN xbox_games_v2 g ON g.account_id = p.account_id AND g.title_id = p.title_id
                WHERE p.account_id = $xbox AND LOWER(p.state) = 'achieved' AND d.rarity IS NOT NULL
                UNION ALL
                SELECT 'PlayStation', g.name, d.name, IFNULL(p.earned_at, 0), p.rarity, NULL, d.type,
                       CAST(p.trophy_id AS TEXT)
                FROM psn_player_trophies p
                LEFT JOIN psn_trophy_defs d
                  ON d.account_id = p.account_id AND d.np_comm_id = p.np_comm_id
                 AND d.trophy_id = p.trophy_id
                JOIN psn_games g ON g.account_id = p.account_id AND g.np_comm_id = p.np_comm_id
                WHERE p.account_id = $psn AND p.earned = 1 AND p.rarity IS NOT NULL
            )
            ORDER BY rarity ASC, platform, game_name, item_name
            LIMIT $limit
            """;
        cmd.Parameters.AddWithValue("$steam", steamAccountId ?? "");
        cmd.Parameters.AddWithValue("$xbox", xboxAccountId ?? "");
        cmd.Parameters.AddWithValue("$psn", psnAccountId ?? "");
        cmd.Parameters.AddWithValue("$limit", limit);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var platform = reader.GetString(0);
            results.Add(new UnlockHistoryEntry(
                platform,
                reader.GetString(1),
                reader.IsDBNull(2)
                    ? Services.UnlockHistoryFeed.FallbackName(
                        platform, reader.IsDBNull(7) ? "" : reader.GetString(7))
                    : reader.GetString(2),
                DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(3)),
                reader.GetDouble(4),
                reader.IsDBNull(5) ? null : reader.GetInt32(5),
                reader.IsDBNull(6) ? null : reader.GetString(6)));
        }
        return results;
    }

    /// <summary>
    /// Dated unlock counts grouped by local calendar month across all four
    /// platforms, for the unlocks-over-time chart. Months with no unlocks are
    /// absent — <see cref="StatsOverview.FillMonths"/> fills the gaps. RPCS3 (0.55.23) is
    /// its own share, bound by the profile the unlock feed uses; null is "no rows".
    /// </summary>
    public IReadOnlyList<MonthlyUnlocks> GetMonthlyUnlockCounts(
        string? steamAccountId, string? xboxAccountId, string? psnAccountId,
        string? rpcs3Profile = null)
    {
        var results = new List<MonthlyUnlocks>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT CAST(strftime('%Y', datetime(unlocked_at, 'unixepoch', 'localtime')) AS INTEGER),
                   CAST(strftime('%m', datetime(unlocked_at, 'unixepoch', 'localtime')) AS INTEGER),
                   SUM(CASE platform WHEN 's' THEN 1 ELSE 0 END),
                   SUM(CASE platform WHEN 'x' THEN 1 ELSE 0 END),
                   SUM(CASE platform WHEN 'p' THEN 1 ELSE 0 END),
                   SUM(CASE platform WHEN 'r' THEN 1 ELSE 0 END)
            FROM (
                SELECT unlock_time AS unlocked_at, 's' AS platform FROM steam_player_achievements_v2
                WHERE account_id = $steam AND unlocked = 1 AND IFNULL(unlock_time, 0) > 0
                UNION ALL
                SELECT unlock_time, 'x' FROM xbox_player_achievements_v2
                WHERE account_id = $xbox AND LOWER(state) = 'achieved' AND IFNULL(unlock_time, 0) > 0
                UNION ALL
                SELECT earned_at, 'p' FROM psn_player_trophies
                WHERE account_id = $psn AND earned = 1 AND IFNULL(earned_at, 0) > 0
                UNION ALL
                SELECT earned_at, 'r' FROM rpcs3_player_trophies
                WHERE account_id = $rpcs3 AND earned = 1 AND IFNULL(earned_at, 0) > 0
            )
            GROUP BY 1, 2
            ORDER BY 1, 2
            """;
        cmd.Parameters.AddWithValue("$steam", steamAccountId ?? "");
        cmd.Parameters.AddWithValue("$xbox", xboxAccountId ?? "");
        cmd.Parameters.AddWithValue("$psn", psnAccountId ?? "");
        cmd.Parameters.AddWithValue("$rpcs3", rpcs3Profile ?? "");
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            results.Add(new MonthlyUnlocks(reader.GetInt32(0), reader.GetInt32(1),
                reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4), reader.GetInt32(5)));
        }
        return results;
    }

    public bool RecordUnlock(string accountId, uint appId, string apiName, DateTimeOffset unlockedAt)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        int inserted;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                INSERT OR IGNORE INTO steam_unlock_history_v2(account_id, app_id, api_name, unlocked_at)
                VALUES ($account, $id, $api, $time)
                """;
            cmd.Parameters.AddWithValue("$account", accountId);
            cmd.Parameters.AddWithValue("$id", (long)appId);
            cmd.Parameters.AddWithValue("$api", apiName);
            cmd.Parameters.AddWithValue("$time", unlockedAt.ToUnixTimeSeconds());
            inserted = cmd.ExecuteNonQuery();
        }
        DeleteSteamPin(conn, accountId, appId, apiName);
        tx.Commit();
        return inserted == 1;
    }

    /// <summary>
    /// Auto-unpin on unlock (owner design 13 August 2026): every unlock funnel retires the
    /// row's stored pin. Deliberately unconditional — the pin must clear even when the
    /// history row already existed, so a pin set after the unlock was first recorded still
    /// tidies on the next record attempt rather than surviving forever.
    /// </summary>
    private static void DeleteSteamPin(SqliteConnection conn, string accountId, uint appId, string apiName)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "DELETE FROM steam_pinned_achievements_v2 WHERE account_id = $account AND app_id = $id AND api_name = $api";
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$id", (long)appId);
        cmd.Parameters.AddWithValue("$api", apiName);
        cmd.ExecuteNonQuery();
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
        RecountSteamGame(conn, tx, accountId, appId); // 0.55.104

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

        DeleteSteamPin(conn, accountId, appId, apiName);

        // Fix B (register item 23b, v16): the caveat's durable marker, atomic with the
        // unlock it annotates. A restart seeds SteamProvisionalUnlocks from these rows,
        // so "Unlocked — syncing to Steam…" and the 0.52.64 confirm sweep both survive;
        // the API confirming the unlock deletes the row (ClearSteamProvisionalUnlock).
        using (var marker = conn.CreateCommand())
        {
            marker.CommandText = """
                INSERT OR IGNORE INTO steam_provisional_unlocks(account_id, app_id, api_name, unlocked_at)
                VALUES ($account, $id, $api, $time)
                """;
            marker.Parameters.AddWithValue("$account", accountId);
            marker.Parameters.AddWithValue("$id", (long)appId);
            marker.Parameters.AddWithValue("$api", apiName);
            marker.Parameters.AddWithValue("$time", unlockedAt.ToUnixTimeSeconds());
            marker.ExecuteNonQuery();
        }

        tx.Commit();
        return inserted == 1;
    }

    /// <summary>The locally detected unlocks still awaiting Steam's confirmation —
    /// Fix B's restart seed for <see cref="Services.SteamProvisionalUnlocks"/>.</summary>
    public IReadOnlyList<(uint AppId, string ApiName, DateTimeOffset UnlockedAt)>
        LoadSteamProvisionalUnlocks(string accountId)
    {
        var pending = new List<(uint, string, DateTimeOffset)>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT app_id, api_name, unlocked_at FROM steam_provisional_unlocks
            WHERE account_id = $account
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            pending.Add(((uint)reader.GetInt64(0), reader.GetString(1),
                DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(2))));
        }
        return pending;
    }

    /// <summary>Retires one Fix B marker: Steam's API has confirmed the unlock.</summary>
    public void ClearSteamProvisionalUnlock(string accountId, uint appId, string apiName)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            DELETE FROM steam_provisional_unlocks
            WHERE account_id = $account AND app_id = $id AND api_name = $api
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$id", (long)appId);
        cmd.Parameters.AddWithValue("$api", apiName);
        cmd.ExecuteNonQuery();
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
                -- No-shrink guard (0.45.19): title history intermittently omits a
                -- title's artwork; an artless response must not wipe a stored icon.
                -- Live-observed 23 July 2026: 39 rows blanked, incl. recent titles.
                -- UpsertPsnGames carries the same guard since 0.51.36 — they are one rule.
                icon_url = CASE
                    WHEN IFNULL(excluded.icon_url, '') = '' THEN xbox_games_v2.icon_url
                    ELSE excluded.icon_url
                END,
                last_played = CASE
                    WHEN excluded.last_played IS NULL THEN xbox_games_v2.last_played
                    WHEN xbox_games_v2.last_played IS NULL THEN excluded.last_played
                    ELSE MAX(xbox_games_v2.last_played, excluded.last_played)
                END,
                -- Title history can be partial for legacy titles. Every accumulated count/score
                -- is monotonic: zero and smaller positive snapshots must preserve richer state.
                ach_unlocked = MAX(xbox_games_v2.ach_unlocked, excluded.ach_unlocked),
                -- Clamp partner to CorrectXboxAchTotal: a provably complete row (full
                -- Gamerscore earned, every counted achievement unlocked) ignores a larger
                -- claimed total unless the service also raises the Gamerscore total —
                -- genuine new content raises both, the known-inflated history total does not.
                --
                -- 0.51.47 (audit 2026-07, the last carried item): the exemption also requires
                -- a total we actually KNOW. At ach_total = 0 the two "provably complete" tests
                -- are vacuous — 0 = 0 unlocked, and a title history reporting full Gamerscore
                -- with no achievement counts satisfies the rest — so the row refused every
                -- later total unless the Gamerscore total rose, and a played game read as
                -- having no achievements permanently. A zero total is UNKNOWN, not complete.
                -- This is a tightening, so the inflated-history protection is untouched, and
                -- any row already stuck heals on its next sync via the ELSE below. Its partner
                -- CorrectXboxAchTotal already required `$total > 0`; the two now agree.
                ach_total = CASE
                    WHEN excluded.ach_total > xbox_games_v2.ach_total
                         AND xbox_games_v2.ach_total > 0
                         AND xbox_games_v2.score_total > 0
                         AND xbox_games_v2.score_earned = xbox_games_v2.score_total
                         AND xbox_games_v2.ach_unlocked = xbox_games_v2.ach_total
                         AND excluded.score_total <= xbox_games_v2.score_total
                    THEN xbox_games_v2.ach_total
                    ELSE MAX(xbox_games_v2.ach_total, excluded.ach_total)
                END,
                score_earned = MAX(xbox_games_v2.score_earned, excluded.score_earned),
                score_total = MAX(xbox_games_v2.score_total, excluded.score_total),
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

    /// <summary>
    /// Advances a library row's last-played time from a live presence observation.
    /// Monotonic like the upsert's merge: it only ever moves forward, so a stale
    /// caller can never push a row down the recency-ordered list.
    /// </summary>
    /// <returns>True when the stored value was actually advanced.</returns>
    public bool TouchXboxLastPlayed(string accountId, string titleId, long lastPlayedUnix)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE xbox_games_v2
               SET last_played = $played
             WHERE account_id = $account AND title_id = $title
               AND (last_played IS NULL OR last_played < $played);
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$title", titleId);
        cmd.Parameters.AddWithValue("$played", lastPlayedUnix);
        return cmd.ExecuteNonQuery() > 0;
    }

    /// <summary>
    /// Repairs a library row's Gamerscore from per-achievement data when the stored value
    /// is missing. Only ever raises a value: a truncated Xbox 360 achievement list would
    /// otherwise compute a total that is too low and overwrite a correct one.
    /// </summary>
    /// <returns>True when a stored value was actually raised.</returns>
    public bool RepairXboxGameScore(string accountId, string titleId, int earned, int total)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE xbox_games_v2
               SET score_earned = MAX(score_earned, $earned),
                   score_total  = MAX(score_total,  $total)
             WHERE account_id = $account AND title_id = $title
               AND (score_earned < $earned OR score_total < $total);
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$title", titleId);
        cmd.Parameters.AddWithValue("$earned", earned);
        cmd.Parameters.AddWithValue("$total", total);
        return cmd.ExecuteNonQuery() > 0;
    }

    /// <summary>
    /// The one deliberate exception to the library no-shrink rule (see
    /// <see cref="Xbox.XboxCompletionCorrection"/>): lowers an inflated achievement
    /// total to the proven earned count. The SQL re-checks the completion evidence,
    /// so a stale or buggy caller can never shrink a row that is not provably
    /// complete (full Gamerscore earned, no achievement beyond the new total).
    /// </summary>
    public bool CorrectXboxAchTotal(string accountId, string titleId, int total)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE xbox_games_v2
               SET ach_total = $total, ach_unlocked = $total
             WHERE account_id = $account AND title_id = $title
               AND ach_total > $total AND ach_unlocked <= $total AND $total > 0
               AND score_total > 0 AND score_earned = score_total;
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$title", titleId);
        cmd.Parameters.AddWithValue("$total", total);
        return cmd.ExecuteNonQuery() > 0;
    }

    /// <summary>
    /// The cached tile for one title, or null when it is unknown or artless. The
    /// now-playing toast uses this while the in-memory library list is still empty:
    /// the presence watcher starts before the first library load finishes, so a
    /// console game already running at app start otherwise toasts with no icon.
    /// Xbox presence supplies the title NAME, so only the icon needs this rung.
    /// </summary>
    public string? GetXboxTitleIconUrl(string accountId, string titleId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT icon_url FROM xbox_games_v2
            WHERE account_id = $account AND title_id = $title COLLATE NOCASE
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$title", titleId);
        var value = cmd.ExecuteScalar();
        return value is string icon && icon.Length > 0 ? icon : null;
    }

    /// <summary>
    /// Fills a row's icon ONLY when it has none (0.54.32, the catalogue artwork): the
    /// title-history walk's own image is never overwritten here, and the no-shrink guard in
    /// <see cref="UpsertXboxGames"/> keeps this one from being wiped by an artless response
    /// later. True when a row was filled.
    /// </summary>
    public bool FillXboxIconUrl(string accountId, string titleId, string iconUrl)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE xbox_games_v2 SET icon_url = $icon
            WHERE account_id = $account AND title_id = $title COLLATE NOCASE
              AND IFNULL(icon_url, '') = ''
            """;
        cmd.Parameters.AddWithValue("$icon", iconUrl);
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$title", titleId);
        return cmd.ExecuteNonQuery() == 1;
    }

    public IReadOnlyList<Xbox.XboxGame> GetXboxGames(string accountId)
    {
        var games = new List<Xbox.XboxGame>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT title_id, name, icon_url, last_played, ach_unlocked, ach_total, score_earned, score_total, playtime_minutes, defs_complete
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
                reader.GetInt32(7))
            {
                PlaytimeMinutes = reader.IsDBNull(8) ? null : reader.GetInt32(8),
                // NULL reads COMPLETE, and the IsDBNull guard is load-bearing, not defensive:
                // UpsertXboxGames' INSERT column list never names defs_complete, so every row
                // created after the v9 migration is NULL until its first snapshot save. Reading
                // NULL as degraded would mark the owner's entire library.
                DefsComplete = reader.IsDBNull(9) || reader.GetInt32(9) != 0,
            });
        }
        return games;
    }

    /// <summary>
    /// Stores bulk MinutesPlayed values. Monotonic like every Xbox library column:
    /// the stats service reports lifetime totals that only grow, so a smaller
    /// value is a service hiccup and must never shrink a stored one (NULL rows
    /// take any positive value). Titles absent from the map are left untouched.
    /// </summary>
    /// <returns>The number of rows actually changed.</returns>
    public int UpdateXboxPlaytimes(string accountId, IReadOnlyDictionary<string, int> minutesByTitleId)
    {
        var changed = 0;
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE xbox_games_v2 SET playtime_minutes = $minutes
            WHERE account_id = $account AND title_id = $title
              AND (playtime_minutes IS NULL OR playtime_minutes < $minutes)
            """;
        var pTitle = cmd.Parameters.Add("$title", SqliteType.Text);
        var pMinutes = cmd.Parameters.Add("$minutes", SqliteType.Integer);
        cmd.Parameters.AddWithValue("$account", accountId);
        foreach (var (titleId, minutes) in minutesByTitleId)
        {
            if (minutes <= 0) continue;
            pTitle.Value = titleId;
            pMinutes.Value = minutes;
            changed += cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return changed;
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
            -- CR-16 (audit 2026-07 finding #3): the activity columns merge MONOTONICALLY, the same
            -- rule Xbox library rows have had since CR-M01/0.38.2. This upsert is the SOLE writer
            -- of last_updated, progress and the eight e_*/d_* columns -- SavePsnSnapshot only
            -- touches state_synced/defs_complete -- and it used to assign them straight from
            -- excluded, so an eventually-consistent activity page reporting an OLDER timestamp and
            -- a LOWER earned count regressed the stored row. GetPsnGames orders BY last_updated
            -- DESC, so the title also fell down the recently-played list.
            --
            -- The guard lives here rather than in the caller on purpose: PsnViewModel.OnTitlesRefreshed
            -- had a staleness gate, but PsnWatcher.RunAsync writes the SAME full list unconditionally
            -- a few statements after raising TitlesRefreshed, so the view model's filtered write was
            -- a strict subset of a write that happened anyway and the gate could prevent nothing.
            -- A rule enforced at the sink cannot be bypassed by adding another caller.
            --
            -- Per-column MAX, deliberately NOT a row-level "skip if the page is older" WHERE clause:
            -- a single bogus-high timestamp would then block every later update forever, which is
            -- the stale-forever lock shape that got two earlier designs refuted. Metadata
            -- (service/name/platform) and last_synced still overwrite -- they carry no
            -- ordering meaning. Accepted cost, matching the Xbox precedent: if a trophy list is
            -- genuinely deleted or reduced, the row keeps its high-water values.
            --
            -- Audit chunk 1 carried item, closed 2 August 2026: icon_url was in that
            -- overwrite list and should never have been. It is not ordering data, but it is
            -- not free-form metadata either -- an ABSENT icon is not a NEW icon. Xbox learned
            -- this the expensive way (0.45.19, live-observed: one artless title-history
            -- response blanked 39 rows including recent titles) and UpsertXboxGames has
            -- carried the guard ever since; the PlayStation sink was simply never given it,
            -- so an activity page that omitted artwork wiped the stored trophy-title icon and
            -- only a later page carrying it could heal the row. Same rule, same shape, both
            -- sinks -- a guard one platform has and its twin does not is how CR-10 and
            -- 0.48.11 both started.
            ON CONFLICT(account_id, np_comm_id) DO UPDATE SET
                service = excluded.service,
                name = excluded.name,
                icon_url = CASE
                    WHEN IFNULL(excluded.icon_url, '') = '' THEN psn_games.icon_url
                    ELSE excluded.icon_url
                END,
                platform = excluded.platform,
                last_updated = MAX(COALESCE(psn_games.last_updated, 0), COALESCE(excluded.last_updated, 0)),
                progress = MAX(COALESCE(psn_games.progress, 0), COALESCE(excluded.progress, 0)),
                e_bronze = MAX(COALESCE(psn_games.e_bronze, 0), COALESCE(excluded.e_bronze, 0)),
                e_silver = MAX(COALESCE(psn_games.e_silver, 0), COALESCE(excluded.e_silver, 0)),
                e_gold = MAX(COALESCE(psn_games.e_gold, 0), COALESCE(excluded.e_gold, 0)),
                e_platinum = MAX(COALESCE(psn_games.e_platinum, 0), COALESCE(excluded.e_platinum, 0)),
                d_bronze = MAX(COALESCE(psn_games.d_bronze, 0), COALESCE(excluded.d_bronze, 0)),
                d_silver = MAX(COALESCE(psn_games.d_silver, 0), COALESCE(excluded.d_silver, 0)),
                d_gold = MAX(COALESCE(psn_games.d_gold, 0), COALESCE(excluded.d_gold, 0)),
                d_platinum = MAX(COALESCE(psn_games.d_platinum, 0), COALESCE(excluded.d_platinum, 0)),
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
                   e_bronze, e_silver, e_gold, e_platinum, d_bronze, d_silver, d_gold, d_platinum,
                   playtime_minutes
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
                new Psn.PsnTrophyCounts(reader.GetInt32(11), reader.GetInt32(12), reader.GetInt32(13), reader.GetInt32(14)))
            {
                PlaytimeMinutes = reader.IsDBNull(15) ? null : reader.GetInt32(15),
            });
        }
        return games;
    }

    /// <summary>
    /// Stores matched play durations. Monotonic like the Xbox variant: Sony's
    /// playDuration is a lifetime total that only grows, so a smaller value is
    /// a service hiccup or a lost match and never shrinks a stored one (NULL
    /// rows take any positive value). Unmatched rows are left untouched.
    /// </summary>
    /// <returns>The number of rows actually changed.</returns>
    public int UpdatePsnPlaytimes(string accountId, IReadOnlyDictionary<string, int> minutesByNpCommId)
    {
        var changed = 0;
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE psn_games SET playtime_minutes = $minutes
            WHERE account_id = $account AND np_comm_id = $id
              AND (playtime_minutes IS NULL OR playtime_minutes < $minutes)
            """;
        var pId = cmd.Parameters.Add("$id", SqliteType.Text);
        var pMinutes = cmd.Parameters.Add("$minutes", SqliteType.Integer);
        cmd.Parameters.AddWithValue("$account", accountId);
        foreach (var (npCommId, minutes) in minutesByNpCommId)
        {
            if (minutes <= 0) continue;
            pId.Value = npCommId;
            pMinutes.Value = minutes;
            changed += cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return changed;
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

        // The content-change record (0.55.26). PlayStation has no batch detector, so the guard
        // is the same idea stated directly: a title the cache already holds definitions for,
        // and a complete response. Keys are trophy ids; the description is Sony's detail.
        var changes = new List<DetectedContentChange>();
        if (snapshot.IsComplete)
        {
            var priorTexts = ReadDefTexts(conn, tx,
                "SELECT CAST(trophy_id AS TEXT), name, detail FROM psn_trophy_defs WHERE account_id = $account AND np_comm_id = $id",
                ("$account", accountId), ("$id", snapshot.NpCommunicationId));
            if (priorTexts.Count > 0)
            {
                var earned = ReadEarnedKeys(conn, tx,
                    "SELECT CAST(trophy_id AS TEXT) FROM psn_player_trophies WHERE account_id = $account AND np_comm_id = $id AND earned = 1",
                    ("$account", accountId), ("$id", snapshot.NpCommunicationId));
                var currentTexts = new Dictionary<string, ContentItemText>(StringComparer.OrdinalIgnoreCase);
                foreach (var d in snapshot.Defs)
                    currentTexts[d.TrophyId.ToString(CultureInfo.InvariantCulture)] = new ContentItemText(d.Name, d.Detail);
                changes.AddRange(ContentChangeDetector.Diff(priorTexts, currentTexts, earned));
            }
        }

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
            // group_id fills but never erases: a response without group ids (or a
            // legacy shape) must not blank a stored group — NULL renders flat, so
            // erasing would silently un-group a healthy title (v10, Phase 1).
            cmd.CommandText = """
                INSERT INTO psn_trophy_defs(account_id, np_comm_id, trophy_id, type, name, detail, icon_url, hidden, progress_target, group_id)
                VALUES ($account, $comm, $id, $type, $name, $detail, $icon, $hidden, $target, $group)
                ON CONFLICT(account_id, np_comm_id, trophy_id) DO UPDATE SET
                    type = excluded.type,
                    name = excluded.name,
                    detail = excluded.detail,
                    icon_url = excluded.icon_url,
                    hidden = excluded.hidden,
                    progress_target = COALESCE(excluded.progress_target, psn_trophy_defs.progress_target),
                    group_id = COALESCE(excluded.group_id, psn_trophy_defs.group_id);
                """;
            var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
            var pType = cmd.Parameters.Add("$type", SqliteType.Text);
            var pName = cmd.Parameters.Add("$name", SqliteType.Text);
            var pDetail = cmd.Parameters.Add("$detail", SqliteType.Text);
            var pIcon = cmd.Parameters.Add("$icon", SqliteType.Text);
            var pHidden = cmd.Parameters.Add("$hidden", SqliteType.Integer);
            var pTarget = cmd.Parameters.Add("$target", SqliteType.Real);
            var pGroup = cmd.Parameters.Add("$group", SqliteType.Text);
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
                pGroup.Value = (object?)d.GroupId ?? DBNull.Value;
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
            // state_synced (not last_synced) is the per-game trophy fetch time —
            // library/activity upserts must not advance it (M-02).
            //
            // CR-12: an INCOMPLETE snapshot must not advance it either. This column is the only
            // per-game "when did we last really fetch this" stamp and it renders the owner's
            // "(cached N ago — Refresh to re-check)" note, so stamping a knowingly-degraded save
            // as fresh would leave him with no trace at all. Same rule the RTA promotion already
            // follows (a socket frame is not a service fetch) and the same shape Steam uses to
            // withhold ach_checked_last_played.
            // Audit 2026-08 `psn-1` (fixed 14 August 2026): defs_complete used to take
            // $complete UNCONDITIONALLY, so the 15 s fast lane — which saves the cached
            // defs verbatim as an IsComplete:false snapshot — stomped 0 onto the very
            // title being played, branding the freshest list "(partial)". An incomplete
            // save only ever ADDS defs (the DELETE above runs solely on the complete
            // branch), so it cannot make a complete stored set incomplete: the column
            // may be raised by a complete fetch and must otherwise KEEP its value.
            touch.CommandText = """
                UPDATE psn_games
                SET state_synced = CASE WHEN $complete = 1 THEN $now ELSE state_synced END,
                    defs_complete = CASE WHEN $complete = 1 THEN 1 ELSE COALESCE(defs_complete, 0) END
                WHERE account_id = $account AND np_comm_id = $id
                """;
            touch.Parameters.AddWithValue("$complete", snapshot.IsComplete ? 1 : 0);
            touch.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            touch.Parameters.AddWithValue("$account", accountId);
            touch.Parameters.AddWithValue("$id", snapshot.NpCommunicationId);
            touch.ExecuteNonQuery();
        }

        var recorded = RecordContentChanges(conn, tx, "PlayStation", accountId, snapshot.NpCommunicationId, changes);
        tx.Commit();
        if (recorded > 0) ContentChangesRecorded?.Invoke("PlayStation", snapshot.NpCommunicationId, recorded);
    }

    /// <summary>
    /// Stores Sony's trophy-group names/icons for one title (v10, Phase 1).
    /// Sony is authoritative for these, so rows update in place; rows for
    /// groups Sony no longer reports are left alone (harmless — labels only).
    /// </summary>
    public void UpsertPsnTrophyGroups(
        string accountId, string npCommunicationId, IReadOnlyList<Psn.PsnTrophyGroup> groups)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO psn_trophy_groups(account_id, np_comm_id, group_id, name, icon_url)
            VALUES ($account, $comm, $group, $name, $icon)
            ON CONFLICT(account_id, np_comm_id, group_id) DO UPDATE SET
                name = excluded.name,
                icon_url = excluded.icon_url;
            """;
        var pGroup = cmd.Parameters.Add("$group", SqliteType.Text);
        var pName = cmd.Parameters.Add("$name", SqliteType.Text);
        var pIcon = cmd.Parameters.Add("$icon", SqliteType.Text);
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$comm", npCommunicationId);
        foreach (var group in groups)
        {
            pGroup.Value = group.GroupId;
            pName.Value = group.Name;
            pIcon.Value = group.IconUrl;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>Cached trophy-group metadata for one title, keyed by group id.</summary>
    public IReadOnlyDictionary<string, Psn.PsnTrophyGroup> GetPsnTrophyGroups(
        string accountId, string npCommunicationId)
    {
        var groups = new Dictionary<string, Psn.PsnTrophyGroup>(StringComparer.OrdinalIgnoreCase);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT group_id, name, icon_url FROM psn_trophy_groups
            WHERE account_id = $account AND np_comm_id = $id
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$id", npCommunicationId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var group = new Psn.PsnTrophyGroup(
                reader.GetString(0), reader.GetString(1), reader.GetString(2));
            groups[group.GroupId] = group;
        }
        return groups;
    }

    public Psn.PsnSnapshot? TryLoadPsnSnapshot(string accountId, string npCommunicationId)
    {
        using var conn = Open();

        var defs = new List<Psn.PsnTrophyDef>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT trophy_id, type, name, detail, icon_url, hidden, progress_target, group_id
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
                    reader.IsDBNull(6) ? null : reader.GetDouble(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7)));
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

        // Same as TryLoadXboxSnapshot — see the note there.
        return new Psn.PsnSnapshot(
            npCommunicationId, defs, state, DateTimeOffset.MinValue, ReadDefsComplete(
                conn, "psn_games", "np_comm_id", accountId, npCommunicationId));
    }

    /// <summary>
    /// When this title's trophies were last fetched from the service (null = never
    /// or unknown). Reads the per-game state_synced stamp, never the library
    /// metadata sync time (M-02).
    /// </summary>
    public DateTimeOffset? GetPsnLastSynced(string accountId, string npCommunicationId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT state_synced FROM psn_games WHERE account_id = $account AND np_comm_id = $id";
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
        using var tx = conn.BeginTransaction();
        int inserted;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                INSERT OR IGNORE INTO psn_unlock_history(account_id, np_comm_id, trophy_id, earned_at, detected_at)
                VALUES ($account, $comm, $id, $at, $now)
                """;
            cmd.Parameters.AddWithValue("$account", accountId);
            cmd.Parameters.AddWithValue("$comm", npCommunicationId);
            cmd.Parameters.AddWithValue("$id", trophyId);
            cmd.Parameters.AddWithValue("$at", earnedAt.ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            inserted = cmd.ExecuteNonQuery();
        }
        // Auto-unpin on unlock (see DeleteSteamPin for why it runs unconditionally).
        using (var unpin = conn.CreateCommand())
        {
            unpin.CommandText =
                "DELETE FROM psn_pinned_trophies WHERE account_id = $account AND np_comm_id = $comm AND trophy_id = $id";
            unpin.Parameters.AddWithValue("$account", accountId);
            unpin.Parameters.AddWithValue("$comm", npCommunicationId);
            unpin.Parameters.AddWithValue("$id", trophyId);
            unpin.ExecuteNonQuery();
        }
        tx.Commit();
        return inserted > 0;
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

    /// <summary>"{scid}:{id}" — the same composite the view models use as StateKey.</summary>
    private static string XboxDefKey(string scid, string id) => $"{scid}:{id}";

    public void SaveXboxSnapshot(string accountId, Xbox.XboxSnapshot snapshot)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();

        // DLC separation Phase 3 — mirror of SaveSnapshot's delta detector: read
        // before the delete, batch only complete responses on already-known
        // titles. Rows a DEGRADED save introduces stay unassigned forever (a
        // later complete save sees them as existing) — the flat, harmless side.
        var priorBatches = ReadXboxDefBatchMap(conn, tx, accountId, snapshot.TitleId);
        long? newBatch = null;
        var newRows = 0;
        if (priorBatches.Count > 0 && snapshot.IsComplete)
        {
            newRows = snapshot.Defs.Count(d => !priorBatches.ContainsKey(XboxDefKey(d.Scid, d.Id)));
            if (newRows > 0)
                newBatch = CreateXboxDeltaBatch(conn, tx, accountId, snapshot.TitleId);
        }
        // The content-change record (0.55.26), under the batch detector's guard; keys are
        // "{scid}:{id}" like the batch map's, and the description compared is the unlocked one.
        var changes = new List<DetectedContentChange>();
        if (priorBatches.Count > 0 && snapshot.IsComplete)
        {
            var priorTexts = ReadDefTexts(conn, tx,
                "SELECT scid || ':' || achievement_id, name, description FROM xbox_achievement_defs_v2 WHERE account_id = $account AND title_id = $id",
                ("$account", accountId), ("$id", snapshot.TitleId));
            var earned = ReadEarnedKeys(conn, tx,
                "SELECT scid || ':' || achievement_id FROM xbox_player_achievements_v2 WHERE account_id = $account AND title_id = $id AND LOWER(state) = 'achieved'",
                ("$account", accountId), ("$id", snapshot.TitleId));
            var currentTexts = new Dictionary<string, ContentItemText>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in snapshot.Defs) currentTexts[XboxDefKey(d.Scid, d.Id)] = new ContentItemText(d.Name, d.Description);
            changes.AddRange(ContentChangeDetector.Diff(priorTexts, currentTexts, earned));
        }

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
            // batch_id set on INSERT only, absent from the conflict clause —
            // saves never move an existing row between batches.
            cmd.CommandText = """
                INSERT INTO xbox_achievement_defs_v2
                    (account_id, title_id, achievement_id, scid, name, description, locked_description, secret, icon_url, gamerscore, rarity, batch_id)
                VALUES ($account, $title, $id, $scid, $name, $desc, $locked, $secret, $icon, $score, $rarity, $batch)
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
            var pBatch = cmd.Parameters.Add("$batch", SqliteType.Integer);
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
                pBatch.Value = priorBatches.TryGetValue(XboxDefKey(d.Scid, d.Id), out var stamped)
                    ? (object?)stamped ?? DBNull.Value
                    : (object?)newBatch ?? DBNull.Value;
                cmd.ExecuteNonQuery();
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO xbox_player_achievements_v2(account_id, title_id, achievement_id, scid, state, unlock_time, progress_current, progress_target, progress_kind)
                VALUES ($account, $title, $id, $scid, $state, $time, $cur, $target, $kind)
                ON CONFLICT(account_id, title_id, achievement_id, scid) DO UPDATE SET
                    state = CASE
                        WHEN xbox_player_achievements_v2.state = 'achieved' AND excluded.state != 'achieved'
                        THEN xbox_player_achievements_v2.state  -- never regress an unlock from a partial response
                        ELSE excluded.state END,
                    unlock_time = COALESCE(excluded.unlock_time, xbox_player_achievements_v2.unlock_time),
                    -- $clear: the response POSITIVELY said this achievement has no real
                    -- tracking (only the completion pseudo-requirement), so a stale fake
                    -- "0 / 100" written by an earlier app version clears instead of
                    -- surviving the COALESCE that protects real progress from partials.
                    progress_current = CASE WHEN $clear THEN NULL
                        ELSE COALESCE(excluded.progress_current, xbox_player_achievements_v2.progress_current) END,
                    progress_target = CASE WHEN $clear THEN NULL
                        ELSE COALESCE(excluded.progress_target, xbox_player_achievements_v2.progress_target) END,
                    -- 0.54.50 (v20): the kind travels with the pair it describes. A response that
                    -- carried the pair sets it (NULL meaning higher-is-better is a real answer, so
                    -- it is written whenever the pair is); one that carried nothing keeps it.
                    progress_kind = CASE WHEN $clear THEN NULL
                        WHEN excluded.progress_target IS NOT NULL THEN excluded.progress_kind
                        ELSE xbox_player_achievements_v2.progress_kind END;
                """;
            var pId = cmd.Parameters.Add("$id", SqliteType.Text);
            var pScid = cmd.Parameters.Add("$scid", SqliteType.Text);
            var pState = cmd.Parameters.Add("$state", SqliteType.Text);
            var pTime = cmd.Parameters.Add("$time", SqliteType.Integer);
            var pCur = cmd.Parameters.Add("$cur", SqliteType.Real);
            var pTarget = cmd.Parameters.Add("$target", SqliteType.Real);
            var pClear = cmd.Parameters.Add("$clear", SqliteType.Integer);
            var pKind = cmd.Parameters.Add("$kind", SqliteType.Text);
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
                pClear.Value = s.ProgressKnownAbsent ? 1 : 0;
                pKind.Value = (object?)s.ProgressKind ?? DBNull.Value;
                cmd.ExecuteNonQuery();
            }
        }

        using (var touch = conn.CreateCommand())
        {
            // A truncated snapshot (Xbox 360 titles can return earned-only
            // lists) must never shrink a known total from title history.
            // state_synced (not last_synced) is the per-game achievement fetch
            // time — library upserts must not advance it (M-02), and CR-12 adds
            // that an INCOMPLETE snapshot must not advance it either: this stamp
            // renders the owner's "(cached N ago)" note, so marking a knowingly
            // degraded save as fresh would hide the degradation completely.
            // CR-10 (26 July 2026 review): the unlocked aggregate derives from the
            // achieved rows this transaction just merged monotonically — never from
            // the raw incoming count — and still MAX-merges against the stored value
            // so a title-history claim survives until the per-game rows catch up.
            // A stale snapshot can no longer publish a summary that contradicts its
            // own rows; every other writer of this column was already monotonic.
            // Audit chunk 2 (2 August 2026): this counted RAW player rows — no definition
            // join, no DISTINCT — unlike CountXboxUnlockedIncluding, which the celebration
            // path uses. No player-achievement row is ever DELETED in this repo, so a
            // delisted-but-earned achievement counts forever, and the same id stored under
            // two SCIDs counts twice; either can push the summary past the title's real
            // total. Both writers of this column had to change TOGETHER or they would
            // disagree about what "unlocked" means, which is the 0.48.11 shape.
            touch.CommandText = """
                UPDATE xbox_games_v2 SET
                    ach_unlocked = MAX(COALESCE(ach_unlocked, 0), (
                        SELECT COUNT(DISTINCT p.achievement_id)
                        FROM xbox_player_achievements_v2 p
                        JOIN xbox_achievement_defs_v2 d
                          ON d.account_id = p.account_id AND d.title_id = p.title_id
                         AND d.achievement_id = p.achievement_id AND d.scid = p.scid
                        WHERE p.account_id = $account AND p.title_id = $id
                          AND LOWER(p.state) = 'achieved')),
                    -- CR-12 §8.5c (28 July 2026): PROVENANCE fixed, TIMING deliberately NOT.
                    -- On a COMPLETE save the total is the count of definitions this transaction
                    -- actually STORED, not the rows it parsed. snapshot.Defs is a List with an
                    -- unconditional Add, while this table's PRIMARY KEY collapses duplicate
                    -- (achievement_id, scid) pairs — and there are three ways to get duplicates
                    -- (GetPagedAsync concatenates pages without dedupe; MergeLegacy builds its
                    -- `known` set once BEFORE its append loop; both parsers key only `state`).
                    -- An INFLATED total is the one shape that provably harms routing: it becomes
                    -- expectedTotal, pins looksTruncated true forever, and flips a healthy modern
                    -- title onto the 3-request 360 fallback whose parser hardcodes scid "x360",
                    -- rewriting every state key. The subquery is valid ONLY on this branch,
                    -- because the `if (snapshot.IsComplete)` DELETE above is its precondition —
                    -- on an incomplete save the table still holds the previous definitions too.
                    --
                    -- The ELSE branch is byte-equivalent to the pre-CR-13 expression (MAX against
                    -- the parsed count) ON PURPOSE. An incomplete save must keep raising this
                    -- column, because ach_total is not only displayed: GetXboxAchTotal is "the
                    -- truncation hint" and feeds expectedTotal, and looksTruncated's only
                    -- ach_total-fed test is dead at 0. Withholding the raise here disarms the
                    -- app's sole truncation detector and lets the next clean-but-short response
                    -- author the total from itself and seal — two independent refuters built
                    -- unrecoverable false 100%s from exactly that on 28 July 2026. DO NOT gate
                    -- this on $complete without first giving the router another expectation.
                    --
                    -- The cheap candidate, confirmed live on 28 July 2026: OpenXBL declares
                    -- pagingInfo.totalRecords, and it is the title's TRUE total (57 for a
                    -- 57-achievement modern title). GetPagedAsync already reads it and throws
                    -- when the pages ship fewer, so the shortfall guard exists — what does not
                    -- exist is any way for the SAVE to know that number, which is exactly the
                    -- expectation a gate would need. Surfacing it is its own candidate.
                    ach_total = CASE WHEN $complete = 1
                        THEN MAX(ach_total, (
                            SELECT COUNT(*) FROM xbox_achievement_defs_v2
                            WHERE account_id = $account AND title_id = $id))
                        ELSE MAX(ach_total, $total) END,
                    state_synced = CASE WHEN $complete = 1 THEN $now ELSE state_synced END,
                    defs_complete = $complete
                WHERE account_id = $account AND title_id = $id
                """;
            touch.Parameters.AddWithValue("$account", accountId);
            touch.Parameters.AddWithValue("$complete", snapshot.IsComplete ? 1 : 0);
            touch.Parameters.AddWithValue("$total", snapshot.Defs.Count);
            touch.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            touch.Parameters.AddWithValue("$id", snapshot.TitleId);
            touch.ExecuteNonQuery();
        }

        var recorded = RecordContentChanges(conn, tx, "Xbox", accountId, snapshot.TitleId, changes);
        tx.Commit();
        if (newBatch is { } createdBatch)
            ContentBatchCreated?.Invoke("xbox", snapshot.TitleId, createdBatch, newRows);
        if (recorded > 0) ContentChangesRecorded?.Invoke("Xbox", snapshot.TitleId, recorded);
    }

    /// <summary>"{scid}:{id}" → stamped batch id (null = base/unassigned) for one Xbox title.</summary>
    private static Dictionary<string, long?> ReadXboxDefBatchMap(
        SqliteConnection conn, SqliteTransaction tx, string accountId, string titleId)
    {
        var map = new Dictionary<string, long?>(StringComparer.OrdinalIgnoreCase);
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT scid, achievement_id, batch_id FROM xbox_achievement_defs_v2 WHERE account_id = $account AND title_id = $id";
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$id", titleId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            map[XboxDefKey(reader.GetString(0), reader.GetString(1))] =
                reader.IsDBNull(2) ? null : reader.GetInt64(2);
        return map;
    }

    private static long CreateXboxDeltaBatch(
        SqliteConnection conn, SqliteTransaction tx, string accountId, string titleId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        // seen = 0: a delta batch is BORN unseen — that is what drives the row glow.
        // window_start (0.54.52, sorter stage 2): the Steam mirror has recorded it since v17;
        // this INSERT never did, so every Xbox batch sorted by name only. The per-game fetch
        // time is state_synced (advanced only by a COMPLETE save, which is the only kind that
        // creates a batch), read here BEFORE this save's touch advances it.
        cmd.CommandText = """
            INSERT INTO xbox_content_batches(account_id, title_id, batch_id, label, source, observed_at, seen, sort_settled, window_start)
            SELECT $account, $id, COALESCE(MAX(batch_id), 0) + 1,
                   'Title Update ' || (COALESCE(MAX(batch_id), 0) + 1), 'delta', $now, 0, 0,
                   (SELECT state_synced FROM xbox_games_v2 WHERE account_id = $account AND title_id = $id)
            FROM xbox_content_batches WHERE account_id = $account AND title_id = $id
            RETURNING batch_id;
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$id", titleId);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        return (long)cmd.ExecuteScalar()!;
    }

    /// <summary>Dated content batches for one Xbox title, keyed by batch id.</summary>
    public IReadOnlyDictionary<long, ContentBatch> GetXboxContentBatches(string accountId, string titleId)
    {
        var batches = new Dictionary<long, ContentBatch>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        // 0.54.52: the window and the rank, which the Steam reader has carried since v17/v19.
        cmd.CommandText = "SELECT batch_id, label, source, observed_at, window_start, sort_rank FROM xbox_content_batches WHERE account_id = $account AND title_id = $id";
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$id", titleId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            batches[reader.GetInt64(0)] = new ContentBatch(
                reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(3)))
            {
                WindowStart = reader.IsDBNull(4) ? null : DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(4)),
                SortRank = reader.IsDBNull(5) ? null : reader.GetInt64(5),
            };
        }
        return batches;
    }

    /// <summary>
    /// Xbox mirror of <see cref="ApplySteamSortPlan"/> (0.54.52, sorter stage 2): keys are
    /// "{scid}:{id}", the batch table is the Xbox one, and everything else is the shared core.
    /// </summary>
    public bool ApplyXboxSortPlan(
        string accountId, string titleId,
        IReadOnlyList<(string Label, IReadOnlyList<string> Keys)> sections)
    {
        ArgumentNullException.ThrowIfNull(sections);
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        var changed = ApplySortPlanCore(conn, tx,
            "xbox_content_batches", "xbox_achievement_defs_v2", "title_id", titleId, accountId, sections,
            (c, t, batchId, keys) =>
            {
                using var stamp = c.CreateCommand();
                stamp.Transaction = t;
                stamp.CommandText = """
                    UPDATE xbox_achievement_defs_v2 SET batch_id = $batch
                    WHERE account_id = $account AND title_id = $id AND scid = $scid
                      AND achievement_id = $ach AND (batch_id IS NULL OR batch_id != $batch)
                    """;
                stamp.Parameters.AddWithValue("$batch", batchId);
                stamp.Parameters.AddWithValue("$account", accountId);
                stamp.Parameters.AddWithValue("$id", titleId);
                var pScid = stamp.Parameters.Add("$scid", SqliteType.Text);
                var pAch = stamp.Parameters.Add("$ach", SqliteType.Text);
                var moved = false;
                foreach (var key in keys)
                {
                    var separator = key.IndexOf(':', StringComparison.Ordinal);
                    if (separator <= 0) continue;
                    pScid.Value = key[..separator];
                    pAch.Value = key[(separator + 1)..];
                    moved |= stamp.ExecuteNonQuery() > 0;
                }
                return moved;
            });
        tx.Commit();
        return changed;
    }

    /// <summary>Xbox mirror of <see cref="HasPendingSteamSortOffer"/> (0.54.52).</summary>
    public bool HasPendingXboxSortOffer(string accountId, string titleId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM xbox_content_batches WHERE account_id = $account AND title_id = $id AND source = 'delta' AND COALESCE(sort_settled, 1) != 1 LIMIT 1";
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$id", titleId);
        return cmd.ExecuteScalar() is not null;
    }

    /// <summary>Xbox mirror of <see cref="SettleSteamSortOffers"/> (0.54.52).</summary>
    public bool SettleXboxSortOffers(string accountId, string titleId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE xbox_content_batches SET sort_settled = 1 WHERE account_id = $account AND title_id = $id AND COALESCE(sort_settled, 1) != 1";
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$id", titleId);
        return cmd.ExecuteNonQuery() > 0;
    }

    /// <summary>"{scid}:{id}" → batch id for one Xbox title (stamped rows only).</summary>
    public IReadOnlyDictionary<string, long> GetXboxDefBatchIds(string accountId, string titleId)
    {
        var map = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT scid, achievement_id, batch_id FROM xbox_achievement_defs_v2 WHERE account_id = $account AND title_id = $id AND batch_id IS NOT NULL";
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$id", titleId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            map[XboxDefKey(reader.GetString(0), reader.GetString(1))] = reader.GetInt64(2);
        return map;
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
                SELECT achievement_id, scid, state, unlock_time, progress_current, progress_target, progress_kind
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
                    reader.IsDBNull(5) ? null : reader.GetDouble(5),
                    ProgressKind: reader.IsDBNull(6) ? null : reader.GetString(6));
                state[s.Key] = s;
            }
        }

        // CR-12 follow-up: carry the stored completeness forward. Until schema v9 this
        // constructor omitted the argument, so every cache-loaded snapshot inherited
        // XboxSnapshot's `IsComplete = true` default — which silently disabled BOTH guards
        // built on the flag: the owner's "(partial …)" note never rendered on the cache path,
        // and TryCorrectInflatedTotal's IsComplete gate was dead there. A NULL (a row written
        // before v9, or no row at all) reads as complete, matching the migration's backfill.
        return new Xbox.XboxSnapshot(
            titleId, defs, state, DateTimeOffset.MinValue, ReadDefsComplete(
                conn, "xbox_games_v2", "title_id", accountId, titleId));
    }

    /// <summary>
    /// Whether this Xbox title's cached definitions were last written by a snapshot the app
    /// could read in full. The celebration decision refuses without it — see
    /// <see cref="Xbox.XboxUnlockCompletion.Completes"/>. Cheap single-row read, deliberately
    /// not a whole snapshot load: this runs on the ~1 s unlock-toast path.
    /// </summary>
    public bool AreXboxDefsComplete(string accountId, string titleId)
    {
        using var conn = Open();
        return ReadDefsComplete(conn, "xbox_games_v2", "title_id", accountId, titleId);
    }

    /// <summary>
    /// The stored "was the last saved snapshot readable in full" flag for one title.
    /// Absent row or NULL reads TRUE — see <see cref="TryLoadXboxSnapshot"/>.
    /// </summary>
    private static bool ReadDefsComplete(
        SqliteConnection conn, string table, string idColumn, string accountId, string id)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"SELECT defs_complete FROM {table} WHERE account_id = $account AND {idColumn} = $id";
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteScalar() is not long stored || stored != 0;
    }

    /// <summary>
    /// When this title's achievements were last fetched from the service (null =
    /// never or unknown). Reads the per-game state_synced stamp, never the
    /// library metadata sync time (M-02).
    /// </summary>
    public DateTimeOffset? GetXboxLastSynced(string accountId, string titleId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT state_synced FROM xbox_games_v2 WHERE account_id = $account AND title_id = $id";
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

    /// <summary>
    /// Achieved achievements for a title with <paramref name="achievementId"/> counted in
    /// exactly once, whether or not it has been recorded yet — the celebration input that
    /// makes the two Xbox unlock paths agree (CR-09(a), 26 July 2026 review). Excluding the
    /// incoming achievement and adding one is what makes the answer identical before and
    /// after its row is promoted, so the caller never depends on write ordering.
    ///
    /// Joined to the definitions table and DISTINCT on the achievement id on purpose: an
    /// orphan player row (state the cache kept for an achievement a later complete snapshot
    /// removed) or the same id stored under two SCIDs would otherwise push the count past
    /// the title's real total. That is the false-fire direction, and a celebration must
    /// under-fire rather than fake a 100%.
    /// </summary>
    public int CountXboxUnlockedIncluding(string accountId, string titleId, string achievementId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(DISTINCT p.achievement_id)
            FROM xbox_player_achievements_v2 p
            JOIN xbox_achievement_defs_v2 d
              ON d.account_id = p.account_id AND d.title_id = p.title_id
             AND d.achievement_id = p.achievement_id AND d.scid = p.scid
            WHERE p.account_id = $account AND p.title_id = $title
              AND LOWER(p.state) = 'achieved' AND p.achievement_id <> $id
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$title", titleId);
        cmd.Parameters.AddWithValue("$id", achievementId);
        return (cmd.ExecuteScalar() is long others ? (int)others : 0) + 1;
    }

    /// <summary>
    /// A title's earned Gamerscore, summed from the definitions of its achieved achievements
    /// (owner-reported 2 August 2026: a live unlock raised the row's count but left its
    /// Gamerscore at 0).
    /// </summary>
    /// <remarks>
    /// <b>Derived, never accumulated.</b> Adding the unlocked achievement's Gamerscore to the
    /// stored figure would be simpler and would double-count the moment a frame replayed;
    /// this recomputes, so it is idempotent however many times it runs. Joined to the
    /// definitions and de-duplicated by achievement id for the same reason
    /// <see cref="CountXboxUnlockedIncluding"/> is: an orphan player row, or the same id
    /// under two SCIDs, would otherwise inflate the total past what the title is worth.
    /// </remarks>
    public int GetXboxScoreEarned(string accountId, string titleId)
        => GetXboxScoreEarnedIncluding(accountId, titleId, null);

    /// <summary>
    /// A title's earned Gamerscore with <paramref name="achievementId"/> counted in exactly
    /// once, whether or not its row has been promoted yet — the score twin of
    /// <see cref="CountXboxUnlockedIncluding"/>. Pass null for the plain "what is earned now"
    /// reading (<see cref="GetXboxScoreEarned"/>).
    /// </summary>
    /// <remarks>
    /// <b>This exists because of a WRITE-ORDERING fault, diagnosed 2 August 2026 against the
    /// live cache, and it is the same fault CR-09(a) fixed for the count.</b>
    /// <see cref="XboxLive.XboxRtaWatcher"/> raises its unlock event and promotes the player
    /// row IN THAT ORDER, deliberately — the toast must never queue behind a SQLite write.
    /// So a plain "sum what is achieved" reader, called from the unlock handler, runs while
    /// the achievement that just unlocked is still <c>notStarted</c>, returns the score
    /// ALREADY STORED, and the handler's <c>scoreNow &gt; row.ScoreEarned</c> guard then
    /// skips the heal entirely — no error, no change. Measured on Halo: Campaign Evolved:
    /// <c>score_earned</c> 50 against a true 60, four minutes after a 10 G unlock the COUNT
    /// beside it had already recorded, because the count had this compensation and the score
    /// did not. Excluding the incoming id and adding its own Gamerscore back once is what
    /// makes the answer identical before and after promotion, so the caller never depends on
    /// write ordering. <b>Do not "simplify" this back to a plain sum on the unlock path, and
    /// do not reorder the watcher instead</b> — that ordering is load-bearing for the toast,
    /// and the dedupe row is already committed by then.
    ///
    /// The incoming achievement's Gamerscore comes from the DEFINITIONS, never from the
    /// event payload: an RTA frame for an achievement the cache does not know is synthesised
    /// with a Gamerscore of 0, so trusting it would write a confident wrong number. An
    /// unknown id therefore adds nothing and the next reconciliation heals it — under-fire,
    /// never false-fire.
    ///
    /// The per-achievement score is taken with GROUP BY + MIN rather than
    /// <c>SELECT DISTINCT p.achievement_id, d.gamerscore</c>, which was the shape 0.51.31
    /// shipped: that DISTINCT is over the PAIR, so the same id stored under two SCIDs with
    /// DIFFERENT Gamerscores yields two rows and sums both — the very inflation the
    /// de-duplication is there to prevent. MIN keeps the disagreement resolving downwards.
    /// </remarks>
    public int GetXboxScoreEarnedIncluding(string accountId, string titleId, string? achievementId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                (SELECT IFNULL(SUM(score), 0) FROM (
                    SELECT p.achievement_id, MIN(d.gamerscore) AS score
                    FROM xbox_player_achievements_v2 p
                    JOIN xbox_achievement_defs_v2 d
                      ON d.account_id = p.account_id AND d.title_id = p.title_id
                     AND d.achievement_id = p.achievement_id AND d.scid = p.scid
                    WHERE p.account_id = $account AND p.title_id = $title
                      AND LOWER(p.state) = 'achieved'
                      AND ($id IS NULL OR p.achievement_id <> $id)
                    GROUP BY p.achievement_id))
              + (SELECT IFNULL(MIN(gamerscore), 0) FROM xbox_achievement_defs_v2
                  WHERE account_id = $account AND title_id = $title
                    AND $id IS NOT NULL AND achievement_id = $id)
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$title", titleId);
        cmd.Parameters.AddWithValue("$id", (object?)achievementId ?? DBNull.Value);
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Writes a pushed RTA unlock through to the player-state row (CR-09(b), and the step
    /// `docs/RTA-IMPLEMENTATION-PLAN.md` specified for the event handler but which was
    /// never built). Without it a push left the row `notStarted` until a REST
    /// reconciliation landed — so a failed or empty reconciliation left the achievement
    /// visibly locked beside its own unlock toast until the next poll, which candidate 5
    /// relief can stretch to five minutes, and nothing survived a restart.
    ///
    /// Direction-locked exactly like <see cref="UpdateXboxAchievementProgress"/>, the RTA
    /// path's other writer: UPDATE-only so a push can never fabricate a row for an
    /// achievement the definitions do not know, scoped to the account, and refusing rows
    /// already achieved so a replayed frame cannot overwrite the service's unlock time
    /// with a socket timestamp. The lowercase 'achieved' literal is required —
    /// <see cref="SaveXboxSnapshot"/>'s no-regress guard compares against it directly and
    /// would silently revert any other casing. The aggregate re-derives with the same
    /// expression that method uses, so the summary follows its rows monotonically;
    /// `state_synced` is deliberately NOT advanced, because a socket frame is not a
    /// service achievement fetch (M-02).
    /// </summary>
    /// <returns>True when this call promoted the row — false if it was already achieved,
    /// or no such row exists.</returns>
    public bool PromoteXboxAchievementUnlocked(string accountId, string titleId,
        string achievementId, string scid, DateTimeOffset unlockedAt)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();

        bool promoted;
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE xbox_player_achievements_v2
                SET state = 'achieved',
                    unlock_time = COALESCE(unlock_time, $time)
                WHERE account_id = $account AND title_id = $title
                  AND achievement_id = $id AND scid = $scid COLLATE NOCASE
                  AND LOWER(state) <> 'achieved';
                """;
            cmd.Parameters.AddWithValue("$account", accountId);
            cmd.Parameters.AddWithValue("$title", titleId);
            cmd.Parameters.AddWithValue("$id", achievementId);
            cmd.Parameters.AddWithValue("$scid", scid);
            // A frame carrying a placeholder date (the captured shape includes
            // "0001-01-01T00:00:00") must not become a visible unlock date.
            cmd.Parameters.AddWithValue("$time", unlockedAt > DateTimeOffset.UnixEpoch
                ? unlockedAt.ToUnixTimeSeconds()
                : DBNull.Value);
            promoted = cmd.ExecuteNonQuery() > 0;
        }

        if (promoted)
        {
            using var touch = conn.CreateCommand();
            touch.Transaction = tx;
            touch.CommandText = """
                UPDATE xbox_games_v2 SET
                    ach_unlocked = MAX(COALESCE(ach_unlocked, 0), (
                        SELECT COUNT(DISTINCT p.achievement_id)
                        FROM xbox_player_achievements_v2 p
                        JOIN xbox_achievement_defs_v2 d
                          ON d.account_id = p.account_id AND d.title_id = p.title_id
                         AND d.achievement_id = p.achievement_id AND d.scid = p.scid
                        WHERE p.account_id = $account AND p.title_id = $id
                          AND LOWER(p.state) = 'achieved'))
                WHERE account_id = $account AND title_id = $id
                """;
            touch.Parameters.AddWithValue("$account", accountId);
            touch.Parameters.AddWithValue("$id", titleId);
            touch.ExecuteNonQuery();
        }

        tx.Commit();
        return promoted;
    }

    /// <summary>Idempotent unlock record. Returns false if this unlock was already known.</summary>
    /// <summary>
    /// Persists a live RTA progress push for one Xbox achievement (RTA V2, the Steam
    /// UpdatePlayerProgress precedent): a targeted update of rows that already exist —
    /// an unknown achievement is deliberately ignored (the next snapshot brings the row
    /// and its progress together). Locked rows only, and current never decreases, so a
    /// stale or reordered frame can neither touch an earned row nor move a counter
    /// backwards. Returns true when a row actually changed — the caller's cue to update
    /// the live UI.
    /// </summary>
    public bool UpdateXboxAchievementProgress(string accountId, string titleId,
        string achievementId, string scid, double current, double target, string? kind = null)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        // 0.54.50: "never backwards" depends on the kind — a lower-is-better value moves
        // FORWARD by getting smaller (a better par time), so the guard flips for it.
        cmd.CommandText = """
            UPDATE xbox_player_achievements_v2
            SET progress_current = $current, progress_target = $target, progress_kind = $kind
            WHERE account_id = $account AND title_id = $title
              AND achievement_id = $id AND scid = $scid COLLATE NOCASE
              AND LOWER(state) <> 'achieved'
              AND (progress_current IS NULL
                   OR ($kind = 'minimum' AND progress_current > $current)
                   OR (COALESCE($kind, '') <> 'minimum' AND progress_current < $current));
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$title", titleId);
        cmd.Parameters.AddWithValue("$id", achievementId);
        cmd.Parameters.AddWithValue("$scid", scid);
        cmd.Parameters.AddWithValue("$current", current);
        cmd.Parameters.AddWithValue("$target", target);
        cmd.Parameters.AddWithValue("$kind", (object?)kind ?? DBNull.Value);
        return cmd.ExecuteNonQuery() > 0;
    }

    public bool RecordXboxUnlock(string accountId, string titleId, string achievementId, string scid, DateTimeOffset unlockedAt)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        int inserted;
        using (var cmd = conn.CreateCommand())
        {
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
            inserted = cmd.ExecuteNonQuery();
        }
        // Auto-unpin on unlock (see DeleteSteamPin). SCIDs arrive with differing casing
        // between the RTA and snapshot sources; the state_key column's schema-level
        // COLLATE NOCASE is what lets this delete land regardless — do not force a
        // collation here (proven redundant by injection, 14 Aug 2026).
        using (var unpin = conn.CreateCommand())
        {
            unpin.CommandText = """
                DELETE FROM xbox_pinned_achievements_v2
                WHERE account_id = $account AND title_id = $title AND state_key = $key
                """;
            unpin.Parameters.AddWithValue("$account", accountId);
            unpin.Parameters.AddWithValue("$title", titleId);
            unpin.Parameters.AddWithValue("$key", XboxDefKey(scid, achievementId));
            unpin.ExecuteNonQuery();
        }
        tx.Commit();
        return inserted > 0;
    }

    // ---------- Library membership (M-11) ----------
    //
    // Callers pass the ids from a COMPLETE library response only. Partial sources — the PSN
    // activity page, watcher polls, per-game refreshes — must never reach these methods, because
    // an absent row is marked inactive. Rows are never deleted: inactive_since is reversible
    // display metadata, and every present row is revived. An empty id set is refused outright —
    // a zero-title "complete" response is indistinguishable from a broken one, mirroring the
    // partial-snapshots-never-shrink rule. Absence is decided by set membership inside one
    // transaction (tentative mark, clear on present, finalize), never by clock comparison —
    // two complete syncs in the same second must still reconcile correctly.

    public void MarkSteamLibraryMembership(string accountId, IEnumerable<uint> presentAppIds) =>
        MarkLibraryMembership("steam_games_v2", "app_id", SqliteType.Integer, accountId,
            presentAppIds.Select(id => (object)(long)id));

    public void MarkXboxLibraryMembership(string accountId, IEnumerable<string> presentTitleIds) =>
        MarkLibraryMembership("xbox_games_v2", "title_id", SqliteType.Text, accountId,
            presentTitleIds.Select(id => (object)id));

    public void MarkPsnLibraryMembership(string accountId, IEnumerable<string> presentNpCommIds) =>
        MarkLibraryMembership("psn_games", "np_comm_id", SqliteType.Text, accountId,
            presentNpCommIds.Select(id => (object)id));

    public IReadOnlySet<uint> GetInactiveSteamAppIds(string accountId)
    {
        var ids = new HashSet<uint>();
        foreach (var value in GetInactiveIds("steam_games_v2", "app_id", accountId))
            ids.Add((uint)(long)value);
        return ids;
    }

    public IReadOnlySet<string> GetInactiveXboxTitleIds(string accountId)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in GetInactiveIds("xbox_games_v2", "title_id", accountId))
            ids.Add((string)value);
        return ids;
    }

    public IReadOnlySet<string> GetInactivePsnIds(string accountId)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in GetInactiveIds("psn_games", "np_comm_id", accountId))
            ids.Add((string)value);
        return ids;
    }

    [SuppressMessage("Security", "CA2100", Justification =
        "Table and key-column names are private compile-time constants selected above; SQLite cannot parameterize identifiers.")]
    private void MarkLibraryMembership(
        string table, string keyColumn, SqliteType keyType, string accountId,
        IEnumerable<object> presentIds)
    {
        // Materialize first: an empty "complete" response is refused before any write.
        var ids = presentIds.ToList();
        if (ids.Count == 0) return;

        using var conn = Open();
        using var tx = conn.BeginTransaction();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        // Tentatively mark every not-yet-inactive row with a sentinel; the present pass
        // clears it (and any real inactive mark); whatever still carries the sentinel was
        // absent from this complete response. Rollback discards the sentinel on failure.
        using (var tentative = conn.CreateCommand())
        {
            tentative.Transaction = tx;
            tentative.CommandText =
                $"UPDATE {table} SET inactive_since = -1 " +
                "WHERE account_id = $account AND inactive_since IS NULL;";
            tentative.Parameters.AddWithValue("$account", accountId);
            tentative.ExecuteNonQuery();
        }

        using (var present = conn.CreateCommand())
        {
            present.Transaction = tx;
            present.CommandText =
                $"UPDATE {table} SET last_seen = $now, inactive_since = NULL " +
                $"WHERE account_id = $account AND {keyColumn} = $id;";
            var pId = present.Parameters.Add("$id", keyType);
            present.Parameters.AddWithValue("$account", accountId);
            present.Parameters.AddWithValue("$now", now);
            foreach (var id in ids)
            {
                pId.Value = id;
                present.ExecuteNonQuery();
            }
        }

        using (var finalize = conn.CreateCommand())
        {
            finalize.Transaction = tx;
            finalize.CommandText =
                $"UPDATE {table} SET inactive_since = $now " +
                "WHERE account_id = $account AND inactive_since = -1;";
            finalize.Parameters.AddWithValue("$account", accountId);
            finalize.Parameters.AddWithValue("$now", now);
            finalize.ExecuteNonQuery();
        }
        tx.Commit();
    }

    [SuppressMessage("Security", "CA2100", Justification =
        "Table and key-column names are private compile-time constants selected above; SQLite cannot parameterize identifiers.")]
    private IEnumerable<object> GetInactiveIds(string table, string keyColumn, string accountId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"SELECT {keyColumn} FROM {table} " +
            "WHERE account_id = $account AND inactive_since IS NOT NULL;";
        cmd.Parameters.AddWithValue("$account", accountId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) yield return reader.GetValue(0);
    }

    // ---------- Achievement flags + hunting goals (schema v12) ----------
    //
    // docs/V12-FLAGS-GOALS-PLAN.md. Flags are owner-authored state with pin
    // lifetime rules: account-scoped, keyed by the platform's achievement
    // identity, persisted immediately on toggle, and multiple flags per
    // achievement are legal (the flag is part of the primary key). The set is
    // closed — an unknown flag string throws rather than silently minting a new
    // category, because the column carries no CHECK constraint.

    public void SetSteamFlag(string accountId, uint appId, string apiName, string flag, bool set) =>
        SetFlagCore("steam_achievement_flags", "app_id", "api_name",
            accountId, (long)appId, apiName, flag, set);

    public void SetXboxFlag(string accountId, string titleId, string stateKey, string flag, bool set) =>
        SetFlagCore("xbox_achievement_flags", "title_id", "state_key",
            accountId, titleId, stateKey, flag, set);

    public void SetPsnFlag(string accountId, string npCommunicationId, int trophyId, string flag, bool set) =>
        SetFlagCore("psn_trophy_flags", "np_comm_id", "trophy_id",
            accountId, npCommunicationId, trophyId, flag, set);

    public IReadOnlyDictionary<string, IReadOnlySet<string>> GetSteamFlags(string accountId, uint appId)
    {
        var flags = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, flag) in GetFlagsCore(
                     "steam_achievement_flags", "app_id", "api_name", accountId, (long)appId))
            Accumulate(flags, (string)key, flag);
        return Freeze(flags);
    }

    public IReadOnlyDictionary<string, IReadOnlySet<string>> GetXboxFlags(string accountId, string titleId)
    {
        var flags = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, flag) in GetFlagsCore(
                     "xbox_achievement_flags", "title_id", "state_key", accountId, titleId))
            Accumulate(flags, (string)key, flag);
        return Freeze(flags);
    }

    public IReadOnlyDictionary<int, IReadOnlySet<string>> GetPsnFlags(string accountId, string npCommunicationId)
    {
        var flags = new Dictionary<int, HashSet<string>>();
        foreach (var (key, flag) in GetFlagsCore(
                     "psn_trophy_flags", "np_comm_id", "trophy_id", accountId, npCommunicationId))
            Accumulate(flags, (int)(long)key, flag);
        return Freeze(flags);
    }

    [SuppressMessage("Security", "CA2100", Justification =
        "Table and key-column names are private compile-time constants selected above; SQLite cannot parameterize identifiers.")]
    private void SetFlagCore(
        string table, string gameColumn, string itemColumn,
        string accountId, object gameKey, object itemKey, string flag, bool set)
    {
        if (!AchievementFlags.IsKnown(flag))
            throw new ArgumentException($"Unknown achievement flag '{flag}'.", nameof(flag));

        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = set
            ? $"INSERT OR IGNORE INTO {table}(account_id, {gameColumn}, {itemColumn}, flag) " +
              "VALUES ($account, $game, $item, $flag);"
            : $"DELETE FROM {table} WHERE account_id = $account AND {gameColumn} = $game " +
              $"AND {itemColumn} = $item AND flag = $flag;";
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$game", gameKey);
        cmd.Parameters.AddWithValue("$item", itemKey);
        cmd.Parameters.AddWithValue("$flag", flag);
        cmd.ExecuteNonQuery();
    }

    [SuppressMessage("Security", "CA2100", Justification =
        "Table and key-column names are private compile-time constants selected above; SQLite cannot parameterize identifiers.")]
    private IEnumerable<(object Key, string Flag)> GetFlagsCore(
        string table, string gameColumn, string itemColumn, string accountId, object gameKey)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"SELECT {itemColumn}, flag FROM {table} " +
            $"WHERE account_id = $account AND {gameColumn} = $game;";
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$game", gameKey);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) yield return (reader.GetValue(0), reader.GetString(1));
    }

    /// <summary>
    /// Per-game count of LOCKED achievements flagged unobtainable, for the
    /// game-row "effectively complete" courtesy. Locked means "not achieved":
    /// a flag on an achievement with no player-state row still counts (the row
    /// may simply never have been fetched), and a flagged achievement that
    /// later unlocks stops counting on the next library load.
    /// </summary>
    public IReadOnlyDictionary<uint, int> GetSteamUnobtainableLockedCounts(string accountId)
    {
        var counts = new Dictionary<uint, int>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT f.app_id, COUNT(*) FROM steam_achievement_flags f
            LEFT JOIN steam_player_achievements_v2 p
              ON p.account_id = f.account_id AND p.app_id = f.app_id
             AND p.api_name = f.api_name COLLATE NOCASE
            WHERE f.account_id = $account AND f.flag = $flag
              AND COALESCE(p.unlocked, 0) = 0
            GROUP BY f.app_id;
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$flag", AchievementFlags.Unobtainable);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) counts[(uint)reader.GetInt64(0)] = reader.GetInt32(1);
        return counts;
    }

    public IReadOnlyDictionary<string, int> GetXboxUnobtainableLockedCounts(string accountId)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        // The flag key is the row's StateKey, composed as "SCID:achievementId"
        // everywhere the app builds Xbox rows — the same identity the pin table
        // stores — so the join recomposes it from the state row's columns.
        cmd.CommandText = """
            SELECT f.title_id, COUNT(*) FROM xbox_achievement_flags f
            LEFT JOIN xbox_player_achievements_v2 p
              ON p.account_id = f.account_id AND p.title_id = f.title_id
             AND (p.scid || ':' || p.achievement_id) = f.state_key COLLATE NOCASE
            WHERE f.account_id = $account AND f.flag = $flag
              AND (p.state IS NULL OR LOWER(p.state) <> 'achieved')
            GROUP BY f.title_id;
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$flag", AchievementFlags.Unobtainable);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) counts[reader.GetString(0)] = reader.GetInt32(1);
        return counts;
    }

    public IReadOnlyDictionary<string, int> GetPsnUnobtainableLockedCounts(string accountId)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT f.np_comm_id, COUNT(*) FROM psn_trophy_flags f
            LEFT JOIN psn_player_trophies p
              ON p.account_id = f.account_id AND p.np_comm_id = f.np_comm_id
             AND p.trophy_id = f.trophy_id
            WHERE f.account_id = $account AND f.flag = $flag
              AND COALESCE(p.earned, 0) = 0
            GROUP BY f.np_comm_id;
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$flag", AchievementFlags.Unobtainable);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) counts[reader.GetString(0)] = reader.GetInt32(1);
        return counts;
    }

    private static void Accumulate<TKey>(
        Dictionary<TKey, HashSet<string>> map, TKey key, string flag) where TKey : notnull
    {
        if (!map.TryGetValue(key, out var set))
            map[key] = set = new HashSet<string>(StringComparer.Ordinal);
        set.Add(flag);
    }

    private static Dictionary<TKey, IReadOnlySet<string>> Freeze<TKey>(
        Dictionary<TKey, HashSet<string>> map) where TKey : notnull
    {
        var frozen = new Dictionary<TKey, IReadOnlySet<string>>(map.Comparer);
        foreach (var (key, set) in map) frozen[key] = set;
        return frozen;
    }

    /// <summary>
    /// The unlocked achievement identities of one game, keyed exactly the way
    /// <c>goal_items</c> snapshots them (Steam api_name, Xbox "SCID:achievementId",
    /// PSN trophy-id-as-text; case-insensitive set) — the finish-the-pinned
    /// evaluator intersects the goal's snapshot with this.
    /// </summary>
    public IReadOnlySet<string> GetUnlockedItemKeys(string platform, string accountId, string gameKey)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = platform switch
        {
            GoalPlatforms.Steam => """
                SELECT api_name FROM steam_player_achievements_v2
                WHERE account_id = $account AND app_id = $game AND unlocked = 1;
                """,
            GoalPlatforms.Xbox => """
                SELECT scid || ':' || achievement_id FROM xbox_player_achievements_v2
                WHERE account_id = $account AND title_id = $game AND LOWER(state) = 'achieved';
                """,
            GoalPlatforms.Psn => """
                SELECT CAST(trophy_id AS TEXT) FROM psn_player_trophies
                WHERE account_id = $account AND np_comm_id = $game AND earned = 1;
                """,
            GoalPlatforms.Rpcs3 => """
                SELECT CAST(trophy_id AS TEXT) FROM rpcs3_player_trophies
                WHERE account_id = $account AND np_comm_id = $game AND earned = 1;
                """,
            _ => throw new ArgumentException($"Unknown goal platform '{platform}'.", nameof(platform)),
        };
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$game", platform == GoalPlatforms.Steam
            ? long.Parse(gameKey, NumberStyles.None, CultureInfo.InvariantCulture)
            : gameKey);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) keys.Add(reader.GetString(0));
        return keys;
    }

    /// <summary>
    /// Persists a new goal (the Id on the input record is ignored) plus its
    /// finish-the-pinned snapshot, atomically. Returns the new goal id.
    /// </summary>
    public long AddGoal(GoalRecord goal, IReadOnlyCollection<string>? snapshotItems = null)
    {
        ArgumentNullException.ThrowIfNull(goal);
        if (!GoalPlatforms.IsKnown(goal.Platform))
            throw new ArgumentException($"Unknown goal platform '{goal.Platform}'.", nameof(goal));
        if (goal.Metric is { } metric && !GoalMetrics.IsKnown(metric))
            throw new ArgumentException($"Unknown goal metric '{metric}'.", nameof(goal));

        using var conn = Open();
        using var tx = conn.BeginTransaction();
        long id;
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO goals(kind, platform, account_id, game_key, metric, target,
                                  baseline, title, created_at, deadline, completed_at)
                VALUES ($kind, $platform, $account, $game, $metric, $target,
                        $baseline, $title, $created, $deadline, NULL);
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$kind", GoalKindToStorage(goal.Kind));
            cmd.Parameters.AddWithValue("$platform", goal.Platform);
            cmd.Parameters.AddWithValue("$account", goal.AccountId);
            cmd.Parameters.AddWithValue("$game", (object?)goal.GameKey ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$metric", (object?)goal.Metric ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$target", (object?)goal.Target ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$baseline", (object?)goal.Baseline ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$title", goal.Title);
            cmd.Parameters.AddWithValue("$created", goal.CreatedAtUnix);
            cmd.Parameters.AddWithValue("$deadline", (object?)goal.DeadlineUnix ?? DBNull.Value);
            id = (long)cmd.ExecuteScalar()!;
        }

        if (snapshotItems is { Count: > 0 })
        {
            using var item = conn.CreateCommand();
            item.Transaction = tx;
            item.CommandText =
                "INSERT OR IGNORE INTO goal_items(goal_id, item_key) VALUES ($goal, $key);";
            var pKey = item.Parameters.Add("$key", SqliteType.Text);
            item.Parameters.AddWithValue("$goal", id);
            foreach (var key in snapshotItems)
            {
                pKey.Value = key;
                item.ExecuteNonQuery();
            }
        }

        tx.Commit();
        return id;
    }

    public IReadOnlyList<GoalRecord> GetGoals()
    {
        var goals = new List<GoalRecord>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, kind, platform, account_id, game_key, metric, target,
                   baseline, title, created_at, deadline, completed_at
            FROM goals ORDER BY id;
            """;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            goals.Add(new GoalRecord(
                reader.GetInt64(0),
                GoalKindFromStorage(reader.GetString(1)),
                reader.GetString(2),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetInt64(6),
                reader.IsDBNull(7) ? null : reader.GetInt64(7),
                reader.GetString(8),
                reader.GetInt64(9),
                reader.IsDBNull(10) ? null : reader.GetInt64(10),
                reader.IsDBNull(11) ? null : reader.GetInt64(11)));
        }
        return goals;
    }

    public IReadOnlySet<string> GetGoalItems(long goalId)
    {
        var items = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT item_key FROM goal_items WHERE goal_id = $goal;";
        cmd.Parameters.AddWithValue("$goal", goalId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) items.Add(reader.GetString(0));
        return items;
    }

    /// <summary>
    /// Stamps a goal complete exactly once: the first observation wins, and
    /// neither later calls nor later data regression move or clear the stamp.
    /// Returns true only when this call wrote the stamp.
    /// </summary>
    public bool MarkGoalCompleted(long goalId, DateTimeOffset completedAt)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE goals SET completed_at = $at
            WHERE id = $goal AND completed_at IS NULL;
            """;
        cmd.Parameters.AddWithValue("$goal", goalId);
        cmd.Parameters.AddWithValue("$at", completedAt.ToUnixTimeSeconds());
        return cmd.ExecuteNonQuery() > 0;
    }

    public void DeleteGoal(long goalId)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using (var items = conn.CreateCommand())
        {
            items.Transaction = tx;
            items.CommandText = "DELETE FROM goal_items WHERE goal_id = $goal;";
            items.Parameters.AddWithValue("$goal", goalId);
            items.ExecuteNonQuery();
        }
        using (var goal = conn.CreateCommand())
        {
            goal.Transaction = tx;
            goal.CommandText = "DELETE FROM goals WHERE id = $goal;";
            goal.Parameters.AddWithValue("$goal", goalId);
            goal.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private static string GoalKindToStorage(GoalKind kind) => kind switch
    {
        GoalKind.CompleteGame => "complete-game",
        GoalKind.ScoreTarget => "score-target",
        GoalKind.FinishPinned => "finish-pinned",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown goal kind."),
    };

    private static GoalKind GoalKindFromStorage(string kind) => kind switch
    {
        "complete-game" => GoalKind.CompleteGame,
        "score-target" => GoalKind.ScoreTarget,
        "finish-pinned" => GoalKind.FinishPinned,
        _ => throw new InvalidOperationException($"Unknown stored goal kind '{kind}'."),
    };
}
