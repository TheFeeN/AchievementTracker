using System.Windows.Threading;

namespace AchievementTracker.App;

/// <summary>
/// Waits for a task on the UI thread WITHOUT blocking the dispatcher: a nested frame keeps
/// processing posted work (the task's own UI-thread continuations included) until the task
/// ends or the limit passes. Used only where WPF gives no later chance to finish: a Windows
/// sign-out or shutdown, whose <c>Application.Shutdown</c> follows the SessionEnding event
/// directly and closes the window with its cancel ignored (review M11, 26 Sept 2026).
/// </summary>
internal static class DispatcherPump
{
    /// <summary>True when the task finished; false when the limit passed or pumping was refused.</summary>
    internal static bool WaitFor(Task task, TimeSpan limit)
    {
        if (task.IsCompleted) return true;
        var frame = new DispatcherFrame();
        // Setting Continue from a pool thread wakes the frame (WPF posts a no-op to do it).
        _ = Task.WhenAny(task, Task.Delay(limit))
            .ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        try
        {
            Dispatcher.PushFrame(frame);
        }
        catch (InvalidOperationException)
        {
            // Dispatcher processing is suspended here; nothing more can run on this thread.
            return false;
        }
        return task.IsCompleted;
    }
}
