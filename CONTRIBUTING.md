# Contributing

Thanks for looking. Please read this before you spend time on anything, because
what is welcome here is narrower than it is on most projects.

## Pull requests are not accepted

This is a personal hobby project and I intend to remain its only author. Code
contributions are not being merged, and that is a deliberate decision rather than
a comment on any particular patch.

I am saying it here, in advance, because the alternative is someone doing real
work on a change that was never going to land. That would be my fault, not
theirs, and this file exists to prevent it.

The licence means you are free to fork the project and take it wherever you like,
under the same GPL-3.0 terms. That is a genuine offer, not a brush-off.

## What is genuinely useful

**Bug reports.** These are the most valuable thing you can send, and the app is
built to make them easy.

1. In the app, open **Settings → Diagnostics & bug reports → Create bug report**.
   It writes a file locally and makes no network request.
2. Near the top of that file is a six-character **fault code**. The same failure
   produces the same code on everyone's machine, so **search the existing issues
   for your code first**. If it is already reported, adding what you know to that
   issue is more useful than opening a second one.
3. Otherwise open an issue and attach the whole file.

That file is written to be safe to post publicly. It deliberately leaves out your
credentials, account IDs, game names, Windows username and file paths. It does
carry a random install code, so several reports from the same person can be
recognised as such, along with your Windows build, locale and time offset.

**Feature requests.** Open an issue and describe what you are trying to do rather
than the implementation you have in mind. No promises: the queue is long and this
gets worked on when there is time for it.

**Corrections to the documentation.** If the README or the shipped readme says
something that is wrong, an issue saying so is welcome and quick to act on.

## Security and privacy problems

**Do not open a public issue for these.** Use GitHub's private vulnerability
reporting: **Security → Report a vulnerability** on this repository. See
[`SECURITY.md`](SECURITY.md) for what is worth reporting and what is a known,
documented state rather than a finding.

## A note on the code itself

This app was written with heavy use of AI coding assistants, directed and
reviewed by me. If you read the source expecting the shape of a hand-written
codebase, that is the reason it may not look like one. The
[README](README.md#how-this-was-built) says more.
