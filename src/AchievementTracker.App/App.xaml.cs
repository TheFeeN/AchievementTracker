using System.Net.Http;
using System.Windows;

namespace AchievementTracker.App;

public partial class App : Application
{
    /// <summary>Single shared HttpClient for all Steam Web API calls.</summary>
    public static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("AchievementTracker/0.1");
        return http;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var settings = Core.Storage.SettingsStore.Load();
        ThemeManager.TryApplyAccent(settings.AccentColor);
        ThemeManager.TryApplyBackground(settings.BackgroundColor);
        DispatcherUnhandledException += (_, args) =>
        {
            MessageBox.Show(
                $"Something went wrong:\n\n{args.Exception.Message}",
                "Achievement Tracker", MessageBoxButton.OK, MessageBoxImage.Warning);
            args.Handled = true;
        };
    }
}
