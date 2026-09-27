using System.Globalization;

namespace AchievementTracker.Core.Services;

/// <summary>
/// Everything the exported 1200x675 GAME recap card renders (owner request 5 September 2026,
/// designed 7 September 2026 over five mock rounds): one game's standing over its whole life,
/// generated on demand from the game pane, with no session in it at all.
/// </summary>
/// <remarks>
/// <para>
/// His words: <i>"Similar to the recaps, are we able to create a summary for that game that is
/// viewable at any time … click a button to generate a 'recap' style image to show the
/// completion rate, how long i have played it, how many achievements, how long it took to
/// complete etc?"</i> The session recap card could not be reused for this: it makes the
/// session the headline and needs a <see cref="SessionRecap"/> to exist. This record carries
/// the same lifetime block the recap card shows in its lower half, promoted to the whole card.
/// </para>
/// <para>
/// <b>The layout he chose is "D, the hybrid"</b>: the recap card's art panel on the left; on
/// the right the attribution line, the game name and a divider, then a big completion ring
/// with the count beneath it in the left column and one boxed row per figure in the right
/// column. He rejected a count under the ring's percentage (<i>"'12 to go' … looks like 12%
/// to go, when it's 12 achievements"</i>): the only word the ring ever carries is the
/// completion word, and only when the game IS complete.
/// </para>
/// <para>
/// Every honesty rule of the recap card applies unchanged, because the figures come from the
/// same lookup (<c>MainViewModel.StandingFor</c>): the ring is withheld when the total is a
/// lower bound or unknown, play time is absent when the platform never reported it, dates are
/// absent when nothing dated is stored, and the completion chip needs a complete set with
/// complete stamps. This card claims nothing the recap card would not.
/// </para>
/// </remarks>
/// <param name="Platform">The internal key — "Steam", "Xbox", "PlayStation" — never the label.</param>
/// <param name="GameName">The library row's name, as shown on the pane.</param>
/// <param name="PlayerName">Steam persona, Xbox gamertag, or PSN online id; null hides the name.</param>
/// <param name="Lifetime">The game's standing, exactly as the recap card's lower half reads it.</param>
/// <param name="ArtUrl">Resolved artwork, or null — the card renders a flat panel instead.</param>
/// <param name="CompletionIsLowerBound">
/// True when the Xbox definitions behind <see cref="SessionCardLifetime.Total"/> were last read
/// incompletely, so the total is a floor — see <see cref="SessionCardData.CompletionIsLowerBound"/>.
/// </param>
/// <param name="GeneratedAt">When the card was made; the attribution line's date.</param>
public sealed record GameCardData(
    string Platform,
    string GameName,
    string? PlayerName,
    SessionCardLifetime Lifetime,
    string? ArtUrl,
    bool CompletionIsLowerBound,
    DateTimeOffset GeneratedAt) : ICardArtwork
{
    /// <inheritdoc cref="SessionCardData.ArtFallbackUrl"/>
    public string? ArtFallbackUrl { get; init; }

    /// <inheritdoc cref="SessionCardData.ArtLastResortUrl"/>
    public string? ArtLastResortUrl { get; init; }

    /// <inheritdoc cref="SessionCardData.PlatformLabel"/>
    public string? PlatformLabel { get; init; }

    /// <inheritdoc cref="SessionCardData.PlatinumIconUrl"/>
    public string? PlatinumIconUrl { get; init; }

    /// <inheritdoc cref="SessionCardData.PlatinumHeld"/>
    public bool PlatinumHeld { get; init; }

    /// <inheritdoc cref="SessionCardData.MythicHeld"/>
    public bool MythicHeld { get; init; }

    /// <summary>What the card calls the platform: the label when there is one, else the key.</summary>
    public string PlatformText =>
        string.IsNullOrWhiteSpace(PlatformLabel) ? Platform : PlatformLabel.Trim();

    /// <summary>True when the game defines a platinum (PlayStation only; the icon is the proof).</summary>
    public bool PlatinumDefined => PlatinumIconUrl is { Length: > 0 };
}

/// <summary>
/// The game card's ring: one arc for the completion held today, and the rule for when there
/// must not be one.
/// </summary>
public static class GameCardRing
{
    /// <summary>
    /// Builds the ring, or refuses to, on exactly the recap card's grounds
    /// (<see cref="SessionCardRing.For"/>): no known total, or a total that is a lower bound.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="SessionCardRingArcs.GainFraction"/> is always zero — there is no session
    /// slice — and <see cref="SessionCardRingArcs.GainLabel"/> carries the completion word
    /// instead, only when the game is complete (owner decision, 7 September 2026).
    /// </para>
    /// <para>
    /// <b>"100%" appears only when the count says so.</b> The percentage rounds to a whole
    /// number like the recap card's, but below completion it is capped at 99: 199 of 200
    /// rounds to 100, and a card saying "100%" for a game that is not complete would be the
    /// exact claim this app refuses everywhere else.
    /// </para>
    /// </remarks>
    public static SessionCardRingArcs For(GameCardData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var lifetime = data.Lifetime;
        if (lifetime.Total <= 0 || data.CompletionIsLowerBound || !lifetime.UnlockedKnown)
            return new SessionCardRingArcs(false, 0, 0, null, null);

        var countComplete = lifetime.Unlocked >= lifetime.Total;
        var fraction = countComplete
            ? 1.0
            : Math.Clamp((double)lifetime.Unlocked / lifetime.Total, 0, 1);
        var percent = countComplete
            ? 100
            : Math.Min(99, (int)Math.Round(fraction * 100, MidpointRounding.AwayFromZero));
        return new SessionCardRingArcs(
            true, fraction, 0,
            string.Create(CultureInfo.InvariantCulture, $"{percent}%"),
            GameCardText.RingCaption(data));
    }
}

/// <summary>
/// The game card's wording: platform-terminology-correct, culture-stable, and pinned by checks.
/// </summary>
public static class GameCardText
{
    /// <summary>"Th3 FeeN · Xbox · 7 September 2026" — the name is dropped when absent.</summary>
    public static string Attribution(GameCardData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(data.PlayerName)) parts.Add(data.PlayerName.Trim());
        parts.Add(data.PlatformText);
        parts.Add(SessionCardText.DateText(data.GeneratedAt));
        return string.Join(" · ", parts);
    }

    /// <summary>
    /// "58 of 70", "58 of 70+" when the total is a lower bound, or just "58" when the game's
    /// total is unknown — the count is a direct fact either way, so it is never hidden.
    /// </summary>
    public static string CountText(GameCardData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var lifetime = data.Lifetime;
        if (lifetime.Total <= 0)
            return string.Create(CultureInfo.InvariantCulture, $"{lifetime.Unlocked:N0}");
        // An unknown count is not a zero (review M4, D4).
        if (!lifetime.UnlockedKnown)
            return string.Create(CultureInfo.InvariantCulture, $"? of {lifetime.Total:N0}");
        var suffix = data.CompletionIsLowerBound ? "+" : "";
        return string.Create(CultureInfo.InvariantCulture,
            $"{lifetime.Unlocked:N0} of {lifetime.Total:N0}{suffix}");
    }

    /// <summary>"Achievements unlocked", or "Trophies earned" — the platform terminology rule.</summary>
    public static string CountCaption(GameCardData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return PlatformTerms.SaysTrophy(data.Platform) ? "Trophies earned" : "Achievements unlocked";
    }

    /// <summary>
    /// The platform's completion label — "Platinum", "100%" — or null while the game is not
    /// finished. The recap card's rule, unchanged.
    /// </summary>
    public static string? CompletionLabel(GameCardData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return SessionCardText.CompletionLabel(
            data.Platform, data.PlatinumDefined, data.PlatinumHeld,
            data.CompletionIsLowerBound, data.Lifetime, data.MythicHeld);
    }

    /// <summary>True when the platform calls this game finished.</summary>
    public static bool IsComplete(GameCardData data) => CompletionLabel(data) is not null;

    /// <summary>
    /// The one word under the ring's percentage: "Platinum" on a PlayStation set that defines
    /// one, "Complete" elsewhere, and NOTHING while the game is not finished.
    /// </summary>
    /// <remarks>
    /// Owner decision, 7 September 2026, on the "12 to go" mock: a number under the percentage
    /// reads as a second percentage. The percentage itself stays honest on a platinum-held set
    /// with DLC outstanding — "83%" over "Platinum" is exactly the state of such a game.
    /// </remarks>
    public static string? RingCaption(GameCardData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (!IsComplete(data)) return null;
        if (data.MythicHeld && data.Platform.Equals("Xbox", StringComparison.OrdinalIgnoreCase))
            return Xbox.XboxMythic.CompletionWord;
        return PlatformTerms.SaysTrophy(data.Platform) && data.PlatinumDefined ? "Platinum" : "Complete";
    }

    /// <summary>
    /// "100% in 143 days", "Platinum in 2 years 3 months" — the recap card's chip, on the
    /// same three refusals (<see cref="SessionCardText.CompletionSpanText"/>).
    /// </summary>
    public static string? CompletionSpanText(GameCardData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return SessionCardText.CompletionSpan(data.Lifetime, CompletionLabel(data));
    }

    /// <summary>"3 March 2024", or null when no dated unlock is stored.</summary>
    public static string? FirstUnlockValue(GameCardData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return data.Lifetime.FirstUnlockAt is { } at ? SessionCardText.DateText(at) : null;
    }

    /// <summary>
    /// "21 August 2026", or null when no dated unlock is stored. The latest DATED unlock, on
    /// the same terms the recap card's first-unlock line already accepts.
    /// </summary>
    public static string? LastUnlockValue(GameCardData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return data.Lifetime.LastUnlockAt is { } at ? SessionCardText.DateText(at) : null;
    }

    /// <summary>
    /// The generated file name: <c>Resident Evil 5 - Steam - recap - 07_09_2026.png</c>
    /// (owner-approved shape, 7 September 2026). The date is the day the card was made; the
    /// same sanitising as the session card's name.
    /// </summary>
    public static string FileName(GameCardData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var name = SessionCardText.Clean(data.GameName);
        if (name.Length > 60) name = name[..60].TrimEnd();
        if (name.Length == 0) name = "Game";
        var platform = SessionCardText.Clean(data.PlatformText);
        return string.Create(CultureInfo.InvariantCulture,
            $"{name} - {platform} - recap - {data.GeneratedAt.ToLocalTime():dd_MM_yyyy}.png");
    }
}
