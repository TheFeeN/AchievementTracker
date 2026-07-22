namespace AchievementTracker.Core.Models;

public enum UnlockCelebrationKind
{
    None,
    GameComplete,
    Platinum,
    UltraRare,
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

    /// <summary>Priority: completing the game outranks a platinum outranks rarity.</summary>
    public static UnlockCelebrationKind Decide(
        bool completesGame, string trophyTier, double? rarityPercent)
    {
        if (completesGame) return UnlockCelebrationKind.GameComplete;
        if (trophyTier.Equals("platinum", StringComparison.OrdinalIgnoreCase))
            return UnlockCelebrationKind.Platinum;
        // 0 means "no rarity data", not "0% of players" (the shared no-sentinel rule).
        if (rarityPercent is > 0 and < UltraRareThresholdPercent)
            return UnlockCelebrationKind.UltraRare;
        return UnlockCelebrationKind.None;
    }

    /// <summary>Replacement toast header for the celebration; empty means a normal toast.</summary>
    public static string Label(UnlockCelebrationKind kind, double? rarityPercent) => kind switch
    {
        UnlockCelebrationKind.GameComplete => "🏆 100% COMPLETED!",
        UnlockCelebrationKind.Platinum => "💎 PLATINUM TROPHY EARNED!",
        UnlockCelebrationKind.UltraRare => rarityPercent is { } rarity
            ? $"★ ULTRA RARE — {rarity:0.#}% OF PLAYERS"
            : "★ ULTRA RARE UNLOCK",
        _ => "",
    };
}
