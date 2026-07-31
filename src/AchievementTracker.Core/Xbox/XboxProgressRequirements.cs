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
}
