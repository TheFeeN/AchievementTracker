using AchievementTracker.Core.Services;
using Microsoft.Win32;

namespace AchievementTracker.App;

/// <summary>
/// The "Start with Windows" option (0.54.54; owner request 14 September 2026: *"Add a 'start
/// with windows' option to the app to allow it to launch when i start my PC"*). One value under
/// the current user's <c>Run</c> key, so it needs no administrator rights and follows the
/// account, not the machine. Since 0.55.1 the registered command carries
/// <see cref="TrayArgument"/>, so a sign-in launch starts hidden in the system tray (owner
/// decision 17 September 2026, once a tray icon existed; before that the app came up as a
/// normal window because there was nothing to hide into). A launch without the flag, a
/// double-click on the exe, still opens the window.
/// <para>
/// <b>Only a published build registers itself.</b> Owner decision, 15 September 2026: *"I would
/// only want Publish build to auto launch, not debug ones."* A Debug build never touches the
/// value, not even to remove it, so the toggle it shows is read-only and the value a published
/// build left behind survives a Debug session.
/// </para>
/// <para>
/// <b>The path heals on every launch.</b> He runs the app from more than one place (a promoted
/// <c>bin</c> build, a <c>publish.ps1</c> output folder, the staged build), so a path written
/// once would go stale the first time he moved. While the option is on, each published launch
/// compares the value with its own executable and rewrites it when they differ: whichever
/// published build he ran last is the one Windows starts.
/// </para>
/// </summary>
internal static class WindowsStartup
{
    internal const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    internal const string ValueName = "AchievementTracker";

    /// <summary>
    /// The command-line switch a sign-in launch carries (0.55.1). A WPF executable ignores
    /// arguments it does not know, so an older build started by this value still opens as a
    /// window rather than failing.
    /// </summary>
    internal const string TrayArgument = "--tray";

    /// <summary>Whether this launch was asked to start hidden in the tray.</summary>
    internal static bool StartsInTray(IEnumerable<string>? args) =>
        args is not null && args.Any(static a => string.Equals(a, TrayArgument, StringComparison.OrdinalIgnoreCase));

    /// <summary>What the option may do to the Run value on this launch.</summary>
    internal enum Step { None, Write, Remove }

    /// <summary>The seam over the registry; checks swap in a memory store.</summary>
    internal interface IRunValueStore
    {
        string? Read();
        void Write(string command);
        void Remove();
    }

    internal static IRunValueStore Store { get; set; } = new RegistryRunValueStore();

    /// <summary>
    /// True for a Release build, which is what <c>publish.ps1</c> produces; false for Debug,
    /// where the toggle is shown disabled and nothing is written.
    /// </summary>
    internal static bool IsPublishedBuild =>
#if DEBUG
        false;
#else
        true;
#endif

    /// <summary>
    /// The decision, kept pure so the runner can drive every case. A Debug build always
    /// answers <see cref="Step.None"/>; a published build writes its own quoted path when the
    /// option is on and the value differs (case-insensitively), removes the value when the
    /// option is off and a value exists, and otherwise leaves the key alone.
    /// </summary>
    internal static (Step Step, string? Command) Plan(
        bool enabled, bool publishedBuild, string? currentValue, string? exePath)
    {
        if (!publishedBuild) return (Step.None, null);
        if (!enabled) return currentValue is null ? (Step.None, null) : (Step.Remove, null);
        if (string.IsNullOrWhiteSpace(exePath)) return (Step.None, null);
        var command = CommandFor(exePath);
        return string.Equals(currentValue, command, StringComparison.OrdinalIgnoreCase)
            ? (Step.None, null)
            : (Step.Write, command);
    }

    /// <summary>
    /// The Run value's shape: the executable's full path, quoted, then the tray switch. A
    /// value written by a build before 0.55.1 lacks the switch, so the launch-time heal
    /// rewrites it once.
    /// </summary>
    internal static string CommandFor(string exePath) => $"\"{exePath}\" {TrayArgument}";

    /// <summary>
    /// Applies the option for this launch: reads the value, plans, and writes or removes only
    /// when something has to change. Fail-soft: a registry refusal is a Warning in the
    /// diagnostics log, never a crash, because starting with Windows is a convenience and the
    /// app is already running.
    /// </summary>
    internal static void Apply(bool enabled, bool? publishedBuild = null, string? exePath = null)
    {
        try
        {
            var current = Store.Read();
            var (step, command) = Plan(
                enabled, publishedBuild ?? IsPublishedBuild, current, exePath ?? Environment.ProcessPath);
            switch (step)
            {
                case Step.Write:
                    Store.Write(command!);
                    DiagnosticLog.Current.WriteNote("Application", "Startup.Register",
                        current is null ? "Start with Windows registered." : "Start with Windows path updated.");
                    break;
                case Step.Remove:
                    Store.Remove();
                    DiagnosticLog.Current.WriteNote("Application", "Startup.Register",
                        "Start with Windows removed.");
                    break;
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current.WriteException("Application", "Startup.Register", ex, severity: "Warning",
                message: "Start with Windows could not be updated in the registry.");
        }
    }

    private sealed class RegistryRunValueStore : IRunValueStore
    {
        public string? Read()
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(ValueName) as string;
        }

        public void Write(string command)
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            key.SetValue(ValueName, command, RegistryValueKind.String);
        }

        public void Remove()
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            key?.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }
}
