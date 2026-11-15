using System.Globalization;
using System.Text.Json;

namespace AchievementTracker.Core.Steam;

/// <summary>
/// One of a game's Steam achievement sets (Valve's "Achievement Sets", live for everyone from
/// the 11 November 2026 client update; docs/STEAM-ACHIEVEMENT-SETS-RESEARCH.md). Group 0 is
/// the fixed base set and has no name; every other set carries the developer's name.
/// </summary>
/// <param name="GroupId">Steam's <c>groupid</c>; 0 is the base set.</param>
/// <param name="Name">The set's name, empty for the base set.</param>
/// <param name="DlcAppId">The DLC whose owners the set is for, 0 when it is for everyone.
/// Not a test for "base game": a mode set (Portal 2's Cooperative) and a set spanning several
/// DLCs (Euro Truck Simulator 2's Multi-Expansion) are 0 too.</param>
/// <param name="Order">Steam's display order.</param>
/// <param name="Archived">The whole set is archived.</param>
/// <param name="Total">Achievements in the set, archived ones included.</param>
/// <param name="Needed">Achievements that count toward completing it (archived left out).</param>
public sealed record SteamAchievementSet(
    int GroupId, string Name, uint DlcAppId, int Order, bool Archived, int Total, int Needed)
{
    public bool IsBase => GroupId == 0;
}

/// <summary>Which set an achievement is in, and whether Steam has archived it.</summary>
public sealed record SteamSetMembership(int GroupId, bool Archived);

/// <summary>
/// A game's sets and memberships, keyed by the achievement's API name. Every game answers
/// with at least a base group; a game whose developer has not set anything up answers with
/// that one unnamed group holding everything, and <see cref="HasNamedSets"/> is false.
/// </summary>
public sealed record SteamSetSchema(
    IReadOnlyList<SteamAchievementSet> Sets,
    IReadOnlyDictionary<string, SteamSetMembership> Members)
{
    /// <summary>The developer has grouped the game: at least one set has a name.</summary>
    public bool HasNamedSets => Sets.Any(s => s.Name.Length > 0);

    /// <summary>The label a set shows as a group header: its name, "Base game" for group 0.</summary>
    public static string Label(SteamAchievementSet set) => set.IsBase ? BaseLabel : set.Name;

    public const string BaseLabel = "Base game";

    public SteamAchievementSet? SetFor(string apiName) =>
        Members.TryGetValue(apiName, out var member)
            ? Sets.FirstOrDefault(s => s.GroupId == member.GroupId)
            : null;
}

/// <summary>
/// Reads the sets from Steam's public keyless per-game schema
/// (<c>IPlayerService/GetGameAchievements</c>, the endpoint <see cref="SteamKeylessSchema"/>
/// reads descriptions from). Its achievement rows carry <c>internal_name</c> (the API name the
/// rest of the app uses; <c>internal_key</c> is a number), <c>groupid</c> and <c>archived</c>;
/// its <c>groups</c> carry the set details. Verified live on 14 November 2026: for TF2, Call
/// of Duty, Brotato and Euro Truck Simulator 2 the keyed schema and player lists the app reads
/// hold exactly the achievements this lists, archived ones and every DLC set included.
/// </summary>
public static class SteamAchievementSetParser
{
    /// <summary>The sets, or null when the answer is not the expected shape (no data).</summary>
    public static SteamSetSchema? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("response", out var response) ||
                response.ValueKind != JsonValueKind.Object ||
                !response.TryGetProperty("achievements", out var rows) ||
                rows.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var sets = new List<SteamAchievementSet>();
            if (response.TryGetProperty("groups", out var groups) && groups.ValueKind == JsonValueKind.Array)
            {
                foreach (var group in groups.EnumerateArray())
                {
                    if (group.ValueKind != JsonValueKind.Object) continue;
                    if (Int(group, "groupid") is not { } id || sets.Any(s => s.GroupId == id)) continue;
                    sets.Add(new SteamAchievementSet(
                        id,
                        Text(group, "localized_name"),
                        (uint)Math.Max(0, Int(group, "dlcappid") ?? 0),
                        Int(group, "order") ?? id,
                        Bool(group, "archived"),
                        Int(group, "total_achievements") ?? 0,
                        Int(group, "completion_achievements") ?? 0));
                }
            }

            var members = new Dictionary<string, SteamSetMembership>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object) continue;
                var apiName = Text(row, "internal_name");
                if (apiName.Length == 0) continue;
                members[apiName] = new SteamSetMembership(Int(row, "groupid") ?? 0, Bool(row, "archived"));
            }
            if (members.Count == 0) return null;

            // A membership naming a group the list left out still gets a (nameless) set, so
            // every row has somewhere to sit; group 0 always exists as the base set.
            foreach (var groupId in members.Values.Select(m => m.GroupId).Distinct())
            {
                if (sets.All(s => s.GroupId != groupId))
                    sets.Add(new SteamAchievementSet(groupId, "", 0, groupId, false, 0, 0));
            }
            return new SteamSetSchema(
                sets.OrderBy(s => s.Order).ThenBy(s => s.GroupId).ToList(), members);
        }
        catch (Exception)
        {
            // An error page or a changed shape must read as "no data".
            return null;
        }
    }

    /// <summary>Fetches and parses; null on any failure (network, unknown app, changed shape).</summary>
    public static async Task<SteamSetSchema?> FetchAsync(HttpClient http, uint appId, CancellationToken ct = default)
    {
        try
        {
            var url = string.Create(CultureInfo.InvariantCulture,
                $"https://api.steampowered.com/IPlayerService/GetGameAchievements/v1/?appid={appId}&language=english");
            var json = await http.GetStringAsync(url, ct).ConfigureAwait(false);
            return Parse(json);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string Text(JsonElement row, string property) =>
        row.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim() ?? ""
            : "";

    private static int? Int(JsonElement row, string property)
    {
        if (!row.TryGetProperty(property, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n))
            return (int)Math.Clamp(n, int.MinValue, int.MaxValue);
        if (value.ValueKind == JsonValueKind.String &&
            long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s))
            return (int)Math.Clamp(s, int.MinValue, int.MaxValue);
        return null;
    }

    private static bool Bool(JsonElement row, string property) =>
        row.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;
}

/// <summary>
/// Which Steam achievement set one unlock completes (0.55.106, the SET COMPLETE toast; owner
/// design 14 November 2026). Under-fire, never false-fire, like every celebration: only the
/// set's COUNTED members (not archived, in a set the player can earn) that still have a stored
/// definition must be unlocked, and an unlock with no definition completes nothing.
/// </summary>
public static class SteamSetCompletion
{
    /// <param name="countedSets">Each counted member's set (API name to group id), or null when
    /// the game has no named sets.</param>
    /// <param name="definedApiNames">The game's stored definitions.</param>
    /// <param name="unlockedApiNames">The unlocked player rows as stored.</param>
    /// <param name="justUnlocked">The unlock being announced (it may not be stored yet).</param>
    /// <returns>The completed set's group id, or null.</returns>
    public static int? CompletedSet(
        IReadOnlyDictionary<string, int>? countedSets,
        IReadOnlyCollection<string> definedApiNames,
        IEnumerable<string> unlockedApiNames,
        string justUnlocked)
    {
        if (countedSets is null) return null;
        var defined = new HashSet<string>(definedApiNames, StringComparer.OrdinalIgnoreCase);
        if (!defined.Contains(justUnlocked)) return null;
        int? group = null;
        foreach (var (api, g) in countedSets)
            if (api.Equals(justUnlocked, StringComparison.OrdinalIgnoreCase)) { group = g; break; }
        if (group is not { } set) return null;
        var members = countedSets.Where(kv => kv.Value == set && defined.Contains(kv.Key))
            .Select(kv => kv.Key).ToList();
        return Models.UnlockCelebrations.CompletesGame(members, unlockedApiNames, justUnlocked) ? set : null;
    }
}
