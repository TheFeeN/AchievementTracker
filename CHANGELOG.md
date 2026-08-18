# Changelog

**Latest build: `0.54.4`, 18 August 2026.**

What changed in each build. Every version that gets built appears here, whether or not
it has been through testing yet.

Releases carry a version like `0.53.0`. Builds between releases are numbered `0.53.1`,
`0.53.2` and so on: each is one self-contained change, tagged and kept, so a problem can
always be traced to the build that introduced it.

How to read this file: **In testing** is everything present in the latest build that has
not yet been confirmed in real use. Below that, each released version has its own section,
newest first. The notes on a GitHub release are a short summary of the same information.

## In testing

Present in the latest build and working as far as automated checks can tell, but not yet
verified in real use. Listed so you know they are there and can keep an eye on them.
Newest first, with the build each one arrived in at the start of the line.

- (`0.54.4`) **The Xbox real-time sign-in offered during first-run setup now actually saves**

  If you connected Xbox through first-run setup and accepted the optional real-time unlocks, the
  Microsoft sign-in you completed was discarded. Nothing was stored, so unlocks kept arriving on
  the ordinary checks and nothing told you why. **This never worked, in any build from `0.53.8`
  onward.** Setting it up from Settings, Xbox was always fine, and if you used the first-run step
  you can simply connect again there.

- (`0.54.2`) **Steam setup now detects private game details**

  The last step of Steam setup asks for your library, which is the only way to see that setting.
  If nothing comes back it tells you your key works but Steam returned no games, and links
  straight to your privacy page, instead of reporting a successful connection and leaving you
  with a library that silently stays empty. **This was listed as a feature of `0.54.0` and did
  not work.** Setup checked only your key and your profile, and neither of those is affected by
  the Game details setting, so the warning it promised could never appear.

- (`0.54.1`) **An About page in Settings**

  Names the app and the build you are running, who made it, the licence, and a link to the
  source. It also states plainly that the app was written with heavy use of AI coding
  assistants, so you can weigh that before connecting an account.

- (`0.53.10`) **Punctuation cleanup**

  Em dashes removed from every message, label and tooltip in the app.

- (`0.53.5`) **One Xbox title failing no longer stops the others being watched**

  A single problem game used to end the whole polling cycle, so other running games went
  unwatched for reasons that had nothing to do with them.

- (`0.53.4`) **A sync that finishes with failures says so**

  If games could not be fetched, a message names how many failed and how many worked, and stays
  until you dismiss it. The status bar keeps a running count. Steam only for now.

- (`0.53.3`) **One game Steam refuses no longer stops your whole library syncing**

  Steam sometimes declines to hand over a single game even when your profile is public. That
  used to end the entire sync and report that your profile was private, which was not true. The
  rest of your library now carries on and the awkward game is retried.

## 0.54.1, 16 August 2026

**Licence change.** Achievement Tracker is now **free software under the GNU General
Public License v3.0**, and its full source is public. It was previously personal-use-only
with no redistribution permitted. You may now use it, study it, change it, and pass it on,
provided anything you pass on carries the same licence and its source is available too.

It is free and always will be. Nobody is authorised to sell it. If you paid anyone for
this app, demand a refund.

## 0.54.0, 15 August 2026

### Features

- **First-run setup walks you through it.** A fresh install asks which platform to
  connect first, then steps through that one platform: short instructions with the page
  you need one click away, and the connection checked before it says it worked.
- **Steam setup catches the silent one.** **This did not work in `0.54.0`. It is fixed in
  `0.54.2`.** It was meant to tell you when your key works but your game details are
  private. Setup checked only your key and your profile, and neither of those is affected
  by that setting, so the warning it promised could never appear.
- **Add another platform** is offered once the first is done, so you never meet three
  sign-ups at once, and platforms you have already connected drop out of the list.

### Fixes

- Clicking a game selects it on the first click. Clearing the orange new-achievement
  highlight moved to a double-click or a right click.
- Hovering a game row now visibly responds, so you can see what you are about to click.
- The setup screen no longer offers a duplicate platform button, which could crash when
  clicked (`0.53.9`).

### Improvements

- A selected game is highlighted in your accent colour instead of the system blue.
- Settings, Health keeps each platform's rows together.
- Bug reports point at the issue tracker and tell you to search your fault code first,
  since the same problem produces the same code for everyone.
- The what's-new dialog now also lists anything in the build that is still being tested,
  rather than showing only finished work.

## 0.53.0, 14 August 2026

### Features

- Your total play time and a live session timer sit beside each game's Refresh button.
- Xbox game launches and quits are detected the moment they happen, pushed by Xbox
  rather than waiting for the next check.
- The Xbox tooltip and the Health page tell you which real-time layer is covering you.
- Bug reports carry a fault code, so two people hitting the same problem produce the
  same code.

### Fixes

- The Xbox mobile app no longer shows up as a game you are playing.
- The taskbar button shows the right icon and name.
- A brand-new Steam game the library APIs have not listed yet is named properly.
- A recap adopts its game's real name and DLC batch name when they arrive late.
- Saving settings no longer records a false failure.

### Improvements

- Idle and AFK Xbox checks cost a fraction of the API calls they used to.
- A brand-new game's achievement icons arrive in seconds instead of a minute.
- Recap headlines read naturally: "3 Achievements worth 600 G", matched across card and
  digest.

## 0.52.0, 6 August 2026

### Features

- PlayStation trophies now appear within seconds of earning them, not minutes.
- A session recap when you stop playing: what you unlocked, how long you played, and how
  it compares.
- The Recap tab keeps a short history, so a recap you missed is still there later.
- A Stats calendar showing every day you have unlocked something.
- A "While you were away" digest covering anything earned while the app was closed.
- A Health page in Settings reporting the state of each connection, without contacting
  anything.

## Earlier releases

`README.md` summarises the milestones before this, back to the first Steam-only build.
`docs/RESEARCH-SUMMARY.md` covers what was investigated along the way and how each one
turned out, including the ideas that proved impossible.
