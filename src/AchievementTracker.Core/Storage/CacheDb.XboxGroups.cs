using AchievementTracker.Core.Xbox;
using Microsoft.Data.Sqlite;

namespace AchievementTracker.Core.Storage;

/// <summary>When a title's group data was last asked for, and what the answer carried.</summary>
public sealed record XboxGroupFetchStamp(
    DateTimeOffset FetchedAt, string Source, bool GroupIdsPresent, bool CompletionPresent);

/// <summary>
/// Storage for the contract-6 achievement groups (schema v23, 0.55.28): the per-title fetch
/// stamp, the groups with the server's own completion verdict, and their memberships.
/// Replaced whole on every save — Microsoft can change a game's group membership, so the
/// newest answer wins and nothing here is merged monotonically. Display reads nothing from
/// these tables yet (owner decision 24 September 2026: nothing visible until the server sends
/// real group data); the switch-on diagnostics line is the only consumer.
/// </summary>
public sealed partial class CacheDb
{
    public void SaveXboxGroupReport(string accountId, XboxGroupReport report)
    {
        ArgumentException.ThrowIfNullOrEmpty(accountId);
        ArgumentNullException.ThrowIfNull(report);

        using var conn = Open();
        using var tx = conn.BeginTransaction();

        // 0.55.99 (14 November 2026): an answer carrying NEITHER groupIds NOR a completion block
        // is "no data", never "no groups". Contract 6 began answering every Xbox 360 title that
        // way in October, and replacing whole deleted the stored BaseGame verdicts, so each 360
        // game lost its Mythic star the next time it was played. When the stamp says live data
        // is stored, only the time of asking moves; the groups, memberships and the stamp's own
        // flags stay. A server withdrawal still clears (groupIds present, every list empty).
        if (!report.GroupIdsPresent && !report.CompletionPresent)
        {
            using var keep = conn.CreateCommand();
            keep.Transaction = tx;
            keep.CommandText = """
                UPDATE xbox_group_fetches SET fetched_at = $at
                WHERE account_id = $account AND title_id = $title
                  AND (group_ids_present = 1 OR completion_present = 1)
                """;
            keep.Parameters.AddWithValue("$account", accountId);
            keep.Parameters.AddWithValue("$title", report.TitleId);
            keep.Parameters.AddWithValue("$at", report.FetchedAt.ToUnixTimeSeconds());
            if (keep.ExecuteNonQuery() > 0)
            {
                tx.Commit();
                return;
            }
        }

        using (var stamp = conn.CreateCommand())
        {
            stamp.Transaction = tx;
            stamp.CommandText = """
                INSERT INTO xbox_group_fetches(account_id, title_id, fetched_at, source, group_ids_present, completion_present)
                VALUES ($account, $title, $at, $source, $ids, $completion)
                ON CONFLICT(account_id, title_id) DO UPDATE SET
                    fetched_at = excluded.fetched_at,
                    source = excluded.source,
                    group_ids_present = excluded.group_ids_present,
                    completion_present = excluded.completion_present
                """;
            stamp.Parameters.AddWithValue("$account", accountId);
            stamp.Parameters.AddWithValue("$title", report.TitleId);
            stamp.Parameters.AddWithValue("$at", report.FetchedAt.ToUnixTimeSeconds());
            stamp.Parameters.AddWithValue("$source", report.Source);
            stamp.Parameters.AddWithValue("$ids", report.GroupIdsPresent ? 1 : 0);
            stamp.Parameters.AddWithValue("$completion", report.CompletionPresent ? 1 : 0);
            stamp.ExecuteNonQuery();
        }

        foreach (var table in new[] { "xbox_achievement_group_members", "xbox_achievement_groups" })
        {
            using var del = conn.CreateCommand();
            del.Transaction = tx;
            del.CommandText = $"DELETE FROM {table} WHERE account_id = $account AND title_id = $title";
            del.Parameters.AddWithValue("$account", accountId);
            del.Parameters.AddWithValue("$title", report.TitleId);
            del.ExecuteNonQuery();
        }

        using (var group = conn.CreateCommand())
        using (var member = conn.CreateCommand())
        {
            group.Transaction = tx;
            group.CommandText = """
                INSERT INTO xbox_achievement_groups(account_id, title_id, group_id, ordinal, group_type, is_complete, completed_time, group_total, group_unlocked)
                VALUES ($account, $title, $group, $ordinal, $type, $complete, $completed, $total, $unlocked)
                """;
            var gAccount = group.Parameters.AddWithValue("$account", accountId);
            group.Parameters.AddWithValue("$title", report.TitleId);
            var gId = group.Parameters.Add("$group", SqliteType.Text);
            var gOrdinal = group.Parameters.Add("$ordinal", SqliteType.Integer);
            var gType = group.Parameters.Add("$type", SqliteType.Text);
            var gComplete = group.Parameters.Add("$complete", SqliteType.Integer);
            var gCompleted = group.Parameters.Add("$completed", SqliteType.Integer);
            var gTotal = group.Parameters.Add("$total", SqliteType.Integer);
            var gUnlocked = group.Parameters.Add("$unlocked", SqliteType.Integer);
            _ = gAccount;

            member.Transaction = tx;
            member.CommandText = """
                INSERT OR REPLACE INTO xbox_achievement_group_members(account_id, title_id, group_id, achievement_id, unlocked)
                VALUES ($account, $title, $group, $achievement, $unlocked)
                """;
            member.Parameters.AddWithValue("$account", accountId);
            member.Parameters.AddWithValue("$title", report.TitleId);
            var mGroup = member.Parameters.Add("$group", SqliteType.Text);
            var mAchievement = member.Parameters.Add("$achievement", SqliteType.Text);
            var mUnlocked = member.Parameters.Add("$unlocked", SqliteType.Integer);

            var ordinal = 0;
            // XBX-09: the sink refuses a repeated group id too (the parser already keeps the
            // first), so a report built any other way cannot fail the save on the primary key.
            var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var g in report.Groups)
            {
                if (!written.Add(g.GroupId)) continue;
                gId.Value = g.GroupId;
                gOrdinal.Value = ordinal++;
                gType.Value = g.GroupType;
                gComplete.Value = g.IsComplete ? 1 : 0;
                gCompleted.Value = g.CompletedTime is { } time ? time.ToUnixTimeSeconds() : DBNull.Value;
                gTotal.Value = g.Total;
                gUnlocked.Value = g.Unlocked;
                group.ExecuteNonQuery();

                var unlocked = new HashSet<string>(g.UnlockedAchievementIds, StringComparer.OrdinalIgnoreCase);
                foreach (var achievementId in g.AchievementIds)
                {
                    mGroup.Value = g.GroupId;
                    mAchievement.Value = achievementId;
                    mUnlocked.Value = unlocked.Contains(achievementId) ? 1 : 0;
                    member.ExecuteNonQuery();
                }
            }

            // Per-achievement groupIds that name a group the completion block did not list
            // still record the membership (unlocked unknown → 0); a group row without a
            // completion entry is not invented, so the verdict stays the server's.
            // XBX-09: a group the completion block DOES describe owns its member list outright.
            // Adding the achievements whose groupIds name it but its list omits invented extra
            // members, so "Mythic 45 / 46" against the server's 45 could never complete.
            foreach (var (achievementId, groupIds) in report.MembershipByAchievement)
            {
                foreach (var groupId in groupIds)
                {
                    if (report.Groups.Any(g => g.GroupId.Equals(groupId, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }
                    mGroup.Value = groupId;
                    mAchievement.Value = achievementId;
                    mUnlocked.Value = 0;
                    member.ExecuteNonQuery();
                }
            }
        }

        tx.Commit();
    }

    public XboxGroupFetchStamp? TryGetXboxGroupFetch(string? accountId, string titleId)
    {
        if (string.IsNullOrEmpty(accountId) || string.IsNullOrEmpty(titleId)) return null;
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT fetched_at, source, group_ids_present, completion_present
            FROM xbox_group_fetches WHERE account_id = $account AND title_id = $title
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$title", titleId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        return new XboxGroupFetchStamp(
            DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(0)),
            reader.GetString(1), reader.GetInt64(2) != 0, reader.GetInt64(3) != 0);
    }

    /// <summary>
    /// The titles whose FIRST BaseGame group the server has marked complete — the library
    /// rows that show the Mythic star (0.55.29). One query for the whole list.
    /// </summary>
    public IReadOnlySet<string> GetXboxMythicTitleIds(string? accountId)
    {
        var titles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(accountId)) return titles;
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT g.title_id
            FROM xbox_achievement_groups g
            WHERE g.account_id = $account AND g.is_complete = 1
              AND g.group_type = $type COLLATE NOCASE
              AND g.ordinal = (
                  SELECT MIN(ordinal) FROM xbox_achievement_groups
                  WHERE account_id = g.account_id AND title_id = g.title_id
                    AND group_type = $type COLLATE NOCASE)
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$type", XboxAchievementGroup.BaseGameType);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) titles.Add(reader.GetString(0));
        return titles;
    }

    /// <summary>
    /// The titles the launch-time Mythic check asks about (owner decisions 1 October 2026):
    /// every title with an unlock, since Mythic is the base game only and a game with add-ons
    /// still locked can hold it, that has never had a group check or was played after its last
    /// one. A title with nothing unlocked can never be Mythic and costs nothing. Newest played
    /// first, so the games most likely to have changed are answered first.
    /// </summary>
    /// <remarks>
    /// 0.55.99: a title whose last answer carried no group data at all (both stamp flags off)
    /// is asked again once that answer is a day old, whether or not it was played since. Every
    /// Xbox 360 title asked between 17 October and 14 November 2026 was stamped that way by
    /// contract 6's empty answers; the contract-5 retry now fills them, and the day's wait
    /// keeps a title that truly answers nothing from being asked at every launch.
    /// </remarks>
    public static readonly TimeSpan NoDataRecheckAfter = TimeSpan.FromDays(1);

    public IReadOnlyList<string> GetXboxMythicCheckCandidates(string? accountId, DateTimeOffset? now = null)
    {
        var titles = new List<string>();
        if (string.IsNullOrEmpty(accountId)) return titles;
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT g.title_id
            FROM xbox_games_v2 g
            LEFT JOIN xbox_group_fetches f
              ON f.account_id = g.account_id AND f.title_id = g.title_id
            WHERE g.account_id = $account
              AND (g.ach_unlocked > 0 OR g.score_earned > 0)
              AND (f.fetched_at IS NULL
                   OR (g.last_played IS NOT NULL AND g.last_played > f.fetched_at)
                   OR (f.group_ids_present = 0 AND f.completion_present = 0
                       AND f.fetched_at <= $noDataBefore))
            ORDER BY g.last_played IS NULL, g.last_played DESC, g.title_id
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$noDataBefore",
            ((now ?? DateTimeOffset.UtcNow) - NoDataRecheckAfter).ToUnixTimeSeconds());
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) titles.Add(reader.GetString(0));
        return titles;
    }

    /// <summary>
    /// The achievement ids the app has recorded as ADDED to a title since its group data was
    /// last fetched, from the content-change history (code review XBX-03). The Mythic toast's
    /// staleness evidence: see <see cref="XboxMythic.Completes"/>. Change keys are
    /// "{scid}:{id}", so the id is what follows the last colon. Empty when nothing was added or
    /// the title has no fetch stamp.
    /// </summary>
    public IReadOnlyList<string> GetXboxAchievementsAddedSinceGroupFetch(string? accountId, string titleId)
    {
        var ids = new List<string>();
        if (string.IsNullOrEmpty(accountId) || string.IsNullOrEmpty(titleId)) return ids;
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        // At or after the fetch second: a same-second addition counts as possibly unseen, the
        // side that can only withhold a toast.
        cmd.CommandText = """
            SELECT c.item_key
            FROM content_changes c
            JOIN xbox_group_fetches f ON f.account_id = c.account_id AND f.title_id = c.game_key
            WHERE c.platform = 'Xbox' AND c.account_id = $account AND c.game_key = $title
              AND c.kind = $added AND c.observed_at >= f.fetched_at
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$title", titleId);
        cmd.Parameters.AddWithValue("$added", Services.ContentChangeKinds.Added);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var key = reader.GetString(0);
            ids.Add(key[(key.LastIndexOf(':') + 1)..]);
        }
        return ids;
    }

    /// <summary>
    /// The stored BaseGame group for a title (the first in server order), or null when the
    /// server has sent none. The ONLY read a Mythic surface may build on.
    /// </summary>
    public XboxAchievementGroup? GetXboxBaseGameGroup(string? accountId, string titleId)
    {
        if (string.IsNullOrEmpty(accountId) || string.IsNullOrEmpty(titleId)) return null;
        using var conn = Open();

        string groupId;
        bool isComplete;
        DateTimeOffset? completedTime;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT group_id, is_complete, completed_time
                FROM xbox_achievement_groups
                WHERE account_id = $account AND title_id = $title AND group_type = $type COLLATE NOCASE
                ORDER BY ordinal LIMIT 1
                """;
            cmd.Parameters.AddWithValue("$account", accountId);
            cmd.Parameters.AddWithValue("$title", titleId);
            cmd.Parameters.AddWithValue("$type", XboxAchievementGroup.BaseGameType);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return null;
            groupId = reader.GetString(0);
            isComplete = reader.GetInt64(1) != 0;
            completedTime = reader.IsDBNull(2) ? null : DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(2));
        }

        var all = new List<string>();
        var unlocked = new List<string>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT achievement_id, unlocked FROM xbox_achievement_group_members
                WHERE account_id = $account AND title_id = $title AND group_id = $group
                """;
            cmd.Parameters.AddWithValue("$account", accountId);
            cmd.Parameters.AddWithValue("$title", titleId);
            cmd.Parameters.AddWithValue("$group", groupId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var id = reader.GetString(0);
                all.Add(id);
                if (reader.GetInt64(1) != 0) unlocked.Add(id);
            }
        }
        return new XboxAchievementGroup(groupId, XboxAchievementGroup.BaseGameType, all, unlocked, isComplete, completedTime);
    }
}
