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

Current source is v0.46.13; the latest owner-confirmed milestone is v0.46.0
(23 July 2026): a full cross-platform unlock history feed in the unlock centre, a new
Stats tab (totals/completion, account summaries, rarest unlocks, stacked per-platform
monthly chart, platform filter), owner-provided platform logo badges throughout, a
data-backup feature (weekly + on demand), the Steam binary stat-store unlock trigger
plumbing, an Xbox library-icon no-shrink guard, honest filtered loaded-counts, the
inactive-title grey-out/hide filters (M-11 Part 2), the background-threading work
(Phase 3 Package D / M-09, now fully owner-accepted), and the celebration
toasts/closest-to-100% sort/inflated-total correction/muted locked icons/deferred-close
fixes confirmed earlier. Earlier milestones: v0.45.0 hidden-name toggles + hidden Steam
reveal; v0.44.0 the Steam cached-first game view; v0.43.0 the toast position
picker/unlock-detection re-read/auto-resume; v0.42.0 the search-box clear buttons, skip
list, and themed disabled buttons; v0.41.0 the unlock ping; v0.40.0 the Xbox
PlayStation-session filter; v0.39.0 the Codex-review remediation. Confirmed and riding
to the next milestone: rarity-last unlock details (`0.46.1`) and the sharp centre-cropped
PlayStation banner icons (`0.46.3`). In Testing: the raise-on-unlock toggle
(`0.46.13`), seconds-level sync ages beside platform logos (`0.46.12`),
contrast-safe theming with live
preview (`0.46.8`/`0.46.9`), keyboard and screen-reader access (`0.46.4`–`0.46.7`),
the disk icon cache (`0.46.2`), the binary stat-store trigger (`0.45.6`), the
synced-status wording (`0.45.7`), the PSN in-session re-sort (`0.43.1`), plus the
event-dependent retry-banner counter, PSN expiry reminder, and cache-interference
message. The deterministic suite is 128/128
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
theming + L-04, [`docs/PHASE3-M08-DESIGN.md`](docs/PHASE3-M08-DESIGN.md)) are implemented
and awaiting owner acceptance (L-05 closed by owner decision). **Phase 3 completed
25 July 2026** with the M-13 tail (injectable watcher clocks, `0.46.10`/`0.46.11`) and
the owner's keep-the-runner decision
([`docs/CHECKS-CONVENTION.md`](docs/CHECKS-CONVENTION.md)) — the audit has no unbuilt
work remaining. There is no published build: root
`publish/` is empty, and `publish-test/` contains only the owner-test milestone artifact at
0.46.0.0, which opens the current v6 cache.
