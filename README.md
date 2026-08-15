# Achievement Tracker

Steam achievements, Xbox achievements, and PlayStation trophies in one Windows
app. Cache-first, so everything you have already synced works offline.

**This is a "read-only" app.** It shows you what you have earned. It never
unlocks, writes, or modifies anything on any platform.

[`CHANGELOG.md`](CHANGELOG.md) lists what changed in each build, including what
is present but still being tested.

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
- **Search.** Find anything in a game's list by keyword or phrase.
- **Pin.** Keep the ones you are chasing at the top of the list.
- **Find guide.** Opens a Google search for that achievement, using the game and
  achievement names. It works even while the app is still hiding the name.
- **Reveal.** Click a hidden achievement to see what it is, on any platform,
  without unlocking it.

**Unlocks as they happen**
- **Steam, while you play.** Progress refreshes from Steam's own activity as you
  go, with regular checks as a backstop.
- **Xbox, in about a second.** Over a real-time connection, once it is set up.
  Progress tracking updates live too.
- **PlayStation, seconds after the console.** It watches whichever game you are
  actually playing.
- **Popups you control.** Eight positions, on whichever monitor you are using,
  and they never take focus from your game. A short ping folds simultaneous
  unlocks into a single sound.
- **Celebrations.** 100% completions, platinum trophies, and anything rarer than
  5% get their own styling.

**Knowing where you stand**
- **A Stats tab.** Totals and completion, per-account roll-ups, rarest and
  latest unlocks, and unlocks per month.
- **Your headline numbers.** Xbox Gamerscore and PlayStation trophy level, on
  the account badges and in Stats.
- **A year at a glance.** A calendar of your unlock days, with opt-in streaks.
  Click any day to see exactly what you earned on it.
- **Hunting goals.** Complete a game, reach a Gamerscore or trophy target, or
  finish what you have pinned, with optional soft deadlines.

**Session recaps**
- **A card for every session.** What you earned, and your progress before and
  after.
- **One session, not two.** A crash, closing the app, or restarting the game
  rejoins the session you were in rather than splitting the recap.
- **Share it.** Copy the card straight to your clipboard, or save it as a PNG in
  one click once you have chosen a folder.
- **While you were away.** A digest of anything earned with the app closed.

**Honest about awkward cases**
- **Flag the awkward ones.** Mark achievements as unobtainable, co-op, or
  glitched. A game whose only remaining ones are unobtainable reads as
  effectively complete.
- **Partial syncs say so.** If it could not fetch everything, it tells you how
  many, and what still worked.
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
- **Nothing phones home.** No telemetry, no crash reporting, no update check. It
  talks to Valve, Microsoft, Sony and OpenXBL, and nothing else.

**Accessibility**
- **Scale it.** The whole interface, anywhere from 100% to 175%.
- **Colour it.** Pick your own accent and background. An unreadable combination
  is refused rather than silently accepted.
- **Every setting explained.** The reasoning sits behind a "?" beside each one.
- **Keyboard and screen reader.** Navigate throughout by keyboard, with popups
  and the status bar announced without stealing focus.

---

## Before you connect an account

**This is a "read-only" app.** It never writes to, modifies, or unlocks anything
on any platform, never touches a running game's memory, and never injects code.
It is a tracker, not an unlocker. Reading files on your own disk is not something
anti-cheat systems act on.

**This uses interfaces the platforms don't publish for third-party use.** Steam's
API is official and documented. The Xbox and PlayStation routes are not: they work
by talking to the same endpoints the official apps use. That is how every tool of
this kind works, and it has been stable for years, but it is worth saying plainly,
because automated access of this sort may sit outside those platforms' terms of
service. The realistic worst case is a temporary rate limit, and the risk, such as
it is, sits with the account you connect. If that is not a trade you want to make,
connect only Steam.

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
  Your account must not be *limited*, meaning it has made at least one purchase.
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
credentials, account IDs, game names, Windows username and file paths, so you can
attach the whole thing without exposing anything about yourself. Attach only the
`bug-report-*.txt`, which already contains the recent diagnostic events.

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

Personal use. See [`LICENSE`](LICENSE).
