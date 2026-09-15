# Changelog

**Latest build: `0.54.60`, 15 September 2026.**

What changed in each build. Every version that gets built appears here, whether or not
it has been through testing yet.

Releases carry a version like `0.53.0`. Builds between releases are numbered `0.53.1`,
`0.53.2` and so on: each is one self-contained change, tagged and kept, so a problem can
always be traced to the build that introduced it.

How to read this file. Work is gathered into **milestones**, like `0.54.0` and `0.53.0`.
A milestone section lists what that release added, fixed and improved, and everything in
one has been confirmed working. Between milestones there are ordinary builds, numbered
`0.54.1`, `0.54.2` and so on. Work from those builds waits in one of the two sections
below until the next milestone gathers it up: **Confirmed working** once it has been
verified in real use, **In testing** until then. The notes on a GitHub release are a short
summary of the same information.

## Confirmed working

Present in the latest build and confirmed working in real use, not just by the automated
checks. You should not need to treat these as unproven, although anything can still go
wrong and reports are always welcome. These will be folded into the next milestone.
Newest first, with the build each one arrived in at the start of the line.

- (`0.54.32`) **Xbox artwork arrives at first play**

  A game you had never played before joined your Xbox list from its first achievement
  check, with no picture, and stayed that way until the next Sync: neither presence nor the
  achievement data carries the artwork. The app now asks the store catalogue for it the
  moment the game appears, one small request per new game, and the session summary picks
  the picture up as soon as it lands. Games already in your list with no artwork are filled
  in once, quietly, after your next Sync. Nothing changes for games that already have one.

- (`0.54.26`) **The Microsoft Store no longer shows up as a game you are playing**

  Opening the Store on the console put "Now playing: Microsoft Store on Xbox Series X" in
  the banner and started a session, like the Xbox app and the Insider Hub before it. It is
  now treated as the app it is: no banner, no session, no session summary.

- (`0.54.25`) **The session browser is the Recap tab**

  `0.54.24` fixed the Archive's layout, and next to it the old front of the tab, a strip of
  three recent recaps with an Archive button, looked poor. The three-column view is now the
  whole tab: your games down the left, newest first with a platform-and-when line under each
  name, that game's sessions beside them under their dates, and the card on the right. The
  strip, the Archive button and Back are gone. Opening the tab shows the newest session,
  clicking a game shows its latest session, and a dot marks any game or session you have not
  looked at yet. The platform filter, Copy and Export are unchanged.

- (`0.54.24`) **The recap Archive keeps the card on screen**

  Opening the Archive listed every game down the left with no limit on its height, and the
  card sat underneath, so with more than a handful of games the card was pushed off the
  bottom of the window. The Archive is now three columns: games, that game's sessions, and
  the card beside them. Each list scrolls on its own and the card stays in view. Back, the
  platform filter, Copy and Export are unchanged.

- (`0.54.23`) **Unlocked achievements go back to the bottom of the All list**

  `0.54.22` mixed unlocked achievements in with the locked ones by how many players
  have them. All now lists pinned achievements first, then the locked ones from the
  most common to the rarest, then the unlocked ones at the bottom in the same order.

- (`0.54.22`) **The All filter lists achievements from the most common to the rarest**

  On a game with tracked achievements, the All filter put every achievement with
  progress at the top of the list. That ordering belongs to "Locked (closest first)".
  All now shows pinned achievements first and everything else, locked and unlocked
  alike, in order of how many players have them, the most common first.

- (`0.54.21`) **The per-achievement Gamerscore and trophy tier lines are back**

  `0.54.20` accidentally hid two lines on every achievement: the Gamerscore an Xbox
  achievement is worth, and a PlayStation trophy's tier (bronze, silver, gold, platinum).
  The colour-emoji control stores its text in its own property, so the rule that hides
  those lines when they are empty always thought they were empty. The rule now reads the
  right property.

- (`0.54.20`) **All of the app's emoji show in colour**

  `0.54.19` brought colour emoji to the tag surfaces; this build extends it everywhere the
  app uses its own emoji: the pin and hidden markers on achievement rows, the trophy count
  and tier lines, the Tags and Unlocks buttons, connection warning banners, both unlock
  lists, the goal deadline picker and toast headlines.

- (`0.54.19`) **Tag icons show in colour**

  The tag icons in the right-click menu, the Tags filter and the row badges were grey
  outlines, because WPF cannot draw colour emoji on its own. The app now renders them
  through Emoji.Wpf, an open-source library, so they appear as proper colour emoji using
  the emoji font already installed with Windows.

- (`0.54.18`) **Right-click menus match the app theme**

  The right-click menus (achievement tags, group rename, the session card's copy/save) had
  always used Windows' stock light look. They now draw in the app's own dark theme, with the
  ticked tags marked in the accent colour.

- (`0.54.17`) **Tag achievements by how they are earned, and filter by your tags**

  Right-click an achievement to tag it: Campaign, Co-op, Multiplayer, Missable, Glitched or
  Unobtainable. The first three tags are new; tagging itself has quietly been in the app
  since `0.51.0`. New in this build is the Tags button under each
  game's Refresh button: tick any mix of tags (or Untagged) to show only those achievements,
  on top of whatever the Locked/Unlocked/Pinned filter and search are already doing. Tags are
  your own notes, kept on your machine, and they stay on an achievement after you unlock it,
  so you can still answer "was that one co-op?" for a friend later.

- (`0.54.1`) **An About page in Settings**

  Names the app and the build you are running, who made it, the licence, and a link to the
  source. It also states plainly that the app was written with heavy use of AI coding
  assistants, so you can weigh that before connecting an account.

- (`0.53.10`) **Punctuation cleanup**

  Em dashes removed from every message, label and tooltip in the app.

- (`0.52.78`) **A new build tells you what changed since your last one**

  When you update, a what's-new box lists what is new since the version you were running,
  including anything from updates you skipped. A first install shows nothing, because
  nothing is new to someone who has never run it before.

- (`0.52.77`) **Browse every session you have ever recorded**

  The Recap tab has an Archive: your games down one side, that game's sessions down the
  other, with a filter for Steam, Xbox, PlayStation or all three. Clicking a session shows
  its card exactly as the strip does, so Export and Copy still work the same way.

- (`0.52.75`) **Every play session is kept, and a Steam unlock keeps its note across a restart**

  Session history is no longer trimmed to the most recent few. Separately, an achievement
  spotted on your own PC before Steam's servers catch up keeps its "syncing to Steam" note
  if you close and reopen the app, and clears it once Steam agrees rather than on a guess.

- (`0.52.74`) **The PlayStation status line stops repeating the game you already selected**

  When the game you are playing is also the one you have selected, the status bar drops the
  name and keeps the state, so the name is not on screen three times. Select something else
  and the name comes back.

- (`0.52.73`) **The Xbox status line stops repeating the game you already selected**

  The same change for Xbox. A game whose name contains a colon also stops rendering two of
  them.

- (`0.52.71`) **Xbox settling stops as soon as the change is confirmed**

  After you launch or quit a game, the app checked quickly for a fixed two minutes. It now
  stops as soon as Xbox confirms the change, usually within one or two checks, and keeps
  the two minute limit only as a backstop for when Xbox never catches up.

## In testing

Present in the latest build and working as far as automated checks can tell, but not yet
verified in real use. Listed so you know they are there and can keep an eye on them.
Newest first, with the build each one arrived in at the start of the line.

- (`0.54.60`) **The platform sync ages start from the cache**

  Hovering a platform's age at the bottom left showed "Last achievement sync: never" after
  every launch, and stayed that way until the next check happened to run, while the Health
  page in Settings could already say when the last check was. The tooltip now starts from
  the same stamps the Health page reads: the newest library sync and the newest per-game
  check the cache holds for your account. A check that runs later still updates it as
  before, and a live check is never overwritten by an older cached stamp.

- (`0.54.59`) **The "Last backup" line is back under the backup row**

  The line saying when the last backup ran had drifted to the bottom of the group, below
  the session resume slider and the screenshot folder, as those were added between. It now
  sits directly under the backup folder and its buttons.

- (`0.54.58`) **What's new entries are one line each**

  The What's new dialog had grown paragraph-long entries that needed a lot of scrolling.
  Every entry is now a single line saying what changed, and a build cannot ship an entry
  longer than that. The detail and the reasons stay here, in the CHANGELOG beside the app.

- (`0.54.57`) **The in-app what's new covers the last three builds**

  The What's new dialog, and its replay from Settings, About, now lists Start with Windows
  and the two Save fixes below. Nothing else changed in this build.

- (`0.54.56`) **An unchanged credential is no longer re-encrypted on every Save**

  Every Save re-encrypted the Steam key, the Xbox key and the PlayStation token even when
  you had not touched them, and Windows produces different encrypted bytes each time. That
  made every Save look like a credential change, so the previous build's fast path never
  ran and the platforms reloaded regardless. A credential you did not change now keeps its
  stored bytes, so a Save of app-only settings really is quick. A changed key or token is
  encrypted and applied as before. When the platforms do reload, the diagnostics log now
  names which settings changed (names only, never values).

- (`0.54.55`) **Saving an app-only setting no longer re-syncs every platform**

  Every Save in Settings used to reload all three platforms, including a full Xbox and
  PlayStation library sync, and the Settings button stayed greyed until they finished:
  around fifteen seconds with a large Xbox library. A Save that changed only app settings,
  such as colours, notifications, recap options, backups or Start with Windows, now applies
  those and leaves the platforms exactly as they were, so the button is back in well under a
  second. Any change to a Steam, Xbox or PlayStation setting, including connecting or
  disconnecting an account, still reloads that platform as before. The diagnostics log
  records a Settings.Reload line when the platforms were kept.

- (`0.54.54`) **Start with Windows**

  A new Startup section on the App Settings tab has one option: Start with Windows. With
  it on, the app opens as a normal window when you sign in. It is registered for your
  Windows account only, so no administrator rights are needed, and if you later run a
  newer copy of the app from a different folder with the option on, the registration
  follows that copy. Turning it off removes the registration. Only the published build
  does any of this: a Debug build shows the option read-only with a note saying so.

- (`0.54.53`) **Big achievement lists no longer stall the app**

  A game with hundreds of achievements, such as Idle Slayer on Steam (651) or Halo: The
  Master Chief Collection on Xbox (700), took seconds to draw and froze the window while
  it did. The list was building a row for every achievement rather than only the ones on
  screen: a grouped list built all of them on every paint, and even a flat list built one
  per achievement the first time it was shown. The three achievement lists now build only
  the rows in view, reuse rows as you scroll, and share one right-click menu between rows
  instead of building a menu inside each one. Measured on the real templates, a 651-row
  paint went from two to five seconds to about a quarter of a second. The diagnostics log
  gains an Achievements.Paint line that times each list to the moment it is drawn, so a
  slow game can be measured rather than guessed at.

- (`0.54.52`) **Sort an Xbox game's achievements into DLC groups**

  The DLC sorter that Steam gained over the last few builds now works on Xbox. Right-click
  an Xbox game or one of its group headers to open it, and a game whose achievement list has
  just grown offers it by itself the next time you open the game, with Not now and Don't ask
  for this game working as they do on Steam. Xbox never says which DLC an achievement belongs
  to, so the suggested names come from the game's Steam listing: your own Steam library is
  checked first, then the Steam store, and an uncertain match is never used. When no listing
  is found the sorter still opens and you can name the groups yourself. The order you leave
  the groups in is now the order the Xbox list shows them, and a new group's date range is
  recorded so the next one can be matched against the store's release dates.

- (`0.54.51`) **The recap card's all-time figures no longer run off the card**

  On a game with a wide Gamerscore figure, such as Halo: The Master Chief Collection's
  "2,600 G of 7,000 G", the three all-time figures overran the card and the play time was
  cut short ("82 h 14 mi"). The row now shrinks as one to fit the card, the way the game
  recap card already did, so the third figure reads in full.

- (`0.54.50`) **Xbox progress bars read the achievement's own rule**

  On Halo: The Master Chief Collection, "beat the par time" achievements drew a full bar
  once your best time was far over par, because the app took every counter as higher-is-
  better and capped it at 100%. Xbox marks such a rule as lower-is-better, so the app now
  keeps the bar empty until the time is under par, and shows both values as a clock
  (00:59:34 / 00:15:00) when the target is a whole number of seconds of a minute or more;
  smaller lower-is-better targets stay plain numbers. An achievement made of many parts,
  such as "complete all campaigns on Heroic" with one part per mission, showed a single
  part's numbers ("3 / 2"); it now shows parts met of parts in all ("1 / 40"), the way the
  game itself counts it, with each part judged by its own rule. Which achievements are
  unlocked was right all along; only the bars were misleading. The cache moves to schema
  version 20 to remember each row's rule; rows written before it read as they always did
  until the next check of that game.

- (`0.54.49`) **An Xbox game with fewer listed achievements than its history counts is no longer called an Xbox 360 list**

  Gears of War 4 lists 165 achievements while the Xbox history counts 200 for it. The line
  under the list claimed an Xbox 360 list of only your earned achievements, and every opening
  of the game spent two extra OpenXBL requests looking for a 360 list that does not exist.
  Only an empty list marks an Xbox 360 title (the service returns nothing for those), so the
  extra requests are gone, and the line now says how many achievements the service still
  lists and how many the history counts beyond that. Real Xbox 360 games are unchanged, and
  the history's total is kept as it is.

- (`0.54.48`) **The DLC sorter decides the order of a game's groups**

  Groups in an achievement list appeared in the order they were created, so a "Title
  Update" group from before the DLC sorter sat above the DLC groups confirmed later, and
  nothing could move it. Every section in the sorter now has up and down arrows, and the
  order you leave them in when you press Confirm is the order the achievement list shows
  the groups, base game first. Opened from a game in the list, the sorter also shows the
  groups that already have a name, folded to a header with a count (unfold one to see or
  move its rows), so an older game's order can be fixed. A section added from the store's
  list slots in by release date, so the oldest DLC sits at the top by default. The cache
  moves to schema version 19 for the saved order; a cache from before shows nothing
  different until you confirm an order.

- (`0.54.47`) **DLC sorter: zebra rows, names A to Z, a Find box, and no empty tooltip**

  With sixty rows in the sorter it was hard to tell which box belonged to which name, and
  finding one achievement meant reading the whole list. Every other row is now lightly
  tinted, rows sit A to Z inside each section, and a Find box above the sections hides
  everything that does not match what you type (name or description, any case) and says
  how many rows are showing; a hidden row still counts when you press Confirm. Hovering a
  name used to pop an empty box for the many achievements that have no description; the
  tooltip now appears only when there is one.

- (`0.54.46`) **The DLC sorter no longer opens empty when the Steam store does not answer**

  A store lookup that failed looked, to the sorter, like a game with no DLC, so it opened
  with nothing to suggest and nothing to add, and nothing was written to the diagnostics
  log; a store that throttles a second burst of requests could do exactly that. Now the
  status line says the store did not answer, the log records it, and the sorter waits for
  you to try again. The sorter also keeps the store's answers for the session, so opening it
  again for the same game, after closing it with X or after a failed first try, asks the
  store for nothing and opens at once. A game the store lists no DLC for still opens, and
  says so at the top.

- (`0.54.45`) **Sorting from a game's right-click covers the whole game**

  "Sort into DLC groups" on a game in the list now covers every achievement not yet in a
  named group: a new "Title Update" batch and the base game together, with the batch's rows
  placed by the store's release date and the rest by name. Once a game had a "Title Update"
  batch it used to cover only that batch, so the older achievements vanished from the
  sorter and it looked as if closing it with X had thrown work away; they had only moved to
  the Base game header's own sorter. The popup that opens by itself still covers just the
  new achievements, so its one-click "the only DLC since the app last checked" rule stays
  exact.

- (`0.54.44`) **DLC sorter: sections can be removed, and X no longer counts as an answer**

  A section the sorter suggested, or one you added from the store's list, could not be taken
  away again, so a wrong guess sat there empty. Every section header now has an x button that
  sends its achievements back to Unsorted and puts a store entry back in the "Add a section"
  list. Closing the sorter with X or "Not now" used to end the offer for good, leaving only the
  right-click menus; it now asks again the next time you open the game, until you press
  Confirm or the new "Don't ask for this game" button, which appears only when the sorter
  opened by itself. Groups that existed before this build do not start asking; only new
  achievements do. The window is a little wider to fit the third button. The cache moves to
  schema version 18 for this, so a build older than this one cannot open the cache afterwards.

- (`0.54.43`) **Dropdown boxes show their chosen entry again**

  The DLC sorter's move boxes and its "Add a section" box, and the New goal window's game
  and target boxes, showed a line of internal text ("AchievementTracker.App.ViewModels...")
  where the entry you had picked should have been; the list that opened was right, only the
  closed box was wrong. The app's dark dropdown style, which dates from 0.45.11, never told
  the closed box how to display an entry when a box names the property to show, so it fell
  back to the entry's type name.

- (`0.54.42`) **Sort a Steam game's achievements into DLC groups**

  Until now a batch of new achievements arrived as "Title Update N" and naming it meant
  finding a right-click. Now the app asks. When new achievements appear for a Steam game,
  clicking the toast, or simply opening that game, brings up a sorter: it names the batch
  after the DLC the store released between the app's previous check of the game and this
  one, with the achievements already placed, so agreeing is one press of Confirm. When
  several DLCs could apply, each gets its own section, achievements are placed only where a
  name in the store's text matches (the Huntress chapter's "Adept Huntress", say), and the
  rest wait in an Unsorted section with a box on each row to move it. Sections can be
  renamed, and further sections added from the store's list or typed. The same sorter opens
  from any group header's right-click, including Base game, and from a game in the list, so
  a back catalogue with a lump of Added after launch can be sorted by hand with the store's
  names to pick from. Nothing changes until Confirm; Not now leaves everything as it was.
  Xbox gets the same in the next build. This build also updates the cache to schema
  version 17, so a build older than this one cannot open the cache afterwards.

- (`0.54.41`) **Steam DLC name suggestions work again for games with many DLC packs**

  When new achievements appear for a Steam game, the app files them as a "Title Update"
  group, and renaming that group is meant to suggest the DLC the store released around that
  time. The lookup read the last eight entries of the store's DLC list, believing the newest
  sat at the end; the store lists them newest first, so for any game with more than eight DLC
  packs it was checking the oldest ones and suggesting nothing. It now takes the newest eight
  by app id whatever order the store uses.

- (`0.54.40`) **The filter row above an achievement list is a row of buttons**

  All, Locked (closest first), Unlocked and Pinned were round radio dots while everything
  around them was a button. They now draw as buttons in the app's usual shape, with the
  selected one outlined and tinted in your accent colour, the same way a ticked tag chip
  is. They still work as one exclusive choice per list.

- (`0.54.39`) **Game recap: the button moves to the game's own line**

  Beside the Tags button it made that column wider, which pushed the play-time figures at
  the top right out of their place. The button now sits after the progress bar under the
  game's name, on all three platforms, and the right-hand column is exactly as it was.

- (`0.54.38`) **Game recap: the figures no longer run into their labels**

  On the first `0.54.37` card a full date such as "5 September 2026" was wide enough to
  overlap the "Last unlock" label beside it. Each row on the card now puts the label above
  the value, and a value wider than its row shrinks to fit instead of spilling over it.

- (`0.54.37`) **Game recap: a card for the whole game, whenever you like**

  Every card the app made until now was a session card, produced when a game closed. This
  build adds a card you ask for: open a game on any platform and press Game recap, beside
  the Tags button, and the app draws a card for that game's whole history. It shows your
  completion as a ring, the achievements or trophies you have earned, Gamerscore on Xbox or
  the platinum on PlayStation, your play time, your first and last unlock, and, once the game
  is complete, how long it took from the first unlock to the last. The card opens over the
  page with Copy image, Export PNG and Close; Esc closes it too, and the exported file is
  named after the game, the platform and the day it was made. It follows the same rules as
  the session recap: no ring when the total is not known for certain, no play time or dates
  the platform never reported, and the completion time only when the game is genuinely
  complete. Nothing is uploaded.

- (`0.54.36`) **Two games listed at once: the app asks which one you are playing**

  `0.54.35` picks the game you started last when Xbox lists two at once, but presence alone
  cannot tell a game that is genuinely open from one the service keeps listing after you
  closed it. So when two games are both confirmed active, the app now asks: a popup with the
  two names, and an "Also listed as active" line under the Now playing banner with an "I'm
  playing this one" button. Your answer holds while both stay listed and clears on its own
  when either one goes. The popup follows the Now playing popup setting and asks once per
  overlap; a game that flickers in for a single check asks nothing.

- (`0.54.35`) **Two games listed at once: the app follows the one you started last**

  Xbox presence can list two games as active at the same time, and it can bring back a game
  you closed a while ago for a single check. The app used to treat whichever the service
  listed first as the game you were playing, which is usually the older one, so the banner
  jumped to the wrong game and your session was cut in two. It now follows the game you
  started most recently, once it has seen it on two checks in a row. A game that flickers
  back for one check changes nothing. If you genuinely launch a second game beside a running
  one, the app switches to it about a minute later at the normal cadence.

- (`0.54.34`) **Session summary cards follow the theme**

  Every colour on the card already came from the theme, so a light background gave a light
  card, except the darkened panel behind the artwork, which stayed black. It now goes white
  on a light theme and black on a dark one. A card already on the Recap tab also redraws in
  the new colours as soon as you close Settings after changing a colour, instead of waiting
  for a Sync or a restart.

- (`0.54.33`) **Session summaries refresh after a Sync**

  The cards on the Recap tab are rebuilt from your library rows at startup and when a
  session ends, and nothing else. A card that was waiting for play time or artwork stayed
  stale until you restarted. They now rebuild after every library Sync as well, on Steam,
  Xbox and PlayStation, manual or at startup. Presence and achievement checks are untouched,
  and the rebuild itself makes no request.

- (`0.54.31`) **Colour changes preview in full**

  Picking a background or accent in Settings used to repaint the panels at once but leave
  the text on its old colour until a restart, which on a light background meant light text
  on a light panel until you relaunched. Every colour the theme controls now updates live,
  text included.

- (`0.54.30`) **Light backgrounds work**

  Settings only ever accepted a dark background, because the text was fixed near-white.
  Any colour works now: a dark one shades into panels and light text as before, and a
  light one shades the other way and switches the text, the accent and the status colours
  to darker versions that stay readable. A Light swatch sits beside the dark ones. Colours
  in the middle, where neither text colour reads, are still refused with the measured
  contrast. Until the next build, a colour change shows fully after a restart.

- (`0.54.29`) **Tooltips and message boxes match the theme**

  Tooltips were Windows' white box and the app's own messages were the grey system
  dialog. Both now draw in the app's colours, and a message that needs an answer says
  what its buttons do, such as Restore or Delete, instead of Yes and No. Only the crash
  report dialog stays native, because the window may already be gone when it appears.

- (`0.54.28`) **Account completion has its own column on the Stats tab**

  The totals table is now called Account overview. The percentage that sat in brackets
  after your unlocked counts is its own Account completion column, a bar and the figure to
  two decimals, and hovering the bar tells you how many more unlocks reach the next whole
  percent. The unlocked header is now a trophy, and 100%'d is now Completed games.

- (`0.54.16`) **Steam works without public game details**

  The Steam Web API refuses to share achievements unless a profile's "Game details" privacy
  setting is Public, so the app showed an empty library for anyone unwilling to change it. A
  new option in Settings, "My game details aren't public", reads your achievements from the
  Steam client on this PC instead: your games list fills in, unlocks pop as you earn them with
  their real times, and the achievement lists come from Steam's public per-game data. What one
  PC cannot know stays honest: a game never played on this machine shows "? /" and "not tracked
  on this PC yet" rather than claiming zero, and unlocks earned on another PC or Steam Deck are
  only picked up once the game is played here.

- (`0.54.15`) **Older Xbox 360 session summaries are whole again**

  `0.54.12` fixed the empty summary for an Xbox 360 game, but only for sessions recorded from
  then on. A summary saved before it still carried the console's number for the game rather
  than the library's, so it kept coming up with no all-time achievements, no Gamerscore and no
  artwork. When a saved summary's number matches nothing, the app now looks the game up by its
  name instead, provided exactly one game in your library has that name. Nothing stored is
  changed.

- (`0.54.14`) **A first-time game's session summary no longer calls itself Xbox 360 when it is not**

  The summary decided between Xbox and Xbox 360 by whether the game had any recorded play time,
  and a game you had just played for the first time never does until the next sync. So the
  first card for a brand-new game said Xbox 360 whatever it was, including one played on PC.
  The console or PC that reported you playing is now used instead, and the play-time guess is
  kept only for a card rebuilt after a restart, where it is reliable.

- (`0.54.13`) **The what's new box no longer reappears every time you open the same build**

  In `0.54.10` to `0.54.12` the box came back on every launch, not just the first one after
  an update. The launch was checking whether there was anything at all to show, and the list
  of things still being tested always is, so it never stayed quiet. It now opens only when
  the build you have just moved to actually changed something. The still-in-testing list is
  unaffected and is always available from the What's new button on the About page.

- (`0.54.12`) **An Xbox 360 game's session summary is no longer half empty**

  A backwards-compatible Xbox 360 game is known by two different numbers: one when the console
  says what you are playing, another in your library. The session was recorded under the first
  and the summary looked for the second, so the card showed how long you played and nothing else.
  No all-time achievements, no Gamerscore, no artwork. The session is now carried across to the
  library's own entry the moment it appears, keeping its start and its clock, so the card is
  complete. This applies only to Xbox 360 games; nothing changes for anything else.

- (`0.54.11`) **The what's new box asks for bug reports where you will actually read it**

  The request to report bugs sat under the list of things still being tested, in small grey
  text, which is the least-read spot in the box. It now sits above that list in your accent
  colour and reads "Please report any bugs you find with these." The heading is simply
  "Still in testing".

- (`0.54.10`) **What's new is one list, hides nothing, and can be opened again whenever you want**

  The box that appears after an update used to show a separate block for each version you had
  skipped, and folded two of its four sections away behind drop-downs. It now gathers everything
  since your last build into a single list, shows every section openly, and puts a short note
  under anything that has not been confirmed working yet. Work that is still unproven from builds
  you already had is carried in a section of its own, so it does not quietly disappear the moment
  a newer build arrives.

  Settings, About also gains a What's new button that opens the same list again, showing exactly
  what you were shown when you updated. It is there so you can go back and check what is still
  being tested, and say so if one of them does not work.

- (`0.54.9`) **The Xbox Insider Hub no longer shows up as a game you are playing**

  Like the Xbox mobile app before it, the Insider Hub is an app with no achievements, so
  opening it no longer puts a now playing banner up, starts a session or leaves a session
  summary behind.

- (`0.54.8`) **A PlayStation game you play for the first time keeps one session**

  The PlayStation side already added a new game to the list within about a minute of Sony
  listing it, but the session that had started before that was treated as a different game
  once the real entry appeared: a "Stopped tracking" note for a game you were still playing,
  followed by a fresh session that started late and left out any trophies earned in the
  meantime. The session now carries straight over to the real entry, keeping its start time
  and counting trophies from when it began.

- (`0.54.7`) **An Xbox game you play for the first time shows up at once, and its session summary counts everything**

  An Xbox game the app had never seen before did not appear in the list until you pressed
  Sync, even though it was being tracked and its achievements were being recorded from the
  first minute. Worse, the session summary took its starting point from the moment the game
  finally appeared in the list, so the unlocks earned before that were left out: a first
  session of 53 minutes and 11 achievements was summarised as 5. The game now joins the list
  the moment the app first reads its achievements, a few seconds after it starts, named as
  Xbox reports it, with its artwork arriving on the next sync, and the summary counts from
  that first read.

- (`0.54.6`) **The same fix for PlayStation**

  PlayStation had the identical hole: one presence check that stopped naming your game cleared
  the now playing banner and the tracking line, dropped the faster trophy checks for that game,
  and told the session recorder you had stopped, so a session summary could appear while you were
  still playing. A check that stops naming the game is now only a claim, and the app looks again
  within seconds before accepting it. The PlayStation timing was never as bad as the Xbox one,
  because that presence check runs every thirty seconds either way.

- (`0.54.5`) **A brief hiccup in Xbox presence no longer looks like you quit the game**

  Xbox sometimes reports that nothing is running while a game is still open. The app used to
  believe that on the spot: the now playing banner, the tab dot and the tracking line all
  cleared, the play timer stopped and later restarted from zero, and a session summary could
  appear for a session you were still in the middle of. It also went quiet at the same moment,
  because with nothing apparently running it drops to its five minute idle check, so it could
  stay wrong for five minutes. A game vanishing from a presence check is now only a claim: the
  app looks again within seconds and accepts that you stopped only when a second check agrees.
  Really quitting a game is noticed about five seconds later than before.

- (`0.54.4`) **The Xbox real-time sign-in offered during first-run setup now actually saves**

  If you connected Xbox through first-run setup and accepted the optional real-time unlocks, the
  Microsoft sign-in you completed was discarded. Nothing was stored, so unlocks kept arriving on
  the ordinary checks and nothing told you why. **This never worked, in any build from `0.53.8`
  onward.** Setting it up from Settings, Xbox was always fine, and if you used the first-run step
  you can simply connect again there.

- (`0.54.2`) **Steam setup now detects private game details**

  The last step of Steam setup asks for your library, which is the only way to see that setting.
  If nothing comes back it tells you your key works but Steam returned no games, and links
  straight to your privacy page, instead of reporting a successful connection and leaving you
  with a library that silently stays empty. **This was listed as a feature of `0.54.0` and did
  not work.** Setup checked only your key and your profile, and neither of those is affected by
  the Game details setting, so the warning it promised could never appear.

- (`0.53.5`) **One Xbox title failing no longer stops the others being watched**

  A single problem game used to end the whole polling cycle, so other running games went
  unwatched for reasons that had nothing to do with them.

- (`0.53.4`) **A sync that finishes with failures says so**

  If games could not be fetched, a message names how many failed and how many worked, and stays
  until you dismiss it. The status bar keeps a running count. Steam only for now.

- (`0.53.3`) **One game Steam refuses no longer stops your whole library syncing**

  Steam sometimes declines to hand over a single game even when your profile is public. That
  used to end the entire sync and report that your profile was private, which was not true. The
  rest of your library now carries on and the awkward game is retried.

- (`0.52.72`) **Xbox backs off when its real-time connection keeps being refused**

  If Xbox repeatedly refuses the real-time presence connection, the app now waits longer
  between attempts, spacing them out to 5, 10, 15 and then 30 minutes, instead of retrying
  every five minutes indefinitely. An accepted connection resets it. Nothing about this is
  visible when things are healthy; it exists to stop a bad spell wasting your hourly Xbox
  request allowance.

## Licence change (build `0.54.1`, 16 August 2026)

Achievement Tracker is now **free software under the GNU General Public License v3.0**,
and its full source is public. It was previously personal-use-only with no redistribution
permitted. You may now use it, study it, change it, and pass it on, provided anything you
pass on carries the same licence and its source is available too.

It is free and always will be. Nobody is authorised to sell it. If you paid anyone for
this app, demand a refund.

## Milestone `0.54.0`, 15 August 2026

### Features

- **First-run setup walks you through it.** A fresh install asks which platform to
  connect first, then steps through that one platform: short instructions with the page
  you need one click away, and the connection checked before it says it worked.
- **Steam setup catches the silent one.** **This did not work in `0.54.0`. It is fixed in
  `0.54.2`.** It was meant to tell you when your key works but your game details are
  private. Setup checked only your key and your profile, and neither of those is affected
  by that setting, so the warning it promised could never appear.
- **Add another platform** is offered once the first is done, so you never meet three
  sign-ups at once, and platforms you have already connected drop out of the list.

### Fixes

- Clicking a game selects it on the first click. Clearing the orange new-achievement
  highlight moved to a double-click or a right click.
- Hovering a game row now visibly responds, so you can see what you are about to click.
- The setup screen no longer offers a duplicate platform button, which could crash when
  clicked (`0.53.9`).

### Improvements

- A selected game is highlighted in your accent colour instead of the system blue.
- Settings, Health keeps each platform's rows together.
- Bug reports point at the issue tracker and tell you to search your fault code first,
  since the same problem produces the same code for everyone.
- The what's-new dialog now also lists anything in the build that is still being tested,
  rather than showing only finished work.

## Milestone `0.53.0`, 14 August 2026

### Features

- Your total play time and a live session timer sit beside each game's Refresh button.
- Xbox game launches and quits are detected the moment they happen, pushed by Xbox
  rather than waiting for the next check.
- The Xbox tooltip and the Health page tell you which real-time layer is covering you.
- Bug reports carry a fault code, so two people hitting the same problem produce the
  same code.

### Fixes

- The Xbox mobile app no longer shows up as a game you are playing.
- The taskbar button shows the right icon and name.
- A brand-new Steam game the library APIs have not listed yet is named properly.
- A recap adopts its game's real name and DLC batch name when they arrive late.
- Saving settings no longer records a false failure.

### Improvements

- Idle and AFK Xbox checks cost a fraction of the API calls they used to.
- A brand-new game's achievement icons arrive in seconds instead of a minute.
- Recap headlines read naturally: "3 Achievements worth 600 G", matched across card and
  digest.

## Milestone `0.52.0`, 6 August 2026

### Features

- PlayStation trophies now appear within seconds of earning them, not minutes.
- A session recap when you stop playing: what you unlocked, how long you played, and how
  it compares.
- The Recap tab keeps a short history, so a recap you missed is still there later.
- A Stats calendar showing every day you have unlocked something.
- A "While you were away" digest covering anything earned while the app was closed.
- A Health page in Settings reporting the state of each connection, without contacting
  anything.

## Earlier releases

`README.md` summarises the milestones before this, back to the first Steam-only build.
`docs/RESEARCH-SUMMARY.md` covers what was investigated along the way and how each one
turned out, including the ideas that proved impossible.
