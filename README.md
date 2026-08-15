# Achievement Tracker

A Windows desktop app that tracks and displays Steam achievements, Xbox
achievements, and PlayStation trophies in one cache-first interface.

## What it does

- Browses Steam, Xbox, and PlayStation libraries with completion counts.
- Shows achievement/trophy icons, descriptions, unlock dates, rarity,
  Gamerscore/trophy tiers, progress where available, guide links, and pins.
- Separates add-on content from the base game where the services allow it:
  PlayStation's own trophy groups, the Xbox 1,000 G launch boundary, and dated
  "Title Update" batches for achievements a game adds after release.
- Flags individual rows as unobtainable, co-op, or glitched from a right-click
  menu, so a game whose every remaining locked row is unobtainable reads as
  effectively complete — display only, with ticks, sorting, and Stats left honest.
- Detects the current Steam, Xbox, or PlayStation game and offers a View button
  to open its achievement/trophy list.
- Watches for new unlocks and drives Windows toasts, the in-app unlock banner,
  game-row `X new` badges, and session Recent unlocks.
- Delivers Xbox unlocks in about a second over a real-time connection, moving the
  open row's progress bar live, and falls back to polling when that connection is
  unavailable.
- Checks the PlayStation game you are actually playing every 15 seconds — measured
  against Sony's own ~3-second sync delay — so trophies surface seconds after the
  console pop-up rather than up to a minute later.
- Automatically refreshes tracked Steam progress counters while a game is running,
  using local Steam activity as the fast trigger and periodic reconciliation as a fallback.
- Collects a Stats tab: totals and completion, per-account roll-ups, rarest and
  latest unlocks, unlocks per month, a year-at-a-glance unlock calendar with
  opt-in streaks, and hunting goals (complete a game, reach a Gamerscore/trophy
  target, or finish what is pinned, with optional soft deadlines).
- Recaps what you missed — a digest of unlocks earned while the app was closed,
  and a card summarising your last play session that can be exported as a PNG.
- Caches everything in SQLite so previously synced data works offline.
- Backs up settings and cache to a folder you choose, and restores them together
  as one unit on the next launch.
- Reports its own health in Settings — credential presence, cache and diagnostics
  state — without making a single service call.
- Creates bounded, redacted local bug reports from Settings without making a network request.

## Running it

```
dotnet run --project src/AchievementTracker.App
```

Or build a standalone exe:

```
dotnet publish src/AchievementTracker.App -c Release
```

Building needs the .NET 10 SDK (pinned by `global.json`). The published single-file
exe is **framework-dependent**: the machine running it needs the **.NET 10 Desktop
Runtime** installed. Published output carries no loose `.pdb` files — symbols are
embedded in the binaries so bug-report stack frames keep their source references.
The exe is deliberately **unsigned**: this is a personal, locally distributed app;
Authenticode signing should be revisited before any wider distribution.

## First-time setup

Each platform has its own Settings tab and works independently — connect one,
two, or all three. Every credential is stored DPAPI-encrypted (see
[Where credentials live](#where-credentials-live)) and is sent only to the
service it belongs to.

| Platform | What you need | Required? |
|---|---|---|
| Steam | A Steam Web API key + your profile set to public | For Steam |
| Xbox | An OpenXBL API key | For Xbox — no alternative |
| Xbox real-time | A Microsoft device-code sign-in | Optional, big speed-up |
| PlayStation | An NPSSO token from your browser session | For PlayStation |

### Steam

1. Get a free personal key at <https://steamcommunity.com/dev/apikey> — any
   domain name works, e.g. `localhost`. Your Steam account must not be
   *limited*, meaning it has made at least one purchase.
2. In your Steam profile's **Privacy Settings**, set **Game details** to
   **Public**. This is a separate toggle from overall profile visibility, and
   the achievement API fails silently without it.
3. Open **Settings → Steam**, paste the key and your profile URL (or your
   17-digit SteamID64), and hit **Test & Save**.

### Xbox — the OpenXBL key

Microsoft offers no public API for reading your own achievements, so this app
uses **OpenXBL**, an independent third-party service that does.

> **Xbox cannot be connected without an OpenXBL API key.** There is no
> alternative path, and no "sign in with Microsoft" that replaces it.

1. Go to <https://xbl.io> and create a free account. You sign in **with your
   Xbox profile**, on Microsoft's own sign-in page — this app never sees your
   Microsoft password.
2. In your OpenXBL profile, open **API** and create a key.
3. Paste it into **Settings → Xbox → OpenXBL API key**, then **Test & Save**.

Worth knowing: your Xbox library and achievement data is fetched *through
OpenXBL's servers*, not directly from Microsoft. They are unaffiliated with
Microsoft and with this app, and have their own terms and privacy policy. The
free tier allows **150 requests per hour**, which is why the Xbox check interval
has a 60-second minimum.

### Xbox real-time unlocks — optional, and a separate sign-in

This is a **second, independent connection**, and it is easy to miss. The
OpenXBL key above is your data source; this one makes unlocks arrive within
about a second — *pushed* by Xbox as they happen, on PC **and** console —
instead of waiting for the next scheduled check.

1. Open **Settings → Xbox** and find **Real-time unlocks (Xbox Live)**.
2. Click **Connect**. A window asks you to sign in with the Microsoft account
   that owns your connected gamertag.
3. A short code appears. Open <https://www.microsoft.com/link> on any device —
   your phone is easiest — and enter it.
4. Approve the sign-in there. That is the last step: the app is polling in the
   background and completes the connection itself.

This is Microsoft's own device-code flow, so **the app never sees your Microsoft
password.** It keeps only the resulting sign-in token.

Afterwards, the **Show unlocks in real time** toggle turns the live connection
off and on without signing you out — useful when troubleshooting. With it off,
or any time the connection drops, unlocks still arrive through the normal
OpenXBL checks. This is an accelerator, never the only route, and the Xbox
tooltip and Health page report which layer is currently covering you.

### PlayStation

Sony has no public API either, so this uses the same method every PSN tool
does: a token copied out of your own browser session.

1. Sign in at <https://www.playstation.com>.
2. **In the same browser**, open
   <https://ca.account.sony.com/api/v1/ssocookie>.
3. Copy the 64-character `npsso` value — the token itself, without the quotes.
4. Paste it into **Settings → PlayStation → NPSSO token**, then **Test & Save**.

**Treat that token like a password.** While it is valid it identifies you to
Sony. Do not paste it elsewhere and do not share screenshots of it.

It expires roughly **every two months**. The app tells you when it stops
working; repeat the four steps for a fresh one.

### Where credentials live

All of them sit DPAPI-encrypted in
`%APPDATA%\AchievementTracker\settings.json` — only your Windows account can
decrypt them, and each credential is sent only to its corresponding service.

## Project layout

- `src/AchievementTracker.Core` — Steam, OpenXBL/Xbox, and Sony/PlayStation
  clients and watchers; normalized models; SQLite cache; protected settings.
- `src/AchievementTracker.App` — WPF desktop UI (.NET 10).
- `src/AchievementTracker.Checks` — offline fixture checks for all platforms.

## A note on the design records

This repository carries the **application only**. The project's working records —
session handoffs, feature-request and acceptance state, and the full audit and
research archive — are kept privately and are not published, so the `docs/…`
filenames referenced throughout this README name documents that live outside
this repository.

The exceptions, which ship because they belong with the code, are
`docs/THIRD-PARTY-NOTICES.md`, `docs/RELEASE-README.md`, and
**`docs/RESEARCH-SUMMARY.md`** — the last being a one-entry-per-thread summary of
everything investigated for this project and how each investigation ended,
including the routes that were researched and found impossible, with reasons. If
you want to know why PlayStation has no real-time trophy push while Xbox does,
that file is the short answer.

Current source is **v0.53.1** (14 August 2026); the latest owner-confirmed milestone is
**v0.53.0 (14 August 2026)**, which consolidated twenty-four owner-confirmed features into
thirteen committed entries — the headline being Xbox real-time presence push (launches AND
quits within seconds, budget-honest, with the tooltip naming which layer is working), alongside
play time in the game header, fault-coded bug reports, and a set of honesty fixes. The roll
also made the app distributable: `publish/` holds the milestone artifact beside the
friend-facing README, licence and third-party notices, and a `friends-0.53.0` folder + zip is
ready to hand out. The what's-new dialog shows owner-approved per-milestone notes on the first
launch of an update. **One confirmation is riding to the next milestone** (`0.52.78`, the
what's-new dialog itself, confirmed on its first appearance).
`publish-test/` is refreshed **only on the owner's explicit signal** (it holds `0.52.59`);
everyday testing runs on the Debug build and the staged-build update button.

The previous milestone was **v0.51.0
(1 August 2026)**: **achievement flags** — right-click any achievement or trophy to mark it
Unobtainable (servers down), Co-op/partner needed, or Glitched, with a row-level
"N unobtainable — effectively complete" courtesy that leaves the completion tick, sorting
and Stats strictly honest — **hunting goals** on the Stats tab (complete a game, reach a
Gamerscore/trophy target, or finish what is pinned in a game, with honest completion,
write-once stamps, and optional soft deadlines picked from a themed Monday-first month
grid), and **instant tab switches under image load** (decoding moved off the dispatcher
behind a bounded decoded-image memo). Design record:
`docs/V12-FLAGS-GOALS-PLAN.md`. The `v0.51.0`
`publish-test` artifact could no longer open the local cache once it moved to schema v13/v14
(2 August 2026) and **v15 (3 August 2026)**, which kept owner testing Debug-only until the
**v0.52.0 roll ended that window on 6 August 2026**.

The previous milestone was **v0.50.0 (31 July 2026) — twenty-one features in one roll**,
the project's largest: the whole
DLC-separated achievement/trophy structure
(`docs/DLC-SEPARATION-PLAN.md` — PSN trophy grouping, the
Xbox 1,000 G launch split, Sony's DLC names imported onto Xbox/Steam siblings, the
full-library trophy sync), the game-deselect button with its status-line restore, the
OpenXBL budget overhaul (one shared balance-aware scheduler, interactive requests
outranking background polls, honest "waiting for budget" lines, real multi-title cadence),
the Settings **drawer** (slides from the top right — the modal window is gone), the
📌 Pinned filter, the versionless Achievement/Trophy Tracker header, the last-backup label,
and the removal of fake "0 / 100" and "0 / 1" progress bars (the Xbox pseudo-requirement
probe-settled on Buckshot Roulette). Its eight post-milestone `0.50.x` candidates —
per-group completion counts, the staged backup restore, the Stats unlock calendar with
opt-in streaks, the Health tab, the decoded-image memo that ended the Xbox tab-switch
freeze, 30-second presence while RTA pays the bill, and the session recap +
"While you were away" cards with PNG export — have all since been owner-confirmed except
the staged backup restore, which is still In Testing.

The local cache is at **schema v16** (every play session kept, 14 August 2026 — recaps are keyed
per session with unlimited retention so the archive can show a game's whole history, plus a
durable marker so a locally detected Steam unlock keeps its "syncing" note across a restart;
v15 a short history of session recaps, 3 August 2026 — the last three plus the newest for each
platform, replacing v14's single stored card; v14 the persisted last-session recap and v13
resumable play sessions, both 2 August 2026; v12 achievement-flag and hunting-goal storage,
1 August 2026; v11 batch seen flag and v10 grouping storage, both 30 July 2026).

Before that, milestone v0.48.0
(26 July 2026): Xbox real-time unlocks with ~1-second toasts on PC and console, live
achievement progress, the new-progress highlight, the Stats latest-unlocks block, hours
played on Xbox and PlayStation rows, and cleaned service names. The previous milestone was v0.47.0
(25 July 2026): the playing game moves to the top of its list on all three platforms,
a silent click-to-view "Now playing" toast, the Xbox 360 Dashboard hidden from
presence, the "Xbox Series X" device label, the raise-on-unlock toggle, seconds-level
sync ages beside platform logos, contrast-safe theming with live preview (M-08+L-04),
keyboard/screen-reader access (M-07), the disk icon cache, the Steam binary
stat-store unlock trigger, the synced-status wording, the deterministic watcher
clocks (M-13), rarity-last unlock details, and the sharp centre-cropped PlayStation
banner icons. Earlier milestones: v0.46.0 the unlock history feed, Stats tab,
platform logos, data backup, and more; v0.45.0 hidden-name toggles + hidden Steam
reveal; v0.44.0 the Steam cached-first game view; v0.43.0 the toast position
picker/unlock-detection re-read/auto-resume; v0.42.0 the search-box clear buttons, skip
list, and themed disabled buttons; v0.41.0 the unlock ping; v0.40.0 the Xbox
PlayStation-session filter; v0.39.0 the Codex-review remediation. Eight confirmations ride
to the next milestone, all made 1 August 2026: `0.50.1` per-group completion counts,
`0.50.3` the Stats unlock calendar, `0.50.4` the Health tab, `0.50.6` 30-second presence,
`0.50.7` the "While you were away" digest, `0.50.8` the last-session recap card, `0.51.1`
the unseen-recap dot, and `0.51.4` the recap PNG export fix.
A ninth confirmation joined them on 2 August 2026: `0.51.35`, a live Xbox unlock raising
the row's Gamerscore at the same instant as its count.
In Testing (5 August 2026, four candidates `0.51.60`–`0.51.63`): audit round two's last two
confirmed highs, plus one owner-decided change. An Xbox 360 game can no longer get stuck showing
none of your achievements as earned when the service call carrying your unlocks fails — it now
says so and shows cached data instead. A renewed Xbox sign-in is no longer lost when something
has the settings file open: the app keeps working, warns on the Xbox banner and retries, and that
banner now yields to a more urgent alert instead of burying it. **An independent cross-family
review found four defects in the first of those two candidates, which the second fixed.** And the
recap dot now comes back when you play a game again — a new session re-arms it while carrying on
with the same session still updates the card quietly.
In Testing (4 August 2026 evening, eleven candidates `0.51.48`–`0.51.58`): three of audit round
two's confirmed highs — a play session interrupted by a restart no longer reports zero unlocks,
live Xbox unlocks no longer queue behind a budget-parked fetch for minutes, and a failed backup
restore now changes nothing at all rather than half-restoring and reporting the opposite. Plus
an owner-reported fix — an achievement earned while the app was closed no longer pops up on
launch if it is more than fifteen minutes old, though it still reaches the unlock feed, the
badge and the "While you were away" digest. And a **DEBUG-only** update button beside the title
that applies a promoted build and restarts, with a themed in-window confirm; it is compiled out
of Release builds entirely.
In Testing (4 August 2026, two candidates `0.51.46`–`0.51.47`) — both close the last two open
findings of audit round 1 and **both are invisible in normal use**, being guards against
failure modes you may never hit: a single unreadable Steam app can no longer stop the whole
background library sync, and an Xbox row that recorded full Gamerscore with a zero achievement
count can no longer be stuck reading "no achievements" forever.
In Testing (2 August 2026, twenty-seven candidates `0.51.10`–`0.51.36`): the **hybrid
recap card** built end to end and living on its own **Recap tab** — the off-screen
1200×675 export template, Steam store artwork, the platinum and Xbox content-group
milestones, copy-to-clipboard, the configurable screenshot folder and the owner's
file-name format (`0.51.10`–`0.51.29`); the removal of the PlayStation propagation probe,
"Sync all trophy lists" and the temporary sample card (`0.51.26`, archived in
`docs/ARCHIVED-PSN-TOOLS.md`); **resumable play sessions**
that survive the app closing or the game restarting (`0.51.30`, schema v13 — observed
working on real play); the **recap that survives a restart** (`0.51.32`, schema v14); the
three-minute empty-session threshold (`0.51.33`); and the audit fixes `0.51.34` and
`0.51.36`. Also In Testing: `0.51.9` 30-second PlayStation presence checks with an honest sync stamp,
`0.51.7` the 15-second active-title trophy fast lane, `0.51.6` the trophy-propagation
probe, `0.51.8` the unvalidated-sign-in guard, `0.51.5` the recap card's game name and
baseline, `0.51.2` the RTA reconnect banner, `0.51.3` the backup-row layout, `0.50.2`
the staged backup restore, `0.50.9`+`0.50.10` the cloud-gaming launch silence, the
new-content event candidates (`0.49.5`/`0.49.7`/`0.49.8`/`0.49.11`), the remaining
`0.48.x` candidates
(mostly event-dependent hardening from the July audit and review — see
`FeatureRequests.md` for each one's confirm/disconfirm signature), plus the long-carried
retry-banner counter, PSN expiry reminder, and cache-interference message. The
deterministic suite is 308/308
with clean Debug and Release warnings-as-errors builds, run as one command via
`tools/validate.ps1`; the check-suite convention (including the deterministic
watcher-clock harness) is documented in
`docs/CHECKS-CONVENTION.md`.

Audit Phase 2 completed coordinated shutdown (M-01), cross-platform freshness/error normalization
(M-02/M-03), atomic settings recovery (M-04), numbered/recoverable SQLite migrations (M-05),
OpenXBL/retry-timing hardening (M-10), controlled image loading (M-06), and bounded structured
diagnostics (M-12). The latest audit and its **Codex independent review** are in
`docs/DELTA-AUDIT-0.38.0.md`; every finding in it is fixed and
owner-confirmed. Phase 3 was re-baselined on 20 July 2026
(`docs/PHASE3-REASSESSMENT.md`); its hygiene Package A is
done (SDK pin, version-derived User-Agent, revocation checking everywhere, SQLite bundle
advance, embedded symbols, unsigned-by-policy), Packages D (M-09) and E's Part 2 (M-11)
are owner-accepted, and Packages C (M-07 accessibility,
`docs/PHASE3-M07-DESIGN.md`) and B (M-08 contrast-safe
theming + L-04, `docs/PHASE3-M08-DESIGN.md`) are
owner-accepted as of the v0.47.0 milestone (L-05 closed by owner decision).
**Phase 3 completed
25 July 2026** with the M-13 tail (injectable watcher clocks, `0.46.10`/`0.46.11`) and
the owner's keep-the-runner decision
(`docs/CHECKS-CONVENTION.md`) — that audit has no unbuilt
work remaining; every Phase 3 package is now fully owner-accepted. (Two later, separate
application audits exist and are not covered by that sentence: round 1,
`docs/AUDIT-2026-07.md`, whose findings are all fixed as of
4 August 2026 bar five low verify-phase leads (re-verified 11 August — the long-carried
count of "seven" was stale; two had been closed by later work); and round 2,
`docs/AUDIT-2026-08.md`, **effectively closed 5 August 2026** — all
five confirmed highs built and every remaining lead given a verdict.) Root `publish/` is the
milestone home (empty until the first roll under the 7 August 2026 artifact-first rule), and
`publish-test/` holds a candidate artifact — currently **v0.52.59** — refreshed **only when the
owner explicitly asks for one** (owner-set 12 August 2026, replacing the earlier once-per-arc
rule: he tests on the Debug build and the staged-build update button by choice, and an unasked
publish is wasted work). Note that a `publish-test` artifact can only open a cache at or below
its own schema version, so the current one cannot open the live v16 cache — the same window that
closed at v5, v6, v8, v9, v11, v12 and v15.
