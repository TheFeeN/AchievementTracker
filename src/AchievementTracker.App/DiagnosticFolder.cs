using System.Diagnostics;
using AchievementTracker.Core.Services;

namespace AchievementTracker.App;

internal static class DiagnosticFolder
{
    internal static void Open()
    {
        var diagnostics = DiagnosticLog.Current;
        diagnostics.EnsureDirectory();
        Process.Start(new ProcessStartInfo(diagnostics.DirectoryPath)
        {
            UseShellExecute = true,
        });
    }
}
