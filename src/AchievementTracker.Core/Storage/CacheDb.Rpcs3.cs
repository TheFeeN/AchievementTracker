using AchievementTracker.Core.Rpcs3;
using Microsoft.Data.Sqlite;

namespace AchievementTracker.Core.Storage;

// RPCS3 (schema v21, 0.55.13). Its own tables and its own methods: nothing here reads or writes a
// psn_* row, and nothing in the PlayStation half reads these (owner decision, 21 September 2026).
// account_id is the RPCS3 PROFILE folder ("00000001"); a set is keyed by its folder name.
//
// One rule differs from every other platform on purpose. Steam, Xbox and PlayStation merge their
// library counts MONOTONICALLY, because their source is an eventually-consistent service that
// can briefly report less than the truth. RPCS3's source is the files on this PC: they ARE the
// truth, and a set the owner deleted and started again really has gone back to zero. So a save
// overwrites. The unlock HISTORY is still insert-or-ignore, so a restart never rewrites when a
// trophy was first seen earned.
public sealed partial class CacheDb
{
    /// <summary>
    /// Stores one freshly read set in a single transaction: the library row, the definitions
    /// (replaced, so a trophy-set update that drops or renames a trophy is followed), the groups,
    /// the player state and the unlock history. Reports what is newly earned since the last save.
    /// The link columns (serial, game_name) and play time are never touched here.
    /// </summary>
    public Rpcs3SaveResult SaveRpcs3Set(string accountId, Rpcs3TrophySet set)
    {
        ArgumentNullException.ThrowIfNull(set);
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        bool firstSeen;
        using (var known = conn.CreateCommand())
        {
            known.Transaction = tx;
            known.CommandText = "SELECT COUNT(*) FROM rpcs3_games WHERE account_id = $account AND np_comm_id = $comm";
            known.Parameters.AddWithValue("$account", accountId);
            known.Parameters.AddWithValue("$comm", set.NpCommId);
            firstSeen = (long)known.ExecuteScalar()! == 0;
        }

        var previouslyEarned = new HashSet<int>();
        using (var earlier = conn.CreateCommand())
        {
            earlier.Transaction = tx;
            earlier.CommandText =
                "SELECT trophy_id FROM rpcs3_player_trophies WHERE account_id = $account AND np_comm_id = $comm AND earned = 1";
            earlier.Parameters.AddWithValue("$account", accountId);
            earlier.Parameters.AddWithValue("$comm", set.NpCommId);
            using var reader = earlier.ExecuteReader();
            while (reader.Read()) previouslyEarned.Add(reader.GetInt32(0));
        }

        var defined = Rpcs3TrophyCounts.Of(set.Defs);
        var earned = Rpcs3TrophyCounts.Of(set.Defs.Where(d => set.States.TryGetValue(d.TrophyId, out var s) && s.Earned));
        using (var game = conn.CreateCommand())
        {
            game.Transaction = tx;
            game.CommandText = """
                INSERT INTO rpcs3_games(account_id, np_comm_id, title_name, set_version, last_updated,
                                        e_bronze, e_silver, e_gold, e_platinum, d_bronze, d_silver, d_gold, d_platinum,
                                        last_synced, last_seen)
                VALUES ($account, $comm, $title, $version, $updated, $eb, $es, $eg, $ep, $db, $ds, $dg, $dp, $now, $now)
                ON CONFLICT(account_id, np_comm_id) DO UPDATE SET
                    title_name = excluded.title_name,
                    set_version = excluded.set_version,
                    last_updated = excluded.last_updated,
                    e_bronze = excluded.e_bronze, e_silver = excluded.e_silver,
                    e_gold = excluded.e_gold, e_platinum = excluded.e_platinum,
                    d_bronze = excluded.d_bronze, d_silver = excluded.d_silver,
                    d_gold = excluded.d_gold, d_platinum = excluded.d_platinum,
                    last_synced = excluded.last_synced;
                """;
            game.Parameters.AddWithValue("$account", accountId);
            game.Parameters.AddWithValue("$comm", set.NpCommId);
            game.Parameters.AddWithValue("$title", set.TitleName);
            game.Parameters.AddWithValue("$version", set.SetVersion);
            game.Parameters.AddWithValue("$updated", set.LastUpdated is { } updated ? updated.ToUnixTimeSeconds() : DBNull.Value);
            game.Parameters.AddWithValue("$eb", earned.Bronze);
            game.Parameters.AddWithValue("$es", earned.Silver);
            game.Parameters.AddWithValue("$eg", earned.Gold);
            game.Parameters.AddWithValue("$ep", earned.Platinum);
            game.Parameters.AddWithValue("$db", defined.Bronze);
            game.Parameters.AddWithValue("$ds", defined.Silver);
            game.Parameters.AddWithValue("$dg", defined.Gold);
            game.Parameters.AddWithValue("$dp", defined.Platinum);
            game.Parameters.AddWithValue("$now", now);
            game.ExecuteNonQuery();
        }

        // The content-change record (0.55.26): the files are the truth, so every save is
        // complete; the guard is only that the set was already stored (a first import is a
        // baseline, never a change). previouslyEarned was read above, before the delete.
        var changes = new List<Services.DetectedContentChange>();
        if (!firstSeen)
        {
            var priorTexts = ReadDefTexts(conn, tx,
                "SELECT CAST(trophy_id AS TEXT), name, detail FROM rpcs3_trophy_defs WHERE account_id = $account AND np_comm_id = $comm",
                ("$account", accountId), ("$comm", set.NpCommId));
            var currentTexts = new Dictionary<string, Services.ContentItemText>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in set.Defs)
                currentTexts[d.TrophyId.ToString(System.Globalization.CultureInfo.InvariantCulture)] = new Services.ContentItemText(d.Name, d.Detail);
            var earnedKeys = new HashSet<string>(
                previouslyEarned.Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                StringComparer.OrdinalIgnoreCase);
            changes.AddRange(Services.ContentChangeDetector.Diff(priorTexts, currentTexts, earnedKeys));
        }

        foreach (var table in (string[])["rpcs3_trophy_defs", "rpcs3_trophy_groups", "rpcs3_player_trophies"])
            DeleteRpcs3Rows(conn, tx, table, accountId, set.NpCommId);

        using (var def = conn.CreateCommand())
        {
            def.Transaction = tx;
            def.CommandText = """
                INSERT OR IGNORE INTO rpcs3_trophy_defs(account_id, np_comm_id, trophy_id, type, name, detail, hidden, group_id)
                VALUES ($account, $comm, $id, $type, $name, $detail, $hidden, $group)
                """;
            def.Parameters.AddWithValue("$account", accountId);
            def.Parameters.AddWithValue("$comm", set.NpCommId);
            var pId = def.Parameters.Add("$id", SqliteType.Integer);
            var pType = def.Parameters.Add("$type", SqliteType.Text);
            var pName = def.Parameters.Add("$name", SqliteType.Text);
            var pDetail = def.Parameters.Add("$detail", SqliteType.Text);
            var pHidden = def.Parameters.Add("$hidden", SqliteType.Integer);
            var pGroup = def.Parameters.Add("$group", SqliteType.Text);
            foreach (var d in set.Defs)
            {
                pId.Value = d.TrophyId;
                pType.Value = d.Type;
                pName.Value = d.Name;
                pDetail.Value = d.Detail;
                pHidden.Value = d.Hidden ? 1 : 0;
                pGroup.Value = (object?)d.GroupId ?? DBNull.Value;
                def.ExecuteNonQuery();
            }
        }

        using (var group = conn.CreateCommand())
        {
            group.Transaction = tx;
            group.CommandText =
                "INSERT OR REPLACE INTO rpcs3_trophy_groups(account_id, np_comm_id, group_id, name) VALUES ($account, $comm, $id, $name)";
            group.Parameters.AddWithValue("$account", accountId);
            group.Parameters.AddWithValue("$comm", set.NpCommId);
            var pId = group.Parameters.Add("$id", SqliteType.Text);
            var pName = group.Parameters.Add("$name", SqliteType.Text);
            foreach (var g in set.Groups)
            {
                pId.Value = g.GroupId;
                pName.Value = g.Name;
                group.ExecuteNonQuery();
            }
        }

        var newlyEarned = new List<Rpcs3TrophyState>();
        using (var state = conn.CreateCommand())
        using (var history = conn.CreateCommand())
        using (var unpin = conn.CreateCommand())
        {
            state.Transaction = tx;
            state.CommandText = """
                INSERT INTO rpcs3_player_trophies(account_id, np_comm_id, trophy_id, earned, earned_at)
                VALUES ($account, $comm, $id, $earned, $at)
                """;
            state.Parameters.AddWithValue("$account", accountId);
            state.Parameters.AddWithValue("$comm", set.NpCommId);
            var pId = state.Parameters.Add("$id", SqliteType.Integer);
            var pEarned = state.Parameters.Add("$earned", SqliteType.Integer);
            var pAt = state.Parameters.Add("$at", SqliteType.Integer);

            history.Transaction = tx;
            history.CommandText = """
                INSERT OR IGNORE INTO rpcs3_unlock_history(account_id, np_comm_id, trophy_id, earned_at, detected_at)
                VALUES ($account, $comm, $id, $at, $now)
                """;
            history.Parameters.AddWithValue("$account", accountId);
            history.Parameters.AddWithValue("$comm", set.NpCommId);
            history.Parameters.AddWithValue("$now", now);
            var hId = history.Parameters.Add("$id", SqliteType.Integer);
            var hAt = history.Parameters.Add("$at", SqliteType.Integer);

            // Auto-unpin on unlock, as on every other platform.
            unpin.Transaction = tx;
            unpin.CommandText =
                "DELETE FROM rpcs3_pinned_trophies WHERE account_id = $account AND np_comm_id = $comm AND trophy_id = $id";
            unpin.Parameters.AddWithValue("$account", accountId);
            unpin.Parameters.AddWithValue("$comm", set.NpCommId);
            var uId = unpin.Parameters.Add("$id", SqliteType.Integer);

            foreach (var s in set.States.Values.OrderBy(s => s.TrophyId))
            {
                pId.Value = s.TrophyId;
                pEarned.Value = s.Earned ? 1 : 0;
                pAt.Value = s.EarnedAt is { } at ? at.ToUnixTimeSeconds() : DBNull.Value;
                state.ExecuteNonQuery();
                if (!s.Earned) continue;

                var isNew = !firstSeen && !previouslyEarned.Contains(s.TrophyId);
                if (isNew) newlyEarned.Add(s);
                // A dated unlock always reaches the history (the first import back-fills the
                // feed and the calendar). An undated one is recorded only when it was just
                // DETECTED, stamped with that moment; on a first import its moment is unknown.
                if (s.EarnedAt is { } earnedAt) hAt.Value = earnedAt.ToUnixTimeSeconds();
                else if (isNew) hAt.Value = now;
                else continue;
                hId.Value = s.TrophyId;
                history.ExecuteNonQuery();
                uId.Value = s.TrophyId;
                unpin.ExecuteNonQuery();
            }
        }

        var recorded = RecordContentChanges(conn, tx, "RPCS3", accountId, set.NpCommId, changes);
        tx.Commit();
        if (recorded > 0) ContentChangesRecorded?.Invoke("RPCS3", set.NpCommId, recorded);
        return new Rpcs3SaveResult(firstSeen, newlyEarned);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100", Justification =
        "The table name is one of three private compile-time constants; SQLite cannot parameterize identifiers.")]
    private static void DeleteRpcs3Rows(
        SqliteConnection conn, SqliteTransaction tx, string table, string accountId, string npCommId)
    {
        using var delete = conn.CreateCommand();
        delete.Transaction = tx;
        delete.CommandText = $"DELETE FROM {table} WHERE account_id = $account AND np_comm_id = $comm";
        delete.Parameters.AddWithValue("$account", accountId);
        delete.Parameters.AddWithValue("$comm", npCommId);
        delete.ExecuteNonQuery();
    }

    /// <summary>The library, most recently active first: played, else last earned in.</summary>
    public IReadOnlyList<Rpcs3Game> GetRpcs3Games(string accountId)
    {
        var games = new List<Rpcs3Game>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT np_comm_id, title_name, serial, game_name, set_version, last_updated,
                   e_bronze, e_silver, e_gold, e_platinum, d_bronze, d_silver, d_gold, d_platinum,
                   playtime_minutes, last_played
            FROM rpcs3_games WHERE account_id = $account
            ORDER BY MAX(COALESCE(last_played, 0), COALESCE(last_updated, 0)) DESC, np_comm_id
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            games.Add(new Rpcs3Game(
                reader.GetString(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetString(4),
                reader.IsDBNull(5) ? null : DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(5)),
                new Rpcs3TrophyCounts(reader.GetInt32(6), reader.GetInt32(7), reader.GetInt32(8), reader.GetInt32(9)),
                new Rpcs3TrophyCounts(reader.GetInt32(10), reader.GetInt32(11), reader.GetInt32(12), reader.GetInt32(13)),
                reader.IsDBNull(14) ? null : reader.GetInt32(14),
                reader.IsDBNull(15) ? null : DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(15))));
        }
        return games;
    }

    /// <summary>A stored set, definitions in the order they were saved (the game's own). Null when unknown.</summary>
    public Rpcs3StoredSet? TryLoadRpcs3Set(string accountId, string npCommId)
    {
        using var conn = Open();
        var defs = new List<Rpcs3TrophyDef>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT trophy_id, type, name, detail, hidden, group_id FROM rpcs3_trophy_defs
                WHERE account_id = $account AND np_comm_id = $comm ORDER BY rowid
                """;
            cmd.Parameters.AddWithValue("$account", accountId);
            cmd.Parameters.AddWithValue("$comm", npCommId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                defs.Add(new Rpcs3TrophyDef(
                    reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                    reader.GetInt32(4) != 0, reader.IsDBNull(5) ? null : reader.GetString(5)));
            }
        }
        if (defs.Count == 0) return null;

        var groups = new Dictionary<string, Rpcs3TrophyGroup>(StringComparer.Ordinal);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT group_id, name FROM rpcs3_trophy_groups WHERE account_id = $account AND np_comm_id = $comm";
            cmd.Parameters.AddWithValue("$account", accountId);
            cmd.Parameters.AddWithValue("$comm", npCommId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) groups[reader.GetString(0)] = new Rpcs3TrophyGroup(reader.GetString(0), reader.GetString(1));
        }

        var states = new Dictionary<int, Rpcs3TrophyState>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT trophy_id, earned, earned_at FROM rpcs3_player_trophies WHERE account_id = $account AND np_comm_id = $comm";
            cmd.Parameters.AddWithValue("$account", accountId);
            cmd.Parameters.AddWithValue("$comm", npCommId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                states[reader.GetInt32(0)] = new Rpcs3TrophyState(
                    reader.GetInt32(0), reader.GetInt32(1) != 0,
                    reader.IsDBNull(2) ? null : DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(2)));
            }
        }
        return new Rpcs3StoredSet(defs, groups, states);
    }

    /// <summary>
    /// Links a trophy set to its disc: the serial and the game's proper name, learned while the
    /// game runs. Persisted because RPCS3's log, the only place the link is ever written, is
    /// wiped at every RPCS3 start. False when the set is not in the cache or nothing changed.
    /// </summary>
    public bool LinkRpcs3Game(string accountId, string npCommId, string serial, string gameName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);
        ArgumentException.ThrowIfNullOrWhiteSpace(gameName);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE rpcs3_games SET serial = $serial, game_name = $name
            WHERE account_id = $account AND np_comm_id = $comm
              AND (serial IS NOT $serial OR game_name IS NOT $name)
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$comm", npCommId);
        cmd.Parameters.AddWithValue("$serial", serial);
        cmd.Parameters.AddWithValue("$name", gameName);
        return cmd.ExecuteNonQuery() > 0;
    }

    /// <summary>
    /// RPCS3's play record onto every LINKED row with that serial (0.55.19; several sets can
    /// share one disc, so one record can land on more than one row). An unlinked set has no
    /// serial and takes nothing. Rows on which nothing changed are left alone; returns how many
    /// changed, so the watcher announces only real movement.
    /// </summary>
    public int ApplyRpcs3Playtime(string accountId, IEnumerable<Rpcs3PlayRecord> records)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        var changed = 0;
        foreach (var record in records)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE rpcs3_games SET playtime_minutes = $minutes, last_played = $last
                WHERE account_id = $account AND serial = $serial
                  AND (playtime_minutes IS NOT $minutes OR last_played IS NOT $last)
                """;
            cmd.Parameters.AddWithValue("$account", accountId);
            cmd.Parameters.AddWithValue("$serial", record.Serial);
            cmd.Parameters.AddWithValue("$minutes", record.Minutes);
            cmd.Parameters.AddWithValue("$last", record.LastPlayed is { } at ? at.ToUnixTimeSeconds() : DBNull.Value);
            changed += cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return changed;
    }

    /// <summary>
    /// The set's platinum, for the cards (0.55.20): which trophy it is (so the tab's folder can
    /// supply its icon), whether it is earned, and when. Null when the set defines none.
    /// MAX over the earned state, as the PlayStation lookup does, so a duplicate definition row
    /// cannot make an earned platinum read as unearned.
    /// </summary>
    public (int TrophyId, bool Earned, DateTimeOffset? EarnedAt)? GetRpcs3Platinum(string? accountId, string npCommId)
    {
        if (string.IsNullOrEmpty(accountId) || string.IsNullOrEmpty(npCommId)) return null;
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT MIN(d.trophy_id), MAX(IFNULL(p.earned, 0)), MAX(NULLIF(IFNULL(p.earned_at, 0), 0))
            FROM rpcs3_trophy_defs d
            LEFT JOIN rpcs3_player_trophies p
              ON p.account_id = d.account_id AND p.np_comm_id = d.np_comm_id AND p.trophy_id = d.trophy_id
            WHERE d.account_id = $account AND d.np_comm_id = $comm AND d.type = 'platinum'
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$comm", npCommId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read() || reader.IsDBNull(0)) return null;
        return (reader.GetInt32(0), reader.GetInt64(1) > 0,
            reader.IsDBNull(2) ? null : DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(2)));
    }

    /// <summary>Forgets a link (the manual "this is the wrong game" route). Play time goes with it.</summary>
    public bool UnlinkRpcs3Game(string accountId, string npCommId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE rpcs3_games SET serial = NULL, game_name = NULL, playtime_minutes = NULL, last_played = NULL
            WHERE account_id = $account AND np_comm_id = $comm AND serial IS NOT NULL
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$comm", npCommId);
        return cmd.ExecuteNonQuery() > 0;
    }

    public void SetRpcs3Pinned(string accountId, string npCommId, int trophyId, bool pinned)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = pinned
            ? "INSERT OR IGNORE INTO rpcs3_pinned_trophies(account_id, np_comm_id, trophy_id) VALUES ($account, $comm, $id)"
            : "DELETE FROM rpcs3_pinned_trophies WHERE account_id = $account AND np_comm_id = $comm AND trophy_id = $id";
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$comm", npCommId);
        cmd.Parameters.AddWithValue("$id", trophyId);
        cmd.ExecuteNonQuery();
    }

    public IReadOnlySet<int> GetRpcs3Pins(string accountId, string npCommId)
    {
        var pins = new HashSet<int>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT trophy_id FROM rpcs3_pinned_trophies WHERE account_id = $account AND np_comm_id = $comm";
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$comm", npCommId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) pins.Add(reader.GetInt32(0));
        return pins;
    }

    public void SetRpcs3Flag(string accountId, string npCommId, int trophyId, string flag, bool set) =>
        SetFlagCore("rpcs3_trophy_flags", "np_comm_id", "trophy_id", accountId, npCommId, trophyId, flag, set);

    public IReadOnlyDictionary<int, IReadOnlySet<string>> GetRpcs3Flags(string accountId, string npCommId)
    {
        var flags = new Dictionary<int, HashSet<string>>();
        foreach (var (key, flag) in GetFlagsCore("rpcs3_trophy_flags", "np_comm_id", "trophy_id", accountId, npCommId))
            Accumulate(flags, (int)(long)key, flag);
        return Freeze(flags);
    }

    /// <summary>Per-set count of LOCKED trophies flagged unobtainable, for the game row's courtesy suffix.</summary>
    public IReadOnlyDictionary<string, int> GetRpcs3UnobtainableLockedCounts(string accountId)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT f.np_comm_id, COUNT(*) FROM rpcs3_trophy_flags f
            LEFT JOIN rpcs3_player_trophies p
              ON p.account_id = f.account_id AND p.np_comm_id = f.np_comm_id
             AND p.trophy_id = f.trophy_id
            WHERE f.account_id = $account AND f.flag = $flag
              AND COALESCE(p.earned, 0) = 0
            GROUP BY f.np_comm_id;
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$flag", Models.AchievementFlags.Unobtainable);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) counts[reader.GetString(0)] = reader.GetInt32(1);
        return counts;
    }

    /// <summary>
    /// A complete scan's set ids: a set whose folder has gone is marked inactive, never deleted,
    /// and comes back if the folder does. An empty scan is refused, as on every platform: a
    /// folder that is briefly unreadable must not retire the whole library.
    /// </summary>
    public void MarkRpcs3LibraryMembership(string accountId, IEnumerable<string> presentNpCommIds) =>
        MarkLibraryMembership("rpcs3_games", "np_comm_id", SqliteType.Text, accountId,
            presentNpCommIds.Select(id => (object)id));

    public IReadOnlySet<string> GetInactiveRpcs3Ids(string accountId)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in GetInactiveIds("rpcs3_games", "np_comm_id", accountId))
            ids.Add((string)value);
        return ids;
    }
}
