namespace AchievementTracker.Core.Services;

/// <summary>
/// Game-row tooltip playtime wording shared by the Xbox and PlayStation rows.
/// Steam's row keeps its own formatting: Steam's 0 genuinely means "never played"
/// (the owned-games response always reports playtime), while here a missing or
/// zero value means the service has no playtime for the title and the tooltip
/// shows no line at all (owner decision, 25 July 2026 — no "N/A" text).
/// </summary>
public static class PlaytimeText
{
    /// <summary>
    /// The tooltip line for a stored playtime, or null when there is nothing
    /// honest to show. Wording mirrors the Steam row ("X min played" under an
    /// hour, "X.X h played" from an hour up).
    /// </summary>
    public static string? Line(int? minutes) => minutes switch
    {
        null or <= 0 => null,
        < 60 => $"{minutes} min played",
        _ => $"{minutes.Value / 60.0:0.#} h played",
    };
}
