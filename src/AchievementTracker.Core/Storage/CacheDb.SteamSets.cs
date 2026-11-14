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

        tx.Commit();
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
