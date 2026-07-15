namespace AchievementTracker.Core.Xbox;

/// <summary>
/// Formats the Xbox account-badge hover tooltip. Kept in Core so the exact hover
/// text is unit-testable without constructing a WPF view model. The compact form
/// shows only the formatted Gamerscore plus its "G" suffix (for example,
/// "343,005 G"); there is no "Gamerscore:" prefix.
/// </summary>
public static class XboxAccountSummary
{
    /// <summary>
    /// The tooltip text for the cached Gamerscore, or a sync prompt when no score
    /// has been cached yet. The score source and hover behaviour are unchanged.
    /// </summary>
    public static string Format(int? gamerscore) =>
        gamerscore is { } score ? $"{score:N0} G" : "Sync to update";
}
