namespace AchievementTracker.Core.Services;

/// <summary>
/// Runs an async cleanup with an upper bound so window close can drain
/// watchers/services without ever hanging the app. Cleanup failures are
/// swallowed: a failed disposal must never block exit.
/// </summary>
public static class BoundedShutdown
{
    /// <summary>True when cleanup finished inside the bound; false when it timed out.</summary>
    public static async Task<bool> RunAsync(Func<ValueTask> cleanup, TimeSpan timeout)
    {
        Task run;
        try
        {
            run = cleanup().AsTask();
        }
        catch (Exception)
        {
            return true; // synchronous failure — nothing left to wait for
        }

        using var timeoutCancellation = new CancellationTokenSource();
        var completed = await Task.WhenAny(run, Task.Delay(timeout, timeoutCancellation.Token))
            .ConfigureAwait(false);
        if (completed != run) return false;

        timeoutCancellation.Cancel();
        try { await run.ConfigureAwait(false); }
        catch (Exception) { }
        return true;
    }
}
