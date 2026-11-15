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

    /// <summary>
    /// True when this session has already produced a card and this one supersedes it
    /// (owner design, 2 August 2026).
    /// </summary>
    /// <remarks>
    /// A session can now report more than once: a provisional card appears after 90 seconds
    /// of quiet, and every later revival-then-quiet produces an updated one. The card itself
    /// does not care — it simply shows the latest truth — but the ANNOUNCEMENT does, which is
    /// why this exists: the toast fires only for the first card of a session, or a Destiny
    /// error-code restart would toast every ~90 seconds all evening. The three-minute silence
    /// rule cannot suppress those, because it only ever bins sessions with nothing earned.
    /// </remarks>
    public bool IsRevision { get; init; }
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

    /// <summary>
    /// How long a session must stay quiet before it reports PROVISIONALLY, while still being
    /// resumable (owner request, 2 August 2026: ninety seconds, fixed).
    /// </summary>
    /// <remarks>
    /// <b>This knowingly reverses the earlier decision that no card appears until the session
    /// is final.</b> The owner's reasoning: *"Even if I plan to resume within the 10 min
    /// timer, I think one should still be generated in case I am ending. As we have no
    /// distinction on if I am ending or not."* — the app cannot tell "stopped for the night"
    /// from "back in two minutes", so it now answers the common case early and corrects
    /// itself if play resumes. No setting: fixed at ninety seconds, with a slider deferred
    /// until he asks for one.
    /// <para>
    /// A shorter resume window simply wins: with the window at one minute the session is
    /// already final before this delay elapses, and the card appears then. This only ever
    /// matters while the window outlasts it.
    /// </para>
    /// </remarks>
    public static readonly TimeSpan ProvisionalRecapDelay = TimeSpan.FromSeconds(90);

    /// <param name="Accumulated">Active time banked from earlier stretches, excluding the current one.</param>
    /// <param name="ActiveSince">When the current active stretch began, or null while dormant
    /// or suspended. While active it doubles as the HEARTBEAT — every same-game observation
    /// banks time and re-stamps it, so it is always the last moment the session was known
    /// alive (which is what the header line's freshness bound reads).</param>
    /// <param name="DormantSince">
    /// The last moment the session was known alive. Null while active. This is the honest end
    /// time if the session is never revived.
    /// <para>
    /// A session with BOTH <paramref name="ActiveSince"/> and <paramref name="DormantSince"/>
    /// null is SUSPENDED (audit `U-TIMERRUNSON`, owner decision 9 Aug 2026): tracking was
    /// knowingly stopped — auto-sync paused, a reconfigure tear-down, terminal auth — so the
    /// clock is stopped and the header line hides, but no quit was witnessed, so the resume
    /// window must not run and <see cref="Tick"/> must not finalise it. The next real
    /// observation decides the truth: the same game revives the clock, anything else starts
    /// ordinary dormancy from that moment.
    /// </para>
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

        /// <summary>
        /// Whether THIS dormant stretch has already reported. Reset on every revival, so a
        /// session that resumes and stops again reports afresh with the newer figures.
        /// </summary>
        /// <remarks>
        /// It is also what stops the same card being emitted twice: once the provisional has
        /// gone out, the window expiring produces a card built from the same dormant stamp and
        /// the same counts, so finalisation stays silent instead of replacing the card with an
        /// identical one and re-arming the unseen dot.
        /// </remarks>
        public bool RecapEmitted { get; init; }

        /// <summary>
        /// Whether this SESSION has ever reported. Never reset, including across a revival —
        /// it is what makes a later card a revision, and revisions do not announce themselves.
        /// </summary>
        public bool RecapEverEmitted { get; init; }

        /// <summary>
        /// The library figures the provisional card of THIS dormant stretch was built from
        /// (code review STO-17, 15 November 2026). Null when none went out, or when the session
        /// was restored after a restart (not persisted: finalisation then stays silent, as before).
        /// </summary>
        public SessionSnapshot? EmittedEnd { get; init; }
    }

    /// <summary>
    /// Whether two library snapshots would build the same card (STO-17): the counts, the score,
    /// the platinum and the completed groups.
    /// </summary>
    internal static bool SameFacts(SessionSnapshot? a, SessionSnapshot? b) =>
        a is null || b is null
            ? a is null && b is null
            : a.Unlocked == b.Unlocked && a.Total == b.Total && a.Score == b.Score
              && a.HasPlatinum == b.HasPlatinum
              && (a.CompleteGroups ?? new HashSet<string>()).SetEquals(b.CompleteGroups ?? new HashSet<string>());

    private readonly object _gate = new();
    private readonly Dictionary<string, Active> _active = new(StringComparer.Ordinal);

    /// <summary>Every session currently held, active or dormant — for persisting across a restart.</summary>
    public IReadOnlyDictionary<string, Active> Sessions
    {
        get { lock (_gate) { return new Dictionary<string, Active>(_active, StringComparer.Ordinal); } }
    }

    /// <summary>One platform's held session (active or dormant), or null. For per-second
    /// consumers — <see cref="Sessions"/> copies the whole dictionary per read.</summary>
    public Active? CurrentSession(string platform)
    {
        lock (_gate) { return _active.TryGetValue(platform, out var held) ? held : null; }
    }

    /// <summary>
    /// Marks a platform's ACTIVE session as knowingly blind — auto-sync paused, the watcher
    /// torn down for a reconfigure, or a terminal auth failure — banking the time actually
    /// witnessed and stopping the clock (audit `U-TIMERRUNSON`, owner decision 9 Aug 2026:
    /// "hide + suspend the recorder"). Before this, pausing mid-session left the header
    /// timer climbing a minute per minute while the app said nothing was playing, and the
    /// blind interval was later banked into the recap's duration.
    /// <para>
    /// Deliberately NOT <c>Observe(null)</c> — that fabricates a quit the app never
    /// witnessed and starts the resume window (the option the owner rejected). The session
    /// stays held in the suspended state (see <see cref="Active.DormantSince"/>); a dormant
    /// session is left alone (its window was already running and continues on the UI
    /// clock), and no session is a no-op.
    /// </para>
    /// </summary>
    public void SuspendTracking(string platform, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_active.TryGetValue(platform, out var held) && held.ActiveSince is not null)
            {
                _active[platform] = held with
                {
                    // Bank exactly what was witnessed up to this moment; the suspended
                    // stretch that follows is never added, which is what keeps the
                    // eventual recap's duration honest.
                    Accumulated = held.ActiveFor(now),
                    ActiveSince = null,
                };
            }
        }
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
    /// Re-identifies a held session without ending it (0.54.8). A no-op unless the platform's
    /// session is keyed by <paramref name="fromKey"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// PlayStation presence names a game by its store id (CUSA/PPSA) while the library keys it
    /// by its trophy set (NPWR), and the two are joined by a name match against the library
    /// rows. A title Sony has not listed yet has no row, so its session starts under the
    /// presence id; when the activity poll lists it a minute later the matched key changes,
    /// and <see cref="Observe"/> — which can only read a changed key as a DIFFERENT game —
    /// ended the stub (a false "stopped tracking") and started a new session late, with the
    /// trophies earned in between folded into its baseline (owner-reported 22 August 2026:
    /// the PlayStation shape of the Xbox defect <c>0.54.7</c> closed).
    /// </para>
    /// <para>
    /// Everything about the session survives the re-key: its start, its banked time, whether
    /// it is active, dormant or suspended, and a baseline already taken. Only a MISSING
    /// baseline is filled, from the new key, because the new key is the first one the library
    /// can answer for — the same late-adoption rule as the same-game path, applied at the
    /// moment an answer first exists.
    /// </para>
    /// </remarks>
    public void Rekey(string platform, string fromKey, string toKey, string? gameName,
        Func<string, SessionSnapshot?> snapshotOf)
    {
        ArgumentNullException.ThrowIfNull(snapshotOf);
        lock (_gate)
        {
            if (!_active.TryGetValue(platform, out var held)
                || !held.GameKey.Equals(fromKey, StringComparison.Ordinal)
                || toKey.Equals(fromKey, StringComparison.Ordinal))
            {
                return;
            }

            _active[platform] = held with
            {
                GameKey = toKey,
                GameName = gameName ?? held.GameName,
                Baseline = held.Baseline ?? snapshotOf(toKey),
            };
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
                    // Late NAME, the baseline's sibling (owner-reported 6 Aug 2026): a
                    // session that began before its title could be named — "App 3749720"
                    // for a store-lagged free-to-play launch, or a restored chain carrying
                    // a pre-fix name — kept that first name for its whole life, so every
                    // revision and its history entry stayed misnamed even while the banner
                    // showed the real one. A later report's non-null name is strictly
                    // better information: adopt it.
                    GameName = gameName ?? held.GameName,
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
                    // A new stretch may report again — with more time and any unlocks earned
                    // since — so this dormant stretch's card is no longer the last word.
                    // RecapEverEmitted deliberately survives: the NEXT card is a revision.
                    RecapEmitted = false,
                    EmittedEnd = null,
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
                    // Still resumable — but quiet long enough to be worth reporting anyway.
                    return HoldDormant(platform, dormant, snapshotOf, now);
                }

                var end = snapshotOf(dormant.GameKey);
                if (!startingDifferentGame && !CanReport(dormant, end))
                {
                    // The same guard the tick path uses — ONE rule, so the two report paths
                    // cannot drift apart (the 0.51.36 lesson). A DIFFERENT game starting is
                    // the one case that cannot hold: the platform's single slot is about to
                    // be taken and there is nowhere to keep the old session, so that case
                    // deliberately keeps the previous behaviour.
                    _active[platform] = dormant;
                    return null;
                }

                _active.Remove(platform);
                // Finalised at the dormant stamp, NEVER at now: the session ended when the
                // game did, not when the timer gave up waiting for it. Silent if the
                // provisional already said exactly this.
                recap = Finalise(platform, dormant, end);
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

    /// <summary>
    /// Advances the clock for sessions nothing else will report on (owner request,
    /// 2 August 2026). Returns any cards that just became due.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Dormant sessions need a pump, and before this they did not have one.</b> Xbox and
    /// PlayStation report presence on a fixed cadence, so a dormant session there is looked at
    /// again every 30–60 seconds. <b>Steam does not:</b> its watcher raises
    /// <c>RunningGameChanged</c> only when the running app id CHANGES, so a Steam game closing
    /// produces exactly ONE idle report. Since 0.51.30 gave sessions a resume window, that one
    /// report only makes the session dormant — and nothing ever looked at it again, so the card
    /// did not appear until another Steam game was launched. This is called on a timer, so
    /// every platform's dormant session reaches its provisional card and its expiry on time.
    /// </para>
    /// <para>
    /// ACTIVE sessions are deliberately untouched: only a real presence report may end one,
    /// and treating a silent tick as "nothing is running" would bank a dormant gap for a game
    /// that never stopped.
    /// </para>
    /// </remarks>
    /// <param name="snapshotOf">
    /// Takes the platform as well as the key, because a tick can advance sessions on more
    /// than one platform and each reads a different library.
    /// </param>
    public IReadOnlyList<SessionRecap> Tick(
        Func<string, string, SessionSnapshot?> snapshotOf, DateTimeOffset now, TimeSpan resumeWindow)
    {
        ArgumentNullException.ThrowIfNull(snapshotOf);
        List<SessionRecap>? due = null;
        lock (_gate)
        {
            foreach (var platform in _active.Keys.ToList())
            {
                var held = _active[platform];
                if (held.DormantSince is not { } since) continue;

                var forPlatform = platform;
                SessionSnapshot? Snapshot(string key) => snapshotOf(forPlatform, key);

                SessionRecap? recap;
                if (resumeWindow <= TimeSpan.Zero || now - since >= resumeWindow)
                {
                    var end = Snapshot(held.GameKey);
                    // The confirmed session-recap-1 path. Hold rather than finalise while the
                    // library cannot answer: finalising here removes the session, so the
                    // fabricated zero would be persisted with nothing left to correct it.
                    if (!CanReport(held, end)) continue;
                    _active.Remove(platform);
                    recap = Finalise(platform, held, end);
                }
                else
                {
                    recap = HoldDormant(platform, held, Snapshot, now);
                }

                if (recap is not null) (due ??= []).Add(recap);
            }
        }

        return due ?? (IReadOnlyList<SessionRecap>)[];
    }

    /// <summary>
    /// Keeps a dormant session held, reporting it provisionally once it has been quiet for
    /// <see cref="ProvisionalRecapDelay"/>. Caller must hold the gate.
    /// </summary>
    private SessionRecap? HoldDormant(
        string platform, Active dormant, Func<string, SessionSnapshot?> snapshotOf, DateTimeOffset now)
    {
        if (dormant.RecapEmitted || now - dormant.DormantSince!.Value < ProvisionalRecapDelay)
        {
            _active[platform] = dormant;
            return null;
        }

        // Marked whether or not a card actually results: the silence rule can refuse an empty
        // session, and re-asking every tick would build the same refusal over and over. The
        // moment has passed for this stretch either way, and a revival resets it.
        var end = snapshotOf(dormant.GameKey);
        if (!CanReport(dormant, end))
        {
            // Held UNMARKED so the next tick tries again — marking it here would spend the
            // session's one provisional report on a card that could not be built.
            _active[platform] = dormant;
            return null;
        }

        var wasReported = dormant.RecapEverEmitted;
        _active[platform] = dormant with { RecapEmitted = true, RecapEverEmitted = true, EmittedEnd = end };
        // Built at the dormant stamp, exactly as a final card is — the session is being
        // reported as though it ended when it went quiet, which is what makes the provisional
        // card and the final one identical when play does not resume.
        return Reported(platform, dormant, end, wasReported);
    }

    /// <summary>
    /// Whether a session can be reported HONESTLY right now: either the library answered for
    /// its game, or there is no baseline to measure against anyway.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This is the mirror of the 0.51.5 baseline gap, at the other end of the session</b> —
    /// and the third appearance of one shape, "a consumer runs before the library rows exist"
    /// (0.51.5, then 0.51.40's blank restored card, now this). There it was a null BASELINE
    /// fabricating a 0% "before"; here it is a null END fabricating ZERO UNLOCKS, which is
    /// worse: <see cref="Build"/>'s silence rule then bins a genuinely EARNED session as a
    /// quiet ending on that fabricated zero, <c>ReportRecap</c> persists the zeroed facts, and
    /// nothing downstream ever recomputes a delta — <c>RefreshRecapHistory</c> re-decorates a
    /// stored recap, it does not rebuild one.
    /// </para>
    /// <para>
    /// Confirmed reachable (audit round 2, <c>session-recap-1</c>, independently verified):
    /// the one-second UI clock is started in <c>MainViewModel</c>'s CONSTRUCTOR, and Steam's
    /// startup path awaits its live provider before populating the library rows, where Xbox
    /// and PlayStation paint cached rows synchronously first. A restored Steam session already
    /// past its resume window is therefore due on a tick that lands while the rows are empty.
    /// </para>
    /// <para>
    /// <b>Holding costs no accuracy, which is what makes this right rather than a compromise:</b>
    /// every card is built at the DORMANT STAMP, so a session reported three seconds or three
    /// minutes later produces the identical card. The deliberate trade is that a game which has
    /// permanently left the library never reports at all — silence rather than a wrong card,
    /// the same "withhold rather than fabricate" doctrine as the lower-bound Xbox total that
    /// draws no ring and 0.51.40's lifetime tile that hides instead of printing a zero.
    /// </para>
    /// </remarks>
    private static bool CanReport(Active session, SessionSnapshot? end) =>
        end is not null || session.Baseline is null;

    /// <summary>
    /// The last word on a session, or null when the provisional already said it. Caller must
    /// hold the gate and must already have removed the session.
    /// </summary>
    /// <remarks>
    /// Code review STO-17 (owner default: "when counts change after a provisional recap, the
    /// final card replaces it silently", the 3 August "revisions are silent" rule): an unlock
    /// that reached the library row after the provisional card (a late poll, a Steam
    /// confirmation, a manual Sync) used to be lost for good. The final card now goes out as a
    /// revision whenever its figures differ from the provisional's, and stays silent otherwise.
    /// </remarks>
    private SessionRecap? Finalise(
        string platform, Active dormant, SessionSnapshot? end) =>
        !dormant.RecapEmitted
            ? Reported(platform, dormant, end, dormant.RecapEverEmitted)
            : dormant.EmittedEnd is { } emitted && end is not null && !SameFacts(emitted, end)
                ? Reported(platform, dormant, end, wasReported: true)
                : null;

    /// <summary>
    /// Builds the card and, when there is none to build, banks a QUIET ENDING instead.
    /// Caller must hold the gate.
    /// </summary>
    /// <remarks>
    /// The silence rule discards a session that earned nothing and ran under
    /// <see cref="EmptySessionSilence"/> — which means the app tracked a session and then said
    /// absolutely nothing about it (owner request, 3 August 2026). Recording the ending here
    /// lets the caller announce it instead, so every tracked session produces exactly one
    /// signal: a card, or a note that there was nothing to show. Only the session's FIRST
    /// report can be a quiet ending, for the same reason revisions do not toast.
    /// </remarks>
    private SessionRecap? Reported(
        string platform, Active dormant, SessionSnapshot? end,
        bool wasReported)
    {
        // The end snapshot is resolved ONCE by the caller and passed in, so the value that
        // cleared CanReport is the same value the card is built from — reading the library
        // twice could answer differently across a load completing between the two calls.
        var recap = Build(platform, dormant, end, dormant.DormantSince!.Value, wasReported);
        if (recap is null && !wasReported) _quiet.Add(new SessionEndedQuietly(platform, dormant.GameName));
        return recap;
    }

    private readonly List<SessionEndedQuietly> _quiet = [];

    /// <summary>
    /// Takes the sessions that ended with nothing worth showing since the last call, and
    /// clears them. Empty on every ordinary call.
    /// </summary>
    public IReadOnlyList<SessionEndedQuietly> DrainQuietEndings()
    {
        lock (_gate)
        {
            if (_quiet.Count == 0) return [];
            var drained = _quiet.ToArray();
            _quiet.Clear();
            return drained;
        }
    }

    private static SessionRecap? Build(
        string platform, Active active, SessionSnapshot? end, DateTimeOffset now,
        bool isRevision = false)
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
            IsRevision = isRevision,
        };
    }
}

/// <summary>
/// A tracked session that ended with nothing worth putting on a card (owner request,
/// 3 August 2026).
/// </summary>
/// <remarks>
/// The app used to go completely silent on these: a short session that earned nothing is
/// discarded by <see cref="SessionRecorder.EmptySessionSilence"/>, so no card appeared and
/// therefore no toast. Announcing it here means every tracked session produces exactly one
/// signal — the card, or this.
/// </remarks>
public sealed record SessionEndedQuietly(string Platform, string GameName);

/// <summary>
/// Display-time repair for a STORED recap whose name went stale (0.52.4, owner-reported
/// 6 August 2026): a card persisted as "App 3749720" before the title could be named stays
/// misnamed in storage until a new session of the same game replaces it — which may be
/// never. Identity is the KEY; the name is decoration, so every render may substitute the
/// library's CURRENT name for the same key. Deliberately not written back: the persistence
/// path is the seen-state's gatekeeper, and storage heals naturally on the next session.
/// </summary>
public static class SessionRecapDecoration
{
    public static SessionRecap WithCurrentName(SessionRecap recap, string? currentName) =>
        currentName is { Length: > 0 }
        && !string.Equals(currentName, recap.GameName, StringComparison.Ordinal)
            ? recap with { GameName = currentName }
            : recap;

    /// <summary>
    /// The group-label half of the same repair (0.52.12, owner request 7 August 2026):
    /// a card stored with the generic "Added after launch" — because the group's real
    /// name did not exist yet — adopts the title's CURRENT batch name at render. The
    /// live case: Quake's card composed at 20:29:24 while the PSN sibling import wrote
    /// "Dawn of the Machine" at 20:30:54, ninety seconds too late.
    /// </summary>
    /// <remarks>
    /// Upgrades ONLY when the title has exactly one named batch. The generic label
    /// covers the WHOLE post-launch set, so with two named batches the substitution
    /// would be a guess — "Forsaken complete" when the session finished Shadowkeep —
    /// and this card refuses guesses it can avoid. Real stored names are never touched
    /// ("Base game" included), and nothing is written back to storage.
    /// </remarks>
    public static SessionRecap WithCurrentGroupNames(
        SessionRecap recap, IReadOnlyList<string>? currentNamedBatches)
    {
        ArgumentNullException.ThrowIfNull(recap);
        if (currentNamedBatches is not { Count: 1 }) return recap;
        var real = currentNamedBatches[0];
        if (string.IsNullOrWhiteSpace(real)
            || string.Equals(real, Xbox.XboxLaunchBoundary.PostLaunchLabel, StringComparison.Ordinal)
            || !recap.GroupsCompleted.Contains(
                Xbox.XboxLaunchBoundary.PostLaunchLabel, StringComparer.Ordinal))
        {
            return recap;
        }

        return recap with
        {
            GroupsCompleted = [.. recap.GroupsCompleted
                .Select(g => string.Equals(
                    g, Xbox.XboxLaunchBoundary.PostLaunchLabel, StringComparison.Ordinal) ? real : g)
                .Distinct(StringComparer.Ordinal)],
        };
    }
}

/// <summary>A stored recap and whether the owner has looked at it.</summary>
public sealed record StoredRecap(SessionRecap Recap, bool Seen)
{
    /// <summary>The row this card occupies — see <see cref="RecapIdentity"/>.</summary>
    public string Identity => RecapIdentity.For(Recap);
}

/// <summary>
/// What makes two cards the SAME entry: the SESSION (owner design, 13 August 2026,
/// superseding the 3 August game-keyed rule for register item 22's per-session archive).
/// </summary>
/// <remarks>
/// The identity is the game PLUS the session's start stamp. Revisions of one session share
/// their <see cref="SessionRecap.StartedAt"/> — a session starts once — so an evening of
/// Destiny error-code restarts still collapses onto ONE row, exactly as before; only a
/// genuinely NEW session takes a new row. The eviction problem the old game-keyed identity
/// solved (same-game sessions filling every picker slot) moved to
/// <see cref="RecapPicker"/>, which shows one entry per game; storage keeps them all.
/// <para>
/// The key falls back to the game NAME when a card was recorded without a platform key, so
/// such a card still de-duplicates against its own revisions rather than accumulating.
/// </para>
/// </remarks>
public static class RecapIdentity
{
    public static string For(SessionRecap recap)
    {
        ArgumentNullException.ThrowIfNull(recap);
        return $"{recap.Platform}|{recap.GameKey ?? recap.GameName}|{recap.StartedAt.ToUnixTimeSeconds()}";
    }

    /// <summary>The game half of the identity — what the picker de-duplicates by.</summary>
    public static string GameOf(SessionRecap recap)
    {
        ArgumentNullException.ThrowIfNull(recap);
        return $"{recap.Platform}|{recap.GameKey ?? recap.GameName}";
    }
}

/// <summary>
/// The Recap tab's history strip under per-session storage (register item 22, owner design
/// 13 August 2026): the tab stays EXACTLY as it was — newest card per game, then the
/// 3-plus-newest-per-platform retention shape — while the store beneath it keeps every
/// session for the archive drill-down.
/// </summary>
/// <remarks>
/// Before v16, retention PRUNED storage at save time and the picker showed whatever
/// survived. With unlimited per-session rows, applying <see cref="RecapRetention.Keep"/>
/// raw would let three same-game sessions from one evening occupy all three recent slots
/// and evict the other games — the exact eviction the old game-keyed identity existed to
/// prevent. De-duplicating to each game's newest session FIRST preserves the tab's old
/// behaviour byte-for-byte.
/// </remarks>
public static class RecapPicker
{
    /// <summary>The history strip's entries: newest session per game, retention-shaped.</summary>
    public static IReadOnlyList<StoredRecap> View(IEnumerable<StoredRecap> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var newestPerGame = entries
            .GroupBy(e => RecapIdentity.GameOf(e.Recap), StringComparer.Ordinal)
            .Select(g => g.OrderByDescending(e => e.Recap.EndedAt).First());
        return RecapRetention.Keep(newestPerGame);
    }
}

/// <summary>
/// Which stored recaps survive (owner design, 3 August 2026).
/// </summary>
/// <remarks>
/// Two rules, and the second is the point of the feature. <b>The three most recent</b> are
/// kept whatever platform they are on. <b>Plus the newest entry for each platform</b>, so
/// the owner's own case works: *"if i play Idle Slayer on Steam, then my next 3 sessions are
/// on Xbox, the Steam Idle Slayer is still available for viewing"*. A platform's holdover is
/// replaced the moment he plays that platform again, so the set is self-limiting — at most
/// five entries with three platforms.
/// <para>
/// <b>Deliberately no age expiry</b> (owner decision, 3 August 2026: "drop the week"). Age
/// would empty the tab after a few days away — exactly when a backup is most wanted — and
/// every card already carries its own date, so an old one is never misleading.
/// </para>
/// </remarks>
public static class RecapRetention
{
    /// <summary>How many most-recent entries are kept regardless of platform.</summary>
    public const int RecentLimit = 3;

    /// <summary>The entries worth keeping, newest first.</summary>
    public static IReadOnlyList<StoredRecap> Keep(IEnumerable<StoredRecap> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var kept = new List<StoredRecap>();
        var platformsSeen = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var entry in entries.OrderByDescending(e => e.Recap.EndedAt))
        {
            // Ordered newest first, so the FIRST entry of a platform is that platform's
            // newest. Add() must run for every entry, not only the ones being kept, or the
            // second-newest of a platform would inherit the holdover.
            var isPlatformNewest = platformsSeen.Add(entry.Recap.Platform);
            if (index < RecentLimit || isPlatformNewest) kept.Add(entry);
            index++;
        }

        return kept;
    }
}

/// <summary>
/// Whether a finished session announces itself (owner design, 2 August 2026).
/// </summary>
/// <remarks>
/// Two conditions, and the second is the one that is easy to lose. The setting is the
/// owner's (default on, reversing the 31 July "no toast for the recap" rule). The revision
/// test is what keeps that reversal liveable: a session reports again after every revival,
/// so a Destiny error-code restart would otherwise toast every ninety seconds all evening —
/// and the three-minute silence rule cannot suppress those, because it only ever bins
/// sessions with nothing earned. The card still updates silently; only the announcement is
/// once per session.
/// </remarks>
public static class SessionRecapAnnouncement
{
    public static bool ShouldToast(SessionRecap recap, bool enabled)
    {
        ArgumentNullException.ThrowIfNull(recap);
        return enabled && !recap.IsRevision;
    }
}

/// <summary>
/// How a stored recap's date reads in the history strip — "Today 21:14", "Yesterday 19:02",
/// then the date.
/// </summary>
/// <remarks>
/// Relative to a supplied "now" rather than reading the clock, so the wording is checkable.
/// Calendar days, not elapsed hours: a session that ended at 23:50 last night is "Yesterday"
/// at 00:20, which is how the owner would describe it.
/// </remarks>
public static class SessionRecapWhen
{
    public static string Describe(DateTimeOffset endedAt, DateTimeOffset now)
    {
        var days = (now.LocalDateTime.Date - endedAt.LocalDateTime.Date).Days;
        var time = endedAt.LocalDateTime.ToString("HH:mm", CultureInfo.CurrentCulture);
        return days switch
        {
            <= 0 => $"Today {time}",
            1 => $"Yesterday {time}",
            _ => $"{endedAt.LocalDateTime.ToString("ddd d MMM", CultureInfo.CurrentCulture)} {time}",
        };
    }
}

/// <summary>The card's wording, platform-terminology-correct and checkable.</summary>
public static class SessionRecapText
{
    public static string Title(SessionRecap recap) =>
        $"Last session: {recap.GameName} ({recap.Platform})";

    public static IReadOnlyList<string> Lines(SessionRecap recap)
    {
        var lines = new List<string>
        {
            $"Played for {DurationText(recap.Duration)}",
        };
        var word = PlatformTerms.SaysTrophy(recap.Platform) ? "trophies earned" : "achievements unlocked";
        var earned = $"{recap.UnlocksEarned} {word}";
        // "worth …" rather than "· +…", matching the card headline (owner, 7 August 2026:
        // "update the digest as well to be the same").
        if (recap.ScoreEarned is { } score && score > 0) earned += $" worth {score:N0} G";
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
