namespace AchievementTracker.App;

/// <summary>
/// One question or notice for <c>MainWindow.ShowDialogAsync</c>: the themed in-window
/// overlay that replaced the native grey message box everywhere the app speaks to its
/// user (0.54.29, owner request 5 September 2026: "any future tooltips or pop up or
/// whatever default to the theme of the app").
/// </summary>
/// <remarks>
/// <para>
/// Buttons say what they DO ("Restore", "Delete", "Open folder"), never Yes and No. A null
/// <see cref="CancelText"/> makes it a one-button notice, and focus then starts on OK; with
/// a Cancel, the safe option is the one that has focus.
/// </para>
/// <para>
/// Two native calls remain on purpose: the fatal-crash handler in <c>App.xaml.cs</c>,
/// because the window may already be gone, and the view model's no-host fallback for the
/// update confirm. A check pins exactly that list, so a new native dialog anywhere else
/// fails the suite.
/// </para>
/// </remarks>
internal sealed record AppDialog(
    string Title,
    string Message,
    string OkText = "OK",
    string? CancelText = "Cancel");
