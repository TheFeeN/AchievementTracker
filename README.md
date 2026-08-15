# Achievement Tracker

Steam achievements, Xbox achievements, and PlayStation trophies in one Windows
app. Cache-first, so everything you have already synced works offline.

[`CHANGELOG.md`](CHANGELOG.md) lists what changed in each build, including what
is present but still being tested.

---

## Features

**All three platforms in one place**
- Browse your Steam, Xbox, and PlayStation libraries with completion counts
- Icons, descriptions, unlock dates, rarity, Gamerscore and trophy tiers,
  progress where a game reports it, guide links, and pins
- Add-on content separated from the base game where the services allow it:
  PlayStation's own trophy groups, the Xbox 1,000 G launch boundary, and dated
  "Title Update" batches for achievements added after release

**Unlocks as they happen**
- Xbox unlocks arrive in about a second over a real-time connection, moving the
  open row's progress bar live, and fall back to polling if that drops
- PlayStation checks the game you are actually playing every 15 seconds,
  measured against Sony's own ~3-second sync delay, so trophies land seconds
  after the console pop-up instead of up to a minute later
- Steam progress refreshes while a game is running, triggered by local Steam
  activity with periodic reconciliation as a backstop
- Windows toasts, an in-app banner, `X new` badges on game rows, and a session
  Recent unlocks list

**Knowing where you stand**
- A Stats tab: totals and completion, per-account roll-ups, rarest and latest
  unlocks, unlocks per month, and a year-at-a-glance calendar with opt-in streaks
- Hunting goals - complete a game, reach a Gamerscore or trophy target, or
  finish what you have pinned, with optional soft deadlines
- Session recaps and a "while you were away" digest of anything earned with the
  app closed, exportable as a PNG card

**Honest about awkward cases**
- Flag individual rows as unobtainable, co-op, or glitched from a right-click
  menu, so a game whose remaining locked rows are all unobtainable reads as
  effectively complete - display only, with ticks, sorting, and Stats left honest
- A sync that finishes with games it could not fetch says so, names how many, and
  says what still worked
- Health reporting in Settings, covering credential presence plus cache and
  diagnostics state, without making a single service call
- Bounded, redacted bug reports generated locally, with no network request

**Yours, locally**
- Everything cached in SQLite, so previously synced data works offline
- Credentials stored encrypted for your Windows account only
- Back up settings and cache to a folder you choose, restored together as one unit

---

## Installation

1. Install the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0).
   The app needs it to start.
2. Download the latest release, unzip it anywhere, and run
   `AchievementTracker.App.exe`.
3. Open **Settings** and connect whichever platforms you use - see below.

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

### Steam

1. Get a free personal key at <https://steamcommunity.com/dev/apikey> - any
   domain name works, e.g. `localhost`. Your Steam account must not be
   *limited*, meaning it has made at least one purchase.
2. In your Steam profile's **Privacy Settings**, set **Game details** to
   **Public**. This is a separate toggle from overall profile visibility, and
   the achievement API fails silently without it.
3. Open **Settings → Steam**, paste the key and your profile URL (or your
   17-digit SteamID64), and hit **Test & Save**.

### Xbox - the OpenXBL key

Microsoft offers no public API for reading your own achievements, so this app
uses **OpenXBL**, an independent third-party service that does.

> **Xbox cannot be connected without an OpenXBL API key.** There is no
> alternative path, and no "sign in with Microsoft" that replaces it.

1. Go to <https://xbl.io> and create a free account. You sign in **with your
   Xbox profile**, on Microsoft's own sign-in page - this app never sees your
   Microsoft password.
2. In your OpenXBL profile, open **API** and create a key.
3. Paste it into **Settings → Xbox → OpenXBL API key**, then **Test & Save**.

Worth knowing: your Xbox library and achievement data is fetched *through
OpenXBL's servers*, not directly from Microsoft. They are unaffiliated with
Microsoft and with this app, and have their own terms and privacy policy. The
free tier allows **150 requests per hour**, which is why the Xbox check interval
has a 60-second minimum.

### Xbox real-time unlocks - optional, and a separate sign-in

This is a **second, independent connection**, and it is easy to miss. The
OpenXBL key above is your data source; this one makes unlocks arrive within
about a second, *pushed* by Xbox as they happen, on PC **and** console,
instead of waiting for the next scheduled check.

1. Open **Settings → Xbox** and find **Real-time unlocks (Xbox Live)**.
2. Click **Connect**. A window asks you to sign in with the Microsoft account
   that owns your connected gamertag.
3. A short code appears. Open <https://www.microsoft.com/link> on any device,
   your phone is easiest, and enter it.
4. Approve the sign-in there. That is the last step: the app is polling in the
   background and completes the connection itself.

This is Microsoft's own device-code flow, so **the app never sees your Microsoft
password.** It keeps only the resulting sign-in token.

Afterwards, the **Show unlocks in real time** toggle turns the live connection
off and on without signing you out - useful when troubleshooting. With it off,
or any time the connection drops, unlocks still arrive through the normal
OpenXBL checks. This is an accelerator, never the only route, and the Xbox
tooltip and Health page report which layer is currently covering you.

### PlayStation

Sony has no public API either, so this uses the same method every PSN tool
does: a token copied out of your own browser session.

1. Sign in at <https://www.playstation.com>.
2. **In the same browser**, open
   <https://ca.account.sony.com/api/v1/ssocookie>.
3. Copy the 64-character `npsso` value - the token itself, without the quotes.
4. Paste it into **Settings → PlayStation → NPSSO token**, then **Test & Save**.

**Treat that token like a password.** While it is valid it identifies you to
Sony. Do not paste it elsewhere and do not share screenshots of it.

It expires roughly **every two months**. The app tells you when it stops
working; repeat the four steps for a fresh one.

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
