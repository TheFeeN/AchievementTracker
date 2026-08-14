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
            TryRaise(Volatile.Read(ref _enabled), Application.Current?.MainWindow);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current.WriteException(
                "Application", "Notification.WindowRaise", ex, severity: "Warning");
        }
    }

    /// <summary>
    /// The whole rule, separated from the statics so a check can drive it at BOTH values of
    /// the setting with a real window (sweep 2026-08 C-class closure, 14 August 2026: the
    /// old check CLAIMED "the raise is gated on the setting" while the gate itself was
    /// unpinned and undriven — deleting it was suite-invisible). Returns whether the
    /// window was actually pulsed, which is the observable the check asserts on.
    /// </summary>
    internal static bool TryRaise(bool enabled, Window? window)
    {
        if (!enabled) return false;
        if (window is null || !window.IsVisible) return false;
        if (window.WindowState == WindowState.Minimized) return false;
        if (window.Topmost) return false;

        window.Topmost = true;
        window.Topmost = false;
        return true;
    }
}
