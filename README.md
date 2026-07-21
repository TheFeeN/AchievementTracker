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

Current source is v0.43.4 on owner-confirmed milestone v0.43.0 (the multi-monitor
unlock-toast position picker with its Test button, the Steam unlock-detection re-read window,
and the Steam background-sync auto-resume — the last closing post-Phase-1 delta-audit
acceptance). The 21 July candidates implement Phase 3 Package E (M-11): the PlayStation list
re-sorts on trophy activity in-session, and titles a full library check no longer returns grey
out (cache schema v6) with optional per-platform hide filters; a deferred-close race exposed
during smoke testing was also fixed. Earlier milestones: v0.42.0 confirmed the search-box clear
buttons, the failing-Steam-games skip list (cache schema v5), and themed disabled buttons;
v0.41.0 the unlock ping sound; v0.40.0 the Xbox PlayStation-session filter; and v0.39.0 the
entire Codex-review remediation. In Testing: the M-11 candidates and deferred-close fix, plus
the event-dependent Steam retry-banner attempt counter, expired PlayStation connection
reminder, and cache-interference startup message. The deterministic suite is 98/98 with clean
Debug and Release warnings-as-errors builds, run as one command via `tools/validate.ps1`.

Audit Phase 2 completed coordinated shutdown (M-01), cross-platform freshness/error normalization
(M-02/M-03), atomic settings recovery (M-04), numbered/recoverable SQLite migrations (M-05),
OpenXBL/retry-timing hardening (M-10), controlled image loading (M-06), and bounded structured
diagnostics (M-12). The latest audit and its **Codex independent review** are in
[`docs/DELTA-AUDIT-0.38.0.md`](docs/DELTA-AUDIT-0.38.0.md); every finding in it is fixed and
owner-confirmed. Phase 3 was re-baselined on 20 July 2026
([`docs/PHASE3-REASSESSMENT.md`](docs/PHASE3-REASSESSMENT.md)); its hygiene Package A is
done (SDK pin, version-derived User-Agent, revocation checking everywhere, SQLite bundle
advance, embedded symbols, unsigned-by-policy) and Package E (M-11 reconciliation,
[`docs/PHASE3-M11-DESIGN.md`](docs/PHASE3-M11-DESIGN.md)) is implemented and awaiting owner
acceptance; the remaining packages start only on owner direction. There is no published build:
root `publish/` is empty, and `publish-test/` contains only the owner-test milestone artifact
at 0.43.0.0 — which, being schema v5, cannot open the migrated v6 live cache, so owner testing
uses the Debug build until the next milestone publish.
