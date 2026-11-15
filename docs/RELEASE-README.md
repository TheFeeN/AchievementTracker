# Achievement Tracker

A Windows app that keeps your Steam, Xbox, and PlayStation achievements in one
place - your whole library, what you have unlocked, what you are hunting, how
long you have played, and a recap of every session.

It is a personal hobby project. It is free software, it has no ads, no accounts,
and no servers of its own: everything it knows lives on your own PC.

It was written with heavy use of AI coding assistants, directed and reviewed by
TheFeeN_. Every change was specified, tested and accepted by a person, but the
code itself is largely AI written. The full source is public, so you can judge
that for yourself before you connect an account:
<https://github.com/TheFeeN/AchievementTracker>

---

## Before you start

**You need Windows 10 or 11**, and **the .NET 10 Desktop Runtime**. If you
double-click the app and Windows offers to download the .NET runtime, that is
the one you need - or get it directly:

> <https://dotnet.microsoft.com/download/dotnet/10.0> → **Desktop Runtime**,
> x64 (the "Run desktop apps" download, not the SDK)

**You do not need all three platforms.** Connect whichever you use; the tabs for
the others simply stay empty.

---

## First run: Windows will warn you, and that is expected

The app is a single `.exe` that has not been code-signed - a certificate costs
more per year than a hobby project is worth. So the first time you run it,
Windows SmartScreen will show a blue box saying it "protected your PC".

That warning does not mean anything was detected. It means Windows has not seen
this file often enough to have an opinion about it. To run it anyway:

1. Click **More info**
2. Click **Run anyway**

If your antivirus quarantines it instead, the same reasoning applies - single
file apps unpack themselves at startup, which some scanners treat as suspicious
on sight. You are welcome to check the file against the SHA-256 hash given
wherever you got it from, upload it to VirusTotal, or simply not run it. Never
feel awkward about refusing to run an executable someone hands you; that
instinct is correct, and this app is not important enough to override it.

---

## Setting up each platform

Open **Settings** (the gear, top right) and work down the page. Every connection
uses credentials **you** create, under **your own** account. Use **Test & Save**
so the app checks the details before storing them; plain **Save** stores them
without contacting anything.

### Steam

You need two things:

1. **A Steam Web API key** - free, from <https://steamcommunity.com/dev/apikey>.
   You will need to be signed in to Steam; enter any domain name when asked.
2. **Your SteamID64**, or just paste your profile URL and the app will work it out.

**Your Steam profile's game details must be set to Public.** Steam's API returns
nothing at all for a private profile, so this is not optional - it is the single
most common reason "nothing appears". Steam → Profile → Edit Profile → Privacy
Settings → **Game details: Public**.

*Optional but recommended:* if Steam is installed on the same PC, the app also
watches Steam's own local files, so an unlock usually appears within seconds
instead of waiting for Steam's servers to catch up. Nothing is written, injected,
or modified - it only reads. If Steam is not installed, everything still works
through the web API, just a little less instantly.

### Xbox - an OpenXBL key is required, there is no way around it

Microsoft does not offer a public API for reading your own achievements, so this
app uses **OpenXBL**, an independent third-party service that does.

> **You cannot connect Xbox without an OpenXBL API key.** There is no
> alternative path, and no "sign in with Microsoft" that replaces it.

1. Go to <https://xbl.io> and create a free account - you sign in **with your
   Xbox profile**, on Microsoft's own sign-in page. This app never sees your
   Microsoft password.
2. In your OpenXBL profile, open **API** and create a key.
3. Paste that key into Settings → Xbox → **OpenXBL API key**, then **Test & Save**.

**What this means for your data:** your Xbox library and achievement data is
fetched *through OpenXBL's servers*, not directly from Microsoft. That is a
third party, unaffiliated with Microsoft or with this app, and it has its own
terms and privacy policy. If you are not comfortable with that, do not connect
Xbox - everything else works without it.

The free tier allows **150 requests per hour**, which the app deliberately stays
well inside; that is why the Xbox check interval has a minimum of 60 seconds.

#### Optional: real-time Xbox unlocks

The key above gets your data. A second, optional connection makes unlocks arrive
within about a second, *pushed* by Xbox as they happen, on PC **and** console,
instead of waiting for the next check.

1. Open **Settings → Xbox** and find **Real-time unlocks (Xbox Live)**.
2. Click **Connect**. You will be asked to sign in with the Microsoft account
   that owns your gamertag.
3. A short code appears. Open <https://www.microsoft.com/link> on any device,
   your phone is easiest, and enter it.
4. Approve the sign-in there. That is the last step; the app is waiting in the
   background and connects itself.

This is Microsoft's own sign-in page, so **the app never sees your password.** It
keeps only the resulting token, encrypted for your Windows account.

Afterwards, **Show unlocks in real time** switches the live connection off and on
without signing you out. With it off, or any time the connection drops, unlocks
still arrive through the normal checks. This is an accelerator, never the only
route, and the Xbox tooltip tells you which one is currently covering you.

**You can skip all of this.** OpenXBL remains the library source either way, and
everything works without it; unlocks just take a little longer to show up.

### PlayStation

Sony has no public API either, so this uses the same method every PSN tool does:
a token copied out of your own browser session.

1. Sign in at <https://www.playstation.com>
2. **In the same browser**, open <https://ca.account.sony.com/api/v1/ssocookie>
3. Copy the 64-character `npsso` value - the token itself, without the quotes
4. Paste it into Settings → PlayStation → **NPSSO token**, then **Test & Save**

**Treat that token like a password.** For as long as it is valid, it identifies
you to Sony. The app stores it encrypted (see below) and sends it only to Sony,
but do not paste it anywhere else, and do not share screenshots of it.

It expires roughly **every two months**, and the app will tell you when it stops
working. Repeat the four steps to get a fresh one.

---

## Updating to a new version

New builds are published at
<https://github.com/TheFeeN/AchievementTracker/releases>.

**The app can do it for you.** In Settings, under **Updates folder**, choose the
folder you download new builds to. The app looks there when it starts, every ten
minutes, and whenever you press **Check now** there or **Check for updates** on
the tray icon's menu, and when it finds a newer build (the zip as downloaded, or one you
have unzipped into its own folder inside it) an **Update** button appears at the top of
the window. Click it and the app checks the download against its SHA256.txt, keeps a copy
of the old `.exe` beside it as `.pre-update`, replaces only the `.exe` (under whatever name
yours has) and restarts itself.
Nothing is fetched from the internet; it only looks in that one folder.

Otherwise, updating is just **replacing the file**:

1. **Close Achievement Tracker.** Windows won't let anything overwrite a running
   program, so this step isn't optional - the copy simply fails if it's open.
2. Replace the old `.exe` with the new one.
3. Start it again.

**Nothing of yours is touched.** Your connections, settings, library, unlock
history, and session recaps all live in a separate folder (see below), so they
carry straight over. You will not need to re-enter your API keys or your NPSSO
token. If a new version needs to change how it stores things, it upgrades your
data automatically on first launch and takes a backup before doing so.

The first time you open a new version, a **What's new** box will tell you what
changed since the version you were running - including anything you missed if
you skipped an update or two. Close it and you won't see it again until the next
one.

Two things to expect:

- **Windows will warn you again, every single time.** Each new build is a new
  file as far as SmartScreen is concerned, so the same **More info → Run anyway**
  applies to every update. Nothing has gone wrong.
- **Going back to an older version doesn't work** once an update has upgraded
  your data. The older build will refuse to open it and say so plainly, rather
  than risk damaging anything. It won't lose your data - but keeping the previous
  `.exe` isn't an escape route, so if a new version misbehaves, say so rather than
  trying to roll back.

---

## Where your data lives, and what leaves your PC

Everything is stored locally, in:

```
%APPDATA%\AchievementTracker\
```

- `settings.json` - your preferences and your connection credentials
- `cache.db` - your libraries, achievements, playtime, and session history
- `diagnostics\` - recent activity logs, for troubleshooting

**Your API keys and tokens are encrypted** using Windows' own Data Protection
API, tied to your Windows user account. They are unreadable to any other user or
on any other machine - which also means that if you move to a new PC or a new
Windows account, you will need to re-enter them. That is expected, not a fault.

**Nothing is sent anywhere except the platforms themselves.** There is no
telemetry, no analytics, no crash reporting, and no server belonging to the
author. Outbound connections go only to Valve, Microsoft, Sony, and OpenXBL.

Two things worth knowing if you ever send a file for help:

- **Create bug report** (Settings) is safe to send. It makes no network calls,
  never decrypts your credentials, and redacts tokens and keys automatically.
- **Backup zips** (Settings → Back up now) contain your `cache.db` and
  `settings.json`. The credentials inside are useless to anyone else, but the
  cache holds your full library and play history - so treat a backup as personal
  and don't post it publicly.

---

## Honest caveats

Please read these before connecting an account.

**This uses interfaces the platforms don't publish for third-party use.** Steam's
API is official and documented. The other two are not. PlayStation works by
talking to the same endpoints Sony's own app uses. Xbox uses both routes: your
library and achievement data comes through OpenXBL, an independent third party,
and if you turn on real-time unlocks the app also signs in with Microsoft
directly and holds a connection open to Xbox Live's own endpoints, which are the
ones the official apps use. That is how every
tool of this kind works, and it has been stable for years, but it is worth
saying plainly - automated access of this sort may sit outside those platforms'
terms of service. The realistic worst case is a temporary rate limit. The risk,
such as it is, sits with the account you connect. If that is not a trade you want
to make, connect only Steam, or don't use the app at all. No hard feelings.

**It reads only. Ever.** It never writes to, modifies, or unlocks anything on any
platform, never touches a running game's memory, and never injects code. There is
no VAC or anti-cheat exposure - reading files on your own disk is not something
anti-cheat systems act on.

**The numbers can be wrong.** Platforms report stale, missing, or contradictory
data more often than you would think, especially for older Xbox 360 titles and
delisted games. The app tries hard to be honest about what it does not know, but
it is a hobby project, not an authority.

---

## If something goes wrong

Try these first - most problems are one of them:

- **Settings → Health** shows the state of each connection, without contacting
  anything - a good first look.
- **Nothing appears for Steam** - almost always the Public game details setting.
- **Xbox stopped updating** - check your OpenXBL key is still valid at xbl.io.
- **PlayStation says the connection expired** - your NPSSO token has aged out;
  fetch a new one with the four steps above.

### Sending a bug report

If it's something else, send a bug report. It takes one click:

1. Open **Settings** → scroll to the bottom → **Create bug report**
2. A box confirms the file was written. Say yes to open the folder, and the file
   will be there - `bug-report-8AYGP6-Y8SGZK-20260814-163256.txt`
3. **Open an issue** at
   <https://github.com/TheFeeN/AchievementTracker/issues> and attach that file,
   along with a brief description of what you were doing and what you saw.

Before you open a new one, **search the issues for your fault code** (the
six-character code in the filename). The same failure produces the same code on
everyone's machine, so if it is already reported, adding what you know to that
issue is more useful than starting a second one.

That's all you need to do - everything useful is inside the file, so there is
nothing to copy out or type up. Anything involving credentials, or data leaving
your machine when it should not, should go through private reporting instead:
**Security → Report a vulnerability** on the same repository.

For the curious, the codes in the filename are: a **fault code** identifying the
*failure itself* (so if two people hit the same crash, both reports carry the
same code, and it's recognisable as one problem rather than two - it also stays
the same across app versions), and an **install code**: a random identifier for
your copy of the app, so several reports from you can be recognised as yours. It
is generated randomly on your machine and says nothing about who you are - not
your name, your account, or your hardware.

**What's in the file:** app and Windows versions, which connections are set up
(not their values), recent errors with the code paths they came from, and
value-free summaries of anything a service returned in an unexpected shape. It
is a plain text file - open it and read it before sending if you'd like to.

**What is not in it:** your API keys, tokens, passwords, account names or IDs,
your Windows username or machine name, and any file paths from your own PC. Its
recent events may name games you played recently, because they help pin a bug
down. Creating a report makes no network calls of any kind.

**A bug report is not a backup.** It contains no library, history or settings
data, so it's safe to share - whereas the backup zips from **Back up now** are
personal and shouldn't be passed around.

---

## Licence and credits

Copyright © 2026 TheFeeN_.

Achievement Tracker is **free software** under the **GNU General Public License
v3.0**. You may use it, study it, change it, and pass it on. If you pass on a
changed version, it has to carry the same licence and its source has to be
available too. The full terms are in `LICENSE.txt`, beside this file.

**It is free and always will be. Nobody is authorised to sell it. If you paid
anyone for this app, demand a refund.**

There is **no warranty of any kind**. That includes the numbers it shows you (see
"Honest caveats" above) and anything that happens to a gaming account you connect
to it. The risk of connecting an account sits with you, the account holder.

This app is **not affiliated with, endorsed, sponsored, or approved by** Valve,
Microsoft, Sony, or OpenXBL. Steam, Xbox, and PlayStation are trademarks of
their respective owners.

It is built on open-source work by others - CommunityToolkit.Mvvm,
Microsoft.Data.Sqlite, SQLitePCLRaw, and SQLite itself. Their licences and
notices are in `THIRD-PARTY-NOTICES.md`, which ships alongside this file.
