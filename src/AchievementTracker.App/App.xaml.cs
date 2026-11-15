using System.Diagnostics.CodeAnalysis;
using System.Net.Http;
using System.Windows;
using System.Windows.Threading;
using AchievementTracker.Core.Services;
using AchievementTracker.Core.Storage;

namespace AchievementTracker.App;

public partial class App : Application
{
    /// <summary>Single shared HttpClient for all platform calls.</summary>
    public static readonly HttpClient Http = CreateHttpClient();

    /// <summary>Separate no-auto-redirect pipeline for untrusted external image locations.</summary>
    public static readonly SafeImageDownloader Images = SafeImageDownloader.CreateDefault();

    /// <summary>
    /// The one OpenXBL token bucket for this process. Every <see cref="Core.Xbox.OpenXblClient"/>
    /// the app builds must be given THIS instance.
    /// </summary>
    /// <remarks>
    /// CR-22 (audit 2026-07 finding #9). The scheduler's own doc comment claims "one shared client
    /// therefore budgets watcher, library, and manual requests together", but nothing shared it:
    /// the client's constructor falls back to <c>new XboxRequestScheduler()</c>, which starts at
    /// full burst (10 tokens). The process builds more than one client — <c>XboxViewModel.Configure</c>
    /// rebuilds it on EVERY settings save and immediately loads the library, and the Settings
    /// test-connection button constructs its own — so saving Settings silently refilled the bucket
    /// that paces a 150/hour allowance, and during a Settings session two buckets were live at once
    /// (the dialog is modal; the old watcher is disposed only after it closes).
    ///
    /// Deliberately here rather than as a static default inside the Core scheduler: the Core
    /// default must stay per-instance so the deterministic checks keep their own isolated pacing —
    /// a process-wide default would let one check drain the bucket and make the next one wait out a
    /// 135/hour refill.
    ///
    /// The balance source (0.49.13) feeds the scheduler the key's real X-RateLimit-Remaining,
    /// captured from every response, so a drained local bucket cannot slow a spend the service
    /// itself still allows — startup syncs stop crawling behind a blind 135/hour model while the
    /// real hourly balance sits near 150. The reserve floors keep headroom for the watcher.
    /// </remarks>
    public static readonly Core.Xbox.XboxRequestScheduler XboxRequests =
        new(balanceSource: static () => Core.Xbox.XboxRateLimit.Latest);

    private SingleInstanceCoordinator? _singleInstance;
    private bool _handlingFatalDispatcherException;

    /// <summary>The startup restore's owner-readable outcome, if one was staged (0.50.2).</summary>
    internal static string? RestoreNotice { get; private set; }

    /// <summary>STO-03 (0.55.113): set when the update script reopened this build after every
    /// copy of the new one failed; MainWindow shows it as a notice.</summary>
    internal static string? UpdateFailedNotice { get; private set; }

    [SuppressMessage("Reliability", "CA2000", Justification =
        "HttpClient takes ownership of the handler, and this client lives for the whole process.")]
    private static HttpClient CreateHttpClient()
    {
        // L-06: revocation checking on the shared platform client, matching the image client.
        // The client owns the handler and lives for the whole process.
        var http = new HttpClient(new HttpClientHandler { CheckCertificateRevocationList = true })
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(AppUserAgent.Value);
        return http;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
        var versionText = $"{version?.Major}.{version?.Minor}.{version?.Build}";
        DiagnosticLog.ConfigureForProcess(new DiagnosticLog(AppPaths.DiagnosticsDir, versionText));

        // Claim the taskbar identity before any window exists — Windows caches a window's identity
        // when it is first shown. This prevents Shell fallback heuristics from repeating the
        // observed Debug grouping under dotnet.exe.
        TaskbarIdentity.Apply();

        _singleInstance = SingleInstanceCoordinator.ForCurrentWindowsUser("AchievementTracker");
        if (!_singleInstance.IsPrimary)
        {
            base.OnStartup(e);
            try
            {
                _singleInstance.SignalPrimaryAsync().GetAwaiter().GetResult();
            }
            finally
            {
                _singleInstance.Dispose();
                _singleInstance = null;
                Shutdown();
            }
            return;
        }

        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        // A staged backup restore applies here — BEFORE anything reads settings
        // or opens the cache, so nothing has the files open (owner design,
        // 31 July 2026). Fail-soft either way; MainWindow surfaces the notice.
        RestoreNotice = Core.Storage.DataBackup.ApplyStagedRestoreIfPresent();
        if (e.Args.Contains(Core.Services.UpdateFolder.FailedSwitch, StringComparer.OrdinalIgnoreCase))
            UpdateFailedNotice = Core.Services.UpdateFolder.FailedNotice(versionText);

        var settings = Core.Storage.SettingsStore.Load();
        ThemeManager.TryApplyAccent(settings.AccentColor);
        ThemeManager.TryApplyBackground(settings.BackgroundColor);
        ThemeManager.ApplyUiScale(settings.UiScalePercent);

        var window = new MainWindow();
        MainWindow = window;
        _singleInstance.ActivationRequested += () => Dispatcher.BeginInvoke(ActivateMainWindow);
        _singleInstance.StartListening();
        // A sign-in launch (the Run value carries the switch, 0.55.1) starts hidden in the
        // tray; every other launch opens the window as before.
        if (WindowsStartup.StartsInTray(e.Args)) window.StartInTray(WindowsStartup.StartupDelay(e.Args));
        else window.Show();
    }

    /// <summary>
    /// What the fatal dialog says (audit 2026-08 `storage-3`, fixed 14 August 2026). A
    /// <see cref="Core.Storage.CacheDatabaseException"/>'s message is composed FOR THE OWNER
    /// — the forward-version refusal literally tells him to install a newer build and that
    /// the cache was not touched — and the generic "serious interface error" sentence used
    /// to swallow it. The audit priced that LOW because a newer-than-current cache was
    /// unreachable; the v16 bump (`0.52.75`) made it REAL: any pre-v16 exe opening the live
    /// cache lands exactly here, and the README's updating section promises the app "will
    /// refuse to open it and say so plainly". Walks the inner chain because the dispatcher
    /// may deliver the refusal wrapped in view-model plumbing.
    /// </summary>
    internal static (string Text, string Title) FatalDialogContent(
        Exception exception, string correlationId)
    {
        for (var ex = exception; ex is not null; ex = ex.InnerException)
        {
            if (ex is Core.Storage.CacheDatabaseException cache)
            {
                return (
                    $"{cache.Message}\n\nDiagnostic reference: {correlationId}\n\n" +
                    "Open the diagnostics folder before closing?",
                    "Achievement Tracker - cannot open its local data");
            }
        }

        return (
            "A serious interface error occurred. Achievement Tracker must close to protect " +
            $"its local state.\n\nDiagnostic reference: {correlationId}\n\n" +
            "Open the diagnostics folder before closing?",
            "Achievement Tracker - closing after an error");
    }

    [SuppressMessage("Design", "CA1031", Justification =
        "The fatal dispatcher path must survive any secondary dialog, shell, or close failure.")]
    private void OnDispatcherUnhandledException(
        object sender,
        DispatcherUnhandledExceptionEventArgs args)
    {
        // A dispatcher exception may have broken view-model/UI invariants. Persist
        // the evidence, then use the existing bounded graceful close rather than
        // swallowing the exception and letting normal operation continue (M-12).
        args.Handled = true;
        var correlationId = DiagnosticLog.Current.WriteException(
            "Application", "Dispatcher", args.Exception, severity: "Fatal");

        if (_handlingFatalDispatcherException)
        {
            Shutdown(-1);
            return;
        }
        _handlingFatalDispatcherException = true;

        try
        {
            var (text, title) = FatalDialogContent(args.Exception, correlationId);
            var open = MessageBox.Show(
                text, title, MessageBoxButton.YesNo, MessageBoxImage.Error);
            if (open == MessageBoxResult.Yes) DiagnosticFolder.Open();
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current.WriteException(
                "Application", "Dispatcher.OpenDiagnostics", ex);
        }

        try
        {
            Dispatcher.BeginInvoke(() =>
            {
                // A real exit, never a hide to the tray (0.55.1).
                if (MainWindow is MainWindow main) main.RequestExit();
                else if (MainWindow is { } window) window.Close();
                else Shutdown(-1);
            }, DispatcherPriority.Send);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current.WriteException(
                "Application", "Dispatcher.GracefulClose", ex, severity: "Fatal");
            Shutdown(-1);
        }
    }

    private void ActivateMainWindow()
    {
        if (MainWindow is not { } window) return;
        if (window.WindowState == WindowState.Minimized)
            window.WindowState = WindowState.Normal;
        // Through the tray route (0.55.32): a second launch during a start-up delay ends the
        // wait as well as showing the window.
        if (window is MainWindow main) main.ShowFromTray();
        else if (!window.IsVisible) window.Show();
        window.Activate();
        window.Topmost = true;
        window.Topmost = false;
        window.Focus();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        DispatcherUnhandledException -= OnDispatcherUnhandledException;
        _singleInstance?.Dispose();
        _singleInstance = null;
        Images.Dispose();
        base.OnExit(e);
    }
}
