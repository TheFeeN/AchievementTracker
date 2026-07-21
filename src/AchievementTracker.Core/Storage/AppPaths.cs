namespace AchievementTracker.Core.Storage;

public static class AppPaths
{
    private static string _dataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "AchievementTracker");

    public static string DataDir => _dataDir;

    /// <summary>
    /// Redirects every data path for the rest of this process. Test harnesses call this
    /// before any storage use so no check can ever reach the owner's real data folder —
    /// on 21 July 2026 a check driving a real view model saved fixture settings over the
    /// live settings.json through the static default path, destroying stored credentials.
    /// Process-wide and deliberately not reversible.
    /// </summary>
    public static void RedirectDataDirForProcess(string directory) =>
        _dataDir = Path.GetFullPath(directory);

    public static string SettingsPath => Path.Combine(DataDir, "settings.json");
    public static string CacheDbPath => Path.Combine(DataDir, "cache.db");
    public static string DiagnosticsDir => Path.Combine(DataDir, "diagnostics");

    public static void EnsureDataDir() => Directory.CreateDirectory(DataDir);
}
