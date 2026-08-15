# Changelog

What changed in each build. Every version that gets built appears here, whether or not
it has been through testing yet.

Releases carry a version like `0.53.0`. Builds between releases are numbered `0.53.1`,
`0.53.2` and so on: each is one self-contained change, tagged and kept, so a problem can
always be traced to the build that introduced it.

## In testing

Present in the latest build and working as far as automated checks can tell, but not yet
verified in real use. Listed so you know they are there and can keep an eye on them.

- **One game Steam refuses no longer stops your whole library syncing** (`0.53.3`).
  Steam sometimes declines to hand over a single game even when your profile is public.
  That used to end the entire sync and report that your profile was private, which was
  not true. The rest of your library now carries on and the awkward game is retried.
- **A sync that finishes with failures says so** (`0.53.4`). If games could not be
  fetched, a message names how many failed and how many worked, and stays until you
  dismiss it. The status bar keeps a running count. Steam only for now.
- **One Xbox title failing no longer stops the others being watched** (`0.53.5`). A
  single problem game used to end the whole polling cycle, so other running games went
  unwatched for reasons that had nothing to do with them.
- **Punctuation cleanup** (`0.53.10`). Em dashes removed from every message, label and
  tooltip in the app.
- **The setup screen cannot crash when adding a second platform** (`0.53.9`). Finishing
  one platform offered a duplicate button that failed when clicked.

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
