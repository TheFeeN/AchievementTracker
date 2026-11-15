namespace AchievementTracker.Core.Models;

public enum UnlockCelebrationKind
{
    None,
    GameComplete,
    Platinum,
    UltraRare,
    /// <summary>The unlock that completes an Xbox game's BaseGame group (0.55.29).</summary>
    Mythic,
    /// <summary>The unlock that completes one of a Steam game's achievement sets (0.55.106).</summary>
    SetComplete,
}

/// <summary>
/// Decides when an unlock notification is also a milestone worth celebrating
/// (owner design, 22 July 2026): the unlock that completes a game 100%, a
/// PlayStation platinum trophy, or an unlock under 5% of players. A celebration
/// restyles the toast only — same sound, same duration as a normal unlock.
/// </summary>
public static class UnlockCelebrations
{
    public const double UltraRareThresholdPercent = 5.0;

    /// <summary>
    /// Whether the achievement just unlocked finishes the game, counting only unlocked entries
    /// that STILL have a definition.
    /// </summary>
    /// <remarks>
    /// CR-21 (audit 2026-07 finding #8). The caller used to count every unlocked player row against
    /// the cached definition count, carrying the comment "a stale snapshot can only under-count: a
    /// celebration may be missed, never faked". **That was false**, because the two operands have
    /// different lifetimes: <c>CacheDb.SaveSnapshot</c> DELETEs and rebuilds the definitions table
    /// whenever a response was complete, while the player-state table is NEVER pruned — no DELETE
    /// against it exists anywhere in the repository — and the snapshot loader reads the two with
    /// independent, unjoined queries. An <c>api_name</c> that leaves the schema (a developer
    /// reworking or removing achievements) therefore keeps contributing an unlocked row forever,
    /// the raw count can exceed the definition count, and <c>&gt;=</c> fires a **permanent,
    /// repeatable** false "🏆 100% COMPLETED!".
    ///
    /// Intersecting with the live definitions restores the stated invariant BY CONSTRUCTION: the
    /// count cannot exceed the definition count, so this can only ever under-fire. That is the
    /// contract every celebration path in the app keeps — under-fire, never false-fire.
    /// </remarks>
    public static bool CompletesGame(
        IReadOnlyCollection<string> definedApiNames,
        IEnumerable<string> unlockedApiNames,
        string justUnlocked)
    {
        if (definedApiNames.Count == 0) return false;
        var live = new HashSet<string>(definedApiNames, StringComparer.OrdinalIgnoreCase);
        var unlocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in unlockedApiNames)
            if (live.Contains(name)) unlocked.Add(name);
        // The unlock being announced may not have reached the stored state yet.
        if (live.Contains(justUnlocked)) unlocked.Add(justUnlocked);
        return unlocked.Count >= live.Count;
    }

    /// <summary>
    /// Priority: a Mythic outranks completing the game outranks a platinum outranks rarity.
    /// The Mythic rank is the owner's pick (24 September 2026): when one unlock finishes both
    /// the original set and everything, the Mythic names the toast.
    /// A completed Steam achievement set (0.55.106) ranks below completing the game (the owner's
    /// rule, 14 November 2026: "100% COMPLETED!" outranks it) and above rarity.
    /// </summary>
    public static UnlockCelebrationKind Decide(
        bool completesGame, string trophyTier, double? rarityPercent, bool completesMythic = false,
        bool completesSet = false)
    {
        if (completesMythic) return UnlockCelebrationKind.Mythic;
        if (completesGame) return UnlockCelebrationKind.GameComplete;
        if (completesSet) return UnlockCelebrationKind.SetComplete;
        if (trophyTier.Equals("platinum", StringComparison.OrdinalIgnoreCase))
            return UnlockCelebrationKind.Platinum;
        // 0 means "no rarity data", not "0% of players" (the shared no-sentinel rule).
        if (rarityPercent is > 0 and < UltraRareThresholdPercent)
            return UnlockCelebrationKind.UltraRare;
        return UnlockCelebrationKind.None;
    }

    /// <summary>
    /// Which trophy of one set's batch carries "100% COMPLETED!" when the batch completes the set
    /// (code review PSR-09, owner decision D3, 29 September 2026): the platinum if it is in the
    /// batch, otherwise the last trophy by unlock time (a tie goes to the later one in the batch).
    /// Every trophy used to read the completed row and carry it: RPCS3 routinely toasted it twice
    /// (the last trophy and its platinum arrive in one read). -1 for an empty batch.
    /// </summary>
    public static int CompletionCarrier(IReadOnlyList<(string Type, DateTimeOffset? EarnedAt)> batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        for (var i = 0; i < batch.Count; i++)
            if (batch[i].Type.Equals("platinum", StringComparison.OrdinalIgnoreCase)) return i;
        var carrier = -1;
        for (var i = 0; i < batch.Count; i++)
            if (carrier < 0 || (batch[i].EarnedAt ?? DateTimeOffset.MinValue) >= (batch[carrier].EarnedAt ?? DateTimeOffset.MinValue))
                carrier = i;
        return carrier;
    }

    /// <summary>Replacement toast header for the celebration; empty means a normal toast.</summary>
    /// <param name="setName">The completed set's shown name, for <see cref="UnlockCelebrationKind.SetComplete"/>.</param>
    public static string Label(UnlockCelebrationKind kind, double? rarityPercent, string? setName = null) => kind switch
    {
        UnlockCelebrationKind.Mythic => "⭐ MYTHIC ACHIEVEMENT EARNED!",
        UnlockCelebrationKind.GameComplete => "🏆 100% COMPLETED!",
        UnlockCelebrationKind.SetComplete => string.IsNullOrWhiteSpace(setName)
            ? "🏅 SET COMPLETE"
            : $"🏅 SET COMPLETE: {setName}",
        UnlockCelebrationKind.Platinum => "💎 PLATINUM TROPHY EARNED!",
        UnlockCelebrationKind.UltraRare => rarityPercent is { } rarity
            ? $"★ ULTRA RARE - {rarity:0.#}% OF PLAYERS"
            : "★ ULTRA RARE UNLOCK",
        _ => "",
    };
}
