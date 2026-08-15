using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using AchievementTracker.Core.Storage;

namespace AchievementTracker.App.Views;

/// <summary>
/// First-run setup, start to finish (0.53.8). Asks which platform to connect, walks that one
/// platform's steps, validates the credential for real, then offers another.
/// </summary>
/// <remarks>
/// Owner decisions this encodes, taken from rendered mocks on 15 August 2026:
/// <list type="bullet">
/// <item>ONE window carries the whole flow rather than handing off to the Settings drawer.</item>
/// <item>ONE platform at a time. Another is offered only on the finished screen.</item>
/// <item>Skip is on EVERY screen and is remembered, so this looks like a wall and never is one.</item>
/// <item>Instructions are two lines and a link. The README carries the detail.</item>
/// <item>The Xbox real-time sign-in is offered on the Xbox path only, after the key works.</item>
/// </list>
/// <para>
/// The step that justifies the feature is Steam's last one. It runs the real validation, so the
/// app finally says "your key works, but your game details are private" at the moment the user
/// can act on it. That silent failure is what makes an empty library look like a broken app.
/// </para>
/// </remarks>
public partial class WelcomeWindow : Window
{
    private sealed record Step(
        string Title,
        string Body,
        string? LinkText = null,
        string? LinkUrl = null,
        string? InputLabel = null,
        bool Validates = false,
        bool OffersXboxRealtime = false);

    private readonly AppSettings _settings;
    private readonly Func<WelcomeChoice, string, string, Task<SetupResult>> _connect;
    private readonly Func<Task> _offerXboxRealtime;

    private WelcomeChoice _platform = WelcomeChoice.Skipped;
    private IReadOnlyList<Step> _steps = [];
    private int _index;
    private string _firstInput = "";
    private readonly HashSet<WelcomeChoice> _connected = [];

    /// <summary>True when at least one platform was connected before the window closed.</summary>
    public bool ConnectedAnything => _connected.Count > 0;

    /// <summary>True when the user dismissed setup with "Skip for now".</summary>
    public bool Skipped { get; private set; }

    internal WelcomeWindow(
        AppSettings settings,
        Func<WelcomeChoice, string, string, Task<SetupResult>> connect,
        Func<Task> offerXboxRealtime)
    {
        _settings = settings;
        _connect = connect;
        _offerXboxRealtime = offerXboxRealtime;
        InitializeComponent();
        // Without this the title bar renders light against the dark app: WPF themes the content
        // from dynamic resources, but the window chrome is Windows' and only this DWM call
        // follows the theme. Owner-reported against 0.53.7, where it was simply missed.
        NativeTitleBar.ApplyWhenReady(this);
        HideAlreadyConnected();
    }

    private static IReadOnlyList<Step> StepsFor(WelcomeChoice platform) => platform switch
    {
        WelcomeChoice.Steam =>
        [
            new Step("Get your API key",
                "It is free. If it asks for a domain, put localhost. Your Steam account must have made at least one purchase.",
                "Open the key page", "https://steamcommunity.com/dev/apikey",
                InputLabel: "Paste your key here"),
            new Step("Make your game details public",
                "In your Steam privacy settings, set Game details to Public. This is separate from your overall profile, and achievements will not load without it.",
                "Open privacy settings", PlatformSetup.SteamPrivacyUrl),
            new Step("Check it works",
                "Paste your profile link or your 17-digit SteamID64, and the app will try it.",
                InputLabel: "Your profile link", Validates: true),
        ],
        WelcomeChoice.Xbox =>
        [
            new Step("Get an OpenXBL key",
                "Xbox has no public API for your own achievements, so this uses OpenXBL. Create a free account there, sign in with your Xbox profile, then make a key under API.",
                "Open xbl.io", "https://xbl.io",
                InputLabel: "Paste your key here", Validates: true),
            new Step("Optional: unlocks in about a second",
                "A separate sign-in with Microsoft lets Xbox push unlocks to you as they happen, on PC and console, instead of waiting for the next check. You sign in on Microsoft's own page and the app never sees your password.",
                OffersXboxRealtime: true),
        ],
        WelcomeChoice.PlayStation =>
        [
            new Step("Sign in to PlayStation",
                "Sign in on the PlayStation site first. The next step reads a token from that same browser session.",
                "Open playstation.com", "https://www.playstation.com"),
            new Step("Copy your token",
                "In the SAME browser, open the link below and copy the 64-character npsso value, without the quotes. Treat it like a password. It expires roughly every two months.",
                "Open the token page", "https://ca.account.sony.com/api/v1/ssocookie",
                InputLabel: "Paste your npsso token", Validates: true),
        ],
        _ => [],
    };

    private void HideAlreadyConnected()
    {
        SteamButton.Visibility = _settings.IsConfigured ? Visibility.Collapsed : Visibility.Visible;
        XboxButton.Visibility = _settings.IsXboxConfigured ? Visibility.Collapsed : Visibility.Visible;
        PsnButton.Visibility = _settings.IsPsnConfigured ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SteamButton_Click(object sender, RoutedEventArgs e) => Begin(WelcomeChoice.Steam);

    private void XboxButton_Click(object sender, RoutedEventArgs e) => Begin(WelcomeChoice.Xbox);

    private void PsnButton_Click(object sender, RoutedEventArgs e) => Begin(WelcomeChoice.PlayStation);

    private void Begin(WelcomeChoice platform)
    {
        _platform = platform;
        _steps = StepsFor(platform);
        _index = 0;
        _firstInput = "";
        Show(Panel.Step);
        RenderStep();
    }

    private void SkipButton_Click(object sender, RoutedEventArgs e)
    {
        Skipped = true;
        DialogResult = ConnectedAnything;
        Close();
    }

    private void FinishButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = ConnectedAnything;
        Close();
    }

    private void BackButton_Click(object sender, RoutedEventArgs e)
    {
        if (_index == 0)
        {
            Show(Panel.Choose);
            return;
        }
        _index--;
        RenderStep();
    }

    private void InputBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) NextButton_Click(sender, e);
    }

    private void MessageFixButton_Click(object sender, RoutedEventArgs e)
    {
        if (MessageFixButton.Tag is string url) OpenUrl(url);
    }

    private async void NextButton_Click(object sender, RoutedEventArgs e)
    {
        var step = _steps[_index];

        if (step.OffersXboxRealtime)
        {
            await _offerXboxRealtime();
            Finish();
            return;
        }

        var typed = InputBox.Text.Trim();
        if (step.InputLabel is not null && typed.Length == 0)
        {
            ShowMessage("Enter something to continue.", null, null);
            return;
        }

        if (!step.Validates)
        {
            // Steam collects its key on step 1 and validates on step 3, so the first input has
            // to survive the steps in between.
            if (step.InputLabel is not null) _firstInput = typed;
            _index++;
            RenderStep();
            return;
        }

        NextButton.IsEnabled = false;
        NextButton.Content = "Checking...";
        var result = await _connect(_platform, _firstInput, typed);
        NextButton.IsEnabled = true;
        NextButton.Content = "Try again";

        if (!result.Connected)
        {
            ShowMessage(result.Headline, result.Detail, result.FixUrl);
            return;
        }

        _connected.Add(_platform);

        // Xbox has one more step to offer after its key works.
        if (_index + 1 < _steps.Count)
        {
            _index++;
            RenderStep();
            return;
        }
        Finish(result.Headline);
    }

    private void Finish(string? headline = null)
    {
        var name = _platform switch
        {
            WelcomeChoice.Steam => "Steam",
            WelcomeChoice.Xbox => "Xbox",
            WelcomeChoice.PlayStation => "PlayStation",
            _ => "That platform",
        };
        DoneHeadline.Text = $"{name} connected";
        DoneDetail.Text = headline ?? "It is syncing in the background.";

        var remaining = new List<WelcomeChoice>();
        if (!_settings.IsConfigured && _platform != WelcomeChoice.Steam) remaining.Add(WelcomeChoice.Steam);
        if (!_settings.IsXboxConfigured && _platform != WelcomeChoice.Xbox) remaining.Add(WelcomeChoice.Xbox);
        if (!_settings.IsPsnConfigured && _platform != WelcomeChoice.PlayStation) remaining.Add(WelcomeChoice.PlayStation);

        AddAnotherLabel.Visibility = remaining.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        AddAnotherGrid.Visibility = remaining.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ConfigureAddButton(AddFirstButton, remaining.ElementAtOrDefault(0));
        ConfigureAddButton(AddSecondButton, remaining.ElementAtOrDefault(1));

        Show(Panel.Done);
    }

    private static void ConfigureAddButton(System.Windows.Controls.Button button, WelcomeChoice? choice)
    {
        if (choice is null)
        {
            button.Visibility = Visibility.Collapsed;
            return;
        }
        button.Visibility = Visibility.Visible;
        button.Tag = choice;
        button.Content = choice switch
        {
            WelcomeChoice.Steam => "Steam",
            WelcomeChoice.Xbox => "Xbox",
            _ => "PlayStation",
        };
    }

    private void AddAnotherButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: WelcomeChoice choice }) Begin(choice);
    }

    private void RenderStep()
    {
        var step = _steps[_index];
        StepCounter.Text = _steps.Count > 1 ? $"Step {_index + 1} of {_steps.Count}" : "";
        StepProgress.Value = (double)(_index + 1) / _steps.Count;
        StepTitle.Text = step.Title;

        StepBody.Inlines.Clear();
        StepBody.Inlines.Add(step.Body);
        if (step.LinkUrl is not null && step.LinkText is not null)
        {
            StepBody.Inlines.Add(" ");
            var link = new System.Windows.Documents.Hyperlink(
                new System.Windows.Documents.Run(step.LinkText))
            {
                Foreground = (System.Windows.Media.Brush)FindResource("Accent"),
            };
            var url = step.LinkUrl;
            link.Click += (_, _) => OpenUrl(url);
            StepBody.Inlines.Add(link);
        }

        var wantsInput = step.InputLabel is not null;
        InputLabel.Text = step.InputLabel ?? "";
        InputLabel.Visibility = wantsInput ? Visibility.Visible : Visibility.Collapsed;
        InputBox.Visibility = wantsInput ? Visibility.Visible : Visibility.Collapsed;
        InputBox.Text = "";
        if (wantsInput) InputBox.Focus();

        NextButton.Content = step.OffersXboxRealtime ? "Set it up"
            : step.Validates ? "Connect"
            : "Next";
        StepSkipButton.Content = step.OffersXboxRealtime ? "Maybe later" : "Skip for now";
        StepSkipButton.Click -= SkipButton_Click;
        StepSkipButton.Click -= MaybeLater_Click;
        StepSkipButton.Click += step.OffersXboxRealtime ? MaybeLater_Click : SkipButton_Click;

        MessageBox_.Visibility = Visibility.Collapsed;
    }

    private void MaybeLater_Click(object sender, RoutedEventArgs e) => Finish();

    private void ShowMessage(string headline, string? detail, string? fixUrl)
    {
        MessageHeadline.Text = headline;
        MessageDetail.Text = detail ?? "";
        MessageDetail.Visibility = detail is null ? Visibility.Collapsed : Visibility.Visible;
        MessageFixButton.Tag = fixUrl;
        MessageFixButton.Visibility = fixUrl is null ? Visibility.Collapsed : Visibility.Visible;
        MessageBox_.Visibility = Visibility.Visible;
    }

    private enum Panel { Choose, Step, Done }

    private void Show(Panel panel)
    {
        ChoosePanel.Visibility = panel == Panel.Choose ? Visibility.Visible : Visibility.Collapsed;
        StepPanel.Visibility = panel == Panel.Step ? Visibility.Visible : Visibility.Collapsed;
        DonePanel.Visibility = panel == Panel.Done ? Visibility.Visible : Visibility.Collapsed;
        if (panel == Panel.Choose) HideAlreadyConnected();
    }

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            // A machine with no browser association is not worth failing setup over.
        }
    }
}

/// <summary>Which platform the user is setting up.</summary>
public enum WelcomeChoice
{
    Skipped,
    Steam,
    Xbox,
    PlayStation,
}
