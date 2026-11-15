# Changelog

**Latest build: `0.55.132`, 15 November 2026.**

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

- (`0.55.6`) **Housekeeping, no change in behaviour**

  The Updates folder (`0.55.2`) and its follow-up fix (`0.55.4`) were confirmed working in
  real use, so their entries moved up to this section and the in-app what's new no longer
  marks them as still being tested. Nothing else changed in this build.

- (`0.55.5`) **Check for updates whenever you like**

  The Updates folder was only looked at when the app started and every ten minutes. There
  are now two ways to look on demand. The tray icon's menu has **Check for updates**: if a
  newer build is in your folder the window opens with the Update button showing, and if
  not, a hidden window stays hidden and the status bar says you are up to date. In
  Settings, under Updates folder, a **Check now** button refreshes the line that says what
  is in the folder and the Update button along with it. If no folder is set yet, the check
  says so.

- (`0.55.4`) **The Update button appears as soon as you choose the Updates folder**

  Choosing the Updates folder in Settings only refreshed the line beneath it. The Update
  button at the top of the window was looked for when the app started and every ten minutes,
  and nowhere else, so a newer build already sitting in the folder stayed unannounced until
  a restart. Choosing or clearing the folder now looks straight away.

- (`0.55.2`) **Update from a folder you choose**

  Settings has a new Updates folder. Point it at wherever you download new builds, either
  the zip exactly as GitHub provides it or a folder you have already unzipped, and the app
  looks there when it starts and every ten minutes. When it finds a build newer than the
  one running, an Update button appears at the top of the window. Applying it unpacks the
  zip if needed, checks the exe against the SHA256.txt beside it and refuses a download that
  does not match, keeps a copy of the old exe as `.pre-update`, copies the new files in and
  restarts the app. Nothing is fetched from the internet; the app only looks in the folder
  you chose. This is for the published build; the developer's Debug build keeps offering
  its own staged build as before.

- (`0.55.1`) **The app can live in the system tray**

  A tray icon is shown the whole time the app runs. Left-click or double-click it to open
  the window; right-click it for Open, Sync now (all three platforms) and Exit. A new
  Settings option, "Keep running in the tray when closed", makes the window's X hide the
  app to the tray instead of quitting, so tracking and popups carry on; it is off by
  default, so nothing changes until you turn it on. Start with Windows now starts the app
  hidden in the tray: the registered command carries a switch that only a sign-in launch
  uses, so double-clicking the exe yourself still opens the window. The icon talks to
  Windows directly, so the menu looks like every other tray menu on your PC and no
  library was added.

## In testing

Present in the latest build and working as far as automated checks can tell, but not yet
verified in real use. Listed so you know they are there and can keep an eye on them.
Newest first, with the build each one arrived in at the start of the line.

- (`0.55.132`) **Housekeeping, no change in behaviour**

  The in-app what's new now lists the builds below (`0.55.110` to `0.55.131`). Nothing else
  changed in this build.

- (`0.55.131`) **A filter button is always lit on the Xbox list**

  When you moved from a game with the "Required for Mythic" filter on to a game without a
  Mythic group, the list switched back to All but none of the filter buttons was lit. The
  buttons now always show the filter in use.

- (`0.55.130`) **The tray's Sync and Check for updates work during "Wait before starting"**

  While the app was waiting to start after sign-in, the tray's "Sync now" did nothing and
  "Check for updates" said no Updates folder was set, because your settings had not loaded
  yet. Either one now ends the wait, lets the app start, and then does its job.

- (`0.55.129`) **The Stats calendar changes colour with the theme**

  After saving a new theme, the unlock calendar on the Stats tab kept the old colours until
  you left the tab and came back. It now repaints as soon as Settings closes.

- (`0.55.128`) **Window buttons show up on a light theme**

  With a light background, the minimise, maximise and close buttons at the top of each window
  were drawn white on a light bar and were hard to see. They now follow the theme: dark on a
  light background, light on a dark one.

- (`0.55.127`) **Grey text stays readable on any background you pick**

  With some light or mid-grey custom backgrounds, the app's grey secondary text
  (descriptions, times, hints) was hard to read. That text is now darkened or lightened just
  enough to read on your background, the way the accent already is. The built-in themes are
  unchanged. A colour with transparency is no longer accepted as a theme colour.

- (`0.55.126`) **The Stats tab always shows the platform you picked**

  Changing the Stats platform filter (or deleting a goal) while the tab was still filling in
  was ignored, so the tab could show "All platforms" under a filter reading "Xbox" until
  something else refreshed it. A change made mid-refresh is now applied as soon as that
  refresh finishes.

- (`0.55.125`) **A new pop-up no longer lands on top of one still showing**

  Pop-ups stack in a corner. When an older one went away, the next new one could appear
  exactly over one that was still showing and hide it. A new pop-up now takes the first free
  place in the stack, and a taller pop-up (such as "Which game are you playing?") leaves
  enough room so the ones beside it don't overlap.

- (`0.55.124`) **The setup wizard waits for its check to finish**

  While the first-run setup checks a key or token, its other buttons now wait too: pressing
  Enter again no longer starts a second check, Back and Skip are off, and the window stays
  open until the check is done. Before, the result could land on the wrong platform's step,
  or be saved where the app no longer looked.

- (`0.55.123`) **A second message waits its turn instead of borrowing your answer**

  If the app needed to show a message while another was already on screen, the second one
  was never shown and quietly took your answer to the first. Messages now queue: each is
  shown in turn and gets its own answer.

- (`0.55.122`) **Esc on "What's new" no longer throws away your Settings changes**

  Pressing Esc on the "What's new" window opened from Settings, About used to cancel
  Settings behind it (losing anything you had changed) and leave the window open. Esc now
  closes "What's new" and leaves Settings as it was.

- (`0.55.121`) **The app is never left running with no window and no tray icon**

  When Windows starts the app hidden at sign-in, it lives in the tray. If Windows was too
  busy to accept the tray icon, the app kept running with no way to open it. It now asks
  again a few times, and if Windows still refuses it opens the window instead.

- (`0.55.120`) **A restore that is retried keeps your safety copies**

  If restoring a backup stopped part-way (for example a file was locked), the next start
  tries again. That retry used to overwrite the safety copies of the files it had already
  restored, losing the only copy of what you had before. Those copies are now left alone.

- (`0.55.119`) **Goals belong to the account they were set for**

  After switching a platform to a different account, goals set for the old account were
  measured against the new one, and could even be marked complete by it. Those goals are
  now hidden while the other account is connected and come back when you switch back.

- (`0.55.118`) **Bug report fault codes stay the same between versions more often**

  A bug report's fault code is meant to be the same for the same problem in any version, so
  reports can be grouped. Problems inside some kinds of code got a new code whenever
  unrelated code nearby changed; those now keep their code. Codes for those problems differ
  from the ones earlier builds gave.

- (`0.55.117`) **A late unlock reaches the recap card**

  The first recap card appears 90 seconds after you stop playing. An unlock that reached the
  app after that (a slower check, Steam confirming late, or a Sync) used to be left off the
  card for good. When the session finishes, the card is now quietly replaced with the newer
  figures if they changed. No second pop-up.

- (`0.55.116`) **The bug report now says it may name recently played games**

  The bug report, its Settings tooltip and both readmes said it contained no game names,
  but its recent events can include the names of games you played recently (they help pin
  down what went wrong). The wording now says so. The report's contents are unchanged.

- (`0.55.115`) **Updating works in a folder whose name has a % sign**

  A `%` in the app's folder name (for example "Games 100%") broke the small script that
  swaps in an update, so the update could land in the wrong folder. Paths in that script are
  now written so Windows reads them as they are.

- (`0.55.114`) **A mislabelled update zip can no longer install an older version**

  An update zip's version used to come from its file name only, so a renamed zip could
  replace the app with an older build, which then offered the same zip again. The app now
  reads the version of the program inside and refuses the update when the two disagree.

- (`0.55.113`) **A failed update now says why**

  When Windows will not let an update replace the app's file (for example the app sits in
  Program Files, or an antivirus scan is holding it), the app reopens on the version you
  had and now tells you the update was not installed and what to try, instead of reopening
  as if nothing had happened.

- (`0.55.112`) **An RPCS3 folder on a slow or sleeping drive no longer freezes the window**

  Checking the RPCS3 folder, starting to watch it and looking for game icons now happen in
  the background, and the app remembers where RPCS3 keeps its trophies instead of reading
  its settings file every time a game is selected or a row repaints. With RPCS3 on a network
  drive that stops answering, the window used to stop responding at launch and when picking
  a game.

- (`0.55.111`) **A stalled image download can no longer freeze the recap cards**

  An image that started downloading and then stopped arriving used to wait forever. On the
  Recap tab that held up the card being drawn and every card after it until the app was
  restarted. Every image download now gives up after 20 seconds and the card is drawn
  without that picture.

- (`0.55.110`) **RPCS3 finds trophies when its emulator folder was moved in its settings**

  If RPCS3's own `config\vfs.yml` sets a different emulator folder, the app now reads the
  trophies from there instead of looking beside `rpcs3.exe` and finding none. A relative
  folder in that file is now read from the RPCS3 folder, not from wherever the app started.

- (`0.55.109`) **Housekeeping, no change in behaviour**

  The in-app what's new now lists the build below (`0.55.108`). Nothing else changed in this
  build.

- (`0.55.108`) **Xbox no longer drops a game you are still playing**

  Microsoft's presence service can lose a running game for a few minutes (seen with Gears
  of War: E-Day and Guitar Hero 2). The app used to end the session after two reads about
  five seconds apart; it now waits two minutes, and keeps the game tracked for ten minutes
  after its last achievement progress or unlock. A real quit is published up to two minutes
  later than before. The diagnostics log now says why a game went missing: still listed by
  Microsoft but not in the foreground (for example the guide open), or not listed at all.

- (`0.55.107`) **Housekeeping, no change in behaviour**

  The in-app what's new now lists the build below (`0.55.106`). Nothing else changed in this
  build.

- (`0.55.106`) **Finishing a Steam achievement set says so**

  For games that use Steam's achievement sets, the unlock that finishes a set now shows
  "SET COMPLETE" with the set's name on its pop-up ("100% COMPLETED!" still wins when the
  same unlock finishes the whole game). Once Steam says a game's base set is complete, the
  game's row shows a green star beside its tick, the same mark Xbox games get for Mythic.
  The star appears at once when you finish the base set while the app is open.

- (`0.55.105`) **Housekeeping, no change in behaviour**

  The in-app what's new now lists the build below (`0.55.104`). Nothing else changed in this
  build.

- (`0.55.104`) **Steam completion counts follow Steam's rules**

  For games that use Steam's achievement sets, the app now counts what Steam counts.
  Achievements Steam has retired ("archived") no longer count: one you earned is listed under
  "Archived" at the bottom, one you never earned is not shown. Sets for DLC you don't own no
  longer count either: they stay in the list, dimmed and marked "Not owned, not counted". The
  game's figures, its green tick, the Stats tab, goals, recap cards and the 100% toast all use
  the same rule. Which DLC you own comes from your public Steam achievements page; if that
  can't be read (a private profile or local mode), DLC sets still count and the game's count
  says so when you hover it. After each launch the app quietly reads the sets for any game
  played since it last looked. This build updates the app's data to a new format the first
  time it runs, after which older builds can no longer open it.

- (`0.55.103`) **Housekeeping, no change in behaviour**

  The in-app what's new now lists the build below (`0.55.102`). Nothing else changed in this
  build.

- (`0.55.102`) **Steam games show Steam's own achievement sets**

  Steam now lets developers split a game's achievements into named sets, such as a DLC or a
  game mode (TF2's classes, Brotato's two DLCs). For a game that uses them, the achievement
  list is now grouped under Steam's own set names, in Steam's order, instead of the app's
  "Title Update" groups. The sets are read the first time you open the game each run. These
  groups are Steam's, so they can't be renamed or sorted by hand. This build updates the
  app's data to a new format the first time it runs, after which older builds can no longer
  open it.

- (`0.55.101`) **Housekeeping, no change in behaviour**

  The in-app what's new now lists the two builds below (`0.55.99` and `0.55.100`). Nothing
  else changed in this build.

- (`0.55.100`) **Xbox 360 games show their box art**

  For Xbox 360 games, Xbox only supplies the small old dashboard picture, not the game's
  cover. The game list and the recap cards now show the cover from Microsoft's old Xbox 360
  store instead, and fall back to the old picture if a cover is not available. One known
  mistake in Microsoft's own store: 2006 FIFA World Cup shows the FIFA 06: Road to FIFA World
  Cup cover.

- (`0.55.99`) **Xbox 360 games show their Mythic again**

  Since mid-October, Microsoft's achievements service has stopped describing Xbox 360 games
  at the version the app asks for, so a 360 game you had completed lost its Mythic star the
  next time you played it, and a newly completed one never got it. The app now asks again at
  the older version Microsoft still answers for these games, and an empty answer no longer
  removes what the app had already stored. Games that came back empty are asked again
  automatically within a day, or at once when you press Refresh on the game.

- (`0.55.98`) **Housekeeping, no change in behaviour**

  The in-app what's new now lists the two builds below (`0.55.96` and `0.55.97`). Nothing
  else changed in this build.

- (`0.55.97`) **Steam progress counters and hidden achievements work again**

  Steam replaced its community achievements page in mid-October 2026, alongside its new
  achievement sets beta. The old page, which the app read for the "47 / 100" counters on
  locked Steam achievements, now redirects to a new one for every game, so the counters
  had quietly stopped appearing. The app now reads the new page, which also lets two
  achievements with the same name each get their own counter. Revealing a hidden Steam
  achievement had stopped working on some games too (Valve's own, such as Team Fortress 2
  and Portal 2). Hidden descriptions now come from Steam's public achievement list first,
  which needs no public profile, so the reveal also works in local mode. The old feed is
  still used if that list has nothing.

- (`0.55.96`) **The Mythic star reaches games you never open**

  Each time the app starts, after the Xbox library syncs, it asks Microsoft for the Mythic
  data of every game you have unlocked something in and that has changed since it last
  asked. This uses your real-time unlocks sign-in, not your OpenXBL key, so it spends none
  of the 150 requests an hour. It runs quietly in the background, one game every few
  seconds, and the stars appear as the answers arrive. Without the real-time sign-in it
  does nothing.

- (`0.55.95`) **Housekeeping, no change in behaviour**

  The in-app what's new now lists the nineteen builds below (`0.55.76` to `0.55.94`), and
  their entries were added to this file. Nothing else changed in this build.

- (`0.55.94`) **An unreadable RPCS3 drive can no longer close the app from Settings**

  Listing RPCS3 profiles in Settings did not handle a drive that dropped or refused access
  part-way through, so a Browse or Clear click could close the app. It now shows no
  profiles instead.

- (`0.55.93`) **"100% COMPLETED!" appears once when a set is finished**

  When one batch of trophies finished a set on RPCS3 or PlayStation (usually the last
  trophy and its platinum together), every pop-up in the batch said "100% COMPLETED!". Now
  only one does: the platinum if it is in the batch, otherwise the last trophy earned.

- (`0.55.92`) **A damaged RPCS3 game file can no longer crash "Link to a game"**

  A malformed PARAM.SFO could make the title reader's size check wrap around, so opening
  "Link to a game" could close the app or show a garbage title. The check now works with
  larger numbers and such a file simply has no title.

- (`0.55.91`) **An RPCS3 trophy earned while the app is starting now pops up**

  The watcher took its starting point after the start-up scan, so a trophy written during
  that scan was treated as already seen and stayed unannounced until the next trophy in the
  same game. It now starts from before the scan and reads any set that changed at once.

- (`0.55.90`) **An RPCS3 trophy found by Rescan or Sync now pops up**

  A Rescan (or the tray's Sync now) that found a newly earned trophy before the watcher did
  saved it silently: no pop-up, banner or unread badge. It now announces it. The scan at
  start-up still announces nothing, as before.

- (`0.55.89`) **After restarting RPCS3, a trophy set links to the right game**

  The app noticed an RPCS3 restart only when the log got shorter. If the new log had already
  grown past where the app stopped reading, it was read from the middle and a trophy set
  could be linked to the game played before. Each RPCS3 run's log header now identifies it.

- (`0.55.88`) **RPCS3 tracking uses much less memory in the background**

  The RPCS3 log reader set aside 1 MB of memory every 5 seconds, even when nothing new had
  been written. It now does nothing when the log has not grown and reuses its buffer.

- (`0.55.87`) **The "Required for Mythic" filter survives a game switch**

  Every Xbox game you opened reset the filter to All, even when the next game also had a
  Mythic group. It now stays on, and falls back to All only for a game without one. (Mythic
  data is not live yet, so this is not visible today.)

- (`0.55.86`) **The Xbox unlock pop-up no longer waits for the app to save**

  The pop-up appeared only after a settings save and a database write, so a sync running at
  the same moment could delay it by seconds. It now appears first and the saving follows.

- (`0.55.85`) **A partial Xbox list no longer keeps a stale tracking line**

  When an Xbox list could not be read in full, its status line was not recognised as the
  tracker's own, so "Tracking unlocks in real time." could stay after tracking stopped. The
  line now updates, and the note that the list is partial stays with it.

- (`0.55.84`) **The Xbox Mythic connection checks certificates like the rest of the app**

  The new connection for Mythic group data skipped the certificate revocation check and the
  app's identifying header that every other connection uses. It now uses the same settings.
  A new check catches any future connection that forgets them.

- (`0.55.83`) **No flood of warnings on the Health page while real-time unlocks are down**

  With the real-time Xbox connection down, every presence check tried to subscribe each game
  again and logged a warning each time. It now waits for the connection to return, which
  subscribes them all.

- (`0.55.82`) **Xbox Mythic group data saves correctly in odd shapes**

  A group listed twice would have failed the whole save, extra members could be invented
  for a group the server had already listed, and a database error there went unlogged. All
  three are fixed. (Mythic data is not live yet.)

- (`0.55.81`) **An empty answer from Xbox Live keeps OpenXBL's Mythic data**

  When OpenXBL sent real Mythic group data and the app's own request then came back empty,
  the empty answer replaced it. The real data now stays. (Mythic data is not live yet.)

- (`0.55.80`) **An unlock with an Xbox game open no longer shrinks its total**

  For a game whose list is shorter than its total (like Gears of War 4: 165 listed of 200),
  earning an achievement with the game open dropped the row's total to the number listed.
  The total now only ever goes up there.

- (`0.55.79`) **A failed Mythic group check waits before asking again**

  A failed request for an Xbox game's Mythic group data was repeated every time the game was
  opened. It now waits an hour, or longer if Xbox Live asks it to. (Mythic data is not live
  yet.)

- (`0.55.78`) **A database error while loading Steam no longer closes the app**

  If the app's local database was busy while the Steam library or a game loaded, the error
  closed the whole app. It now shows a message saying so, and a refresh tries again.

- (`0.55.77`) **Disconnecting Steam mid-game clears Now playing**

  Removing the Steam key in Settings while a game was running left "Now playing" up and the
  session timer running for the rest of the session. Both now stop, and the session is
  paused rather than ended.

- (`0.55.76`) **Opening a Steam game no longer cancels Refresh library**

  Clicking a game while Refresh library was running cancelled the refresh without a word:
  the list was not rebuilt and no background sync started. The refresh now carries on.

- (`0.55.75`) **Housekeeping, no change in behaviour**

  The in-app what's new now lists the eight builds below (`0.55.67` to `0.55.74`).
  Nothing else changed in this build.

- (`0.55.74`) **DLC names are no longer borrowed from a sequel**

  The app names a game's DLC groups from the same game on PlayStation or Steam when you own
  it there. It used to accept any name that contained the other, so "Doom" could take its
  DLC names from "DOOM Eternal", or "Hitman" from "HITMAN 3". Now the names may differ only
  by edition words, such as "Complete Edition", "Remastered", "Director's Cut", "PS5" or a
  year.

- (`0.55.73`) **The DLC sorter opens faster on big games**

  Working out which DLC each achievement belongs to repeated the same expensive step
  thousands of times on games with many DLC, which could freeze the app for a few seconds
  before the sorter appeared. The step is now done once per word.

- (`0.55.72`) **The DLC sorter learns of new DLC while the app stays open**

  The DLC sorter asks the Steam store which DLC a game has, and kept that answer for as
  long as the app ran. With the app living in the tray for days, a DLC released after the
  first look was never offered. The list is now asked for again once it is a day old; if
  the store does not answer, the sorter uses the list it already had.

- (`0.55.71`) **An odd DLC date from the Steam store can no longer close the app**

  If the Steam store sent a DLC release date outside the calendar (a garbled value), opening
  the DLC sorter from a menu could close the app. The date is now treated as unknown and
  the DLC is still listed.

- (`0.55.70`) **Housekeeping: a Steam artwork check logs every failure**

  When the app re-checks a Steam game whose icons have not arrived yet, a database error
  during that check used to vanish without a trace. It is now written to the diagnostics
  log like every other failure. Nothing you would see changes.

- (`0.55.69`) **The "click to sort" pop-up works for the game already open**

  When new achievements turned up for the game you were looking at, the pop-up said "Click
  to sort them into a DLC group", but clicking it did nothing because the game was already
  selected. It now opens the DLC sorter, on Steam and Xbox.

- (`0.55.68`) **RPCS3 in three places it was missing**

  "Mark all read" now clears the new-unlock badges on RPCS3 games too. The warning that an
  update restarts the app while you are playing now counts an RPCS3 game. And an RPCS3
  recap card takes its game name from the RPCS3 tab, not from a PlayStation game that
  shares the same trophy list.

- (`0.55.67`) **One refused game no longer stops the Steam library check**

  Steam sometimes refuses the achievements of a single game even on a public profile. If
  that game happened to be the first one checked, the whole background check stopped and
  the Steam tab said your game details were private. The check now carries on to the next
  game; only three refusals in a row with nothing succeeding in between, which is what a
  genuinely private profile looks like, stop it and show that message.

- (`0.55.66`) **Housekeeping, no change in behaviour**

  The in-app what's new now lists the eighteen builds below (`0.55.48` to `0.55.65`).
  Nothing else changed in this build.

- (`0.55.65`) **RPCS3 trophies are announced exactly once**

  In a rare timing, for example saving Settings just as RPCS3 wrote a trophy, the app
  could read RPCS3's trophy file twice, overlapping, and store the older copy last. The
  trophy was then either announced twice or saved with no pop-up at all. Trophy reads now
  happen one at a time, and the app finishes any read in progress before it restarts
  RPCS3 tracking.

- (`0.55.64`) **Clicking RPCS3's own window no longer ends your session**

  The app knows which RPCS3 game is running from the title of RPCS3's window on top.
  Clicking RPCS3's main window during a game briefly showed no game, and that single look
  ended the session: a split session, a recap card mid-game and a second "now playing"
  pop-up. It now takes two looks in a row without the game, the same as Xbox and
  PlayStation, before a session ends.

- (`0.55.63`) **RPCS3 tracking starts once its drive is ready**

  If your RPCS3 folder is on a drive that is not ready when the app starts (a USB or
  network drive, for example, when the app starts with Windows), RPCS3 tracking never
  started that day: no pop-ups, no now playing, no sessions. The app now checks again
  quietly every minute and starts tracking as soon as the folder can be read, and a
  Rescan or Sync that finds it starts tracking straight away.

- (`0.55.62`) **Restore backup closes the app properly**

  With "Close to tray" on, choosing Restore backup in Settings only hid the window, so the
  app carried on with the old data and the restore waited until you next quit it. The app
  now exits for real, and the restore applies when you open it again.

- (`0.55.61`) **RPCS3 trophy pictures are read only from your RPCS3 folder**

  A safety tightening. The app reads RPCS3's trophy pictures straight from disk, and it
  now reads them only from the RPCS3 folder you chose in Settings. Before, a picture path
  pointing at a network location would also have been opened, which could make Windows
  offer your sign-in to that computer. Nothing is known to have sent such a path.

- (`0.55.60`) **Recap cards use your local time**

  Dates on saved recap cards, and the time in exported card file names, were in UTC, so
  in UK summer time they were an hour behind, and a late-evening session could carry the
  next day's date. They now use your computer's local time.

- (`0.55.59`) **No false "PlayStation connection expired" banner**

  Sony sometimes turns down a perfectly good sign-in once. If that happened while the app
  was loading your PlayStation library or a game's trophies, the amber "your NPSSO token is
  no longer valid" banner came up and stayed for the whole session, even though everything
  kept syncing. Now it takes two refusals in a row, the same rule the background checks
  already used, and the banner goes away as soon as a sign-in works.

- (`0.55.58`) **The recap card on screen updates when its details arrive**

  If you opened the Recap tab in the first half minute after starting the app, the card
  could show a placeholder name or art, and stay that way (Export and Copy saved it too)
  until you clicked another session. The card on screen now redraws as soon as the
  corrected details arrive.

- (`0.55.57`) **The Changes button appears on the first look at a changed game**

  When a developer changes a game's achievement list, the Changes button under Tags only
  appeared after you clicked away and back. It now appears as soon as the app notices the
  change, while the game is open.

- (`0.55.56`) **Updating copies only the app, never anything else**

  Applying an update now replaces only the app's own exe, keeping its current name, and
  never copies other files into its folder. Before, an update could copy everything from
  the download (a README, a licence, or with an unzipped download even a whole Downloads
  folder) over files of the same name next to the app, and an exe you had renamed was never
  actually updated. An exe unzipped straight into the Updates folder itself is no longer
  offered as an update; unzip into its own folder, or leave the zip as it is. If the copy
  cannot be made, the app gives up after a few tries and reopens the previous version.

- (`0.55.55`) **A start with Windows that fails now says so**

  If the app could not start properly when launched with Windows (for example because its
  data needs a newer build), it used to sit in the tray doing nothing. It now opens the
  window and shows the same error message a normal launch would.

- (`0.55.54`) **A missing settings file is restored from its backup**

  If the settings file had disappeared but its backup copy was still there, the app used
  to start as if it had never been set up, with every account disconnected. It now puts
  the backup back and tells you once: "Your settings file was missing, so it was restored
  from its backup."

- (`0.55.53`) **Saving Settings while the file is in use no longer closes the app**

  If another program (an antivirus scan or a backup, for example) had the settings file
  open at the moment you saved, the whole app closed. Now Settings stays open with your
  changes and says so, and you can press Save again. A new Xbox real-time sign-in is kept
  until that save works, instead of being lost.

- (`0.55.52`) **A damaged Steam stats file can no longer crash the app**

  If one of Steam's own achievement stats files on this PC was damaged (for example
  filled with zeros after a crash), the app could close every time that game started. It
  now treats such a file as unreadable and carries on.

- (`0.55.51`) **Achievements earned while the app was closed no longer pop up**

  An achievement or trophy found when the app starts, earned more than 15 minutes earlier,
  no longer shows a pop-up, plays the sound or brings the window forward, on any platform.
  It still appears in the unlock history, the unread count and the game's badge. Before,
  only the small banner inside the app followed this rule.

- (`0.55.50`) **No early "Mythic" pop-up when a game has grown**

  The "MYTHIC ACHIEVEMENT EARNED!" pop-up is decided from Xbox's list of the game's
  original achievements, which the app refreshes about once a week. If a game update added
  achievements since then, the pop-up could fire one achievement too early. It now waits
  in that case, and the Mythic star and card still follow Xbox's own answer a moment later.

- (`0.55.49`) **The Xbox sign-in stays good after a Settings save or closing the app**

  The background check for Xbox "Mythic" group data now stops with the Xbox real-time
  sign-in it uses. Before, it could keep running through a Settings save or the app
  closing, and in a narrow timing leave the sign-in needing a reconnect or write to the
  cache after the app had closed it. It also no longer renews your Microsoft sign-in
  every time that service turns a request down.

- (`0.55.48`) **No pause when the app starts or when Settings are saved**

  Opening the local cache checks it for damage and refreshes its backup copy, which takes
  a noticeable fraction of a second on a large cache. That used to happen with the window
  frozen when the app started, and again every time you saved a platform setting. The
  start-up check now runs in the background, and saving Settings no longer repeats it.

- (`0.55.47`) **Housekeeping, no change in behaviour**

  The in-app what's new now lists the thirteen builds below (`0.55.34` to `0.55.46`).
  Nothing else changed in this build.

- (`0.55.46`) **Pausing Xbox auto-sync keeps real-time unlocks working**

  Pausing Xbox auto-sync (to stop using the OpenXBL allowance) also quietly stopped
  real-time unlock pop-ups, while the tooltip still said they were connected. They now keep
  working while paused, using only Xbox's own free push connection and no OpenXBL requests.
  A game already running when you pause is picked up the next time it starts or stops.

- (`0.55.45`) **Saving Settings can no longer leave Xbox tracking stuck**

  In a rare timing, saving Settings just as the Xbox real-time connection finished opening
  could leave the app waiting on that connection for good, so Xbox tracking stopped until
  the app was restarted. The connection now closes cleanly in that moment too.

- (`0.55.44`) **Two Xbox fixes: steadier real-time reconnects, and the Mythic star can't be lost to a late answer**

  If the Xbox real-time unlock connection kept dropping just after connecting, the app
  retried every few seconds and re-checked the running game through OpenXBL each time; it
  now backs off the way the presence connection already does. And when several achievements
  unlock at once, the Mythic check could let an older answer overwrite a newer one, leaving
  the Mythic star missing for up to a week; the newest answer now always wins, and an unlock
  that should complete the Mythic asks Xbox once more if the first answer is not ready yet.
  (Mythic is not switched on by Microsoft yet.)

- (`0.55.43`) **One Steam game refused as "not public" no longer stops tracking for every game**

  Steam sometimes refuses a single game as "not public" even on a public profile. If that
  happened when a game started, Steam unlock pop-ups, "Now playing" and session tracking
  stopped for every game until the app restarted, with a message blaming your settings. The
  app now carries on; only a rejected Steam key stops it.

- (`0.55.42`) **Xbox apps with no achievements stop using up the OpenXBL allowance**

  An app with no achievements running on Xbox or the Xbox PC app (a video app, or a Steam game
  started through the Xbox app) was checked for achievements every minute for as long as it
  ran, at three OpenXBL requests each time. After three empty answers in a row the app now
  stops checking it until it restarts. "Now playing" and the session still work. A game the
  app knows has achievements is never given up on.

- (`0.55.41`) **No more false "description changed" entries in Changes**

  A hidden achievement's description can come from two places that disagree about showing
  it, one leaving it blank and one giving the real text, so the Changes history kept
  recording "description changed" for nothing. A description going blank or coming back
  from blank no longer counts; only real text changing to different text does.

- (`0.55.40`) **Steam local mode: the first play of a game on a PC no longer announces old achievements**

  The first time a game is played on a PC in local mode, Steam copies your achievements for
  it onto that PC, and each one earned long ago used to pop up as if you had just earned it.
  Those are now recorded quietly: they appear in the game's count, with no pop-up, no unread
  mark and no "100% COMPLETED". Anything you earn during that session still pops up as usual.

- (`0.55.39`) **Steam local mode no longer shrinks a game's total while you play**

  Steam's own files on your PC leave out hidden achievements you have not earned yet. In
  local mode the app used that shorter list as the game's total while the game ran, so a
  game could read 44 / 44 and count as complete when it really had 50. The total now stays
  at the game's real count. A game already showing a shrunken total corrects itself the
  next time you play it or open it.

- (`0.55.38`) **A Steam game the app has no count for is never shown as zero**

  In Steam local mode, a game never played on this PC reads "? / 45" in the library. Its
  recap card and Game recap card showed "0 / 45" with a 0% ring instead; they now read
  "? / 45" ("? of 45" on the Game recap) with no ring. And a session on such a game no
  longer counts every achievement you had earned before as earned in that session once the
  real count arrives.

- (`0.55.37`) **A Steam game's count updates even when it is not the game you have open**

  An achievement Steam confirmed for a game that was not open in the app did not move that
  game's count in the library list, so its session recap could say nothing was earned.
  This mostly affected Steam local mode, and setups where the app cannot read Steam's own
  files. The count now moves for every game.

- (`0.55.36`) **The Recap tab stays quick however many sessions you have played**

  Every refresh of the Recap tab (at start-up, after each sync, after each session) used
  to build a full card for every session ever stored, so it got slower with every evening
  played. It now builds only the card on screen, and a click builds the one it shows.

- (`0.55.35`) **Updating the app, or signing out of Windows, now shuts it down cleanly**

  The Update button and a Windows sign-out, restart or shutdown used to stop the app before
  its normal tidy-up finished: recent database writes could be left in a side file, a new
  Xbox real-time sign-in could miss its last save, and with Close to tray on an update
  skipped the tidy-up entirely, so the next "While you were away" list repeated unlocks you
  had already seen. Both now finish the same tidy-up as choosing Exit from the tray.

- (`0.55.34`) **Closing the app during the start-up wait no longer erases your settings**

  With "Wait before starting" set (`0.55.32`), exiting from the tray icon, or Windows
  signing out, restarting or shutting down, before the wait ended saved an empty settings
  file over your real one: every connected account and key was lost, and the next start
  overwrote the backup copy too. A close before the settings have been read now leaves the
  file exactly as it was.

- (`0.55.33`) **Housekeeping, no change in behaviour**

  The in-app what's new now lists the two builds below (`0.55.31` and `0.55.32`).
  Nothing else changed in this build.

- (`0.55.32`) **Start with Windows can wait before the app starts**

  A new "Wait before starting" choice under Start with Windows (Off, or 1 to 5 minutes,
  default Off) gives the rest of your sign-in a head start. When Windows starts the app, it
  sits idle in the tray for that long, with no window, no data opened and no service
  contacted, and then tracks as normal. Opening the window from the tray icon ends the
  wait early, and starting the app yourself never waits. Like the box above it, only a
  published build can change it.

- (`0.55.31`) **A recap card with a long game name no longer loses its last line**

  A name that wrapped onto a second line ("Vampire Crawlers: The Turbo Wildcard from
  Vampire Survivors") pushed the card's content past its bottom edge, cutting the "First
  unlock" line in half. The card now measures itself once filled and gives ground in order:
  the name shrinks a little, then the vertical spacing tightens, then the name shrinks
  further, and only on a card that still cannot fit does the name trim to one line. The
  session block also keeps a small gap above the divider instead of sitting on it.

- (`0.55.30`) **Housekeeping, no change in behaviour**

  The in-app what's new now lists the two Mythic builds below (`0.55.28` and `0.55.29`).
  Nothing else changed in this build.

- (`0.55.29`) **The Mythic achievement's screens, ready for when Xbox switches it on**

  Built on the groundwork below and invisible until Microsoft's servers start sending the
  group data. When they do: a green star appears beside the 100% tick on any Xbox game whose
  Mythic the server has awarded; the game's header gains a thinner second bar, "Mythic 21 /
  45 original", counting only the original game's achievements as Xbox counts them; a
  "Required for Mythic" filter appears beside Pinned, showing just those achievements; the
  game and recap cards say "Mythic" under the ring once it is earned, even with add-on
  achievements still to do; and the unlock that finishes the original set pops up as "MYTHIC
  ACHIEVEMENT EARNED!", ahead of the usual 100% message. Every one of these reads Microsoft's
  own verdict, never the app's count. Nothing changes for Steam, PlayStation or RPCS3.

- (`0.55.28`) **Groundwork for Xbox's coming "Mythic" achievement, nothing visible yet**

  Xbox is preparing a Platinum-style award for unlocking every achievement in a game's
  original set, decided by Microsoft's servers and not yet switched on. The app now asks
  Xbox Live for that group data when you open an Xbox game, using the real-time unlocks
  sign-in (nothing happens without it), and keeps whatever the servers answer. Today they
  answer with no groups, so nothing changes on screen: no badge, no filter, no wording. When
  the data goes live the app records it and notes it in the diagnostics log; the visible
  parts come in a later build. The cache database moves to schema version 23 on first
  launch; older builds refuse a cache at this version.

- (`0.55.27`) **Housekeeping, no change in behaviour**

  The in-app what's new now lists the five builds below (`0.55.22` to `0.55.26`). Nothing else
  changed in this build.

- (`0.55.26`) **A game's achievement changes are kept and shown**

  Until now a sync only noticed newly added achievements. A renamed or re-described
  achievement was quietly overwritten, and a removed one vanished from the list, its unlock
  surviving in the history under a placeholder name. Every sync now records what changed:
  renamed, description changed, removed (noting whether you had earned it) and added, on all
  four platforms. A **Changes** button appears beside Tags above a game's list once it has any
  change, with the number not yet looked at in brackets; opening it lists them, newest first,
  and clears the number. Nothing pops up and no row lights up for these. An achievement that a
  developer removed keeps its real name in the unlock history. The cache database moves to
  schema version 22 on first launch; older builds refuse a cache at this version.

- (`0.55.25`) **Link an RPCS3 trophy set to its game by hand**

  RPCS3 does not record which game a trophy list belongs to, and until now the app could only
  learn it by watching the game start. Right-click a set on the RPCS3 tab and choose "Link to a
  game…": a small dialog lists the games RPCS3 knows (from its game list and the game data it
  has installed), you pick one, and the name shown in the app can be edited before linking.
  The set takes the game's name and its recorded play time straight away. A linked set's menu
  offers "Unlink from …" instead, which puts it back to its own title until it is linked again,
  by hand or by playing it.

- (`0.55.24`) **The tray's Sync now includes RPCS3**

  Sync now on the tray icon's menu re-read Steam, Xbox and PlayStation only. It now also
  rescans the RPCS3 trophy folder, the same as the Rescan button on the RPCS3 tab. With no
  folder set it does nothing for RPCS3, as before.

- (`0.55.23`) **RPCS3 in the Stats tab and in goals**

  The Stats tab's Show filter now has an RPCS3 entry, and RPCS3 gets its own row in the
  Account overview (counted in trophies), its own line in the Accounts block with the
  trophy tiers, and a fourth, violet share in the unlocks-per-month chart, stacked on top
  of the other three. The Recap tab's platform filter lists RPCS3 too. A new goal can be
  set on an RPCS3 game, either completing it or finishing its pinned trophies; there is no
  trophy-count target for RPCS3, because it has no account-level count to aim at. The
  rarest-unlocks list is unchanged: RPCS3 trophies carry no rarity figure. RPCS3 rows and
  cards still show no logo until there is an RPCS3 logo to show.

- (`0.55.22`) **The Settings tabs fit on one row again**

  With RPCS3 added, the seven tabs across the top of Settings no longer fitted and wrapped
  into two rows, and Windows moves the row holding the selected tab to the bottom, so the
  order changed every time you clicked one. The tabs are now a little tighter and the first
  one is called "Settings" rather than "App Settings", so all seven sit in one row in a fixed
  order: Settings, Steam, Xbox, PlayStation, RPCS3, Health, About. The tabs on the main
  window are unchanged.

- (`0.55.21`) **Housekeeping, no change in behaviour**

  The in-app what's new now lists the four RPCS3 builds below. Nothing else changed in
  this build.

- (`0.55.20`) **RPCS3: play sessions and recap cards**

  Playing a game in RPCS3 now records a session the way the other tabs do. While the
  game runs, the RPCS3 tab's header shows "Session N min" for the selected game, and
  about ninety seconds after you quit, a recap card appears on the Stats and Recap tabs
  with the trophies earned, the time played and the game's icon. Closing and reopening
  the app in the middle of a game keeps the time recorded so far. The RPCS3 header has
  a "Game recap" button that makes a shareable card for the game, platinum included. A
  game whose trophy list has not been matched to it yet still gets its session, and the
  session moves to the right game once the match is learned. Settings, RPCS3, "Record
  RPCS3 play sessions" turns all of this off. Both cards say trophies, as they should for
  a PlayStation 3 game.

- (`0.55.19`) **RPCS3: play time and last played**

  RPCS3 keeps its own record of how long each game has been played and when it was last
  played. The app now reads it, so a game's header on the RPCS3 tab shows its total hours
  and the list is ordered by what you played most recently. RPCS3 writes that record when
  a game stops, so the numbers move a few seconds after you quit a game, a minute at most.
  A game that has just been matched to its trophy list takes its hours straight away; a
  list that is not matched yet shows none.

- (`0.55.18`) **RPCS3: a View button on the Now playing banner, and a now-playing toast**

  The banner that appears while a game runs in RPCS3 now has a View button, which selects
  that game in the list. A game whose trophy list has not been matched yet has nothing to
  show, so the status bar says so and the list stays where it is. RPCS3 also gets the
  small now-playing toast the other tabs have had since July: it appears once when a game
  starts, and clicking it brings the app up on the RPCS3 tab with the game selected.

- (`0.55.17`) **RPCS3 trophies appear in the unlock history**

  Trophies earned in RPCS3 popped up but were missing from the Unlocks panel, the Stats
  calendar and the "while you were away" digest, which all read one shared list that only
  knew Steam, Xbox and PlayStation. RPCS3 is now a platform of its own in that list. A row
  shows the trophy's tier ("Bronze trophy") and no rarity, since an emulator has none, and
  the game is named as the RPCS3 tab names it. The calendar counts RPCS3 days separately
  when you hover them. In Stats it appears under "All platforms" only for now; an RPCS3
  entry in the platform filter and the monthly chart is still to come.

- (`0.55.16`) **RPCS3: unlock popups, real game names, and a now-playing banner**

  Three things, all from watching RPCS3's own folder on your PC. Nothing is sent anywhere,
  nothing in RPCS3's folder is ever changed, and RPCS3 is never started, closed or touched.

  A trophy you earn in RPCS3 now pops up within a couple of seconds, with the app's usual
  sound and "100% completed" or platinum banner, appears in the unlock history and lights
  the game's "new" badge, and the open trophy list updates by itself. There is a Settings
  option to turn the popup off; the history and the badge still record it. Importing a game
  for the first time never announces trophies you already had.

  Games now get their real names. A trophy list does not say which game it belongs to, so a
  game used to appear as, for example, "Wolverine Trophies". RPCS3's log does say, in
  passing, while a game starts up, so the app reads it and remembers: the row becomes
  "X-Men Origins: Wolverine" within a few seconds of the game starting its trophies, and
  stays that way. It reads the log in order, because one RPCS3 session can run several
  games, and it works for a game you played before opening the app as long as RPCS3 has
  not been restarted since (RPCS3 empties its log each time it starts).

  While a game is running in RPCS3 the tab shows a "Now playing" banner and a green dot on
  the tab, taken from RPCS3's window title, and that game moves to the top of the list.

  Still to come for RPCS3: play time, sessions and recaps, Stats, and its own logo in the
  unlock history (rows there show no logo for now rather than the wrong one).

- (`0.55.15`) **First-run setup offers RPCS3**

  The welcome window that appears on a fresh install, and again from "Set up a platform" or
  "Run setup", now offers RPCS3 beside Steam, Xbox and PlayStation. It is one step: choose
  the folder that holds `rpcs3.exe`, with a Browse button or by pasting the path, and
  Connect checks the folder before saving it. A fresh RPCS3 with no trophies yet is accepted
  and says so. Someone who only uses RPCS3 now counts as set up, so the welcome window no
  longer reappears for them. After connecting one platform, "Add another platform?" can now
  show three buttons instead of two.

- (`0.55.14`) **An RPCS3 tab**

  RPCS3 is the PlayStation 3 emulator, and the app can now show the trophies you earn in
  it. In Settings there is a new RPCS3 tab: choose the folder that holds `rpcs3.exe`, pick
  the profile if you have more than one, and save. A new RPCS3 tab then appears after
  PlayStation with your games on the left and a game's trophies on the right, with the same
  filters, search, pins, tags and "Closest to 100%" sorting as the other tabs. **Rescan**
  reads the folder again; nothing is fetched from the internet, there is no account, and
  RPCS3's files are only ever read. It is its own platform: it is separate from the
  PlayStation tab and does not count towards your PlayStation totals.

  Three things differ from PlayStation because a local emulator cannot supply them. There
  is no "% of players" line on a trophy, so locked trophies are listed in the game's own
  order. A trophy list does not say which game it belongs to, so until that is learned a
  game appears under the name its trophy list gives itself (for example "Wolverine
  Trophies") and says it will link itself on next play; learning it arrives in a later
  build. And play time, the now-playing banner, unlock popups, sessions, recaps and Stats
  for RPCS3 are still to come, so for now a new trophy shows up when you press Rescan.

  The tab follows "Hide platforms that are not set up": with that option on and no folder
  chosen, the RPCS3 tab is hidden; with it off, the tab shows a prompt to choose the folder.

- (`0.55.13`) **Groundwork for RPCS3: saving what was read, no change in behaviour**

  The third step towards RPCS3 trophy tracking. The app can now save what it reads from
  RPCS3's trophy files and work out what changed since last time: importing a game for
  the first time stays quiet about trophies you already had, a trophy earned afterwards is
  noticed once, and a trophy list you deleted and started again goes back to zero, because
  the files on your PC are the truth. It also remembers which game a trophy list belongs
  to once that has been learned. The RPCS3 options exist in the settings file but nothing
  shows them yet, so there is still nothing new to see.

- (`0.55.12`) **Groundwork for RPCS3: reading its trophy files, no change in behaviour**

  The second step towards tracking trophies earned in RPCS3, the PlayStation 3 emulator.
  The app can now read RPCS3's own trophy files from a folder on your PC: each game's
  trophy list, which trophies are earned, and when. It only ever reads them and never
  changes anything RPCS3 owns. Nothing in the app uses this yet, so there is nothing new
  to see.

  The app's saved data gains a set of tables for RPCS3, kept apart from PlayStation's so a
  game you own on both never mixes. This raises the saved data's format version: the first
  time you run this build it upgrades your data in place, keeping a backup as it always
  does, and an older build will then refuse to open it and ask you to update.

- (`0.55.11`) **Groundwork for more platforms, no change in behaviour**

  The app used to pick its main tabs by position: the first tab was Steam, the second Xbox
  and so on, in the status bar, in the popups that open a game when you click them, and in
  the rule that hides platforms you have not set up. Every one of those now names the tab
  it means instead. Nothing looks or works differently, but a new platform can now be added
  next to the others, with Stats, Recap and Get started staying at the end. This is the
  first step towards RPCS3 trophy tracking.

- (`0.55.10`) **Hide the platforms you do not use**

  Settings has a new Platforms section with one option, "Hide platforms that are not set
  up". Turn it on and only the platforms you have connected get a tab: someone who only
  uses Steam sees Steam, Stats and Recap. Stats and Recap always stay, and Stats keeps
  showing anything already saved. A tab comes back as soon as you connect its account, and
  if the tab you are looking at goes away because you disconnected it, the app moves you to
  the first one that is left. With nothing connected at all, a Get started tab takes the
  platforms' place, with a Run setup button that reopens the first-run guide and an Open
  Settings button. The option is off by default, and off looks exactly as the app did
  before, with one exception described next.

  The "Connect your Steam account" prompt used to cover the whole window whenever Steam
  was not set up, top bar and other tabs included, so someone with only Xbox or PlayStation
  connected could not reach their own tab. It now covers the Steam tab only, the way the
  Xbox and PlayStation prompts always have. This applies whether the new option is on or
  off.

- (`0.55.9`) **The log says which part of an Xbox sync was slow**

  An Xbox library sync was timed as a whole, so when one took thirty seconds instead of ten
  the diagnostics log could not say why. Each sync now writes one extra line naming its
  parts and how long each took: reading your title history from the service (with the
  number of titles), saving it, fetching play time, rebuilding the list, and refreshing
  your Gamertag and Gamerscore. If a sync fails or is cancelled part-way, the line is still
  written and says how long it had been in the part where it stopped. It is an
  information line, not a warning, so it never appears among failures. Nothing about how
  the sync behaves has changed.

- (`0.55.8`) **A Steam game's hours keep up with what you played**

  The hours shown for a Steam game were read when the library loaded and never again, so
  they only moved on a restart or Refresh library. With the app left running in the tray
  that load can be days old, and a game could show hours from before the day's play while
  Steam itself showed the new total. The app now reads Steam's hours again about thirty
  seconds after a Steam game closes, and once more two minutes after that if Steam had not
  posted the session yet. The Refresh button on a game re-reads that game's hours too. The
  numbers change in place: the list is not rebuilt and the open game stays open. Only games
  that have run while the app was open, and the one you press Refresh on, are updated this
  way; there is no timer. Xbox and PlayStation were not affected, because their hours
  arrive with every sync. This build also marks Check for updates (`0.55.5`) as confirmed
  working.

- (`0.55.7`) **Older recaps are filed with their game**

  A play session that started while Xbox or PlayStation only knew the game by a temporary
  "now playing" id was saved under that id. The recap card itself was already repaired by
  name, but the Recap tab still filed that session apart from the same game's later ones,
  under an id nothing in your library uses. When a platform's library loads or syncs, such
  a recap now moves to its game, but only when exactly one game in the library has that
  name. Two games with the name, or none, and it is left exactly as it was. A move that
  would collide with a recap already stored for that game and start time is skipped rather
  than merged. Each move is written to the diagnostics log with the old and new id. Steam
  is not affected; its sessions were always saved under the right id.

- (`0.55.3`) **Clearer guidance when your Steam game details are private**

  Steam setup now asks up front for Game details to be set to Public, because that gives
  the most accurate tracking and the best functionality, and it says that a local-only mode
  exists in Settings for anyone who would rather keep it private, along with what that mode
  cannot do. When setup is refused for privacy, the message also points at that route. If
  the library sync is stopped because Steam says your game details are not public, a banner
  now stays at the top of the Steam tab until you dismiss it or press Show me, naming both
  ways out: set Game details to Public, or turn on local mode in Settings. Before, that
  only appeared as a status bar line that the next message replaced. A game that Steam
  refuses for privacy now keeps that explanation instead of the generic "nothing is cached
  for this game yet". In a bug report, the line that was labelled "Process uptime" was
  really how long the PC had been on; it is now "System uptime", with a new "App running
  for" line beside it.

- (`0.54.56`) **An unchanged credential is no longer re-encrypted on every Save**

  Every Save re-encrypted the Steam key, the Xbox key and the PlayStation token even when
  you had not touched them, and Windows produces different encrypted bytes each time. That
  made every Save look like a credential change, so the previous build's fast path never
  ran and the platforms reloaded regardless. A credential you did not change now keeps its
  stored bytes, so a Save of app-only settings really is quick. A changed key or token is
  encrypted and applied as before. When the platforms do reload, the diagnostics log now
  names which settings changed (names only, never values).

- (`0.54.54`) **Start with Windows**

  A new Startup section on the App Settings tab has one option: Start with Windows. With
  it on, the app opens as a normal window when you sign in. It is registered for your
  Windows account only, so no administrator rights are needed, and if you later run a
  newer copy of the app from a different folder with the option on, the registration
  follows that copy. Turning it off removes the registration. Only the published build
  does any of this: a Debug build shows the option read-only with a note saying so.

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

- (`0.54.16`) **Steam works without public game details**

  The Steam Web API refuses to share achievements unless a profile's "Game details" privacy
  setting is Public, so the app showed an empty library for anyone unwilling to change it. A
  new option in Settings, "My game details aren't public", reads your achievements from the
  Steam client on this PC instead: your games list fills in, unlocks pop as you earn them with
  their real times, and the achievement lists come from Steam's public per-game data. What one
  PC cannot know stays honest: a game never played on this machine shows "? /" and "not tracked
  on this PC yet" rather than claiming zero, and unlocks earned on another PC or Steam Deck are
  only picked up once the game is played here.

- (`0.54.12`) **An Xbox 360 game's session summary is no longer half empty**

  A backwards-compatible Xbox 360 game is known by two different numbers: one when the console
  says what you are playing, another in your library. The session was recorded under the first
  and the summary looked for the second, so the card showed how long you played and nothing else.
  No all-time achievements, no Gamerscore, no artwork. The session is now carried across to the
  library's own entry the moment it appears, keeping its start and its clock, so the card is
  complete. This applies only to Xbox 360 games; nothing changes for anything else.

- (`0.54.8`) **A PlayStation game you play for the first time keeps one session**

  The PlayStation side already added a new game to the list within about a minute of Sony
  listing it, but the session that had started before that was treated as a different game
  once the real entry appeared: a "Stopped tracking" note for a game you were still playing,
  followed by a fresh session that started late and left out any trophies earned in the
  meantime. The session now carries straight over to the real entry, keeping its start time
  and counting trophies from when it began.

- (`0.53.5`) **One Xbox title failing no longer stops the others being watched**

  A single problem game used to end the whole polling cycle, so other running games went
  unwatched for reasons that had nothing to do with them.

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

## Milestone `0.55.0`, 15 September 2026

Everything below was confirmed working by the owner in real use between 18 August and
15 September 2026. The build each change arrived in is in brackets.

### Features

- **Tag achievements by how they are earned** (`0.54.17`). Right-click an achievement to
  mark it Campaign, Co-op, Multiplayer, Missable, Glitched or Unobtainable, then use the Tags
  button under Refresh to show only the ones you picked. Tags are your own notes and stay
  after an unlock.
- **Sort a Steam game's achievements into DLC groups** (`0.54.42`, `0.54.47`). When new
  achievements appear, the sorter names them after the DLC the store released since the app
  last checked the game, with the achievements already placed; the same sorter opens from any
  group header or from a game in the list. Rows are striped and A to Z, with a Find box.
  Nothing changes until you press Confirm.
- **Game recap: a card for the whole game, whenever you like** (`0.54.37` to `0.54.39`).
  Press Game recap on any game for a card with your completion, the achievements or
  trophies earned, Gamerscore or the platinum, play time, and your first and last unlock.
  Copy it or export a PNG. Nothing is uploaded.
- **The Recap tab is the session browser** (`0.54.24`, `0.54.25`, `0.52.77`, `0.52.75`).
  Your games down the left, that game's sessions beside them, and the card on the right, each
  list scrolling on its own. Every play session is kept.
- **Light backgrounds work, and colour changes preview live** (`0.54.30`, `0.54.31`). Pick any
  background colour; a light one switches the text, the accent and the status colours to
  readable dark versions on its own, and every colour updates as you pick it, text included.
- **Account completion on the Stats tab** (`0.54.28`). The totals table is Account overview,
  with a completion column showing a bar and the percentage to two decimals; hover the bar for
  how many unlocks reach the next whole percent.
- **What's new after an update** (`0.52.78`, `0.54.10`, `0.54.11`, `0.54.13`, `0.54.57`,
  `0.54.58`). One pooled list of everything since the build you had, nothing hidden, anything
  still being tested marked as such with the ask for bug reports above it, one line per entry,
  and a What's new button on the About page to open it again. It no longer reappears on the
  same build.
- **An About page in Settings** (`0.54.1`). The app, the build, who made it, the licence, and
  a link to the source.
- **Xbox artwork arrives at first play** (`0.54.32`). A brand-new game gets its picture from
  the store catalogue the moment it appears, and games already missing artwork are filled in
  once after the next Sync.

### Fixes

- A sync that finishes with games it could not fetch says how many failed and how many
  worked (`0.53.4`).
- Steam setup detects private game details and links straight to your privacy page instead
  of reporting a working connection over an empty library (`0.54.2`).
- The Xbox real-time sign-in offered during first-run setup actually saves (`0.54.4`).
- A brief hiccup in Xbox or PlayStation presence no longer looks like you quit the game, so a
  session summary cannot appear while you are still playing (`0.54.5`, `0.54.6`).
- An Xbox game you play for the first time shows up at once, and its session summary counts
  everything you earned from the first minute (`0.54.7`).
- The Xbox Insider Hub and the Microsoft Store are treated as the apps they are: no banner,
  no session, no summary (`0.54.9`, `0.54.26`).
- A first-time game's session summary no longer calls itself Xbox 360 when it is not, and
  older Xbox 360 summaries are whole again (`0.54.14`, `0.54.15`).
- The Gamerscore and trophy tier lines on each achievement are back (`0.54.21`).
- The All filter lists achievements from the most common to the rarest, pinned first, with
  the unlocked ones at the bottom (`0.54.22`, `0.54.23`).
- Session summaries refresh after a Sync, follow your theme, and their all-time figures shrink
  to fit the card (`0.54.33`, `0.54.34`, `0.54.51`).
- An Xbox game with fewer listed achievements than its history counts is no longer called an
  Xbox 360 list, and no longer costs two extra requests per open (`0.54.49`).
- Games with hundreds of achievements no longer freeze the app for seconds when opened
  (`0.54.53`).
- The "Last backup" line sits under the backup row again (`0.54.59`).
- The platform ages at the bottom left no longer say "never" after a launch; they start from
  the last check the cache remembers (`0.54.60`).
- Xbox settling stops as soon as the change is confirmed, and the Xbox and PlayStation status
  lines stop repeating the game you already have selected (`0.52.71`, `0.52.73`, `0.52.74`).

### Improvements

- Saving app-only settings no longer reloads every platform, so the Settings button is back
  in a second; platform changes still reload as before (`0.54.55`).
- Right-click menus, tooltips and the app's own messages draw in the theme, and message
  buttons say what they do, such as Restore or Delete (`0.54.18`, `0.54.29`).
- All of the app's own emoji show in colour (`0.54.19`, `0.54.20`).
- Punctuation tidied across every message, label and tooltip (`0.53.10`).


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
