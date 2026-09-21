using System.Buffers.Binary;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace AchievementTracker.Core.Rpcs3;

/// <summary>
/// Reads RPCS3's trophy files, read-only (0.55.12; owner request 21 September 2026). Every
/// format fact here was verified against the owner's own install that day and is recorded in
/// <c>docs/RPCS3-RESEARCH.md</c>. The parsers take bytes, so a check can drive them without an
/// emulator, and nothing here ever writes, locks or lists anything but a trophy folder.
/// </summary>
public static class Rpcs3TrophyReader
{
    public const string ConfFileName = "TROPCONF.SFM";
    public const string UserFileName = "TROPUSR.DAT";

    private const uint UserMagic = 0x818F54AD;
    private const int UserHeaderSize = 48;
    private const int TableHeaderSize = 32;
    private const int EntryHeaderSize = 16;
    private const int MaxTables = 16;
    private const uint StateTableType = 6;

    /// <summary>
    /// The PlayStation 3 shipped in November 2006; an unlock stamped before that is a zeroed
    /// or junk value, not a date.
    /// </summary>
    private static readonly DateTime EarliestUnlockUtc = new(2006, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Every installed set under one profile's trophy root. Folders starting with an underscore
    /// (<c>_TROPSYS_</c>, the index, and <c>_BU_*</c>, RPCS3's backups of a previous version) are
    /// not sets. A folder that cannot be read is reported, never thrown: a set RPCS3 is halfway
    /// through installing must not cost the other games their scan.
    /// </summary>
    public static Rpcs3ScanResult Scan(string trophyRoot)
    {
        var sets = new List<Rpcs3TrophySet>();
        var skipped = new List<Rpcs3SkippedSet>();
        if (!Directory.Exists(trophyRoot)) return new Rpcs3ScanResult(sets, skipped);

        foreach (var folder in Directory.EnumerateDirectories(trophyRoot).Order(StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(folder);
            if (name.StartsWith('_')) continue;
            try
            {
                if (ReadSet(folder) is { } set) sets.Add(set);
                else skipped.Add(new Rpcs3SkippedSet(name, $"no {ConfFileName}"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or InvalidDataException or XmlException or FormatException)
            {
                skipped.Add(new Rpcs3SkippedSet(name, ex.Message));
            }
        }
        return new Rpcs3ScanResult(sets, skipped);
    }

    /// <summary>
    /// One set's folder, or null when it holds no TROPCONF.SFM. A missing TROPUSR.DAT is a set
    /// with nothing earned: the definitions are still worth showing.
    /// </summary>
    public static Rpcs3TrophySet? ReadSet(string setFolder)
    {
        var confPath = Path.Combine(setFolder, ConfFileName);
        if (!File.Exists(confPath)) return null;
        var conf = ParseConf(ReadShared(confPath));

        var userPath = Path.Combine(setFolder, UserFileName);
        IReadOnlyDictionary<int, Rpcs3TrophyState> states = new Dictionary<int, Rpcs3TrophyState>();
        DateTimeOffset? lastUpdated = null;
        if (File.Exists(userPath))
        {
            states = ParseUser(ReadShared(userPath));
            lastUpdated = new DateTimeOffset(File.GetLastWriteTimeUtc(userPath), TimeSpan.Zero);
        }

        return new Rpcs3TrophySet(
            Path.GetFileName(setFolder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
            conf.TitleName, conf.TitleDetail, conf.SetVersion, setFolder,
            conf.Defs, conf.Groups, states, lastUpdated);
    }

    /// <summary>What TROPCONF.SFM carries. The set's key is its folder name, not anything in here.</summary>
    public sealed record ConfContents(
        string TitleName,
        string TitleDetail,
        string SetVersion,
        IReadOnlyList<Rpcs3TrophyDef> Defs,
        IReadOnlyList<Rpcs3TrophyGroup> Groups);

    /// <summary>
    /// TROPCONF.SFM is XML behind a binary header (and sometimes ahead of trailing padding), so
    /// the <c>trophyconf</c> element is located and cut out before parsing. Trophies come back
    /// in the file's own order, which is the order the game lists them in.
    /// </summary>
    public static ConfContents ParseConf(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var start = IndexOf(bytes, "<trophyconf"u8);
        if (start < 0) throw new InvalidDataException($"{ConfFileName} holds no <trophyconf> element.");
        var endTag = "</trophyconf>"u8;
        var end = LastIndexOf(bytes, endTag);
        if (end < start) throw new InvalidDataException($"{ConfFileName} holds no closing </trophyconf>.");
        var xml = Encoding.UTF8.GetString(bytes, start, end + endTag.Length - start);

        using var text = new StringReader(xml);
        using var reader = XmlReader.Create(text, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
        });
        var root = XDocument.Load(reader).Root
            ?? throw new InvalidDataException($"{ConfFileName} holds an empty <trophyconf>.");

        var groups = root.Elements("group")
            .Select(g => new Rpcs3TrophyGroup((string?)g.Attribute("id") ?? "", ((string?)g.Element("name") ?? "").Trim()))
            .Where(g => g.GroupId.Length > 0)
            .ToList();
        var trophies = root.Elements("trophy").ToList();
        // A set with no gid anywhere is flat, and says so with null. Once any trophy carries
        // one, the rest are the base game.
        var grouped = trophies.Any(t => t.Attribute("gid") is not null);
        var defs = new List<Rpcs3TrophyDef>(trophies.Count);
        foreach (var trophy in trophies)
        {
            if (!int.TryParse((string?)trophy.Attribute("id"), System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var id))
                continue;
            defs.Add(new Rpcs3TrophyDef(
                id,
                TypeName((string?)trophy.Attribute("ttype")),
                ((string?)trophy.Element("name") ?? "").Trim(),
                ((string?)trophy.Element("detail") ?? "").Trim(),
                string.Equals((string?)trophy.Attribute("hidden"), "yes", StringComparison.OrdinalIgnoreCase),
                grouped ? (string?)trophy.Attribute("gid") ?? "default" : null));
        }

        return new ConfContents(
            ((string?)root.Element("title-name") ?? "").Trim(),
            ((string?)root.Element("title-detail") ?? "").Trim(),
            ((string?)root.Element("trophyset-version") ?? "").Trim(),
            defs, groups);
    }

    /// <summary>
    /// TROPUSR.DAT as RPCS3 writes it: plain big-endian structs (RPCS3's <c>Loader/TROPUSR.h</c>).
    /// A 48-byte header (magic, u32, table count, u32, 32 reserved), then one 32-byte header per
    /// table (type, entry size, u32, entry count, u64 offset, u64 reserved). Each entry is a
    /// 16-byte entry header followed by <c>entry size</c> bytes of contents, so the stride is
    /// entry size + 16. Only the type 6 table is state: trophy id, state (non-zero = earned),
    /// two u32, then two timestamps. Every offset is checked; a truncated file yields what it
    /// holds and never throws past the magic.
    /// </summary>
    public static IReadOnlyDictionary<int, Rpcs3TrophyState> ParseUser(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length < UserHeaderSize)
            throw new InvalidDataException($"{UserFileName} is too short to hold its header.");
        var magic = ReadU32(data, 0);
        if (magic != UserMagic)
            throw new InvalidDataException(FormattableString.Invariant($"{UserFileName} has magic 0x{magic:X8}, not 0x{UserMagic:X8}."));

        var states = new Dictionary<int, Rpcs3TrophyState>();
        var tableCount = (int)Math.Min(ReadU32(data, 8), MaxTables);
        for (var table = 0; table < tableCount; table++)
        {
            var header = UserHeaderSize + table * TableHeaderSize;
            if (header + TableHeaderSize > data.Length) break;
            if (ReadU32(data, header) != StateTableType) continue;

            long entrySize = ReadU32(data, header + 4);
            long entryCount = ReadU32(data, header + 12);
            var offset = ReadU64(data, header + 16);
            var stride = entrySize + EntryHeaderSize;
            // The contents this reads are 32 bytes: id, state, two u32, two u64.
            if (entrySize < 32 || offset > (ulong)data.Length) continue;

            for (long entry = 0; entry < entryCount; entry++)
            {
                var position = (long)offset + entry * stride;
                if (position + stride > data.Length) break;
                var contents = (int)position + EntryHeaderSize;
                var trophyId = (int)ReadU32(data, contents);
                var earned = ReadU32(data, contents + 4) != 0;
                var first = ReadU64(data, contents + 16);
                var second = ReadU64(data, contents + 24);
                states[trophyId] = new Rpcs3TrophyState(
                    trophyId, earned, earned ? FromCellRtcTick(first != 0 ? first : second) : null);
            }
        }
        return states;
    }

    /// <summary>
    /// <b>The timestamp is a CellRtcTick: MICROSECONDS SINCE 0001-01-01 UTC, not since the Unix
    /// epoch.</b> Proven on the owner's file, 21 September 2026: 63925529818909904 is Sunday
    /// 20 September 2026 19:36:58 UTC, matching the file's own write time to the second; read as
    /// Unix microseconds it is the year 3995, which is how the reader this work started from
    /// silently lost every unlock date to its own year guard. A .NET tick is 100 ns from the
    /// same origin, so the conversion is a multiplication by ten.
    /// </summary>
    public static DateTimeOffset? FromCellRtcTick(ulong microseconds)
    {
        if (microseconds == 0 || microseconds > (ulong)DateTime.MaxValue.Ticks / 10) return null;
        var utc = new DateTime((long)microseconds * 10, DateTimeKind.Utc);
        return utc < EarliestUnlockUtc ? null : new DateTimeOffset(utc, TimeSpan.Zero);
    }

    private static string TypeName(string? ttype) => ttype switch
    {
        "P" => "platinum",
        "G" => "gold",
        "S" => "silver",
        _ => "bronze",
    };

    /// <summary>RPCS3 may hold these files open while a game runs; never ask for more than read.</summary>
    private static byte[] ReadShared(string path)
    {
        using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static int IndexOf(byte[] haystack, ReadOnlySpan<byte> needle) => haystack.AsSpan().IndexOf(needle);

    private static int LastIndexOf(byte[] haystack, ReadOnlySpan<byte> needle) => haystack.AsSpan().LastIndexOf(needle);

    private static uint ReadU32(byte[] data, int offset) =>
        BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4));

    private static ulong ReadU64(byte[] data, int offset) =>
        BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(offset, 8));
}
