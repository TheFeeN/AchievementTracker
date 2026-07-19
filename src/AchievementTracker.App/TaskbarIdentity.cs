using System.Runtime.InteropServices;
using AchievementTracker.Core.Services;

namespace AchievementTracker.App;

/// <summary>
/// Gives the process its own taskbar identity so Windows groups its windows
/// under this app and draws the app's own icon.
/// </summary>
/// <remarks>
/// Without an explicit AppUserModelID a process inherits its parent's identity.
/// The Debug launcher runs the app through <c>dotnet run</c>, so the window was
/// grouped under the <c>dotnet.exe</c> parent and the taskbar drew that identity's
/// icon instead of the app's — the long-standing intermittent generic-icon report.
/// The published build launched from Explorer never inherited a stale identity,
/// which is why it always looked correct. The window icon itself was never the
/// problem: <c>Window.Icon</c> only drives the caption and Alt-Tab image.
/// </remarks>
internal static class TaskbarIdentity
{
    /// <summary>
    /// Stable identity for this app. It must not change between releases — the
    /// taskbar keys pinning and grouping off this exact string.
    /// </summary>
    private const string AppUserModelId = "TheFeeN_.AchievementTracker";

    /// <summary>
    /// Applies the explicit identity. Must run before any window is created,
    /// because Windows caches a window's identity when it is first shown.
    /// </summary>
    public static void Apply()
    {
        try
        {
            var result = SetCurrentProcessExplicitAppUserModelID(AppUserModelId);
            if (result != 0 && Marshal.GetExceptionForHR(result) is { } failure)
            {
                DiagnosticLog.Current.WriteException(
                    "Application", "TaskbarIdentity", failure, severity: "Warning");
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Cosmetic only — never block startup over a taskbar grouping hint.
            DiagnosticLog.Current.WriteException("Application", "TaskbarIdentity", ex);
        }
    }

    // Restrict the native library lookup to System32 — shell32.dll is a Windows
    // system DLL, so this removes an avoidable DLL-search-path risk (CA5392, D-L01).
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);
}
