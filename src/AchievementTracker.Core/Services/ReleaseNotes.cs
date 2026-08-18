namespace AchievementTracker.Core.Services;

/// <summary>
/// One release's owner-written, friend-facing notes. The three lists are the owner's
/// chosen shape (14 August 2026): what is new, what was broken and is not any more, and
/// — behind an expander — the changes that are neither, such as something merely getting
/// faster. His words: <i>"maybe have an expand part which does list some significant
/// updates such as 'improved response time of achievements from steam' which is not really
/// a bug, but it was more optimised"</i>.
/// </summary>
public sealed record ReleaseNote(
    string Version,
    DateOnly Date,
    IReadOnlyList<string> Features,
    IReadOnlyList<string> Fixes,
    IReadOnlyList<string> Improvements,
    IReadOnlyList<string>? InTesting = null)
{
    /// <summary>True when the expander has anything to show.</summary>
    public bool HasImprovements => Improvements.Count > 0;

    /// <summary>
    /// Work that is in this build but has not been verified in real use yet.
    /// </summary>
    /// <remarks>
    /// Owner decision, 15 August 2026. The other three sections are drawn from his CONFIRMED
    /// set only, which is what keeps them trustworthy, but that rule was quietly hiding real
    /// fixes that people were already running: <i>"Make sure they are in the patch notes though
    /// for anyone to see. Whether it be 'in testing' or not."</i> Disclosing them under an
    /// honest heading beats both hiding them and claiming them as finished. Optional, so a
    /// release with nothing unverified simply omits the section.
    /// </remarks>
    public IReadOnlyList<string> Testing => InTesting ?? [];

    public bool HasTesting => Testing.Count > 0;
}

/// <summary>
/// The release notes shown to people the owner shares a build with, and the rule for
/// which of them a given launch should show.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why the notes are compiled in rather than read from a file.</b> The whole point of
/// the single-file publish is that a friend receives ONE executable; a sidecar changelog
/// could be lost, edited, or left behind at an update, and notes that disagree with the
/// build they describe are worse than none. Compiling them in also means a release's notes
/// cannot be forgotten — they are part of the change that ships them.
/// </para>
/// <para>
/// <b>Milestone granularity, deliberately.</b> Entries are written per MILESTONE, not per
/// candidate: the owner runs numbered candidates all day, but the people he shares with only
/// ever receive milestone builds, and a list of seventy candidate lines describes nothing
/// they can act on. The content of each entry is agreed with him at the roll (his proposal,
/// 14 August 2026: <i>"when we do a milestone we can go through a list of what stuff should
/// go into what section"</i>).
/// </para>
/// </remarks>
public static class ReleaseNotes
{
    /// <summary>
    /// Every published release, newest first. Add an entry as part of the milestone roll,
    /// after agreeing its three sections with the owner.
    /// </summary>
    public static IReadOnlyList<ReleaseNote> All { get; } =
    [
        // 0.54.0 — the confirmed set only in the three main sections (In Testing numbers 76, 78,
        // 79, 85, 86, 90, 91+92+93 as one, 95, 96), with his own wording used verbatim in
        // Features. "Still being tested" carries the work he could not confirm because he has
        // not seen it happen, disclosed rather than hidden on his instruction.
        //
        // ⚠ A second Features line was REMOVED on 18 August 2026 (0.54.3): "Steam setup now tells
        // you when your key is working but 1 or more of your game details are private". It was his
        // wording, and it described something 0.54.0 did not do — the wizard validated the key and
        // the profile only, and neither call is affected by that setting, so the warning could not
        // appear (the mechanism is recorded on PlatformSetup.ConnectSteamAsync). Leaving it here
        // would tell a user upgrading that 0.54.0 gained a capability it never had. The working
        // version arrived in 0.54.2 and belongs in the NEXT milestone's notes, once he confirms
        // it: announcing an unconfirmed fix in the three main sections is what the confirmed-only
        // rule exists to prevent.
        new ReleaseNote(
            "0.54.0",
            new DateOnly(2026, 8, 15),
            Features:
            [
                "Setting up for the first time now walks you through the process: pick a platform, follow three short steps with the page you need one click away, and the app checks the connection before saying it worked.",
                "Once a platform is fully set up you are offered to set up the others or skip any that you do not need.",
            ],
            Fixes:
            [
                "Clicking a game selects it on the first click. Clearing the orange new-achievement highlight moved to a double-click or a right click.",
                "Hovering a game now visibly responds, so you can see which row you are about to click.",
            ],
            Improvements:
            [
                "A selected game is highlighted in your accent colour instead of the system blue.",
                "Settings, Health keeps each platform's rows together, so a platform's key and sign-in sit side by side.",
                "Bug reports are easier to send: the app points you at the issue tracker and tells you to search your fault code first, since the same problem produces the same code for everyone.",
            ],
            InTesting:
            [
                "One game Steam refuses to hand over no longer stops your whole library syncing, and no longer says your profile is private when it is not.",
                "A sync that finishes with games it could not fetch now says how many failed and how many worked.",
                "One Xbox game failing no longer stops the others being watched.",
                "Punctuation tidied across every message in the app.",
            ]),

        // 0.53.0 — drafted from the owner's CONFIRMED feature set only and approved by him
        // verbatim on 14 August 2026; unconfirmed work shipped in this build waits for the
        // 0.54.0 entry, per his framing ("a milestone with all the stuff i confirmed").
        new ReleaseNote(
            "0.53.0",
            new DateOnly(2026, 8, 14),
            Features:
            [
                "Your total play time and a live session timer sit beside each game's Refresh button.",
                "Xbox game launches and quits are detected the moment they happen, pushed by Xbox rather than waiting for the next check.",
                "The Xbox tooltip and the Health page tell you which real-time layer is covering you.",
                "Bug reports carry a fault code, so two people hitting the same problem produce the same code.",
            ],
            Fixes:
            [
                "The Xbox mobile app no longer shows up as a game you are playing.",
                "The taskbar button shows the right icon and name.",
                "A brand-new Steam game the library APIs haven't listed yet is named properly.",
                "A recap adopts its game's real name and DLC batch name when they arrive late.",
                "Saving settings no longer records a false failure.",
            ],
            Improvements:
            [
                "Idle and AFK Xbox checks cost a fraction of the API calls they used to.",
                "A brand-new game's achievement icons arrive in seconds instead of a minute.",
                "Recap headlines read naturally: \"3 Achievements worth 600 G\", matched across card and digest.",
            ]),
        new ReleaseNote(
            "0.52.0",
            new DateOnly(2026, 8, 6),
            Features:
            [
                "PlayStation trophies now appear within seconds of earning them, not minutes.",
                "A session recap when you stop playing: what you unlocked, how long you played, and how it compares.",
                "The Recap tab keeps a short history, so a recap you missed is still there later.",
                "A Stats calendar showing every day you have unlocked something.",
                "A \"While you were away\" digest covering anything earned while the app was closed.",
                "A Health page in Settings reporting the state of each connection, without contacting anything.",
            ],
            Fixes:
            [
                "Play time no longer rounds minutes away: 45 min stays 45 min.",
                "A restored session card is complete as soon as the app starts, instead of filling in late.",
                "Recap images export correctly instead of clipping at the edge.",
            ],
            Improvements:
            [
                "Live Xbox unlocks move your Gamerscore immediately rather than at the next check.",
                "Xbox presence checks run three times more often while real-time unlocks are covering your games, and stand down when they are not.",
                "Content groups show their own completion counts.",
            ]),
    ];

    /// <summary>
    /// The notes a launch should show, newest first — every release AFTER the version last
    /// run, up to and including the version running now.
    /// </summary>
    /// <remarks>
    /// Returns nothing at all when there is nothing honest to say:
    /// <list type="bullet">
    /// <item>a FIRST install (<paramref name="lastSeenVersion"/> null or blank) — nothing is
    /// "new" to someone who has never run it, so a fresh copy opens straight into the app;</item>
    /// <item>a relaunch of the same version;</item>
    /// <item>a DOWNGRADE, where the stored version is newer than the running one;</item>
    /// <item>an unparseable version on either side, which is a bad reason to interrupt anyone.</item>
    /// </list>
    /// The caller records the running version regardless of what this returns, so the first
    /// install is silent but the NEXT update is not.
    /// </remarks>
    public static IReadOnlyList<ReleaseNote> Since(
        IReadOnlyList<ReleaseNote> notes, string? lastSeenVersion, string? currentVersion)
    {
        ArgumentNullException.ThrowIfNull(notes);
        if (string.IsNullOrWhiteSpace(lastSeenVersion)) return [];
        if (!TryParse(lastSeenVersion, out var lastSeen)) return [];
        if (!TryParse(currentVersion, out var current)) return [];
        if (current <= lastSeen) return [];

        var due = new List<(Version Parsed, ReleaseNote Note)>();
        foreach (var note in notes)
        {
            if (!TryParse(note.Version, out var version)) continue;
            if (version > lastSeen && version <= current) due.Add((version, note));
        }

        return [.. due.OrderByDescending(entry => entry.Parsed).Select(entry => entry.Note)];
    }

    /// <summary>
    /// The line above the notes. Names both ends when the previous version is known, because
    /// "since 0.52.0" is what tells someone whether they skipped anything.
    /// </summary>
    public static string Lede(string? lastSeenVersion, string? currentVersion) =>
        string.IsNullOrWhiteSpace(lastSeenVersion)
            ? $"Updated to {currentVersion}."
            : $"Updated to {currentVersion}: here's what changed since {lastSeenVersion}.";

    /// <summary>
    /// Accepts both the plain product version ("0.52.78") and the four-part file version
    /// ("0.52.78.0") the assembly carries, so the caller can hand over whichever it has.
    /// </summary>
    private static bool TryParse(string? value, out Version parsed)
    {
        parsed = new Version(0, 0);
        if (string.IsNullOrWhiteSpace(value)) return false;

        // A published build stamps "0.52.78+<commit hash>"; the hash is not part of the order.
        var plus = value.IndexOf('+');
        var text = plus >= 0 ? value[..plus] : value;
        return Version.TryParse(text.Trim(), out parsed!);
    }
}
