namespace AchievementTracker.Core.XboxLive;

/// <summary>
/// The "Real-time unlocks: …" line for the Xbox sync-age tooltip (the 0.46.12 precedent:
/// user-visible wording lives in Core and is check-pinned). Null = no line — the feature
/// is not connected, so the tooltip stays exactly as before.
/// </summary>
public static class XboxRtaStatus
{
    public static string? Line(bool configured, bool enabled, bool connected, bool authFailed)
    {
        if (!configured) return null;
        if (!enabled) return "Real-time unlocks: off";
        if (authFailed) return "Real-time unlocks: reconnect needed (see Settings > Xbox)";
        return connected
            ? "Real-time unlocks: connected"
            : "Real-time unlocks: connecting…";
    }

    /// <summary>
    /// The amber-banner text when real-time unlocks are enabled, were connected
    /// at some point, and the stored sign-in is now GONE (owner-reported
    /// 1 Aug 2026: this state was silent everywhere but a hover tooltip and it
    /// took a diagnostics session to spot). Never-connected stays null — the
    /// enable toggle defaults on for everyone, so nagging on it would greet
    /// every new user with a warning.
    /// </summary>
    public static string? DisconnectedAlert(bool enabled, bool tokenPresent, bool wasConnected) =>
        enabled && !tokenPresent && wasConnected
            ? "Real-time unlocks are not connected, so unlocks arrive via the normal " +
              "checks. Reconnect in Settings > Xbox to get them pushed in seconds again."
            : null;
}
