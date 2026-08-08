namespace AchievementTracker.Core.Services;

/// <summary>
/// Wording for the game pane header's play-time block (owner request, 8 August 2026):
/// the title's total hours on top — visible whenever the service has reported any —
/// and a live session line underneath only while that game is being tracked. The owner
/// chose the order himself: the total is the line that can always be there, so it must
/// not move when the session line comes and goes.
/// </summary>
public static class HeaderPlaytime
{
    /// <summary>
    /// "48.2 h total" / "42 min total", or null when the service has no playtime for
    /// the title (the 25 July 2026 rule: no line beats "N/A"; Steam's genuine 0 also
    /// hides — "0 min total" on a never-played game says nothing the empty space
    /// doesn't). Number formatting mirrors <see cref="PlaytimeText"/>.
    /// </summary>
    public static string? TotalLine(int? minutes) => minutes switch
    {
        null or <= 0 => null,
        < 60 => $"{minutes} min total",
        _ => $"{minutes.Value / 60.0:0.#} h total",
    };

    /// <summary>
    /// "Session 42 min" for the live tracked session. Sub-minute reads "&lt;1 min" (an
    /// honest "just started" rather than a jittery seconds counter on a 1 s clock);
    /// an exact hour reads "2 h", never "2 h 0 min" (the SessionCard rule).
    /// </summary>
    public static string SessionLine(TimeSpan active)
    {
        if (active < TimeSpan.FromMinutes(1)) return "Session <1 min";
        var minutes = (long)active.TotalMinutes;
        if (minutes < 60) return $"Session {minutes} min";
        var hours = minutes / 60;
        var remainder = minutes % 60;
        return remainder == 0 ? $"Session {hours} h" : $"Session {hours} h {remainder} min";
    }

    /// <summary>
    /// The session line for a pane's selected game, or null. Three gates, each an owner
    /// rule: the platform must hold a session, it must be ACTIVE (a dormant session is
    /// not "currently playing", which is the whole reasoning behind the line hiding),
    /// and it must be the game the pane is actually showing. The time shown is
    /// <see cref="SessionRecorder.Active.ActiveFor"/> — dormant gaps excluded, matching
    /// what the recap will eventually report. Key comparison is case-insensitive to
    /// match the platforms' own row matching (Xbox title ids arrive in mixed case).
    /// </summary>
    public static string? SessionLineFor(
        SessionRecorder.Active? session, string? selectedKey, DateTimeOffset now) =>
        session is { ActiveSince: not null }
        && selectedKey is not null
        && session.GameKey.Equals(selectedKey, StringComparison.OrdinalIgnoreCase)
            ? SessionLine(session.ActiveFor(now))
            : null;
}
