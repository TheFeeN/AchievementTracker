using System.Globalization;

namespace AchievementTracker.Core.Xbox;

/// <summary>
/// Box art for Xbox 360 titles (0.55.100, owner decision 14 November 2026: "Catalogue
/// covers"). Title history gives a 360 title only its old dashboard tile, a small square
/// picture on <c>images-eds.xboxlive.com</c>, not the game's cover. Microsoft's old 360
/// marketplace still serves each title's cover, keyless, at a path built from the title id;
/// <c>download-ssl.xbox.com</c> answers it over https (the plain host answers http only).
/// </summary>
/// <remarks>
/// Checked live on 14 November 2026: SmackDown vs. RAW 2009 (<c>54510826</c>) and Guitar
/// Hero III (<c>415607F7</c>) return their real covers. One known catalogue error: 2006 FIFA
/// World Cup (<c>454107E6</c>) returns the cover of FIFA 06: Road to FIFA World Cup, the same
/// image as that game's own id (<c>454107D7</c>), in both the 1033 and 2057 locales. The
/// owner accepted that. A cover that does not load falls back to the tile, so a title the
/// catalogue lacks shows exactly what it showed before.
/// </remarks>
public static class Xbox360Art
{
    public const string CatalogueHost = "download-ssl.xbox.com";

    private static readonly string[] LegacyTileHosts =
    [
        "images-eds.xboxlive.com",
        "images-eds-ssl.xboxlive.com",
    ];

    /// <summary>Whether a stored icon is the old 360 dashboard tile rather than store art.</summary>
    public static bool IsLegacyTile(string? iconUrl) =>
        Uri.TryCreate(iconUrl, UriKind.Absolute, out var uri)
        && LegacyTileHosts.Any(host => uri.Host.Equals(host, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether a title id has the Xbox 360 shape: its top two bytes are the publisher's two
    /// ASCII capital letters ("EA" for 0x4541, "TT" for 0x5454, "XA" for Arcade titles).
    /// Modern title ids are not built that way, so they never ask the 360 catalogue.
    /// </summary>
    public static bool IsXbox360TitleId(string? titleId, out uint id)
    {
        id = 0;
        if (!uint.TryParse(titleId, NumberStyles.None, CultureInfo.InvariantCulture, out id)) return false;
        var high = (char)(id >> 24);
        var next = (char)((id >> 16) & 0xFF);
        return high is >= 'A' and <= 'Z' && next is >= 'A' and <= 'Z';
    }

    /// <summary>The catalogue cover for a 360 title id, or null for any other id.</summary>
    public static string? CoverUrl(string? titleId) =>
        IsXbox360TitleId(titleId, out var id)
            ? string.Create(CultureInfo.InvariantCulture,
                $"https://{CatalogueHost}/content/images/66acd000-77fe-1000-9115-d802{id:x8}/1033/boxartlg.jpg")
            : null;

    /// <summary>
    /// The cover to show in place of a stored icon: only when that icon is the legacy tile and
    /// the title is a 360 title; otherwise null and the stored icon is shown as before.
    /// </summary>
    public static string? CoverFor(string? titleId, string? storedIconUrl) =>
        IsLegacyTile(storedIconUrl) ? CoverUrl(titleId) : null;
}
