using System.Text;

namespace AchievementTracker.Core.Steam;

/// <summary>A locally-achieved achievement read from Steam's binary stat store.</summary>
public sealed record UserGameStatsUnlock(string ApiName, DateTimeOffset? UnlockedAt);

/// <summary>
/// Reads Steam's per-game binary stat stores
/// (appcache\stats\UserGameStats_&lt;account&gt;_&lt;app&gt;.bin) and their companion schemas
/// (UserGameStatsSchema_&lt;app&gt;.bin). The client writes the stats file the moment an
/// unlock is stored locally — even while its own stat uploads are rate-limited and the
/// librarycache JSON lags by minutes (owner-diagnosed 22 July 2026, Idle Slayer) — which
/// makes it the fastest local unlock signal available. Both files are undocumented Valve
/// binary KeyValues, so every reader here fails soft: any structural surprise yields
/// "no data" and callers fall back to the librarycache + Web API behaviour unchanged.
/// </summary>
public static class UserGameStatsFiles
{
    // Valve binary KeyValues type bytes. Only Object/String/Int32 appear in the files
    // observed; the rest are consumed so a format drift skips values instead of
    // misreading the stream, and a genuinely unknown byte aborts the whole parse.
    private const byte KvObject = 0x00;
    private const byte KvString = 0x01;
    private const byte KvInt32 = 0x02;
    private const byte KvFloat32 = 0x03;
    private const byte KvPointer = 0x04;
    private const byte KvWideString = 0x05;
    private const byte KvColor = 0x06;
    private const byte KvUInt64 = 0x07;
    private const byte KvEnd = 0x08;
    private const byte KvInt64 = 0x0A;
    private const byte KvEndAlt = 0x0B;

    /// <summary>
    /// Maps (stat id, bit index) to the achievement API name from a schema file
    /// (stats → &lt;statId&gt; → bits → &lt;bit&gt; → name). Empty when the file is missing
    /// or unreadable — the caller then has nothing to match, the intended fail-soft.
    /// </summary>
    public static IReadOnlyDictionary<(string StatId, int Bit), string> ReadSchemaAchievementMap(
        string schemaPath)
    {
        var map = new Dictionary<(string, int), string>();
        var roots = ParseFile(schemaPath);
        if (roots is null) return map;
        foreach (var appNode in roots)
        {
            if (appNode.Child("stats")?.Children is not { } stats) continue;
            foreach (var stat in stats)
            {
                if (stat.Child("bits")?.Children is not { } bits) continue;
                foreach (var bit in bits)
                {
                    if (!int.TryParse(bit.Key, out var index) || index is < 0 or > 31) continue;
                    if (bit.Child("name")?.Str is { Length: > 0 } name)
                        map[(stat.Key, index)] = name;
                }
            }
        }
        return map;
    }

    /// <summary>
    /// Reads the achieved achievements from a stats file using a schema map. Achieved
    /// means the stat's "data" bitfield has the bit set (or a positive sibling
    /// "AchievementTimes" entry exists, which also supplies the real unlock time).
    /// Empty on any failure — Steam may be mid-write, or the format may have changed.
    /// </summary>
    public static IReadOnlyList<UserGameStatsUnlock> ReadAchievedAchievements(
        string statsPath, IReadOnlyDictionary<(string StatId, int Bit), string> schemaMap)
    {
        if (schemaMap.Count == 0) return [];
        var roots = ParseFile(statsPath);
        if (roots is null) return [];
        var results = new List<UserGameStatsUnlock>();
        foreach (var root in roots) // the single "cache" object; tolerate variations
        {
            if (root.Children is not { } statNodes) continue;
            foreach (var stat in statNodes)
            {
                if (stat.Children is null) continue;
                var data = stat.Child("data")?.Int ?? 0;
                var times = stat.Child("AchievementTimes");
                for (var bit = 0; bit < 32; bit++)
                {
                    if (!schemaMap.TryGetValue((stat.Key, bit), out var apiName)) continue;
                    var time = times?.Child(bit.ToString())?.Int;
                    if ((data & (1 << bit)) == 0 && time is not > 0) continue;
                    results.Add(new UserGameStatsUnlock(
                        apiName,
                        // Stored as int32; unsigned cast keeps post-2038 times valid.
                        time is > 0 ? DateTimeOffset.FromUnixTimeSeconds((uint)time.Value) : null));
                }
            }
        }
        return results;
    }

    private sealed class KvNode
    {
        public required string Key { get; init; }
        public string? Str { get; init; }
        public int? Int { get; init; }
        public List<KvNode>? Children { get; init; }

        public KvNode? Child(string key) =>
            Children?.Find(c => string.Equals(c.Key, key, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Deepest object nesting read before a file is treated as unreadable (M17).</summary>
    internal const int MaxDepth = 64;

    private static List<KvNode>? ParseFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            var bytes = buffer.ToArray();
            var pos = 0;
            return ReadChildren(bytes, ref pos, topLevel: true, depth: 0);
        }
        catch (Exception)
        {
            return null;
        }
    }

    // Reads sibling nodes until an end byte (inside an object) or end-of-data (top
    // level). Returns null on any structural surprise — the format is undocumented,
    // so a partial mis-parse must never masquerade as data.
    private static List<KvNode>? ReadChildren(byte[] bytes, ref int pos, bool topLevel, int depth)
    {
        var children = new List<KvNode>();
        while (true)
        {
            if (pos >= bytes.Length)
                return topLevel ? children : null; // an object must close explicitly
            var type = bytes[pos++];
            if (type is KvEnd or KvEndAlt)
            {
                if (topLevel) continue; // trailing close markers after the root object
                return children;
            }
            if (ReadCString(bytes, ref pos) is not { } key) return null;
            switch (type)
            {
                case KvObject:
                    // Code review M17: two zero bytes open one level, so a zero-filled or corrupt
                    // file recursed until the stack overflowed, which no catch can stop and which
                    // killed the app each time that game started. Real files nest a handful deep.
                    if (depth >= MaxDepth) return null;
                    if (ReadChildren(bytes, ref pos, topLevel: false, depth + 1) is not { } nested) return null;
                    children.Add(new KvNode { Key = key, Children = nested });
                    break;
                case KvString:
                    if (ReadCString(bytes, ref pos) is not { } str) return null;
                    children.Add(new KvNode { Key = key, Str = str });
                    break;
                case KvInt32:
                case KvFloat32:
                case KvPointer:
                case KvColor:
                    if (pos + 4 > bytes.Length) return null;
                    var value = BitConverter.ToInt32(bytes, pos);
                    pos += 4;
                    children.Add(new KvNode { Key = key, Int = type == KvInt32 ? value : null });
                    break;
                case KvUInt64:
                case KvInt64:
                    if (pos + 8 > bytes.Length) return null;
                    pos += 8;
                    children.Add(new KvNode { Key = key });
                    break;
                case KvWideString:
                    // UTF-16, double-nul terminated; consumed but never needed.
                    var end = pos;
                    while (end + 1 < bytes.Length && !(bytes[end] == 0 && bytes[end + 1] == 0)) end += 2;
                    if (end + 1 >= bytes.Length) return null;
                    pos = end + 2;
                    children.Add(new KvNode { Key = key });
                    break;
                default:
                    return null; // unknown type byte: bail out rather than misread
            }
        }
    }

    private static string? ReadCString(byte[] bytes, ref int pos)
    {
        var end = Array.IndexOf(bytes, (byte)0, pos);
        if (end < 0) return null;
        var s = Encoding.UTF8.GetString(bytes, pos, end - pos);
        pos = end + 1;
        return s;
    }
}
