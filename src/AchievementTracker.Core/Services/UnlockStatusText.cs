namespace AchievementTracker.Core.Services;

/// <summary>
/// The Steam status-bar wording for a locally detected unlock and its later Web API
/// confirmation. Centralised so the "replace only the still-current provisional text"
/// rule is unit-testable: the provisional message otherwise lingers in the status bar
/// reading like a pending sync long after the API confirmed (owner-reported
/// 23 July 2026, Ten Chest Hunts).
/// </summary>
public static class UnlockStatusText
{
    public static string ProvisionalUnlock(string displayName) =>
        $"Achievement unlocked: {displayName}! (detected locally — syncing to Steam)";

    public static string ConfirmedUnlock(string displayName) =>
        $"Achievement unlocked: {displayName}! (synced to Steam)";

    /// <summary>
    /// Only the exact provisional message for this achievement is upgraded to the
    /// confirmed wording — a status that has since moved on is never stomped.
    /// </summary>
    public static bool ShouldReplaceWithConfirmed(string? currentStatus, string displayName) =>
        string.Equals(currentStatus, ProvisionalUnlock(displayName), StringComparison.Ordinal);
}
