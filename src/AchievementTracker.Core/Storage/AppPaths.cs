namespace AchievementTracker.Core.Storage;

public static class AppPaths
{
    public static string DataDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "AchievementTracker");

    public static string SettingsPath => Path.Combine(DataDir, "settings.json");
    public static string CacheDbPath => Path.Combine(DataDir, "cache.db");
    public static string DiagnosticsDir => Path.Combine(DataDir, "diagnostics");

    public static void EnsureDataDir() => Directory.CreateDirectory(DataDir);
}
