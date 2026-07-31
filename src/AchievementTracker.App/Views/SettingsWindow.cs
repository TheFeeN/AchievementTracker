using System.Windows;
using System.Windows.Controls;
using AchievementTracker.Core.Services;
using AchievementTracker.Core.Storage;

namespace AchievementTracker.App.Views;

/// <summary>
/// Thin modal host for <see cref="SettingsPanel"/> — the panel owns every
/// control and behaviour; this window only supplies chrome, the UI scale
/// transform, and the dialog-result plumbing the main view model consumes.
/// Kept as an interim step of the drawer conversion (owner request,
/// 31 July 2026): the next candidate hosts the same panel in a main-window
/// drawer and retires this class.
/// </summary>
public sealed class SettingsWindow : Window
{
    private readonly SettingsPanel _panel;

    public bool HasSaved => _panel.HasSaved;

    public SettingsWindow(
        AppSettings settings,
        Func<IReadOnlyList<SteamUnresolvedGame>>? listUnresolvedSteamGames = null,
        Action<uint, bool>? setSteamAchievementSkip = null,
        Action? requestFullTrophySync = null)
    {
        Title = "Settings";
        Width = 650;
        Height = 640;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "BgPanel");
        Icon = System.Windows.Media.Imaging.BitmapFrame.Create(
            new Uri("pack://application:,,,/Assets/app.ico"));
        NativeTitleBar.ApplyWhenReady(this);

        _panel = new SettingsPanel(
            settings, listUnresolvedSteamGames, setSteamAchievementSkip, requestFullTrophySync);
        var scaleHost = new ContentControl { Content = _panel };
        scaleHost.SetResourceReference(LayoutTransformProperty, "UiScaleTransform");
        Content = scaleHost;

        _panel.CloseRequested += saved => DialogResult = saved;
        // Whatever closes the window — the panel's buttons or the title-bar X —
        // the panel's teardown (L-04 theme revert) must run.
        Closed += (_, _) => _panel.OnHostClosed();
    }
}
