using System.Diagnostics.CodeAnalysis;

namespace AchievementTracker.Core.Services;

/// <summary>
/// Allow-list policy for externally supplied image locations (M-06). Icon URLs
/// arrive from platform APIs and the local cache as unrestricted strings; only
/// known service/CDN hosts over https may reach an image decoder. The single
/// documented exception is <c>image.xboxlive.com</c> (legacy Xbox 360 tiles),
/// whose https certificate chain is broken and which therefore stays http and
/// is never treated as trusted content. Anything else — other schemes
/// (file/UNC/data/pack), unknown hosts, relative or malformed values — yields
/// null and the UI shows a blank image instead of fetching.
/// </summary>
public static class IconUrlPolicy
{
    private static readonly string[] ExactHosts =
    [
        "media.steampowered.com",
        "steamcdn-a.akamaihd.net",
        "media.steamcommunity.com",
        "store-images.s-microsoft.com",
        "store-images.microsoft.com",
    ];

    private static readonly string[] HostSuffixes =
    [
        ".steamstatic.com",
        ".xboxlive.com",
        ".playstation.net",
        ".playstation.com",
    ];

    /// <summary>Exactly this host keeps http (broken https chain, 360 tiles).</summary>
    private const string LegacyHttpHost = "image.xboxlive.com";

    /// <summary>
    /// Returns a display-safe absolute URI for a service image location, or
    /// null when the value is missing, malformed, or not an allowed host.
    /// Allowed http locations are upgraded to https except the documented
    /// legacy Xbox 360 tile host.
    /// </summary>
    [SuppressMessage("Design", "CA1054", Justification =
        "This method is the string-to-Uri validation boundary for untrusted service-supplied locations; accepting a Uri would bypass the validation it exists to perform.")]
    public static Uri? TryCreateDisplayUri(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return null;
        if (!IsAllowedHost(uri.Host)) return null;

        if (uri.Scheme == Uri.UriSchemeHttp
            && !string.Equals(uri.Host, LegacyHttpHost, StringComparison.OrdinalIgnoreCase))
        {
            var upgraded = new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps, Port = -1 };
            return upgraded.Uri;
        }

        return uri;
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
