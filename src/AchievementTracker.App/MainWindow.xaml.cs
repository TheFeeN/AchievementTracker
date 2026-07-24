using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using AchievementTracker.App.ViewModels;
using AchievementTracker.Core.Services;

namespace AchievementTracker.App;

public partial class MainWindow : Window
{
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(3);
    private bool _cleanupStarted;
    private bool _cleanupFinished;

    private static void HookStatusAnnouncement(TextBlock status) =>
        DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock))
            .AddValueChanged(status, (_, _) =>
            {
                if (!status.IsVisible ||
                    !AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
                {
                    return;
                }
                UIElementAutomationPeer.CreatePeerForElement(status)
                    ?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            });

    public MainWindow()
    {
        InitializeComponent();
        NativeTitleBar.ApplyWhenReady(this);
        var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
        var versionText = $"v{version?.Major}.{version?.Minor}.{version?.Build}";
        Title = $"Achievement Tracker {versionText}";
        AppTitleText.Text = $"🏆 Achievement Tracker {versionText}";
        var viewModel = new MainViewModel();
        DataContext = viewModel;

        // M-07: the status bar is a polite live region. WPF never raises LiveRegionChanged
        // by itself, so each platform's status TextBlock announces its own text changes —
        // only while it is the visible one, so a background tab's sync chatter stays silent.
        HookStatusAnnouncement(SteamStatusBarText);
        HookStatusAnnouncement(XboxStatusBarText);
        HookStatusAnnouncement(PsnStatusBarText);

        // The Stats tab recomputes its cache-only aggregates each time it is
        // selected. SelectionChanged bubbles from child selectors (lists, combos),
        // so only react to the TabControl's own selection.
        PlatformTabs.SelectionChanged += (sender, e) =>
        {
            if (!ReferenceEquals(e.Source, PlatformTabs)) return;
            if (ReferenceEquals(PlatformTabs.SelectedItem, StatsTab))
                _ = viewModel.Stats.RefreshAsync();
        };
        Loaded += async (_, _) =>
        {
            await viewModel.InitializeAsync();
            // Rare but must be unmissable: without it, a recovered/reset settings
            // file just looks like every platform silently disconnected (M-04).
            if (viewModel.SettingsLoadWarning is { } warning)
                MessageBox.Show(this, warning, "Achievement Tracker — settings recovered",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            if (viewModel.CacheLoadWarning is { } cacheWarning)
                MessageBox.Show(this, cacheWarning, "Achievement Tracker — cache recovered",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
        };

        // Coordinated shutdown (M-01): the first close request is deferred while
        // watchers/services drain, bounded so a stalled disposal can never keep
        // the window open. Re-entrant close clicks during cleanup are ignored.
        Closing += async (_, e) =>
        {
            if (_cleanupFinished) return;
            e.Cancel = true;
            if (_cleanupStarted) return;
            _cleanupStarted = true;
            await BoundedShutdown.RunAsync(viewModel.DisposeAsync, CloseTimeout);
            _cleanupFinished = true;
            // If cleanup completed synchronously the await above never yielded, so this line
            // is still inside the original InternalClose frame — calling Close() there throws
            // "Cannot … Close … while a Window is closing" (live incident, 21 July 2026).
            // Task.Yield always posts, so the canceled close frame unwinds first.
            await Task.Yield();
            try
            {
                Close();
            }
            catch (InvalidOperationException)
            {
                // A concurrent close raced the deferred one; closing is already underway.
            }
        };
    }
}
