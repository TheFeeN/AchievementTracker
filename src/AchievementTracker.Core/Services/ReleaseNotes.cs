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
    /// Every build worth announcing, newest first. Add an entry as part of the build that ships
    /// the work, with its content confirmed by the owner at the publish build.
    /// </summary>
    public static IReadOnlyList<ReleaseNote> All { get; } =
    [
        // 0.54.56 — an unchanged credential was re-encrypted on every Save (owner-reported
        // 15 September 2026 on the 0.54.55 publish build: "Still slow"; the log named the cause).
        new ReleaseNote(
            "0.54.56",
            new DateOnly(2026, 9, 15),
            Features: [],
            Fixes:
            [
                new NoteItem("A credential you did not change is no longer re-encrypted on every Save. Windows produces different encrypted bytes each time, so every Save looked like a change to all three accounts and the platforms reloaded regardless; a saved key or token you left alone now keeps its stored bytes, and the quick Save below really is quick. A changed key or token is applied as before.", InTesting: true),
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
                new NoteItem("Saving app-only settings no longer re-syncs every platform. Every Save used to reload Steam, Xbox and PlayStation, including a full library sync, and the Settings button stayed greyed until they finished, around fifteen seconds with a large Xbox library. A Save that changed only app settings, such as colours, notifications, recap options, backups or Start with Windows, now applies those and leaves the platforms as they were. Any change to a Steam, Xbox or PlayStation setting, including connecting or disconnecting an account, still reloads that platform.", InTesting: true),
            ],
            Improvements: []),

        // 0.54.54 — Start with Windows (owner request 14 September 2026; his decisions 15 September:
        // a normal window, and only the published build registers itself).
        new ReleaseNote(
            "0.54.54",
            new DateOnly(2026, 9, 15),
            Features:
            [
                new NoteItem("Start with Windows. A new Startup section on the App Settings tab has one option: with it on, the app opens as a normal window when you sign in to Windows. It is registered for your Windows account only, so no administrator rights are needed, and if you later run a newer copy of the app from a different folder with the option on, the registration follows that copy. Turning it off removes it.", InTesting: true),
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
                new NoteItem("Big achievement lists no longer stall the app. A game with hundreds of achievements, such as Idle Slayer or Halo: The Master Chief Collection, took seconds to draw and froze the window while it did, because the list built a row for every achievement instead of only the ones on screen; grouped lists were worst. The lists now build only what is visible, reuse rows while you scroll, and share one right-click menu between rows. The diagnostics log gains an Achievements.Paint line that times each list to the moment it is drawn.", InTesting: true),
            ],
            Improvements: []),

        // 0.54.52 — the DLC sorter's Xbox stage (queued at the 7 September 2026 close; his
        // "let's do sorter stage 2 on Xbox" on 8 September; no schema bump).
        new ReleaseNote(
            "0.54.52",
            new DateOnly(2026, 9, 8),
            Features:
            [
                new NoteItem("Sort an Xbox game's achievements into DLC groups. The sorter Steam gained over the last few builds now works on Xbox: right-click a game or one of its group headers, and a game whose list has just grown offers it by itself the next time you open it. Xbox never says which DLC an achievement belongs to, so the suggested names come from the game's Steam listing, found through your own Steam library first and then the Steam store; when no listing is found the sorter still opens and you can name the groups yourself. The order you leave the groups in is now the order the Xbox list shows them.", InTesting: true),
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
                new NoteItem("The recap card's all-time figures no longer run off the card. With a wide Gamerscore figure the play time was cut short (\"82 h 14 mi\"); the three figures now shrink together to fit the card, the way the game recap card already did.", InTesting: true),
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
                new NoteItem("Xbox progress bars read the achievement's own rule. A \"beat the par time\" achievement drew a full bar once your best time was far over par, because the app took every counter as higher-is-better; it now knows a lower-is-better rule, keeps the bar empty until the time is under par, and shows both as a clock (00:59:34 / 00:15:00) when the target is a whole number of seconds of a minute or more. An achievement made of many parts, like \"complete all campaigns on Heroic\", showed one part's numbers (\"3 / 2\"); it now shows parts met of parts in all (\"1 / 40\"), the way the game itself counts it. Which achievements are unlocked was right all along.", InTesting: true),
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
                new NoteItem("An Xbox game whose achievements list is shorter than the count in your Xbox history is no longer called an \"Xbox 360 list\". Gears of War 4 lists 165 achievements while the history counts 200; the line used to claim an Xbox 360 list of only your earned achievements, and every opening of the game spent two extra requests looking for a 360 list that does not exist. The line now says how many the service still lists and how many the history counts beyond that, and the extra requests are gone. Real Xbox 360 games are unchanged.", InTesting: true),
            ],
            Improvements: []),

        // 0.54.48 — the sorter orders the groups (his ask, 8 September 2026: the oldest DLC at the
        // top, the newest at the bottom, done in the popup); schema v19.
        new ReleaseNote(
            "0.54.48",
            new DateOnly(2026, 9, 8),
            Features:
            [
                new NoteItem("The DLC sorter decides the order of a game's groups. Every section has up and down arrows, and the order you leave them in when you press Confirm is the order the achievement list shows the groups, base game first. Opened from a game in the list, the sorter also shows the groups that already have a name, folded to a header with a count, so an older game's order can be fixed, a group renamed, or a row moved out of one; a section added from the store's list slots in by release date, so the oldest DLC sits at the top by default.", InTesting: true),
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
                new NoteItem("Hovering an achievement's name in the DLC sorter no longer pops an empty box. The tooltip shows the achievement's description, and most have none; it now appears only when there is one.", InTesting: true),
            ],
            Improvements:
            [
                new NoteItem("The DLC sorter's rows are easier to tell apart and to find: every other row is lightly tinted so a name and its box line up at a glance, rows sit A to Z inside each section, and a Find box above the sections hides everything that does not match what you type, so one achievement among sixty can be found and moved.", InTesting: true),
            ]),

        // 0.54.46 — a Steam store that does not answer no longer opens a blank sorter, and the
        // store's answers are kept for the session (the watch item from 0.54.41's silent miss).
        new ReleaseNote(
            "0.54.46",
            new DateOnly(2026, 9, 8),
            Features: [],
            Fixes:
            [
                new NoteItem("The DLC sorter no longer opens empty when the Steam store does not answer. A store lookup that failed looked, to the sorter, like a game with no DLC, so it opened with nothing to suggest and nothing to add, and nothing was written to the diagnostics log. Now the status line says the store did not answer, the log records it, and the sorter waits for you to try again.", InTesting: true),
            ],
            Improvements:
            [
                new NoteItem("The sorter remembers the Steam store's answers for the session, so opening it again for the same game, after closing it with X or after a failed first try, asks the store for nothing and opens at once.", InTesting: true),
            ]),

        // 0.54.45 — the game-row sorter covers the whole game minus named groups (owner decision,
        // 8 September 2026, after Borderlands 4's older achievements "vanished" once a batch existed).
        new ReleaseNote(
            "0.54.45",
            new DateOnly(2026, 9, 8),
            Features: [],
            Fixes:
            [
                new NoteItem("\"Sort into DLC groups\" on a game in the list now covers every achievement not yet in a named group: a new \"Title Update\" batch and the base game together, with the batch's rows placed by the store's release date and the rest by name. Once a game had a \"Title Update\" batch it used to cover only that batch, so the older achievements vanished from the sorter and it looked as if closing it with X had thrown work away; they had only moved to the Base game header's own sorter. The popup that opens by itself still covers just the new achievements.", InTesting: true),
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
                new NoteItem("Sections in the DLC sorter can be removed. A section the sorter suggested, or one you added from the store's list, could not be taken away again, so a wrong guess sat there empty. The \u00d7 on a section's header sends its achievements back to Unsorted and puts a store entry back in the \"Add a section\" list.", InTesting: true),
                new NoteItem("Closing the DLC sorter with X or \"Not now\" no longer counts as an answer. It used to end the offer for good, leaving only the right-click menus; the sorter now opens again the next time you open the game, until you press Confirm or the new \"Don't ask for this game\" button, which appears only when the sorter opened by itself. Groups that existed before this build do not start asking; only new achievements do.", InTesting: true),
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
                new NoteItem("Dropdown boxes show their chosen entry again. The DLC sorter's move boxes and its \"Add a section\" box, and the New goal window's game and target boxes, showed a line of internal text (\"AchievementTracker.App.ViewModels...\") in place of the entry you had picked; the list that opened was right, only the closed box was wrong.", InTesting: true),
            ],
            Improvements: []),

        // 0.54.42 — the DLC sorter on Steam (the owner's design, 7 September 2026: one section per
        // suggested DLC, achievements pre-placed where the evidence allows, Confirm applies them all).
        new ReleaseNote(
            "0.54.42",
            new DateOnly(2026, 9, 7),
            Features:
            [
                new NoteItem("Sort a Steam game's achievements into DLC groups. When new achievements appear, clicking the toast, or opening the game, brings up a sorter that names them after the DLC the store released since the app last checked the game, with the achievements already placed; when several DLCs could apply, each gets its own section and achievements are placed only where a name in the store's text matches, the rest waiting in Unsorted for you to move. Right-click any group header, or a game in the list, to sort a game's older achievements the same way. Nothing changes until you press Confirm.", InTesting: true),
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
                new NoteItem("Renaming a new \"Title Update\" group on Steam suggests the DLC's name again for games with many DLC packs. The lookup was reading the oldest eight entries in the store's list instead of the newest, so games like Dead by Daylight never got a suggestion.", InTesting: true),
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
                new NoteItem("The All, Locked, Unlocked and Pinned filters above an achievement list are now buttons like the rest of the app, with the selected one outlined in your accent colour, instead of round radio dots.", InTesting: true),
            ]),

        // 0.54.39 — the Game recap button moves to the game's own line (owner-reported 7 September
        // 2026: beside Tags it widened the button column and pushed the hours line out of place).
        new ReleaseNote(
            "0.54.39",
            new DateOnly(2026, 9, 7),
            Features: [],
            Fixes:
            [
                new NoteItem("The Game recap button now sits after the progress bar under the game's name, and the play-time figures at the top right are back where they were.", InTesting: true),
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
                new NoteItem("On the game recap card, each figure's label now sits above its value instead of beside it, so a long date or a large Gamerscore no longer runs into the label.", InTesting: true),
            ],
            Improvements: []),

        // 0.54.37 — the game recap card (owner request 5 September 2026, designed 7 September over
        // five mock rounds: layout D, "Game recap" beside Tags, shown in an overlay).
        new ReleaseNote(
            "0.54.37",
            new DateOnly(2026, 9, 7),
            Features:
            [
                new NoteItem("Game recap: a shareable card for any game, made whenever you like. Open a game on any platform and press Game recap, beside the Tags button: a card like the session recap but for the whole game, with your completion, the achievements or trophies you have earned, Gamerscore or the platinum, play time, your first and last unlock, and how long the game took once it is complete. Copy it or save it as a PNG. Nothing is uploaded.", InTesting: true),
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
                new NoteItem("When Xbox lists two games as active at the same time, the app now asks which one you are playing: a popup with both names, and an \"Also listed as active\" line under the Now playing banner with a button to switch. Your answer holds while both stay listed and clears on its own when either one goes.", InTesting: true),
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
                new NoteItem("When Xbox presence lists two games at once, the app now follows the game you started most recently, once it has seen it on two checks in a row, instead of whichever the service lists first. A game that flickers back into the list for a single check no longer takes over the banner or splits your session.", InTesting: true),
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
                new NoteItem("Session summary cards now follow your theme: a light background gives a light card and a dark background a dark one, artwork panel included. A card already on the Recap tab redraws in the new colours when you close Settings after changing a colour.", InTesting: true),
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
                new NoteItem("Session summaries refresh themselves after a library Sync on any platform, so a card that was waiting for play time or artwork no longer needs a restart.", InTesting: true),
            ]),

        // 0.54.32 — Xbox artwork at discovery (owner direction, 5 September 2026: box art
        // "without doing a full account sync"; probes found OpenXBL's marketplace/title lookup).
        new ReleaseNote(
            "0.54.32",
            new DateOnly(2026, 9, 5),
            Features: [],
            Fixes:
            [
                new NoteItem("An Xbox game you play for the first time now gets its artwork straight away, from the store catalogue, instead of waiting for the next Sync. Its session summary picks the picture up as soon as it arrives. Games already in your list with no artwork are filled in once, in the background, after your next Sync."),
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
                new NoteItem("Colour changes in Settings now preview in full as you pick them, text included, with no restart needed.", InTesting: true),
            ]),

        // 0.54.30 — light mode by the brightness rule (owner decision, 5 September 2026:
        // "Brightness rule, do the dialogs first then light mode today"; his reason: anyone
        // wanting a light theme "would not be able to read any of the text").
        new ReleaseNote(
            "0.54.30",
            new DateOnly(2026, 9, 5),
            Features:
            [
                new NoteItem("Light backgrounds now work. Pick any background colour in Settings, and a light one switches the text, the accent and the status colours to readable dark versions on its own. A Light swatch is there to try it.", InTesting: true),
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
                new NoteItem("Tooltips and the app's own messages now match the theme instead of Windows' white tooltip and grey dialog, and a message that needs an answer says what its buttons do, such as Restore or Delete, rather than Yes and No.", InTesting: true),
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
                new NoteItem("The Stats tab's totals table is now Account overview, and your account completion has its own column: a bar and the percentage to two decimals beside your unlocked counts. Hover the bar to see how many more unlocks reach the next whole percent. The 100%'d column is now called Completed games.", InTesting: true),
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
                new NoteItem("The Recap tab is now the session browser itself: your games down the left, that game's sessions beside them, and the card on the right. The strip of recent recaps, the Archive button and Back are gone. Opening the tab shows the newest session, clicking a game shows its latest one, and a dot marks any game or session you have not looked at yet."),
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
                new NoteItem("The recap Archive now lays out as three columns: games, that game's sessions, and the card beside them. Each list scrolls on its own, so the card stays on screen whatever the number of games."),
            ]),

        // 0.54.23 — his same-day correction: 0.54.22 mixed unlocks in with the
        // locked rows; they belong at the bottom, both blocks by players.
        new ReleaseNote(
            "0.54.23",
            new DateOnly(2026, 9, 4),
            Features: [],
            Fixes:
            [
                new NoteItem("Under the All filter, unlocked achievements sit at the bottom again, below the locked ones. Both run from the most common to the rarest, pinned ones first."),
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
                new NoteItem("The All filter lists achievements from the most common to the rarest, pinned ones first. Progress-first ordering stays with Locked (closest first)."),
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
                new NoteItem("All of the app's own emoji now show in colour: the pin and hidden markers, trophy counts and tiers, the Tags and Unlocks buttons, warning banners, the unlock lists, goal deadlines and toast headlines."),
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
                new NoteItem("Tag achievements by how they're earned: right-click one to mark it Campaign, Co-op, Multiplayer, Missable, Glitched or Unobtainable, then use the new Tags button under Refresh to show only the ones you picked. Tags are yours, per achievement, and stay after you unlock it."),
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
                new NoteItem("If your Steam profile's game details aren't public, a new option in Settings reads your achievements from the Steam client on this PC instead, so your games and unlocks work without changing your privacy settings.", InTesting: true),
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
                new NoteItem("A game you play for the first time is no longer labelled Xbox 360 on its session summary when it is not one.", InTesting: true),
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
                new NoteItem("A brief hiccup in PlayStation presence no longer looks like you quit the game.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.54.5",
            new DateOnly(2026, 8, 21),
            Features: [],
            Fixes:
            [
                new NoteItem("A brief hiccup in Xbox presence no longer looks like you quit the game, so a session summary can no longer appear while you are still playing.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.54.4",
            new DateOnly(2026, 8, 18),
            Features: [],
            Fixes:
            [
                new NoteItem("The Xbox real-time sign-in offered during first-run setup now actually saves. It never worked, in any build from 0.53.8 onward.", InTesting: true),
            ],
            Improvements: []),
        new ReleaseNote(
            "0.54.2",
            new DateOnly(2026, 8, 18),
            Features: [],
            Fixes:
            [
                new NoteItem("Steam setup now detects private game details, and links straight to your privacy page instead of reporting a working connection and leaving your library empty.", InTesting: true),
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
                new NoteItem("A sync that finishes with games it could not fetch now says how many failed and how many worked.", InTesting: true),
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
                new NoteItem("Setting up for the first time now walks you through the process: pick a platform, follow three short steps with the page you need one click away, and the app checks the connection before saying it worked."),
                new NoteItem("Once a platform is fully set up you are offered to set up the others or skip any that you do not need."),
            ],
            Fixes:
            [
                new NoteItem("Clicking a game selects it on the first click. Clearing the orange new-achievement highlight moved to a double-click or a right click."),
                new NoteItem("Hovering a game now visibly responds, so you can see which row you are about to click."),
            ],
            Improvements:
            [
                new NoteItem("A selected game is highlighted in your accent colour instead of the system blue."),
                new NoteItem("Settings, Health keeps each platform's rows together, so a platform's key and sign-in sit side by side."),
                new NoteItem("Bug reports are easier to send: the app points you at the issue tracker and tells you to search your fault code first, since the same problem produces the same code for everyone."),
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
