namespace AchievementTracker.Core.Xbox;

/// <summary>
/// The "Xbox: {game} active — …" status line (the 0.46.12 precedent: user-visible wording
/// lives in Core and is check-pinned). With candidate-5 poll relief the line must not
/// claim a 60-second check while the RTA-covered safety poll is actually running at the
/// stretched cadence — the covered variant says what is really happening.
/// </summary>
public static class XboxPollStatus
{
    /// <param name="activeTitleCount">
    /// How many titles presence currently reports. CR-22b (audit 2026-07 finding #10): the watcher
    /// divides its budget between them — <c>perTitleInterval = AchievementInterval() *
    /// max(1, activeTitles.Count)</c>, so "each polls at twice that interval so the aggregate
    /// request rate stays within the same budget" — but this line was only ever handed the
    /// configured setting and never the count. Signed in on console and PC with the default 60 s,
    /// each title really polls every 120 s while the status bar claimed 60 s.
    /// </param>
    /// <param name="minimumPollSeconds">
    /// <c>XboxWatcherOptions.MinimumAchievementInterval</c> in seconds. Previously hard-coded 60
    /// here; it happens to equal the default, so it was duplication rather than a live error — but
    /// it would have desynchronised silently the moment that option changed.
    /// </param>
    /// <param name="runningIsSelected">
    /// Register item 20 (owner option confirmed 13 Aug 2026): when the RUNNING title is
    /// also the SELECTED one, its name is already on screen twice more (pane header and
    /// tracking banner), so the line keeps only the state. The name stays whenever they
    /// differ — then this line is the only place the running title is visible.
    /// </param>
    public static string Line(string gameName, int configuredPollSeconds,
        bool rtaCovered, TimeSpan rtaCoveredInterval,
        int activeTitleCount = 1, int minimumPollSeconds = 60,
        bool runningIsSelected = false)
    {
        var pollSeconds = EffectivePollSeconds(
            configuredPollSeconds, activeTitleCount, minimumPollSeconds);
        // A title carrying its own colon ("Halo: Campaign Evolved") beside the "Xbox:"
        // prefix rendered two colons in one line (the second half of item 20); the
        // em-dash prefix carries that case. IsTrackingLine recognises both.
        var subject = runningIsSelected ? "" : gameName + " ";
        var prefix = subject.Contains(':') ? "Xbox - " : "Xbox: ";
        if (!rtaCovered || rtaCoveredInterval <= TimeSpan.FromSeconds(pollSeconds))
        {
            // Pre-candidate-5 wording, byte-identical in the named colon-less case: a
            // configured cadence at or above the covered floor means relief adds
            // nothing, so the honest line is the poll.
            return $"{prefix}{subject}active, checking achievements every {pollSeconds} s.";
        }

        return prefix + subject + "active, real-time unlocks connected; " +
               $"safety poll every {FormatInterval(rtaCoveredInterval)}.";
    }

    /// <summary>
    /// Whether a status line is one of ours, so the caller may safely replace it when the
    /// game stops (owner-reported 3 August 2026).
    /// </summary>
    /// <remarks>
    /// <b>This exists to stop the idle path STOMPING a real message.</b> The presence
    /// handler's nothing-playing branch never cleared the line, so the bar went on claiming
    /// "Destiny active — real-time unlocks connected" long after he had stopped. The obvious
    /// fix — always write the idle line on idle — would be worse in a quieter way: an OpenXBL
    /// outage warning, an auth prompt or a sync summary would be wiped by cadence chatter the
    /// moment presence went quiet. Only a line this class produced may be overwritten.
    /// </remarks>
    public static bool IsTrackingLine(string? line) =>
        line is not null
        && (line.StartsWith("Xbox: ", StringComparison.Ordinal)
            // The colon-bearing-title form (item 20): "Xbox — Halo: Campaign Evolved
            // active — …" avoids the double colon the ordinary prefix would render.
            || line.StartsWith("Xbox - ", StringComparison.Ordinal))
        && line.Contains(" active, ", StringComparison.Ordinal);

    /// <summary>
    /// The ownership rule for a coverage-change repaint (audit `U-STATUSBLANK`, both
    /// passes; LOW after Codex): the repaint used to write unconditionally, so a routine
    /// socket drop BLANKED whatever was in the status bar — an unlock announcement, a
    /// sync summary, an error. Returns the line to write, or null to leave the bar alone.
    /// </summary>
    /// <remarks>
    /// The 3 August 2026 rule ("only a line this class produced may be overwritten"),
    /// extended to the coverage path: a repaint may land only on an empty bar or on a
    /// line the tracking subsystem itself wrote — the "Xbox: … active" shape above or a
    /// bare <see cref="Services.SnapshotStatusText.TrackingNote"/> (which
    /// <see cref="Services.SnapshotStatusText.IsTrackingNote"/> recognises; Codex flagged
    /// that <see cref="IsTrackingLine"/> alone misses those, so the audit's own suggested
    /// guard would never have fired). On coverage LOSS (an empty note) an owned line
    /// falls back to the caller's neutral text rather than blanking — which also closes
    /// the OLDER stomp this branch carried before the arc — an empty bar stays empty,
    /// and foreign text survives in both directions.
    /// </remarks>
    /// <param name="note">The tracking subsystem's new line; empty means coverage loss.</param>
    /// <param name="neutral">What replaces an owned line on loss — never written unasked.</param>
    public static string? CoverageRepaint(string? current, string note, string neutral)
    {
        var owned = string.IsNullOrEmpty(current)
            || IsTrackingLine(current)
            || Services.SnapshotStatusText.IsTrackingNote(current);
        if (!owned) return null;
        // XBX-15: the snapshot on screen is still partial, so its caveat stays with the new note.
        if (note.Length > 0)
            return Services.SnapshotStatusText.HasPartialNote(current)
                ? note + Services.SnapshotStatusText.PartialNote(false)
                : note;
        if (string.IsNullOrEmpty(current)) return null;
        // XBX-15 with the 0.52.66 rule: a partial line loses its stale claim but keeps its
        // caveat, the owner's only trace that nothing was pruned; the neutral line would drop it.
        return Services.SnapshotStatusText.HasPartialNote(current)
            ? Services.SnapshotStatusText.PartialCaveat
            : neutral;
    }

    /// <summary>
    /// The real per-title poll cadence: the configured value floored at the watcher's minimum,
    /// then multiplied by the number of active titles the watcher is dividing its budget between.
    /// </summary>
    /// <remarks>
    /// Shared so the status line and the per-game tracking note cannot drift apart. CR-22b existed
    /// precisely because two readers of one setting disagreed; adding a second copy of this
    /// arithmetic would have re-created it.
    /// </remarks>
    public static int EffectivePollSeconds(
        int configuredPollSeconds, int activeTitleCount = 1, int minimumPollSeconds = 60) =>
        Math.Max(minimumPollSeconds, configuredPollSeconds) * Math.Max(1, activeTitleCount);

    /// <summary>
    /// Whole minutes read as "5 min"; anything else stays in seconds ("90 s"). Shared with
    /// <c>XboxPresenceRtaStatus</c> rather than copied — the CR-22b lesson recorded above is
    /// exactly what a second copy of this would re-create.
    /// </summary>
    public static string FormatInterval(TimeSpan interval) =>
        interval >= TimeSpan.FromMinutes(1) && interval.Ticks % TimeSpan.TicksPerMinute == 0
            ? $"{(long)interval.TotalMinutes} min"
            : $"{(long)interval.TotalSeconds} s";
}
