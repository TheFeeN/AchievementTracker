using System.Windows;

namespace AchievementTracker.App.Views;

/// <summary>
/// The first-run welcome (0.53.7, stage 1 of the onboarding plan). Asks which platform to
/// connect first and nothing else.
/// </summary>
/// <remarks>
/// Owner decisions this encodes, taken from rendered mocks on 15 August 2026:
/// <list type="bullet">
/// <item>A separate window, matching <c>GoalWindow</c> and <c>XboxLiveConnectWindow</c>, rather
/// than more weight in <c>MainWindow.xaml</c>.</item>
/// <item>ONE platform at a time. Adding another is offered only after the first succeeds.</item>
/// <item>Skip is REMEMBERED. It suppresses the automatic appearance, never the manual entry
/// point.</item>
/// </list>
/// <para>
/// Stage 1 deliberately hands off to the platform's existing Settings tab. The per-platform
/// steppers arrive in stages 2 to 4, and until they do this still solves the "where do I even
/// start" problem on its own. It ships nothing dead.
/// </para>
/// </remarks>
public partial class WelcomeWindow : Window
{
    /// <summary>Which platform the user chose, or null when they skipped.</summary>
    public WelcomeChoice Choice { get; private set; } = WelcomeChoice.Skipped;

    public WelcomeWindow()
    {
        InitializeComponent();
    }

    private void SteamButton_Click(object sender, RoutedEventArgs e) => Close(WelcomeChoice.Steam);

    private void XboxButton_Click(object sender, RoutedEventArgs e) => Close(WelcomeChoice.Xbox);

    private void PsnButton_Click(object sender, RoutedEventArgs e) => Close(WelcomeChoice.PlayStation);

    private void SkipButton_Click(object sender, RoutedEventArgs e) => Close(WelcomeChoice.Skipped);

    private void Close(WelcomeChoice choice)
    {
        Choice = choice;
        DialogResult = choice != WelcomeChoice.Skipped;
        base.Close();
    }
}

/// <summary>What the user picked on the welcome window.</summary>
public enum WelcomeChoice
{
    /// <summary>Dismissed with "Skip for now". The caller persists this so it is not asked again.</summary>
    Skipped,
    Steam,
    Xbox,
    PlayStation,
}
