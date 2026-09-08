using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using AchievementTracker.Core.Services;

namespace AchievementTracker.App.ViewModels;

/// <summary>
/// Times a list paint to the moment the window has laid it out (0.54.53). The panes'
/// <c>Achievements.Load</c> perf lines stop when the view model's work ends, which is BEFORE
/// WPF builds the rows — and for Idle Slayer's 651 rows that build was the seconds the owner
/// felt (7 September 2026: "semi freezes the whole app"), invisible in the log. A callback at
/// <see cref="DispatcherPriority.Loaded"/> runs after the layout pass that follows the adds,
/// so the elapsed time is add-to-laid-out. No dispatcher (the checks) means no line.
/// </summary>
internal static class PaintTimer
{
    /// <summary>Call BEFORE the rows are added; the line is written once the list is laid out.</summary>
    internal static void LogWhenLaidOut(string platform, int rows)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null) return;
        var stopwatch = Stopwatch.StartNew();
        _ = dispatcher.InvokeAsync(
            () => DiagnosticLog.Current.WritePerf(platform, "Achievements.Paint", stopwatch.Elapsed, $"{rows} rows"),
            DispatcherPriority.Loaded);
    }
}
