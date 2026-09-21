namespace AchievementTracker.Core.Rpcs3;

/// <summary>
/// One trophy as its set's TROPCONF.SFM defines it. Deliberately NOT the PlayStation models
/// (owner decision, 21 September 2026: <i>"its own tab, it should not be linked to the
/// playstation tab at all"</i>): there is no rarity, no progress target and no icon URL here,
/// and the icon is a file in the set's folder (<see cref="Rpcs3TrophySet.TrophyIconPath"/>).
/// </summary>
public sealed record Rpcs3TrophyDef(
    int TrophyId,
    string Type,              // bronze | silver | gold | platinum, the PlayStation tab's words
    string Name,
    string Detail,
    bool Hidden,
    string? GroupId);         // "default" = base game, "001"… = DLC; null = the set has no groups

/// <summary>A DLC group named by the set. The base game has no entry; it is "default".</summary>
public sealed record Rpcs3TrophyGroup(string GroupId, string Name);

public sealed record Rpcs3TrophyState(int TrophyId, bool Earned, DateTimeOffset? EarnedAt);

/// <summary>
/// One installed trophy set, read from its folder under <c>dev_hdd0\home\&lt;profile&gt;\trophy\</c>.
/// </summary>
/// <remarks>
/// <b><see cref="TitleName"/> is NOT the game's name.</b> It is whatever the set calls itself:
/// X-Men Origins: Wolverine's reads "Wolverine Trophies". The proper name and the disc serial
/// are learned while the game runs and are not part of this record, because nothing on disk
/// links a trophy set to its game.
/// </remarks>
public sealed record Rpcs3TrophySet(
    string NpCommId,          // the FOLDER name, e.g. NPWR00501_00: the key everything else uses
    string TitleName,
    string TitleDetail,
    string SetVersion,
    string FolderPath,
    IReadOnlyList<Rpcs3TrophyDef> Defs,
    IReadOnlyList<Rpcs3TrophyGroup> Groups,
    IReadOnlyDictionary<int, Rpcs3TrophyState> States,
    DateTimeOffset? LastUpdated) // TROPUSR.DAT's write time; null when the file is absent
{
    public int EarnedCount => States.Values.Count(s => s.Earned);

    /// <summary>ICON0.PNG in the set's folder, or null when it is not there.</summary>
    public string? IconPath
    {
        get
        {
            var path = Path.Combine(FolderPath, "ICON0.PNG");
            return File.Exists(path) ? path : null;
        }
    }

    /// <summary>TROPnnn.PNG for one trophy, or null when it is not there.</summary>
    public string? TrophyIconPath(int trophyId)
    {
        var path = Path.Combine(FolderPath, FormattableString.Invariant($"TROP{trophyId:000}.PNG"));
        return File.Exists(path) ? path : null;
    }
}

/// <summary>A folder under the trophy root that could not be read, and why. Never thrown.</summary>
public sealed record Rpcs3SkippedSet(string FolderName, string Reason);

public sealed record Rpcs3ScanResult(
    IReadOnlyList<Rpcs3TrophySet> Sets,
    IReadOnlyList<Rpcs3SkippedSet> Skipped);
