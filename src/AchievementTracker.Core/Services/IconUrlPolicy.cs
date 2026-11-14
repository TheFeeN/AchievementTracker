using System.Diagnostics.CodeAnalysis;

namespace AchievementTracker.Core.Services;

/// <summary>
/// Allow-list policy for externally supplied image locations (M-06). Icon URLs
/// arrive from platform APIs and the local cache as unrestricted strings; only
/// known service/CDN hosts may reach the controlled downloader and image decoder, every redirect
/// hop is revalidated, and every request is made over https. Anything else — other schemes
/// (file/UNC/data/pack), unknown hosts,
/// relative or malformed values — yields null and the UI shows a blank image
/// instead of fetching.
/// </summary>
/// <remarks>
/// Two legacy Xbox hosts present a certificate that does not match their own
/// hostname, so requesting them over https fails outright. Microsoft publishes a
/// TLS sibling for each, and those are used instead (see <see cref="TlsSiblings"/>).
/// This replaced M-06's original plaintext-http exception for
/// <c>image.xboxlive.com</c>: every allowed location now goes over https, with no
/// exceptions.
/// <para>
/// A second within-allow-list remap runs after validation: <see cref="SteamIconUrl"/> moves
/// Steam's retired app-icon path onto the one Valve populates for a new title. Both remaps
/// target fixed constants that are themselves allow-listed, so neither widens what may be
/// fetched.
/// </para>
/// </remarks>
public static class IconUrlPolicy
{
    private static readonly string[] ExactHosts =
    [
        "media.steampowered.com",
        "steamcdn-a.akamaihd.net",
        "media.steamcommunity.com",
        "store-images.s-microsoft.com",
        "store-images.microsoft.com",
        // 0.55.100: the old Xbox 360 marketplace's covers (Xbox360Art), https host only.
        "download-ssl.xbox.com",
    ];

    private static readonly string[] HostSuffixes =
    [
        ".steamstatic.com",
        ".xboxlive.com",
        ".playstation.net",
        ".playstation.com",
    ];

    /// <summary>
    /// Legacy Xbox hosts that serve a certificate for a different name, mapped to the
    /// TLS sibling Microsoft publishes for them. Both sides are already allow-listed by
    /// the <c>.xboxlive.com</c> suffix, so this remaps within the allow-list and never
    /// widens it. The targets are fixed constants, never derived from the input.
    /// </summary>
    /// <remarks>
    /// Verified live on 19 July 2026: both source hosts return
    /// RemoteCertificateNameMismatch over https and serve correctly over http, while
    /// each sibling returns 200 over https for the same path. Xbox 360 game tiles use
    /// <c>images-eds</c>; 360 achievement icons use <c>image</c>. Leaving the former
    /// unmapped blanked 145 of the owner's Xbox library tiles.
    /// </remarks>
    private static readonly (string From, string To)[] TlsSiblings =
    [
        ("images-eds.xboxlive.com", "images-eds-ssl.xboxlive.com"),
        ("image.xboxlive.com", "image-ssl.xboxlive.com"),
    ];

    /// <summary>
    /// Returns a display-safe absolute URI for a service image location, or
    /// null when the value is missing, malformed, or not an allowed host.
    /// Allowed locations are always returned over https, remapping the legacy
    /// Xbox hosts to their TLS siblings.
    /// </summary>
    [SuppressMessage("Design", "CA1054", Justification =
        "This method is the string-to-Uri validation boundary for untrusted service-supplied locations; accepting a Uri would bypass the validation it exists to perform.")]
    public static Uri? TryCreateDisplayUri(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return null;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return null;
        if (!IsAllowedHost(uri.Host)) return null;

        var host = MapTlsSibling(uri.Host);
        var validated = uri.Scheme == Uri.UriSchemeHttps
            && uri.IsDefaultPort
            && string.Equals(host, uri.Host, StringComparison.OrdinalIgnoreCase)
            ? uri
            : new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps, Host = host, Port = -1 }.Uri;

        // Steam's retired app-icon path is never populated for a brand-new title, so the
        // location the schema itself hands out 404s indefinitely (0.52.43). Remapping here —
        // the one boundary every image crosses — covers rows, tiles, the card and the toast,
        // and re-keys the disk cache, which keys on this returned URI.
        return SteamIconUrl.Modernize(validated);
    }

    private static string MapTlsSibling(string host)
    {
        foreach (var (from, to) in TlsSiblings)
        {
            if (string.Equals(host, from, StringComparison.OrdinalIgnoreCase)) return to;
        }

        return host;
    }

    private static bool IsAllowedHost(string host)
    {
        foreach (var exact in ExactHosts)
        {
            if (string.Equals(host, exact, StringComparison.OrdinalIgnoreCase)) return true;
        }

        foreach (var suffix in HostSuffixes)
        {
            if (host.Length > suffix.Length
                && host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
