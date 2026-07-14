using System.Windows;
using AchievementTracker.App.ViewModels;

namespace AchievementTracker.App;

public partial class MainWindow : Window
{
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
        Loaded += async (_, _) => await viewModel.InitializeAsync();
    }
}
