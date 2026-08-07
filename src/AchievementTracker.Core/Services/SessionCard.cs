using System.Globalization;

namespace AchievementTracker.Core.Services;

/// <summary>
/// The game's standing over its whole life, as the exported recap card shows it beside
/// the session (owner decision, 2 August 2026: lifetime context is THIS GAME, never the
/// account — the card is about one session of one game, and account totals both dilute it
/// and duplicate the Stats tab).
/// </summary>
/// <param name="Unlocked">Achievements/trophies earned in this game to date.</param>
/// <param name="Total">
/// The game's defined count. On Xbox this can be a LOWER BOUND — see
/// <see cref="SessionCardData.CompletionIsLowerBound"/>.
/// </param>
/// <param name="ScoreEarned">Gamerscore earned (Xbox only; null elsewhere).</param>
/// <param name="ScoreTotal">Gamerscore available (Xbox only; null elsewhere).</param>
/// <param name="PlaytimeMinutes">
/// Null where the platform has never reported it — Xbox 360-era titles are omitted from the
/// stats service, and Sony only tracks playtime from the PS4 era onward. Null means the
/// line is absent, never "0 h".
/// </param>
/// <param name="FirstUnlockAt">Earliest dated unlock for this game, or null if none is stored.</param>
public sealed record SessionCardLifetime(
    int Unlocked,
    int Total,
    int? ScoreEarned,
    int? ScoreTotal,
    int? PlaytimeMinutes,
    DateTimeOffset? FirstUnlockAt);

/// <summary>
/// Everything the exported 1200x675 recap card renders (owner-approved redesign, briefed
/// 1 August 2026, designed 2 August 2026). Layout B — "split panel": a fixed art panel on
/// the left, the content column on the right.
/// </summary>
/// <remarks>
/// <para>
/// The layout was chosen over a full-bleed alternative on a platform-coverage argument
/// worth preserving: <b>only Steam can supply true wide art</b> (derived from the app id at
/// no API cost), while Xbox title icons and PSN trophy-title icons are square. A fixed
/// panel takes a square or portrait image in the same slot without the layout moving, so
/// the card does not look markedly better for one platform than the other two.
/// </para>
/// <para>
/// The reference TheFeeN_ supplied was a TrueAchievements card. <b>Layout inspiration only:
/// their branding and wordmark are not reproduced, and their star rating and
/// TrueAchievement points are never faked</b> — this app does not have them, and scraping
/// TA is a standing rejected item.
/// </para>
/// </remarks>
/// <param name="PlayerName">Steam persona, Xbox gamertag, or PSN online id; null hides the line.</param>
/// <param name="ArtUrl">Resolved artwork, or null — the card renders a flat panel instead.</param>
/// <param name="CompletionIsLowerBound">
/// True when the definitions behind <see cref="SessionCardLifetime.Total"/> were last read
/// INCOMPLETELY (Xbox <c>defs_complete = 0</c>), so the total is a floor and the real
/// percentage is at most the computed one. The card must not claim a completion figure it
/// cannot support — see <see cref="SessionCardRing.For"/>.
/// </param>
public sealed record SessionCardData(
    SessionRecap Recap,
    string? PlayerName,
    SessionCardLifetime Lifetime,
    string? ArtUrl,
    bool CompletionIsLowerBound)
{
    /// <summary>
    /// Tried when <see cref="ArtUrl"/> yields nothing. Only Steam uses it: its portrait box
    /// art postdates much of the back catalogue, so the header capsule stands in — see
    /// <see cref="SteamArtwork"/>. Null everywhere else.
    /// </summary>
    public string? ArtFallbackUrl { get; init; }

    /// <summary>
    /// The documented last resort (0.52.6): the row's stored icon, so a card always
    /// renders SOMETHING even when both store art URLs 404 — which they do for a
    /// brand-new title, whose assets live only at the store's hashed paths.
    /// </summary>
    public string? ArtLastResortUrl { get; init; }

    /// <summary>
    /// What the card CALLS the platform — "Xbox 360", "PS4" — where
    /// <see cref="SessionRecap.Platform"/> is the internal key ("Xbox", "PlayStation",
    /// "Steam"). Null falls back to the key.
    /// </summary>
    /// <remarks>
    /// Deliberately a separate value rather than a nicer <c>Platform</c>: that key is
    /// load-bearing behaviour, not a label. It decides trophy-versus-achievement wording,
    /// which library the session's row is looked up in, and which lifetime fields exist.
    /// Renaming it to "PS4" would quietly break all three. Owner request, 2 August 2026 —
    /// he wants the generation on the card, not the family.
    /// </remarks>
    public string? PlatformLabel { get; init; }

    /// <summary>
    /// The game's own platinum trophy icon, or null when the game defines no platinum.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the GAME's platinum icon from Sony's trophy definitions — the same image the
    /// trophy list already shows — not a generic per-console trophy graphic. Sony's own
    /// console trophy artwork is theirs and is not reproduced here, the same rule that keeps
    /// TrueAchievements' branding off this card; the per-game icon is already cached, already
    /// displayed elsewhere in the app, and identifies the game as well as the tier.
    /// </para>
    /// <para>
    /// Null is meaningful: a game with no platinum shows NOTHING rather than a muted one,
    /// because a greyed platinum on a game that cannot have one reads as a failure.
    /// </para>
    /// </remarks>
    public string? PlatinumIconUrl { get; init; }

    /// <summary>Whether the platinum is held, at any time — drives muted versus full colour.</summary>
    public bool PlatinumHeld { get; init; }
}

/// <summary>
/// The completion ring's two arcs: the standing the session started from, and the bright
/// slice earned during it.
/// </summary>
/// <param name="Shown">
/// False means the card draws NO ring. The caller must honour this — see
/// <see cref="SessionCardRing.For"/> for the two cases that produce it.
/// </param>
/// <param name="BaseFraction">0..1 of the circle for the completion already held at session start.</param>
/// <param name="GainFraction">0..1 of the circle earned during the session, drawn after the base.</param>
/// <param name="Label">The centre text ("51%"), or null when nothing may be claimed.</param>
/// <param name="GainLabel">
/// The caption under the centre text ("+2% this session"), or null when the session's gain
/// rounds to nothing. This is what actually makes a small session visible — see
/// <see cref="SessionCardRing.For"/>.
/// </param>
public readonly record struct SessionCardRingArcs(
    bool Shown, double BaseFraction, double GainFraction, string? Label, string? GainLabel);

/// <summary>
/// The ring's geometry and — more importantly — the rule for when there must not be one.
/// </summary>
public static class SessionCardRing
{
    /// <summary>
    /// <para>
    /// Builds the ring, or refuses to. <b>A ring is a completion CLAIM, and the biggest
    /// thing on a card the owner shares</b>, so it is withheld in two cases:
    /// </para>
    /// <list type="number">
    /// <item>the game has no known total (nothing to be a fraction of); and</item>
    /// <item>the total is a LOWER BOUND — Xbox <c>defs_complete = 0</c>, meaning the last
    /// definition read was short, so the stored total is a floor and the true percentage is
    /// at most the computed one.</item>
    /// </list>
    /// <para>
    /// Case 2 is the one that matters. <c>SessionRecap.CompletionBefore/After</c> divide
    /// unlocked by total unconditionally, which was tolerable when the figure was one small
    /// text line but is not when it becomes a 200-pixel ring: the app would be drawing an
    /// arc it knows is too far round. The repo already refuses this claim everywhere else it
    /// is made — <c>XboxAchievementTotal.ProvesCompletion</c>, the withheld Stats 100%
    /// column, and the "30 / 30+" lower-bound rendering — under the standing doctrine that a
    /// celebration must UNDER-fire rather than fake a completion. The card follows it: no
    /// ring, and <see cref="SessionCardText.LifetimeUnlockedText"/> prints "61 / 119+"
    /// so the reader can see why.
    /// </para>
    /// <para>
    /// The session's own earned counts are NOT suppressed by this — they are direct counts
    /// of what happened, not a fraction of an unreliable denominator.
    /// </para>
    /// </summary>
    public static SessionCardRingArcs For(SessionCardData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Lifetime.Total <= 0 || data.CompletionIsLowerBound)
            return new SessionCardRingArcs(false, 0, 0, null, null);

        var after = Clamp01(data.Recap.CompletionAfter / 100.0);
        var before = Math.Min(Clamp01(data.Recap.CompletionBefore / 100.0), after);
        // Whole numbers only (owner decision, 2 August 2026) — a decimal place on a card
        // this size read as clutter, and the exact figure is not the point of a ring.
        return new SessionCardRingArcs(
            true, before, after - before,
            string.Create(CultureInfo.InvariantCulture, $"{data.Recap.CompletionAfter:0}%"),
            GainLabel(data.Recap.CompletionAfter - data.Recap.CompletionBefore));
    }

    /// <summary>
    /// The "+2% this session" caption under the ring (owner-reported 2 August 2026: the
    /// session's slice "needs to be more noticeable").
    /// </summary>
    /// <remarks>
    /// The arc alone cannot carry this. A real session moves completion by a percent or two —
    /// the Destiny card that prompted the report gained 1.7%, which is six degrees of a
    /// circle — so however bright the slice is drawn, the number is what makes the session
    /// legible. Drawing the arc bigger than the gain was considered and rejected: the ring
    /// would then overstate, and this app does not draw claims it cannot support.
    /// A gain that rounds to zero returns null rather than a dishonest "+0%".
    /// </remarks>
    private static string? GainLabel(double gainPercent)
    {
        var rounded = Math.Round(gainPercent, MidpointRounding.AwayFromZero);
        return rounded >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"+{rounded:0}% this session")
            : null;
    }

    private static double Clamp01(double value) =>
        double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0;
}

/// <summary>
/// The exported card's wording: platform-terminology-correct, culture-stable, and pinned by
/// checks so a future edit cannot quietly change what the card claims.
/// </summary>
public static class SessionCardText
{
    /// <summary>"6 Achievements worth 185 G" — the session headline, the card's whole point.</summary>
    public static string Headline(SessionRecap recap)
    {
        ArgumentNullException.ThrowIfNull(recap);
        // Capitalised (owner decision, 2 August 2026) — the card's labels are titles, not
        // running prose. Platform terminology is the standing rule: PlayStation says trophy.
        // "worth …" rather than "· +…" (owner decision, 7 August 2026: "I don't like the
        // random · in the middle… Maybe 3 achievements worth 600G?") — the separator read
        // as leftover markup at headline size. "600 G" keeps its space to match the
        // Gamerscore tile below it ("1,600 G of 1,600 G").
        var word = recap.Platform == "PlayStation"
            ? recap.UnlocksEarned == 1 ? "Trophy" : "Trophies"
            : recap.UnlocksEarned == 1 ? "Achievement" : "Achievements";
        var text = string.Create(CultureInfo.InvariantCulture, $"{recap.UnlocksEarned:N0} {word}");
        if (recap.ScoreEarned is { } score && score > 0)
            text += string.Create(CultureInfo.InvariantCulture, $" worth {score:N0} G");
        return text;
    }

    /// <summary>
    /// "Platinum obtained" when the platinum was won in THIS session, else null.
    /// </summary>
    /// <remarks>
    /// Owner request, 2 August 2026, and deliberately absent otherwise: a platinum already
    /// held before the session started is not something this session did, so the session
    /// half of the card says nothing about it.
    /// </remarks>
    public static string? PlatinumBanner(SessionRecap recap)
    {
        ArgumentNullException.ThrowIfNull(recap);
        return recap.PlatinumEarned ? "Platinum obtained" : null;
    }

    /// <summary>
    /// The session's headline milestone: the platinum if one was won, otherwise a content
    /// group finished — "Base game complete", "Added after launch complete".
    /// </summary>
    /// <remarks>
    /// <para>
    /// One banner, not several. A session that both finished the base game and won a
    /// platinum shows the platinum, because it is the rarer and the more certain of the two.
    /// </para>
    /// <para>
    /// <b>The Xbox half rests on a heuristic and the owner accepted that</b> — see
    /// <c>XboxSessionGroups</c>. The label is never "DLC": on Xbox the post-launch bucket
    /// holds free title updates alongside paid content, which is why
    /// <c>XboxLaunchBoundary</c> names it "Added after launch".
    /// </para>
    /// </remarks>
    public static string? MilestoneBanner(SessionRecap recap)
    {
        ArgumentNullException.ThrowIfNull(recap);
        if (PlatinumBanner(recap) is { } platinum) return platinum;
        // Ordered so the base game wins when a session somehow completes both, since that is
        // the one the owner asked to see.
        return recap.GroupsCompleted.Count == 0
            ? null
            : $"{recap.GroupsCompleted.OrderBy(g => g, StringComparer.Ordinal).First()} complete";
    }

    /// <summary>
    /// The all-time platinum tile's VALUE — the word beside the trophy image. Owner's
    /// wording, 2 August 2026: the tile reads "Unlocked" over the caption "Platinum", so it
    /// has the same value-over-label shape as the count and playtime tiles beside it.
    /// </summary>
    public static string PlatinumStatusText(bool held) => held ? "Unlocked" : "Locked";

    /// <summary>"Th3 FeeN · Xbox · 2 August 2026" — the attribution line; the name is dropped when absent.</summary>
    public static string Attribution(SessionCardData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(data.PlayerName)) parts.Add(data.PlayerName.Trim());
        parts.Add(string.IsNullOrWhiteSpace(data.PlatformLabel)
            ? data.Recap.Platform
            : data.PlatformLabel.Trim());
        parts.Add(data.Recap.EndedAt.ToString("d MMMM yyyy", CultureInfo.CurrentCulture));
        return string.Join(" · ", parts);
    }

    /// <summary>"played 2 h 14 min · 43.3% → 51.2%", dropping the completion half when it did not move.</summary>
    public static string SessionDetail(SessionCardData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var text = $"Played {SessionRecapText.DurationText(data.Recap.Duration)}";
        // Same 0.05 threshold the on-screen card uses, and withheld outright when the
        // denominator is a floor — the ring's rule applied to its text twin.
        if (!data.CompletionIsLowerBound &&
            Math.Abs(data.Recap.CompletionAfter - data.Recap.CompletionBefore) >= 0.05)
        {
            text += string.Create(CultureInfo.InvariantCulture,
                $" · {data.Recap.CompletionBefore:0}% → {data.Recap.CompletionAfter:0}%");
        }

        return text;
    }

    /// <summary>
    /// "61 / 119", or "61 / 119+" when the total is a lower bound — the same "+" idiom
    /// <c>XboxAchievementTotal</c> established, and the visible reason the ring is missing.
    /// </summary>
    /// <remarks>
    /// Null — never "0 / 0" — when the game's total is unknown, which hides the tile the way
    /// <see cref="LifetimeScoreText"/> and <see cref="PlaytimeText"/> already hide theirs.
    /// Owner-reported 3 August 2026: a card built before the library had loaded printed
    /// "0 / 0 Unlocked" for a game he could see was 6 / 58 on the very next tab. The build
    /// order is fixed separately; this is the guard that stops the card ever ASSERTING a
    /// count it does not have — the same doctrine as the withheld ring.
    /// </remarks>
    public static string? LifetimeUnlockedText(SessionCardData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Lifetime.Total <= 0) return null;
        var suffix = data.CompletionIsLowerBound ? "+" : "";
        return string.Create(CultureInfo.InvariantCulture,
            $"{data.Lifetime.Unlocked:N0} / {data.Lifetime.Total:N0}{suffix}");
    }

    /// <summary>"1,240 G of 2,000" — Xbox only; null hides the tile.</summary>
    public static string? LifetimeScoreText(SessionCardLifetime lifetime)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        if (lifetime.ScoreEarned is not { } earned || lifetime.ScoreTotal is not { } total || total <= 0)
            return null;
        // Both figures carry the unit (owner-reported 2 August 2026: "510 G of 1,500" read
        // as if the second number were something else).
        return string.Create(CultureInfo.InvariantCulture, $"{earned:N0} G of {total:N0} G");
    }

    /// <summary>
    /// "2 h 33 min played", "40 min played" under the hour, and hours only past 100 h.
    /// Null — never "0 h" — when the platform has not reported playtime, because zero would
    /// be a claim the app cannot make.
    /// </summary>
    /// <remarks>
    /// <b>Owner-reported 3 August 2026: this printed "2 h" for 2 h 33 m.</b> The old
    /// expression was <c>minutes / 60</c> — integer division, so the remainder was silently
    /// discarded. It was mistaken for the known Xbox playtime lag; it was arithmetic, and the
    /// figure had been right all along. The card was also disagreeing with itself, since the
    /// session line one row above keeps its minutes
    /// (<see cref="SessionRecapText.DurationText"/>).
    /// <para>
    /// Past 100 hours the minutes are dropped on the owner's instruction — *"if anything is
    /// over 100h then it doesn't need mins at all"* — where two significant figures of
    /// precision have stopped meaning anything. An exact hour reads "3 h", never "3 h 0 min".
    /// </para>
    /// </remarks>
    public static string? PlaytimeText(SessionCardLifetime lifetime)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        if (lifetime.PlaytimeMinutes is not { } minutes || minutes <= 0) return null;
        if (minutes < 60) return string.Create(CultureInfo.InvariantCulture, $"{minutes} min played");

        var hours = minutes / 60;
        var remainder = minutes % 60;
        return hours >= 100 || remainder == 0
            ? string.Create(CultureInfo.InvariantCulture, $"{hours:N0} h played")
            : string.Create(CultureInfo.InvariantCulture, $"{hours:N0} h {remainder} min played");
    }

    /// <summary>"first unlock 12 March 2024", or null when no dated unlock is stored.</summary>
    public static string? FirstUnlockText(SessionCardLifetime lifetime)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        return lifetime.FirstUnlockAt is { } at
            ? $"First unlock {at.ToString("d MMMM yyyy", CultureInfo.CurrentCulture)}"
            : null;
    }

    /// <summary>
    /// Tidies Sony's platform string for display: "PS4,PS5" becomes "PS4/PS5", and a single
    /// value passes through. A cross-generation trophy set genuinely belongs to both, so
    /// neither is dropped — picking one would be a guess presented as fact.
    /// </summary>
    public static string? PlayStationLabel(string? platform)
    {
        if (string.IsNullOrWhiteSpace(platform)) return null;
        var parts = platform
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.ToUpperInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return parts.Length == 0 ? null : string.Join("/", parts);
    }

    /// <summary>
    /// The generated file name: <c>Destiny - Xbox - 4Ach - 21.14 02_08_2026.png</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The owner's format, settled 2 August 2026. He first wrote the date as
    /// <c>02/08/2026</c>; <b>a forward slash cannot appear in a file name on any platform</b>
    /// — it is a path separator — so the separators became underscores, with the time joined
    /// to the date by a plain space and dotted as <c>21.14</c>.
    /// </para>
    /// <para>
    /// The dot in the time is safe: an extension is taken from the LAST dot, so the file is
    /// still a <c>.png</c>. Nothing else in the name may introduce one.
    /// </para>
    /// <para>
    /// The unit follows the platform terminology rule: <c>Ach</c> on Steam and Xbox,
    /// <c>Tph</c> on PlayStation.
    /// </para>
    /// <para>
    /// The time is the session's END, in 24-hour <c>HHmm</c>, sitting between the count and
    /// the date at the owner's request (2 August 2026). It also all but removes collisions:
    /// without it, two sessions of the same game on the same day with the same count
    /// produced an identical name.
    /// </para>
    /// <para>
    /// Everything that reaches the name is sanitised rather than trusted. Real titles carry
    /// trademark symbols, colons and non-Latin script, and a cross-generation PlayStation
    /// label is <c>PS4/PS5</c> — which contains the very character that cannot be there.
    /// Invalid characters become spaces and runs of whitespace collapse, so the result stays
    /// readable instead of merely legal.
    /// </para>
    /// </remarks>
    public static string FileName(SessionCardData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var name = Clean(data.Recap.GameName);
        if (name.Length > 60) name = name[..60].TrimEnd();
        if (name.Length == 0) name = "Session";
        var platform = Clean(string.IsNullOrWhiteSpace(data.PlatformLabel)
            ? data.Recap.Platform
            : data.PlatformLabel);
        var unit = data.Recap.Platform == "PlayStation" ? "Tph" : "Ach";
        return string.Create(CultureInfo.InvariantCulture,
            $"{name} - {platform} - {data.Recap.UnlocksEarned}{unit} - {data.Recap.EndedAt:HH.mm dd_MM_yyyy}.png");
    }

    private static string Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string([.. value.Select(c => invalid.Contains(c) ? ' ' : c)]);
        while (cleaned.Contains("  ", StringComparison.Ordinal))
            cleaned = cleaned.Replace("  ", " ", StringComparison.Ordinal);
        return cleaned.Trim();
    }
}
