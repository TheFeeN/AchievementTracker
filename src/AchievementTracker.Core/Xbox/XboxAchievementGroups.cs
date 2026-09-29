using System.Globalization;
using System.Text.Json;

namespace AchievementTracker.Core.Xbox;

/// <summary>
/// One achievement group as the achievements service describes it at contract version 6
/// (the "Mythic" data, researched 24 September 2026 — docs/XBOX-MYTHIC-RESEARCH.md). The
/// server owns membership AND the verdict: <see cref="IsComplete"/> and
/// <see cref="CompletedTime"/> are Microsoft's, never recomputed from our unlock rows. A
/// group whose <see cref="GroupType"/> is <see cref="BaseGameType"/> is the one a Mythic is
/// awarded for; every other group is add-on content.
/// </summary>
public sealed record XboxAchievementGroup(
    string GroupId,
    string GroupType,
    IReadOnlyList<string> AchievementIds,
    IReadOnlyList<string> UnlockedAchievementIds,
    bool IsComplete,
    DateTimeOffset? CompletedTime)
{
    public const string BaseGameType = "BaseGame";

    public bool IsBaseGame => GroupType.Equals(BaseGameType, StringComparison.OrdinalIgnoreCase);

    public int Total => AchievementIds.Count;

    public int Unlocked => UnlockedAchievementIds.Count;

    public bool Contains(string achievementId) =>
        AchievementIds.Contains(achievementId, StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Everything a contract-6 achievements response says about a title's groups: which group
/// ids each achievement carries, the completion blocks, and two presence flags that tell
/// "the server sent nothing yet" (today's state) apart from "there are no groups".
/// </summary>
public sealed record XboxGroupReport(
    string TitleId,
    IReadOnlyDictionary<string, IReadOnlyList<string>> MembershipByAchievement,
    IReadOnlyList<XboxAchievementGroup> Groups,
    bool GroupIdsPresent,
    bool CompletionPresent,
    DateTimeOffset FetchedAt,
    string Source)
{
    public const string SourceXboxLive = "xboxlive";
    public const string SourceOpenXbl = "openxbl";

    /// <summary>
    /// The group a Mythic is awarded for: the FIRST BaseGame group in server order (the Xbox
    /// app's own rule per the decoded build), or null while the server sends none.
    /// </summary>
    public XboxAchievementGroup? BaseGame => Groups.FirstOrDefault(g => g.IsBaseGame);

    /// <summary>
    /// True once the server has sent real group data: a completion block, or at least one
    /// achievement that names a group. Every response captured on 24 September 2026 carried
    /// <c>groupIds: []</c> on every row and no completion block, which is NOT live data.
    /// </summary>
    public bool HasLiveData =>
        CompletionPresent || MembershipByAchievement.Values.Any(ids => ids.Count > 0);

    /// <summary>
    /// True when the base-game group exists and does not list this achievement: add-on
    /// content ("Add-on" in the Xbox app). Null while no base-game group is known, so no
    /// caller can label anything before the server has spoken.
    /// </summary>
    public bool? IsAddOn(string achievementId) =>
        BaseGame is { } baseGame ? !baseGame.Contains(achievementId) : null;

    /// <summary>
    /// The value-free diagnostics line that says the feature has switched on server-side, or
    /// null while nothing live arrived. Counts only — never ids, names or times.
    /// </summary>
    public string? SwitchOnNote()
    {
        if (!HasLiveData) return null;
        var baseGame = BaseGame;
        var basePart = baseGame is null
            ? "no BaseGame group"
            : $"BaseGame {baseGame.Unlocked}/{baseGame.Total}, complete={baseGame.IsComplete}, stamped={baseGame.CompletedTime is not null}";
        var named = MembershipByAchievement.Count(pair => pair.Value.Count > 0);
        return $"Group data is live via {Source}: {Groups.Count} group(s); {basePart}; " +
               $"{named} of {MembershipByAchievement.Count} achievements name a group.";
    }
}

/// <summary>
/// Reads the contract-6 group fields out of an achievements response. Tolerant by design:
/// every field may be missing (contract 4 sends no <c>groupIds</c> at all), ids may be strings
/// or numbers, and a completion block for another title is ignored. Shape per the decoded
/// Xbox PC app 2610.1000.53.0 (xct.live/wiki/mythic) and the 24 September 2026 live capture.
/// </summary>
public static class XboxAchievementGroupParser
{
    public static XboxGroupReport Parse(JsonElement root, string titleId, DateTimeOffset fetchedAt, string source)
    {
        var membership = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        var groupIdsPresent = false;
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("achievements", out var achievements) &&
            achievements.ValueKind == JsonValueKind.Array)
        {
            foreach (var achievement in achievements.EnumerateArray())
            {
                if (achievement.ValueKind != JsonValueKind.Object) continue;
                var id = FlexString(achievement, "id");
                if (string.IsNullOrWhiteSpace(id)) continue;
                if (achievement.TryGetProperty("groupIds", out var groupIds) &&
                    groupIds.ValueKind == JsonValueKind.Array)
                {
                    groupIdsPresent = true;
                    membership[id] = StringList(groupIds);
                }
                else
                {
                    membership.TryAdd(id, []);
                }
            }
        }

        var groups = new List<XboxAchievementGroup>();
        var completionPresent = false;
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("completion", out var completion))
        {
            // The decoded app reads an array of per-title blocks; a single object is accepted
            // too, because a service that sends one title's block bare would otherwise be read
            // as "no groups" — the wrong-shape-reads-as-data failure this repo has paid for.
            var blocks = completion.ValueKind switch
            {
                JsonValueKind.Array => completion.EnumerateArray().ToList(),
                JsonValueKind.Object => [completion],
                _ => [],
            };
            foreach (var block in blocks)
            {
                if (block.ValueKind != JsonValueKind.Object) continue;
                var blockTitle = FlexString(block, "titleId");
                if (!string.IsNullOrEmpty(blockTitle) &&
                    !blockTitle.Equals(titleId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                completionPresent = true;
                if (!block.TryGetProperty("groups", out var groupMap) ||
                    groupMap.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                foreach (var property in groupMap.EnumerateObject())
                {
                    var group = property.Value;
                    if (group.ValueKind != JsonValueKind.Object) continue;
                    // XBX-09 (29 September 2026): a group id repeated across blocks (or a
                    // duplicated key) keeps its FIRST description, in server order; a second
                    // copy failed the whole save on the table's primary key.
                    if (groups.Any(g => g.GroupId.Equals(property.Name, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    groups.Add(new XboxAchievementGroup(
                        property.Name,
                        FlexString(group, "groupType") ?? "",
                        group.TryGetProperty("achievementIds", out var ids) ? StringList(ids) : [],
                        group.TryGetProperty("unlockedAchievementIds", out var unlocked) ? StringList(unlocked) : [],
                        FlexBool(group, "isComplete"),
                        FlexTime(group, "completedTime")));
                }
            }
        }

        return new XboxGroupReport(titleId, membership, groups, groupIdsPresent, completionPresent, fetchedAt, source);
    }

    private static IReadOnlyList<string> StringList(JsonElement array)
    {
        if (array.ValueKind != JsonValueKind.Array) return [];
        var list = new List<string>();
        foreach (var item in array.EnumerateArray())
        {
            var value = item.ValueKind switch
            {
                JsonValueKind.String => item.GetString(),
                JsonValueKind.Number => item.GetRawText(),
                _ => null,
            };
            if (!string.IsNullOrWhiteSpace(value)) list.Add(value);
        }
        return list;
    }

    private static string? FlexString(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
    }

    private static bool FlexBool(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value)) return false;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.String => bool.TryParse(value.GetString(), out var parsed) && parsed,
            _ => false,
        };
    }

    private static DateTimeOffset? FlexTime(JsonElement element, string property)
    {
        var text = FlexString(element, property);
        if (string.IsNullOrWhiteSpace(text)) return null;
        // The service uses a year-1 placeholder for "never" elsewhere (timeUnlocked); the
        // same guard keeps a placeholder from reading as a real completion date.
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                   DateTimeStyles.AdjustToUniversal, out var parsed) && parsed.Year > 2000
            ? parsed
            : null;
    }
}

/// <summary>
/// When the app asks Xbox Live for a title's group data. Microsoft can change a game's
/// group membership, so the record is never cached forever; a live achievement fetch (a
/// never-synced open or an explicit Refresh) re-asks at once, and a cached open re-asks
/// once the stored answer is <see cref="Staleness"/> old or missing.
/// </summary>
public static class XboxGroupFetchPolicy
{
    public static readonly TimeSpan Staleness = TimeSpan.FromDays(7);

    public static bool ShouldFetch(DateTimeOffset? lastFetched, DateTimeOffset now, bool liveSnapshot) =>
        liveSnapshot || lastFetched is null || now - lastFetched.Value >= Staleness;

    /// <summary>
    /// Code review XBX-02 (29 September 2026): a failed fetch writes no stamp, so without a
    /// memo every later open (cached or live) asked Microsoft again, and a 401 re-minted the
    /// sign-in the real-time socket shares each time. After a failure the title waits this
    /// long, or the server's Retry-After when that is longer. Session memory only: the feature
    /// is not live yet, and a restart may as well ask once.
    /// </summary>
    public static readonly TimeSpan FailureBackoff = TimeSpan.FromHours(1);

    public static DateTimeOffset NextAttemptAfterFailure(DateTimeOffset failedAt, TimeSpan? retryAfter) =>
        failedAt + (retryAfter is { } wait && wait > FailureBackoff ? wait : FailureBackoff);
}
