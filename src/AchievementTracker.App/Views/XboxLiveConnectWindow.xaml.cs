using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Windows;
using System.Windows.Navigation;
using AchievementTracker.Core.Services;
using AchievementTracker.Core.XboxLive;

namespace AchievementTracker.App.Views;

/// <summary>
/// The Xbox Live device-code sign-in dialog (RTA candidate 4). Runs the flow the checks
/// pin in Core: begin device code → the user enters it at microsoft.com/link → poll for
/// tokens → mint the chain, which enforces the wrong-account identity guard via
/// <c>expectedXuid</c>. On success the captured refresh token, gamertag, and XUID are
/// exposed for the caller to persist; DialogResult=true only after the guard passed.
/// Closing the window cancels the poll.
/// </summary>
public partial class XboxLiveConnectWindow : Window
{
    private readonly XboxLiveAuth _auth;
    private readonly CancellationTokenSource _cts = new();

    public string? RefreshToken { get; private set; }

    public string? Gamertag { get; private set; }

    public string? Xuid { get; private set; }

    public XboxLiveConnectWindow(string? expectedXuid)
    {
        InitializeComponent();
        NativeTitleBar.ApplyWhenReady(this);
        _auth = new XboxLiveAuth(expectedXuid: expectedXuid);
        _auth.RefreshTokenUpdated += token => RefreshToken = token;
        Loaded += XboxLiveConnectWindow_Loaded;
        Closed += (_, _) =>
        {
            _cts.Cancel();
            _cts.Dispose();
            _auth.Dispose();
        };
    }

    [SuppressMessage("Design", "CA1031", Justification =
        "An async void Loaded handler must never let an exception escape to the " +
        "dispatcher; every failure becomes a status line in the dialog.")]
    private async void XboxLiveConnectWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            var session = await _auth.BeginDeviceCodeAsync(_cts.Token);
            CodeBox.Text = session.UserCode;
            CopyButton.IsEnabled = true;
            StatusText.Text = "Waiting for you to enter the code and sign in…";

            await _auth.WaitForDeviceCodeAsync(session, _cts.Token);
            StatusText.Text = "Signed in — verifying the account…";

            // Mints user token + XSTS; the identity guard refuses a mismatched account.
            await _auth.GetAuthHeaderAsync(_cts.Token);
            Gamertag = _auth.Gamertag;
            Xuid = _auth.Xuid;
            DialogResult = true;
        }
        catch (OperationCanceledException)
        {
            // Window closed or Cancel clicked — nothing to report.
        }
        catch (XboxLiveAuthException ex)
        {
            StatusText.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0x8A, 0x8A));
            StatusText.Text = ex.Message;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current.WriteException("Xbox", "Rta.Connect", ex);
            StatusText.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0x8A, 0x8A));
            StatusText.Text = "The sign-in failed unexpectedly. Close this window and try again.";
        }
    }

    private void CopyButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(CodeBox.Text);
            StatusText.Text = "Code copied. Enter it at microsoft.com/link, then sign in…";
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            // Another process holds the clipboard; the code is still visible to type.
        }
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => Close();

    private void Hyperlink_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }
}
