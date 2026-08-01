using AchievementTracker.Core.Models;

namespace AchievementTracker.Core.Psn;

/// <summary>How a propagation probe run ended.</summary>
public enum PsnProbeOutcome
{
    /// <summary>The earned state showed the new trophy AND the title-list activity stamp advanced.</summary>
    BothSignalsSeen,
    /// <summary>The earned state showed the trophy; the activity stamp never moved inside the window.</summary>
    StateOnly,
    /// <summary>The activity stamp moved but the earned state never showed a new trophy (re-run).</summary>
    ListOnly,
    /// <summary>Neither signal changed inside the window.</summary>
    TimedOut,
    /// <summary>Stopped immediately: the connection is no longer authorized.</summary>
    Unauthorized,
    /// <summary>Stopped immediately: Sony rate-limited a request (the doc's hard-stop rule).</summary>
    RateLimited,
    /// <summary>Stopped after repeated request failures that were neither auth nor rate-limit.</summary>
    Faulted,
}

/// <summary>
/// One finished probe run. Durations are measured from the baseline snapshot, so the
/// owner subtracts his observed console pop-up time himself; the report never guesses it.
/// </summary>
public sealed record PsnProbeReport(
    PsnProbeOutcome Outcome,
    TimeSpan? StateVisibleAfter,
    TimeSpan? ListAdvancedAfter,
    int? NewlyEarnedTrophyId,
    int StatePolls,
    int ListPolls,
    TimeSpan Elapsed)
{
    /// <summary>Two baseline snapshots plus every poll made.</summary>
    public int TotalRequests => StatePolls + ListPolls + 2;

    /// <summary>The owner-facing summary line (platform terminology: trophies).</summary>
    public string Line => Outcome switch
    {
        PsnProbeOutcome.BothSignalsSeen =>
            $"trophy visible in Sony's earned state after {Seconds(StateVisibleAfter)}; " +
            $"the activity stamp advanced after {Seconds(ListAdvancedAfter)} ({TotalRequests} requests).",
        PsnProbeOutcome.StateOnly =>
            $"trophy visible in Sony's earned state after {Seconds(StateVisibleAfter)}; " +
            $"the activity stamp had not advanced when the window closed ({TotalRequests} requests).",
        PsnProbeOutcome.ListOnly =>
            $"the activity stamp advanced after {Seconds(ListAdvancedAfter)} but the earned state " +
            $"never showed a new trophy — unexpected; worth re-running ({TotalRequests} requests).",
        PsnProbeOutcome.TimedOut =>
            $"nothing changed within the window ({TotalRequests} requests) — the trophy must be " +
            "earned AFTER the probe starts; re-run when one is about to pop.",
        PsnProbeOutcome.Unauthorized =>
            "stopped — the PlayStation connection is no longer authorized.",
        PsnProbeOutcome.RateLimited =>
            "stopped — Sony rate-limited a request, so the probe quit immediately as designed.",
        _ =>
            $"stopped after repeated request failures ({TotalRequests} requests) — try again later.",
    };

    /// <summary>Value-free diagnostics detail: outcomes and timings only, never identifiers.</summary>
    public string DiagnosticSummary =>
        $"outcome={Outcome} stateAfterSec={(StateVisibleAfter?.TotalSeconds is { } s ? ((int)s).ToString() : "-")} " +
        $"listAfterSec={(ListAdvancedAfter?.TotalSeconds is { } l ? ((int)l).ToString() : "-")} " +
        $"statePolls={StatePolls} listPolls={ListPolls}";

    private static string Seconds(TimeSpan? value) =>
        value is { } t ? $"{(int)Math.Round(t.TotalSeconds)} s" : "-";
}

/// <summary>
/// The bounded read-only propagation probe from docs/RTA-PLAYSTATION.md ("First run a
/// bounded propagation probe"): measures how quickly Sony's REST surface changes after
/// the console awards a trophy, which is the one question research could not answer and
/// the gate in front of any ~15 s fast-poll design. It polls ONLY the active title's
/// earned-state endpoint every 5 s (the title-list stamp every 15 s) for at most two
/// minutes — worst case 24 + 8 polls + 2 baselines = 34 requests — and stops instantly
/// on auth trouble or a rate limit. Trophies already earned at baseline can never count
/// as the probe's answer. Clock and delay are injected seams per docs/CHECKS-CONVENTION.md.
/// </summary>
public sealed class PsnPropagationProbe
{
    public static readonly TimeSpan DefaultStateInterval = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DefaultListInterval = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromMinutes(2);

    private readonly TimeSpan _stateInterval;
    private readonly TimeSpan _listInterval;
    private readonly TimeSpan _window;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public PsnPropagationProbe(
        TimeSpan? stateInterval = null, TimeSpan? listInterval = null, TimeSpan? window = null,
        Func<DateTimeOffset>? utcNow = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _stateInterval = stateInterval ?? DefaultStateInterval;
        _listInterval = listInterval ?? DefaultListInterval;
        _window = window ?? DefaultWindow;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _delay = delay ?? Task.Delay;
    }

    /// <summary>
    /// Runs one probe. <paramref name="fetchStates"/> must be the STATE-ONLY walk —
    /// polling the definitions endpoint at this cadence is exactly what the research
    /// doc rules out. <paramref name="fetchListStamp"/> returns the probed title's
    /// current lastUpdated stamp, or null when the list does not carry it.
    /// </summary>
    public async Task<PsnProbeReport> RunAsync(
        Func<CancellationToken, Task<IReadOnlyList<PsnTrophyState>>> fetchStates,
        Func<CancellationToken, Task<DateTimeOffset?>> fetchListStamp,
        Action<string>? progress = null,
        CancellationToken ct = default)
    {
        var start = _utcNow();
        IReadOnlyList<PsnTrophyState> baselineStates;
        DateTimeOffset? baselineStamp;
        try
        {
            baselineStates = await fetchStates(ct).ConfigureAwait(false);
            baselineStamp = await fetchListStamp(ct).ConfigureAwait(false);
        }
        catch (PsnApiException ex)
        {
            // A baseline that cannot be taken is a hard stop — there is nothing to diff.
            return new PsnProbeReport(ClassifyStop(ex), null, null, null, 0, 0, _utcNow() - start);
        }

        var baselineEarned = new HashSet<int>(
            baselineStates.Where(s => s.Earned).Select(s => s.TrophyId));

        TimeSpan? stateAfter = null, listAfter = null;
        int? newTrophyId = null;
        var statePolls = 0;
        var listPolls = 0;
        var nextListAt = start + _listInterval;
        var consecutiveFailures = 0;

        while (true)
        {
            await _delay(_stateInterval, ct).ConfigureAwait(false);
            var now = _utcNow();
            if (now - start > _window) break;

            try
            {
                if (stateAfter is null)
                {
                    statePolls++;
                    var states = await fetchStates(ct).ConfigureAwait(false);
                    if (states.FirstOrDefault(s => s.Earned && !baselineEarned.Contains(s.TrophyId))
                        is { } fresh)
                    {
                        stateAfter = _utcNow() - start;
                        newTrophyId = fresh.TrophyId;
                    }
                }

                if (listAfter is null && _utcNow() >= nextListAt)
                {
                    listPolls++;
                    nextListAt += _listInterval;
                    var stamp = await fetchListStamp(ct).ConfigureAwait(false);
                    if (stamp is not null && (baselineStamp is null || stamp > baselineStamp))
                        listAfter = _utcNow() - start;
                }

                consecutiveFailures = 0;
            }
            catch (PsnApiException ex) when (
                ex.Kind is ApiFailureKind.Authentication or ApiFailureKind.RateLimited)
            {
                return new PsnProbeReport(ClassifyStop(ex), stateAfter, listAfter,
                    newTrophyId, statePolls, listPolls, _utcNow() - start);
            }
            catch (PsnApiException)
            {
                // A lone transient wobble skips the tick; three in a row end the run —
                // a probe that keeps hammering a struggling service answers nothing.
                if (++consecutiveFailures >= 3)
                {
                    return new PsnProbeReport(PsnProbeOutcome.Faulted, stateAfter, listAfter,
                        newTrophyId, statePolls, listPolls, _utcNow() - start);
                }
            }

            if (stateAfter is not null && listAfter is not null) break;

            var elapsed = (int)(_utcNow() - start).TotalSeconds;
            progress?.Invoke(stateAfter is null
                ? $"propagation probe {elapsed} s — earned state not yet changed ({statePolls} polls)…"
                : $"propagation probe {elapsed} s — trophy seen; waiting on the activity stamp…");
        }

        var outcome = (stateAfter, listAfter) switch
        {
            (not null, not null) => PsnProbeOutcome.BothSignalsSeen,
            (not null, null) => PsnProbeOutcome.StateOnly,
            (null, not null) => PsnProbeOutcome.ListOnly,
            _ => PsnProbeOutcome.TimedOut,
        };
        return new PsnProbeReport(outcome, stateAfter, listAfter,
            newTrophyId, statePolls, listPolls, _utcNow() - start);
    }

    private static PsnProbeOutcome ClassifyStop(PsnApiException ex) =>
        ex.Kind == ApiFailureKind.Authentication
            ? PsnProbeOutcome.Unauthorized
            : ex.Kind == ApiFailureKind.RateLimited
                ? PsnProbeOutcome.RateLimited
                : PsnProbeOutcome.Faulted;
}
