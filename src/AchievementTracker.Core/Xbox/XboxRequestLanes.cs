namespace AchievementTracker.Core.Xbox;

/// <summary>Which queue a physical OpenXBL request competes in.</summary>
public enum XboxRequestLane
{
    /// <summary>
    /// Something the owner is actively watching: the startup library sync, a
    /// manual Sync/Refresh, opening a game's achievement list. The default for
    /// any request not explicitly scoped otherwise.
    /// </summary>
    Interactive,

    /// <summary>
    /// Steady automatic traffic nobody is staring at: watcher presence and
    /// achievement polls, RTA reconciles. Defers while an interactive request
    /// is waiting for budget.
    /// </summary>
    Background,
}

/// <summary>
/// Ambient request lane, flowed via <see cref="AsyncLocal{T}"/> so the lane set
/// at a watcher's loop reaches the scheduler through every await without
/// threading a parameter across <c>IXboxDataSource</c>. Interactive is the
/// default: an unmarked call path can be delayed behind nothing.
/// </summary>
public static class XboxRequestLanes
{
    private static readonly AsyncLocal<bool> _background = new();

    public static XboxRequestLane Current =>
        _background.Value ? XboxRequestLane.Background : XboxRequestLane.Interactive;

    /// <summary>Marks the current async flow as background until disposed.</summary>
    public static IDisposable EnterBackground()
    {
        var previous = _background.Value;
        _background.Value = true;
        return new LaneRestore(previous);
    }

    private sealed class LaneRestore(bool previous) : IDisposable
    {
        public void Dispose() => _background.Value = previous;
    }
}
