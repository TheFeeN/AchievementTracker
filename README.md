# Achievement Tracker

A Windows desktop app that tracks and displays Steam achievements, Xbox
achievements, and PlayStation trophies in one cache-first interface.

## What it does

- Browses Steam, Xbox, and PlayStation libraries with completion counts.
- Shows achievement/trophy icons, descriptions, unlock dates, rarity,
  Gamerscore/trophy tiers, progress where available, guide links, and pins.
- Detects the current Steam, Xbox, or PlayStation game and offers a View button
  to open its achievement/trophy list.
- Watches for new unlocks and drives Windows toasts, the in-app unlock banner,
  game-row `X new` badges, and session Recent unlocks.
- Automatically refreshes tracked Steam progress counters while a game is running,
  using local Steam activity as the fast trigger and periodic reconciliation as a fallback.
- Caches everything in SQLite so previously synced data works offline.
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

1. **API key** — get a free personal key at
   <https://steamcommunity.com/dev/apikey> (any domain name works, e.g.
   `localhost`). Your Steam account must not be limited (i.e. has made at
   least one purchase).
2. **Privacy** — in your Steam profile's Privacy Settings, set **Game details**
   to **Public**. This is a separate toggle from overall profile visibility,
   and the achievement API fails without it.
3. Launch the app, open **Settings → Steam**, paste the key and your profile URL (or
   17-digit SteamID64), and hit **Test & Save**.

Xbox uses a personal OpenXBL key from xbl.io. PlayStation uses an NPSSO token
copied from Sony's `ssocookie` endpoint while signed in to playstation.com.
Each platform has its own Settings tab and can be used independently.

Credentials are stored DPAPI-encrypted in
`%APPDATA%\AchievementTracker\settings.json` — only your Windows account can
decrypt them, and each credential is sent only to its corresponding service.

## Project layout

- `src/AchievementTracker.Core` — Steam, OpenXBL/Xbox, and Sony/PlayStation
  clients and watchers; normalized models; SQLite cache; protected settings.
- `src/AchievementTracker.App` — WPF desktop UI (.NET 10).
- `src/AchievementTracker.Checks` — offline fixture checks for all platforms.

Current source is v0.49.12; the latest owner-confirmed milestone is v0.49.0
(30 July 2026): the restored invisible Steam unlock history, the library walk keeping the
achievement names it already receives, compact achievement rows, and a now-playing toast
that names the game before the library loads. The twelve v0.49.x candidates add the
game-deselect button and the **DLC-separated achievement/trophy structure**
([`docs/DLC-SEPARATION-PLAN.md`](docs/DLC-SEPARATION-PLAN.md)): PlayStation lists group by
Sony's real trophy groups, Xbox splits base game from post-launch content on the exact-1,000 G
certification rule, newly added achievements form dated renameable "Title Update" batches with
a toast and a persistent row glow, Sony's DLC names import onto Xbox/Steam versions of
cross-platform games, and Settings offers a one-time paced full-library PSN sync.

The local cache is at **schema v11** (v10 added the grouping storage, v11 the batch seen
flag; both migrated 30 July 2026, each rehearsed twice on copies first). The v0.49.0
`publish-test` artifact cannot open a v11 cache, so owner testing is **Debug-only until the
next milestone publish** (the v5/v6/v8/v9 precedent).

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
PlayStation-session filter; v0.39.0 the Codex-review remediation. Nine candidates were
owner-confirmed 31 July 2026 and ride to the next milestone: the ✕ deselect, PSN trophy
grouping, the Xbox launch split, the PSN group import onto Xbox/Steam siblings, the
full-library trophy sync, and four hardening/QoL fixes (`0.48.30`/`0.48.28`/`0.48.2`/
`0.48.26`). In Testing: the new-content event candidates
(`0.49.5`/`0.49.7`/`0.49.8`/`0.49.11`), the remaining `0.48.x` candidates (mostly
event-dependent hardening from the July audit and review — see `FeatureRequests.md`
for each one's confirm/disconfirm signature), plus the long-carried retry-banner counter,
PSN expiry reminder, and cache-interference message. The deterministic suite is 220/220
with clean Debug and Release warnings-as-errors builds, run as one command via
`tools/validate.ps1`; the check-suite convention (including the deterministic
watcher-clock harness) is documented in
[`docs/CHECKS-CONVENTION.md`](docs/CHECKS-CONVENTION.md).

Audit Phase 2 completed coordinated shutdown (M-01), cross-platform freshness/error normalization
(M-02/M-03), atomic settings recovery (M-04), numbered/recoverable SQLite migrations (M-05),
OpenXBL/retry-timing hardening (M-10), controlled image loading (M-06), and bounded structured
diagnostics (M-12). The latest audit and its **Codex independent review** are in
[`docs/DELTA-AUDIT-0.38.0.md`](docs/DELTA-AUDIT-0.38.0.md); every finding in it is fixed and
owner-confirmed. Phase 3 was re-baselined on 20 July 2026
([`docs/PHASE3-REASSESSMENT.md`](docs/PHASE3-REASSESSMENT.md)); its hygiene Package A is
done (SDK pin, version-derived User-Agent, revocation checking everywhere, SQLite bundle
advance, embedded symbols, unsigned-by-policy), Packages D (M-09) and E's Part 2 (M-11)
are owner-accepted, and Packages C (M-07 accessibility,
[`docs/PHASE3-M07-DESIGN.md`](docs/PHASE3-M07-DESIGN.md)) and B (M-08 contrast-safe
theming + L-04, [`docs/PHASE3-M08-DESIGN.md`](docs/PHASE3-M08-DESIGN.md)) are
owner-accepted as of the v0.47.0 milestone (L-05 closed by owner decision).
**Phase 3 completed
25 July 2026** with the M-13 tail (injectable watcher clocks, `0.46.10`/`0.46.11`) and
the owner's keep-the-runner decision
([`docs/CHECKS-CONVENTION.md`](docs/CHECKS-CONVENTION.md)) — the audit has no unbuilt
work remaining; every Phase 3 package is now fully owner-accepted. There is no
published build: root `publish/` is empty, and `publish-test/` contains only the owner-test
milestone artifact at 0.49.0.0 — which cannot open the current v11 cache, hence the
Debug-only testing window until the next milestone refreshes it.
