# Achievement Tracker

Steam achievements, Xbox achievements, and PlayStation trophies in one Windows
app. Cache-first, so everything you have already synced works offline.

**This is a "read-only" app.** It shows you what you have earned. It never
unlocks, writes, or modifies anything on any platform.

[`CHANGELOG.md`](CHANGELOG.md) lists what changed in each build, including what
is present but still being tested.

**Free software, GPL-3.0, and always will be.** It was built with heavy use of AI
coding assistants; see [How this was built](#how-this-was-built).

---

## Features

**All three platforms in one place**
- **One library, three platforms.** Browse Steam, Xbox and PlayStation side by
  side, with completion counts and highlights for 100% unlocked and platinum
  trophies.
- **Full detail on every achievement.** Icons, descriptions, unlock dates,
  rarity, Gamerscore and trophy tiers, and progress tracking *if the game
  reports this*.
- **Add-ons kept separate.** PlayStation's own trophy groups, the Xbox 1,000 G
  launch boundary, and dated "Title Update" batches for anything added after
  release.

**Working through a game**
- **Search.** Filter a game's list by keyword or phrase, across both names and
  descriptions.
- **Pin.** Keep the ones you are chasing at the top of the list.
- **Find guide.** Opens a Google search for that achievement, using the game and
  achievement names. Handy for the ones whose description is still hidden.
- **Tag.** Right-click an achievement to mark it Campaign, Co-op, Multiplayer,
  Missable, Glitched or Unobtainable, then filter any game's list to just the
  tags you pick. Tags are your own notes and stay after an unlock.
- **Reveal.** Click a hidden achievement to see what it is, on any platform,
  without unlocking it.

**Unlocks as they happen**
- **Steam, while you play.** Picked up from the Steam client's own files on your
  PC, so it lands in about a second, with regular checks as a backstop.
- **Xbox, in about a second.** Over a real-time connection, once it is set up.
  Progress tracking updates live too.
- **PlayStation, seconds after the console.** It watches whichever game you are
  actually playing.
- **Popups you control.** Eight positions, on whichever monitor the app window is
  on, and they never take focus from your game. A short ping folds simultaneous
  unlocks into a single sound.
- **Celebrations.** 100% completions, platinum trophies, and anything rarer than
  5% get their own styling.

**Knowing where you stand**
- **A Stats tab.** Totals and completion, per-account roll-ups, rarest and
  latest unlocks, and unlocks per month.
- **Your headline numbers.** Xbox Gamerscore and PlayStation trophy level, on
  the Stats tab and by hovering the account badges.
- **A year at a glance.** A calendar of your unlock days, with opt-in streaks.
  Click any day to see exactly what you earned on it.
- **Hunting goals.** Complete a game, reach a Gamerscore or trophy target, or
  finish what you have pinned, with optional soft deadlines.

**Session recaps**
- **A card for each play session.** What you earned, and your progress before and
  after. A session that earned nothing says so instead.
- **One session, not two.** A crash, closing the app, or restarting the game
  rejoins the session you were in rather than splitting the recap, as long as you
  are back inside the resume window you set. Five minutes by default.
- **Share it.** Copy the card straight to your clipboard, or save it as a PNG in
  one click once you have chosen a folder.
- **While you were away.** A digest of anything earned with the app closed.

**Honest about awkward cases**
- **Flag the awkward ones.** The same tags cover the broken cases: glitched and
  unobtainable. A game whose only remaining achievements are unobtainable reads
  as effectively complete.
- **Partial syncs say so.** A Steam sync that could not fetch everything tells you
  how many games it missed and how many are fine. Xbox and PlayStation say a
  response was incomplete, without the counts.
- **Health at a glance.** Settings reports on your connections and your cache
  without making a single service call.
- **Bug reports stay local.** Written to a file on your machine, with nothing
  sent anywhere.

**Yours, locally**
- **Works offline.** Everything is cached on your machine, so anything you have
  already synced is there without a connection.
- **Credentials stay encrypted.** Locked to your Windows account, and each one
  is only ever sent to the service it belongs to.
- **Back it up.** Settings and cache save to a folder you choose, and restore
  together as one.
- **Updates from a folder you choose.** Point Settings at the folder you download
  new builds to and the app offers the update itself, keeping the old exe beside
  the new one. It only looks in that folder; nothing is fetched.
- **Nothing phones home.** No telemetry, no crash reporting, no update check. It
  talks to Valve, Microsoft, Sony and OpenXBL, and nothing else. The one
  exception is deliberate and yours: Find guide opens a Google search, which
  means Google sees what you searched for.

**Accessibility**
- **Scale it.** The main window, anywhere from 100% to 175%.
- **Colour it.** Pick your own accent and background. An unreadable combination
  is refused rather than silently accepted.
- **Settings explained in place.** Most carry their reasoning behind a "?"
  beside them, rather than sending you to a manual.
- **Screen reader aware.** Unlock popups and the status bar announce themselves
  without stealing focus, and lists and settings carry proper names. Keyboard
  coverage is good but not complete: the achievement flags are right-click only.

---

## Before you connect an account

**This is a "read-only" app.** It never writes to, modifies, or unlocks anything
on any platform, never touches a running game's memory, and never injects code.
It is a tracker, not an unlocker. Reading files on your own disk is not something
anti-cheat systems act on.

**This uses interfaces the platforms don't publish for third-party use.** Steam's
API is official and documented. The other two are not. PlayStation works by
talking to the same endpoints Sony's own app uses. Xbox uses both: your library
and achievement data is fetched through **OpenXBL**, an independent third party,
because Microsoft publishes no API for reading your own achievements, and if you
also turn on real-time unlocks, the app signs in with Microsoft directly and
holds a connection open to Xbox Live's own endpoints, which are the ones the
official apps use. That is how tools of this kind work, and it
has been stable for years, but it is worth saying plainly, because automated
access of this sort may sit outside those platforms' terms of service. The
realistic worst case is a temporary rate limit, and the risk, such as it is, sits
with the account you connect. If that is not a trade you want to make, connect
only Steam.

One more caveat ships with the app, on how far you should trust the numbers
themselves. Platforms report stale, missing, or contradictory data more often
than you would expect, and the app tries hard to be honest about what it does not
know. All three are in
[`docs/RELEASE-README.md`](docs/RELEASE-README.md).

---

## Installation

1. Install the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0).
   The app needs it to start.
2. Download the latest release, unzip it anywhere, and run
   `AchievementTracker.App.exe`.
3. The first time it runs, it asks which platform you want to connect and walks
   you through that one, with the page you need one click away. It checks the
   credential really works before telling you it worked, and offers the next
   platform once the first is done. You can skip and set up later from Settings.

The exe is **unsigned**, so Windows SmartScreen will warn the first time. Choose
*More info* → *Run anyway*. Signing is worth revisiting before any wide release.

---

## First-time setup

Each platform has its own Settings tab and works independently - connect one,
two, or all three. Every credential is stored DPAPI-encrypted (see
[Where credentials live](#where-credentials-live)) and is sent only to the
service it belongs to.

| Platform | What you need | Required? |
|---|---|---|
| Steam | A Steam Web API key + your profile set to public | For Steam |
| Xbox | An OpenXBL API key | For Xbox - no alternative |
| Xbox real-time | A Microsoft device-code sign-in | Optional, big speed-up |
| PlayStation | An NPSSO token from your browser session | For PlayStation |

The app walks you through each of these on first run, and every Settings tab
links straight to the page you need. A few things worth knowing before you start:

- **Steam.** The key is free, and any domain name works when you request one.
  Your account must not be *limited*, which means it needs to have spent about $5
  on Steam at some point.
  Separately, your profile's **Game details** must be set to **Public**: it is a
  different toggle from overall profile visibility, and the achievement API
  returns nothing without it.
- **Xbox.** Microsoft offers no public API for reading your own achievements, so
  this uses **OpenXBL**, an independent third-party service that does. There is
  no alternative path and no "sign in with Microsoft" that replaces it. Your Xbox
  data is fetched *through OpenXBL's servers*; they are unaffiliated with
  Microsoft and with this app, and have their own terms and privacy policy. The
  free tier allows **150 requests per hour**, which is why the Xbox check
  interval has a 60-second minimum.
- **Xbox real-time** is a second, independent sign-in, and easy to miss. The
  OpenXBL key is your data source; this one makes unlocks arrive in about a
  second, pushed by Xbox as they happen, on PC and console. It uses Microsoft's
  own device-code flow, so **the app never sees your Microsoft password**, and it
  keeps only the resulting token. It is an accelerator and never the only route:
  with it off, or any time it drops, unlocks still arrive through the normal
  OpenXBL checks.
- **PlayStation.** Sony has no public API either, so this uses the same method
  every PSN tool does: a token copied out of your own browser session. **Treat
  that token like a password.** While it is valid it identifies you to Sony, so
  do not paste it elsewhere or share screenshots of it. It expires roughly **every
  two months**; the app tells you when it stops working.

### Where credentials live

All of them sit DPAPI-encrypted in
`%APPDATA%\AchievementTracker\settings.json` - only your Windows account can
decrypt them, and each credential is sent only to its corresponding service.

---

## Reporting a bug

In the app, open **Settings → Diagnostics & bug reports → Create bug report**. It
writes a file locally and makes no network request.

Near the top of that file is a six-character **fault code**. The same failure
produces the same code on everyone's machine, so **search the issues for your code
first** - if it is already reported, adding what you know to that issue is more
useful than a new one. Otherwise open a bug report and attach the file.

That file is written to be safe to post publicly. It deliberately leaves out your
credentials, account IDs, Windows username and file paths, so you can attach the
whole thing without exposing your accounts or your identity. Its recent events may
name games you played recently, because they help pin a bug down. It does
carry a random install code, so that several reports from the same person can be
recognised as such, along with your Windows build, locale and time offset. Attach
only the `bug-report-*.txt`, which already contains the recent diagnostic events.

Anything involving credentials or data leaving your machine when it should not
should go through private reporting instead. See [`SECURITY.md`](SECURITY.md).

## Project layout

- `src/AchievementTracker.Core` - Steam, OpenXBL/Xbox, and Sony/PlayStation
  clients and watchers; normalized models; SQLite cache; protected settings.
- `src/AchievementTracker.App` - WPF desktop UI (.NET 10).
- `src/AchievementTracker.Checks` - offline fixture checks for all platforms.


---

## Building from source

Needs the .NET 10 SDK (pinned by `global.json`).

```
dotnet run --project src/AchievementTracker.App
```

To produce a distributable build, a single-file exe plus the readme, licence,
notices and a SHA-256, in `publish/<version>/`:

```
powershell -ExecutionPolicy Bypass -File tools\publish.ps1 -Zip
```

Published output carries no loose `.pdb` files; symbols are embedded so bug
reports keep their source references.

To run the offline check suite:

```
dotnet run --project src/AchievementTracker.Checks
```

---

## How this was built

This app was written with heavy use of AI coding assistants, directed and
reviewed by TheFeeN_. Every change was specified, tested and accepted by a
person, but the code itself is largely AI written.

That is worth saying plainly for two reasons. It sets expectations about the
code you are reading if you came here to read it. And it lets you weigh the app
accordingly before you connect an account to it, which is a fair thing to want to
do. The source is public precisely so that judgement is yours to make rather than
something you have to take on trust.

---

## Credits

Built on the work of others, with thanks.

**Libraries**

The app bundles CommunityToolkit.Mvvm, Microsoft.Data.Sqlite, SQLitePCLRaw and
System.Security.Cryptography.ProtectedData, and stores its cache in
[SQLite](https://www.sqlite.org/). Full licence texts and versions are in
[`docs/THIRD-PARTY-NOTICES.md`](docs/THIRD-PARTY-NOTICES.md).

**Services**

- [OpenXBL](https://xbl.io) - an independent third-party service, unaffiliated
  with Microsoft, and the only route this app has to your Xbox data. Xbox
  support exists because it does.
- Steam's [Web API](https://steamcommunity.com/dev), and Sony's mobile
  PlayStation Network endpoints.

**Research that made this possible**

None of the projects below contributed code to this app, but the work would
have been considerably harder without being able to read them.
[`docs/RESEARCH-SUMMARY.md`](docs/RESEARCH-SUMMARY.md) records what was
investigated and how each investigation ended, including the ideas that turned
out to be impossible, and why.

- [achievements-app/psn-api](https://github.com/achievements-app/psn-api) and
  [isFakeAccount/PSNAWP](https://github.com/isFakeAccount/psnawp) - between them
  they establish which PlayStation endpoints exist and, just as usefully, that
  the trophy surface is pull-only: neither contains an event transport, which is
  what settled that real-time trophy push is not available to an app like this.
  PSNAWP's self-imposed rate limit also informed how conservatively this app polls.
- [microsoft/xbox-live-api](https://github.com/microsoft/xbox-live-api),
  Microsoft's own SDK source, which documents the Real-Time Activity frame
  shapes this app's Xbox connection relies on, including the resync message that
  tells a client its data may have gone stale.

**Trademarks**

Steam, Xbox, and PlayStation are trademarks of their respective owners. This
project is not affiliated with or endorsed by Valve, Microsoft, Sony, or OpenXBL.

---

## Licence

Achievement Tracker is free software under the
[GNU General Public License v3.0](LICENSE). You may use it, study it, change it,
and pass it on. If you distribute it, or anything derived from it, you must do so
under the same licence and make your source available.

Copyright (c) 2026 TheFeeN_.

**This is free software and always will be. Nobody is authorised to sell it. If
you paid anyone for this app, demand a refund.**

### Two things the licence does not cover

**Your platform accounts.** Achievement Tracker reads from Steam, Xbox and
PlayStation using credentials you supply yourself, and some of that access uses
interfaces those platforms do not publish for third-party use. You are
responsible for your own use of your own accounts, and for complying with the
terms of service of any platform you connect. Automated access may breach those
terms. In practice the realistic consequence is a temporary rate limit, but the
risk sits with the account holder, which is you, and not with the author.

**Accuracy.** As the licence says at greater length, there is no warranty of any
kind. That specifically includes any inaccuracy in the achievement, trophy or
playtime figures the app shows you, and anything that happens to a gaming account
you connect to it.

The trademark and affiliation position is in [Credits](#credits) above.
