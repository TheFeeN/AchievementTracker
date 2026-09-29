using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;

namespace AchievementTracker.Core.Rpcs3;

/// <summary>A game RPCS3 knows about: its disc serial and the best name on disk for it.</summary>
public sealed record Rpcs3InstalledGame(string Serial, string Name)
{
    /// <summary>The combo face (the 0.52.76 lesson: a bound record must not print as a record).</summary>
    public override string ToString() => $"{Serial} · {Name}";
}

/// <summary>
/// What the manual link dialog is asked with (0.55.25): the set, the discs RPCS3 lists, and the
/// current link when the set already has one.
/// </summary>
public sealed record Rpcs3LinkPrompt(
    string SetTitle,
    string NpCommId,
    IReadOnlyList<Rpcs3InstalledGame> Games,
    string? CurrentSerial,
    string? CurrentName);

/// <summary>
/// The games RPCS3 lists, for the manual link (0.55.25; owner pick A of three mocks, 23 September
/// 2026). Nothing on disk joins a trophy set to its disc, so the manual route offers the discs
/// RPCS3 itself knows: <c>config\games.yml</c> (one <c>SERIAL: path</c> line per ISO) and the game
/// data folders under <c>dev_hdd0\game\&lt;serial&gt;</c>. The name comes from the data folder's
/// <c>PARAM.SFO</c> TITLE when there is one (RPCS3's own game list shows that), else from the ISO's
/// file name with its region and language tags stripped. Every read is fail-soft: a folder that
/// cannot be read right now lists nothing rather than throwing into the dialog.
/// </summary>
public static partial class Rpcs3InstalledGames
{
    /// <summary>Every game RPCS3 lists, by name; empty when the folder is not an install or lists none.</summary>
    public static IReadOnlyList<Rpcs3InstalledGame> List(string? installFolder)
    {
        if (!Rpcs3Install.IsInstallFolder(installFolder)) return [];
        var byId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var yml = Path.Combine(installFolder!, "config", "games.yml");
            if (File.Exists(yml))
                foreach (var (serial, path) in ParseGamesYml(File.ReadLines(yml)))
                    byId[serial] = IsoDisplayName(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The list is a convenience; the serial box in the dialog still works without it.
        }

        try
        {
            var gameData = Path.Combine(Rpcs3Install.DevHdd0(installFolder!), "game");
            if (Directory.Exists(gameData))
            {
                foreach (var folder in Directory.EnumerateDirectories(gameData))
                {
                    var serial = Path.GetFileName(folder);
                    if (!SerialShape().IsMatch(serial)) continue;
                    var title = ReadParamSfoTitle(Path.Combine(folder, "PARAM.SFO"));
                    if (title is { Length: > 0 }) byId[serial] = title;
                    else byId.TryAdd(serial, serial);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return byId
            .Select(pair => new Rpcs3InstalledGame(pair.Key.ToUpperInvariant(), pair.Value))
            .OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(g => g.Serial, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Pure: the <c>SERIAL: path</c> lines of games.yml. Paths may be quoted (RPCS3 quotes a path
    /// holding <c>&amp;</c>); comments, blank lines and indented lines are skipped.
    /// </summary>
    public static IReadOnlyList<(string Serial, string Path)> ParseGamesYml(IEnumerable<string> lines)
    {
        var results = new List<(string, string)>();
        foreach (var raw in lines)
        {
            if (raw.Length == 0 || char.IsWhiteSpace(raw[0]) || raw[0] == '#') continue;
            var colon = raw.IndexOf(": ", StringComparison.Ordinal);
            if (colon <= 0) continue;
            var serial = raw[..colon].Trim();
            if (!SerialShape().IsMatch(serial)) continue;
            var path = raw[(colon + 2)..].Trim();
            if (path.Length >= 2 && path[0] == '"' && path[^1] == '"') path = path[1..^1];
            if (path.Length == 0) continue;
            results.Add((serial.ToUpperInvariant(), path));
        }
        return results;
    }

    /// <summary>
    /// Pure: a readable name from an ISO path. "X-Men Origins - Wolverine - Uncaged Edition
    /// (Europe) (En,Fr,Es,It).dec.iso" becomes "X-Men Origins - Wolverine - Uncaged Edition":
    /// the extension, a ".dec" decrypted marker, and every bracketed tag go; nothing is guessed.
    /// </summary>
    public static string IsoDisplayName(string path)
    {
        var name = Path.GetFileName(path.Replace('\\', '/'));
        var dot = name.LastIndexOf('.');
        if (dot > 0) name = name[..dot];
        if (name.EndsWith(".dec", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        name = BracketedTag().Replace(name, " ");
        name = Regex.Replace(name, @"\s{2,}", " ").Trim().TrimEnd('-', ' ');
        return name.Length > 0 ? name : Path.GetFileName(path);
    }

    /// <summary>The TITLE of a PARAM.SFO, or null when the file is absent or not one.</summary>
    public static string? ReadParamSfoTitle(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var info = new FileInfo(path);
            if (info.Length > 1024 * 1024) return null;
            return ParamSfoTitle(File.ReadAllBytes(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Pure: PARAM.SFO's TITLE. The format is small and fixed: a 20-byte header ("\0PSF", version,
    /// key table offset, data table offset, entry count) then 16-byte index entries (key offset,
    /// format, length, max length, data offset); a UTF-8 entry is format 0x0204. Anything that
    /// does not fit returns null rather than a fragment.
    /// </summary>
    public static string? ParamSfoTitle(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 20 || bytes[0] != 0x00 || bytes[1] != (byte)'P' || bytes[2] != (byte)'S' || bytes[3] != (byte)'F')
            return null;
        var keyTable = BinaryPrimitives.ReadUInt32LittleEndian(bytes[8..]);
        var dataTable = BinaryPrimitives.ReadUInt32LittleEndian(bytes[12..]);
        var count = BinaryPrimitives.ReadUInt32LittleEndian(bytes[16..]);
        if (count > 512 || keyTable > bytes.Length || dataTable > bytes.Length) return null;
        for (var i = 0; i < count; i++)
        {
            var entry = 20 + i * 16;
            if (entry + 16 > bytes.Length) return null;
            var keyOffset = BinaryPrimitives.ReadUInt16LittleEndian(bytes[entry..]);
            var format = BinaryPrimitives.ReadUInt16LittleEndian(bytes[(entry + 2)..]);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(entry + 4)..]);
            var dataOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(entry + 12)..]);
            // Code review PSR-08 (29 September 2026): the offsets are 32-bit unsigned file fields,
            // so every sum is taken in 64 bits. In uint arithmetic a crafted dataOffset/length
            // wrapped past the bounds test and Slice got negative arguments: an exception that
            // closed the app from "Link to a game".
            var keyStart = (long)keyTable + keyOffset;
            if (keyStart >= bytes.Length) return null;
            var keyEnd = bytes[(int)keyStart..].IndexOf((byte)0);
            if (keyEnd < 0) return null;
            var key = Encoding.ASCII.GetString(bytes.Slice((int)keyStart, keyEnd));
            if (key != "TITLE") continue;
            if (format != 0x0204) return null;
            var dataStart = (long)dataTable + dataOffset;
            if (dataStart + length > bytes.Length) return null;
            var value = Encoding.UTF8.GetString(bytes.Slice((int)dataStart, (int)length)).TrimEnd('\0').Trim();
            return value.Length > 0 ? value : null;
        }
        return null;
    }

    [GeneratedRegex(@"^[A-Z]{4}\d{5}$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex SerialShape();

    [GeneratedRegex(@"\s*[\(\[][^\)\]]*[\)\]]", RegexOptions.CultureInvariant)]
    private static partial Regex BracketedTag();
}
