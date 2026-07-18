using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AchievementTracker.Core.Models;
using AchievementTracker.Core.Services;

namespace AchievementTracker.App.Views;

/// <summary>
/// Steam-style toast in the bottom-right corner of the work area. Multiple
/// toasts stack upward; each auto-dismisses after a few seconds or on click.
/// </summary>
public partial class NotificationWindow : Window
{
    private static readonly List<NotificationWindow> OpenToasts = [];
    private static readonly TimeSpan DisplayTime = TimeSpan.FromSeconds(7);

    public static void ShowUnlock(UnlockedAchievement unlock, bool provisional = false) =>
        new NotificationWindow(unlock, provisional).Show();

    private NotificationWindow(UnlockedAchievement unlock, bool provisional)
    {
        InitializeComponent();

        NameText.Text = unlock.Def.DisplayName;
        DescText.Text = unlock.Def.Description;
        if (provisional)
            SyncText.Visibility = Visibility.Visible;
        if (IconUrlPolicy.TryCreateDisplayUri(unlock.Def.IconUrl) is { } iconUri)
        {
            var icon = new BitmapImage();
            icon.BeginInit();
            icon.UriSource = iconUri;
            icon.DecodePixelWidth = 64;
            icon.EndInit();
            IconImage.Source = icon;
        }

        Loaded += (_, _) =>
        {
            OpenToasts.Add(this);
            var workArea = SystemParameters.WorkArea;
            Left = workArea.Right - Width - 16;
            Top = workArea.Bottom - (Height + 10) * OpenToasts.Count - 6;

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
