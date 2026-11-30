# Changelog

## [Unreleased]

## [0.2.0] - 2026-11-30

**Get**
- Mirrors, Metalink and GitHub releases as sources; cloud share links (Drive, Dropbox, OneDrive) download directly.
- Microsoft Store / winget packages and sign-in sites (you type the sign-in; Remember is off by default).
- Tabs: All, Documents, Software, Archives, Media, Other. Queue order and a speed limit per link.
- Transfers survive closing VeraXfer and restarting Windows. Scheduled hours.

**Check**
- History › Check for update: newer release and known security issues; a "latest" that is older is refused.
- History › Check online: hash lookups and vulnerability sources you choose, only when you click Start; never blocks or deletes.
- Release watcher (off by default): says when a newer version is out, never downloads.
- Certificate calendar: reminders 30, 7 and 1 days before a certificate or CRL expires.
- Server Doctor, Time Machine (timeline, speed graph, diagnostic report), transfer journey and map.

**Deliver**
- New destinations: network shares and folders, WebDAV (https), S3-compatible storage.
- Explorer: whole folders both ways, drag and drop, compare, sync with preview (removed files are moved aside, never
  deleted), edit a server file in your editor, SSH terminal.
- Watch folders: new files go to a recipe's servers, with an optional signed passport.

**Prove**
- Recipes, signed receipts and File Passport (ECDSA P-256); checksum lists; recipe files; expired-link warnings.
- Code signature and signer continuity for downloaded programs.

**Also**
- Per-user setup exe (no admin) next to the zip; release builds carry build attestations.
- Optional master password for saved passwords; web proxy from Windows settings.
- About 300 fixes from a full review (security, reliability, accuracy). `vxcli`: strict options and distinct exit codes.
- Licence: GPL-3.0-or-later.

## [0.1.0] - 2026-11-30

First release: segmented multi-link downloads, verify, deliver over SFTP, SCP, FTP and FTPS, browser extension,
`vxcli`.
