namespace AchievementTracker.Core.Services;

/// <summary>
/// Content-group header summary (owner request, 31 July 2026): counts + percent,
/// plus the score split when any row carries one (Xbox Gamerscore; other
/// platforms' rows pass null and get counts + percent only). Emits numbers only,
/// so it is platform-terminology-neutral by construction.
/// </summary>
public static class ContentGroupSummary
{
    public static (string Text, bool Complete) Compose(
        IEnumerable<(bool Unlocked, int? Gamerscore)> rows)
    {
        int total = 0, unlocked = 0, scoreEarned = 0, scoreTotal = 0;
        var hasScore = false;
        foreach (var (isUnlocked, gamerscore) in rows)
        {
            total++;
            if (isUnlocked) unlocked++;
            if (gamerscore is { } score)
            {
                hasScore = true;
                scoreTotal += score;
                if (isUnlocked) scoreEarned += score;
            }
        }

        if (total == 0) return ("", false);
        var percent = (int)Math.Round(unlocked * 100.0 / total);
        var text = $"{unlocked}/{total} ({percent}%)";
        if (hasScore) text += $" · {scoreEarned:#,0}/{scoreTotal:#,0} G";
        return (text, unlocked == total);
    }
}
