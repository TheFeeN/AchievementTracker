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

Current source is v0.38.7; the latest owner-confirmed milestone is v0.38.0 (Xbox 360 artwork restored
and the 0 G Gamerscore badge). Milestone v0.37.0 confirmed the application icon, now-playing tab
dots, and Debug taskbar identity fix; v0.36.0 confirmed automatic Steam tracked-progress refresh,
the Settings bug-report action, and removal of the top-bar diagnostics button. The expired
PlayStation connection reminder, Steam background-sync auto-resume, cache-interference startup
message, Steam unlock-detection fix, and revised Xbox Gamerscore no-shrink candidate remain In
Testing. CR-M01's smaller-positive shrink defect is fixed in `0.38.2`; CR-M02's inherited image
redirect-policy gap is fixed in `0.38.3` with per-hop validation and byte-bounded WPF decoding.
CR-L01's stale paused-presence defect is fixed in `0.38.4` with synchronous Xbox/PlayStation state
resets. D3-L03's composed-tab automation names are fixed in `0.38.5` with an STA WPF peer check.
Taskbar D3-L02/CR-L02 are fixed in `0.38.6` with a fail-soft seam and production native identity
readback. Final `0.38.7` image/analyzer hardening enables certificate-revocation checking on the
controlled downloader. Remediation validation is 87/87; clean Debug and Release warnings-as-errors;
forced `latest-all` exit 0 with no findings in the audit-touched image/taskbar files; and a temporary
single-file `win-x64` `0.38.7.0` publish with settled exact-title/normal-close smoke. Owner acceptance
remains separate.

Audit Phase 2 completed coordinated shutdown (M-01), cross-platform freshness/error normalization
(M-02/M-03), atomic settings recovery (M-04), numbered/recoverable SQLite migrations (M-05),
OpenXBL/retry-timing hardening (M-10), controlled image loading (M-06), and bounded structured
diagnostics (M-12). The latest audit and its **Codex independent review** are in
[`docs/DELTA-AUDIT-0.38.0.md`](docs/DELTA-AUDIT-0.38.0.md); that section is the current entry point
for the now-fixed CR-M01/CR-M02/CR-L01/D3-L02/D3-L03/CR-L02 findings. Phase 3 has not started. There is
no published build: root `publish/` is
empty, and `publish-test/` contains only the owner-test milestone artifact at 0.38.0.0.
