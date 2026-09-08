namespace AchievementTracker.Core.Xbox;

/// <summary>
/// The one rule for whether an Xbox achievement requirement carries real,
/// trackable progress (owner-reported 31 July 2026: binary achievements showed
/// fake "0 / 100" bars). Probe-settled on Buckshot Roulette (title 1960998926,
/// one owner-authorized OpenXBL call): every fake bar is the platform's own
/// completion pseudo-requirement — id all-zero GUID, target 100, current frozen
/// at 0 until it jumps to 100 at unlock. Real counters (probed cache evidence:
/// Warframe, Forza Horizon 6 rows mid-progress) ride developer rule GUIDs.
/// Shared by BOTH pickers — <c>OpenXblClient.ParseModernAchievements</c> and
/// <c>XboxRtaWatcher.ApplyProgress</c> — so REST and push can never disagree
/// about what counts as progress (the audit hunt-B #4 shape).
/// </summary>
public static class XboxProgressRequirements
{
    /// <summary>The platform's implicit completion requirement — not game telemetry.</summary>
    public const string CompletionPseudoRequirementId = "00000000-0000-0000-0000-000000000000";

    /// <summary>
    /// True when the requirement is a real progress source. The zero-GUID
    /// pseudo-requirement is excluded — UNLESS its current value is strictly
    /// mid-way, which the pseudo-requirement never is (0 or target only), so a
    /// bizarrely-authored game that really tracks through it keeps its bar.
    /// </summary>
    public static bool IsRealProgress(string? requirementId, double? current, double target) =>
        target > 1
        && (!string.Equals(requirementId, CompletionPseudoRequirementId, StringComparison.OrdinalIgnoreCase)
            || (current is { } c && c > 0 && c < target));

    /// <summary>Stored progress kind (0.54.50): lower is better — met when current is at or below target.</summary>
    public const string KindMinimum = "minimum";

    /// <summary>Stored progress kind (0.54.50): current = requirements met, target = requirements in all.</summary>
    public const string KindCount = "count";

    /// <summary>One requirement as both pickers see it: id, current, target and the service's operation.</summary>
    public readonly record struct Requirement(string? Id, double? Current, double Target, string? Operation);

    /// <summary>
    /// What the pickers hand on: the bar's two numbers, the kind (null = higher is better),
    /// and whether the response positively said there is no tracking.
    /// </summary>
    public readonly record struct Picked(double? Current, double? Target, string? Kind, bool KnownAbsent);

    /// <summary>
    /// The service's <c>operationType</c> "MINIMUM" (probe-settled on Halo: The Master Chief
    /// Collection, 8 September 2026, one owner-authorised OpenXBL call): the requirement is met
    /// when the value is at or BELOW the target — a par time in milliseconds against the par.
    /// "SUM" and "MAXIMUM" are met at or above it.
    /// </summary>
    public static bool IsLowerBetter(string? operation) =>
        string.Equals(operation, "MINIMUM", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether one requirement is satisfied, by its own operation.</summary>
    public static bool IsMet(Requirement requirement) =>
        IsLowerBetter(requirement.Operation)
            ? requirement.Current is { } c && c > 0 && c <= requirement.Target
            : requirement.Current is { } d && d >= requirement.Target;

    /// <summary>
    /// The one picker (0.54.50) behind the REST parser and the push handler. The same probe
    /// showed "War Hero" carries FORTY requirements, one per mission, each target 2 (Heroic),
    /// and the old rule kept whichever had the largest target — the first, "3 / 2" — while the
    /// game shows requirements met of requirements in all, "1 / 40". So: several real
    /// requirements → met of total (<see cref="KindCount"/>); exactly one → its own numbers,
    /// with <see cref="KindMinimum"/> when lower is better; none → no bar, and the response
    /// positively said so. A lower-is-better value of zero is "no attempt yet", not a time.
    /// </summary>
    public static Picked Pick(IReadOnlyList<Requirement> requirements)
    {
        ArgumentNullException.ThrowIfNull(requirements);
        var real = requirements
            .Where(r => r.Target > 0
                && (!string.Equals(r.Id, CompletionPseudoRequirementId, StringComparison.OrdinalIgnoreCase)
                    || (r.Current is { } c && c > 0 && c < r.Target)))
            .ToList();
        if (real.Count > 1)
        {
            return new Picked(real.Count(IsMet), real.Count, KindCount, false);
        }
        if (real.Count == 1)
        {
            var only = real[0];
            if (!IsRealProgress(only.Id, only.Current, only.Target))
                return new Picked(null, null, null, requirements.Count > 0);
            if (IsLowerBetter(only.Operation))
                return new Picked(only.Current is > 0 ? only.Current : null, only.Target, KindMinimum, false);
            return new Picked(only.Current, only.Target, null, false);
        }
        return new Picked(null, null, null, requirements.Count > 0);
    }
}
