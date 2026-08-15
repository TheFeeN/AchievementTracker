using System.Globalization;

namespace AchievementTracker.Core.Services;

/// <summary>
/// The "While you were away" digest (owner request, 31 July 2026, bundled into
/// the recap arc): unlocks DATED inside the closed period — console play the
/// app could not toast live. The window is FROZEN at launch and never advances
/// mid-session, so a console unlock that only syncs in minutes after startup
/// still joins the digest on the next Stats refresh instead of being missed
/// forever; the watermark advances only at app close.
/// </summary>
public static class AwayDigest
{
    /// <summary>The card title, or empty when there is nothing to show.</summary>
    public static string Title(DateTimeOffset? since, int count) =>
        since is null || count == 0
            ? ""
            : "While you were away - since " +
              since.Value.ToLocalTime().ToString("d MMM HH:mm", CultureInfo.InvariantCulture) +
              $": {count} unlocked";
}
