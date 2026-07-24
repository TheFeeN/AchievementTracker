using System.Diagnostics.CodeAnalysis;
using System.Windows;
using AchievementTracker.Core.Services;

namespace AchievementTracker.App;

/// <summary>
/// Raises the main window to the top of the normal z-order — WITHOUT taking focus —
/// when an unlock notification appears (owner request, 25 July 2026): the game keeps
/// input on its monitor while the app climbs above other windows (a browser, say) on
/// the monitor the app is already on.
///
/// Hooked at <see cref="Views.NotificationWindow.ShowUnlock"/>, the single funnel every
/// platform's unlock notification already passes through (the <see cref="UnlockSound"/>
/// precedent), so it inherits the exactly-once notification guarantee.
///
/// The raise is a brief Topmost on/off toggle, which WPF applies through SetWindowPos
/// with SWP_NOACTIVATE — z-order only, no activation, no new native imports. Never add
/// an activation, focus, or foreground-window call here (a check scans this file for
/// them): not stealing focus from the running game is the point of the feature. A
/// minimized window deliberately stays minimized (owner decision) — the toast itself
/// already announces the unlock. A window the owner made Topmost themselves is
/// already at the top and is left alone.
/// </summary>
internal static class UnlockWindowRaise
{
    private static bool _enabled;

    /// <summary>Applied from settings at startup and after every settings save.</summary>
    public static void SetEnabled(bool enabled) => Volatile.Write(ref _enabled, enabled);

    [SuppressMessage("Design", "CA1031", Justification =
        "The raise is cosmetic and runs inside the notification path: a window-state " +
        "surprise must never break the unlock event chain. Failures are logged instead.")]
    public static void Raise()
    {
        try
        {
            if (!Volatile.Read(ref _enabled)) return;
            var window = Application.Current?.MainWindow;
            if (window is null || !window.IsVisible) return;
            if (window.WindowState == WindowState.Minimized) return;
            if (window.Topmost) return;

            window.Topmost = true;
            window.Topmost = false;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current.WriteException(
                "Application", "Notification.WindowRaise", ex, severity: "Warning");
        }
    }
}
