using AchievementTracker.Core.Services;
using Microsoft.Data.Sqlite;

namespace AchievementTracker.Core.Storage;

/// <summary>
/// The content-change record (schema v22, 0.55.26): what each platform's definition save found
/// renamed, re-described, removed or added since the cache last held the game. The four save
/// paths read the prior texts BEFORE their complete-save delete, diff after their inserts, and
/// hand the result here inside the same transaction. Display-only by the DLC-separation rule:
/// nothing here feeds completion, freshness or fetch decisions.
/// </summary>
public sealed partial class CacheDb
{
    /// <summary>Raised AFTER a commit that stored changes: (platform, game key, how many).</summary>
    public event Action<string, string, int>? ContentChangesRecorded;

    /// <summary>Every stored change for one game, newest first (ties by id, newest first).</summary>
    public IReadOnlyList<ContentChange> GetContentChanges(string platform, string? accountId, string gameKey)
    {
        var results = new List<ContentChange>();
        if (string.IsNullOrEmpty(accountId)) return results;
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, kind, item_key, item_name, old_value, new_value, observed_at, seen
            FROM content_changes
            WHERE platform = $platform AND account_id = $account AND game_key = $game
            ORDER BY observed_at DESC, id DESC
            """;
        cmd.Parameters.AddWithValue("$platform", platform);
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$game", gameKey);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            results.Add(new ContentChange(
                reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(6)),
                reader.GetInt64(7) != 0));
        }
        return results;
    }

    /// <summary>Marks one game's changes seen; true when any row changed.</summary>
    public bool MarkContentChangesSeen(string platform, string? accountId, string gameKey)
    {
        if (string.IsNullOrEmpty(accountId)) return false;
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE content_changes SET seen = 1
            WHERE platform = $platform AND account_id = $account AND game_key = $game AND seen = 0
            """;
        cmd.Parameters.AddWithValue("$platform", platform);
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$game", gameKey);
        return cmd.ExecuteNonQuery() > 0;
    }

    /// <summary>Prior texts keyed by item, from one platform's definition table, read inside the save's transaction.</summary>
    private static Dictionary<string, ContentItemText> ReadDefTexts(
        SqliteConnection conn, SqliteTransaction tx, string sql, params (string Name, object Value)[] parameters)
    {
        var map = new Dictionary<string, ContentItemText>(StringComparer.OrdinalIgnoreCase);
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            map[reader.GetString(0)] = new ContentItemText(
                reader.IsDBNull(1) ? "" : reader.GetString(1),
                reader.IsDBNull(2) ? "" : reader.GetString(2));
        }
        return map;
    }

    /// <summary>The keys the owner had earned, read inside the save's transaction before the state is rewritten.</summary>
    private static HashSet<string> ReadEarnedKeys(
        SqliteConnection conn, SqliteTransaction tx, string sql, params (string Name, object Value)[] parameters)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) keys.Add(reader.GetString(0));
        return keys;
    }

    /// <summary>
    /// Stores the diff inside the caller's transaction, all rows stamped with one moment (the
    /// popup groups additions by it), and prunes the game to the newest
    /// <see cref="ContentChangeText.KeptPerGame"/>. Returns how many were stored; the caller
    /// raises <see cref="ContentChangesRecorded"/> after its commit.
    /// </summary>
    private static int RecordContentChanges(
        SqliteConnection conn, SqliteTransaction tx, string platform, string accountId, string gameKey,
        IReadOnlyList<DetectedContentChange> changes)
    {
        if (changes.Count == 0) return 0;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO content_changes(platform, account_id, game_key, item_key, item_name, kind, old_value, new_value, observed_at, seen)
                VALUES ($platform, $account, $game, $item, $name, $kind, $old, $new, $now, 0)
                """;
            cmd.Parameters.AddWithValue("$platform", platform);
            cmd.Parameters.AddWithValue("$account", accountId);
            cmd.Parameters.AddWithValue("$game", gameKey);
            cmd.Parameters.AddWithValue("$now", now);
            var pItem = cmd.Parameters.Add("$item", SqliteType.Text);
            var pName = cmd.Parameters.Add("$name", SqliteType.Text);
            var pKind = cmd.Parameters.Add("$kind", SqliteType.Text);
            var pOld = cmd.Parameters.Add("$old", SqliteType.Text);
            var pNew = cmd.Parameters.Add("$new", SqliteType.Text);
            foreach (var change in changes)
            {
                pItem.Value = change.ItemKey;
                pName.Value = change.ItemName;
                pKind.Value = change.Kind;
                pOld.Value = (object?)change.OldValue ?? DBNull.Value;
                pNew.Value = (object?)change.NewValue ?? DBNull.Value;
                cmd.ExecuteNonQuery();
            }
        }
        using (var prune = conn.CreateCommand())
        {
            prune.Transaction = tx;
            prune.CommandText = """
                DELETE FROM content_changes
                WHERE platform = $platform AND account_id = $account AND game_key = $game
                  AND id NOT IN (
                      SELECT id FROM content_changes
                      WHERE platform = $platform AND account_id = $account AND game_key = $game
                      ORDER BY observed_at DESC, id DESC LIMIT $keep)
                """;
            prune.Parameters.AddWithValue("$platform", platform);
            prune.Parameters.AddWithValue("$account", accountId);
            prune.Parameters.AddWithValue("$game", gameKey);
            prune.Parameters.AddWithValue("$keep", ContentChangeText.KeptPerGame);
            prune.ExecuteNonQuery();
        }
        return changes.Count;
    }
}
