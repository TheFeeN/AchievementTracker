using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using AchievementTracker.App.ViewModels;
using AchievementTracker.Core.Services;

namespace AchievementTracker.App;

public partial class MainWindow : Window
{
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(3);
    private Task<bool>? _cleanup;
    private bool _cleanupFinished;
    private bool _exitRequested;
    private bool _initialised;
    private TrayIcon? _trayIcon;
    private Views.SettingsPanel? _settingsPanel;
    private TaskCompletionSource<bool>? _settingsResult;

    /// <summary>
    /// Hosts the settings panel as a drawer sliding in from the top right
    /// (owner request, 31 July 2026 — replaces the modal Settings window).
    /// The scrim blocks the mouse and the other root children are disabled so
    /// keyboard focus cannot tab into the dimmed app. The returned task
    /// completes with the Test &amp; Save result, exactly as ShowDialog did.
    /// </summary>
    /// <summary>
    /// Shows the first-run welcome as a modal owned by this window (0.53.7). A separate Window
    /// rather than another drawer: it is its own flow, and the drawer is already the Settings
    /// surface this hands off to.
    /// </summary>
    internal Task<Views.WelcomeChoice> ShowWelcomeAsync(
        Core.Storage.AppSettings settings,
        Func<Views.WelcomeChoice, string, string, Task<SetupResult>> connect)
    {
        var window = new Views.WelcomeWindow(settings, connect, () => OfferXboxRealtimeAsync(settings))
        {
            Owner = this,
        };
        window.ShowDialog();
        return Task.FromResult(window.Skipped ? Views.WelcomeChoice.Skipped : Views.WelcomeChoice.Steam);
    }

    /// <summary>
    /// The optional Xbox real-time sign-in, offered on the Xbox path after the key works. Reuses
    /// the existing connect window rather than repeating Microsoft's device-code flow.
    /// </summary>
    /// <remarks>
    /// ⚠ Until 0.54.4 this threw the result away. It showed the dialog and returned, never testing
    /// the dialog result, never reading <c>RefreshToken</c>, never persisting and never saving, so
    /// a user who completed Microsoft's device-code flow — opening microsoft.com/link on a phone
    /// and approving it — got nothing stored and no indication of that. It also passed a null
    /// expected XUID, which silently disables the wrong-Microsoft-account guard, because
    /// <c>XboxLiveAuth</c> only enforces that comparison when it is given one to compare against.
    /// <para>
    /// Saving here is what makes the connection start: <c>MainViewModel.RunWelcomeAsync</c> reloads
    /// from settings once the wizard closes, exactly as a Settings save does.
    /// </para>
    /// </remarks>
    private Task OfferXboxRealtimeAsync(Core.Storage.AppSettings settings)
    {
        var dialog = new Views.XboxLiveConnectWindow(settings.XboxXuid) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.RefreshToken is null) return Task.CompletedTask;

        PlatformSetup.ApplyXboxRealtime(settings, dialog.RefreshToken);
        Core.Storage.SettingsStore.Save(settings);
        return Task.CompletedTask;
    }

    internal Task<bool> ShowSettingsDrawerAsync(Views.SettingsPanel panel)
    {
        if (_settingsResult is not null) return _settingsResult.Task; // already open
        _settingsPanel = panel;
        _settingsResult = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        panel.CloseRequested += CloseSettingsDrawer;
        panel.DialogPresenter = ShowDialogAsync;   // themed questions and notices (0.54.29)
        SettingsDrawerHost.Content = panel;
        SetBackgroundBlocked(true);
        SettingsOverlay.Visibility = Visibility.Visible;
        SettingsDrawerSlide.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(SettingsDrawer.Width + 10, 0, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
        panel.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        return _settingsResult.Task;
    }

    private void CloseSettingsDrawer(bool saved)
    {
        if (_settingsResult is null || _settingsPanel is null) return;
        var panel = _settingsPanel;
        var result = _settingsResult;
        _settingsPanel = null;
        _settingsResult = null;
        panel.CloseRequested -= CloseSettingsDrawer;

        var slideOut = new DoubleAnimation(0, SettingsDrawer.Width + 10, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
        };
        slideOut.Completed += (_, _) =>
        {
            SettingsOverlay.Visibility = Visibility.Collapsed;
            SettingsDrawerHost.Content = null;
        };
        SettingsDrawerSlide.BeginAnimation(TranslateTransform.XProperty, slideOut);
        SetBackgroundBlocked(false);

        // However the drawer closes, the panel teardown must run (L-04 theme revert).
        panel.OnHostClosed();
        result.TrySetResult(saved);
    }

    private void SettingsScrim_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
        _settingsPanel?.RequestCancel();

    /// <summary>UIX-07: the dialogs asked for, one on screen at a time, each with its own answer.</summary>
    private readonly DialogQueue _dialogs = new();

    /// <summary>A themed dialog is on screen (the Esc ladder answers it first).</summary>
    private bool DialogOpen => _dialogs.Open is not null;

    /// <summary>
    /// The themed in-window dialog (owner request, 4 August 2026, for the update confirm;
    /// every other notice and confirm migrated to it in 0.54.29 on his "any future tooltips
    /// or pop up or whatever default to the theme of the app"). Built on the settings-drawer
    /// pattern so it inherits the same scrim, the same focus blocking, and the same
    /// task-returning contract. True means the OK button; a one-button notice always
    /// resolves true.
    /// </summary>
    /// <remarks>
    /// The overlay sits at ZIndex 40, above the drawer, because Settings raises questions of
    /// its own (restore a backup, open the diagnostics folder). Closing it re-blocks the
    /// background whenever the drawer is still up, since the drawer's own block was undone
    /// by the shared helper.
    /// </remarks>
    internal Task<bool> ShowDialogAsync(AppDialog dialog)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        // UIX-07: a dialog asked for while one is open waits its turn and gets its own answer
        // (it used to be handed the open dialog's answer without ever being shown).
        var answer = _dialogs.Request(dialog, out var showNow);
        if (showNow) PresentDialog(dialog);
        return answer;
    }

    private void PresentDialog(AppDialog dialog)
    {
        ConfirmTitle.Text = dialog.Title;
        ConfirmMessage.Text = dialog.Message;
        ConfirmOkButton.Content = dialog.OkText;
        ConfirmCancelButton.Content = dialog.CancelText ?? "Cancel";
        ConfirmCancelButton.Visibility =
            dialog.CancelText is null ? Visibility.Collapsed : Visibility.Visible;
        SetBackgroundBlocked(true);
        ConfirmOverlay.Visibility = Visibility.Visible;
        // The safe option is the one that has focus: Cancel when there is one, else OK.
        if (dialog.CancelText is null) ConfirmOkButton.Focus();
        else ConfirmCancelButton.Focus();
    }

    /// <summary>The update confirm, the dialog's first caller; the view model's presenter seam.</summary>
    internal Task<bool> ShowConfirmAsync(string message) =>
        ShowDialogAsync(new AppDialog("Achievement Tracker", message, "Update and restart"));

    /// <summary>A one-button notice: something the user must see, nothing to decide.</summary>
    internal Task ShowNoticeAsync(string title, string message) =>
        ShowDialogAsync(new AppDialog(title, message, "OK", CancelText: null));

    private void CloseConfirm(bool answer)
    {
        if (!DialogOpen) return;
        if (_dialogs.Answer(answer) is { } next)
        {
            PresentDialog(next);   // the next question in line, its own answer awaited
            return;
        }
        ConfirmOverlay.Visibility = Visibility.Collapsed;
        // The drawer keeps its block, and so does an open game recap card (0.54.37): a failed
        // export's notice is answered while the card is still up.
        SetBackgroundBlocked(_settingsPanel is not null || _shownGameCard is not null);
    }

    private void ConfirmOk_Click(object sender, RoutedEventArgs e) => CloseConfirm(true);

    private void ConfirmCancel_Click(object sender, RoutedEventArgs e) => CloseConfirm(false);

    /// <summary>Dismisses the "what's new" dialog; the version was recorded when it opened.</summary>
    private void WhatsNewDismiss_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.DismissWhatsNew();
    }

    /// <summary>
    /// Saves the last-session card as a PNG (owner decision, 31 July 2026:
    /// "something i can screenshot or export to a .png to potentially share" —
    /// deliberately no toast). Purely local: the file goes wherever the owner
    /// picks and nothing is uploaded. The Export button hides during the render
    /// so the image is clean.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification =
        "The export is a fail-soft owner action; failures land in diagnostics and a dialog.")]
    private async void ExportLastSessionButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_shownRecap is not { } shown) return;
            await SaveSessionCardAsync(shown.Card, shown.Bitmap);
        }
        catch (Exception ex)
        {
            ReportCardFailure("SessionRecap.Export", ex);
        }
    }

    /// <summary>
    /// Picking a game in the Recap tab's game list (the 14 Aug 2026 rework; the whole tab
    /// since 4 Sept 2026): its newest session's card shows, under the same latest-wins
    /// render contract as picking a session — only a CHANGED card clears the shown bitmap.
    /// </summary>
    private void RecapArchiveGame_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not ViewModels.MainViewModel vm ||
            sender is not FrameworkElement { Tag: ViewModels.RecapArchiveGameViewModel game })
        {
            return;
        }

        if (!vm.Stats.SelectArchiveGame(game)) return;
        _shownRecap = null;
        RefreshShownRecap();
    }

    /// <summary>
    /// Picking an archived session — the same latest-wins render contract as the strip
    /// chips (0.52.56): only a CHANGED card clears the shown bitmap and re-renders.
    /// </summary>
    private void RecapArchiveSession_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not ViewModels.MainViewModel vm ||
            sender is not FrameworkElement { Tag: string identity })
        {
            return;
        }

        if (!vm.Stats.SelectArchiveSession(identity)) return;
        _shownRecap = null;
        RefreshShownRecap();
    }

    /// <summary>The card currently drawn on the Recap tab, and the data behind it.</summary>
    /// <remarks>
    /// The Export button writes THIS bitmap. Keeping the displayed image and the saved file
    /// as one object is the invariant that used to need a check to defend when the card
    /// lived in a separate window — inline, it is true by construction.
    /// </remarks>
    private (Core.Services.SessionCardData Card, System.Windows.Media.Imaging.BitmapSource Bitmap)? _shownRecap;
    private bool _recapRenderInFlight;

    /// <summary>
    /// Draws the latest card on the Recap tab if it is not already there.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Rendering is deferred to the tab rather than done when a session ends, because a
    /// render costs an artwork request and a card nobody has looked at does not need one.
    /// </para>
    /// <para>
    /// The in-flight flag matters: the render is asynchronous, so without it a tab switch
    /// arriving while the first render is still fetching artwork would start a second one.
    /// But the flag alone SWALLOWS a refresh that arrives mid-render — owner-reported
    /// 12 August 2026: a history chip clicked while the previous card's artwork was still
    /// loading moved the selection and painted nothing, leaving the OLD card on screen,
    /// and re-clicking the chip no-oped because the selection had already moved. So the
    /// completion path below re-checks: if the wanted card changed while this render flew,
    /// the swallowed refresh runs now. An UNCHANGED card must not retry here — a render
    /// that failed would loop its own error dialog.
    /// </para>
    /// </remarks>
    private void RefreshShownRecap()
    {
        if (_recapRenderInFlight) return;
        if (!ReferenceEquals(PlatformTabs.SelectedItem, RecapTab)) return;
        if (DataContext is not ViewModels.MainViewModel vm ||
            vm.Stats.LastSessionCard is not { } card)
        {
            return;
        }
        if (!NeedsRender(_shownRecap?.Card, card)) return;

        _recapRenderInFlight = true;
        _ = ShowRecapCardAsync(card, canSave: true)
            .ContinueWith(_ =>
            {
                _recapRenderInFlight = false;
                if (DataContext is ViewModels.MainViewModel latest
                    && !ReferenceEquals(latest.Stats.LastSessionCard, card))
                {
                    RefreshShownRecap();
                }
            }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>
    /// Whether the Recap tab must draw <paramref name="wanted"/>: nothing drawn yet, or the drawn
    /// card is not that object (code review M22, 0.55.58). Until then ANY card on screen blocked a
    /// redraw, so a healed card (a new object for the same session) never replaced the stale one
    /// and Export wrote the stale bitmap. By reference on purpose: the card record holds a list,
    /// so value equality cannot say whether a rebuilt card differs, and a rebuild is exactly the
    /// case that must redraw.
    /// </summary>
    internal static bool NeedsRender(Core.Services.SessionCardData? drawn, Core.Services.SessionCardData wanted) =>
        !ReferenceEquals(drawn, wanted);

    /// <summary>
    /// Renders a card onto the Recap tab (owner decision, 2 August 2026: the card is present
    /// on the page rather than opening a window, now that it has a tab of its own).
    /// </summary>
    /// <param name="canSave">
    /// False hides Export. The sample card is a design-review stand-in, so it must not offer
    /// to write a file that looks like a real session.
    /// </param>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification =
        "Showing the recap is fail-soft; failures are logged and surfaced in a dialog.")]
    private async Task ShowRecapCardAsync(Core.Services.SessionCardData card, bool canSave)
    {
        try
        {
            var art = await SessionCardRenderer.LoadArtAsync(card);
            var platinum = await SessionCardRenderer.LoadPlatinumAsync(card);
            // Owner-reported (12 August 2026): the wanted card can change while the artwork
            // above is in flight — a history chip click, or a session ending and replacing
            // the latest card. A stale render must not publish: painting it would show one
            // game's card under another's selected chip, and Export/Copy write _shownRecap,
            // so the file would silently be the wrong game too. Discarding is enough — the
            // refresh completion path re-runs the swallowed request. Scoped to canSave so a
            // future sample-card caller (deliberately never the selected card) is untouched.
            if (canSave && DataContext is ViewModels.MainViewModel current
                && !ReferenceEquals(current.Stats.LastSessionCard, card))
            {
                return;
            }
            var rendered = SessionCardRenderer.Render(card, art, platinum);
            _shownRecap = (card, rendered);
            RecapCardImage.Source = rendered;
            RecapEmptyText.Visibility = Visibility.Collapsed;
            RecapActions.Visibility = Visibility.Visible;
            ExportLastSessionButton.Visibility = canSave ? Visibility.Visible : Visibility.Collapsed;
            RecapSizeNote.Text = string.Create(System.Globalization.CultureInfo.CurrentCulture,
                $"Exports at {rendered.PixelWidth} × {rendered.PixelHeight} px. Nothing is uploaded or shared.");
        }
        catch (Exception ex)
        {
            ReportCardFailure("SessionRecap.Show", ex);
        }
    }

    /// <summary>
    /// Writes the card currently on the Recap tab. It saves the DISPLAYED bitmap — never a
    /// re-render — so the file cannot differ from what was on screen, and no second artwork
    /// request is made.
    /// </summary>
    private async Task SaveSessionCardAsync(
        Core.Services.SessionCardData card, System.Windows.Media.Imaging.BitmapSource rendered)
    {
        var path = await SaveCardPngAsync(
            Core.Services.SessionCardText.FileName(card), rendered, "Export the session recap");
        if (path is not null) RecapStatusText.Text = $"Recap saved to {path}";
    }

    /// <summary>
    /// Writes a rendered card to disk and returns the path, or null when the user cancelled
    /// the dialog. Shared by the session recap and the game recap (0.54.37), so both honour
    /// the screenshot folder and the never-overwrite rule the same way.
    /// </summary>
    private async Task<string?> SaveCardPngAsync(
        string name, System.Windows.Media.Imaging.BitmapSource rendered, string dialogTitle)
    {
        var folder = (DataContext as ViewModels.MainViewModel)?.ScreenshotFolder;
        string path;
        if (!string.IsNullOrWhiteSpace(folder) && System.IO.Directory.Exists(folder))
        {
            // A configured folder means one click and no dialog (owner request). The file
            // is never overwritten: two sessions of the same game, on the same day, with the
            // same count produce the same name, and losing the first would be silent.
            path = UniquePath(System.IO.Path.Combine(folder, name));
        }
        else
        {
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = dialogTitle,
                Filter = "PNG image|*.png",
                FileName = name,
            };
            if (dialog.ShowDialog(this) != true) return null;
            path = dialog.FileName;
        }

        await System.IO.File.WriteAllBytesAsync(path, SessionCardRenderer.ToPng(rendered));
        return path;
    }

    /// <summary>The given path, or the first " (2)", " (3)" variant that does not exist.</summary>
    private static string UniquePath(string path)
    {
        if (!System.IO.File.Exists(path)) return path;
        var dir = System.IO.Path.GetDirectoryName(path) ?? "";
        var stem = System.IO.Path.GetFileNameWithoutExtension(path);
        var ext = System.IO.Path.GetExtension(path);
        for (var n = 2; n < 1000; n++)
        {
            var candidate = System.IO.Path.Combine(dir, $"{stem} ({n}){ext}");
            if (!System.IO.File.Exists(candidate)) return candidate;
        }

        return path;
    }

    /// <summary>
    /// Puts the card on the clipboard for pasting straight into a chat or a post (owner
    /// request, 2 August 2026: "saves having to download multiple .PNGs").
    /// </summary>
    /// <remarks>
    /// The bitmap is the one on screen, so what is pasted is what was seen — the same rule
    /// the Export button follows. Clipboard writes can fail transiently when another process
    /// holds it open, which is a normal Windows condition and not worth a dialog.
    /// </remarks>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification =
        "A clipboard write is fail-soft; another process holding the clipboard is ordinary.")]
    private void CopyRecapCard_Click(object sender, RoutedEventArgs e)
    {
        if (_shownRecap is not { } shown) return;
        try
        {
            Clipboard.SetImage(shown.Bitmap);
            RecapStatusText.Text ="Recap card copied. Paste it anywhere that takes an image.";
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current.WriteException(
                "Application", "SessionRecap.Copy", ex, severity: "Warning");
            RecapStatusText.Text ="The card could not be copied. Try again in a moment.";
        }
    }

    private void ReportCardFailure(string operation, Exception ex)
    {
        DiagnosticLog.Current.WriteException("Application", operation, ex, severity: "Warning");
        // Nothing waits on the answer: the failure is logged, the notice is just shown.
        _ = ShowNoticeAsync("Achievement Tracker", $"The PNG could not be saved: {ex.Message}");
    }

    /// <summary>The game recap card in the overlay, and the data behind it (0.54.37).</summary>
    /// <remarks>
    /// Copy and Export write THIS bitmap — the displayed image and the saved file are one
    /// object, the recap tab's invariant carried over.
    /// </remarks>
    private (Core.Services.GameCardData Card, System.Windows.Media.Imaging.BitmapSource Bitmap)? _shownGameCard;
    private bool _gameCardRenderInFlight;

    /// <summary>
    /// Renders a game recap card and opens the overlay on it (0.54.37, owner's pick: an
    /// overlay on the current tab, so the Recap tab's session browser is untouched).
    /// </summary>
    /// <remarks>
    /// The artwork fetch is asynchronous, so a second click while it flies would start a
    /// second render; the in-flight flag drops it. A card already open is replaced — the
    /// button belongs to the selected game, and asking for another game's card while one is
    /// up is a plain change of mind.
    /// </remarks>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification =
        "Showing the card is fail-soft; failures are logged and surfaced in a dialog.")]
    private async Task ShowGameCardAsync(Core.Services.GameCardData card)
    {
        if (_gameCardRenderInFlight) return;
        _gameCardRenderInFlight = true;
        try
        {
            var art = await SessionCardRenderer.LoadArtAsync(card);
            var platinum = await SessionCardRenderer.LoadPlatinumAsync(card);
            var rendered = SessionCardRenderer.Render(card, art, platinum);
            _shownGameCard = (card, rendered);
            GameCardImage.Source = rendered;
            GameCardStatusText.Text = "";
            GameCardSizeNote.Text = string.Create(System.Globalization.CultureInfo.CurrentCulture,
                $"Exports at {rendered.PixelWidth} × {rendered.PixelHeight} px. Nothing is uploaded or shared.");
            SetBackgroundBlocked(true);
            GameCardOverlay.Visibility = Visibility.Visible;
            GameCardCloseButton.Focus();
        }
        catch (Exception ex)
        {
            ReportCardFailure("GameCard.Show", ex);
        }
        finally
        {
            _gameCardRenderInFlight = false;
        }
    }

    private void CloseGameCard()
    {
        if (_shownGameCard is null) return;
        _shownGameCard = null;
        GameCardOverlay.Visibility = Visibility.Collapsed;
        GameCardImage.Source = null;
        SetBackgroundBlocked(_settingsPanel is not null);   // the drawer keeps its block
    }

    private void GameCardClose_Click(object sender, RoutedEventArgs e) => CloseGameCard();

    /// <summary>A click on the scrim closes the card, like a click away from a menu.</summary>
    private void GameCardScrim_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => CloseGameCard();

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification =
        "A clipboard write is fail-soft; another process holding the clipboard is ordinary.")]
    private void GameCardCopy_Click(object sender, RoutedEventArgs e)
    {
        if (_shownGameCard is not { } shown) return;
        try
        {
            Clipboard.SetImage(shown.Bitmap);
            GameCardStatusText.Text = "Card copied. Paste it anywhere that takes an image.";
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current.WriteException(
                "Application", "GameCard.Copy", ex, severity: "Warning");
            GameCardStatusText.Text = "The card could not be copied. Try again in a moment.";
        }
    }

    private async void GameCardExport_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_shownGameCard is not { } shown) return;
            var path = await SaveCardPngAsync(
                Core.Services.GameCardText.FileName(shown.Card), shown.Bitmap, "Export the game recap");
            if (path is not null) GameCardStatusText.Text = $"Card saved to {path}";
        }
        catch (Exception ex)
        {
            ReportCardFailure("GameCard.Export", ex);
        }
    }

    /// <summary>
    /// Blocks the dimmed app behind the drawer WITHOUT WPF's disabled look
    /// (owner-reported 31 July 2026: IsEnabled=false repainted the game lists
    /// with the system's white disabled chrome — the 0.41.11 lesson at pane
    /// scale). Hit-testing off blocks the mouse beyond the scrim, and closing
    /// keyboard navigation makes every background subtree unreachable to
    /// Tab/Ctrl+Tab/arrow navigation while the drawer is open.
    /// </summary>
    private void SetBackgroundBlocked(bool blocked)
    {
        foreach (UIElement child in RootGrid.Children)
        {
            // EVERY overlay must exempt ITSELF, or it blocks its own buttons. Owner-reported
            // 4 August 2026, minutes after the themed confirm shipped: the dialog appeared but
            // neither button could be clicked, while Esc still worked — mouse hit-testing was
            // off, the keyboard was not, which is the exact signature of this line.
            //
            // ⚠ WhatsNewOverlay joined the list on 23 August 2026, and it broke the old
            // "only one overlay is ever visible at a time" assumption that made this safe.
            // Settings, About now has a button that re-opens the what's-new dialog, so it is
            // raised WHILE the settings drawer is up. That is fine: it sits at ZIndex 30 above
            // the drawer, and its own full-window scrim swallows the mouse, so the drawer
            // underneath cannot be clicked through it. Without this line the dialog would
            // appear over the drawer with a dead "Got it" button — the exact 4 August bug.
            // GameCardOverlay joined on 7 September 2026 (0.54.37) on the same terms: it sits
            // at ZIndex 35 with its own full-window scrim.
            if (child == SettingsOverlay || child == ConfirmOverlay || child == WhatsNewOverlay
                || child == GameCardOverlay)
            {
                continue;
            }
            child.IsHitTestVisible = !blocked;
            if (blocked)
            {
                child.SetValue(KeyboardNavigation.TabNavigationProperty, KeyboardNavigationMode.None);
                child.SetValue(KeyboardNavigation.ControlTabNavigationProperty, KeyboardNavigationMode.None);
                child.SetValue(KeyboardNavigation.DirectionalNavigationProperty, KeyboardNavigationMode.None);
            }
            else
            {
                child.ClearValue(KeyboardNavigation.TabNavigationProperty);
                child.ClearValue(KeyboardNavigation.ControlTabNavigationProperty);
                child.ClearValue(KeyboardNavigation.DirectionalNavigationProperty);
            }
        }
    }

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

    /// <summary>
    /// Declares the taskbar button's relaunch icon, name, and command the moment the window
    /// handle exists. Our explicit AppUserModelID has no shortcut registered anywhere, so
    /// without this the Shell guesses both from fallbacks — the recurring blank taskbar icon
    /// (escalated 30 July 2026) and a jump list reading "AchievementTracker.App".
    /// </summary>
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        TaskbarIdentity.DeclareRelaunch(handle);
        // The tray icon (0.55.1) rides this window's handle from the moment it exists, shown
        // or hidden, and is present the whole time the app runs (owner decision).
        if (_trayIcon is null && System.Windows.Interop.HwndSource.FromHwnd(handle) is { } source)
            _trayIcon = new TrayIcon(source, TaskbarIdentity.DisplayName, ShowFromTray, SyncNowFromTray, CheckUpdatesFromTray, RequestExit);
    }

    /// <summary>
    /// A sign-in launch (0.55.1): the window gets its handle, so the tray icon and the toast
    /// placement have one, and the startup runs without the window ever being shown. Anything
    /// the user must see (a recovered file, the welcome) shows the window first.
    /// </summary>
    internal void StartInTray(TimeSpan delay = default)
    {
        new System.Windows.Interop.WindowInteropHelper(this).EnsureHandle();
        RunAndSurfaceFailure(() => StartInTrayAsync(delay), ShowFromTray);
    }

    /// <summary>
    /// Code review M20, owner decision D17 (A). The tray start's task used to be discarded, so
    /// a start-up that threw (a cache this build refuses, a folder it cannot write) left a tray
    /// icon doing nothing and told nobody. An ordinary launch runs the same start-up from an
    /// async-void Loaded handler, whose exception reaches the dispatcher's fatal dialog. This
    /// does the same, <c>async void</c> on purpose: the window is shown first, then the
    /// exception is rethrown onto the dispatcher, so the user gets the very dialog a normal
    /// launch shows.
    /// </summary>
    internal static async void RunAndSurfaceFailure(Func<Task> start, Action showWindow)
    {
        try
        {
            await start();
        }
        catch
        {
            showWindow();
            throw;
        }
    }

    /// <summary>
    /// The start-up delay (0.55.32, owner request 25 September 2026): a sign-in launch that
    /// carries a wait sits idle first, no window, no cache, no sync, no connection, so the
    /// rest of the sign-in gets the machine to itself. The wait ends early when the window is
    /// asked for (the tray icon's Open, a second launch), so a user who wants the app now is
    /// not made to wait for it.
    /// </summary>
    private async Task StartInTrayAsync(TimeSpan delay)
    {
        if (delay > TimeSpan.Zero)
        {
            _startupWait = new CancellationTokenSource();
            var waited = await WindowsStartup.WaitAsync(delay, _startupWait.Token);
            _startupWait.Dispose();
            _startupWait = null;
            DiagnosticLog.Current.WriteNote("Application", "Startup.Delay",
                waited ? $"Start-up delay of {delay.TotalMinutes:0} min elapsed." : "Start-up delay cut short by a request to show the window.");
        }
        await InitializeOnceAsync();
    }

    private CancellationTokenSource? _startupWait;

    /// <summary>Brings the window back from the tray: shown, restored and in front.</summary>
    internal void ShowFromTray()
    {
        _startupWait?.Cancel();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show();
        Activate();
    }

    /// <summary>The tray menu's Sync now: every configured platform's library refresh. RPCS3's
    /// (0.55.24) is its folder rescan, which refuses itself when no folder is set.</summary>
    private void SyncNowFromTray() => _ = AfterStartupAsync(SyncNowCore);

    /// <summary>
    /// Code review UIX-17, owner decision D19 (A), 15 November 2026: during "Wait before
    /// starting" the tray's Sync now and Check for updates acted on settings not loaded yet
    /// (the update check reported no Updates folder; Sync did nothing). Either one now ends the
    /// wait, lets the start-up load everything, then does its job.
    /// </summary>
    internal async Task AfterStartupAsync(Action action)
    {
        _startupWait?.Cancel();
        await _startupLoaded.Task;
        action();
    }

    /// <summary>Set once the view model has loaded its settings (UIX-17).</summary>
    private readonly TaskCompletionSource _startupLoaded = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void SyncNowCore()
    {
        if (DataContext is not MainViewModel viewModel) return;
        foreach (var command in new ICommand[]
        {
            viewModel.RefreshLibraryCommand, viewModel.Xbox.RefreshLibraryCommand, viewModel.Psn.RefreshLibraryCommand,
            viewModel.Rpcs3.RefreshLibraryCommand,
        })
        {
            if (command.CanExecute(null)) command.Execute(null);
        }
    }

    /// <summary>
    /// The tray menu's Check for updates (0.55.5, owner request 18 September 2026). His pick:
    /// a newer build opens the window, where the Update button now shows; finding nothing
    /// leaves a hidden window hidden and only sets the status bar line.
    /// </summary>
    private void CheckUpdatesFromTray() => _ = AfterStartupAsync(() =>
    {
        if (DataContext is MainViewModel viewModel && viewModel.CheckForUpdatesNow())
            ShowFromTray();
    });

    /// <summary>
    /// A real exit (the tray menu, a Windows sign-out, the fatal-error close): the close
    /// request that follows runs the bounded cleanup rather than hiding to the tray.
    /// </summary>
    internal void RequestExit()
    {
        _exitRequested = true;
        Close();
    }

    public MainWindow()
    {
        InitializeComponent();
        NativeTitleBar.ApplyWhenReady(this);
        var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
        var versionText = $"v{version?.Major}.{version?.Minor}.{version?.Build}";
        // Owner request (31 July 2026): the version lives in the window title only;
        // the in-app header is the static cross-platform name set in XAML.
        Title = $"Achievement Tracker {versionText}";
        var viewModel = new MainViewModel();
        DataContext = viewModel;
        // The settings drawer (owner request, 31 July 2026): the view model owns
        // when settings open and what happens after; this window owns the how.
        viewModel.SettingsHost = ShowSettingsDrawerAsync;
        viewModel.WelcomeHost = ShowWelcomeAsync;
        // Themed confirm instead of a grey native MessageBox (owner request, 4 August 2026).
        viewModel.UpdateConfirmPresenter = ShowConfirmAsync;
        // An update restart exits like the tray's Exit (review M11), never by WPF's shutdown.
        viewModel.ExitRequester = RequestExit;
        // The game recap card (0.54.37): the view model builds it, this window draws it.
        viewModel.GameCardPresenter = card => _ = ShowGameCardAsync(card);
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                // A dialog answers first (0.54.29): the restore confirm is raised FROM the
                // drawer, and Esc there must cancel the question, not close Settings under it.
                if (DialogOpen)
                {
                    CloseConfirm(false);
                    e.Handled = true;
                    return;
                }
                // The game recap card next (0.54.37): it sits above the drawer, so Esc
                // closes the card before anything beneath it.
                if (_shownGameCard is not null)
                {
                    CloseGameCard();
                    e.Handled = true;
                    return;
                }
                // UIX-06 (0.55.122): "What's new" opened from Settings, About sits above the
                // drawer, so Esc dismisses it; it used to cancel Settings underneath (unsaved
                // edits lost) and leave the dialog on screen.
                if (viewModel.IsWhatsNewOpen)
                {
                    viewModel.DismissWhatsNew();
                    e.Handled = true;
                    return;
                }
                if (_settingsPanel is { } open)
                {
                    open.RequestCancel();
                    e.Handled = true;
                }
            }
        };

        // Clicking a "Now playing" toast opens the app at the running game (owner
        // request, 25 July 2026). The click is user-initiated, so activating and
        // taking focus here is correct — unlike the never-activating unlock raise.
        viewModel.NowPlayingViewRequested += () =>
            OpenRunningGame(SteamTab, viewModel.ViewRunningGameCommand);
        viewModel.Xbox.NowPlayingViewRequested += () =>
            OpenRunningGame(XboxTab, viewModel.Xbox.ViewRunningGameCommand);
        viewModel.Psn.NowPlayingViewRequested += () =>
            OpenRunningGame(PsnTab, viewModel.Psn.ViewRunningGameCommand);
        viewModel.Rpcs3.NowPlayingViewRequested += () =>
            OpenRunningGame(Rpcs3Tab, viewModel.Rpcs3.ViewRunningGameCommand);

        // A newly tracked game is selected so the app is already showing it when he arrives
        // (owner request, 3 August 2026). Deliberately NOT a raise — his words: "doesn't need
        // to become to top window, as we have the toast pop up which i can still click".
        viewModel.AutoOpenRequested += (platform, _) =>
        {
            // Skipped while he is actually using the app (his choice): the view must never
            // move out from under him. The toast still lets him jump there on purpose.
            if (IsActive) return;
            var tab = platform switch
            {
                "Xbox" => XboxTab,
                "PlayStation" => PsnTab,
                "RPCS3" => Rpcs3Tab,
                _ => SteamTab,
            };
            var command = platform switch
            {
                "Xbox" => viewModel.Xbox.ViewRunningGameCommand,
                "PlayStation" => viewModel.Psn.ViewRunningGameCommand,
                "RPCS3" => viewModel.Rpcs3.ViewRunningGameCommand,
                _ => viewModel.ViewRunningGameCommand,
            };
            PlatformTabs.SelectedItem = tab;
            if (command.CanExecute(null)) command.Execute(null);
        };

        // Clicking a session-recap toast opens the app at the Recap tab (owner request,
        // 2 August 2026) — user-initiated, so activating and taking focus is correct here.
        viewModel.RecapViewRequested += () =>
        {
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Show();
            Activate();
            PlatformTabs.SelectedItem = RecapTab;
            // Selecting a tab that is already selected raises no SelectionChanged, so the
            // card has to be asked for here as well (the 0.51.x lesson on this same tab).
            viewModel.Stats.MarkRecapSeen();
            RefreshShownRecap();
        };

        // Clicking a "New achievements" batch toast opens the app at that game
        // (DLC separation Phase 3c) — same user-initiated activation rules as
        // the now-playing click above.
        viewModel.ContentBatchViewRequested += (platform, titleKey) =>
        {
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Show();
            Activate();
            if (platform == "xbox")
            {
                PlatformTabs.SelectedItem = XboxTab;
                _ = viewModel.Xbox.ShowGameByTitleId(titleKey);
            }
            else if (uint.TryParse(titleKey, out var appId))
            {
                PlatformTabs.SelectedItem = SteamTab;
                _ = viewModel.ShowGameByAppId(appId);
            }
        };

        // M-07: the status bar is a polite live region. WPF never raises LiveRegionChanged
        // by itself, so each platform's status TextBlock announces its own text changes —
        // only while it is the visible one, so a background tab's sync chatter stays silent.
        HookStatusAnnouncement(SteamStatusBarText);
        HookStatusAnnouncement(XboxStatusBarText);
        HookStatusAnnouncement(PsnStatusBarText);
        HookStatusAnnouncement(Rpcs3StatusBarText);

        // Hunting goals (the v12 pair): deleting a goal is irreversible, so the
        // view model's confirm seam gets a real dialog here.
        viewModel.Stats.DeleteConfirmer = title => ShowDialogAsync(new AppDialog(
            "Achievement Tracker - delete goal", $"Delete the goal \"{title}\"?", "Delete"));

        // The Stats tab recomputes its cache-only aggregates each time it is
        // selected. SelectionChanged bubbles from child selectors (lists, combos),
        // so only react to the TabControl's own selection.
        PlatformTabs.SelectionChanged += (sender, e) =>
        {
            if (!ReferenceEquals(e.Source, PlatformTabs)) return;
            if (ReferenceEquals(PlatformTabs.SelectedItem, StatsTab))
                _ = viewModel.Stats.RefreshAsync();
            // The dot belongs to the Recap tab now (2 Aug 2026), so opening THAT tab is
            // what clears it — opening Stats no longer does.
            if (ReferenceEquals(PlatformTabs.SelectedItem, RecapTab))
            {
                viewModel.Stats.MarkRecapSeen();
                RefreshShownRecap();
            }
        };

        // "Hide platforms that are not set up" (0.55.10): a collapsed TabItem stays selected in
        // WPF, showing its content under a strip with nothing lit, so the selection is moved
        // off a tab the moment it is hidden. With the option off this never moves anything.
        // Tabs are chosen by KEY, never by position (0.55.11), so a platform can be added
        // between PlayStation and Stats without anything here or in the XAML moving.
        var tabsByKey = new Dictionary<string, TabItem>(StringComparer.Ordinal)
        {
            [PlatformTabVisibility.Steam] = SteamTab,
            [PlatformTabVisibility.Xbox] = XboxTab,
            [PlatformTabVisibility.PlayStation] = PsnTab,
            [PlatformTabVisibility.Rpcs3] = Rpcs3Tab,
            [PlatformTabVisibility.Stats] = StatsTab,
            [PlatformTabVisibility.Recap] = RecapTab,
            [PlatformTabVisibility.GetStarted] = GetStartedTab,
        };
        viewModel.PlatformTabsChanged += () =>
        {
            var selected = tabsByKey.FirstOrDefault(pair => ReferenceEquals(pair.Value, PlatformTabs.SelectedItem)).Key;
            if (selected is null) return;
            var resolved = tabsByKey[viewModel.ResolveSelectedTab(selected)];
            if (!ReferenceEquals(resolved, PlatformTabs.SelectedItem)) PlatformTabs.SelectedItem = resolved;
        };

        // A heal replaces the shown card's data; the tab redraws it (review M22). Only while the
        // Recap tab is up (RefreshShownRecap checks); otherwise the next visit draws the new one.
        viewModel.Stats.ShownCardReplaced += RefreshShownRecap;

        // A new card always replaces whatever the tab was showing — including a temporary
        // sample — so the tab can never present a stale card as the latest session.
        viewModel.Stats.LastSessionArrived += _ =>
        {
            _shownRecap = null;
            // The opt-in auto-open (owner decision, 2 Aug 2026). Now that the card lives on
            // its own tab, "open" means SELECT that tab — no window appears, so a session
            // ending while another game runs cannot put anything over it or steal focus.
            // Read at arrival rather than captured, so toggling it applies to the next card.
            if (viewModel.RecapAutoOpen) PlatformTabs.SelectedItem = RecapTab;
            // Selecting a tab that is ALREADY selected raises no SelectionChanged, and a
            // session can end while the owner is sitting on this tab — either way the
            // render has to be asked for here, or the tab keeps showing the previous
            // session's card while Export silently has nothing to write.
            RefreshShownRecap();
        };
        // A Windows sign-out or shutdown closes the window for real, never to the tray, and
        // finishes the cleanup BEFORE WPF's shutdown runs (review M11).
        if (Application.Current is { } app) app.SessionEnding += (_, _) => FinishCleanupBeforeSessionEnds(viewModel);
        Closed += (_, _) =>
        {
            _trayIcon?.Dispose();
            _trayIcon = null;
        };

        Loaded += async (_, _) => await InitializeOnceAsync();

        // Coordinated shutdown (M-01): the first close request is deferred while
        // watchers/services drain, bounded so a stalled disposal can never keep
        // the window open. Re-entrant close clicks during cleanup are ignored.
        InstallClosingHandler(viewModel);
    }

    /// <summary>
    /// The startup, once: from Loaded on an ordinary launch, from <see cref="StartInTray"/> on
    /// a sign-in launch, whichever comes first (a tray start that is later shown raises Loaded
    /// too, and must not initialise twice).
    /// </summary>
    /// <summary>UIX-04: how often, and how far apart, a refused tray icon is asked for again.</summary>
    internal const int TrayRetryAttempts = 3;
    internal static readonly TimeSpan TrayRetryDelay = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Whether a hidden (tray) start must show its window (0.55.1, UIX-04): something the user
    /// must read, the first-run welcome, or no tray icon to reach the app by.
    /// </summary>
    internal static bool StartupMustShow(bool noticeDue, bool welcomeDue, bool trayShown) =>
        noticeDue || welcomeDue || !trayShown;

    private async Task InitializeOnceAsync()
    {
        if (_initialised || DataContext is not MainViewModel viewModel) return;
        _initialised = true;
        try
        {
            await viewModel.InitializeAsync();
        }
        finally
        {
            _startupLoaded.TrySetResult();   // UIX-17: the tray's actions may run now
        }
        // A tray start with something the user must see shows the window first (0.55.1):
        // the notices below are drawn inside this window, and the welcome is the point
        // of a first run.
        // UIX-04: a hidden start with no tray icon would be an app nobody can reach. The Shell
        // gets a few more tries; if it still refuses, the window is shown instead.
        if (!IsVisible && _trayIcon is { IsShown: false } tray)
        {
            for (var attempt = 0; attempt < TrayRetryAttempts && !tray.TryAddAgain(); attempt++)
                await Task.Delay(TrayRetryDelay);
        }
        if (!IsVisible && StartupMustShow(
                viewModel.SettingsLoadWarning is not null || viewModel.CacheLoadWarning is not null
                    || App.RestoreNotice is not null || App.UpdateFailedNotice is not null,
                MainViewModel.ShouldShowWelcome(viewModel.SettingsForChecks),
                trayShown: _trayIcon?.IsShown == true))
        {
            if (_trayIcon?.IsShown != true)
                DiagnosticLog.Current.WriteNote("Application", "Tray.Add",
                    "The tray icon could not be added, so the window was shown instead of starting hidden.");
            ShowFromTray();
        }
        // Rare but must be unmissable: without it, a recovered/reset settings
        // file just looks like every platform silently disconnected (M-04).
        if (viewModel.SettingsLoadWarning is { } warning)
            await ShowNoticeAsync("Achievement Tracker - settings recovered", warning);
        if (viewModel.CacheLoadWarning is { } cacheWarning)
            await ShowNoticeAsync("Achievement Tracker - cache recovered", cacheWarning);
        if (App.RestoreNotice is { } restoreNotice)
            await ShowNoticeAsync("Achievement Tracker - backup restore", restoreNotice);
        if (App.UpdateFailedNotice is { } updateFailed)
            await ShowNoticeAsync("Achievement Tracker - update not installed", updateFailed);
        // LAST, deliberately: the three notices above are about something having gone
        // wrong and must not be buried behind a welcome window. A fresh install raises
        // none of them, so in the case this exists for it is still the first thing seen.
        await viewModel.ShowWelcomeIfFirstRunAsync();
    }

    /// <summary>"New goal…" on the Stats tab: the dialog persists the goal, and a
    /// created one repaints Stats so its card appears immediately.</summary>
    private void OnNewGoal(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel ||
            viewModel.Stats.GoalDialogContext is not { } context)
            return;
        var dialog = new Views.GoalWindow(context.Settings, context.Cache) { Owner = this };
        if (dialog.ShowDialog() == true) _ = viewModel.Stats.RefreshAsync();
    }

    /// <summary>The tag-filter button (0.54.17): each pane's button carries its own
    /// Popup in Tag, so one handler serves all three platforms. The popup is an
    /// overlay (StaysOpen=False) — opening it moves no layout, the owner's
    /// constraint, and clicking outside closes it.</summary>
    private void OnOpenTagFilter(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: System.Windows.Controls.Primitives.Popup popup })
            popup.IsOpen = true;
    }

    /// <summary>The Changes button (0.55.26): opens the popup its Tag names, like the tag filter's.</summary>
    private void OnOpenChangeHistory(object sender, RoutedEventArgs e) => OnOpenTagFilter(sender, e);

    /// <summary>
    /// The Changes popup opened (0.55.26): the game's changes are seen, which clears the
    /// badge. The popup's content IS the history view model, so no pane-specific code.
    /// </summary>
    private void OnChangeHistoryOpened(object sender, EventArgs e)
    {
        if (sender is System.Windows.Controls.Primitives.Popup { Child: ContentControl { Content: ContentChangeHistoryViewModel history } })
            history.MarkSeen();
    }

    /// <summary>Now-playing toast click: restore from minimized, front and focus the
    /// window, select the platform's tab, and show its running game.</summary>
    private void OpenRunningGame(TabItem platformTab, System.Windows.Input.ICommand viewRunningGame)
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show();
        Activate();
        PlatformTabs.SelectedItem = platformTab;
        if (viewRunningGame.CanExecute(null)) viewRunningGame.Execute(null);
    }

    /// <summary>The bounded cleanup (M-01), started once whichever exit asks first.</summary>
    private Task<bool> CleanupOnce(MainViewModel viewModel) =>
        _cleanup ??= BoundedShutdown.RunAsync(viewModel.DisposeAsync, CloseTimeout);

    /// <summary>
    /// A Windows sign-out or shutdown (review M11, 26 Sept 2026). WPF calls
    /// <c>Application.Shutdown</c> straight after this event, which closes the window with its
    /// cancel ignored and stops the dispatcher, so the deferred close below never gets past its
    /// first await: no WAL checkpoint, no last-chance Xbox sign-in save. The cleanup is run to
    /// the end here instead, with the dispatcher still pumping its continuations, and the close
    /// that follows finds it finished. A cleanup a normal close already started is waited on,
    /// never run twice.
    /// </summary>
    private void FinishCleanupBeforeSessionEnds(MainViewModel viewModel)
    {
        _exitRequested = true;
        if (_cleanupFinished) return;
        if (!DispatcherPump.WaitFor(CleanupOnce(viewModel), CloseTimeout + TimeSpan.FromSeconds(1)))
            // The pump was refused or the cleanup overran: at least put the WAL into the main
            // file, the one step whose loss outlives the process.
            AchievementTracker.Core.Storage.CacheDb.CloseAllConnections();
        _cleanupFinished = true;
    }

    private void InstallClosingHandler(MainViewModel viewModel)
    {
        Closing += async (_, e) =>
        {
            if (_cleanupFinished) return;
            e.Cancel = true;
            if (_cleanup is not null) return;
            // The X hides to the tray while the option is on and nobody asked to exit
            // (0.55.1); the app keeps tracking and the tray menu's Exit closes for real.
            if (TrayIcon.CloseHides(viewModel.CloseToTray, _exitRequested))
            {
                Hide();
                return;
            }
            await CleanupOnce(viewModel);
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
