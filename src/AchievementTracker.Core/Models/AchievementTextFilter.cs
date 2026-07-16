namespace AchievementTracker.Core.Models;

/// <summary>
/// Pure local text matching for a selected game's achievement/trophy list.
/// Callers deliberately pass the displayed name and description so masked
/// hidden content cannot be discovered through search.
/// </summary>
public static class AchievementTextFilter
{
    public static bool Matches(string? query, string? displayedName, string? displayedDescription)
    {
        var term = query?.Trim();
        if (string.IsNullOrEmpty(term)) return true;

        return (displayedName?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false) ||
               (displayedDescription?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false);
    }
}
