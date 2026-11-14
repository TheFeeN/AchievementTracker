# Research summary

What was investigated on this project, and how each investigation ended, one entry per major
piece of research. The full working records (probe transcripts, evidence trails, audit logs)
are kept on the owner's machine and are deliberately not published here.

**Legend:** ✅ built · ❌ not possible · 🗄 shelved · 🔧 tool, job done

---

## Real-time unlock and presence detection

**✅ Xbox real-time achievements (RTA).** Public documentation could not answer the one question
that mattered: whether an ordinary companion app, registered with nobody, could subscribe to a
player's achievements in *any* game. A read-only live probe settled it on 25 July 2026: unlock
events arrived about 11 seconds after each unlock, on both PC and console, with no coalescing
and no loss. Built as `0.47.11`–`0.47.15` and shipped in milestone `v0.48.0`. The probe also
turned up something it wasn't looking for: the same channel pushes *live partial progress*,
which is what moves the progress bars while you play.

**✅ Xbox real-time presence.** Researched 8 August 2026: could a game launch be detected by
event rather than by polling every 60 seconds? Yes, as a hybrid. The real-time event is the
trigger, one presence request then confirms the title and device, a slow poll reconciles, and
everything falls back to plain polling the moment the event channel is unavailable. Built, and
the headline of milestone `v0.53.0`.

**❌ Anything else on the Xbox real-time socket.** Catalogued 8 August 2026. There is no second
achievement-quality data stream waiting to be found. The remaining subscription families are
title-owned multiplayer infrastructure or social data with no value to a single-player
achievement tracker. One genuinely useful find: the service can send a connection-level
"resync" frame meaning *data may have been lost, go re-read the REST API*, which the app's
frame parser was ignoring.

**❌ PlayStation real-time trophies.** Researched 26 July 2026, and the answer is no. Sony
exposes no public WebSocket, webhook or event stream for trophies to a user-authorised
companion. Two independent, actively maintained PSN libraries expose exactly the same pull-only
calls this app already uses, and neither contains any event transport. Sony's real developer
documentation sits behind partner approval. The instant pop-up on a PS5 is a console operating
system feature, not something exported to a Windows app. Explicitly rejected as routes:
reusing PlayStation App internals, screen capture/OCR, Remote Play capture, and process
injection. All are brittle, and some risk the account.

**🔧 How fast Sony actually is.** With a push channel ruled out, the real question became how
long after the console pop-up Sony's own API starts reporting the trophy, something no amount
of reading could answer. A bounded probe (34 requests worst case, instant stop on any auth
failure or rate limit) was built as a temporary Settings tool and run twice against live play.
**Verdict: console-to-PSN propagation is roughly 3 seconds.** That justified polling the game
you're actually playing every 15 seconds (`0.51.7`) instead of waiting on the 60-second sweep.
The probe was removed once it had answered its question; its code is recoverable from Git
history.

**❌ Xbox Game Bar as a local achievement source.** Assessed 12 July 2026. Game Bar's public API
can tell you which PC game is in the foreground, genuinely better than matching executable
names, but it exposes **no achievement data at all**. The first-party package does contain
achievement metadata internally, but those interfaces are private, restricted by package
identity, and would break on any Game Bar update. It also cannot see console play. Standing
decision from this: no private interfaces, no memory scanning, no DLL injection, no game-file
scraping.

---

## Platform additions considered

**🗄 RetroAchievements as a fourth platform.** Researched 21 July 2026. Verdict: **highly
feasible, architecturally the cleanest platform this app could add.** An official, documented,
read-only JSON API with a single personal key, mapping onto the existing cache-first pattern
more directly than Steam, Xbox or PlayStation did. Shelved on the owner's call the same day. It is
recorded so the answer exists, not queued as work. The one real unknown if it's ever revived:
telling "playing now" apart from stale rich-presence text.

---

## Platform data and correctness

**✅ Separating DLC from base games.** Researched and planned 30 July 2026, shipped in
milestone `v0.50.0`: PlayStation's own trophy groups, the Xbox 1,000 G launch boundary, and
dated "Title Update" batches for achievements added after release.

**🔧 One-time trophy backfill.** A paced walk over the whole PlayStation library to pull group
data for every title, so DLC structure existed library-wide rather than only for games opened
by hand. Run 31 July 2026, completed across several resumes, and its results carried Sony's
real DLC names across onto the Xbox and Steam copies of the same games. Removed afterwards: it was a
backfill, and nothing ongoing depended on it.

**✅ Partial responses must not shrink cached data.** A service response the app couldn't fully
parse could be treated as complete and permanently delete good cached data. The design took two
adversarial rounds, and the rejected first attempt is the instructive part: it would have
introduced a permanent regression that looked correct to three independent reviewers. A second
finding fell out of it: the safeguard was effectively dead code on Xbox and PlayStation, since
only Steam ever actually produced a partial snapshot.

**✅ Steam lags its own client.** Steam's servers can report an idle game's achievements later
than the Steam client shows them, because the client rate-limits how often it uploads per-title
stats. So a locally detected unlock genuinely can sit unconfirmed for a while. That is Valve's
behaviour, not a bug in the app. Handled by sweeping unconfirmed unlocks on an escalating
1-to-10-minute cadence until Steam agrees.

---

**✅ Xbox "Mythic" achievement (researched and built 24 September 2026, live since 1 October 2026).** Xbox is preparing a
Platinum-style award for completing a game's original achievement set, decided by Microsoft's servers and returned
only at a newer API contract version. The question was whether the app could see it at all, given that it reads Xbox
achievements through a third-party bridge. It can: the sign-in it already holds for real-time unlocks is accepted by
Microsoft's achievements service directly, which was proven with a live capture the same day. The response shape came
from a decoded Xbox app build, not from documentation, and Microsoft had not switched the data on when this was
written. Built as `0.55.28` (the data layer) and `0.55.29` (the row star, the second progress bar, a filter, the card
word and the toast), all inert until the servers start sending group data. Microsoft switched the data on by
1 October 2026, for older games too: Xbox 360 titles return the same group. `0.55.96` then added a background check at
each launch, through the same sign-in, so the star reaches games that are never opened.

**✅ Steam Achievement Sets (researched 16 October 2026, the day after Valve's client beta).** Valve now lets
developers group a game's achievements into sets: a fixed base set plus custom sets, each open to everyone or only to
the owners of one DLC, with completion counted per set and per player, and seasonal achievements that can be archived.
No Web API change is documented. Live, keyless checks found Steam's public per-game achievement list already carrying
the whole set model (set names, DLC ids, membership, archived flags), while games that have not adopted sets return a
single base group. The research also found two features of this app already broken by the same rollout, for every
user: the community page the Steam progress counters were read from now redirects to a new page, and the hidden
achievement feed redirects for some games. Both were fixed the same day in `0.55.97`, from the new page's own data and
the public list. Sets left beta for everyone on 11 November 2026. A probe with the owner's own key showed that the lists the app reads include every achievement, archived ones and every DLC set, and that Steam's new achievements page carries its own per-set verdict for the player, including which DLC sets they can earn. The app now groups a set game's list under Steam's set names (`0.55.102`) and counts what Steam counts (`0.55.104`): archived achievements and sets for DLC the player does not own no longer count, while the stored raw counts stay untouched beside a derived pair.

**✅ Xbox 360 Mythic data (investigated 14 November 2026).** Xbox 360 games stopped showing the Mythic award in mid-October. A probe on the owner's own sign-in showed why: the achievements service answers 360 games with nothing at the version the app asked for (contract 6), while the previous version (contract 5) still returns their achievement groups and completion. The app now asks again at contract 5 when the first answer is empty, and an empty answer no longer erases what the app had stored (`0.55.99`). The same work found that Microsoft's old Xbox 360 store still serves game covers by title id, which replaced the small dashboard pictures 360 games used to show (`0.55.100`).

## Quality and process

**✅ Full application audits.** Two complete rounds (July and August 2026), plus a delta audit
over interleaved feature work and per-phase audits during the earlier build-out. Every finding
carries an explicit verdict; all are closed.

**✅ Checks that couldn't fail.** A sweep found automated checks that passed no matter what the
code underneath did. That is the worst kind, because a growing test count hides them. Each was
repaired in place and then proven by injecting the exact regression it claimed to catch. The
standing rule that came out of it: a green run after an injection proves nothing unless you
read the mutated lines back and confirm the change actually applied.

**✅ Independent cross-model review.** Work is reviewed across two different AI families
(Claude and ChatGPT/Codex), each auditing the other's output against the code rather than
against its own notes. It has repeatedly found real defects, including four in a single
candidate that its own author's checks had passed.

**✅ Keeping the custom check runner.** Deliberately chosen over converting to a standard test
framework, and documented as a convention rather than left as an accident.
