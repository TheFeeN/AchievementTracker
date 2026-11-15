using System.Globalization;

namespace AchievementTracker.Core.Services;

/// <summary>
/// The pure half of the DEBUG-ONLY "a newer build is ready" button (owner request, 4 August
/// 2026): deciding whether a staged build supersedes the running one, and writing the helper
/// script that swaps it in.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a staged folder and not the agent's raw build output.</b> Verification deliberately
/// builds BROKEN code — every candidate has its guard removed and reverted one break at a time
/// to prove the checks can fail. A button watching the raw output would cheerfully offer the
/// owner a knowingly-broken build. Only a verified, checked, committed candidate is copied into
/// the staged folder, so anything this offers is real.
/// </para>
/// <para>
/// <b>Why a script rather than doing it in-process.</b> A running executable cannot overwrite
/// its own files, so nothing here tries to "hot patch" anything. The app writes this script,
/// starts it, and exits; the script waits for that exit, swaps the files, and relaunches. That
/// is the ordinary desktop updater shape.
/// </para>
/// <para>
/// The owner asked for this to exist only in his own testing builds — *"i would not want this to
/// be a thing in release builds or if i do ever share it with others"* — so every CALLER of this
/// type is inside <c>#if DEBUG</c>. This type is pure text and comparison, which is what lets it
/// be checked at all.
/// </para>
/// </remarks>
public static class StagedBuildUpdate
{
    /// <summary>Folder, relative to the repository root, holding a promoted candidate.</summary>
    public const string FolderName = "staged-build";

    /// <summary>
    /// The staged version when it genuinely supersedes the running one, otherwise null.
    /// </summary>
    /// <remarks>
    /// Null on anything unparseable or missing rather than guessing: an update prompt the owner
    /// cannot trust is worse than no prompt. Equal versions are NOT an update — a rebuild of the
    /// same candidate must not nag.
    /// </remarks>
    public static string? AvailableVersion(string? stagedVersion, string? runningVersion)
    {
        if (!TryParse(stagedVersion, out var staged) || !TryParse(runningVersion, out var running))
            return null;
        return staged > running ? stagedVersion : null;

        static bool TryParse(string? text, out Version version)
        {
            version = new Version(0, 0);
            return !string.IsNullOrWhiteSpace(text) && Version.TryParse(text, out version!);
        }
    }

    /// <summary>
    /// The version as the owner reads it everywhere else — three parts. Assembly metadata
    /// always carries four (<c>0.51.53.0</c>), and the trailing zero is noise he never uses.
    /// </summary>
    public static string DisplayVersion(string version)
    {
        var parts = version?.Split('.') ?? [];
        return parts.Length >= 3 ? string.Join('.', parts[..3]) : version ?? "";
    }

    /// <summary>
    /// The confirm-dialog body. Names the version, states plainly that the app closes and
    /// reopens, and — the owner's decision — WARNS when a game is being tracked rather than
    /// blocking or staying silent.
    /// </summary>
    public static string ConfirmMessage(string version, bool gameTracked) =>
        gameTracked
            ? $"Update to {version}?\n\nAchievement Tracker will close and reopen itself.\n\n" +
              "A game is being tracked right now. The play session itself survives a restart, " +
              "but live tracking stops for roughly fifteen seconds: anything earned in that gap " +
              "arrives with the next sync instead of popping immediately."
            : $"Update to {version}?\n\nAchievement Tracker will close and reopen itself.";

    /// <summary>
    /// The helper script: wait for this process to exit, swap the build in, relaunch, delete
    /// itself.
    /// </summary>
    /// <remarks>
    /// The current build is copied aside to <c>*.pre-update</c> BEFORE the swap, for the same
    /// reason the staged restore keeps <c>*.pre-restore</c> copies (0.51.50): a half-copied
    /// application directory will not start, and the owner should not need the source tree to
    /// get back to a working app. Robocopy exit codes below 8 are success — it uses low codes
    /// to report what it copied.
    /// </remarks>
    public static string RestartScript(
        int processId, string stagedDir, string targetDir, string launcherPath)
    {
        var pid = processId.ToString(CultureInfo.InvariantCulture);
        // STO-06: a % in a path is doubled, or cmd reads it as a variable and drops it.
        stagedDir = UpdateFolder.CmdPath(stagedDir);
        targetDir = UpdateFolder.CmdPath(targetDir);
        launcherPath = UpdateFolder.CmdPath(launcherPath);
        return $"""
            @echo off
            rem Written by Achievement Tracker (DEBUG builds only). Deletes itself when done.
            :waitloop
            tasklist /FI "PID eq {pid}" 2>nul | find "{pid}" >nul
            if not errorlevel 1 (
                timeout /t 1 /nobreak >nul
                goto waitloop
            )
            robocopy "{targetDir}" "{targetDir}.pre-update" /MIR /NFL /NDL /NJH /NJS /NP >nul
            robocopy "{stagedDir}" "{targetDir}" /E /NFL /NDL /NJH /NJS /NP >nul
            if errorlevel 8 (
                echo The update could not be copied. Restoring the previous build.
                robocopy "{targetDir}.pre-update" "{targetDir}" /MIR /NFL /NDL /NJH /NJS /NP >nul
            )
            start "" "{launcherPath}"
            del "%~f0"
            """;
    }
}
