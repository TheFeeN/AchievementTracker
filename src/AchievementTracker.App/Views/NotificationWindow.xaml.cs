using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using AchievementTracker.Core.Models;
using AchievementTracker.Core.Services;
using AchievementTracker.Core.Storage;
using AchievementTracker.Core.Xbox;

namespace AchievementTracker.App.Views;

/// <summary>
/// Steam-style unlock toast. It appears on the monitor the app's main window is on, at the
/// configured position (Settings > App Settings > Notifications, eight choices); multiple
/// toasts stack away from the anchored edge and each auto-dismisses or closes on click.
/// </summary>
public partial class NotificationWindow : Window
{
    private static readonly List<NotificationWindow> OpenToasts = [];
    private static readonly TimeSpan DisplayTime = TimeSpan.FromSeconds(7);
    private static string _position = AppSettings.DefaultUnlockToastPosition;
    private static bool _nowPlayingEnabled = true;

    private readonly string _toastPosition;
    private readonly Action? _openGame;

    /// <summary>The "which game" toast is taller than the others: two full-width buttons under the header.</summary>
    private const double ChoiceToastHeight = 134;
    private readonly Action<string>? _choose;
    private readonly string? _choiceFirstId;
    private readonly string? _choiceSecondId;

    /// <summary>Applied from saved settings through the notification-preferences seam.</summary>
    public static void SetPosition(string? position) =>
        _position = AppSettings.NormalizeUnlockToastPosition(position);

    /// <summary>Applied from saved settings through the notification-preferences seam.</summary>
    public static void SetNowPlayingEnabled(bool enabled) => _nowPlayingEnabled = enabled;

    /// <summary>
    /// "Now playing" toast on the first detection of a play session (owner request,
    /// 25 July 2026). Deliberately silent and non-raising — the ping and the optional
    /// window raise stay unlock-only signals; clicking the toast opens the app at the
    /// running game instead of just dismissing.
    /// </summary>
    public static void ShowNowPlaying(string gameName, string detailText, string? iconUrl,
        Action openGame)
    {
        if (!_nowPlayingEnabled) return;
        new NotificationWindow(gameName, detailText, iconUrl, _position, openGame).Show();
    }

    /// <summary>
    /// DLC separation Phase 3c: a silent, informational toast for a newly
    /// detected content batch ("Title Update N"). Deliberately not gated by the
    /// now-playing toggle (a different, far rarer event), and — like the
    /// now-playing toast — no ping and no window raise.
    /// </summary>
    public static void ShowContentBatch(string gameName, string detailText, string? iconUrl,
        Action openGame)
    {
        new NotificationWindow(gameName, detailText, iconUrl, _position, openGame,
            header: "NEW ACHIEVEMENTS", headerBrushKey: "Accent").Show();
    }

    /// <summary>
    /// A finished play session has a card waiting (owner request, 2 August 2026). Silent and
    /// non-raising like the other informational toasts; clicking it opens the Recap tab.
    /// </summary>
    /// <remarks>
    /// Deliberately ungated here, unlike the now-playing toast: whether this fires depends on
    /// the owner's setting AND on the card being the session's first, and that pair of
    /// conditions lives in the view model where a check can drive it without a real window.
    /// </remarks>
    public static void ShowRecapReady(string gameName, string detailText, string? iconUrl,
        Action openRecap)
    {
        new NotificationWindow(gameName, detailText, iconUrl, _position, openRecap,
            header: "SESSION RECAP", headerBrushKey: "Accent").Show();
    }

    /// <summary>
    /// A tracked session ended with nothing worth a card (owner request, 3 August 2026).
    /// Same silent, non-raising treatment as its sibling above; clicking it opens the Recap
    /// tab, where the previous card still is.
    /// </summary>
    public static void ShowSessionEnded(string gameName, string detailText, string? iconUrl,
        Action openRecap)
    {
        new NotificationWindow(gameName, detailText, iconUrl, _position, openRecap,
            header: "SESSION ENDED", headerBrushKey: "TextMuted").Show();
    }

    /// <summary>
    /// "Which game are you playing?" (0.54.36, the owner's design): two Xbox titles are both
    /// confirmed active and the primary rule had to pick one. The two buttons carry the names; a
    /// click pins that title as the primary while the overlap lasts and closes the toast, a click
    /// anywhere else just dismisses. Gated by the now-playing toggle like its sibling, because it
    /// IS a now-playing question; the banner line in the Xbox tab carries the same choice after
    /// this has auto-hidden, so nothing is lost when it goes unanswered.
    /// </summary>
    public static void ShowWhichGame(XboxGameChoice current, XboxGameChoice other, string? iconUrl,
        Action<string> choose)
    {
        if (!_nowPlayingEnabled) return;
        new NotificationWindow(current, other, iconUrl, _position, choose).Show();
    }

    /// <summary>
    /// Test seam: when set, an unlock that passes the age gate goes here instead of the ping,
    /// the raise and the window. Production never sets it.
    /// </summary>
    internal static Action<UnlockedAchievement, bool, string>? UnlockPresenterForChecks { get; set; }

    public static void ShowUnlock(UnlockedAchievement unlock, bool provisional = false,
        string celebration = "")
    {
        // Code review M1, owner decision D1 (26 September 2026): an unlock older than the
        // interrupt window (earned while the app was closed, found by the launch sync) gets no
        // toast, no ping and no raise. 0.51.51 had put the rule on the in-app banner only, so
        // all four platforms still popped up. Here it covers every platform at once; the unlock
        // is still recorded, in the feed, the unread count and the badge.
        if (!UnlockRecency.ShouldInterrupt(unlock.UnlockTime, DateTimeOffset.Now)) return;
        if (UnlockPresenterForChecks is { } forChecks)
        {
            forChecks(unlock, provisional, celebration);
            return;
        }
        // Every platform's unlock notification funnels through here, so the ping and the
        // no-focus window raise are hooked once and inherit the existing exactly-once
        // notification guarantee. A celebration restyles the toast only (owner design,
        // 22 July 2026): same sound, same duration.
        UnlockSound.Play();
        UnlockWindowRaise.Raise();
        new NotificationWindow(unlock, provisional, _position, celebration).Show();
    }

    /// <summary>
    /// Settings preview: shows a sample toast at the given (possibly not-yet-saved) position
    /// so the owner can see where it lands and what it looks like. Pings via the normal path,
    /// which respects the applied sound setting.
    /// </summary>
    public static void ShowTest(string? position)
    {
        UnlockSound.Play();
        new NotificationWindow(
            new UnlockedAchievement(
                0,
                new AchievementDef(
                    "test", "Test notification",
                    "Unlock popups will appear here.", Hidden: false,
                    IconUrl: "", IconGrayUrl: ""),
                DateTimeOffset.Now),
            provisional: false,
            AppSettings.NormalizeUnlockToastPosition(position)).Show();
    }

    private NotificationWindow(UnlockedAchievement unlock, bool provisional, string position,
        string celebration = "")
    {
        InitializeComponent();
        _toastPosition = position;

        NameText.Text = unlock.Def.DisplayName;
        DescText.Text = unlock.Def.Description;
        if (provisional)
            SyncText.Visibility = Visibility.Visible;
        if (celebration.Length > 0)
        {
            // Milestone celebration: the header line carries the milestone and the border
            // goes gold. Deliberately nothing else — the owner chose styling-only.
            HeaderText.Text = celebration;
            ToastBorder.BorderBrush = (System.Windows.Media.Brush)FindResource("RareGold");
            ToastBorder.BorderThickness = new Thickness(2);
        }
        IconImage.Url = unlock.Def.IconUrl;

        // M-07: the toast is deliberately non-activating (it must never steal focus from a
        // game), so screen-reader users get it as an assertive live region instead — the
        // window carries the full announcement as its automation name and raises
        // LiveRegionChanged once placed. Announce-only was the owner's chosen model.
        AutomationProperties.SetName(this,
            ComposeAnnouncement(HeaderText.Text, NameText.Text, DescText.Text));

        WireToastLifetime();
    }

    private NotificationWindow(string gameName, string detailText, string? iconUrl,
        string position, Action openGame,
        string header = "NOW PLAYING", string headerBrushKey = "PlayingGreen")
    {
        InitializeComponent();
        _toastPosition = position;
        _openGame = openGame;

        HeaderText.Text = header;
        // Presence colour convention: all now-playing indicators share PlayingGreen
        // (a reward colour like the celebration gold would be wrong here). The
        // content-batch variant uses the neutral Accent — new content is neither
        // presence nor a reward.
        HeaderText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty,
            headerBrushKey);
        NameText.Text = gameName;
        DescText.Text = detailText;
        IconImage.Url = iconUrl ?? "";
        ToastBorder.ToolTip = "Click to view the game in Achievement Tracker";

        // Sentence-case the shouty visual header for the announcement, keeping
        // the pre-existing "Now playing …" screen-reader text byte-identical.
        AutomationProperties.SetName(this, ComposeAnnouncement(
            char.ToUpperInvariant(header[0]) + header[1..].ToLowerInvariant(),
            gameName, detailText));

        WireToastLifetime();
    }

    private NotificationWindow(XboxGameChoice current, XboxGameChoice other, string? iconUrl,
        string position, Action<string> choose)
    {
        InitializeComponent();
        _toastPosition = position;
        _choose = choose;
        _choiceFirstId = current.TitleId;
        _choiceSecondId = other.TitleId;

        Height = ChoiceToastHeight;
        HeaderText.Text = "WHICH GAME ARE YOU PLAYING?";
        // A question, not presence and not a reward: the neutral accent, like the content-batch toast.
        HeaderText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "Accent");
        NameText.Visibility = Visibility.Collapsed;
        DescText.Text = "Xbox lists both as active";
        ChoiceFirst.Content = current.Name;
        ChoiceSecond.Content = other.Name;
        ChoicePanel.Visibility = Visibility.Visible;
        IconImage.Url = iconUrl ?? "";
        ToastBorder.ToolTip = "Click a game to switch to it, or click here to dismiss";

        AutomationProperties.SetName(this, ComposeAnnouncement(
            "Which game are you playing?", $"{current.Name} or {other.Name}", ""));

        WireToastLifetime();
    }

    private void ChoiceFirst_Click(object sender, RoutedEventArgs e) => Choose(_choiceFirstId);

    private void ChoiceSecond_Click(object sender, RoutedEventArgs e) => Choose(_choiceSecondId);

    private void Choose(string? titleId)
    {
        if (titleId is not null) _choose?.Invoke(titleId);
        Close();
    }

    /// <summary>The stack slot this toast holds while open (UIX-10).</summary>
    private int _slot;

    /// <summary>This toast's height, kept in a plain field: another toast reads it, and a WPF
    /// property may only be read on its own window's thread.</summary>
    private double _slotHeight;

    private void WireToastLifetime()
    {
        Loaded += (_, _) =>
        {
            OpenToasts.Add(this);
            if (AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            {
                UIElementAutomationPeer.CreatePeerForElement(this)
                    ?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            }
            // Follow the app across monitors; fall back to the primary work area (the
            // pre-0.42.1 behavior) if the main window's monitor cannot be resolved.
            var workArea = MonitorWorkArea.ForWindow(Application.Current?.MainWindow)
                ?? SystemParameters.WorkArea;
            // Stack only against open toasts anchored to the same position: a preview at a
            // freshly selected position must start at that anchor even while older previews
            // are still open elsewhere (owner-observed with the Test button).
            // UIX-10 (0.55.125): the lowest free slot, not the count of open toasts (which put a
            // new toast on top of a still-open one once an older one had closed), and a slot as
            // tall as the tallest toast open there, so mixed heights never overlap.
            var neighbours = OpenToasts.Where(toast => toast != this && toast._toastPosition == _toastPosition).ToList();
            _slot = UnlockToastPlacement.FirstFreeSlot(neighbours.Select(toast => toast._slot));
            _slotHeight = Height;
            (Left, Top) = UnlockToastPlacement.Compute(
                _toastPosition, workArea.Left, workArea.Top, workArea.Width, workArea.Height,
                Width, Height, _slot, neighbours.Select(toast => toast._slotHeight).DefaultIfEmpty(Height).Max());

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

    private void Border_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // A now-playing toast opens the app at the running game; the click is
        // user-initiated, so taking focus (in the handler MainWindow wires) is
        // correct here — unlike the never-activating unlock raise. Unlock toasts
        // have no action and simply dismiss.
        _openGame?.Invoke();
        Close();
    }

    /// <summary>
    /// The screen-reader announcement mirrors exactly what the toast shows: header line,
    /// achievement/trophy name, then the description when one exists.
    /// </summary>
    public static string ComposeAnnouncement(string header, string name, string description) =>
        description.Length > 0 ? $"{header}: {name}. {description}" : $"{header}: {name}";

    private void FadeOutAndClose()
    {
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(300));
        fade.Completed += (_, _) => Close();
        BeginAnimation(OpacityProperty, fade);
    }
}
