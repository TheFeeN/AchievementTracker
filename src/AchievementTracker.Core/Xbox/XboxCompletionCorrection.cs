namespace AchievementTracker.Core.Xbox;

/// <summary>
/// Evidence gate for the one deliberate exception to the Xbox library no-shrink
/// rule (owner-found 22 July 2026): Xbox's title history can claim more
/// achievements than actually exist — Murdered: Soul Suspect (Xbox 360) reports
/// 49 while exactly 48 exist worth the full 1000 G — and the 360 definitions
/// endpoint returns nothing to refute it, so the inflated total sticks forever
/// and a fully completed game shows as one-remaining. When a snapshot proves
/// completion, the earned count IS the total and may correct downward.
/// </summary>
public static class XboxCompletionCorrection
{
    /// <summary>
    /// True only when the claimed total is provably inflated: every returned
    /// achievement is unlocked, the title's entire Gamerscore is earned, and the
    /// returned achievements account for every point the service says exists —
    /// a genuine extra achievement worth anything would leave a score gap.
    /// </summary>
    public static bool ShouldCorrect(
        XboxSnapshot snapshot, int scoreEarned, int scoreTotal, int claimedTotal)
    {
        if (snapshot.Defs.Count == 0 || snapshot.Defs.Count >= claimedTotal) return false;
        if (scoreTotal <= 0 || scoreEarned != scoreTotal) return false;
        if (snapshot.PlayerState.Count != snapshot.Defs.Count) return false;
        if (snapshot.PlayerState.Values.Any(state => !state.Unlocked)) return false;
        return snapshot.Defs.Sum(def => def.Gamerscore) == scoreTotal;
    }
}
