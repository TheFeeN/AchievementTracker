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
    private bool _cleanupStarted;
    private bool _cleanupFinished;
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

    private TaskCompletionSource<bool>? _confirmResult;

    /// <summary>
    /// A themed in-window confirm, replacing a native MessageBox (owner request, 4 August
    /// 2026). Built on the settings-drawer pattern so it inherits the same scrim, the same
    /// focus blocking, and the same task-returning contract.
    /// </summary>
    /// <remarks>
    /// Written to be REUSED. The app still calls native <c>MessageBox</c> in a dozen places —
    /// backup restore, delete goal, settings recovered, PNG save failures — and every one of
    /// them is grey against a dark app. This is what they should migrate to; the update
    /// confirm is simply the first caller.
    /// </remarks>
    internal Task<bool> ShowConfirmAsync(string message)
    {
        if (_confirmResult is not null) return _confirmResult.Task; // already asking
        _confirmResult = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        ConfirmMessage.Text = message;
        SetBackgroundBlocked(true);
        ConfirmOverlay.Visibility = Visibility.Visible;
        ConfirmCancelButton.Focus();   // the safe option is the one that has focus
        return _confirmResult.Task;
    }

    private void CloseConfirm(bool answer)
    {
        if (_confirmResult is not { } result) return;
        _confirmResult = null;
        ConfirmOverlay.Visibility = Visibility.Collapsed;
        SetBackgroundBlocked(false);
        result.TrySetResult(answer);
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
    /// Picking one of the kept recaps (owner request, 2 August 2026). Selecting it also marks
    /// it seen — it is on screen — and the tab dot clears once none are left unseen.
    /// </summary>
    private void RecapHistoryEntry_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not ViewModels.MainViewModel vm ||
            sender is not FrameworkElement { Tag: string identity })
        {
            return;
        }

        // The shown bitmap is cached against the card it was rendered from, so a different
        // card must clear it or the tab would keep showing the previous one.
        if (!vm.Stats.SelectRecap(identity)) return;
        _shownRecap = null;
        RefreshShownRecap();
    }

    /// <summary>Opens the recap archive (register item 22): the strip row swaps for the
    /// game picker + day list; the card area below is untouched.</summary>
    private void RecapArchiveOpen_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is ViewModels.MainViewModel vm) vm.Stats.OpenArchive();
    }

    private void RecapArchiveBack_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is ViewModels.MainViewModel vm) vm.Stats.CloseArchive();
    }

    /// <summary>Picking a game in the archive's left pane (the 14 Aug 2026 rework).</summary>
    private void RecapArchiveGame_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is ViewModels.MainViewModel vm &&
            sender is FrameworkElement { Tag: ViewModels.RecapArchiveGameViewModel game })
        {
            vm.Stats.SelectedArchiveGame = game;
        }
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
        if (_recapRenderInFlight || _shownRecap is not null) return;
        if (!ReferenceEquals(PlatformTabs.SelectedItem, RecapTab)) return;
        if (DataContext is not ViewModels.MainViewModel vm ||
            vm.Stats.LastSessionCard is not { } card)
        {
            return;
        }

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
        var name = Core.Services.SessionCardText.FileName(card);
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
                Title = "Export the session recap",
                Filter = "PNG image|*.png",
                FileName = name,
            };
            if (dialog.ShowDialog(this) != true) return;
            path = dialog.FileName;
        }

        await System.IO.File.WriteAllBytesAsync(path, SessionCardRenderer.ToPng(rendered));
        RecapStatusText.Text =$"Recap saved to {path}";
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
        MessageBox.Show(this, $"The PNG could not be saved: {ex.Message}",
            "Achievement Tracker", MessageBoxButton.OK, MessageBoxImage.Warning);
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
            if (child == SettingsOverlay || child == ConfirmOverlay || child == WhatsNewOverlay) continue;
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
        TaskbarIdentity.DeclareRelaunch(new System.Windows.Interop.WindowInteropHelper(this).Handle);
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
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && _settingsPanel is { } open)
            {
                open.RequestCancel();
                e.Handled = true;
            }
        };

        // Clicking a "Now playing" toast opens the app at the running game (owner
        // request, 25 July 2026). The click is user-initiated, so activating and
        // taking focus here is correct — unlike the never-activating unlock raise.
        viewModel.NowPlayingViewRequested += () =>
            OpenRunningGame(0, viewModel.ViewRunningGameCommand);
        viewModel.Xbox.NowPlayingViewRequested += () =>
            OpenRunningGame(1, viewModel.Xbox.ViewRunningGameCommand);
        viewModel.Psn.NowPlayingViewRequested += () =>
            OpenRunningGame(2, viewModel.Psn.ViewRunningGameCommand);

        // A newly tracked game is selected so the app is already showing it when he arrives
        // (owner request, 3 August 2026). Deliberately NOT a raise — his words: "doesn't need
        // to become to top window, as we have the toast pop up which i can still click".
        viewModel.AutoOpenRequested += (platform, _) =>
        {
            // Skipped while he is actually using the app (his choice): the view must never
            // move out from under him. The toast still lets him jump there on purpose.
            if (IsActive) return;
            var index = platform switch { "Xbox" => 1, "PlayStation" => 2, _ => 0 };
            var command = platform switch
            {
                "Xbox" => viewModel.Xbox.ViewRunningGameCommand,
                "PlayStation" => viewModel.Psn.ViewRunningGameCommand,
                _ => viewModel.ViewRunningGameCommand,
            };
            PlatformTabs.SelectedIndex = index;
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
                PlatformTabs.SelectedIndex = 1;
                viewModel.Xbox.ShowGameByTitleId(titleKey);
            }
            else if (uint.TryParse(titleKey, out var appId))
            {
                PlatformTabs.SelectedIndex = 0;
                viewModel.ShowGameByAppId(appId);
            }
        };

        // M-07: the status bar is a polite live region. WPF never raises LiveRegionChanged
        // by itself, so each platform's status TextBlock announces its own text changes —
        // only while it is the visible one, so a background tab's sync chatter stays silent.
        HookStatusAnnouncement(SteamStatusBarText);
        HookStatusAnnouncement(XboxStatusBarText);
        HookStatusAnnouncement(PsnStatusBarText);

        // Hunting goals (the v12 pair): deleting a goal is irreversible, so the
        // view model's confirm seam gets a real dialog here.
        viewModel.Stats.DeleteConfirmer = title => MessageBox.Show(
            this, $"Delete the goal \"{title}\"?",
            "Achievement Tracker - delete goal",
            MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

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
        Loaded += async (_, _) =>
        {
            await viewModel.InitializeAsync();
            // Rare but must be unmissable: without it, a recovered/reset settings
            // file just looks like every platform silently disconnected (M-04).
            if (viewModel.SettingsLoadWarning is { } warning)
                MessageBox.Show(this, warning, "Achievement Tracker - settings recovered",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            if (viewModel.CacheLoadWarning is { } cacheWarning)
                MessageBox.Show(this, cacheWarning, "Achievement Tracker - cache recovered",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            if (App.RestoreNotice is { } restoreNotice)
                MessageBox.Show(this, restoreNotice, "Achievement Tracker - backup restore",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            // LAST, deliberately: the three notices above are about something having gone
            // wrong and must not be buried behind a welcome window. A fresh install raises
            // none of them, so in the case this exists for it is still the first thing seen.
            await viewModel.ShowWelcomeIfFirstRunAsync();
        };

        // Coordinated shutdown (M-01): the first close request is deferred while
        // watchers/services drain, bounded so a stalled disposal can never keep
        // the window open. Re-entrant close clicks during cleanup are ignored.
        InstallClosingHandler(viewModel);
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

    /// <summary>Now-playing toast click: restore from minimized, front and focus the
    /// window, select the platform's tab, and show its running game.</summary>
    private void OpenRunningGame(int platformTabIndex, System.Windows.Input.ICommand viewRunningGame)
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show();
        Activate();
        PlatformTabs.SelectedIndex = platformTabIndex;
        if (viewRunningGame.CanExecute(null)) viewRunningGame.Execute(null);
    }

    private void InstallClosingHandler(MainViewModel viewModel)
    {
        Closing += async (_, e) =>
        {
            if (_cleanupFinished) return;
            e.Cancel = true;
            if (_cleanupStarted) return;
            _cleanupStarted = true;
            await BoundedShutdown.RunAsync(viewModel.DisposeAsync, CloseTimeout);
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
