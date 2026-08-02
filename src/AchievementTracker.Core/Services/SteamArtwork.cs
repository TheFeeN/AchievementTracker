using System.Globalization;

namespace AchievementTracker.Core.Services;

/// <summary>
/// Steam's store artwork, derived from the app id (owner-authorised 1 August 2026 for the
/// recap card).
/// </summary>
/// <remarks>
/// <para>
/// Steam is the only one of the three platforms that publishes true BOX-shaped art:
/// <c>library_600x900.jpg</c> is exactly 2:3, the digital equivalent of a game case. Xbox
/// ships square store tiles and PlayStation ships a mix of square icons and wide banners,
/// so this is the only source that can fill a tall panel naturally.
/// </para>
/// <para>
/// The cached <c>steam_games_v2.icon_hash</c> icon is <b>32×32</b> — fine for a list row,
/// unusable at card scale, which is what made Steam cards look markedly worse than the other
/// two. These URLs need no API call and no key: the app id alone addresses them, and
/// <c>.steamstatic.com</c> is already allow-listed by <see cref="IconUrlPolicy"/>, so nothing
/// about the network policy changes.
/// </para>
/// <para>
/// <b>Not every app has the portrait art</b> — it postdates a lot of the back catalogue.
/// The header capsule is the fallback, and the stored icon the last resort, so a card always
/// renders. That means a title without portrait art costs TWO image requests rather than
/// one; the authorisation was framed as one fetch per card, so this is a deliberate,
/// bounded widening rather than an oversight.
/// </para>
/// </remarks>
public static class SteamArtwork
{
    private const string Cdn = "https://cdn.cloudflare.steamstatic.com/steam/apps";

    /// <summary>The 600×900 portrait box — first choice for the card's art panel.</summary>
    public static string LibraryBoxUrl(uint appId) =>
        string.Create(CultureInfo.InvariantCulture, $"{Cdn}/{appId}/library_600x900.jpg");

    /// <summary>The 460×215 header capsule — every store page has one.</summary>
    public static string HeaderUrl(uint appId) =>
        string.Create(CultureInfo.InvariantCulture, $"{Cdn}/{appId}/header.jpg");
}
