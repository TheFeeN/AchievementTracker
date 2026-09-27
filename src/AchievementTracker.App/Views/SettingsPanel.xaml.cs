using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Windows;
using System.Windows.Navigation;
using AchievementTracker.Core.Services;
using AchievementTracker.Core.Steam;
using AchievementTracker.Core.Storage;

namespace AchievementTracker.App.Views;

/// <summary>
/// The whole Settings UI, extracted from the old modal window (owner request,
/// 31 July 2026) so a host can show it anywhere — the thin Settings window
/// today, the main-window drawer next. Close semantics ride
/// <see cref="CloseRequested"/>: true means Test &amp; Save succeeded, false
/// means Cancel. The host must call <see cref="OnHostClosed"/> when it tears
/// the panel down, whatever the close path, so the L-04 theme revert always
/// runs.
/// </summary>
public partial class SettingsPanel : System.Windows.Controls.UserControl
{
    /// <summary>
    /// Where the bug-report dialog sends people (owner instruction, 15 August 2026). Public
    /// because the check pins the dialog against this exact value rather than a copy of the
    /// string, so a typo in one place cannot pass by matching a typo in the other.
    /// </summary>
    public const string BugReportIssuesUrl =
        "https://github.com/TheFeeN/AchievementTracker/issues";

    /// <summary>Raised when a button asks the host to close: true = saved-and-close.</summary>
    public event Action<bool>? CloseRequested;

    private readonly AppSettings _settings;
    private readonly Func<IReadOnlyList<SteamUnresolvedGame>>? _listUnresolvedSteamGames;
    private readonly Action<uint, bool>? _setSteamAchievementSkip;
    // The "Sync all trophy lists" and "Measure trophy sync delay" buttons were removed on
    // 2 August 2026 — both had finished the job they existed for. See
    // docs/ARCHIVED-PSN-TOOLS.md for what they did and how to restore them.
    private readonly (System.Windows.Controls.RadioButton Radio, string Key)[] _toastPositionOptions;
    public bool HasSaved { get; private set; }

    // The theme the app returns to when Settings closes without a save (L-04). Every
    // successful save moves this baseline to the just-persisted colours.
    private string _savedAccent = ThemeManager.DefaultAccent;
    private string _savedBackground = ThemeManager.DefaultBackground;

    private readonly Func<IReadOnlyList<HealthLine>>? _healthReport;
    private readonly Func<string>? _cacheIntegrityCheck;

    /// <summary>
    /// Re-opens the what's-new dialog from the About tab (owner request, 23 August 2026). Null
    /// in the checks and anywhere the panel is hosted without a main window, which simply leaves
    /// the button inert rather than throwing.
    /// </summary>
    private readonly Action? _showWhatsNew;

    /// <summary>
    /// Tells the host the Updates folder was chosen or cleared (0.55.4), so the header's Update
    /// button is looked for at once. Owner-reported 18 September 2026 on his first live test:
    /// the offer only appeared after a restart, because nothing but launch and the ten-minute
    /// tick ever looked. Null in the checks, like the other host callbacks.
    /// </summary>
    private readonly Action? _updateFolderChanged;

    /// <summary>The host's manual update check (0.55.5); null in the checks.</summary>
    private readonly Action? _checkForUpdates;

    /// <summary>
    /// The host's themed dialog (0.54.29). MainWindow sets it when it hosts the drawer; null
    /// in the checks and anywhere the panel has no window, where a question answers "no"
    /// and a notice is simply not shown, rather than either throwing or falling back to the
    /// grey native box this replaced.
    /// </summary>
    internal Func<AppDialog, Task<bool>>? DialogPresenter { get; set; }

    private Task<bool> AskAsync(AppDialog dialog) =>
        DialogPresenter is { } present ? present(dialog) : Task.FromResult(false);

    private Task NoticeAsync(string title, string message) =>
        DialogPresenter is { } present
            ? present(new AppDialog(title, message, "OK", CancelText: null))
            : Task.CompletedTask;

    public SettingsPanel(
        AppSettings settings,
        Func<IReadOnlyList<SteamUnresolvedGame>>? listUnresolvedSteamGames = null,
        Action<uint, bool>? setSteamAchievementSkip = null,
        Func<IReadOnlyList<HealthLine>>? healthReport = null,
        Func<string>? cacheIntegrityCheck = null,
        Action? showWhatsNew = null,
        Action? updateFolderChanged = null,
        Action? checkForUpdates = null)
    {
        _listUnresolvedSteamGames = listUnresolvedSteamGames;
        _setSteamAchievementSkip = setSteamAchievementSkip;
        _healthReport = healthReport;
        _cacheIntegrityCheck = cacheIntegrityCheck;
        _showWhatsNew = showWhatsNew;
        _updateFolderChanged = updateFolderChanged;
        _checkForUpdates = checkForUpdates;
        InitializeComponent();
        // WPF's Slider starts with Maximum=10. Set the shared maximum before
        // raising Minimum to 100, otherwise RangeBase rejects the range while
        // the Settings XAML is being constructed.
        UiScaleSlider.Maximum = AppSettings.MaxUiScalePercent;
        UiScaleSlider.Minimum = AppSettings.MinUiScalePercent;
        // About tab. Same three-part shape MainWindow puts in the title bar, so the two can
        // never disagree about which build is running.
        var aboutVersion = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
        AboutVersionText.Text =
            $"v{aboutVersion?.Major}.{aboutVersion?.Minor}.{aboutVersion?.Build}";
        _settings = settings;
        SteamIdBox.Text = settings.SteamAccountInput ?? settings.SteamId64 ?? "";
        PollBox.Text = settings.PollIntervalSeconds.ToString();
        BannerSecondsBox.Text = settings.UnlockBannerSeconds.ToString();
        UnlockSoundBox.IsChecked = settings.UnlockSoundEnabled;
        RaiseOnUnlockBox.IsChecked = settings.RaiseWindowOnUnlock;
        NowPlayingToastBox.IsChecked = settings.ShowNowPlayingToast;
        RecapAutoOpenBox.IsChecked = settings.RecapAutoOpen;
        RecapToastBox.IsChecked = settings.ShowRecapToast;
        AutoOpenTrackedGameBox.IsChecked = settings.AutoOpenTrackedGame;
        // Start with Windows shows the stored state on every build, but only a published build
        // may change it (owner decision, 15 September 2026); Debug greys it and says why.
        StartWithWindowsBox.IsChecked = settings.StartWithWindows;
        if (!WindowsStartup.IsPublishedBuild)
        {
            StartWithWindowsBox.IsEnabled = false;
            StartWithWindowsNote.Visibility = Visibility.Visible;
        }
        // The start-up delay (0.55.32) follows the box: chosen only while it is ticked, and
        // only on a published build, like the box itself.
        StartupDelayBox.SelectedIndex = AppSettings.ClampStartupDelayMinutes(settings.StartupDelayMinutes);
        StartWithWindowsBox.Checked += (_, _) => UpdateStartupDelayEnabled();
        StartWithWindowsBox.Unchecked += (_, _) => UpdateStartupDelayEnabled();
        UpdateStartupDelayEnabled();
        CloseToTrayBox.IsChecked = settings.CloseToTray;
        HideUnconfiguredPlatformsBox.IsChecked = settings.HideUnconfiguredPlatforms;
        UpdateFolderBox.Text = settings.UpdateFolder ?? "";
        RefreshUpdateFolderStatus();
        if (!WindowsStartup.IsPublishedBuild) UpdateFolderNote.Visibility = Visibility.Visible;
        _toastPositionOptions =
        [
            (ToastPosTopLeft, "TopLeft"), (ToastPosTopMiddle, "TopMiddle"),
            (ToastPosTopRight, "TopRight"), (ToastPosMiddleLeft, "MiddleLeft"),
            (ToastPosMiddleRight, "MiddleRight"), (ToastPosBottomLeft, "BottomLeft"),
            (ToastPosBottomMiddle, "BottomMiddle"), (ToastPosBottomRight, "BottomRight"),
        ];
        var toastPosition = AppSettings.NormalizeUnlockToastPosition(settings.UnlockToastPosition);
        foreach (var (radio, key) in _toastPositionOptions)
            radio.IsChecked = key == toastPosition;
        UiScaleSlider.Value = AppSettings.ClampUiScalePercent(settings.UiScalePercent);
        _savedAccent = settings.AccentColor ?? ThemeManager.DefaultAccent;
        _savedBackground = settings.BackgroundColor ?? ThemeManager.DefaultBackground;
        AccentBox.Text = _savedAccent;
        BackgroundBox.Text = _savedBackground;
        // L-04: closing Settings always leaves the persisted theme active — after a save
        // the baseline equals the preview, so the revert is visually a no-op. The panel
        // has no window lifecycle of its own: the host calls OnHostClosed on teardown.
        if (SettingsStore.TryGetApiKey(settings) is { } existingKey)
            ApiKeyBox.Password = existingKey;
        SteamOnlyAchievementsBox.IsChecked = settings.SteamShowOnlyAchievementGames;
        SteamHideInactiveBox.IsChecked = settings.SteamHideInactiveGames;
        SteamShowHiddenNamesBox.IsChecked = settings.SteamShowHiddenNames;
        SteamLocalModeBox.IsChecked = settings.SteamLocalMode;
        BackupFolderBox.Text = settings.BackupFolder ?? "";
        ScreenshotFolderBox.Text = settings.ScreenshotFolder ?? "";
        SessionResumeSlider.Value = AppSettings.ClampSessionResumeMinutes(settings.SessionResumeMinutes);
        UpdateSessionResumeText();
        LastBackupText.Text = DataBackup.DescribeLastBackup(
            settings.LastAutoBackupAt, settings.LastManualBackupAt);

        XboxPollBox.Text = settings.XboxPollIntervalSeconds.ToString();
        XboxAutoSyncPausedBox.IsChecked = settings.XboxAutoSyncPaused;
        XboxOnlyAchievementsBox.IsChecked = settings.XboxShowOnlyAchievementGames;
        XboxHideInactiveBox.IsChecked = settings.XboxHideInactiveTitles;
        XboxShowHiddenNamesBox.IsChecked = settings.XboxShowHiddenNames;
        XboxHidePlayStationBox.IsChecked = settings.XboxHidePlayStationPresence;
        if (SettingsStore.TryGetXboxApiKey(settings) is { } existingXboxKey)
            XboxKeyBox.Password = existingXboxKey;
        XboxRateLimitText.Text = Core.Xbox.XboxRateLimit.Latest is { } rate
            ? $"OpenXBL API calls left this hour: {rate.Remaining:N0} (as of the app's last Xbox request)"
            : "OpenXBL API calls left this hour: shown after the app's first Xbox request.";
        XboxRtaEnabledBox.IsChecked = settings.XboxRtaEnabled;
        UpdateXboxRtaStatus();
        XboxStatusText.Text = settings.IsXboxConfigured
            ? $"connected as {settings.XboxGamertag}"
            : "";

        PsnPollBox.Text = settings.PsnPollIntervalSeconds.ToString();
        PsnAutoSyncPausedBox.IsChecked = settings.PsnAutoSyncPaused;
        PsnOnlyTrophiesBox.IsChecked = settings.PsnShowOnlyTrophyGames;
        PsnHideInactiveBox.IsChecked = settings.PsnHideInactiveGames;
        PsnShowHiddenNamesBox.IsChecked = settings.PsnShowHiddenNames;

        Rpcs3FolderBox.Text = settings.Rpcs3Folder ?? "";
        Rpcs3UnlockPopupsBox.IsChecked = settings.Rpcs3UnlockPopups;
        Rpcs3RecordSessionsBox.IsChecked = settings.Rpcs3RecordSessions;
        Rpcs3OnlyTrophiesBox.IsChecked = settings.Rpcs3ShowOnlyTrophyGames;
        Rpcs3ShowHiddenNamesBox.IsChecked = settings.Rpcs3ShowHiddenNames;
        RefreshRpcs3Folder(settings.Rpcs3Profile);
        if (SettingsStore.TryGetPsnNpsso(settings) is { } existingNpsso)
            PsnNpssoBox.Password = existingNpsso;
        PsnStatusText.Text = settings.IsPsnConfigured
            ? $"connected as {settings.PsnOnlineId}"
            : "";

        LoadUnresolvedSteamGames();
        RefreshHealth();
    }

    /// <summary>
    /// Populates the Health tab (owner request, 31 July 2026, approved queue #4).
    /// Cache/diagnostics/settings only — no service traffic; the integrity check
    /// stays behind its own button because it briefly locks the database.
    /// </summary>
    private void RefreshHealth()
    {
        if (_healthReport is null)
        {
            HealthList.ItemsSource = null;
            return;
        }

        HealthList.ItemsSource = _healthReport();
    }

    private void RefreshHealthButton_Click(object sender, RoutedEventArgs e) => RefreshHealth();

    [SuppressMessage("Design", "CA1031", Justification =
        "The on-demand integrity check is a fail-soft owner action; the outcome line reports it.")]
    private void HealthIntegrityButton_Click(object sender, RoutedEventArgs e)
    {
        if (_cacheIntegrityCheck is null) return;
        try
        {
            var verdict = _cacheIntegrityCheck();
            HealthIntegrityText.Text = verdict == "ok"
                ? $"Integrity check passed ({DateTime.Now:HH:mm})."
                : $"Integrity check reported: {verdict}";
        }
        catch (Exception ex)
        {
            HealthIntegrityText.Text = $"Integrity check could not run: {ex.Message}";
        }
    }

    /// <summary>A Settings row for a game whose achievement checks are unresolved.
    /// Skip is the value to apply when its button is clicked.</summary>
    private sealed record SteamProblemRow(
        uint AppId, string Name, string Detail, string ActionText, bool Skip);

    private void LoadUnresolvedSteamGames()
    {
        if (_listUnresolvedSteamGames is null)
        {
            SteamProblemSection.Visibility = Visibility.Collapsed;
            return;
        }

        var rows = _listUnresolvedSteamGames().Select(game =>
        {
            var skipped = game.SkipReason is not null;
            var detail = game.SkipReason switch
            {
                "manual" => "- skipped by you",
                "auto" => $"- skipped automatically after {game.FailCount} failed checks in a row",
                _ => game.FailCount > 0
                    ? $"- {game.FailCount} failed check(s) in a row"
                    : "- never successfully checked",
            };
            return new SteamProblemRow(
                game.AppId, game.Name, detail,
                skipped ? "Resume checks" : "Stop checking", !skipped);
        }).ToList();
        SteamProblemList.ItemsSource = rows;
        SteamProblemEmptyText.Visibility =
            rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        // The section stays collapsed by default; the count in the header says whether
        // expanding is worth it without the list consuming Settings scroll space.
        SteamProblemHeaderText.Text = rows.Count == 0
            ? "Games with achievement check problems"
            : $"Games with achievement check problems ({rows.Count})";
    }

    private string SelectedToastPosition()
    {
        foreach (var (radio, key) in _toastPositionOptions)
        {
            if (radio.IsChecked == true) return key;
        }
        return AppSettings.DefaultUnlockToastPosition;
    }

    /// <summary>Previews a sample toast at the currently selected (possibly unsaved) position.</summary>
    private void ToastTest_Click(object sender, RoutedEventArgs e) =>
        NotificationWindow.ShowTest(SelectedToastPosition());

    private void SteamProblemToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_setSteamAchievementSkip is null) return;
        if ((sender as FrameworkElement)?.DataContext is not SteamProblemRow row) return;
        _setSteamAchievementSkip(row.AppId, row.Skip);
        LoadUnresolvedSteamGames();
    }

    private void Swatch_Click(object sender, RoutedEventArgs e) =>
        AccentBox.Text = ((System.Windows.Controls.Button)sender).Tag?.ToString() ?? ThemeManager.DefaultAccent;

    private void BackgroundSwatch_Click(object sender, RoutedEventArgs e) =>
        BackgroundBox.Text = ((System.Windows.Controls.Button)sender).Tag?.ToString() ?? ThemeManager.DefaultBackground;

    // M-08/L-04 live preview (owner decision, 24 July 2026): a readable colour pair
    // applies the moment it is picked or typed; an unreadable or unparseable pair simply
    // doesn't preview — the contrast gate's message appears if a save is attempted.
    private void ThemeBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) =>
        PreviewTheme();

    private void PreviewTheme()
    {
        if (ThemeContrast.Validate(BackgroundBox.Text, AccentBox.Text) is not null) return;
        ThemeManager.TryApplyAccent(AccentBox.Text);
        ThemeManager.TryApplyBackground(BackgroundBox.Text);
    }

    private void RevertThemeToSaved()
    {
        ThemeManager.TryApplyAccent(_savedAccent);
        ThemeManager.TryApplyBackground(_savedBackground);
    }

    /// <summary>
    /// The host's teardown hook, called however the panel closes (buttons, the
    /// old window's X, the drawer's scrim or Esc): the L-04 theme revert must
    /// always run. After a save the baseline equals the preview, so it is a
    /// visual no-op.
    /// </summary>
    internal void OnHostClosed() => RevertThemeToSaved();

    /// <summary>A host-initiated cancel (scrim click, Esc) — same path as the Cancel button.</summary>
    internal void RequestCancel() => CloseRequested?.Invoke(false);

    [SuppressMessage("Design", "CA1031", Justification =
        "This user-facing support boundary must correlate and explain any local report failure.")]
    private async void CreateBugReportButton_Click(object sender, RoutedEventArgs e)
    {
        CreateBugReportButton.IsEnabled = false;
        try
        {
            var result = BugReportGenerator.Create(
                DiagnosticLog.Current, _settings, AppPaths.DataDir);
            var fileName = Path.GetFileName(result.FilePath);
            BugReportStatusText.Foreground =
                (System.Windows.Media.Brush)FindResource("UnlockGreen");
            // The fault code leads, because it is the one thing worth quoting in a chat
            // message: the same failure produces the same code on anyone else's machine.
            var faultLine = result.FaultCode is { } fault
                ? $"Fault code: {fault}"
                : "Fault code: none. No error was recorded, so describe what you saw.";
            BugReportStatusText.Text = $"Created {fileName}. {faultLine}";

            var open = await AskAsync(new AppDialog(
                "Achievement Tracker - bug report ready",
                $"Bug report created: {fileName}\n\n" +
                $"{faultLine}\n" +
                $"Install code: {result.InstallationId}\n" +
                $"Recent error events included: {result.IncludedEventCount}\n" +
                $"Response-shape summaries included: {result.IncludedResponseShapeCount}\n\n" +
                // Deliberately short (owner wording, 14 August 2026). The codes are in the file
                // name and the report itself, so asking anyone to quote them is redundant, and
                // the privacy summary lives in the report and the README rather than here.
                //
                // Points at GitHub from 0.53.6 (owner instruction, 15 August 2026). The search
                // -first line is the whole value of the fault code: the same failure produces
                // the same six characters on everyone's machine, so a matching open issue means
                // adding to it rather than filing a duplicate. People he knows personally are
                // told to send it to him directly instead, which needs no wording here.
                "Please report this at " + BugReportIssuesUrl + " and attach this file, " +
                "along with a brief description of what you were doing and what you saw.\n\n" +
                "Search the issues for your fault code first: the same problem produces the " +
                "same code for everyone, so it may already be reported.\n\n" +
                "Open the diagnostics folder now?",
                "Open folder", "Not now"));
            if (open) TryOpenDiagnosticsFolder();
        }
        catch (Exception ex)
        {
            var correlationId = DiagnosticLog.Current.WriteException(
                "Application", "Settings.CreateBugReport", ex);
            BugReportStatusText.Foreground = (System.Windows.Media.Brush)FindResource("TextError");
            BugReportStatusText.Text =
                $"The bug report could not be created (reference {correlationId}).";
            await NoticeAsync(
                "Achievement Tracker",
                "The bug report could not be created. " +
                $"Diagnostic reference: {correlationId}");
        }
        finally
        {
            CreateBugReportButton.IsEnabled = true;
        }
    }

    private void OpenDiagnosticsButton_Click(object sender, RoutedEventArgs e) =>
        TryOpenDiagnosticsFolder();

    private void ChooseBackupFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Choose the data backup folder" };
        var current = BackupFolderBox.Text.Trim();
        if (current.Length > 0 && Directory.Exists(current))
            dialog.InitialDirectory = current;
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        BackupFolderBox.Text = dialog.FolderName;
        // Owner-reported (22 July 2026): the folder must survive backing out of Settings
        // without Save — "Back up now" working implies it stuck, and the weekly auto-backup
        // never arms until the folder is persisted. Save it the moment it is chosen.
        _settings.BackupFolder = dialog.FolderName;
        if (!TrySaveSettings()) return;
        BackupStatusText.Text = "Backup folder saved.";
    }

    /// <summary>
    /// The recap-card screenshot folder. Saved the moment it is chosen, for the same reason
    /// the backup folder is: exporting a card is a thing the owner does from the Recap tab,
    /// not from Settings, so it must not depend on remembering to press Save here.
    /// </summary>
    private void ChooseScreenshotFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Choose the screenshot folder" };
        var current = ScreenshotFolderBox.Text.Trim();
        if (current.Length > 0 && Directory.Exists(current))
            dialog.InitialDirectory = current;
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        ScreenshotFolderBox.Text = dialog.FolderName;
        _settings.ScreenshotFolder = dialog.FolderName;
        if (!TrySaveSettings()) return;
        BackupStatusText.Text = "Screenshot folder saved.";
    }

    /// <summary>
    /// The readout says "off" at zero rather than "0 minutes", so the disabled state is
    /// obvious without reading the tooltip.
    /// </summary>
    private void UpdateSessionResumeText()
    {
        var minutes = (int)SessionResumeSlider.Value;
        SessionResumeText.Text = minutes == 0
            ? "off"
            : minutes == 1 ? "1 minute" : $"{minutes} minutes";
    }

    private void SessionResumeSlider_ValueChanged(
        object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        // The text block does not exist while the XAML is still being constructed.
        if (SessionResumeText is not null) UpdateSessionResumeText();
    }

    /// <summary>
    /// The Updates folder (0.55.2). Saved the moment it is chosen or cleared, like the other
    /// folders, so the header's Update button is looked for at once (0.55.4), without a Save. The line beneath says
    /// what the newest build there is right now.
    /// </summary>
    // RPCS3 (0.55.14). Unlike the Updates folder, nothing here saves on the spot: the folder
    // is a platform field, so it takes effect with Save like every other platform's connection.
    private void ChooseRpcs3FolderButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Choose the folder that holds rpcs3.exe" };
        var current = Rpcs3FolderBox.Text.Trim();
        if (current.Length > 0 && System.IO.Directory.Exists(current)) dialog.InitialDirectory = current;
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        Rpcs3FolderBox.Text = dialog.FolderName;
        RefreshRpcs3Folder(Rpcs3ProfileBox.SelectedItem as string);
    }

    private void ClearRpcs3FolderButton_Click(object sender, RoutedEventArgs e)
    {
        Rpcs3FolderBox.Text = "";
        RefreshRpcs3Folder(Rpcs3ProfileBox.SelectedItem as string);
    }

    /// <summary>
    /// The status line under the folder and the profile list, from what is on disk right now.
    /// Read-only: it counts folders and never opens a trophy file.
    /// </summary>
    private void RefreshRpcs3Folder(string? preferredProfile)
    {
        var folder = Rpcs3FolderBox.Text.Trim();
        var profiles = folder.Length > 0 && Core.Rpcs3.Rpcs3Install.IsInstallFolder(folder)
            ? Core.Rpcs3.Rpcs3Install.Profiles(folder)
            : [];
        var wanted = preferredProfile ?? Core.Rpcs3.Rpcs3Install.DefaultProfile;
        // The saved profile stays selectable even when the folder is not readable right now.
        var listed = profiles.Contains(wanted) ? profiles : [.. profiles, wanted];
        Rpcs3ProfileBox.ItemsSource = listed;
        Rpcs3ProfileBox.SelectedItem = wanted;
        Rpcs3FolderStatusText.Text = Core.Rpcs3.Rpcs3Install.Describe(folder, wanted);
    }

    private void ChooseUpdateFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Choose the folder you download new builds to" };
        var current = UpdateFolderBox.Text.Trim();
        if (current.Length > 0 && Directory.Exists(current))
            dialog.InitialDirectory = current;
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        UpdateFolderBox.Text = dialog.FolderName;
        _settings.UpdateFolder = dialog.FolderName;
        if (!TrySaveSettings()) return;
        RefreshUpdateFolderStatus();
        _updateFolderChanged?.Invoke();
    }

    private void ClearUpdateFolderButton_Click(object sender, RoutedEventArgs e)
    {
        UpdateFolderBox.Text = "";
        _settings.UpdateFolder = null;
        if (!TrySaveSettings()) return;
        RefreshUpdateFolderStatus();
        _updateFolderChanged?.Invoke();
    }

    /// <summary>
    /// Check now (0.55.5): the same two looks a folder change runs, on demand. The line beneath
    /// the folder says what is there; the host decides whether the header's button shows.
    /// </summary>
    private void CheckUpdateFolderButton_Click(object sender, RoutedEventArgs e)
    {
        RefreshUpdateFolderStatus();
        _checkForUpdates?.Invoke();
    }

    /// <summary>The wait can be chosen only while Start with Windows is on, and only where
    /// the box itself can be changed (a published build).</summary>
    private void UpdateStartupDelayEnabled() =>
        StartupDelayBox.IsEnabled = WindowsStartup.IsPublishedBuild && StartWithWindowsBox.IsChecked == true;

    private void RefreshUpdateFolderStatus()
    {
        var folder = string.IsNullOrWhiteSpace(UpdateFolderBox.Text) ? null : UpdateFolderBox.Text.Trim();
        var running = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3);
        UpdateFolderStatusText.Text = UpdateFolder.Describe(
            folder,
            UpdateFolder.Scan(folder, static path => System.Diagnostics.FileVersionInfo.GetVersionInfo(path).FileVersion),
            running);
    }

    private void ClearScreenshotFolderButton_Click(object sender, RoutedEventArgs e)
    {
        ScreenshotFolderBox.Text = "";
        _settings.ScreenshotFolder = null;
        if (!TrySaveSettings()) return;
        BackupStatusText.Text = "Screenshot folder cleared. Exports will ask where to save.";
    }

    [SuppressMessage("Design", "CA1031", Justification =
        "The manual backup is a fail-soft owner action; any failure is shown in the status line.")]
    private async void BackupNowButton_Click(object sender, RoutedEventArgs e)
    {
        var folder = BackupFolderBox.Text.Trim();
        if (folder.Length == 0)
        {
            BackupStatusText.Text = "Choose a backup folder first.";
            return;
        }
        BackupNowButton.IsEnabled = false;
        BackupStatusText.Text = "Backing up…";
        try
        {
            var zipPath = await Task.Run(() => DataBackup.CreateBackup(folder, DateTimeOffset.Now));
            BackupStatusText.Text = $"Backed up to {zipPath}";
            // Same immediate-persist rule as the folder above: the label must
            // survive backing out of Settings without Save. The weekly clock
            // (LastAutoBackupAt) is deliberately not advanced by a manual backup.
            _settings.LastManualBackupAt = DateTimeOffset.Now;
            if (!TrySaveSettings()) return;
            LastBackupText.Text = DataBackup.DescribeLastBackup(
                _settings.LastAutoBackupAt, _settings.LastManualBackupAt);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current.WriteException(
                "Application", "Backup.Manual", ex, severity: "Warning");
            BackupStatusText.Text = $"Backup failed: {ex.Message}";
        }
        finally
        {
            BackupNowButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// Stages a backup restore (owner design, 31 July 2026): settings + cache as
    /// ONE unit, applied at the next launch — never a live swap under a running
    /// app. Confirming closes the app; App.OnStartup applies the staged zip.
    /// </summary>
    [SuppressMessage("Design", "CA1031", Justification =
        "The restore staging is a fail-soft owner action; any failure is shown in the status line.")]
    private async void RestoreBackupButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose the backup to restore",
            Filter = $"Achievement Tracker backups|{DataBackup.FilePrefix}*.zip|Zip archives|*.zip",
        };
        var folder = BackupFolderBox.Text.Trim();
        if (folder.Length > 0 && Directory.Exists(folder)) dialog.InitialDirectory = folder;
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;

        var confirm = await AskAsync(new AppDialog(
            "Achievement Tracker - restore backup",
            $"Restore {Path.GetFileName(dialog.FileName)}?\n\n" +
            "Settings and cached data restore together, replacing the current files " +
            "(the replaced files are kept as *.pre-restore copies). The app will close " +
            "now and the restore applies when it next starts.\n\n" +
            "If Bitdefender's ransomware auto-restore is enabled on this machine, " +
            "temporarily disable it before reopening the app: it can silently " +
            "resurrect the replaced files mid-restore.",
            "Restore"));
        if (!confirm) return;

        try
        {
            DataBackup.StageRestore(dialog.FileName);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current.WriteException(
                "Application", "Backup.RestoreStage", ex, severity: "Warning");
            BackupStatusText.Text = $"Restore not staged: {ex.Message}";
            return;
        }

        BackupStatusText.Text = "Restore staged. Closing…";
        // A real exit (code review M21): the restore applies at the NEXT start, and with Close to
        // tray on a plain Close only hid the window, so the app kept running on the old data and
        // the staged restore waited for whenever the app happened to be quit.
        if (Window.GetWindow(this) is MainWindow main) main.RequestExit();
        else Window.GetWindow(this)?.Close();
    }

    [SuppressMessage("Design", "CA1031", Justification =
        "Opening diagnostics is a fail-soft support action; every shell failure is correlated and shown.")]
    private void TryOpenDiagnosticsFolder()
    {
        try
        {
            AchievementTracker.App.DiagnosticFolder.Open();
        }
        catch (Exception ex)
        {
            var correlationId = DiagnosticLog.Current.WriteException(
                "Application", "Settings.OpenDiagnostics", ex);
            // Nothing waits on the answer: the failure is logged, the notice is just shown.
            _ = NoticeAsync(
                "Achievement Tracker",
                "The diagnostics folder could not be opened. " +
                $"Diagnostic reference: {correlationId}");
        }
    }

    private void SaveOnlyButton_Click(object sender, RoutedEventArgs e)
    {
        ErrorText.Text = "";
        ErrorText.Foreground = (System.Windows.Media.Brush)FindResource("TextError");
        var apiKey = ApiKeyBox.Password.Trim();
        var idInput = SteamIdBox.Text.Trim();
        if (!ValidateLocalFields(apiKey, idInput)) return;

        var existingApiKey = SettingsStore.TryGetApiKey(_settings);
        var previousInput = _settings.SteamAccountInput ?? _settings.SteamId64 ?? "";
        var stagedSteam = SteamConnectionStaging.ForSaveOnly(
            apiKey, idInput, existingApiKey, previousInput,
            _settings.SteamId64, _settings.PersonaName);
        _settings.SteamAccountInput = stagedSteam.AccountInput;
        _settings.SteamId64 = stagedSteam.ActiveSteamId64;
        _settings.PersonaName = stagedSteam.PersonaName;
        if (apiKey.Length == 0)
            _settings.ApiKeyProtected = null;
        else
            SettingsStore.SetApiKey(_settings, apiKey);

        var xboxKey = XboxKeyBox.Password.Trim();
        var existingXboxKey = SettingsStore.TryGetXboxApiKey(_settings);
        if (xboxKey.Length == 0)
        {
            _settings.XboxXuid = null;
            _settings.XboxGamertag = null;
            _settings.XboxGamerscore = null;
            _settings.XboxApiKeyProtected = null;
        }
        else
        {
            SettingsStore.SetXboxApiKey(_settings, xboxKey);
            if (xboxKey != existingXboxKey)
            {
                // A changed key may belong to another account. It remains
                // encrypted, but is not activated until Test & Save identifies it.
                _settings.XboxXuid = null;
                _settings.XboxGamertag = null;
                _settings.XboxGamerscore = null;
            }
        }

        var npsso = PsnNpssoBox.Password.Trim();
        var existingNpsso = SettingsStore.TryGetPsnNpsso(_settings);
        if (npsso.Length == 0)
        {
            _settings.PsnAccountId = null;
            _settings.PsnOnlineId = null;
            ClearPsnTrophyCounts();
            _settings.PsnNpssoProtected = null;
        }
        else
        {
            SettingsStore.SetPsnNpsso(_settings, npsso);
            if (npsso != existingNpsso)
            {
                // Same rule as Xbox: an unvalidated token is stored but not
                // activated until Test & Save identifies the account.
                _settings.PsnAccountId = null;
                _settings.PsnOnlineId = null;
                ClearPsnTrophyCounts();
            }
        }

        CommitLocalFields();
        if (!TrySaveSettings()) return;
        HasSaved = true;
        _savedAccent = _settings.AccentColor ?? ThemeManager.DefaultAccent;
        _savedBackground = _settings.BackgroundColor ?? ThemeManager.DefaultBackground;
        ErrorText.Foreground = (System.Windows.Media.Brush)FindResource("UnlockGreen");
        ErrorText.Text = "Settings saved. You can continue making changes or close this window.";
    }

    private async void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        ErrorText.Text = "";
        ErrorText.Foreground = (System.Windows.Media.Brush)FindResource("TextError");
        var apiKey = ApiKeyBox.Password.Trim();
        var idInput = SteamIdBox.Text.Trim();

        if ((apiKey.Length == 0) != (idInput.Length == 0))
        {
            ErrorText.Text = "To connect Steam, enter both its API key and SteamID/profile URL. Leave both empty to use Xbox only.";
            return;
        }

        // M-08: an unreadable pairing is rejected with the measured contrast before
        // anything is applied — the fixed light text palette is never derived.
        if (ThemeContrast.Validate(BackgroundBox.Text, AccentBox.Text) is { } themeProblem)
        {
            ErrorText.Text = themeProblem;
            return;
        }

        SetBusy(true);
        try
        {
            // Test only the selected platform. Retesting every populated field made an
            // unrelated service failure (for example an OpenXBL 429) block PSN setup.
            var selectedTab = SettingsTabs.SelectedIndex;
            string? steamId = null;
            Core.Models.PlayerSummary? summary = null;
            if (selectedTab == 1 && apiKey.Length > 0)
            {
                var client = new SteamWebApiClient(App.Http, apiKey);
                steamId = await SteamIdResolver.ResolveAsync(client, idInput);
                summary = await client.GetPlayerSummaryAsync(steamId);
            }

            var xboxKey = XboxKeyBox.Password.Trim();
            Core.Xbox.XboxAccount? xboxAccount = null;
            if (selectedTab == 2 && xboxKey.Length > 0)
            {
                // CR-22: paced by the same bucket as the watcher — this dialog is modal and the
                // old client is still alive behind it, so its own bucket would be invisible to it.
                var xboxClient = new Core.Xbox.OpenXblClient(App.Http, xboxKey, App.XboxRequests);
                xboxAccount = await xboxClient.GetAccountAsync();
            }

            var npsso = PsnNpssoBox.Password.Trim();
            Core.Psn.PsnAccount? psnAccount = null;
            if (selectedTab == 3 && npsso.Length > 0)
            {
                using var psnClient = new Core.Psn.PsnClient(App.Http, new Core.Psn.PsnAuthenticator(npsso));
                psnAccount = await psnClient.GetAccountAsync();
            }

            // No settings mutate until the selected platform check succeeds.
            ApplySteamConnection(apiKey, idInput, selectedTab == 1, steamId, summary);
            ApplyXboxConnection(xboxKey, selectedTab == 2, xboxAccount);
            ApplyPsnConnection(npsso, selectedTab == 3, psnAccount);

            CommitLocalFields();
            if (!TrySaveSettings()) return;
            _savedAccent = _settings.AccentColor ?? ThemeManager.DefaultAccent;
            _savedBackground = _settings.BackgroundColor ?? ThemeManager.DefaultBackground;
            HasSaved = true;
            CloseRequested?.Invoke(true);
        }
        catch (SteamApiException ex)
        {
            DiagnosticLog.Current.WriteException("Steam", "Settings.TestConnection", ex);
            ErrorText.Text = ex.Message;
        }
        catch (Core.Xbox.XboxApiException ex)
        {
            DiagnosticLog.Current.WriteException("Xbox", "Settings.TestConnection", ex);
            ErrorText.Text = $"Xbox: {ex.Message}";
        }
        catch (Core.Psn.PsnApiException ex)
        {
            DiagnosticLog.Current.WriteException(
                "PlayStation", "Settings.TestConnection", ex);
            ErrorText.Text = $"PlayStation: {ex.Message}";
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current.WriteException(
                "Application", "Settings.TestConnection", ex);
            ErrorText.Text = $"Unexpected error: {ex.Message}";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void ApplySteamConnection(
        string apiKey,
        string idInput,
        bool wasTested,
        string? steamId,
        Core.Models.PlayerSummary? summary)
    {
        if (apiKey.Length == 0)
        {
            _settings.SteamAccountInput = null;
            _settings.SteamId64 = null;
            _settings.PersonaName = null;
            _settings.ApiKeyProtected = null;
            return;
        }

        var existingApiKey = SettingsStore.TryGetApiKey(_settings);
        var previousInput = _settings.SteamAccountInput ?? _settings.SteamId64 ?? "";
        _settings.SteamAccountInput = idInput;
        SettingsStore.SetApiKey(_settings, apiKey);
        if (wasTested)
        {
            var validated = SteamConnectionStaging.ForValidated(
                idInput, steamId ?? throw new InvalidOperationException("Steam validation returned no account ID."),
                summary?.PersonaName);
            _settings.SteamAccountInput = validated.AccountInput;
            _settings.SteamId64 = validated.ActiveSteamId64;
            _settings.PersonaName = validated.PersonaName;
        }
        else if (apiKey != existingApiKey || idInput != previousInput)
        {
            _settings.SteamId64 = null;
            _settings.PersonaName = null;
        }
    }

    private void ApplyXboxConnection(string xboxKey, bool wasTested, Core.Xbox.XboxAccount? account)
    {
        if (xboxKey.Length == 0)
        {
            _settings.XboxXuid = null;
            _settings.XboxGamertag = null;
            _settings.XboxGamerscore = null;
            _settings.XboxApiKeyProtected = null;
            return;
        }

        var existingKey = SettingsStore.TryGetXboxApiKey(_settings);
        SettingsStore.SetXboxApiKey(_settings, xboxKey);
        if (wasTested)
        {
            _settings.XboxXuid = account?.Xuid;
            _settings.XboxGamertag = account?.Gamertag;
            _settings.XboxGamerscore = account?.Gamerscore;
        }
        else if (xboxKey != existingKey)
        {
            _settings.XboxXuid = null;
            _settings.XboxGamertag = null;
            _settings.XboxGamerscore = null;
        }
    }

    private void ApplyPsnConnection(string npsso, bool wasTested, Core.Psn.PsnAccount? account)
    {
        if (npsso.Length == 0)
        {
            _settings.PsnAccountId = null;
            _settings.PsnOnlineId = null;
            ClearPsnTrophyCounts();
            _settings.PsnNpssoProtected = null;
            return;
        }

        var existingNpsso = SettingsStore.TryGetPsnNpsso(_settings);
        SettingsStore.SetPsnNpsso(_settings, npsso);
        if (wasTested)
        {
            _settings.PsnAccountId = account?.AccountId;
            _settings.PsnOnlineId = account?.OnlineId;
            SetPsnTrophyCounts(account?.EarnedTrophies);
            _settings.PsnTrophyLevel = account?.TrophyLevel;
            _settings.PsnTrophyLevelProgress = account?.TrophyLevelProgress;
        }
        else if (npsso != existingNpsso)
        {
            _settings.PsnAccountId = null;
            _settings.PsnOnlineId = null;
            ClearPsnTrophyCounts();
        }
    }

    private void SetPsnTrophyCounts(Core.Psn.PsnTrophyCounts? counts)
    {
        _settings.PsnTrophyTotal = counts?.Total;
        _settings.PsnBronzeTrophies = counts?.Bronze;
        _settings.PsnSilverTrophies = counts?.Silver;
        _settings.PsnGoldTrophies = counts?.Gold;
        _settings.PsnPlatinumTrophies = counts?.Platinum;
        if (counts is null)
        {
            _settings.PsnTrophyLevel = null;
            _settings.PsnTrophyLevelProgress = null;
        }
    }

    private void ClearPsnTrophyCounts() => SetPsnTrophyCounts(null);

    private void CancelButton_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(false);

    private bool ValidateLocalFields(string apiKey, string idInput)
    {
        if ((apiKey.Length == 0) != (idInput.Length == 0))
        {
            ErrorText.Text = "To connect Steam, enter both its API key and SteamID/profile URL. Leave both empty to use Xbox only.";
            return false;
        }
        // M-08: same contrast gate as Test & Save. Application happens only through the
        // live preview and the close-time revert — never as a validation side effect (L-04).
        if (ThemeContrast.Validate(BackgroundBox.Text, AccentBox.Text) is { } themeProblem)
        {
            ErrorText.Text = themeProblem;
            return false;
        }
        return true;
    }

    private void CommitLocalFields()
    {
        if (int.TryParse(PollBox.Text.Trim(), out var poll))
            _settings.PollIntervalSeconds = Math.Max(15, poll);
        if (int.TryParse(BannerSecondsBox.Text.Trim(), out var bannerSeconds))
            _settings.UnlockBannerSeconds = AppSettings.ClampUnlockBannerSeconds(bannerSeconds);
        _settings.UnlockSoundEnabled = UnlockSoundBox.IsChecked == true;
        _settings.RaiseWindowOnUnlock = RaiseOnUnlockBox.IsChecked == true;
        _settings.ShowNowPlayingToast = NowPlayingToastBox.IsChecked == true;
        _settings.RecapAutoOpen = RecapAutoOpenBox.IsChecked == true;
        _settings.ShowRecapToast = RecapToastBox.IsChecked == true;
        _settings.AutoOpenTrackedGame = AutoOpenTrackedGameBox.IsChecked == true;
        // A Debug save leaves the published build's choice exactly as it was.
        if (WindowsStartup.IsPublishedBuild)
        {
            _settings.StartWithWindows = StartWithWindowsBox.IsChecked == true;
            _settings.StartupDelayMinutes = AppSettings.ClampStartupDelayMinutes(StartupDelayBox.SelectedIndex);
        }
        _settings.CloseToTray = CloseToTrayBox.IsChecked == true;
        _settings.HideUnconfiguredPlatforms = HideUnconfiguredPlatformsBox.IsChecked == true;
        _settings.UpdateFolder = string.IsNullOrWhiteSpace(UpdateFolderBox.Text) ? null : UpdateFolderBox.Text.Trim();
        _settings.ScreenshotFolder = string.IsNullOrWhiteSpace(ScreenshotFolderBox.Text)
            ? null
            : ScreenshotFolderBox.Text.Trim();
        _settings.SessionResumeMinutes =
            AppSettings.ClampSessionResumeMinutes((int)SessionResumeSlider.Value);
        _settings.UnlockToastPosition = SelectedToastPosition();
        _settings.SteamShowOnlyAchievementGames = SteamOnlyAchievementsBox.IsChecked == true;
        _settings.SteamHideInactiveGames = SteamHideInactiveBox.IsChecked == true;
        _settings.SteamShowHiddenNames = SteamShowHiddenNamesBox.IsChecked == true;
        _settings.SteamLocalMode = SteamLocalModeBox.IsChecked == true;
        _settings.BackupFolder = string.IsNullOrWhiteSpace(BackupFolderBox.Text)
            ? null
            : BackupFolderBox.Text.Trim();
        if (int.TryParse(XboxPollBox.Text.Trim(), out var xboxPoll))
            _settings.XboxPollIntervalSeconds = Math.Max(60, xboxPoll);
        _settings.XboxAutoSyncPaused = XboxAutoSyncPausedBox.IsChecked == true;
        _settings.XboxShowOnlyAchievementGames = XboxOnlyAchievementsBox.IsChecked == true;
        _settings.XboxHideInactiveTitles = XboxHideInactiveBox.IsChecked == true;
        _settings.XboxShowHiddenNames = XboxShowHiddenNamesBox.IsChecked == true;
        _settings.XboxHidePlayStationPresence = XboxHidePlayStationBox.IsChecked == true;
        _settings.XboxRtaEnabled = XboxRtaEnabledBox.IsChecked == true;
        if (int.TryParse(PsnPollBox.Text.Trim(), out var psnPoll))
            _settings.PsnPollIntervalSeconds = Math.Max(60, psnPoll);
        _settings.PsnAutoSyncPaused = PsnAutoSyncPausedBox.IsChecked == true;
        _settings.PsnShowOnlyTrophyGames = PsnOnlyTrophiesBox.IsChecked == true;
        _settings.PsnHideInactiveGames = PsnHideInactiveBox.IsChecked == true;
        _settings.PsnShowHiddenNames = PsnShowHiddenNamesBox.IsChecked == true;

        _settings.Rpcs3Folder = string.IsNullOrWhiteSpace(Rpcs3FolderBox.Text) ? null : Rpcs3FolderBox.Text.Trim();
        if (Rpcs3ProfileBox.SelectedItem is string rpcs3Profile) _settings.Rpcs3Profile = rpcs3Profile;
        _settings.Rpcs3UnlockPopups = Rpcs3UnlockPopupsBox.IsChecked == true;
        _settings.Rpcs3RecordSessions = Rpcs3RecordSessionsBox.IsChecked == true;
        _settings.Rpcs3ShowOnlyTrophyGames = Rpcs3OnlyTrophiesBox.IsChecked == true;
        _settings.Rpcs3ShowHiddenNames = Rpcs3ShowHiddenNamesBox.IsChecked == true;
        _settings.AccentColor = AccentBox.Text.Trim();
        _settings.BackgroundColor = BackgroundBox.Text.Trim();
        _settings.UiScalePercent = AppSettings.ClampUiScalePercent((int)Math.Round(UiScaleSlider.Value));
        ThemeManager.ApplyUiScale(_settings.UiScalePercent);
    }

    private void UpdateXboxRtaStatus()
    {
        var connected = _settings.XboxLiveRefreshTokenProtected is not null;
        XboxRtaStatusText.Text = connected
            ? "Connected: Xbox pushes unlocks to the app within seconds."
            : "Not connected: unlocks arrive via the normal checks.";
        XboxRtaConnectButton.Content = connected ? "Reconnect" : "Connect";
        XboxRtaDisconnectButton.IsEnabled = connected;
    }

    private void XboxRtaConnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_settings.XboxXuid))
        {
            XboxRtaStatusText.Text =
                "Connect the OpenXBL key above (Test & Save) first: the sign-in is " +
                "checked against that account.";
            return;
        }

        var dialog = new Views.XboxLiveConnectWindow(_settings.XboxXuid) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true || dialog.RefreshToken is null)
        {
            UpdateXboxRtaStatus();
            return;
        }

        // The 0.45.5 backup-folder rule: a completed sign-in persists the moment it
        // succeeds — backing out of Settings without Save must not discard it. HasSaved
        // makes the main window reconfigure on close so the connection starts now.
        PlatformSetup.ApplyXboxRealtime(_settings, dialog.RefreshToken);
        if (!TrySaveSettings())
        {
            // D18: the sign-in is held here (the panel edits the live settings object) and
            // written by the next successful Save. HasSaved stays false on purpose: the reload
            // it triggers re-reads settings.json, which would drop the unsaved sign-in.
            UpdateXboxRtaStatus();
            XboxRtaStatusText.Text =
                "Signed in, but not saved yet because the settings file is in use. " +
                "Press Save to keep it.";
            return;
        }
        HasSaved = true;
        UpdateXboxRtaStatus();
        XboxRtaStatusText.Text =
            $"Connected as {dialog.Gamertag ?? _settings.XboxGamertag}: real-time " +
            "unlocks start when Settings closes.";
    }

    private void XboxRtaDisconnectButton_Click(object sender, RoutedEventArgs e)
    {
        // Symmetric with connect: the removal persists immediately (only this field).
        // Clearing the was-connected marker too keeps a DELIBERATE disconnect quiet —
        // the amber reconnect banner is only for a sign-in that disappears on its own.
        _settings.XboxLiveRefreshTokenProtected = null;
        _settings.XboxRtaWasConnected = false;
        if (!TrySaveSettings()) return;
        HasSaved = true;
        UpdateXboxRtaStatus();
    }

    /// <summary>
    /// Every save this panel makes (code review M23, owner decision D18). A settings file held
    /// by another program used to throw out of these handlers into the fatal handler and close
    /// the app; now the panel stays open with its edits and says so, and Save can be pressed
    /// again. Callers stop on false: nothing after a failed save may claim it was saved.
    /// </summary>
    private bool TrySaveSettings()
    {
        if (SettingsStore.TrySave(_settings)) return true;
        ErrorText.Foreground = (System.Windows.Media.Brush)FindResource("TextError");
        ErrorText.Text = SettingsStore.SaveBlockedMessage;
        return false;
    }

    private void SetBusy(bool busy)
    {
        SaveOnlyButton.IsEnabled = !busy;
        SaveButton.IsEnabled = !busy;
        SaveButton.Content = busy ? "Testing…" : "Test & Save";
    }

    /// <summary>
    /// Shows the what's-new dialog again, on the About tab's button.
    /// </summary>
    /// <remarks>
    /// The drawer stays open behind it. The dialog is a root overlay of the main window at a
    /// higher ZIndex, exempted from the drawer's input block in
    /// <c>MainWindow.SetBackgroundBlocked</c>, so it renders above the drawer with working
    /// buttons. Closing it with "Got it" returns to Settings exactly where they left it, which
    /// is why this does not close the drawer first: doing so would throw away any unsaved edits.
    /// </remarks>
    private void ShowWhatsNewButton_Click(object sender, RoutedEventArgs e) => _showWhatsNew?.Invoke();

    private void Hyperlink_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }
}
