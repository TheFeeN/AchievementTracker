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
    public TimeSpan Duration => EndedAt - StartedAt;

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
/// The session recorder (owner request, 31 July 2026, recap arc): one active
/// session per platform, seeded from the presence signals the watchers already
/// raise, diffing the game row's cached counts at start vs end. Last-session-
/// only by design (owner decision: no persistence in v1). The ~10-minute
/// silence rule discards short nothing-happened sessions — menu checks and
/// false starts — but a LONG empty session still reports honestly.
/// </summary>
public sealed class SessionRecorder
{
    public static readonly TimeSpan EmptySessionSilence = TimeSpan.FromMinutes(10);

    private sealed record Active(
        string GameKey, string GameName, DateTimeOffset StartedAt, SessionSnapshot? Baseline);

    private readonly object _gate = new();
    private readonly Dictionary<string, Active> _active = new(StringComparer.Ordinal);

    /// <summary>
    /// Reports a platform's current active game (null = nothing running).
    /// Idempotent while the game is unchanged. Returns the finished recap when
    /// a session just ended and has something worth showing, else null.
    /// </summary>
    public SessionRecap? Observe(
        string platform, string? gameKey, string? gameName,
        Func<string, SessionSnapshot?> snapshotOf, DateTimeOffset now)
    {
        lock (_gate)
        {
            _active.TryGetValue(platform, out var active);
            if (active is not null && gameKey is not null
                && gameKey.Equals(active.GameKey, StringComparison.Ordinal))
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
                if (active.Baseline is null && snapshotOf(gameKey) is { } late)
                    _active[platform] = active with { Baseline = late };
                return null;
            }

            SessionRecap? recap = null;
            if (active is not null)
            {
                _active.Remove(platform);
                recap = Build(platform, active, snapshotOf(active.GameKey), now);
            }

            if (gameKey is not null)
            {
                _active[platform] = new Active(
                    gameKey, gameName ?? gameKey, now, snapshotOf(gameKey));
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
        if (now - active.StartedAt < EmptySessionSilence && unlocks == 0 && (score ?? 0) == 0)
            return null;

        static double Completion(SessionSnapshot? snap) =>
            snap is { Total: > 0 } ? snap.Unlocked * 100.0 / snap.Total : 0;
        return new SessionRecap(
            platform, active.GameName, active.StartedAt, now, unlocks, score,
            Completion(active.Baseline), Completion(end ?? active.Baseline))
        {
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
