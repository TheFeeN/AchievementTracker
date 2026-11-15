using AchievementTracker.Core.Steam;
using Microsoft.Data.Sqlite;

namespace AchievementTracker.Core.Storage;

/// <summary>
/// Storage for Steam's achievement sets (schema v24, 0.55.102): when a game's keyless schema
/// was last read, its sets, and each achievement's set and archived flag. Replaced whole on
/// every save: Valve's developers can move an achievement between sets, archive it or rename
/// a set, so the newest answer wins and nothing is merged.
/// </summary>
public sealed partial class CacheDb
{
    public void SaveSteamSets(string accountId, uint appId, SteamSetSchema schema, DateTimeOffset fetchedAt)
    {
        ArgumentException.ThrowIfNullOrEmpty(accountId);
        ArgumentNullException.ThrowIfNull(schema);

        using var conn = Open();
        using var tx = conn.BeginTransaction();

        using (var stamp = conn.CreateCommand())
        {
            stamp.Transaction = tx;
            stamp.CommandText = """
                INSERT INTO steam_set_fetches(account_id, app_id, fetched_at, has_named_sets)
                VALUES ($account, $app, $at, $named)
                ON CONFLICT(account_id, app_id) DO UPDATE SET
                    fetched_at = excluded.fetched_at,
                    has_named_sets = excluded.has_named_sets
                """;
            stamp.Parameters.AddWithValue("$account", accountId);
            stamp.Parameters.AddWithValue("$app", (long)appId);
            stamp.Parameters.AddWithValue("$at", fetchedAt.ToUnixTimeSeconds());
            stamp.Parameters.AddWithValue("$named", schema.HasNamedSets ? 1 : 0);
            stamp.ExecuteNonQuery();
        }

        foreach (var table in new[] { "steam_achievement_set_members", "steam_achievement_sets" })
        {
            using var del = conn.CreateCommand();
            del.Transaction = tx;
            del.CommandText = $"DELETE FROM {table} WHERE account_id = $account AND app_id = $app";
            del.Parameters.AddWithValue("$account", accountId);
            del.Parameters.AddWithValue("$app", (long)appId);
            del.ExecuteNonQuery();
        }

        using (var set = conn.CreateCommand())
        {
            set.Transaction = tx;
            set.CommandText = """
                INSERT OR REPLACE INTO steam_achievement_sets(account_id, app_id, group_id, name, dlc_app_id, ordinal, archived, total, needed)
                VALUES ($account, $app, $group, $name, $dlc, $ordinal, $archived, $total, $needed)
                """;
            set.Parameters.AddWithValue("$account", accountId);
            set.Parameters.AddWithValue("$app", (long)appId);
            var group = set.Parameters.Add("$group", SqliteType.Integer);
            var name = set.Parameters.Add("$name", SqliteType.Text);
            var dlc = set.Parameters.Add("$dlc", SqliteType.Integer);
            var ordinal = set.Parameters.Add("$ordinal", SqliteType.Integer);
            var archived = set.Parameters.Add("$archived", SqliteType.Integer);
            var total = set.Parameters.Add("$total", SqliteType.Integer);
            var needed = set.Parameters.Add("$needed", SqliteType.Integer);
            foreach (var s in schema.Sets)
            {
                group.Value = s.GroupId;
                name.Value = s.Name;
                dlc.Value = (long)s.DlcAppId;
                ordinal.Value = s.Order;
                archived.Value = s.Archived ? 1 : 0;
                total.Value = s.Total;
                needed.Value = s.Needed;
                set.ExecuteNonQuery();
            }
        }

        using (var member = conn.CreateCommand())
        {
            member.Transaction = tx;
            member.CommandText = """
                INSERT OR REPLACE INTO steam_achievement_set_members(account_id, app_id, api_name, group_id, archived)
                VALUES ($account, $app, $api, $group, $archived)
                """;
            member.Parameters.AddWithValue("$account", accountId);
            member.Parameters.AddWithValue("$app", (long)appId);
            var api = member.Parameters.Add("$api", SqliteType.Text);
            var group = member.Parameters.Add("$group", SqliteType.Integer);
            var archived = member.Parameters.Add("$archived", SqliteType.Integer);
            foreach (var (apiName, membership) in schema.Members)
            {
                api.Value = apiName;
                group.Value = membership.GroupId;
                archived.Value = membership.Archived ? 1 : 0;
                member.ExecuteNonQuery();
            }
        }

        RecountSteamGame(conn, tx, accountId, appId);
        tx.Commit();
    }

    /// <summary>
    /// Stores the community page's per-set verdict for the player (0.55.104), replaced whole,
    /// then recounts. An empty list is a real answer (no set listed = none achievable beyond
    /// the base set), so only a null page read skips this.
    /// </summary>
    public void SaveSteamSetProgress(
        string accountId, uint appId, IReadOnlyList<SteamSetProgress> progress, DateTimeOffset fetchedAt)
    {
        ArgumentException.ThrowIfNullOrEmpty(accountId);
        ArgumentNullException.ThrowIfNull(progress);
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM steam_set_progress WHERE account_id = $account AND app_id = $app";
            del.Parameters.AddWithValue("$account", accountId);
            del.Parameters.AddWithValue("$app", (long)appId);
            del.ExecuteNonQuery();
        }
        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT OR REPLACE INTO steam_set_progress(account_id, app_id, group_id, achievable, completed, is_complete, fetched_at)
                VALUES ($account, $app, $group, $achievable, $completed, $complete, $at)
                """;
            ins.Parameters.AddWithValue("$account", accountId);
            ins.Parameters.AddWithValue("$app", (long)appId);
            ins.Parameters.AddWithValue("$at", fetchedAt.ToUnixTimeSeconds());
            var group = ins.Parameters.Add("$group", SqliteType.Integer);
            var achievable = ins.Parameters.Add("$achievable", SqliteType.Integer);
            var completed = ins.Parameters.Add("$completed", SqliteType.Integer);
            var complete = ins.Parameters.Add("$complete", SqliteType.Integer);
            // A page that lists no sets at all still says the base set exists: record it achievable
            // so "progress known" can never make the base set uncounted.
            foreach (var p in progress.Any(p => p.GroupId == 0)
                         ? progress
                         : [.. progress, new SteamSetProgress(0, true, 0, false)])
            {
                group.Value = p.GroupId;
                achievable.Value = p.Achievable || p.GroupId == 0 ? 1 : 0;
                completed.Value = p.Completed;
                complete.Value = p.IsComplete ? 1 : 0;
                ins.ExecuteNonQuery();
            }
        }
        RecountSteamGame(conn, tx, accountId, appId);
        tx.Commit();
    }

    /// <summary>The page's per-set verdict as stored, or empty when none was read.</summary>
    public IReadOnlyList<SteamSetProgress> GetSteamSetProgress(string? accountId, uint appId)
    {
        var result = new List<SteamSetProgress>();
        if (string.IsNullOrEmpty(accountId)) return result;
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT group_id, achievable, completed, is_complete FROM steam_set_progress
            WHERE account_id = $account AND app_id = $app ORDER BY group_id
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$app", (long)appId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            result.Add(new SteamSetProgress((int)reader.GetInt64(0), reader.GetInt64(1) != 0,
                (int)reader.GetInt64(2), reader.GetInt64(3) != 0));
        return result;
    }

    /// <summary>
    /// "Counts follow Steam" (0.55.104, docs/STEAM-SETS-COUNTING-PLAN.md, owner decisions
    /// 14 November 2026): recomputes and ASSIGNS the game's derived pair <c>counted_total</c> /
    /// <c>counted_unlocked</c> from stored rows only. A counted achievement is one the keyless
    /// sets list that is not archived, in a set that is not archived, and in a set the player can
    /// earn: the base set always; another set when the page's verdict says achievable, or when
    /// no verdict was ever read (a private profile or local mode, where DLC sets keep counting).
    /// Both stay NULL (every reader then shows the raw pair) when the game has no stored sets,
    /// no player rows, an unknown unlocked count, or nothing at all would count.
    /// The raw <c>ach_*</c> pair is never touched: it stays monotonic, as every guard expects.
    /// </summary>
    /// <summary>
    /// THE counting rule, shared by <see cref="RecountSteamGame"/> and
    /// <see cref="GetSteamCountedApiNames"/> so the two can never disagree: a member (alias
    /// <c>m</c>) counts when it is not archived, its set is not archived, and its set is the base
    /// set, or no page verdict was ever read for the game, or the verdict says achievable. A set
    /// absent from a read verdict is NOT achievable (Call of Duty, 14 November 2026).
    /// </summary>
    private const string CountedMemberFilter = """
         m.archived = 0
          AND NOT EXISTS (SELECT 1 FROM steam_achievement_sets s
                          WHERE s.account_id = m.account_id AND s.app_id = m.app_id
                            AND s.group_id = m.group_id AND s.archived = 1)
          AND (m.group_id = 0
               OR NOT EXISTS (SELECT 1 FROM steam_set_progress g0
                              WHERE g0.account_id = m.account_id AND g0.app_id = m.app_id)
               OR EXISTS (SELECT 1 FROM steam_set_progress g
                          WHERE g.account_id = m.account_id AND g.app_id = m.app_id
                            AND g.group_id = m.group_id AND g.achievable = 1))
        """;

    internal static void RecountSteamGame(SqliteConnection conn, SqliteTransaction? tx, string accountId, uint appId)
    {
        long? total = null, unlocked = null;
        using (var probe = conn.CreateCommand())
        {
            probe.CommandText = """
                SELECT
                  (SELECT ach_unlocked IS NOT NULL FROM steam_games_v2 WHERE account_id = $account AND app_id = $app),
                  EXISTS (SELECT 1 FROM steam_achievement_set_members WHERE account_id = $account AND app_id = $app),
                  EXISTS (SELECT 1 FROM steam_player_achievements_v2 WHERE account_id = $account AND app_id = $app)
                """;
            probe.Parameters.AddWithValue("$account", accountId);
            probe.Parameters.AddWithValue("$app", (long)appId);
            using var reader = probe.ExecuteReader();
            if (!reader.Read() || reader.IsDBNull(0)) return; // no library row
            var unlockedKnown = reader.GetInt64(0) != 0;
            var hasSets = reader.GetInt64(1) != 0;
            var hasPlayer = reader.GetInt64(2) != 0;
            reader.Close();

            if (unlockedKnown && hasSets && hasPlayer)
            {
                using var count = conn.CreateCommand();
                count.CommandText = """
                    SELECT COUNT(*), IFNULL(SUM(CASE WHEN p.unlocked = 1 THEN 1 ELSE 0 END), 0)
                    FROM steam_achievement_set_members m
                    LEFT JOIN steam_player_achievements_v2 p
                      ON p.account_id = m.account_id AND p.app_id = m.app_id AND m.api_name = p.api_name
                    WHERE m.account_id = $account AND m.app_id = $app AND
                    """ + CountedMemberFilter;
                count.Parameters.AddWithValue("$account", accountId);
                count.Parameters.AddWithValue("$app", (long)appId);
                using var counted = count.ExecuteReader();
                if (counted.Read() && counted.GetInt64(0) > 0)
                {
                    total = counted.GetInt64(0);
                    unlocked = counted.GetInt64(1);
                }
            }
        }

        using var update = conn.CreateCommand();
        update.CommandText = """
            UPDATE steam_games_v2 SET counted_total = $total, counted_unlocked = $unlocked
            WHERE account_id = $account AND app_id = $app
            """;
        update.Parameters.AddWithValue("$account", accountId);
        update.Parameters.AddWithValue("$app", (long)appId);
        update.Parameters.AddWithValue("$total", (object?)total ?? DBNull.Value);
        update.Parameters.AddWithValue("$unlocked", (object?)unlocked ?? DBNull.Value);
        update.ExecuteNonQuery();
    }

    /// <summary>One game's stored counted pair (0.55.104); both null when there is none.</summary>
    public (int? Unlocked, int? Total) GetSteamCountedPair(string? accountId, uint appId)
    {
        if (string.IsNullOrEmpty(accountId)) return (null, null);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT counted_unlocked, counted_total FROM steam_games_v2
            WHERE account_id = $account AND app_id = $app
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$app", (long)appId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read() || reader.IsDBNull(0) || reader.IsDBNull(1)) return (null, null);
        return (reader.GetInt32(0), reader.GetInt32(1));
    }

    /// <summary>
    /// The API names Steam counts for a game (0.55.104): not archived, not in an archived set, in
    /// a set the player can earn (the same rule as <see cref="RecountSteamGame"/>). Null when the
    /// game has no stored sets, so callers keep their whole-list rule.
    /// </summary>
    public IReadOnlySet<string>? GetSteamCountedApiNames(string? accountId, uint appId) =>
        GetSteamCountedSetMembers(accountId, appId) is { } members
            ? new HashSet<string>(members.Keys, StringComparer.OrdinalIgnoreCase)
            : null;

    /// <summary>
    /// The counted members (the <see cref="CountedMemberFilter"/> rule) with each one's set
    /// (0.55.106, for the SET COMPLETE toast). Null when nothing counts or no sets were read.
    /// </summary>
    public IReadOnlyDictionary<string, int>? GetSteamCountedSetMembers(string? accountId, uint appId)
    {
        if (string.IsNullOrEmpty(accountId)) return null;
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT m.api_name, m.group_id FROM steam_achievement_set_members m
            WHERE m.account_id = $account AND m.app_id = $app AND
            """ + CountedMemberFilter;
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$app", (long)appId);
        var members = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) members[reader.GetString(0)] = (int)reader.GetInt64(1);
        return members.Count == 0 ? null : members;
    }

    /// <summary>
    /// The base-set row mark's rule (0.55.106, owner pick A, 15 November 2026: a green star like
    /// Xbox Mythic): Steam's own verdict says the base set is complete, and the base set has at
    /// least one achievement that is not archived (Call of Duty's base set is empty, and an empty
    /// set is never "complete" here). Steam owns the verdict, the Mythic rule; only a page read
    /// stores it, so a game with no named sets never has one. Alias <c>g</c> = steam_games_v2.
    /// </summary>
    internal const string BaseSetCompleteSql = """
        (EXISTS (SELECT 1 FROM steam_set_progress sp
                 WHERE sp.account_id = g.account_id AND sp.app_id = g.app_id
                   AND sp.group_id = 0 AND sp.is_complete = 1)
         AND EXISTS (SELECT 1 FROM steam_achievement_set_members bm
                     WHERE bm.account_id = g.account_id AND bm.app_id = g.app_id
                       AND bm.group_id = 0 AND bm.archived = 0))
        """;

    /// <summary>Whether the game's base set is complete by Steam's verdict (see <see cref="BaseSetCompleteSql"/>).</summary>
    public bool IsSteamBaseSetComplete(string? accountId, uint appId)
    {
        if (string.IsNullOrEmpty(accountId)) return false;
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT " + BaseSetCompleteSql +
            " FROM steam_games_v2 g WHERE g.account_id = $account AND g.app_id = $app";
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$app", (long)appId);
        return cmd.ExecuteScalar() is long value && value != 0;
    }

    /// <summary>
    /// The Steam games the launch-time set check reads (0.55.104, owner decision: "launch check +
    /// first open"): every game with achievements whose sets were never read, or that was
    /// played after they were last read. Newest played first.
    /// </summary>
    public IReadOnlyList<uint> GetSteamSetCheckCandidates(string? accountId)
    {
        var apps = new List<uint>();
        if (string.IsNullOrEmpty(accountId)) return apps;
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT g.app_id
            FROM steam_games_v2 g
            LEFT JOIN steam_set_fetches f ON f.account_id = g.account_id AND f.app_id = g.app_id
            WHERE g.account_id = $account AND IFNULL(g.ach_total, 0) > 0
              AND (f.fetched_at IS NULL
                   OR (g.last_played IS NOT NULL AND g.last_played > f.fetched_at))
            ORDER BY g.last_played IS NULL, g.last_played DESC, g.app_id
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) apps.Add((uint)reader.GetInt64(0));
        return apps;
    }

    /// <summary>When the game's sets were last read, or null when never.</summary>
    public DateTimeOffset? GetSteamSetsFetchedAt(string? accountId, uint appId)
    {
        if (string.IsNullOrEmpty(accountId)) return null;
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT fetched_at FROM steam_set_fetches WHERE account_id = $account AND app_id = $app";
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$app", (long)appId);
        return cmd.ExecuteScalar() is long at ? DateTimeOffset.FromUnixTimeSeconds(at) : null;
    }

    /// <summary>The stored sets for a game, or null when none were ever read.</summary>
    public SteamSetSchema? GetSteamSets(string? accountId, uint appId)
    {
        if (string.IsNullOrEmpty(accountId)) return null;
        using var conn = Open();

        var sets = new List<SteamAchievementSet>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT group_id, name, dlc_app_id, ordinal, archived, total, needed
                FROM steam_achievement_sets WHERE account_id = $account AND app_id = $app
                ORDER BY ordinal, group_id
                """;
            cmd.Parameters.AddWithValue("$account", accountId);
            cmd.Parameters.AddWithValue("$app", (long)appId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                sets.Add(new SteamAchievementSet(
                    (int)reader.GetInt64(0), reader.GetString(1), (uint)Math.Max(0, reader.GetInt64(2)),
                    (int)reader.GetInt64(3), reader.GetInt64(4) != 0,
                    (int)reader.GetInt64(5), (int)reader.GetInt64(6)));
            }
        }

        var members = new Dictionary<string, SteamSetMembership>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT api_name, group_id, archived FROM steam_achievement_set_members
                WHERE account_id = $account AND app_id = $app
                """;
            cmd.Parameters.AddWithValue("$account", accountId);
            cmd.Parameters.AddWithValue("$app", (long)appId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                members[reader.GetString(0)] = new SteamSetMembership((int)reader.GetInt64(1), reader.GetInt64(2) != 0);
        }
        return members.Count == 0 ? null : new SteamSetSchema(sets, members);
    }
}
