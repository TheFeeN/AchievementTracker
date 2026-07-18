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

Current source is v0.35.5; the latest owner-confirmed milestone is v0.35.0 (selective launch-time
refresh). The PlayStation real-trophy unlock path, friendly Xbox presence labels, and selected-game
achievement/trophy search are also confirmed. Automatic Steam tracked-progress refresh, the expired
PlayStation connection reminder, Steam background-sync auto-resume, the cache-interference startup
message, the Debug taskbar icon fix, and the Settings bug-report action remain In Testing. Audit Phase 2 has
completed coordinated shutdown (M-01), cross-platform freshness/error normalization (M-02/M-03),
atomic settings recovery (M-04), numbered/recoverable SQLite migrations (M-05), and OpenXBL/
retry-timing hardening (M-10), controlled image loading (M-06), and bounded structured diagnostics
(M-12). Phase 2 is complete; Phase 3 has not started. The published desktop shortcut remains v0.25
until publishing is explicitly requested.
