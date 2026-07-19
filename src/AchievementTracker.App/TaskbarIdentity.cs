using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using AchievementTracker.Core.Services;

namespace AchievementTracker.App;

/// <summary>
/// Gives the Shell a stable identity for grouping and pinning this app's windows.
/// </summary>
/// <remarks>
/// Without an explicit AppUserModelID the Shell chooses identity through heuristics. In the
/// observed Debug launch through <c>dotnet run</c>, it grouped the window with <c>dotnet.exe</c> and
/// displayed that group's icon; the Explorer-launched build did not reproduce the problem.
/// <c>Window.Icon</c> supplies title-bar, taskbar-button, and Alt-Tab imagery, but was insufficient
/// under that observed grouping. The explicit ID made the grouping deterministic.
/// </remarks>
internal static class TaskbarIdentity
{
    /// <summary>
    /// Stable identity for this app. It must not change between releases — the
    /// taskbar keys pinning and grouping off this exact string.
    /// </summary>
    internal const string AppUserModelId = "TheFeeN_.AchievementTracker";

    /// <summary>
    /// Applies the explicit identity. Must run before any window is created,
    /// because Windows caches a window's identity when it is first shown.
    /// </summary>
    public static void Apply() => Apply(SetCurrentProcessExplicitAppUserModelID);

    [SuppressMessage("Design", "CA1031", Justification =
        "This cosmetic Shell hint runs before WPF's dispatcher exception handler and must never block application startup.")]
    internal static void Apply(Func<string, int> setIdentity)
    {
        try
        {
            var result = setIdentity(AppUserModelId);
            if (result != 0 && Marshal.GetExceptionForHR(result) is { } failure)
            {
                DiagnosticLog.Current.WriteException(
                    "Application", "TaskbarIdentity", failure, severity: "Warning");
            }
        }
        catch (Exception ex)
        {
            // Cosmetic only — never block startup over a taskbar grouping hint.
            DiagnosticLog.Current.WriteException(
                "Application", "TaskbarIdentity", ex, severity: "Warning");
        }
    }

    // Restrict the native library lookup to System32 — shell32.dll is a Windows
    // system DLL, so this removes an avoidable DLL-search-path risk (CA5392, D-L01).
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);
}
