# Security

## Reporting something privately

**Do not open a public issue for a security or privacy problem.**

Use GitHub's private vulnerability reporting:
**Security → Report a vulnerability** on this repository. That channel is private
between you and the maintainer.

Please include what you did, what you observed, and the app version. If you have a
proof of concept, include it. There is no bounty; this is a personal project.

## What is worth reporting

This app holds three credentials and talks to three services, so the things most
worth reporting are:

- **Credentials leaving the machine, or reaching the wrong service.** Each
  credential should only ever be sent to the service it belongs to: the Steam Web
  API key to Steam, the OpenXBL key to xbl.io, the NPSSO token to Sony, and the
  Xbox Live sign-in token to Microsoft.
- **Credentials readable by another Windows account.** They are stored
  DPAPI-encrypted in `%APPDATA%\AchievementTracker\settings.json`, scoped to the
  Windows user. Anything that decrypts them from a different account is a bug.
- **A credential appearing in a bug report, log, or diagnostic file.** Bug reports
  are deliberately redacted and are meant to be safe to attach to a public issue.
  If you find a token, account ID, game name, Windows username or absolute user
  path in one, that is a defect and worth reporting privately.
- **Anything that makes the app write outside its own data and backup folders**,
  or that turns a service response into code execution.

## What is not a vulnerability

- **The exe is unsigned**, so SmartScreen warns on first run. That is a known,
  documented state, not a finding. It is a cost question, not a security one.
- **OpenXBL sees your Xbox data.** Xbox support works by routing through an
  independent third party, which is stated plainly in the readme. If you are not
  comfortable with that, do not connect Xbox.
- **The NPSSO token is a browser session token.** Copying one out of your own
  session is how every PlayStation tool works, and it expires roughly every two
  months. Sony offers no supported alternative.
- **Reports of vulnerabilities in the .NET runtime itself.** Take those to
  Microsoft.

## Scope

This repository and the app it builds. The services it talks to belong to Valve,
Microsoft, Sony and OpenXBL, and problems in those should go to them.
