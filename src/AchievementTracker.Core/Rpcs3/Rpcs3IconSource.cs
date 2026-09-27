using System.Text.RegularExpressions;

namespace AchievementTracker.Core.Rpcs3;

/// <summary>
/// RPCS3's icons are FILES, and every image in the app loads through
/// <see cref="Services.SafeImageDownloader"/>, whose whole job is to refuse anything that is not
/// an allow-listed service URL. This is the one local route through it (0.55.14), and it is
/// deliberately narrow: its own scheme, which no web service uses, and a path that must LOOK
/// like a trophy icon in a trophy set's folder. So even if a service ever returned this scheme
/// as an "icon URL", the most it could make the app open is a PNG named TROPnnn.PNG inside a
/// folder named like NPWR00501_00 under a folder named trophy, and hand it to the same bounded
/// decoder every downloaded image goes through.
/// </summary>
public static partial class Rpcs3IconSource
{
    public const string Scheme = "rpcs3-icon:";

    /// <summary>The value a row's icon binding carries for a local icon; null in, null out.</summary>
    public static string? ToUrl(string? filePath) =>
        string.IsNullOrWhiteSpace(filePath) ? null : Scheme + filePath;

    public static bool IsLocal(string? url) =>
        url is not null && url.StartsWith(Scheme, StringComparison.Ordinal);

    private static string? _allowedRoot;

    /// <summary>
    /// The configured profile's trophy folder, the only folder whose sets' icons may be read, or
    /// null (nothing may) while RPCS3 is not set up. Code review M9 (0.55.61, security): the name
    /// checks alone let <c>\\host\share\trophy\NPWR00000_00\TROP000.PNG</c> through, and opening a
    /// UNC path makes Windows connect to that server and offer the user's Windows credentials.
    /// </summary>
    public static string? AllowedRoot => Volatile.Read(ref _allowedRoot);

    /// <summary>Points <see cref="AllowedRoot"/> at the settings' RPCS3 profile; fail-soft.</summary>
    public static void Configure(Storage.AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        string? root = null;
        if (settings.Rpcs3Folder is { Length: > 0 } folder && Rpcs3Install.HistoryProfile(settings) is { } profile)
        {
            try
            {
                root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Rpcs3Install.TrophyRoot(folder, profile)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or ArgumentException or NotSupportedException)
            {
                root = null;
            }
        }
        Volatile.Write(ref _allowedRoot, root);
    }

    /// <summary>The icon's bytes, or null for anything that is not exactly a trophy icon.</summary>
    public static byte[]? TryRead(string? url, int maxBytes)
    {
        if (!IsLocal(url)) return null;
        var path = url![Scheme.Length..];
        try
        {
            if (!Path.IsPathFullyQualified(path)) return null;
            var full = Path.GetFullPath(path);
            if (!string.Equals(full, path, StringComparison.OrdinalIgnoreCase)) return null; // no "..", no tricks
            var setFolder = Path.GetDirectoryName(full);
            var trophyFolder = Path.GetDirectoryName(setFolder);
            if (setFolder is null || trophyFolder is null) return null;
            if (!IconFileName().IsMatch(Path.GetFileName(full))) return null;
            if (!SetFolderName().IsMatch(Path.GetFileName(setFolder))) return null;
            if (!string.Equals(Path.GetFileName(trophyFolder), "trophy", StringComparison.OrdinalIgnoreCase)) return null;
            // M9: and it is THE configured trophy folder, decided before anything is opened.
            if (AllowedRoot is not { } allowed
                || !string.Equals(Path.TrimEndingDirectorySeparator(trophyFolder), allowed, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            using var stream = new FileStream(
                full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length <= 0 || stream.Length > maxBytes) return null;
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return bytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            return null; // A missing icon is cosmetic.
        }
    }

    [GeneratedRegex(@"^(ICON0|TROP\d{3})\.PNG$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex IconFileName();

    [GeneratedRegex(@"^NP[A-Z]{2}\d{5}_\d{2}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SetFolderName();
}
