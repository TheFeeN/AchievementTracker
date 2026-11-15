using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;

namespace AchievementTracker.Core.Services;

/// <summary>
/// The "Updates folder" (0.55.2; owner request 17 September 2026): a folder the user points the
/// app at, where they download new builds. The app looks there at launch and every ten
/// minutes, and when it finds a build newer than the running one the same "Update to X" button
/// the owner's Debug builds have offers it. Nothing is fetched from anywhere: the folder is on
/// the user's own disk, so the README's "no update check" promise about the network still holds.
/// </summary>
/// <remarks>
/// <para>
/// <b>What counts as a build there</b> (his choice of three): the zip as GitHub hands it out
/// (<c>0.56.0.zip</c>, the version read from the name, and it must hold the exe at its root) or
/// an already-unzipped folder one level down (never the chosen folder itself, 0.55.56), holding
/// <c>AchievementTracker.App.exe</c> (the version read from the file header). Versions compare on
/// their first three parts only: the exe header always carries a fourth, the zip name never
/// does, and <see cref="Version"/> would otherwise call <c>0.55.2</c> older than <c>0.55.2.0</c>.
/// </para>
/// <para>
/// <b>Why the swap script backs up one file, not the folder.</b> The Debug button mirrors its
/// whole bin folder aside, which is fine for a build output. A release user may have put the
/// exe in Downloads next to everything else they own, so this script copies only the app's own
/// exe aside as <c>.pre-update</c>, and (0.55.56, code review M10/STO-07/STO-02, owner decisions
/// D14 and D15) copies in ONLY the new exe, onto the running exe's own name. The release is a
/// single file; copying the staged folder used to overwrite same-named files beside the exe
/// (a README in Downloads), and a renamed exe relaunched its old self forever.
/// </para>
/// <para>
/// Published builds only: a Debug build keeps offering the promoted <c>staged-build/</c> and
/// leaves this folder alone, because copying a single-file release exe over a Debug output folder
/// would leave a build that is neither.
/// </para>
/// </remarks>
public static class UpdateFolder
{
    public const string ExeName = "AchievementTracker.App.exe";
    public const string HashFileName = "SHA256.txt";
    public const string StagingFolderName = "AchievementTracker-update";

    /// <summary>One build found in the folder: its three-part version and where it is.</summary>
    public sealed record Candidate(string Version, string Path, bool IsZip);

    /// <summary>
    /// The version a zip's name carries, three parts, or null when the name is not a version.
    /// Accepts <c>0.56.0.zip</c> (the release asset shape) and tolerates a leading <c>v</c>.
    /// </summary>
    public static string? ZipVersion(string fileName)
    {
        var stem = System.IO.Path.GetFileNameWithoutExtension(fileName);
        if (!string.Equals(System.IO.Path.GetExtension(fileName), ".zip", StringComparison.OrdinalIgnoreCase))
            return null;
        if (stem.StartsWith('v') || stem.StartsWith('V')) stem = stem[1..];
        return Normalise(stem);
    }

    /// <summary>
    /// The first three numeric parts of a version, or null when there are not three. This is
    /// the only form anything here compares or displays.
    /// </summary>
    public static string? Normalise(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return null;
        var parts = version.Trim().Split('.');
        if (parts.Length < 3) return null;
        var numbers = new int[3];
        for (var i = 0; i < 3; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i]))
                return null;
        }
        return string.Join('.', numbers.Select(n => n.ToString(CultureInfo.InvariantCulture)));
    }

    /// <summary>Whether <paramref name="a"/> is a strictly newer three-part version than <paramref name="b"/>.</summary>
    public static bool IsNewer(string a, string b) => Parse(a) > Parse(b);

    private static Version Parse(string normalised) => Version.Parse(normalised);

    /// <summary>The highest-versioned candidate, or null for none.</summary>
    public static Candidate? Newest(IEnumerable<Candidate> candidates) =>
        candidates.OrderByDescending(c => Parse(c.Version)).FirstOrDefault();

    /// <summary>The highest-versioned candidate that is newer than the running build, or null.</summary>
    public static Candidate? NewerThan(IEnumerable<Candidate> candidates, string? runningVersion)
    {
        var running = Normalise(runningVersion);
        if (running is null) return null;
        var newest = Newest(candidates);
        return newest is not null && IsNewer(newest.Version, running) ? newest : null;
    }

    /// <summary>
    /// Everything in the folder that is a build: zips named for a version that hold the exe,
    /// and each immediate subfolder that does (never the folder itself, 0.55.56). Fail-soft
    /// throughout: an unreadable entry is skipped, an absent folder is empty.
    /// </summary>
    /// <param name="exeVersionReader">Reads a version from an exe path (the file header in the
    /// app; a lookup in the checks). Null or unparseable means "not a build".</param>
    public static IReadOnlyList<Candidate> Scan(string? folder, Func<string, string?> exeVersionReader)
    {
        var found = new List<Candidate>();
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return found;
        try
        {
            foreach (var zip in Directory.EnumerateFiles(folder, "*.zip", SearchOption.TopDirectoryOnly))
            {
                var version = ZipVersion(zip);
                if (version is not null && ZipHoldsApp(zip)) found.Add(new Candidate(version, zip, IsZip: true));
            }
            // Not the folder itself (code review M10, owner decision D14): an exe extracted
            // straight into a busy Downloads folder is not a build, and when the copy took the
            // whole folder it poured everything there into the app's folder. Zips and one level
            // of subfolders only.
            foreach (var sub in Directory.EnumerateDirectories(folder)) AddExtracted(sub);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A folder that stops being readable mid-scan yields what was read so far.
        }
        return found;

        void AddExtracted(string dir)
        {
            var exe = System.IO.Path.Combine(dir, ExeName);
            if (!File.Exists(exe)) return;
            string? version;
            try { version = Normalise(exeVersionReader(exe)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileNotFoundException)
            { version = null; }
            if (version is not null) found.Add(new Candidate(version, dir, IsZip: false));
        }
    }

    /// <summary>Whether a zip carries the exe at its root; a corrupt zip is "no".</summary>
    public static bool ZipHoldsApp(string zipPath)
    {
        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            return archive.Entries.Any(e => string.Equals(e.FullName, ExeName, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// The Settings line under the folder box: what the newest build found there is, and how it
    /// relates to the running one.
    /// </summary>
    public static string Describe(string? folder, IReadOnlyList<Candidate> candidates, string? runningVersion)
    {
        if (string.IsNullOrWhiteSpace(folder)) return "No folder chosen, so the app is not looking for new builds.";
        if (!Directory.Exists(folder)) return "That folder does not exist right now.";
        var newest = Newest(candidates);
        if (newest is null) return "No builds found there yet.";
        var running = Normalise(runningVersion);
        var relation = running is null ? ""
            : IsNewer(newest.Version, running) ? " (newer than this build; the Update button at the top offers it)"
            : newest.Version == running ? " (this build)"
            : " (older than this build)";
        return $"Newest build found there: {newest.Version}{relation}.";
    }

    /// <summary>
    /// Where a candidate's files sit ready to copy: an extracted folder as it is, a zip unpacked
    /// into a fresh per-version folder under the temp staging root.
    /// </summary>
    public static string Stage(Candidate candidate, string stagingRoot)
    {
        if (!candidate.IsZip) return candidate.Path;
        var dir = System.IO.Path.Combine(stagingRoot, candidate.Version);
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        Directory.CreateDirectory(dir);
        ZipFile.ExtractToDirectory(candidate.Path, dir, overwriteFiles: true);
        return dir;
    }

    /// <summary>The hash a <c>SHA256.txt</c> declares (the publish script's "SHA-256: HEX" line), or null.</summary>
    public static string? ExpectedHash(string hashFileText)
    {
        foreach (var raw in hashFileText.Split('\n'))
        {
            var line = raw.Trim();
            const string prefix = "SHA-256:";
            if (!line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var hex = line[prefix.Length..].Trim();
            return hex.Length == 64 && hex.All(Uri.IsHexDigit) ? hex.ToUpperInvariant() : null;
        }
        return null;
    }

    /// <summary>
    /// Null when the staged exe matches the <c>SHA256.txt</c> beside it, or when there is no
    /// such file to check against (a friend may have passed the exe on alone); otherwise the
    /// reason not to apply it. A corrupt download must never be swapped in.
    /// </summary>
    public static string? Verify(string stagedDir)
    {
        var exe = System.IO.Path.Combine(stagedDir, ExeName);
        if (!File.Exists(exe)) return "The build has no " + ExeName + " in it.";
        var hashFile = System.IO.Path.Combine(stagedDir, HashFileName);
        if (!File.Exists(hashFile)) return null;
        var expected = ExpectedHash(File.ReadAllText(hashFile));
        if (expected is null) return null;
        using var stream = File.OpenRead(exe);
        var actual = Convert.ToHexString(SHA256.HashData(stream));
        return string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase)
            ? null
            : "The downloaded build does not match its SHA256.txt, so it was not applied. Download it again.";
    }

    /// <summary>
    /// Null when the staged exe's own version is the one the candidate was offered as (code
    /// review STO-05, owner default: "the update version is read from the exe inside the zip; a
    /// mismatch with the zip name is refused"); otherwise the reason not to apply it. A zip's
    /// version comes from its NAME, so a renamed or mislabelled zip used to replace a newer app
    /// with an older one, and the older one then offered the same zip again.
    /// </summary>
    public static string? VerifyVersion(string stagedDir, Candidate candidate, Func<string, string?> exeVersionReader)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(exeVersionReader);
        var inside = Normalise(exeVersionReader(System.IO.Path.Combine(stagedDir, ExeName)));
        if (inside is null) return "The build's version could not be read, so it was not applied.";
        return inside == Normalise(candidate.Version)
            ? null
            : $"The update is labelled {candidate.Version} but holds {inside}, so it was not applied.";
    }

    /// <summary>How many times the script tries the copy before restoring (an antivirus scan can
    /// hold a freshly written exe for a moment). Bounded, unlike robocopy's default of a million
    /// retries, which left a hidden window retrying for good on a folder it could not write
    /// (code review STO-03).</summary>
    public const int CopyAttempts = 5;

    /// <summary>
    /// The helper script: wait for this process to exit, copy the app's own exe aside, copy the
    /// staged <see cref="ExeName"/> onto the running exe's path (whatever it is called), try a
    /// few times, restore the exe if every attempt failed, relaunch, delete itself.
    /// </summary>
    public static string RestartScript(int processId, string stagedDir, string exePath)
    {
        var pid = processId.ToString(CultureInfo.InvariantCulture);
        // STO-06: a % in a path is doubled, or cmd reads it as a variable and drops it.
        var stagedExe = CmdPath(System.IO.Path.Combine(stagedDir, ExeName));
        exePath = CmdPath(exePath);
        var attempts = CopyAttempts.ToString(CultureInfo.InvariantCulture);
        return $"""
            @echo off
            rem Written by Achievement Tracker to apply an update. Deletes itself when done.
            :waitloop
            tasklist /FI "PID eq {pid}" 2>nul | find "{pid}" >nul
            if not errorlevel 1 (
                timeout /t 1 /nobreak >nul
                goto waitloop
            )
            copy /Y "{exePath}" "{exePath}.pre-update" >nul
            set tries=0
            :copyloop
            copy /Y "{stagedExe}" "{exePath}" >nul
            if not errorlevel 1 goto launch
            set /a tries+=1
            if %tries% geq {attempts} goto restore
            timeout /t 2 /nobreak >nul
            goto copyloop
            :restore
            echo The update could not be copied. Restoring the previous build.
            copy /Y "{exePath}.pre-update" "{exePath}" >nul
            start "" "{exePath}" {FailedSwitch}
            goto done
            :launch
            start "" "{exePath}"
            :done
            del "%~f0"
            """;
    }

    /// <summary>
    /// The switch the script relaunches the previous build with when every copy failed (code
    /// review STO-03's second half, 15 November 2026): the app says why instead of simply
    /// reopening on the old version as if nothing had happened.
    /// </summary>
    public const string FailedSwitch = "--update-failed";

    /// <summary>
    /// A path as it must appear inside a generated .cmd file (code review STO-06, 15 November
    /// 2026): quotes protect every character a Windows path can hold except <c>%</c>, which cmd
    /// expands first, so a folder named "Games 100%" used to split the install.
    /// </summary>
    public static string CmdPath(string path) => path.Replace("%", "%%", StringComparison.Ordinal);

    /// <summary>What the reopened app says after a failed update.</summary>
    public static string FailedNotice(string currentVersion) =>
        $"The update could not be installed: Windows did not let the app replace its own file. "
        + "This usually means the app is in a protected folder (such as Program Files) or another "
        + $"program, such as an antivirus scan, was using it. You are still on {currentVersion}. "
        + "Move the app to a folder you can write to, or try the update again in a moment.";
}
