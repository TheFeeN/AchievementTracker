using System.Net.Http;
using System.Windows;
using AchievementTracker.Core.Services;

namespace AchievementTracker.App;

public partial class App : Application
{
    /// <summary>Single shared HttpClient for all platform calls.</summary>
    public static readonly HttpClient Http = CreateHttpClient();

    private SingleInstanceCoordinator? _singleInstance;

    private static HttpClient CreateHttpClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("AchievementTracker/0.1");
        return http;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        _singleInstance = SingleInstanceCoordinator.ForCurrentWindowsUser("AchievementTracker");
        if (!_singleInstance.IsPrimary)
        {
            base.OnStartup(e);
            try
            {
                _singleInstance.SignalPrimaryAsync().GetAwaiter().GetResult();
            }
            finally
            {
                _singleInstance.Dispose();
                _singleInstance = null;
                Shutdown();
            }
            return;
        }

        base.OnStartup(e);
        DispatcherUnhandledException += (_, args) =>
        {
            MessageBox.Show(
                $"Something went wrong:\n\n{args.Exception.Message}",
                "Achievement Tracker", MessageBoxButton.OK, MessageBoxImage.Warning);
            args.Handled = true;
        };

        var settings = Core.Storage.SettingsStore.Load();
        ThemeManager.TryApplyAccent(settings.AccentColor);
        ThemeManager.TryApplyBackground(settings.BackgroundColor);
        ThemeManager.ApplyUiScale(settings.UiScalePercent);

        var window = new MainWindow();
        MainWindow = window;
        _singleInstance.ActivationRequested += () => Dispatcher.BeginInvoke(ActivateMainWindow);
        _singleInstance.StartListening();
        window.Show();
    }

    private void ActivateMainWindow()
    {
        if (MainWindow is not { } window) return;
        if (window.WindowState == WindowState.Minimized)
            window.WindowState = WindowState.Normal;
        if (!window.IsVisible) window.Show();
        window.Activate();
        window.Topmost = true;
        window.Topmost = false;
        window.Focus();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _singleInstance?.Dispose();
        _singleInstance = null;
        base.OnExit(e);
    }
}
