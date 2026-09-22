using System.Globalization;

namespace AchievementTracker.Core.Rpcs3;

/// <summary>One game's play record as RPCS3 keeps it, keyed by disc serial.</summary>
public sealed record Rpcs3PlayRecord(string Serial, int Minutes, DateTimeOffset? LastPlayed);

/// <summary>
/// RPCS3's own play record (0.55.19): <c>GuiConfigs\persistent_settings.dat</c>, an INI whose
/// <c>[Playtime]</c> section holds MILLISECONDS per serial (verified against the owner's install
/// on 21 September 2026, unit confirmed by him: 726928 read "around 12 mins") and whose
/// <c>[LastPlayed]</c> section holds a local wall-clock time with no zone. RPCS3 writes it when a
/// game stops, so nothing here is live: the tab's hours line moves at the end of a session.
/// Read only, like every other RPCS3 file.
/// </summary>
public static class Rpcs3Playtime
{
    public const string FileName = "persistent_settings.dat";

    public static string FilePath(string installFolder) =>
        Path.Combine(installFolder, "GuiConfigs", FileName);

    /// <summary>The write time the watcher compares, or MinValue when the file is not there.</summary>
    public static DateTime WriteTimeUtc(string installFolder)
    {
        try
        {
            var path = FilePath(installFolder);
            return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return DateTime.MinValue;
        }
    }

    /// <summary>The records in one install, or null when the file is absent or unreadable right now.</summary>
    public static IReadOnlyDictionary<string, Rpcs3PlayRecord>? Read(string? installFolder)
    {
        if (string.IsNullOrWhiteSpace(installFolder)) return null;
        try
        {
            var path = FilePath(installFolder);
            return File.Exists(path) ? Parse(File.ReadAllLines(path)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Pure: sections by name, keys by serial (case-insensitive), a line that does not parse is
    /// skipped and every other section is ignored. Milliseconds become whole minutes, rounded
    /// down like Steam's. A serial with a last-played time but no play time still gets a record.
    /// </summary>
    public static IReadOnlyDictionary<string, Rpcs3PlayRecord> Parse(IEnumerable<string> lines)
    {
        var minutes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var lastPlayed = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        string? section = null;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is ';' or '#') continue;
            if (line[0] == '[' && line[^1] == ']')
            {
                section = line[1..^1].Trim();
                continue;
            }
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var serial = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim();
            if (serial.Length == 0) continue;
            switch (section)
            {
                case "Playtime":
                    if (long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var ms))
                        minutes[serial] = (int)Math.Min(int.MaxValue, ms / 60_000);
                    break;
                case "LastPlayed":
                    if (DateTime.TryParseExact(value, "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeLocal, out var at))
                        lastPlayed[serial] = new DateTimeOffset(at);
                    break;
            }
        }

        var records = new Dictionary<string, Rpcs3PlayRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var serial in minutes.Keys.Concat(lastPlayed.Keys))
        {
            if (records.ContainsKey(serial)) continue;
            records[serial] = new Rpcs3PlayRecord(
                serial,
                minutes.GetValueOrDefault(serial),
                lastPlayed.TryGetValue(serial, out var at) ? at : null);
        }
        return records;
    }
}
