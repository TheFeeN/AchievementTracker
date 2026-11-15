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
/// app can say "your key works, but Steam returned no games" at the moment the user can act on
/// it. That silent failure is what makes an empty library look like a broken app.
/// </para>
/// <para>
/// ⚠ That step only became true in 0.54.2. As shipped in 0.54.0 the validation called
/// ResolveVanityURL and GetPlayerSummaries only, neither of which is affected by the Game
/// details setting, so the privacy screen could not fire and this window reported
/// "Connected as X" for precisely the account it was built to warn. The library probe in
/// <see cref="PlatformSetup.ConnectSteamAsync"/> is what detects it; do not remove it.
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
        bool OffersXboxRealtime = false,
        bool PicksFolder = false);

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
                // Owner wording, approved 18 September 2026 (his 28 August request): ask for Public
                // first, and say local mode exists and is limited rather than hiding it.
                "Please make sure Game details is set to Public in your Steam privacy settings. That gives the most accurate tracking and the best functionality in this app. It is separate from your overall profile setting.\n\n" +
                "Prefer to keep it private? A local-only mode in Settings reads the Steam client on this PC instead, but it is limited: it can't see unlocks earned on another PC or a Steam Deck, and a game shows no progress until you have played it here.",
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
        // 0.55.15 (owner pick, 21 September 2026: the wizard offers RPCS3, one step, "Good as
        // drawn"). No credential to fetch, so there is nothing to walk through: a folder, and
        // Connect checks rpcs3.exe is in it.
        WelcomeChoice.Rpcs3 =>
        [
            new Step("Choose your RPCS3 folder",
                "RPCS3 is the PlayStation 3 emulator. Pick the folder that holds rpcs3.exe and the app reads the trophies you earn there from the files on this PC. No account, and nothing is sent anywhere.",
                InputLabel: "The folder that holds rpcs3.exe", Validates: true, PicksFolder: true),
        ],
        _ => [],
    };

    private void HideAlreadyConnected()
    {
        SteamButton.Visibility = _settings.IsConfigured ? Visibility.Collapsed : Visibility.Visible;
        XboxButton.Visibility = _settings.IsXboxConfigured ? Visibility.Collapsed : Visibility.Visible;
        PsnButton.Visibility = _settings.IsPsnConfigured ? Visibility.Collapsed : Visibility.Visible;
        Rpcs3Button.Visibility = _settings.IsRpcs3Configured ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Rpcs3Button_Click(object sender, RoutedEventArgs e) => Begin(WelcomeChoice.Rpcs3);

    /// <summary>The ordinary folder picker; whatever it returns lands in the box, where it can still be edited.</summary>
    private void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Choose the folder that holds rpcs3.exe" };
        var current = InputBox.Text.Trim();
        if (current.Length > 0 && System.IO.Directory.Exists(current)) dialog.InitialDirectory = current;
        if (dialog.ShowDialog(this) != true) return;
        InputBox.Text = dialog.FolderName;
        MessageBox_.Visibility = Visibility.Collapsed;
    }

    private void SteamButton_Click(object sender, RoutedEventArgs e) => Begin(WelcomeChoice.Steam);

    private void XboxButton_Click(object sender, RoutedEventArgs e) => Begin(WelcomeChoice.Xbox);

    private void PsnButton_Click(object sender, RoutedEventArgs e) => Begin(WelcomeChoice.PlayStation);

    private void Begin(WelcomeChoice platform)
    {
        var steps = StepsFor(platform);
        // A platform with no steps has nothing to show, and stepping into it crashed the app
        // once already (a phantom "add another" button carrying Skipped). Returning to the
        // choices is the honest fallback and cannot fail.
        if (steps.Count == 0)
        {
            Show(Panel.Choose);
            return;
        }
        _platform = platform;
        _steps = steps;
        _index = 0;
        _firstInput = "";
        Show(Panel.Step);
        RenderStep();
    }

    private void SkipButton_Click(object sender, RoutedEventArgs e)
    {
        if (!AcceptsAction(_checking)) return;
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
        if (!AcceptsAction(_checking)) return;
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

    /// <summary>
    /// A credential check is running (code review UIX-08 and UIX-20, easy items 46 and 54,
    /// 15 November 2026). Next ignores a second press or Enter, Back, Skip, Browse and the box
    /// are off, and the window does not close, so the result can only land on the step and the
    /// settings that asked for it.
    /// </summary>
    private bool _checking;

    /// <summary>Whether the wizard accepts a step action now (false while a check runs).</summary>
    internal static bool AcceptsAction(bool checking) => !checking;

    private void SetChecking(bool checking)
    {
        _checking = checking;
        BackButton.IsEnabled = !checking;
        StepSkipButton.IsEnabled = !checking;
        BrowseButton.IsEnabled = !checking;
        InputBox.IsReadOnly = checking;
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        // UIX-08: closing mid-check used to let the check save onto settings the app had
        // already replaced. The check is bounded by its requests' time limits.
        if (_checking) e.Cancel = true;
        base.OnClosing(e);
    }

    private async void NextButton_Click(object sender, RoutedEventArgs e)
    {
        if (!AcceptsAction(_checking)) return;   // UIX-20: Enter during "Checking..." used to start a second check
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
        SetChecking(true);
        SetupResult result;
        try
        {
            result = await _connect(_platform, _firstInput, typed);
        }
        finally
        {
            SetChecking(false);
            NextButton.IsEnabled = true;
            NextButton.Content = "Try again";
        }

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
            WelcomeChoice.Rpcs3 => "RPCS3",
            _ => "That platform",
        };
        DoneHeadline.Text = $"{name} connected";
        DoneDetail.Text = headline ?? "It is syncing in the background.";

        var remaining = RemainingPlatforms(_settings);

        AddAnotherLabel.Visibility = remaining.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        AddAnotherGrid.Visibility = remaining.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        var (first, second, third) = AddButtonChoices(remaining);
        ConfigureAddButton(AddFirstButton, first);
        ConfigureAddButton(AddSecondButton, second);
        ConfigureAddButton(AddThirdButton, third);

        Show(Panel.Done);
    }

    /// <summary>
    /// Which platform each of the two "add another" buttons shows, or null when that button
    /// should be hidden.
    /// </summary>
    /// <remarks>
    /// ⚠ Extracted so it can be checked, because this is exactly where the 0.53.8 defect lived
    /// and a check on <see cref="RemainingPlatforms"/> alone did NOT catch it: that list was
    /// right both before and after. The bug was reading it with <c>ElementAtOrDefault</c>, and
    /// <see cref="WelcomeChoice"/> is a VALUE type, so "or default" is
    /// <see cref="WelcomeChoice.Skipped"/> rather than null. The second button stayed visible,
    /// the label switch's catch-all named it PlayStation, and clicking it ran <c>Begin(Skipped)</c>
    /// whose step list is empty, so <c>RenderStep</c> indexed [0] and crashed the app.
    /// </remarks>
    /// <para>
    /// Three buttons since 0.55.15: with four platforms, three can remain after the first. The
    /// rule is unchanged, and the same trap applies to the third slot as to the second.
    /// </para>
    internal static (WelcomeChoice? First, WelcomeChoice? Second, WelcomeChoice? Third) AddButtonChoices(
        IReadOnlyList<WelcomeChoice> remaining) =>
        (remaining.Count > 0 ? remaining[0] : null,
         remaining.Count > 1 ? remaining[1] : null,
         remaining.Count > 2 ? remaining[2] : null);

    /// <summary>
    /// The platforms still worth offering. Reads the saved connection flags rather than tracking
    /// what this window has done, so it cannot disagree with what is actually configured.
    /// </summary>
    internal static IReadOnlyList<WelcomeChoice> RemainingPlatforms(AppSettings settings)
    {
        var remaining = new List<WelcomeChoice>();
        if (!settings.IsConfigured) remaining.Add(WelcomeChoice.Steam);
        if (!settings.IsXboxConfigured) remaining.Add(WelcomeChoice.Xbox);
        if (!settings.IsPsnConfigured) remaining.Add(WelcomeChoice.PlayStation);
        if (!settings.IsRpcs3Configured) remaining.Add(WelcomeChoice.Rpcs3);
        return remaining;
    }

    private static void ConfigureAddButton(System.Windows.Controls.Button button, WelcomeChoice? choice)
    {
        // Skipped is not a platform, so it hides too. The old catch-all arm below turned any
        // unexpected value into a PlayStation button, which is what made the defect invisible
        // until it crashed.
        if (choice is null or WelcomeChoice.Skipped)
        {
            button.Visibility = Visibility.Collapsed;
            button.Tag = null;
            return;
        }
        button.Visibility = Visibility.Visible;
        button.Tag = choice;
        button.Content = choice switch
        {
            WelcomeChoice.Steam => "Steam",
            WelcomeChoice.Xbox => "Xbox",
            WelcomeChoice.PlayStation => "PlayStation",
            WelcomeChoice.Rpcs3 => "RPCS3",
            _ => "",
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
        BrowseButton.Visibility = step.PicksFolder ? Visibility.Visible : Visibility.Collapsed;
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
    Rpcs3,
}
