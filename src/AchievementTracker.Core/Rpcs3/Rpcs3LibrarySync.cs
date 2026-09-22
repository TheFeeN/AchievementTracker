using AchievementTracker.Core.Storage;

namespace AchievementTracker.Core.Rpcs3;

/// <summary>One trophy a sync found newly earned, with what a pop-up needs to name it.</summary>
public sealed record Rpcs3NewUnlock(Rpcs3TrophySet Set, Rpcs3TrophyDef Trophy, Rpcs3TrophyState State);

public sealed record Rpcs3SyncResult(
    bool FolderFound,
    IReadOnlyList<Rpcs3Game> Games,
    IReadOnlyList<Rpcs3NewUnlock> NewUnlocks,
    IReadOnlyList<Rpcs3SkippedSet> Skipped,
    int FirstSeenSets);

/// <summary>
/// "Rescan" (0.55.13): reads every trophy set in one RPCS3 profile and stores it. There is no
/// service behind this and nothing to budget: it is a folder read on this PC. Synchronous on
/// purpose, for the caller to put on a background thread.
/// </summary>
public static class Rpcs3LibrarySync
{
    /// <summary>
    /// A whole-library rescan. A missing install or trophy folder stores nothing and retires
    /// nothing: an unplugged drive must never look like an emptied library.
    /// </summary>
    public static Rpcs3SyncResult Run(CacheDb cache, string? installFolder, string profile)
    {
        ArgumentNullException.ThrowIfNull(cache);
        if (!Rpcs3Install.IsInstallFolder(installFolder))
            return new Rpcs3SyncResult(false, cache.GetRpcs3Games(profile), [], [], 0);
        var root = Rpcs3Install.TrophyRoot(installFolder!, profile);
        if (!Directory.Exists(root))
            return new Rpcs3SyncResult(false, cache.GetRpcs3Games(profile), [], [], 0);

        var scan = Rpcs3TrophyReader.Scan(root);
        var unlocks = new List<Rpcs3NewUnlock>();
        var firstSeen = 0;
        foreach (var set in scan.Sets)
            firstSeen += Store(cache, profile, set, unlocks) ? 1 : 0;

        // Only a scan that read every folder it found is a complete picture. One unreadable
        // set (RPCS3 midway through installing it) would otherwise be retired as "gone".
        if (scan.Skipped.Count == 0)
            cache.MarkRpcs3LibraryMembership(profile, scan.Sets.Select(s => s.NpCommId));

        // Hours and last played, from RPCS3's own record, onto the linked rows (0.55.19).
        if (Rpcs3Playtime.Read(installFolder) is { } played)
            cache.ApplyRpcs3Playtime(profile, played.Values);

        return new Rpcs3SyncResult(true, cache.GetRpcs3Games(profile), unlocks, scan.Skipped, firstSeen);
    }

    /// <summary>
    /// One set, for the watcher: TROPUSR.DAT changed, so re-read that folder alone. Null when
    /// the folder holds no readable set right now (RPCS3 rewrites the folder's files minutes
    /// after an unlock; the next change notification tries again).
    /// </summary>
    public static IReadOnlyList<Rpcs3NewUnlock>? RunOne(CacheDb cache, string profile, string setFolder)
    {
        ArgumentNullException.ThrowIfNull(cache);
        Rpcs3TrophySet? set;
        try
        {
            set = Rpcs3TrophyReader.ReadSet(setFolder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or InvalidDataException or System.Xml.XmlException)
        {
            return null;
        }
        if (set is null) return null;
        var unlocks = new List<Rpcs3NewUnlock>();
        Store(cache, profile, set, unlocks);
        return unlocks;
    }

    private static bool Store(CacheDb cache, string profile, Rpcs3TrophySet set, List<Rpcs3NewUnlock> unlocks)
    {
        var saved = cache.SaveRpcs3Set(profile, set);
        var defs = new Dictionary<int, Rpcs3TrophyDef>();
        foreach (var def in set.Defs) defs.TryAdd(def.TrophyId, def);
        foreach (var state in saved.NewlyEarned)
            if (defs.TryGetValue(state.TrophyId, out var earnedDef))
                unlocks.Add(new Rpcs3NewUnlock(set, earnedDef, state));
        return saved.FirstSeen;
    }
}
