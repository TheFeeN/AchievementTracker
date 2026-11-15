namespace AchievementTracker.Core.Rpcs3;

/// <summary>
/// Where things are inside an RPCS3 folder (0.55.12). The folder is the one holding
/// <c>rpcs3.exe</c> and always comes from Settings, never from a guess: the owner's was still
/// in Downloads when this was written, and it may move.
/// </summary>
public static class Rpcs3Install
{
    public const string DefaultProfile = "00000001";

    /// <summary>
    /// The profile whose cached rows the shared history queries read, or null when RPCS3 is not
    /// set up (0.55.17). RPCS3 has no account id: the profile folder is the row key, and a blank
    /// setting means the emulator's first profile, exactly as the tab reads it. Null follows the
    /// other platforms' rule (a null account is "no rows"), so a folder that has been cleared
    /// stops contributing to the unlock history, the calendar and the digest.
    /// </summary>
    public static string? HistoryProfile(Storage.AppSettings settings) =>
        !settings.IsRpcs3Configured ? null
        : string.IsNullOrWhiteSpace(settings.Rpcs3Profile) ? DefaultProfile
        : settings.Rpcs3Profile;

    /// <summary>The folder holds <c>rpcs3.exe</c>. Nothing is executed or opened to find out.</summary>
    public static bool IsInstallFolder(string? folder) =>
        !string.IsNullOrWhiteSpace(folder) && File.Exists(Path.Combine(folder, "rpcs3.exe"));

    /// <summary>
    /// The virtual hard disk. It sits beside <c>rpcs3.exe</c> unless <c>config\vfs.yml</c>
    /// moves it (the owner's install has no such file, so this path is the rule and the file is
    /// the exception). A vfs.yml that cannot be read, or that names no <c>/dev_hdd0/</c>, leaves
    /// the default standing.
    /// </summary>
    /// <remarks>
    /// Code review PSR-17 (easy item 34, 15 November 2026): remembered per install folder, so the
    /// many callers on the UI thread (row repaints, game selection, recap icons) never touch the
    /// drive; an RPCS3 folder on a network share that stops answering used to freeze the window
    /// for each one. <see cref="RefreshDevHdd0"/> re-reads it, and every rescan does that on a
    /// worker thread, so a vfs.yml RPCS3 changes is picked up at the next rescan.
    /// </remarks>
    public static string DevHdd0(string installFolder) =>
        DevHdd0Memo.TryGetValue(installFolder, out var known) ? known : RefreshDevHdd0(installFolder);

    /// <summary>Reads vfs.yml again and remembers the answer (call it off the UI thread).</summary>
    public static string RefreshDevHdd0(string installFolder)
    {
        var path = ReadDevHdd0(installFolder);
        DevHdd0Memo[installFolder] = path;
        return path;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> DevHdd0Memo =
        new(StringComparer.OrdinalIgnoreCase);

    private static string ReadDevHdd0(string installFolder)
    {
        var fallback = Path.Combine(installFolder, "dev_hdd0");
        var vfs = Path.Combine(installFolder, "config", "vfs.yml");
        try
        {
            if (!File.Exists(vfs)) return fallback;
            return ParseDevHdd0(File.ReadAllLines(vfs), installFolder) ?? fallback;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return fallback;
        }
    }

    /// <summary>
    /// The <c>/dev_hdd0/</c> line of a vfs.yml, with RPCS3's <c>$(EmulatorDir)</c> token resolved.
    /// Null when the file does not name one.
    /// </summary>
    /// <remarks>
    /// Code review PSR-11 (easy item 32, 15 November 2026): the token is the file's own
    /// <c>$(EmulatorDir):</c> entry when it is set, and the install folder only when it is empty
    /// (RPCS3's default). A relative path, in either line, resolves against the install folder,
    /// never against this app's working directory (which a sign-in launch does not share).
    /// </remarks>
    public static string? ParseDevHdd0(IEnumerable<string> vfsLines, string installFolder)
    {
        const string key = "/dev_hdd0/:";
        const string emulatorKey = "$(EmulatorDir):";
        string? hdd = null, emulatorDir = null;
        foreach (var raw in vfsLines)
        {
            var line = raw.Trim();
            if (hdd is null && line.StartsWith(key, StringComparison.Ordinal))
                hdd = line[key.Length..].Trim().Trim('"', '\'');
            else if (emulatorDir is null && line.StartsWith(emulatorKey, StringComparison.Ordinal))
                emulatorDir = line[emulatorKey.Length..].Trim().Trim('"', '\'');
        }
        if (string.IsNullOrEmpty(hdd)) return null;
        var install = Path.GetFullPath(installFolder);
        var emulator = string.IsNullOrEmpty(emulatorDir) ? install : Path.GetFullPath(emulatorDir, install);
        var value = hdd.Replace("$(EmulatorDir)", emulator.TrimEnd('\\', '/') + "/", StringComparison.Ordinal);
        return Path.GetFullPath(value, install);
    }

    /// <summary>
    /// Profile folders under <c>dev_hdd0\home</c> that hold a trophy folder, in name order. Never
    /// throws (code review PSR-10, 29 September 2026): a drive that drops or refuses access
    /// between the check and the listing gives an empty list, like <see cref="Describe"/>; the
    /// Settings click that asks used to reach the fatal handler instead.
    /// </summary>
    public static IReadOnlyList<string> Profiles(string installFolder) =>
        Profiles(installFolder, Directory.EnumerateDirectories);

    internal static IReadOnlyList<string> Profiles(string installFolder, Func<string, IEnumerable<string>> listFolders)
    {
        try
        {
            var home = Path.Combine(DevHdd0(installFolder), "home");
            if (!Directory.Exists(home)) return [];
            return listFolders(home)
                .Where(profile => Directory.Exists(Path.Combine(profile, "trophy")))
                .Select(profile => Path.GetFileName(profile))
                .Order(StringComparer.Ordinal)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public static string TrophyRoot(string installFolder, string profile) =>
        Path.Combine(DevHdd0(installFolder), "home", profile, "trophy");

    /// <summary>
    /// The line under the folder box in Settings: what is there right now, in words. Counts
    /// folders and the games list; never opens a trophy file, and never throws.
    /// </summary>
    public static string Describe(string? installFolder, string profile)
    {
        if (string.IsNullOrWhiteSpace(installFolder)) return "No folder chosen, so RPCS3 tracking is off.";
        try
        {
            if (!IsInstallFolder(installFolder)) return "rpcs3.exe is not in that folder.";
            var root = TrophyRoot(installFolder, profile);
            if (!Directory.Exists(root))
                return $"Found RPCS3, but profile {profile} has no trophies yet. A game's trophy list appears once the game has installed it.";
            var sets = Directory.EnumerateDirectories(root).Count(d => !Path.GetFileName(d).StartsWith('_'));
            var games = CountGames(installFolder);
            var setsText = sets == 1 ? "1 trophy set" : $"{sets} trophy sets";
            return games is { } n
                ? $"Found {setsText}, {(n == 1 ? "1 game" : $"{n} games")}."
                : $"Found {setsText}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "That folder could not be read just now.";
        }
    }

    /// <summary>Entries in <c>config\games.yml</c> ("SERIAL: path" lines); null when there is no such file.</summary>
    private static int? CountGames(string installFolder)
    {
        var games = Path.Combine(installFolder, "config", "games.yml");
        if (!File.Exists(games)) return null;
        return File.ReadLines(games).Count(line =>
            line.Length > 0 && !char.IsWhiteSpace(line[0]) && line[0] != '#' && line.Contains(": ", StringComparison.Ordinal));
    }
}
