namespace AchievementTracker.Core.Services;

/// <summary>
/// Rewrites Steam's legacy icon locations onto the <c>community_assets</c> path Valve
/// actually populates for a new app (0.52.43).
/// </summary>
/// <remarks>
/// <para>
/// Steam serves the same icon asset from two paths. The schema API (<c>GetSchemaForGame</c>)
/// and the game-tile URL built from <c>img_icon_url</c> both hand out the legacy form —
/// <c>{host}/steamcommunity/public/images/apps/{appId}/{hash}.jpg</c> — while the store and
/// community pages serve <c>/community_assets/images/apps/{appId}/{hash}.jpg</c>. The hash is
/// identical; only the location differs.
/// </para>
/// <para>
/// <b>For a brand-new app the legacy path is not populated, and the delay is unbounded.</b>
/// Measured 10 August 2026 against the owner's live library — one colour icon per game across
/// all 81 Steam games holding achievements, both forms, HEAD: <c>community_assets</c> answered
/// 200 on <b>81/81</b>; the legacy form answered 200 on 80/81, the sole failure being ReStory
/// (appid 3812600), still 404 some twenty-one hours after the title appeared while Steam's own
/// community page served all 50 icons. Where both answered, Content-Length matched on
/// <b>80/80</b> — the same bytes from two paths.
/// </para>
/// <para>
/// This is why the earlier "~1.5 h schema lag" model was wrong: Valve does eventually populate
/// the legacy path (The Division Resurgence healed itself that way, which is what produced the
/// model), but nothing bounds when. <c>0.52.42</c>'s adopt-late cannot help, because these icon
/// fields are not EMPTY — they are populated and dead — so neither <c>AdoptArt</c> nor the
/// colour-icon probe will ever look at them. That is why this is a rewrite and not another
/// adopt-late trigger.
/// </para>
/// <para>
/// Applied inside <see cref="IconUrlPolicy.TryCreateDisplayUri"/>, the single boundary every
/// image passes through, so achievement rows, game tiles, the recap card and the unlock toast
/// are covered by one change, and the icon disk cache — keyed on the validated URI — re-keys
/// itself. <b>Nothing stored changes:</b> the cache keeps whatever Valve sent, so backing this
/// out is deleting one call.
/// </para>
/// </remarks>
public static class SteamIconUrl
{
    /// <summary>The host Steam's own community pages serve these assets from.</summary>
    /// <remarks>
    /// Already allow-listed by <see cref="IconUrlPolicy"/>'s <c>.steamstatic.com</c> suffix, so
    /// this remaps WITHIN the allow-list and never widens it — the same shape as that class's
    /// TLS-sibling remap. <c>shared.akamai.steamstatic.com</c> serves byte-identical content;
    /// <c>cdn.cloudflare.steamstatic.com</c> does NOT carry this path and 404s, so the host is a
    /// fixed constant rather than anything derived from the input.
    /// </remarks>
    internal const string ModernHost = "shared.fastly.steamstatic.com";

    internal const string LegacyPrefix = "/steamcommunity/public/images/apps/";
    internal const string ModernPrefix = "/community_assets/images/apps/";

    /// <summary>
    /// Legacy Steam CDN hosts serving the retired path — each already exactly allow-listed by
    /// <see cref="IconUrlPolicy"/>. The achievement schema uses the first; the game tile the
    /// second.
    /// </summary>
    private static readonly string[] LegacyHosts =
    [
        "steamcdn-a.akamaihd.net",
        "media.steampowered.com",
        "media.steamcommunity.com",
    ];

    /// <summary>
    /// Returns the <c>community_assets</c> equivalent of a legacy Steam app-icon location, or
    /// the input unchanged. Total and idempotent: any other host and any other path is returned
    /// untouched — including Steam avatars, which live under <c>/steamcommunity/public/images/</c>
    /// but NOT under <c>community_assets</c>, and so must keep the legacy location that serves
    /// them.
    /// </summary>
    public static Uri Modernize(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);

        if (!IsLegacyHost(uri.Host)) return uri;
        if (!uri.AbsolutePath.StartsWith(LegacyPrefix, StringComparison.OrdinalIgnoreCase)) return uri;

        return new UriBuilder(uri)
        {
            Scheme = Uri.UriSchemeHttps,
            Host = ModernHost,
            Port = -1,
            Path = string.Concat(ModernPrefix, uri.AbsolutePath.AsSpan(LegacyPrefix.Length)),
        }.Uri;
    }

    private static bool IsLegacyHost(string host)
    {
        foreach (var legacy in LegacyHosts)
        {
            if (string.Equals(host, legacy, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }
}
