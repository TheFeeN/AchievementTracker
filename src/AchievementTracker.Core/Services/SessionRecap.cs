using System.Globalization;

namespace AchievementTracker.Core.Services;

/// <summary>A game row's counts at a moment in time; Score is Xbox Gamerscore, null elsewhere.</summary>
/// <param name="HasPlatinum">
/// Whether the account holds this game's platinum at this moment. PlayStation only; null
/// everywhere else, and null on PlayStation means "not known", never "no".
/// </param>
/// <param name="CompleteGroups">
/// Labels of the title's content groups that are fully unlocked at this moment. Null means
/// "not applicable or not known" — never "none" — so a platform or title without an honest
/// split can never look as though a group was just finished.
/// </param>
public sealed record SessionSnapshot(
    int Unlocked,
    int Total,
    int? Score,
    bool? HasPlatinum = null,
    IReadOnlySet<string>? CompleteGroups = null);

/// <summary>One finished play session, ready for the Stats card.</summary>
public sealed record SessionRecap(
    string Platform,
    string GameName,
    DateTimeOffset StartedAt,
    DateTimeOffset EndedAt,
    int UnlocksEarned,
    int? ScoreEarned,
    double CompletionBefore,
    double CompletionAfter)
{
    /// <summary>
    /// Time actually IN the game, with every dormant gap subtracted (owner decision,
    /// 2 August 2026: "don't count the dormant gaps").
    /// </summary>
    /// <remarks>
    /// <b>This is NOT <c>EndedAt - StartedAt</c> any more.</b> A session can now go dormant —
    /// the app closed with the game running, or the game closed and restarted — and be
    /// revived, so the wall-clock span between the bookends includes time the owner was not
    /// playing. <see cref="StartedAt"/> and <see cref="EndedAt"/> remain the true bookends
    /// because they answer "when did I play", which the card's date line needs; this answers
    /// "for how long", which is a different question and now has its own value.
    /// </remarks>
    public TimeSpan Duration { get; init; }

    /// <summary>
    /// The platform key this session was recorded against (Steam app id, Xbox title id, PSN
    /// npCommunicationId), or null for a recap built without one.
    /// </summary>
    /// <remarks>
    /// Added for the exported card (0.51.11), which needs the game's LIFETIME figures and so
    /// has to find the library row again. Recovering that row by matching
    /// <see cref="GameName"/> would be wrong twice over — two titles can share a name in one
    /// library, and this name may have come from the cache rather than the row. The recorder
    /// already holds the exact key, so it carries it through instead. Init-only and optional
    /// deliberately: the positional shape stays source-compatible with every existing caller.
    /// </remarks>
    public string? GameKey { get; init; }

    /// <summary>
    /// True only when the platinum was earned DURING this session (owner request, 2 August
    /// 2026). A platinum already held when the session began is not news and says nothing
    /// here — it belongs in the card's all-time half instead.
    /// </summary>
    public bool PlatinumEarned { get; init; }

    /// <summary>
    /// Content groups finished DURING this session — "Base game", "Added after launch".
    /// Empty unless the session itself completed one.
    /// </summary>
    /// <remarks>
    /// Same rule as <see cref="PlatinumEarned"/>: a group already complete when the session
    /// began is not news, and a session with no baseline cannot prove anything is new.
    /// </remarks>
    public IReadOnlyList<string> GroupsCompleted { get; init; } = [];
}

/// <summary>
/// One play session per platform, seeded from the presence signals the watchers already
/// raise and diffing the game row's cached counts between its two ends.
/// </summary>
/// <remarks>
/// <para>
/// <b>Sessions survive interruption (owner request, 2 August 2026).</b> A session does not
/// end the moment its signal disappears; it goes DORMANT and can be revived by anything
/// proving the same game is still being played. Two things interrupt one, and they are the
/// same mechanism: the app closing while the game runs, and the game closing while the app
/// runs. Revival is repeatable — five Destiny error-code restarts in an evening are ONE
/// session, not six.
/// </para>
/// <para>
/// The trigger was real: the app was closed for a build while TheFeeN_ was mid-session, and an
/// hour of play and an unlock went unrecorded.
/// </para>
/// <para>
/// <b>Three rules make it honest.</b> A dormant session finalises at the moment it went
/// dormant — its last heartbeat — never at the moment the window expired, so closing a game
/// at 21:04 and never returning ends the session at 21:04. Dormant gaps are subtracted from
/// the duration, so error-code limbo is not counted as play. And the silence rule is applied
/// to the MERGED session, so a four-minute fragment inside a three-hour evening is not binned
/// on its own.
/// </para>
/// <para>
/// The window is supplied per call rather than stored, because it is an owner setting that
/// can change mid-session; <see cref="TimeSpan.Zero"/> restores the original
/// die-on-disappearance behaviour exactly.
/// </para>
/// </remarks>
public sealed class SessionRecorder
{
    /// <summary>
    /// How long a session with NOTHING earned must last before it is worth reporting.
    /// </summary>
    /// <remarks>
    /// Ten minutes originally, to swallow menu checks and false starts. **Three from
    /// 2 August 2026, on the owner's decision**, and the reasoning is that the surrounding
    /// machinery changed underneath it: the recap now PERSISTS across a restart (0.51.32)
    /// and sessions RESUME after an interruption (0.51.30), so a short session is no longer
    /// a thing that quietly vanishes — it is a thing he can still look at. The cost of
    /// reporting a slightly-too-short session is now much lower than the cost of losing a
    /// real one. A session with any unlock at all reports regardless of length; this
    /// threshold only ever governs EMPTY ones.
    /// </remarks>
    public static readonly TimeSpan EmptySessionSilence = TimeSpan.FromMinutes(3);

    /// <param name="Accumulated">Active time banked from earlier stretches, excluding the current one.</param>
    /// <param name="ActiveSince">When the current active stretch began, or null while dormant.</param>
    /// <param name="DormantSince">
    /// The last moment the session was known alive. Null while active. This is the honest end
    /// time if the session is never revived.
    /// </param>
    public sealed record Active(
        string GameKey,
        string GameName,
        DateTimeOffset StartedAt,
        SessionSnapshot? Baseline,
        TimeSpan Accumulated,
        DateTimeOffset? ActiveSince,
        DateTimeOffset? DormantSince)
    {
        /// <summary>Total in-game time as at <paramref name="now"/>, dormant gaps excluded.</summary>
        public TimeSpan ActiveFor(DateTimeOffset now) =>
            Accumulated + (ActiveSince is { } since && now > since ? now - since : TimeSpan.Zero);
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Active> _active = new(StringComparer.Ordinal);

    /// <summary>Every session currently held, active or dormant — for persisting across a restart.</summary>
    public IReadOnlyDictionary<string, Active> Sessions
    {
        get { lock (_gate) { return new Dictionary<string, Active>(_active, StringComparer.Ordinal); } }
    }

    /// <summary>
    /// Restores a session persisted by a previous run. Never overwrites a live one, so a
    /// restore arriving after play has already resumed cannot rewind it.
    /// </summary>
    public void Restore(string platform, Active session)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (_gate)
        {
            if (!_active.ContainsKey(platform)) _active[platform] = session;
        }
    }

    /// <summary>
    /// Reports a platform's current active game (null = nothing running). Idempotent while
    /// the game is unchanged. Returns a finished recap when a session has genuinely ended —
    /// which, with a resume window, may be several calls after the game disappeared.
    /// </summary>
    /// <param name="resumeWindow">
    /// How long a session may stay dormant before it is finalised. Zero ends sessions the
    /// moment their signal disappears, exactly as before this existed.
    /// </param>
    public SessionRecap? Observe(
        string platform, string? gameKey, string? gameName,
        Func<string, SessionSnapshot?> snapshotOf, DateTimeOffset now,
        TimeSpan resumeWindow = default)
    {
        lock (_gate)
        {
            _active.TryGetValue(platform, out var held);

            // The same game again: keep the heartbeat alive, and revive it if it was dormant.
            if (held is not null && gameKey is not null
                && gameKey.Equals(held.GameKey, StringComparison.Ordinal))
            {
                // Late baseline (0.51.5, owner decision "adopt it late"): every platform
                // watcher starts before its library finishes loading, so a game already
                // running at app start is reported while the in-memory rows are still
                // empty and there is nothing to snapshot. A null baseline is not
                // harmless — Build() then reports 0 unlocks and a 0% "before" no matter
                // what was really earned, and the silence rule discards short sessions
                // on that fabricated zero. Take the counts on a later report instead.
                // Never overwrite a baseline already taken: the "before" must stay the
                // earliest state actually observed, so this can only ever fill a gap.
                var baseline = held.Baseline ?? snapshotOf(gameKey);
                _active[platform] = held with
                {
                    Baseline = baseline,
                    // Time is banked on EVERY observation rather than only when the session
                    // goes dormant, which makes ActiveSince double as the heartbeat: it is
                    // always the last moment the session was known alive. That is what lets a
                    // restore after a crash — where nothing got to run a shutdown path —
                    // finalise at the truth instead of guessing.
                    Accumulated = held.ActiveFor(now),
                    // Reviving starts a NEW active stretch; the dormant gap is simply never
                    // added to Accumulated, which is what excludes it from the duration.
                    ActiveSince = now,
                    DormantSince = null,
                };
                return null;
            }

            SessionRecap? recap = null;
            if (held is not null)
            {
                // Going dormant is not ending. The session is banked with its active time so
                // far and the moment it stopped being alive, and only becomes a recap once
                // the window has passed — or immediately, if a DIFFERENT game has started,
                // since that proves the old one is over.
                var startingDifferentGame = gameKey is not null;
                var dormant = held with
                {
                    Accumulated = held.ActiveFor(now),
                    ActiveSince = null,
                    DormantSince = held.DormantSince ?? now,
                };

                if (!startingDifferentGame && resumeWindow > TimeSpan.Zero
                    && now - dormant.DormantSince!.Value < resumeWindow)
                {
                    _active[platform] = dormant;
                    return null;
                }

                _active.Remove(platform);
                // Finalised at the dormant stamp, NEVER at now: the session ended when the
                // game did, not when the timer gave up waiting for it.
                recap = Build(platform, dormant, snapshotOf(dormant.GameKey),
                    dormant.DormantSince!.Value);
            }

            if (gameKey is not null)
            {
                _active[platform] = new Active(
                    gameKey, gameName ?? gameKey, now, snapshotOf(gameKey),
                    TimeSpan.Zero, now, null);
            }

            return recap;
        }
    }

    private static SessionRecap? Build(
        string platform, Active active, SessionSnapshot? end, DateTimeOffset now)
    {
        var unlocks = end is not null && active.Baseline is not null
            ? Math.Max(0, end.Unlocked - active.Baseline.Unlocked)
            : 0;
        int? score = end?.Score is { } endScore && active.Baseline?.Score is { } baseScore
            ? Math.Max(0, endScore - baseScore)
            : null;
        // The silence rule judges the MERGED session's active time, not the last fragment:
        // a four-minute stretch inside a three-hour evening must not be binned on its own.
        var played = active.ActiveFor(now);
        if (played < EmptySessionSilence && unlocks == 0 && (score ?? 0) == 0)
            return null;

        static double Completion(SessionSnapshot? snap) =>
            snap is { Total: > 0 } ? snap.Unlocked * 100.0 / snap.Total : 0;
        return new SessionRecap(
            platform, active.GameName, active.StartedAt, now, unlocks, score,
            Completion(active.Baseline), Completion(end ?? active.Baseline))
        {
            Duration = played,
            GameKey = active.GameKey,
            // Earned DURING the session, so it needs both ends: held now and not held at the
            // baseline. A null baseline (the game was already running at app start) cannot
            // prove the platinum is new, so it does not claim one.
            PlatinumEarned = end?.HasPlatinum == true && active.Baseline?.HasPlatinum == false,
            // Finished DURING the session, so both ends are required. A null baseline — the
            // game was already running when the app started — proves nothing was new.
            GroupsCompleted = end?.CompleteGroups is { } done && active.Baseline?.CompleteGroups is { } before
                ? [.. done.Where(g => !before.Contains(g))]
                : [],
        };
    }
}

/// <summary>The card's wording, platform-terminology-correct and checkable.</summary>
public static class SessionRecapText
{
    public static string Title(SessionRecap recap) =>
        $"Last session — {recap.GameName} ({recap.Platform})";

    public static IReadOnlyList<string> Lines(SessionRecap recap)
    {
        var lines = new List<string>
        {
            $"Played for {DurationText(recap.Duration)}",
        };
        var word = recap.Platform == "PlayStation" ? "trophies earned" : "achievements unlocked";
        var earned = $"{recap.UnlocksEarned} {word}";
        if (recap.ScoreEarned is { } score && score > 0) earned += $" · +{score:N0} G";
        lines.Add(earned);
        if (Math.Abs(recap.CompletionAfter - recap.CompletionBefore) >= 0.05)
        {
            lines.Add(string.Create(CultureInfo.InvariantCulture,
                $"Completion {recap.CompletionBefore:0.#}% → {recap.CompletionAfter:0.#}%"));
        }

        return lines;
    }

    public static string DurationText(TimeSpan duration) =>
        duration.TotalHours >= 1
            ? $"{(int)duration.TotalHours} h {duration.Minutes} min"
            : $"{Math.Max(1, (int)Math.Round(duration.TotalMinutes))} min";
}
