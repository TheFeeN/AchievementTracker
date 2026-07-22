using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using AchievementTracker.Core.Models;
using AchievementTracker.Core.Services;
using AchievementTracker.Core.Storage;

namespace AchievementTracker.App.Views;

/// <summary>
/// Steam-style unlock toast. It appears on the monitor the app's main window is on, at the
/// configured position (Settings > App Settings > Notifications, eight choices); multiple
/// toasts stack away from the anchored edge and each auto-dismisses or closes on click.
/// </summary>
public partial class NotificationWindow : Window
{
    private static readonly List<NotificationWindow> OpenToasts = [];
    private static readonly TimeSpan DisplayTime = TimeSpan.FromSeconds(7);
    private static string _position = AppSettings.DefaultUnlockToastPosition;

    private readonly string _toastPosition;

    /// <summary>Applied from saved settings through the notification-preferences seam.</summary>
    public static void SetPosition(string? position) =>
        _position = AppSettings.NormalizeUnlockToastPosition(position);

    public static void ShowUnlock(UnlockedAchievement unlock, bool provisional = false,
        string celebration = "")
    {
        // Every platform's unlock notification funnels through here, so the ping is hooked once
        // and inherits the existing exactly-once notification guarantee. A celebration restyles
        // the toast only (owner design, 22 July 2026): same sound, same duration.
        UnlockSound.Play();
        new NotificationWindow(unlock, provisional, _position, celebration).Show();
    }

    /// <summary>
    /// Settings preview: shows a sample toast at the given (possibly not-yet-saved) position
    /// so the owner can see where it lands and what it looks like. Pings via the normal path,
    /// which respects the applied sound setting.
    /// </summary>
    public static void ShowTest(string? position)
    {
        UnlockSound.Play();
        new NotificationWindow(
            new UnlockedAchievement(
                0,
                new AchievementDef(
                    "test", "Test notification",
                    "Unlock popups will appear here.", Hidden: false,
                    IconUrl: "", IconGrayUrl: ""),
                DateTimeOffset.Now),
            provisional: false,
            AppSettings.NormalizeUnlockToastPosition(position)).Show();
    }

    private NotificationWindow(UnlockedAchievement unlock, bool provisional, string position,
        string celebration = "")
    {
        InitializeComponent();
        _toastPosition = position;

        NameText.Text = unlock.Def.DisplayName;
        DescText.Text = unlock.Def.Description;
        if (provisional)
            SyncText.Visibility = Visibility.Visible;
        if (celebration.Length > 0)
        {
            // Milestone celebration: the header line carries the milestone and the border
            // goes gold. Deliberately nothing else — the owner chose styling-only.
            HeaderText.Text = celebration;
            ToastBorder.BorderBrush = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0xFF, 0xD7, 0x00));
            ToastBorder.BorderThickness = new Thickness(2);
        }
        IconImage.Url = unlock.Def.IconUrl;

        Loaded += (_, _) =>
        {
            OpenToasts.Add(this);
            // Follow the app across monitors; fall back to the primary work area (the
            // pre-0.42.1 behavior) if the main window's monitor cannot be resolved.
            var workArea = MonitorWorkArea.ForWindow(Application.Current?.MainWindow)
                ?? SystemParameters.WorkArea;
            // Stack only against open toasts anchored to the same position: a preview at a
            // freshly selected position must start at that anchor even while older previews
            // are still open elsewhere (owner-observed with the Test button).
            var stackIndex = OpenToasts.Count(toast => toast._toastPosition == _toastPosition);
            (Left, Top) = UnlockToastPlacement.Compute(
                _toastPosition, workArea.Left, workArea.Top, workArea.Width, workArea.Height,
                Width, Height, stackIndex);

            BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)));

            var timer = new DispatcherTimer { Interval = DisplayTime };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                FadeOutAndClose();
            };
            timer.Start();
        };

        Closed += (_, _) => OpenToasts.Remove(this);
    }

    private void FadeOutAndClose()
    {
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(300));
        fade.Completed += (_, _) => Close();
        BeginAnimation(OpacityProperty, fade);
    }

    private void Border_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => Close();
}
