using System.Globalization;

namespace AchievementTracker.Core.Xbox;

/// <summary>
/// The Mythic surfaces' shared rules (0.55.29, owner picks from two rendered mock rounds,
/// 24 September 2026 — docs/XBOX-MYTHIC-RESEARCH.md §8a). Every rule here reads the SERVER's
/// group: membership and the verdict come from <see cref="XboxAchievementGroup"/>, never from
/// our unlock rows alone. The one place our own data joins in is the celebration below, and
/// it can only under-fire.
/// </summary>
public static class XboxMythic
{
    public const string FilterMode = "Mythic";

    /// <summary>The game-row star's tooltip.</summary>
    public const string RowToolTip = "Mythic achievement earned: every achievement in the original game";

    /// <summary>The card's completion word, beside "Platinum" and "100%".</summary>
    public const string CompletionWord = "Mythic";

    /// <summary>"Mythic 21 / 45 original" — the header's second, thinner bar (mock pick A).</summary>
    public static string HeaderLine(XboxAchievementGroup baseGame)
    {
        ArgumentNullException.ThrowIfNull(baseGame);
        return string.Create(CultureInfo.InvariantCulture,
            $"Mythic {baseGame.Unlocked} / {baseGame.Total} original");
    }

    /// <summary>Whole-number percent of the base game done, 0 when the group is empty.</summary>
    public static double HeaderPercent(XboxAchievementGroup baseGame)
    {
        ArgumentNullException.ThrowIfNull(baseGame);
        return baseGame.Total > 0 ? baseGame.Unlocked * 100.0 / baseGame.Total : 0;
    }

    /// <summary>
    /// Whether the unlock being announced is the LAST locked member of the server's BaseGame
    /// group, so the toast can say "MYTHIC ACHIEVEMENT EARNED!" at once (owner pick: it
    /// outranks "100% COMPLETED!").
    /// </summary>
    /// <remarks>
    /// The other members' state is the SERVER's <c>unlockedAchievementIds</c> from the last
    /// fetch, not our rows — so a stale fetch (an unlock the server had not listed yet) makes
    /// this miss, never fire early. Under-fire, never false-fire: the app's standing rule for
    /// every celebration. The badge and the card wait for the server's own <c>isComplete</c>
    /// on the re-fetch the unlock triggers.
    /// </remarks>
    public static bool Completes(XboxAchievementGroup? baseGame, string justUnlockedId)
    {
        if (baseGame is null || string.IsNullOrEmpty(justUnlockedId)) return false;
        if (baseGame.IsComplete) return false; // already awarded: nothing to announce
        if (!baseGame.Contains(justUnlockedId)) return false;
        var unlocked = new HashSet<string>(baseGame.UnlockedAchievementIds, StringComparer.OrdinalIgnoreCase)
        {
            justUnlockedId,
        };
        return baseGame.AchievementIds.All(unlocked.Contains);
    }
}
