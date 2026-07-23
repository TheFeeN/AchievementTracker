using System.Text.Json;
using Microsoft.Win32;

namespace AchievementTracker.Core.Steam;

public sealed record LocalSteamPaths(string SteamDir, string LibraryCacheDir, string StatsLogPath)
{
    public string AppCachePath(uint appId) => Path.Combine(LibraryCacheDir, $"{appId}.json");
    public string ProgressPath => Path.Combine(LibraryCacheDir, "achievement_progress.json");

    // Steam's per-game binary stat store and its schema, keyed by the short account id
    // (not the SteamID64) in the file names. See UserGameStatsFiles for the reader.
    public string UserGameStatsPath(long accountId, uint appId) =>
        Path.Combine(SteamDir, "appcache", "stats", $"UserGameStats_{accountId}_{appId}.bin");
    public string UserGameStatsSchemaPath(uint appId) =>
        Path.Combine(SteamDir, "appcache", "stats", $"UserGameStatsSchema_{appId}.bin");
}

public sealed record LocalAchievement(
    string ApiName,
    bool Achieved,
    DateTimeOffset? UnlockedAt,
    string Name,
    string Description,
    string IconUrl,
    bool Hidden);

/// <summary>
/// Reads the Steam client's local, undocumented cache files
/// (userdata\&lt;account&gt;\config\librarycache\*.json). These update the moment an
/// achievement pops locally — before the Web API reflects it — so they make an
/// excellent low-latency trigger. They are an implementation detail of the
/// Steam client and may change format, so every reader here fails soft:
/// callers must treat "no data" as "fall back to plain API polling".
/// </summary>
public static class LocalSteamFiles
{
    private const long SteamId64Base = 76561197960265728;

    /// <summary>The short account id Steam uses in local file names, from a SteamID64.</summary>
    public static long? TryGetAccountId(string steamId64) =>
        long.TryParse(steamId64, out var id64) && id64 > SteamId64Base
            ? id64 - SteamId64Base
            : null;

    public static LocalSteamPaths? TryLocate(string steamId64)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            if (key?.GetValue("SteamPath") is not string steamDir || steamDir.Length == 0)
                return null;
            steamDir = Path.GetFullPath(steamDir.Replace('/', '\\'));

            if (TryGetAccountId(steamId64) is not { } accountId) return null;
            var libraryCache = Path.Combine(steamDir, "userdata", accountId.ToString(), "config", "librarycache");
            if (!Directory.Exists(libraryCache)) return null;

            return new LocalSteamPaths(steamDir, libraryCache, Path.Combine(steamDir, "logs", "stats_log.txt"));
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Extracts every achievement entry found anywhere in a librarycache app
    /// JSON (the file nests them in vectors like "vecHighlight"). Empty on any
    /// read/parse failure — Steam may be mid-write.
    /// </summary>
    public static IReadOnlyList<LocalAchievement> ParseAppCache(string path)
    {
        var results = new Dictionary<string, LocalAchievement>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(path)) return [];
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(stream);
            Scan(doc.RootElement, results);
        }
        catch (Exception)
        {
            return [];
        }
        return results.Values.ToList();
    }

    private static void Scan(JsonElement element, Dictionary<string, LocalAchievement> results)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                if (element.TryGetProperty("strID", out var id) &&
                    id.ValueKind == JsonValueKind.String &&
                    element.TryGetProperty("bAchieved", out var achieved))
                {
                    var apiName = id.GetString()!;
                    long unlockedAt = element.TryGetProperty("rtUnlocked", out var rt) &&
                                      rt.TryGetInt64(out var v) ? v : 0;
                    var item = new LocalAchievement(
                        apiName,
                        achieved.ValueKind == JsonValueKind.True,
                        unlockedAt > 0 ? DateTimeOffset.FromUnixTimeSeconds(unlockedAt) : null,
                        element.TryGetProperty("strName", out var n) ? n.GetString() ?? "" : "",
                        element.TryGetProperty("strDescription", out var d) ? d.GetString() ?? "" : "",
                        element.TryGetProperty("strImage", out var img) ? img.GetString() ?? "" : "",
                        element.TryGetProperty("bHidden", out var h) && h.ValueKind == JsonValueKind.True);

                    // The same achievement can appear in several vectors; an
                    // achieved entry is the interesting one.
                    if (!results.TryGetValue(apiName, out var existing) ||
                        (item.Achieved && !existing.Achieved))
                    {
                        results[apiName] = item;
                    }
                }
                else
                {
                    foreach (var prop in element.EnumerateObject())
                        Scan(prop.Value, results);
                }
                break;

            case JsonValueKind.Array:
                foreach (var child in element.EnumerateArray())
                    Scan(child, results);
                break;
        }
    }
}
