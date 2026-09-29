using System.Text;
using System.Text.RegularExpressions;

namespace AchievementTracker.Core.Rpcs3;

/// <summary>A trophy set tied to the disc that uses it: the link nothing on disk records.</summary>
public sealed record Rpcs3GameLink(string NpCommId, string Serial, string GameName);

/// <summary>The game RPCS3 is running right now, from its window title.</summary>
public sealed record Rpcs3Presence(string GameName, string Serial);

/// <summary>
/// Learns which game a trophy set belongs to (0.55.16). Name, artwork and play time are keyed
/// by disc serial (BLES00150), trophies by NpCommunicationId (NPWR00501_00), and NOTHING on
/// disk joins the two. RPCS3's log does, in passing, in the order things happen:
/// <code>
/// SYS: Title: X-Men Origins: Wolverine
/// SYS: Serial: BLES00150
/// … sceNpTrophy: sceNpTrophyCreateContext(): commId = { data='NPWR00501', term='' (0x0), num=0, dummy=0 }
/// </code>
/// So a commId belongs to the most recent Title + Serial ABOVE it. One log can hold several
/// games (the owner's, 21 September 2026: Killzone 2 then Wolverine in one RPCS3 run, the second
/// booted thirteen minutes in), which is why this is read in order rather than searched. The
/// trophy line appears when the GAME starts its trophy system, after RPCS3's compile step: 15 s
/// after boot on his warm cache, many minutes on a first boot. Never wait a fixed time for it.
/// </summary>
public sealed partial class Rpcs3LogLinkParser
{
    private string? _title;
    private string? _serial;

    /// <summary>Forgets the game in progress: RPCS3 restarted and the log began again.</summary>
    public void Reset()
    {
        _title = null;
        _serial = null;
    }

    /// <summary>One log line in; a link out when that line completes one.</summary>
    public Rpcs3GameLink? Feed(string line)
    {
        // Two cheap tests keep the regexes off the other quarter of a million lines.
        if (line.Contains("SYS: ", StringComparison.Ordinal))
        {
            if (TitleLine().Match(line) is { Success: true } title) _title = title.Groups[1].Value.Trim();
            else if (SerialLine().Match(line) is { Success: true } serial) _serial = serial.Groups[1].Value;
            return null;
        }
        if (!line.Contains("sceNpTrophyCreateContext(): commId", StringComparison.Ordinal)) return null;
        if (CommIdLine().Match(line) is not { Success: true } comm) return null;
        if (_serial is null || string.IsNullOrWhiteSpace(_title)) return null;
        var number = int.Parse(comm.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
        var folder = FormattableString.Invariant($"{comm.Groups[1].Value}_{number:00}");
        return new Rpcs3GameLink(folder, _serial, _title);
    }

    /// <summary>
    /// "FPS: 26.70 | Vulkan | 0.0.42-20028 | X-Men Origins: Wolverine [BLES00150]". The format is
    /// the user's to edit (config.yml "Window Title Format"), so only its tail is trusted: a
    /// name, then a serial in square brackets at the very end. Idle RPCS3 has no such tail.
    /// </summary>
    public static Rpcs3Presence? ParseWindowTitle(string? windowTitle)
    {
        if (string.IsNullOrWhiteSpace(windowTitle)) return null;
        var match = WindowTitleTail().Match(windowTitle);
        if (!match.Success) return null;
        var name = match.Groups[1].Value.Trim();
        return name.Length == 0 ? null : new Rpcs3Presence(name, match.Groups[2].Value);
    }

    [GeneratedRegex(@"SYS: Title: (.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex TitleLine();

    [GeneratedRegex(@"SYS: Serial: ([A-Z]{4}\d{5})\b", RegexOptions.CultureInvariant)]
    private static partial Regex SerialLine();

    [GeneratedRegex(@"commId = \{ data='([A-Z]{4}\d{5})'.*?\bnum=(\d{1,2})\b", RegexOptions.CultureInvariant)]
    private static partial Regex CommIdLine();

    [GeneratedRegex(@"(?:^|\|)\s*([^|\[\]]+?)\s*\[([A-Z]{4}\d{5})\]\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex WindowTitleTail();
}

/// <summary>
/// Follows <c>log\RPCS3.log</c> from where it last stopped. RPCS3 truncates the log at every
/// start, so a file shorter than the remembered position means "begin again". The first read
/// takes the whole file (his was 30 MB an hour in), which is why this runs on a worker and
/// reads in blocks; after that each read is only what was appended. Only whole lines are
/// consumed, so a line RPCS3 is halfway through writing is picked up complete next time.
/// </summary>
public sealed class Rpcs3LogFollower(string installFolder)
{
    private const int BlockSize = 1 << 20;

    private readonly string _logPath = Path.Combine(installFolder, "log", "RPCS3.log");
    private readonly Rpcs3LogLinkParser _parser = new();
    private long _position;

    // Code review PSR-04 (29 September 2026): the first bytes of the log as last read. RPCS3
    // writes a header at every start that carries the run's own "Current Time:" line, so a
    // changed header is a new run even when the new log has already outgrown the old position
    // (a quick boot, or a poll delayed by sleep); "the file got shorter" alone missed that and
    // read the new run from the middle, linking its trophy set to the previous game.
    private const int HeaderBytes = 512;
    private byte[] _header = [];

    /// <summary>Every link completed by the lines appended since the last call. Never throws for a missing or busy log.</summary>
    public IReadOnlyList<Rpcs3GameLink> ReadNewLinks()
    {
        var links = new List<Rpcs3GameLink>();
        try
        {
            if (!File.Exists(_logPath)) return links;
            using var stream = new FileStream(
                _logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var header = new byte[(int)Math.Min(HeaderBytes, stream.Length)];
            stream.ReadExactly(header);
            var sameRun = header.AsSpan(0, Math.Min(header.Length, _header.Length))
                .SequenceEqual(_header.AsSpan(0, Math.Min(header.Length, _header.Length)));
            if (header.Length > _header.Length || !sameRun) _header = header;
            if (stream.Length < _position || !sameRun)
            {
                _position = 0;
                _parser.Reset();
            }
            // Code review PSR-02 (29 September 2026): this runs every 5 s while RPCS3 is set up,
            // running or not, and allocated a fresh 1 MB (Large Object Heap) block each time
            // before finding nothing new. Nothing appended: nothing to allocate. The block itself
            // is borrowed from the shared pool.
            if (stream.Length == _position) return links;
            stream.Seek(_position, SeekOrigin.Begin);

            var block = System.Buffers.ArrayPool<byte>.Shared.Rent(BlockSize);
            try
            {
                var carry = new MemoryStream();
                int read;
                while ((read = stream.Read(block, 0, BlockSize)) > 0)
                {
                    var start = 0;
                    for (var i = 0; i < read; i++)
                    {
                        if (block[i] != (byte)'\n') continue;
                        carry.Write(block, start, i - start);
                        var line = Encoding.UTF8.GetString(carry.GetBuffer(), 0, (int)carry.Length).TrimEnd('\r');
                        carry.SetLength(0);
                        start = i + 1;
                        if (_parser.Feed(line) is { } link) links.Add(link);
                    }
                    carry.Write(block, start, read - start);
                }
                // What is left in carry is an unfinished line: leave it for next time.
                _position = stream.Position - carry.Length;
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(block);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Busy or gone: the next read picks up from the same position.
        }
        return links;
    }
}
