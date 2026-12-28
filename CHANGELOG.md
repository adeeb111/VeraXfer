# Changelog

## [1.0.0] - 2026-12-27

The first release for customers. What is new since 0.2.0:

**The window**
- A shorter menu: Transfers, Explorer, Servers, Flows, History and Tools. Network, Certificates, Remote and Terminal are together under Tools.
- Details sit beside the list, and can be closed. A live view shows the pieces, the speed and what limits it.
- Sharp at 125% and 150%. The list, tabs and dialogs work with the keyboard and screen readers.

**Download**
- VeraXfer has a browser window of its own: Add › Download from a website. Sign in there, press the site's download button, and VeraXfer takes the file. Sign-ins stay in that window until you press Sign out.
- The browser extension for Chrome and Edge has a smallest size and file types, and "Download with the browser" when you want that. It uses a site's sign-in only if you allow that site. Private windows are left alone.
- Drop links on the window, or use the "Download all links" bookmark without the extension.
- Refresh an expired link on a paused download. Number ranges in a link: `report_[001-120].pdf`.
- Polite network mode makes room while other apps use the network.

**Deliver**
- Send to many servers or device groups: a few at once, the first ones on trial, one report.
- Big uploads use several connections. After a pause, only the missing pieces are sent. An updated file can send only the parts that changed.
- Check a file on the device with its own command. Run a command after delivery, only once the file is verified.
- Explorer has tabs, a filter, bookmarks, rename, delete and permissions, and imports sites from FileZilla, WinSCP and PuTTY without their passwords.

**Flows**
- Steps you put in a row and run again: get files, check them, wait for your yes, send them to servers, a website or GitHub, then download the public files again and compare.
- Try first shows what would happen. Roll back puts back what was on the server.

**Devices**
- Deployment Studio sends one image to a group of devices: check, back up the configuration, deliver, install, test. The first devices go alone, and each device can be rolled back.
- Configuration backups on a schedule, a check of which devices have your file, and scripts run on each device.
- Lab server: devices fetch the files you choose over TFTP or HTTP, on one network, read-only.

**Remote control**
- See and use your other PCs from this one, send files both ways, and reach the routers and switches behind them. It goes straight between your PCs, encrypted, with no account.
- It is off until you turn it on, for a limited time. You allow each PC after comparing a code, and choose what it may do.
- Remote control has had no outside security test. Turn it on only on networks you trust.

**Ask and AI apps**
- Ask is a chat inside VeraXfer: paste a link, say "send report.pdf to web1", or ask why a download is slow. Nothing starts until you press Run. It understands English.
- Ask runs on this PC, with a small reading model of its own, and needs no account. Windows holds it to 300 MB of memory: past that, only Ask stops. You can add a bigger AI model, on this PC or from a cloud provider with your own key. Your other apps and questions from your phone through Telegram are off until you set them up.
- AI apps on this PC can use VeraXfer, if you turn that on in Settings. They can look only, or also start transfers that each wait for your yes.

**Commands**
- `VeraXfer.exe` runs commands in a terminal too: `VeraXfer --help`. It replaces `vxcli.exe`, which Setup removes.
- `VeraXfer web get` saves a website you may copy into one file that PDFBrick opens offline.
- Terminal, under Tools, runs VeraXfer's commands on your transfers and download folder. It never starts another program.

**Safety and fixes**
- Built on .NET 10. SSH.NET 2026.0.1 closes a hole that let a hostile SFTP server use up the PC's memory.
- After a restart, a file changed since it was checked is not sent, and a server's after-delivery command asks again when nothing vouched for the file.
- A damaged settings or history file is kept aside, never overwritten. One failed server no longer stops the others.
- Pause and Stop work at once during sign-in and SCP uploads. Speed, time and state are the same everywhere in the window.
- A privacy page lists what VeraXfer keeps and sends. Single History rows can be deleted.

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
