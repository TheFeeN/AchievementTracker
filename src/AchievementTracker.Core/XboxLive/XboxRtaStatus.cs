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
}
