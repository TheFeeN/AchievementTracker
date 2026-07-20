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

Current source is v0.41.0, which is also the latest owner-confirmed milestone (the unlock ping
sound, `0.40.1`). Milestone v0.40.0 confirmed the Xbox PlayStation-session filter (`0.39.1` — a
Microsoft-account game played on PlayStation no longer shows as Xbox now-playing, toggleable in
Settings). Milestone v0.39.0 confirmed the entire Codex-review remediation: bold platform tab
names (`0.38.8`), presence clearing on pause/disconnect/switch (`0.38.4`), taskbar identity
hardening (`0.38.6`), redirect-safe external images (`0.38.3`/`0.38.7`), monotonic Xbox 360
Gamerscore rows (`0.37.2`/`0.38.2`), and the tab automation names (`0.38.5`, folded in post-tag).
Milestone v0.38.0 covered Xbox 360 artwork and the 0 G Gamerscore badge; v0.37.0 the application
icon, now-playing tab dots, and Debug taskbar identity fix; v0.36.0 automatic Steam
tracked-progress refresh, the Settings bug-report action, and the top-bar diagnostics-button
removal. Still In Testing: the expired PlayStation connection reminder, Steam background-sync
auto-resume, the cache-interference startup message, and the Steam unlock-detection fix. The
deterministic suite is 89/89 with clean Debug and Release warnings-as-errors builds.

Audit Phase 2 completed coordinated shutdown (M-01), cross-platform freshness/error normalization
(M-02/M-03), atomic settings recovery (M-04), numbered/recoverable SQLite migrations (M-05),
OpenXBL/retry-timing hardening (M-10), controlled image loading (M-06), and bounded structured
diagnostics (M-12). The latest audit and its **Codex independent review** are in
[`docs/DELTA-AUDIT-0.38.0.md`](docs/DELTA-AUDIT-0.38.0.md); every finding in it
(CR-M01/CR-M02/CR-L01/D3-L02/D3-L03/CR-L02) is fixed and owner-confirmed. Phase 3 has not started. There is
no published build: root `publish/` is
empty, and `publish-test/` contains only the owner-test milestone artifact at 0.41.0.0.
