namespace AchievementTracker.Core.Services;

/// <summary>
/// One line of a release's notes, and whether the owner has confirmed it working in real use.
/// </summary>
/// <remarks>
/// <para>
/// <b>Owner decision, 23 August 2026.</b> This REPLACES the separate "still being tested" list
/// that shipped from 15 August. His reason for moving the state onto the item: <i>"when we add
/// something new to the build it should always go into the 'new features' as it is a new feature
/// and could be missed in the 'still in testing'"</i>. So an item lives in the section it really
/// belongs to for life, and carries this flag while it is unproven.
/// </para>
/// <para>
/// <b>What confirming an item now means:</b> clearing this flag, not moving the item. That is
/// what makes double-listing impossible. Under the old shape an item was disclosed in one
/// release's testing list and then RE-LISTED under Fixes in the milestone that gathered it, so a
/// reader whose range spanned both saw the same sentence twice, once as unproven and once as
/// finished. Nothing moves any more, so nothing can appear twice.
/// </para>
/// </remarks>
public sealed record NoteItem(string Text, bool InTesting = false);

/// <summary>
/// One release's owner-written, friend-facing notes: what is new, what was broken and is not
/// any more, and the changes that are neither, such as something merely getting faster. His
/// words (14 August 2026): <i>"maybe have an expand part which does list some significant
/// updates such as 'improved response time of achievements from steam' which is not really a
/// bug, but it was more optimised"</i>.
/// </summary>
/// <remarks>
/// The expander that sentence asked for is GONE as of 23 August 2026, on his instruction:
/// <i>"I'd prefer the stuff in testing or improved to not be behind an expander tbh, mainly
/// because it might get skipped or someone may not view it"</i>. The three sections are all
/// visible; only the grouping survives from the original decision.
/// </remarks>
public sealed record ReleaseNote(
    string Version,
    DateOnly Date,
    IReadOnlyList<NoteItem> Features,
    IReadOnlyList<NoteItem> Fixes,
    IReadOnlyList<NoteItem> Improvements)
{
    /// <summary>Every line in this release, whichever section it sits in.</summary>
    public IEnumerable<NoteItem> AllItems => Features.Concat(Fixes).Concat(Improvements);

    /// <summary>The lines in this release the owner has not confirmed working yet.</summary>
    public IEnumerable<NoteItem> Unconfirmed => AllItems.Where(item => item.InTesting);
}

/// <summary>
/// One dialog's worth of notes: everything that changed across the range being shown, pooled
/// into its sections, plus the unproven work carried over from builds the reader already had.
/// </summary>
/// <remarks>
/// <b>Why the range is pooled rather than shown per release (owner decision, 23 August 2026).</b>
/// The dialog used to render one headed block per version. His objection: <i>"those build numbers
/// are in the changelog.md already... anyone using it would just go 'ok this is new' not 'this was
/// new from 0.54.5' if you get me?"</i> The version a change arrived in is attribution, and
/// attribution lives in CHANGELOG.md, which ships beside the exe. What the reader wants here is
/// one list of what is new to them.
/// </remarks>
public sealed record MergedNotes(
    IReadOnlyList<NoteItem> Features,
    IReadOnlyList<NoteItem> Fixes,
    IReadOnlyList<NoteItem> Improvements,
    IReadOnlyList<NoteItem> EarlierTesting)
{
    public bool HasFeatures => Features.Count > 0;

    public bool HasFixes => Fixes.Count > 0;

    public bool HasImprovements => Improvements.Count > 0;

    /// <summary>
    /// Unproven work from builds the reader ALREADY had, so it never falls out of view.
    /// </summary>
    /// <remarks>
    /// This section exists because of a hole the owner spotted on 23 August 2026: <i>"this about
    /// button is new, i don't confirm it, then the next build where would this show as it's no
    /// longer a new feature since the last build, but it is still in testing?"</i> The three
    /// sections above are scoped to the RANGE, so an unconfirmed item silently disappears the
    /// moment a newer build arrives — while still being the exact thing he needs tested. This is
    /// scoped to the BUILD instead, and deliberately excludes anything already shown above, so
    /// nothing is listed twice in one dialog.
    /// </remarks>
    public bool HasEarlierTesting => EarlierTesting.Count > 0;

    /// <summary>
    /// True when the RANGE itself contains work — the only thing that justifies interrupting
    /// a launch.
    /// </summary>
    /// <remarks>
    /// ⚠ This is not <see cref="IsEmpty"/> negated, and 0.54.10 shipped with that confusion:
    /// its launch gate tested <c>IsEmpty</c>, and because the carried testing list is scoped to
    /// the BUILD rather than the range, a relaunch of the same version — range empty, carried
    /// list full — opened the dialog every single time. Owner-reported 23 August 2026: <i>"when
    /// i reopen the same version it shows the whats new pop up again"</i>. The launch gate now
    /// tests this; the carried list alone never interrupts anyone, and is always one click away
    /// on the About page.
    /// </remarks>
    public bool HasNewWork => HasFeatures || HasFixes || HasImprovements;

    public bool IsEmpty => !HasNewWork && !HasEarlierTesting;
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
/// <b>⚠ PER-BUILD granularity since 23 August 2026, and the premise that changed.</b> Entries
/// used to be written per MILESTONE, on the recorded premise that <i>"the people he shares with
/// only ever receive milestone builds"</i>. That premise is now false: he shares numbered `.x`
/// candidates directly (`publish\0.54.9.zip`, made by him on 23 August for exactly that), and a
/// shared build whose what's-new box is silent tells the person running it nothing true about
/// what they have. Every build he SHARES gets an entry. Builds he never hands to anyone do not
/// need one.
/// </para>
/// <para>
/// <b>He confirms the content at the publish build.</b> Standing rule, 23 August 2026: <i>"Every
/// publish build i ask you to make, please ask me if we should update the 'what's new' and then i
/// will confirm if we should and what should go it in"</i>. "Leave it as is for now" is a valid
/// answer, because he is often just testing. Never add an entry without asking him.
/// </para>
/// </remarks>
public static class ReleaseNotes
{
    /// <summary>
    /// The ask ABOVE the carried-over testing list. The point of the section is that someone
    /// tells him when one of these misbehaves.
    /// </summary>
    /// <remarks>
    /// Wording settled 23 August 2026 across three passes, and the last one is his: it was
    /// "Please report any of these if they don't work", and he replaced it because
    /// <i>"they may work, but have bugs or issues with them"</i> — a working feature with a bug
    /// in it was exactly the case the old sentence told people not to report. An earlier draft
    /// of his said "report any of the below issues", which was dropped because the listed items
    /// are not issues; calling them that would tell a reader the list was known problems in
    /// their build.
    /// </remarks>
    public const string TestingAsk = "Please report any bugs you find with these.";

    /// <summary>
    /// The longest a note may be (0.54.58). Owner, 15 September 2026, after three paragraph-long
    /// entries: <i>"it needs to be brief but i just had to scroll a lot just to see it all"</i> and
    /// <i>"Each release/new feature etc needs to be in the list, but this is way too much"</i>. One
    /// line says what changed; CHANGELOG.md beside the exe carries the why and the detail. The
    /// runner refuses a longer entry.
    /// </summary>
    public const int MaxItemLength = 160;

    /// <summary>
    /// Every build worth announcing, newest first. Add an entry as part of the build that ships
    /// the work, with its content confirmed by the owner at the publish build.
    /// </summary>
    public static IReadOnlyList<ReleaseNote> All { get; } =
    [
        // 0.55.131 — the line the owner approved at the 0.55.132 publish build
        // (15 November 2026, "Use these").
        new ReleaseNote(
            "0.55.131",
            new DateOnly(2026, 11, 15),
            Features: [],
            Fixes:
            [
                new NoteItem("A filter button is always lit on the Xbox list.", InTesting: true),
            ],
            Improvements: []),
        // 0.55.130 — the line the owner approved at the 0.55.132 publish build
        // (15 November 2026, "Use these").
        new ReleaseNote(
            "0.55.130",
            new DateOnly(2026, 11, 15),
            Features: [],
            Fixes:
            [
                new NoteItem("The tray's Sync and Check for updates work during \"Wait before starting\".", InTesting: true),
            ],
            Improvements: []),
        // 0.55.129 — the line the owner approved at the 0.55.132 publish build
        // (15 November 2026, "Use these").
        new ReleaseNote(
            "0.55.129",
            new DateOnly(2026, 11, 15),
            Features: [],
            Fixes:
            [
                new NoteItem("The Stats calendar changes colour with the theme.", InTesting: true),
            ],
            Improvements: []),
        // 0.55.128 — the line the owner approved at the 0.55.132 publish build
        // (15 November 2026, "Use these").
        new ReleaseNote(
            "0.55.128",
            new DateOnly(2026, 11, 15),
            Features: [],
            Fixes:
            [
                new NoteItem("Window buttons show up on a light theme.", InTesting: true),
            ],
            Improvements: []),
        // 0.55.127 — the line the owner approved at the 0.55.132 publish build
        // (15 November 2026, "Use these").
        new ReleaseNote(
            "0.55.127",
            new DateOnly(2026, 11, 15),
            Features: [],
            Fixes: [],
            Improvements:
            [
                new NoteItem("Grey text stays readable on any custom background; see-through colours are refused.", InTesting: true),
            ]),
        // 0.55.126 — the line the owner approved at the 0.55.132 publish build
        // (15 November 2026, "Use these").
        new ReleaseNote(
            "0.55.126",
            new DateOnly(2026, 11, 15),
            Features: [],
            Fixes:
            [
                new NoteItem("The Stats tab always shows the platform you picked.", InTesting: true),
            ],
            Improvements: []),
        // 0.55.125 — the line the owner approved at the 0.55.132 publish build
        // (15 November 2026, "Use these").
        new ReleaseNote(
            "0.55.125",
            new DateOnly(2026, 11, 15),
            Features: [],
            Fixes:
            [
                new NoteItem("A new pop-up no longer lands on top of one still showing.", InTesting: true),
            ],
            Improvements: []),
        // 0.55.124 — the line the owner approved at the 0.55.132 publish build
        // (15 November 2026, "Use these").
        new ReleaseNote(
            "0.55.124",
            new DateOnly(2026, 11, 15),
            Features: [],
            Fixes:
            [
                new NoteItem("The setup wizard waits for its key check: Enter, Back, Skip and closing wait too.", InTesting: true),
            ],
            Improvements: []),
        // 0.55.123 — the line the owner approved at the 0.55.132 publish build
        // (15 November 2026, "Use these").
        new ReleaseNote(
            "0.55.123",
            new DateOnly(2026, 11, 15),
            Features: [],
            Fixes:
            [
                new NoteItem("Two messages at once now take turns, each with its own answer.", InTesting: true),
            ],
            Improvements: []),
        // 0.55.122 — the line the owner approved at the 0.55.132 publish build
        // (15 November 2026, "Use these").
        new ReleaseNote(
            "0.55.122",
            new DateOnly(2026, 11, 15),
            Features: [],
            Fixes:
            [
                new NoteItem("Esc on \"What's new\" from Settings no longer discards your Settings changes.", InTesting: true),
            ],
            Improvements: []),
        // 0.55.121 — the line the owner approved at the 0.55.132 publish build
        // (15 November 2026, "Use these").
        new ReleaseNote(
            "0.55.121",
            new DateOnly(2026, 11, 15),
            Features: [],
            Fixes:
            [
                new NoteItem("If Windows refuses the tray icon at sign-in, the window opens instead.", InTesting: true),
            ],
            Improvements: []),
        // 0.55.120 — the line the owner approved at the 0.55.132 publish build
        // (15 November 2026, "Use these").
        new ReleaseNote(
            "0.55.120",
            new DateOnly(2026, 11, 15),
            Features: [],
            Fixes:
            [
                new NoteItem("Retrying a failed restore keeps your safety copies.", InTesting: true),
            ],
            Improvements: []),
        // 0.55.119 — the line the owner approved at the 0.55.132 publish build
        // (15 November 2026, "Use these").
        new ReleaseNote(
            "0.55.119",
            new DateOnly(2026, 11, 15),
            Features: [],
            Fixes:
            [
                new NoteItem("Goals set for another account are hidden until you switch back to it.", InTesting: true),
            ],
            Improvements: []),
        // 0.55.118 — the line the owner approved at the 0.55.132 publish build
        // (15 November 2026, "Use these").
        new ReleaseNote(
            "0.55.118",
            new DateOnly(2026, 11, 15),
            Features: [],
            Fixes: [],
            Improvements:
            [
                new NoteItem("Bug report fault codes stay the same between versions more often.", InTesting: true),
            ]),
        // 0.55.117 — the line the owner approved at the 0.55.132 publish build
        // (15 November 2026, "Use these").
        new ReleaseNote(
            "0.55.117",
            new DateOnly(2026, 11, 15),
            Features: [],
            Fixes:
            [
                new NoteItem("An unlock that arrives after the first recap card now reaches the card.", InTesting: true),
            ],
            Improvements: []),
        // 0.55.116 — the line the owner approved at the 0.55.132 publish build
        // (15 November 2026, "Use these").
        new ReleaseNote(
            "0.55.116",
            new DateOnly(2026, 11, 15),
            Features: [],
            Fixes: [],
            Improvements:
            [
                new NoteItem("The bug report now says it may name games you played recently.", InTesting: true),
            ]),
        // 0.55.115 — the line the owner approved at the 0.55.132 publish build
        // (15 November 2026, "Use these").
        new ReleaseNote(
            "0.55.115",
            new DateOnly(2026, 11, 15),
            Features: [],
            Fixes:
            [
                new NoteItem("Updating works in a folder whose name contains a % sign.", InTesting: true),
            ],
            Improvements: []),
        // 0.55.114 — the line the owner approved at the 0.55.132 publish build
        // (15 November 2026, "Use these").
        new ReleaseNote(
            "0.55.114",
            new DateOnly(2026, 11, 15),
            Features: [],
            Fixes:
            [
                new NoteItem("An update zip whose name doesn't match the version inside is refused.", InTesting: true),
            ],
            Improvements: []),
        // 0.55.113 — the line the owner approved at the 0.55.132 publish build
        // (15 November 2026, "Use these").
        new ReleaseNote(
            "0.55.113",
            new DateOnly(2026, 11, 15),
            Features: [],
            Fixes:
            [
                new NoteItem("A failed update reopens the old version and says why.", InTesting: true),
            ],
            Improvements: []),
        // 0.55.112 — the line the owner approved at the 0.55.132 publish build
        // (15 November 2026, "Use these").
        new ReleaseNote(
            "0.55.112",
            new DateOnly(2026, 11, 15),
            Features: [],
            Fixes:
            [
                new NoteItem("An RPCS3 folder on a slow or sleeping drive no longer freezes the window.", InTesting: true),
            ],
            Improvements: []),
        // 0.55.111 — the line the owner approved at the 0.55.132 publish build
        // (15 November 2026, "Use these").
        new ReleaseNote(
            "0.55.111",
            new DateOnly(2026, 11, 15),
            Features: [],
            Fixes:
            [
                new NoteItem("A stalled image download can no longer freeze the recap cards.", InTesting: true),
            ],
            Improvements: []),
        // 0.55.110 — the line the owner approved at the 0.55.132 publish build
        // (15 November 2026, "Use these").
        new ReleaseNote(
            "0.55.110",
            new DateOnly(2026, 11, 15),
            Features: [],
            Fixes:
            [
                new NoteItem("RPCS3 finds trophies when its own settings move the emulator folder.", InTesting: true),
            ],
            Improvements: []),
        // 0.55.108 — the line the owner approved at the 0.55.109 publish build
        // (15 November 2026, "Add this line").
        new ReleaseNote(
            "0.55.108",
            new DateOnly(2026, 11, 15),
            Features: [],
            Fixes:
            [
                new NoteItem("Xbox no longer ends a session while you're still playing: a missing game is held 2 minutes, or 10 after its last progress or unlock.", InTesting: true),
            ],
            Improvements: []),
        // 0.55.106 — the line the owner approved at the 0.55.107 publish build
        // (15 November 2026, "Add this line").
        new ReleaseNote(
            "0.55.106",
            new DateOnly(2026, 11, 15),
            Features:
            [
                new NoteItem("Finishing a Steam achievement set shows SET COMPLETE on its pop-up, and a green star marks a game whose base set is complete.", InTesting: true),
            ],
            Fixes: [],
            Improvements: []),
        // 0.55.104 — the line the owner approved at the 0.55.105 publish build
        // (14 November 2026, "Add the line").
        new ReleaseNote(
            "0.55.104",
            new DateOnly(2026, 11, 14),
            Features: [],
            Fixes: [],
            Improvements:
            [
                new NoteItem("Steam games with achievement sets count what Steam counts: archived achievements and DLC you don't own no longer count.", InTesting: true),
            ]),
        // 0.55.102 — the line the owner approved at the 0.55.103 publish build
        // (14 November 2026, "Add the line").
        new ReleaseNote(
            "0.55.102",
            new DateOnly(2026, 11, 14),
            Features:
            [
                new NoteItem("Steam games that use Steam's new achievement sets show their achievements grouped under those sets.", InTesting: true),
            ],
            Fixes: [],
            Improvements: []),
        // 0.55.99–0.55.100 — the two lines the owner approved at the 0.55.101 publish build
        // (14 November 2026, "Add both lines").
        new ReleaseNote(
            "0.55.100",
            new DateOnly(2026, 11, 14),
            Features: [],
            Fixes: [],
            Improvements:
            [
                new NoteItem("Xbox 360 games show their box art from Microsoft's old Xbox 360 store instead of the small dashboard picture.", InTesting: true),
            ]),
        new ReleaseNote(
            "0.55.99",
            new DateOnly(2026, 11, 14),
            Features: [],
            Fixes:
            [
                new NoteItem("Xbox 360 games show their Mythic star again, and playing one no longer removes it.", InTesting: true),
            ],
            Improvements: []),
        // 0.55.96–0.55.97 — the two lines the owner approved at the 0.55.98 publish build
        // (16 October 2026, "Add both lines").
        new ReleaseNote(
            "0.55.97",
            new DateOnly(2026, 10, 16),
            Features: [],
            Fixes:
            [
                new NoteItem("Steam progress counters (\"47 / 100\") and hidden achievement reveals work again after Steam changed its achievements page.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.96",
            new DateOnly(2026, 10, 1),
            Features:
            [
                new NoteItem("The Xbox Mythic star now appears on games you have never opened, checked quietly after each launch without using your OpenXBL requests.", InTesting: true),
            ],
            Fixes: [],
            Improvements: []),
        // 0.55.76–0.55.94 — the nineteen lines the owner approved at the 0.55.95 publish build
        // (29 September 2026, "Use these"): the code review's easy tier, items 12–31.
        new ReleaseNote(
            "0.55.94",
            new DateOnly(2026, 9, 29),
            Features: [],
            Fixes:
            [
                new NoteItem("An unreadable RPCS3 drive can no longer crash the RPCS3 Settings tab.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.93",
            new DateOnly(2026, 9, 29),
            Features: [],
            Fixes:
            [
                new NoteItem("Finishing a set on RPCS3 or PlayStation shows \"100% COMPLETED!\" once, on the platinum.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.92",
            new DateOnly(2026, 9, 29),
            Features: [],
            Fixes:
            [
                new NoteItem("A damaged RPCS3 game file can no longer crash \"Link to a game\".", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.91",
            new DateOnly(2026, 9, 29),
            Features: [],
            Fixes:
            [
                new NoteItem("An RPCS3 trophy earned while the app is starting now pops up.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.90",
            new DateOnly(2026, 9, 29),
            Features: [],
            Fixes:
            [
                new NoteItem("An RPCS3 trophy found by Rescan or Sync now pops up instead of saving silently.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.89",
            new DateOnly(2026, 9, 29),
            Features: [],
            Fixes:
            [
                new NoteItem("After restarting RPCS3, a game's trophy set links to that game, not the one played before.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.88",
            new DateOnly(2026, 9, 29),
            Features: [],
            Fixes: [],
            Improvements:
            [
                new NoteItem("RPCS3 tracking no longer allocates 1 MB of memory every 5 seconds.", InTesting: true),
            ]),
        new ReleaseNote(
            "0.55.87",
            new DateOnly(2026, 9, 29),
            Features: [],
            Fixes:
            [
                new NoteItem("The \"Required for Mythic\" filter stays on when you switch to another game with a Mythic group.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.86",
            new DateOnly(2026, 9, 29),
            Features: [],
            Fixes: [],
            Improvements:
            [
                new NoteItem("The Xbox unlock pop-up appears before the app saves anything, so a sync can't delay it.", InTesting: true),
            ]),
        new ReleaseNote(
            "0.55.85",
            new DateOnly(2026, 9, 29),
            Features: [],
            Fixes:
            [
                new NoteItem("A partial Xbox list's status line no longer keeps a stale \"Tracking unlocks in real time.\"", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.84",
            new DateOnly(2026, 9, 29),
            Features: [],
            Fixes: [],
            Improvements:
            [
                new NoteItem("The Xbox Mythic connection now checks certificate revocation like the rest of the app.", InTesting: true),
            ]),
        new ReleaseNote(
            "0.55.83",
            new DateOnly(2026, 9, 29),
            Features: [],
            Fixes:
            [
                new NoteItem("With real-time unlocks disconnected, the Health page no longer fills with \"declined\" warnings.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.82",
            new DateOnly(2026, 9, 29),
            Features: [],
            Fixes:
            [
                new NoteItem("Xbox Mythic group data with a repeated group saves correctly and invents no extra members.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.81",
            new DateOnly(2026, 9, 29),
            Features: [],
            Fixes:
            [
                new NoteItem("An empty answer from Xbox Live no longer hides Mythic group data OpenXBL already sent.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.80",
            new DateOnly(2026, 9, 29),
            Features: [],
            Fixes:
            [
                new NoteItem("An unlock with an Xbox game open no longer shrinks a short-list game's total (like Gears of War 4).", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.79",
            new DateOnly(2026, 9, 29),
            Features: [],
            Fixes: [],
            Improvements:
            [
                new NoteItem("A failed Xbox Mythic group check waits an hour before asking again.", InTesting: true),
            ]),
        new ReleaseNote(
            "0.55.78",
            new DateOnly(2026, 9, 29),
            Features: [],
            Fixes:
            [
                new NoteItem("A busy app database while loading Steam shows a message instead of closing the app.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.77",
            new DateOnly(2026, 9, 29),
            Features: [],
            Fixes:
            [
                new NoteItem("Disconnecting Steam mid-game clears Now playing and stops its session timer.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.76",
            new DateOnly(2026, 9, 29),
            Features: [],
            Fixes:
            [
                new NoteItem("Opening a Steam game while Refresh library is running no longer cancels the refresh.", InTesting: true),
            ],
            Improvements: []),
        // 0.55.67–0.55.74 — the eight lines the owner approved at the 0.55.75 publish build
        // (27 September 2026, "Use these"): the code review's easy tier, first part.
        new ReleaseNote(
            "0.55.74",
            new DateOnly(2026, 9, 27),
            Features: [],
            Fixes:
            [
                new NoteItem("DLC group names are no longer borrowed from a sequel, only from the same game or an edition of it.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.73",
            new DateOnly(2026, 9, 27),
            Features: [],
            Fixes: [],
            Improvements:
            [
                new NoteItem("The DLC sorter opens faster on games with lots of DLC.", InTesting: true),
            ]),
        new ReleaseNote(
            "0.55.72",
            new DateOnly(2026, 9, 27),
            Features: [],
            Fixes: [],
            Improvements:
            [
                new NoteItem("The DLC sorter checks the store for new DLC once a day while the app stays open.", InTesting: true),
            ]),
        new ReleaseNote(
            "0.55.71",
            new DateOnly(2026, 9, 27),
            Features: [],
            Fixes:
            [
                new NoteItem("An odd DLC date from the Steam store can no longer close the app.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.70",
            new DateOnly(2026, 9, 27),
            Features: [],
            Fixes: [],
            Improvements:
            [
                new NoteItem("A failed Steam artwork re-check is now logged instead of lost.", InTesting: true),
            ]),
        new ReleaseNote(
            "0.55.69",
            new DateOnly(2026, 9, 27),
            Features: [],
            Fixes:
            [
                new NoteItem("The \"click to sort\" pop-up opens the DLC sorter for the game you already have open.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.68",
            new DateOnly(2026, 9, 27),
            Features: [],
            Fixes:
            [
                new NoteItem("RPCS3 now counts in Mark all read, the update warning and recap card names.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.67",
            new DateOnly(2026, 9, 27),
            Features: [],
            Fixes:
            [
                new NoteItem("One game Steam refuses no longer stops the background achievement check or shows the private-profile message.", InTesting: true),
            ],
            Improvements: []),
        // 0.55.48–0.55.65 — the eighteen lines the owner approved at the 0.55.66 publish build
        // (27 September 2026, "Use these"): the code review's hard and medium tiers and the RPCS3 race.
        new ReleaseNote(
            "0.55.65",
            new DateOnly(2026, 9, 27),
            Features: [],
            Fixes:
            [
                new NoteItem("RPCS3 trophies are now announced exactly once, even if you save Settings while one arrives.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.64",
            new DateOnly(2026, 9, 27),
            Features: [],
            Fixes:
            [
                new NoteItem("Clicking RPCS3's own window during a game no longer ends the session.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.63",
            new DateOnly(2026, 9, 27),
            Features: [],
            Fixes:
            [
                new NoteItem("RPCS3 tracking now starts by itself once its drive is ready, checking quietly every minute.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.62",
            new DateOnly(2026, 9, 27),
            Features: [],
            Fixes:
            [
                new NoteItem("With Close to tray on, Restore backup now closes the app fully so the restore applies.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.61",
            new DateOnly(2026, 9, 27),
            Features: [],
            Fixes: [],
            Improvements:
            [
                new NoteItem("RPCS3 trophy pictures are now read only from the RPCS3 folder you chose in Settings.", InTesting: true),
            ]),
        new ReleaseNote(
            "0.55.60",
            new DateOnly(2026, 9, 27),
            Features: [],
            Fixes:
            [
                new NoteItem("Recap card dates and exported file names now use your local time instead of UTC.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.59",
            new DateOnly(2026, 9, 27),
            Features: [],
            Fixes:
            [
                new NoteItem("One refused PlayStation sign-in no longer raises the \"connection expired\" banner; it clears once a sign-in works.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.58",
            new DateOnly(2026, 9, 27),
            Features: [],
            Fixes:
            [
                new NoteItem("The recap card on screen now updates when its real name and art arrive, so Export saves the right card.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.57",
            new DateOnly(2026, 9, 27),
            Features: [],
            Fixes:
            [
                new NoteItem("The Changes button now appears the first time you open a game whose achievement list changed.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.56",
            new DateOnly(2026, 9, 27),
            Features: [],
            Fixes:
            [
                new NoteItem("Updating now replaces only the app's own exe, keeping its name, and never overwrites other files beside it.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.55",
            new DateOnly(2026, 9, 27),
            Features: [],
            Fixes:
            [
                new NoteItem("If a start with Windows fails, the app now opens and shows the error instead of sitting silently in the tray.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.54",
            new DateOnly(2026, 9, 27),
            Features: [],
            Fixes:
            [
                new NoteItem("A missing settings file is now restored from its backup automatically, and the app tells you once.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.53",
            new DateOnly(2026, 9, 27),
            Features: [],
            Fixes:
            [
                new NoteItem("Saving Settings while another program has the file open no longer closes the app; press Save again.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.52",
            new DateOnly(2026, 9, 27),
            Features: [],
            Fixes:
            [
                new NoteItem("A damaged Steam stats file on this PC can no longer crash the app when that game starts.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.51",
            new DateOnly(2026, 9, 27),
            Features: [],
            Fixes:
            [
                new NoteItem("Achievements earned while the app was closed no longer pop up, ping or raise the window; they still show in the history.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.50",
            new DateOnly(2026, 9, 27),
            Features: [],
            Fixes:
            [
                new NoteItem("The \"Mythic\" pop-up no longer fires early when a game update has added achievements.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.49",
            new DateOnly(2026, 9, 27),
            Features: [],
            Fixes:
            [
                new NoteItem("A Settings save or closing the app can no longer leave the Xbox real-time sign-in needing a reconnect.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.48",
            new DateOnly(2026, 9, 27),
            Features: [],
            Fixes: [],
            Improvements:
            [
                new NoteItem("The app no longer pauses when it starts or when you save a platform setting; the cache check now runs in the background.", InTesting: true),
            ]),
        // 0.55.34–0.55.46 — the thirteen lines the owner approved at the 0.55.47 publish build
        // (26 September 2026, "Use these"): the STO-20 fix and the code-review fixes.
        new ReleaseNote(
            "0.55.46",
            new DateOnly(2026, 9, 26),
            Features: [],
            Fixes:
            [
                new NoteItem("Pausing Xbox auto-sync now keeps real-time unlock pop-ups working, with no OpenXBL requests.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.45",
            new DateOnly(2026, 9, 26),
            Features: [],
            Fixes:
            [
                new NoteItem("Saving Settings as the Xbox real-time connection opened could leave Xbox tracking stuck until a restart. Fixed.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.44",
            new DateOnly(2026, 9, 26),
            Features: [],
            Fixes:
            [
                new NoteItem("Xbox real-time unlocks back off when the connection keeps dropping, and the Mythic star can no longer be lost to a late answer.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.43",
            new DateOnly(2026, 9, 26),
            Features: [],
            Fixes:
            [
                new NoteItem("One Steam game refused as \"not public\" no longer stops Steam tracking for every game.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.42",
            new DateOnly(2026, 9, 26),
            Features: [],
            Fixes: [],
            Improvements:
            [
                new NoteItem("Xbox apps with no achievements stop being checked after three empty answers, saving the OpenXBL allowance.", InTesting: true),
            ]),
        new ReleaseNote(
            "0.55.41",
            new DateOnly(2026, 9, 26),
            Features: [],
            Fixes:
            [
                new NoteItem("The Changes history no longer records a hidden achievement's description going blank and back as a change.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.40",
            new DateOnly(2026, 9, 26),
            Features: [],
            Fixes:
            [
                new NoteItem("Steam local mode: the first play of a game on a PC records old achievements quietly instead of popping each one up.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.39",
            new DateOnly(2026, 9, 26),
            Features: [],
            Fixes:
            [
                new NoteItem("Steam local mode no longer cuts a game's total to what your PC lists, so a game can't look complete early.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.38",
            new DateOnly(2026, 9, 26),
            Features: [],
            Fixes:
            [
                new NoteItem("A Steam game with an unknown count reads \"? / 45\" on its recap cards, never \"0 / 45\" with a ring.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.37",
            new DateOnly(2026, 9, 26),
            Features: [],
            Fixes:
            [
                new NoteItem("A Steam unlock now moves its game's count even when that game isn't open in the app, so its recap counts it.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.36",
            new DateOnly(2026, 9, 26),
            Features: [],
            Fixes: [],
            Improvements:
            [
                new NoteItem("The Recap tab stays quick however many sessions you've played: it builds only the card on screen.", InTesting: true),
            ]),
        new ReleaseNote(
            "0.55.35",
            new DateOnly(2026, 9, 26),
            Features: [],
            Fixes:
            [
                new NoteItem("Updating through the Update button, or signing out of Windows, now finishes the app's tidy-up so nothing is left half-saved.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.55.34",
            new DateOnly(2026, 9, 26),
            Features: [],
            Fixes:
            [
                new NoteItem("Exiting from the tray, or Windows signing out, during the start-up wait no longer erases your saved settings and accounts.", InTesting: true),
            ],
            Improvements: []),
        // 0.55.31–0.55.32 — the two lines the owner approved at the 0.55.33 publish build
        // (25 September 2026, "add both lines"); trimmed to the 160-character limit.
        new ReleaseNote(
            "0.55.32",
            new DateOnly(2026, 9, 25),
            Features:
            [
                new NoteItem("Start with Windows can wait 1 to 5 minutes before the app starts, idle in the tray, so the rest of your sign-in gets a head start. Manual launches never wait.", InTesting: true),
            ],
            Fixes: [],
            Improvements: []),
        new ReleaseNote(
            "0.55.31",
            new DateOnly(2026, 9, 24),
            Features: [],
            Fixes:
            [
                new NoteItem("A recap card with a long game name no longer cuts off its last line: the card measures itself and makes room before trimming anything.", InTesting: true),
            ],
            Improvements: []),
        // 0.55.28–0.55.29 — the two lines the owner approved at the 0.55.30 publish build
        // (24 September 2026, "Add both lines"); trimmed to the 160-character limit.
        new ReleaseNote(
            "0.55.29",
            new DateOnly(2026, 9, 24),
            Features:
            [
                new NoteItem("Ready for Xbox's Mythic achievement: row star, original-game bar, Required for Mythic filter, card word and toast. Nothing shows until Xbox turns it on.", InTesting: true),
            ],
            Fixes: [],
            Improvements: []),
        new ReleaseNote(
            "0.55.28",
            new DateOnly(2026, 9, 24),
            Features:
            [
                new NoteItem("Groundwork for Xbox's Mythic achievement: the app asks Xbox Live for the group data and keeps it. Nothing visible yet.", InTesting: true),
            ],
            Fixes: [],
            Improvements: []),
        // 0.55.22–0.55.26 — the five lines the owner approved at the 0.55.27 publish build
        // (23 September 2026, "Add all five lines"); each build had shipped without one.
        new ReleaseNote(
            "0.55.26",
            new DateOnly(2026, 9, 23),
            Features:
            [
                new NoteItem("A Changes button above a game's list records renamed, re-described, removed and added achievements.", InTesting: true),
            ],
            Fixes: [],
            Improvements: []),
        new ReleaseNote(
            "0.55.25",
            new DateOnly(2026, 9, 23),
            Features:
            [
                new NoteItem("Right-click an RPCS3 trophy set to link it to its game by hand, or unlink it.", InTesting: true),
            ],
            Fixes: [],
            Improvements: []),
        new ReleaseNote(
            "0.55.24",
            new DateOnly(2026, 9, 23),
            Features: [],
            Fixes: [],
            Improvements:
            [
                new NoteItem("The tray's Sync now also rescans RPCS3.", InTesting: true),
            ]),
        new ReleaseNote(
            "0.55.23",
            new DateOnly(2026, 9, 23),
            Features:
            [
                new NoteItem("RPCS3 has its own Stats filter, totals row, chart share, and can be picked for a goal.", InTesting: true),
            ],
            Fixes: [],
            Improvements: []),
        new ReleaseNote(
            "0.55.22",
            new DateOnly(2026, 9, 22),
            Features: [],
            Fixes:
            [
                new NoteItem("Settings tabs fit one row again.", InTesting: true),
            ],
            Improvements: []),

        // 0.55.20 — RPCS3 rung 6: sessions and the recap cards. Wording confirmed by the owner at
        // the 0.55.21 publish build (22 September 2026).
        new ReleaseNote(
            "0.55.20",
            new DateOnly(2026, 9, 22),
            Features:
            [
                new NoteItem("RPCS3 play sessions: a session line while you play, a recap card after you quit, and a Game recap button on the RPCS3 tab.", InTesting: true),
            ],
            Fixes: [],
            Improvements: []),

        // 0.55.19 — RPCS3 rung 5b: play time from RPCS3's own persistent_settings.dat.
        new ReleaseNote(
            "0.55.19",
            new DateOnly(2026, 9, 22),
            Features:
            [
                new NoteItem("RPCS3 play time and last played come from RPCS3's own record: the hours line fills in and the list orders by last played once a game stops.", InTesting: true),
            ],
            Fixes: [],
            Improvements: []),

        // 0.55.18 — the banner's View button (the stub recorded at 0.55.14) and the now-playing toast.
        new ReleaseNote(
            "0.55.18",
            new DateOnly(2026, 9, 22),
            Features: [],
            Fixes: [],
            Improvements:
            [
                new NoteItem("The RPCS3 Now playing banner has a View button, and a now-playing toast appears once per session; clicking it opens the game.", InTesting: true),
            ]),

        // 0.55.17 — RPCS3 joins the shared unlock history (owner report the same evening).
        new ReleaseNote(
            "0.55.17",
            new DateOnly(2026, 9, 22),
            Features:
            [
                new NoteItem("RPCS3 trophies now appear in the unlock history, the Stats calendar and the while-you-were-away digest, as their own platform.", InTesting: true),
            ],
            Fixes: [],
            Improvements: []),

        // 0.55.16 — RPCS3 rung 4 plus the naming half of rung 5, pulled forward on the owner's
        // report the same evening that Wolverine still read "Wolverine Trophies".
        new ReleaseNote(
            "0.55.16",
            new DateOnly(2026, 9, 21),
            Features:
            [
                new NoteItem("RPCS3 trophies now pop up as you earn them, and the tab shows a Now playing banner while a game runs.", InTesting: true),
            ],
            Fixes: [],
            Improvements:
            [
                new NoteItem("RPCS3 games get their real names (\"X-Men Origins: Wolverine\", not \"Wolverine Trophies\") a few seconds after the game starts.", InTesting: true),
            ]),

        // 0.55.15 — the first-run wizard offers RPCS3 (rung 3c; his pick A of two layout mocks).
        new ReleaseNote(
            "0.55.15",
            new DateOnly(2026, 9, 21),
            Features: [],
            Fixes: [],
            Improvements:
            [
                new NoteItem("First-run setup now offers RPCS3 beside Steam, Xbox and PlayStation: pick the folder that holds rpcs3.exe.", InTesting: true),
            ]),

        // 0.55.14 — the RPCS3 tab (owner request 21 September 2026; rung 3b of 7). The first
        // RPCS3 build with anything to see, so the first with a line.
        new ReleaseNote(
            "0.55.14",
            new DateOnly(2026, 9, 21),
            Features:
            [
                new NoteItem("New RPCS3 tab: choose your RPCS3 folder in Settings to see the trophies you earn in the PS3 emulator. Popups, play time and recaps are still to come.", InTesting: true),
            ],
            Fixes: [],
            Improvements: []),

        // 0.55.10 — "Hide platforms that are not set up" (owner request 21 September 2026, built
        // on his "Yes, build it" the same day), and the Steam connect overlay moved into its tab.
        new ReleaseNote(
            "0.55.10",
            new DateOnly(2026, 9, 21),
            Features:
            [
                new NoteItem("New Settings option, \"Hide platforms that are not set up\": only the platforms you have connected get a tab. Off by default.", InTesting: true),
            ],
            Fixes:
            [
                new NoteItem("The \"Connect your Steam account\" prompt no longer covers the whole window, so Xbox and PlayStation work without Steam set up.", InTesting: true),
            ],
            Improvements: []),

        // 0.55.9 — per-stage timing inside the Xbox library sync (owner request queued
        // 14 August 2026, started on his "Let's do 1 and 2", 20 September 2026).
        new ReleaseNote(
            "0.55.9",
            new DateOnly(2026, 9, 20),
            Features: [],
            Fixes: [],
            Improvements:
            [
                new NoteItem("The diagnostics log now says how long each part of an Xbox library sync took, so a slow sync can be traced to the part that was slow.", InTesting: true),
            ]),

        // 0.55.8 — Steam play time follows a game that ran (owner report 20 September 2026:
        // "9.6 h total" beside Steam's 11.8 after a day's play, the app open in the tray).
        new ReleaseNote(
            "0.55.8",
            new DateOnly(2026, 9, 20),
            Features: [],
            Fixes:
            [
                new NoteItem("A Steam game's hours now update shortly after you close it, and on its Refresh button, instead of waiting for a restart or Refresh library.", InTesting: true),
            ],
            Improvements: []),

        // 0.55.7 — the recap key migration (User Request 6's second half, queued 23 August 2026,
        // started on the owner's word 18 September 2026).
        new ReleaseNote(
            "0.55.7",
            new DateOnly(2026, 9, 18),
            Features: [],
            Fixes:
            [
                new NoteItem("An older recap saved under a temporary \"now playing\" id is filed with its game in the Recap tab, when exactly one game in your library has that name.", InTesting: true),
            ],
            Improvements: []),

        // 0.55.5 — check for updates now (owner request 18 September 2026: "can we also add a
        // 'check now' update button, whether that be in settings or in the system tray menu";
        // his picks: both, and a tray find opens the window).
        new ReleaseNote(
            "0.55.5",
            new DateOnly(2026, 9, 18),
            Features:
            [
                new NoteItem("Check for updates whenever you like: \"Check for updates\" on the tray icon's menu, or \"Check now\" under Updates folder in Settings."),
            ],
            Fixes: [],
            Improvements: []),

        // 0.55.4 — the Update button is looked for the moment the Updates folder is chosen or
        // cleared (owner report 18 September 2026, his first live test: it only showed after a
        // restart).
        new ReleaseNote(
            "0.55.4",
            new DateOnly(2026, 9, 18),
            Features: [],
            Fixes:
            [
                new NoteItem("Choosing the Updates folder shows the Update button straight away instead of after a restart or a ten-minute wait."),
            ],
            Improvements: []),

        // 0.55.3 — Steam privacy guidance (owner request 28 August 2026, wording approved
        // 18 September 2026): the wizard asks for Public and names local mode, a persistent
        // banner replaces the status-bar line that got overwritten, and the privacy wording
        // survives "nothing is cached".
        new ReleaseNote(
            "0.55.3",
            new DateOnly(2026, 9, 18),
            Features: [],
            Fixes:
            [
                new NoteItem("A Steam game refused for privacy keeps that explanation instead of \"nothing is cached\", and a bug report's uptime lines are labelled correctly.", InTesting: true),
            ],
            Improvements:
            [
                new NoteItem("Steam setup explains the Game details setting and local mode up front, and a banner on the Steam tab stays up when a private profile stops the sync.", InTesting: true),
            ]),

        // 0.55.2 — the Updates folder (owner request 17 September 2026, once the app was public:
        // "have the user set the folder where they have downloaded it to and the app detects it and
        // can update for them").
        new ReleaseNote(
            "0.55.2",
            new DateOnly(2026, 9, 17),
            Features:
            [
                new NoteItem("Settings has an Updates folder: point it at where you download new builds and an Update button appears at the top when a newer one is there."),
            ],
            Fixes: [],
            Improvements: []),

        // 0.55.1 — the system tray (owner request 17 September 2026: "add the ability for this app
        // to be in the system tray").
        new ReleaseNote(
            "0.55.1",
            new DateOnly(2026, 9, 17),
            Features:
            [
                new NoteItem("A system tray icon with Open, Sync now and Exit; a new Settings option keeps the app running in the tray when you close the window."),
            ],
            Fixes: [],
            Improvements:
            [
                new NoteItem("Start with Windows now starts the app hidden in the tray instead of opening the window at sign-in."),
            ]),

        // 0.54.60 — the status-bar sync ages start from the cache (owner-reported 15 September 2026:
        // every launch said "Last achievement sync: never" while the Health page knew).
        new ReleaseNote(
            "0.54.60",
            new DateOnly(2026, 9, 15),
            Features: [],
            Fixes:
            [
                new NoteItem("The platform ages at the bottom left no longer say \"Last achievement sync: never\" after a launch; they start from the last time the app actually checked."),
            ],
            Improvements: []),

        // 0.54.59 — the "Last backup" line had drifted below the screenshot folder (owner-reported
        // 15 September 2026, with a screenshot).
        new ReleaseNote(
            "0.54.59",
            new DateOnly(2026, 9, 15),
            Features: [],
            Fixes:
            [
                new NoteItem("The \"Last backup\" line in Settings sits under the backup row again instead of below the screenshot folder."),
            ],
            Improvements: []),

        // 0.54.58 — every entry cut to one line (owner, 15 September 2026, on the 0.54.57 dialog).
        new ReleaseNote(
            "0.54.58",
            new DateOnly(2026, 9, 15),
            Features: [],
            Fixes: [],
            Improvements:
            [
                new NoteItem("What's new entries are now one line each; the full detail is in the CHANGELOG beside the app."),
            ]),

        // 0.54.56 — an unchanged credential was re-encrypted on every Save (owner-reported
        // 15 September 2026 on the 0.54.55 publish build: "Still slow"; the log named the cause).
        new ReleaseNote(
            "0.54.56",
            new DateOnly(2026, 9, 15),
            Features: [],
            Fixes:
            [
                new NoteItem("A credential you did not change is no longer re-encrypted on every Save, so the quick Save below really is quick.", InTesting: true),
            ],
            Improvements: []),

        // 0.54.55 — a Save of an app-only setting reloaded every platform (owner-reported
        // 15 September 2026 on the 0.54.54 publish build; his design: nothing changed, nothing
        // reconfigured).
        new ReleaseNote(
            "0.54.55",
            new DateOnly(2026, 9, 15),
            Features: [],
            Fixes:
            [
                new NoteItem("Saving app-only settings no longer reloads every platform, so the Settings button is back in a second. Platform changes still reload as before."),
            ],
            Improvements: []),

        // 0.54.54 — Start with Windows (owner request 14 September 2026; his decisions 15 September:
        // a normal window, and only the published build registers itself).
        new ReleaseNote(
            "0.54.54",
            new DateOnly(2026, 9, 15),
            Features:
            [
                new NoteItem("Start with Windows: a new option in App Settings opens the app as a normal window when you sign in.", InTesting: true),
            ],
            Fixes: [],
            Improvements: []),

        // 0.54.53 — big achievement lists stalled the app (owner-reported 7 September 2026 on
        // Idle Slayer's 651 achievements, and Halo MCC on Xbox; measured 8 September).
        new ReleaseNote(
            "0.54.53",
            new DateOnly(2026, 9, 8),
            Features: [],
            Fixes:
            [
                new NoteItem("Games with hundreds of achievements no longer freeze the app for seconds when opened."),
            ],
            Improvements: []),

        // 0.54.52 — the DLC sorter's Xbox stage (queued at the 7 September 2026 close; his
        // "let's do sorter stage 2 on Xbox" on 8 September; no schema bump).
        new ReleaseNote(
            "0.54.52",
            new DateOnly(2026, 9, 8),
            Features:
            [
                new NoteItem("Sort an Xbox game's achievements into DLC groups, with names suggested from the game's Steam listing.", InTesting: true),
            ],
            Fixes: [],
            Improvements: []),

        // 0.54.51 — the recap card's all-time tiles ran off the card's edge (owner-reported
        // 8 September 2026 on Halo MCC: "82 h 14 mi").
        new ReleaseNote(
            "0.54.51",
            new DateOnly(2026, 9, 8),
            Features: [],
            Fixes:
            [
                new NoteItem("The recap card's all-time figures shrink to fit instead of running off the card."),
            ],
            Improvements: []),

        // 0.54.50 — Xbox progress reads the requirement's rule (owner-found 8 September 2026 on
        // Halo: The Master Chief Collection; probe-settled the same day); schema v20.
        new ReleaseNote(
            "0.54.50",
            new DateOnly(2026, 9, 8),
            Features: [],
            Fixes:
            [
                new NoteItem("Xbox progress bars follow the achievement's own rule: par times fill only once under par, and many-part achievements count parts met.", InTesting: true),
            ],
            Improvements: []),

        // 0.54.49 — an Xbox One title with fewer listed achievements than its history counts was
        // called an Xbox 360 list and cost two calls per open (owner-found 8 September 2026).
        new ReleaseNote(
            "0.54.49",
            new DateOnly(2026, 9, 8),
            Features: [],
            Fixes:
            [
                new NoteItem("An Xbox One game with fewer listed achievements than its history counts is no longer called an Xbox 360 list, and no longer costs two extra requests."),
            ],
            Improvements: []),

        // 0.54.48 — the sorter orders the groups (his ask, 8 September 2026: the oldest DLC at the
        // top, the newest at the bottom, done in the popup); schema v19.
        new ReleaseNote(
            "0.54.48",
            new DateOnly(2026, 9, 8),
            Features:
            [
                new NoteItem("The DLC sorter's sections have up and down arrows, and the order you confirm is the order the list shows the groups.", InTesting: true),
            ],
            Fixes: [],
            Improvements: []),

        // 0.54.47 — the sorter's rows: zebra (his pick A), A to Z, a find box (his ask on
        // Borderlands 4's 63 rows), and no blank tooltip (all 8 September 2026).
        new ReleaseNote(
            "0.54.47",
            new DateOnly(2026, 9, 8),
            Features: [],
            Fixes:
            [
                new NoteItem("Hovering an achievement in the DLC sorter no longer shows an empty tooltip."),
            ],
            Improvements:
            [
                new NoteItem("The DLC sorter's rows are striped, sorted A to Z, and filtered by a Find box."),
            ]),

        // 0.54.46 — a Steam store that does not answer no longer opens a blank sorter, and the
        // store's answers are kept for the session (the watch item from 0.54.41's silent miss).
        new ReleaseNote(
            "0.54.46",
            new DateOnly(2026, 9, 8),
            Features: [],
            Fixes:
            [
                new NoteItem("The DLC sorter no longer opens empty when the Steam store does not answer; it says so and logs it.", InTesting: true),
            ],
            Improvements:
            [
                new NoteItem("The sorter remembers the store's answers for the session, so reopening it for the same game is instant.", InTesting: true),
            ]),

        // 0.54.45 — the game-row sorter covers the whole game minus named groups (owner decision,
        // 8 September 2026, after Borderlands 4's older achievements "vanished" once a batch existed).
        new ReleaseNote(
            "0.54.45",
            new DateOnly(2026, 9, 8),
            Features: [],
            Fixes:
            [
                new NoteItem("Sort into DLC groups from a game's right-click now covers every achievement not yet in a named group, not only the newest batch.", InTesting: true),
            ],
            Improvements: []),

        // 0.54.44 — the sorter's sections can be removed, and X or Not now no longer ends the
        // automatic offer (owner reports and decisions, 8 September 2026; schema v18).
        new ReleaseNote(
            "0.54.44",
            new DateOnly(2026, 9, 8),
            Features: [],
            Fixes:
            [
                new NoteItem("Sections in the DLC sorter can be removed with the \u00d7 on their header.", InTesting: true),
                new NoteItem("Closing the DLC sorter with X or Not now no longer ends the offer; it returns next time until you Confirm or press Don't ask for this game.", InTesting: true),
            ],
            Improvements: []),

        // 0.54.43 — a dropdown's closed box showed the item's type name wherever the box was told
        // which property to display (owner-reported 8 September 2026: the sorter's move boxes).
        new ReleaseNote(
            "0.54.43",
            new DateOnly(2026, 9, 8),
            Features: [],
            Fixes:
            [
                new NoteItem("Dropdown boxes show their chosen entry again instead of a line of internal text.", InTesting: true),
            ],
            Improvements: []),

        // 0.54.42 — the DLC sorter on Steam (the owner's design, 7 September 2026: one section per
        // suggested DLC, achievements pre-placed where the evidence allows, Confirm applies them all).
        new ReleaseNote(
            "0.54.42",
            new DateOnly(2026, 9, 7),
            Features:
            [
                new NoteItem("Sort a Steam game's achievements into DLC groups: new achievements are placed by the store's DLC releases, and nothing changes until you Confirm."),
            ],
            Fixes: [],
            Improvements: []),

        // 0.54.41 — the store DLC-name suggestion looked up the OLDEST eight DLC entries (the store
        // lists them newest first), so a game with more than eight got no suggestion (owner-reported
        // 7 September 2026 on Dead by Daylight).
        new ReleaseNote(
            "0.54.41",
            new DateOnly(2026, 9, 7),
            Features: [],
            Fixes:
            [
                new NoteItem("Renaming a new Title Update group suggests the DLC's name again for games with many DLC packs.", InTesting: true),
            ],
            Improvements: []),

        // 0.54.40 — the filter row as buttons (owner request 7 September 2026; his pick: the selected
        // one tinted and outlined in the accent).
        new ReleaseNote(
            "0.54.40",
            new DateOnly(2026, 9, 7),
            Features: [],
            Fixes: [],
            Improvements:
            [
                new NoteItem("The All, Locked, Unlocked and Pinned filters are now buttons, the selected one outlined in your accent colour.", InTesting: true),
            ]),

        // 0.54.39 — the Game recap button moves to the game's own line (owner-reported 7 September
        // 2026: beside Tags it widened the button column and pushed the hours line out of place).
        new ReleaseNote(
            "0.54.39",
            new DateOnly(2026, 9, 7),
            Features: [],
            Fixes:
            [
                new NoteItem("The Game recap button sits after the progress bar, and the play-time figures are back where they were."),
            ],
            Improvements: []),

        // 0.54.38 — the game recap card's rows stack the label over the value (owner-reported on the
        // first live card, 7 September 2026: "5 September 2026" ran into "Last unlock").
        new ReleaseNote(
            "0.54.38",
            new DateOnly(2026, 9, 7),
            Features: [],
            Fixes:
            [
                new NoteItem("On the game recap card each label sits above its value, so long dates and large scores no longer overlap."),
            ],
            Improvements: []),

        // 0.54.37 — the game recap card (owner request 5 September 2026, designed 7 September over
        // five mock rounds: layout D, "Game recap" beside Tags, shown in an overlay).
        new ReleaseNote(
            "0.54.37",
            new DateOnly(2026, 9, 7),
            Features:
            [
                new NoteItem("Game recap: a shareable card for any game, with completion, unlocks, play time and first and last unlock. Copy it or save it as a PNG."),
            ],
            Fixes: [],
            Improvements: []),

        // 0.54.36 — "which game are you playing?" (the owner's design, 5 September 2026: a popup to
        // settle the one case presence cannot — two titles both confirmed active at once).
        new ReleaseNote(
            "0.54.36",
            new DateOnly(2026, 9, 5),
            Features:
            [
                new NoteItem("When Xbox lists two games as active, a popup asks which one you are playing, and the banner offers a switch.", InTesting: true),
            ],
            Fixes: [],
            Improvements: []),

        // 0.54.35 — the primary among several active Xbox titles (owner-reported 5 September 2026:
        // a closed title re-listed by presence stole the banner and split his session).
        new ReleaseNote(
            "0.54.35",
            new DateOnly(2026, 9, 5),
            Features: [],
            Fixes:
            [
                new NoteItem("When Xbox lists two games at once the app follows the one you started most recently; a one-check flicker no longer takes over the banner.", InTesting: true),
            ],
            Improvements: []),

        // 0.54.34 — the recap card follows the palette (owner decision, 5 September 2026: a dark
        // background gives a dark card, a light one a light card), and redraws after a colour change.
        new ReleaseNote(
            "0.54.34",
            new DateOnly(2026, 9, 5),
            Features: [],
            Fixes: [],
            Improvements:
            [
                new NoteItem("Session summary cards follow your theme, light or dark, and redraw when you change a colour."),
            ]),

        // 0.54.33 — the recap heal after every library sync (User Request 5 of 23 August
        // 2026; his shape on 5 September: "automatic after each sync").
        new ReleaseNote(
            "0.54.33",
            new DateOnly(2026, 9, 5),
            Features: [],
            Fixes: [],
            Improvements:
            [
                new NoteItem("Session summaries refresh after a library Sync, so a card waiting for play time or artwork no longer needs a restart."),
            ]),

        // 0.54.32 — Xbox artwork at discovery (owner direction, 5 September 2026: box art
        // "without doing a full account sync"; probes found OpenXBL's marketplace/title lookup).
        new ReleaseNote(
            "0.54.32",
            new DateOnly(2026, 9, 5),
            Features: [],
            Fixes:
            [
                new NoteItem("An Xbox game you play for the first time gets its artwork straight away; games already missing artwork are filled in after your next Sync."),
            ],
            Improvements: []),

        // 0.54.31 — the sweep behind the brightness rule: every themed brush reference is
        // live, so the Settings preview flips the text too, not only the panels.
        new ReleaseNote(
            "0.54.31",
            new DateOnly(2026, 9, 5),
            Features: [],
            Fixes: [],
            Improvements:
            [
                new NoteItem("Colour changes in Settings now preview in full as you pick them, text included, with no restart needed."),
            ]),

        // 0.54.30 — light mode by the brightness rule (owner decision, 5 September 2026:
        // "Brightness rule, do the dialogs first then light mode today"; his reason: anyone
        // wanting a light theme "would not be able to read any of the text").
        new ReleaseNote(
            "0.54.30",
            new DateOnly(2026, 9, 5),
            Features:
            [
                new NoteItem("Light backgrounds now work: a light colour switches the text and accents to readable dark versions. A Light swatch is there to try."),
            ],
            Fixes: [],
            Improvements: []),

        // 0.54.29 — tooltips and dialogs draw the theme (owner, 5 September 2026, on seeing
        // the new completion hover as Windows' white box: "any future tooltips or pop up or
        // whatever default to the theme of the app"). The native message boxes go too.
        new ReleaseNote(
            "0.54.29",
            new DateOnly(2026, 9, 5),
            Features: [],
            Fixes: [],
            Improvements:
            [
                new NoteItem("Tooltips and the app's own messages match the theme, and message buttons say what they do, such as Restore or Delete."),
            ]),

        // 0.54.28 — account completion as its own column (owner request, 31 August 2026,
        // designed 5 September from five rounds of mocks against PSNProfiles and
        // TrueAchievements: "Account overview", the trophy header, a bar with the figure to
        // two decimals, the hover on the bar alone, "Completed games").
        new ReleaseNote(
            "0.54.28",
            new DateOnly(2026, 9, 5),
            Features: [],
            Fixes: [],
            Improvements:
            [
                new NoteItem("The Stats totals table is now Account overview, with a completion column; hover its bar for the unlocks to the next whole percent."),
            ]),

        // 0.54.26 — the Microsoft Store on the console (owner report, 4 September 2026:
        // "Now playing: Microsoft Store on Xbox Series X"), the third companion title.
        new ReleaseNote(
            "0.54.26",
            new DateOnly(2026, 9, 4),
            Features: [],
            Fixes:
            [
                new NoteItem("The Microsoft Store no longer shows up as a game you are playing on the console."),
            ],
            Improvements: []),

        // 0.54.25 — the session browser IS the Recap tab (his words, on seeing 0.54.24:
        // "have the new design be the main recap page? as it looks a bit crap as the
        // old one now"; his pick from two mocks: "A. Three columns only").
        new ReleaseNote(
            "0.54.25",
            new DateOnly(2026, 9, 4),
            Features: [],
            Fixes: [],
            Improvements:
            [
                new NoteItem("The Recap tab is now the session browser itself: games on the left, that game's sessions beside them, the card on the right."),
            ]),

        // 0.54.24 — the recap archive rework (owner pick from three rendered mocks,
        // 4 September 2026: "A. Three columns"). The game list had no height cap and
        // sat above the card, so 15+ games pushed the card off screen.
        new ReleaseNote(
            "0.54.24",
            new DateOnly(2026, 9, 4),
            Features: [],
            Fixes: [],
            Improvements:
            [
                new NoteItem("The recap Archive lays out as three columns, each scrolling on its own, so the card stays on screen."),
            ]),

        // 0.54.23 — his same-day correction: 0.54.22 mixed unlocks in with the
        // locked rows; they belong at the bottom, both blocks by players.
        new ReleaseNote(
            "0.54.23",
            new DateOnly(2026, 9, 4),
            Features: [],
            Fixes:
            [
                new NoteItem("Under the All filter, unlocked achievements sit below the locked ones again, both from most common to rarest."),
            ],
            Improvements: []),

        // 0.54.22 — one fixed sort whatever the filter meant "All" inherited the
        // progress-first buckets; the ordering now follows the mode.
        new ReleaseNote(
            "0.54.22",
            new DateOnly(2026, 9, 4),
            Features: [],
            Fixes:
            [
                new NoteItem("The All filter lists achievements from most common to rarest, pinned first; Locked keeps closest-first ordering."),
            ],
            Improvements: []),

        // 0.54.21 — the sweep's one casualty: the two row lines using the
        // hide-when-empty style vanished, because Emoji.Wpf shadows Text and
        // the style's trigger read the base property (probe-proven).
        new ReleaseNote(
            "0.54.21",
            new DateOnly(2026, 8, 31),
            Features: [],
            Fixes:
            [
                new NoteItem("The Gamerscore and trophy tier lines on each achievement, hidden by mistake when the emoji went colourful, are back."),
            ],
            Improvements: []),

        // 0.54.20 — the wider sweep (his "yes do the wider sweep so all emojis
        // are in colour"): every authored emoji surface renders through
        // Emoji.Wpf, not just the tag surfaces.
        new ReleaseNote(
            "0.54.20",
            new DateOnly(2026, 8, 31),
            Features: [],
            Fixes: [],
            Improvements:
            [
                new NoteItem("All of the app's own emoji now show in colour."),
            ]),

        // 0.54.19 — colour emoji on the tag surfaces via Emoji.Wpf (his pick from
        // the spike screenshot; WPF's own text stack draws emoji as outlines).
        new ReleaseNote(
            "0.54.19",
            new DateOnly(2026, 8, 31),
            Features: [],
            Fixes: [],
            Improvements:
            [
                new NoteItem("The tag icons in the right-click menu, the Tags filter and the row badges now show as full-colour emoji instead of grey outlines."),
            ]),

        // 0.54.18 — the context menus had rendered in Windows' stock light chrome
        // since the v12 flags shipped; the tag feature put them on-screen and the
        // owner's screenshot called it out same-day.
        new ReleaseNote(
            "0.54.18",
            new DateOnly(2026, 8, 31),
            Features: [],
            Fixes:
            [
                new NoteItem("Right-click menus now match the app's dark theme instead of Windows' stock light look."),
            ],
            Improvements: []),

        // 0.54.17 — the tag rethink + per-game tag filter (owner design, 31 August 2026,
        // settled by mock click-through: "Option D"). Also the discoverability ask — he
        // had forgotten tagging existed, so the note names the right-click entry point.
        new ReleaseNote(
            "0.54.17",
            new DateOnly(2026, 8, 31),
            Features:
            [
                new NoteItem("Tag achievements by how they are earned (Campaign, Co-op, Multiplayer, Missable, Glitched, Unobtainable) and filter by tag with the new Tags button."),
            ],
            Fixes: [],
            Improvements: []),

        // 0.54.16 — Steam local mode (owner request, 28 August 2026, from his friend's
        // Friends Only profile leaving the list empty). Marked unproven: nobody with a
        // non-public profile has run it yet.
        new ReleaseNote(
            "0.54.16",
            new DateOnly(2026, 8, 28),
            Features:
            [
                new NoteItem("If your Steam game details are not public, a new Settings option reads your achievements from the Steam client on this PC instead.", InTesting: true),
            ],
            Fixes: [],
            Improvements: []),

        // 0.54.15 — the same 360 fix reaching recaps saved before it. NO marker, his call.
        new ReleaseNote(
            "0.54.15",
            new DateOnly(2026, 8, 23),
            Features: [],
            Fixes:
            [
                new NoteItem("A session summary saved for an Xbox 360 game before the last fix now shows its all-time achievements and Gamerscore too."),
            ],
            Improvements: []),

        // 0.54.14 — the card's generation label, his call at the build: marked unproven until a
        // first-ever modern title's card reads "Xbox".
        new ReleaseNote(
            "0.54.14",
            new DateOnly(2026, 8, 23),
            Features: [],
            Fixes:
            [
                new NoteItem("A game you play for the first time is no longer labelled Xbox 360 on its session summary when it is not one."),
            ],
            Improvements: []),

        // 0.54.13 — the relaunch defect in 0.54.10's own launch gate. NO marker, his call: "i will
        // test it by opening the app a few times, and if it works then it's all good".
        new ReleaseNote(
            "0.54.13",
            new DateOnly(2026, 8, 23),
            Features: [],
            Fixes:
            [
                new NoteItem("The what's new box no longer reappears every time you open the same build."),
            ],
            Improvements: []),

        // 0.54.12 — the Xbox 360 recap fix, its own build by his decision ("they are different
        // and i would like to keep things separate"). Marked unproven: he has not yet seen a
        // 360 title's card come out whole.
        new ReleaseNote(
            "0.54.12",
            new DateOnly(2026, 8, 23),
            Features: [],
            Fixes:
            [
                new NoteItem("The session summary for an Xbox 360 game now shows its all-time achievements and Gamerscore, instead of an empty panel.", InTesting: true),
            ],
            Improvements: []),

        // 0.54.10 — the what's-new rebuild itself. Every line is marked unproven because he has
        // not tested it yet, which is the rule doing exactly what it exists for: the build that
        // introduces the marker is the first build to wear it.
        new ReleaseNote(
            "0.54.10",
            new DateOnly(2026, 8, 23),
            Features:
            [
                new NoteItem("A What's new button on the About page in Settings opens this list again whenever you want."),
                new NoteItem("What's new now gathers everything since your last build into one list, instead of a separate block for each version."),
            ],
            Fixes: [],
            Improvements:
            [
                new NoteItem("Nothing is hidden behind a drop-down any more, and anything still being tested says so under its own line."),
            ]),

        // 0.54.9 — 0.54.2: the candidates since the 0.54.0 milestone, each one a build he has
        // shared or could share. Wording lifted from CHANGELOG.md, which is the account he has
        // already approved; the two surfaces must not drift into two different stories.
        new ReleaseNote(
            "0.54.9",
            new DateOnly(2026, 8, 22),
            Features: [],
            Fixes:
            [
                new NoteItem("The Xbox Insider Hub no longer shows up as a game you are playing."),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.54.8",
            new DateOnly(2026, 8, 22),
            Features: [],
            Fixes:
            [
                new NoteItem("A PlayStation game you play for the first time keeps one session, instead of stopping and starting again when it appears in your list.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.54.7",
            new DateOnly(2026, 8, 22),
            Features: [],
            Fixes:
            [
                // Marker cleared 28 August 2026: register item 102 was CONFIRMED on 23 August
                // (the queued next-candidate task from that close, done here).
                new NoteItem("An Xbox game you play for the first time shows up at once, and its session summary counts everything you earned."),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.54.6",
            new DateOnly(2026, 8, 21),
            Features: [],
            Fixes:
            [
                new NoteItem("A brief hiccup in PlayStation presence no longer looks like you quit the game."),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.54.5",
            new DateOnly(2026, 8, 21),
            Features: [],
            Fixes:
            [
                new NoteItem("A brief hiccup in Xbox presence no longer looks like you quit the game, so a session summary can no longer appear while you are still playing."),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.54.4",
            new DateOnly(2026, 8, 18),
            Features: [],
            Fixes:
            [
                new NoteItem("The Xbox real-time sign-in offered during first-run setup now actually saves. It never worked, in any build from 0.53.8 onward."),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.54.2",
            new DateOnly(2026, 8, 18),
            Features: [],
            Fixes:
            [
                new NoteItem("Steam setup now detects private game details, and links straight to your privacy page instead of reporting a working connection and leaving your library empty."),
            ],
            Improvements: []),

        // 0.54.1 — his own request, and one of the eight confirmations riding since the milestone.
        // NO marker: he has confirmed it in real use.
        new ReleaseNote(
            "0.54.1",
            new DateOnly(2026, 8, 16),
            Features:
            [
                new NoteItem("An About page in Settings names the app and the build you are running, who made it, the licence, and a link to the source."),
            ],
            Fixes: [],
            Improvements: []),

        // 0.53.10 — 0.53.3: the four items that used to live in the 0.54.0 entry's testing list.
        // They were MOVED here on 23 August 2026, to the builds they actually arrived in, because
        // an item now lives in exactly one entry. 0.53.10 is confirmed (register item 94); the
        // other three are not.
        new ReleaseNote(
            "0.53.10",
            new DateOnly(2026, 8, 15),
            Features: [],
            Fixes: [],
            Improvements:
            [
                new NoteItem("Punctuation tidied across every message, label and tooltip in the app."),
            ]),
        new ReleaseNote(
            "0.53.5",
            new DateOnly(2026, 8, 14),
            Features: [],
            Fixes:
            [
                new NoteItem("One Xbox game failing no longer stops the others being watched.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.53.4",
            new DateOnly(2026, 8, 14),
            Features:
            [
                new NoteItem("A sync that finishes with games it could not fetch now says how many failed and how many worked."),
            ],
            Fixes: [],
            Improvements: []),
        new ReleaseNote(
            "0.53.3",
            new DateOnly(2026, 8, 14),
            Features: [],
            Fixes:
            [
                new NoteItem("One game Steam refuses to hand over no longer stops your whole library syncing, and no longer says your profile is private when it is not.", InTesting: true),
            ],
            Improvements: []),

        // 0.54.0 — the milestone. Its "still being tested" list was REMOVED on 23 August 2026 and
        // its four items now sit in the 0.53.3, 0.53.4, 0.53.5 and 0.53.10 entries above, one item
        // to one entry. Nothing else about this entry changed.
        //
        // ⚠ A second Features line was REMOVED on 18 August 2026 (0.54.3): "Steam setup now tells
        // you when your key is working but 1 or more of your game details are private". It was his
        // wording, and it described something 0.54.0 did not do — the wizard validated the key and
        // the profile only, and neither call is affected by that setting, so the warning could not
        // appear (the mechanism is recorded on PlatformSetup.ConnectSteamAsync). Leaving it here
        // would tell a user upgrading that 0.54.0 gained a capability it never had. The working
        // version arrived in 0.54.2 and has its own entry above.
        new ReleaseNote(
            "0.54.0",
            new DateOnly(2026, 8, 15),
            Features:
            [
                new NoteItem("First-time setup walks you through picking a platform and three short steps, and checks the connection before saying it worked."),
                new NoteItem("Once a platform is fully set up you are offered to set up the others or skip any that you do not need."),
            ],
            Fixes:
            [
                new NoteItem("Clicking a game selects it on the first click; clearing the new-achievement highlight moved to a double-click or right click."),
                new NoteItem("Hovering a game now visibly responds, so you can see which row you are about to click."),
            ],
            Improvements:
            [
                new NoteItem("A selected game is highlighted in your accent colour instead of the system blue."),
                new NoteItem("Settings, Health keeps each platform's rows together, so a platform's key and sign-in sit side by side."),
                new NoteItem("Bug reports point you at the issue tracker and tell you to search your fault code first."),
            ]),

        // 0.53.0 — drafted from the owner's CONFIRMED feature set only and approved by him
        // verbatim on 14 August 2026.
        new ReleaseNote(
            "0.53.0",
            new DateOnly(2026, 8, 14),
            Features:
            [
                new NoteItem("Your total play time and a live session timer sit beside each game's Refresh button."),
                new NoteItem("Xbox game launches and quits are detected the moment they happen, pushed by Xbox rather than waiting for the next check."),
                new NoteItem("The Xbox tooltip and the Health page tell you which real-time layer is covering you."),
                new NoteItem("Bug reports carry a fault code, so two people hitting the same problem produce the same code."),
            ],
            Fixes:
            [
                new NoteItem("The Xbox mobile app no longer shows up as a game you are playing."),
                new NoteItem("The taskbar button shows the right icon and name."),
                new NoteItem("A brand-new Steam game the library APIs haven't listed yet is named properly."),
                new NoteItem("A recap adopts its game's real name and DLC batch name when they arrive late."),
                new NoteItem("Saving settings no longer records a false failure."),
            ],
            Improvements:
            [
                new NoteItem("Idle and AFK Xbox checks cost a fraction of the API calls they used to."),
                new NoteItem("A brand-new game's achievement icons arrive in seconds instead of a minute."),
                new NoteItem("Recap headlines read naturally: \"3 Achievements worth 600 G\", matched across card and digest."),
            ]),
        new ReleaseNote(
            "0.52.0",
            new DateOnly(2026, 8, 6),
            Features:
            [
                new NoteItem("PlayStation trophies now appear within seconds of earning them, not minutes."),
                new NoteItem("A session recap when you stop playing: what you unlocked, how long you played, and how it compares."),
                new NoteItem("The Recap tab keeps a short history, so a recap you missed is still there later."),
                new NoteItem("A Stats calendar showing every day you have unlocked something."),
                new NoteItem("A \"While you were away\" digest covering anything earned while the app was closed."),
                new NoteItem("A Health page in Settings reporting the state of each connection, without contacting anything."),
            ],
            Fixes:
            [
                new NoteItem("Play time no longer rounds minutes away: 45 min stays 45 min."),
                new NoteItem("A restored session card is complete as soon as the app starts, instead of filling in late."),
                new NoteItem("Recap images export correctly instead of clipping at the edge."),
            ],
            Improvements:
            [
                new NoteItem("Live Xbox unlocks move your Gamerscore immediately rather than at the next check."),
                new NoteItem("Xbox presence checks run three times more often while real-time unlocks are covering your games, and stand down when they are not."),
                new NoteItem("Content groups show their own completion counts."),
            ]),
    ];

    /// <summary>
    /// The releases a launch should announce, newest first — every release AFTER the version last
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
    /// One dialog's content: the range pooled into its three sections, plus the unproven work
    /// from builds the reader already had.
    /// </summary>
    /// <remarks>
    /// The carried-over list is scoped to entries at or below <paramref name="lastSeenVersion"/>,
    /// which is precisely "in their build, but not shown above", so an item cannot appear twice.
    /// </remarks>
    public static MergedNotes Merge(
        IReadOnlyList<ReleaseNote> notes, string? lastSeenVersion, string? currentVersion)
    {
        ArgumentNullException.ThrowIfNull(notes);
        var due = Since(notes, lastSeenVersion, currentVersion);
        return Pool(due, EarlierUnconfirmed(notes, lastSeenVersion));
    }

    /// <summary>
    /// The same dialog for someone with no recorded previous version — a first install asking to
    /// see it from the About page. The running build's own entry is the range, so the button is
    /// never dead, and everything unproven below it is still carried.
    /// </summary>
    public static MergedNotes MergeCurrentBuild(
        IReadOnlyList<ReleaseNote> notes, string? currentVersion)
    {
        ArgumentNullException.ThrowIfNull(notes);
        if (!TryParse(currentVersion, out var current)) return Pool([], []);

        var own = new List<ReleaseNote>();
        var earlier = new List<(Version Parsed, NoteItem Item)>();
        foreach (var note in notes)
        {
            if (!TryParse(note.Version, out var version)) continue;
            if (version == current) own.Add(note);
            else if (version < current) earlier.AddRange(note.Unconfirmed.Select(item => (version, item)));
        }

        return Pool(own, [.. earlier.OrderByDescending(e => e.Parsed).Select(e => e.Item)]);
    }

    /// <summary>
    /// Unproven items from builds at or below <paramref name="lastSeenVersion"/>, newest first.
    /// </summary>
    private static IReadOnlyList<NoteItem> EarlierUnconfirmed(
        IReadOnlyList<ReleaseNote> notes, string? lastSeenVersion)
    {
        if (!TryParse(lastSeenVersion, out var lastSeen)) return [];

        var carried = new List<(Version Parsed, NoteItem Item)>();
        foreach (var note in notes)
        {
            if (!TryParse(note.Version, out var version)) continue;
            if (version > lastSeen) continue;
            carried.AddRange(note.Unconfirmed.Select(item => (version, item)));
        }

        return [.. carried.OrderByDescending(entry => entry.Parsed).Select(entry => entry.Item)];
    }

    private static MergedNotes Pool(
        IReadOnlyList<ReleaseNote> due, IReadOnlyList<NoteItem> earlierTesting) =>
        new(
            [.. due.SelectMany(note => note.Features)],
            [.. due.SelectMany(note => note.Fixes)],
            [.. due.SelectMany(note => note.Improvements)],
            earlierTesting);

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
