# Changelog

## [Unreleased]

### Ask (first cut)
- A new **Ask** button on the left rail opens a chat window. Paste a link and it offers to download it; say "send report.pdf to web1" and it offers that transfer. It also answers "what's downloading?" and "what servers do I have?". Nothing starts until you press Run, and Run only works once the Ask window has been in front for a moment.
- It runs MindBot on this PC with no AI model and nothing sent anywhere. It goes through the same checked actions that AI agents use, so it can do no more than they can.
- Ask now uses MindBot's shared screens: Ask, Memory, Academy and Settings, with Auto, Explain, Show and Do modes. A plan you approve in Ask still waits for Run on VeraXfer's own bar.
- "Why is my download slow?" is answered with VeraXfer's live figures and Transfer Doctor's verdict. "How do I add a server?" and other how-tos give VeraXfer's own steps.
- A server can be named by its short name: "send it to pe1" finds PE1-OTT, when only one server has that short name.
- Ask can say what's in a file in your download folder: a zip's contents, a PDF's or Word file's text, a program's details. It only reads files, never runs them.
- Ask can use a language model if you want one: on this PC (Ollama, LM Studio) or in the cloud (Anthropic, OpenAI, Google, OpenRouter). It stays offline until you pick one in the list beside the message box. A model answers only what MindBot can't; downloads and transfers are still VeraXfer's own plans. A cloud model needs its prices and a monthly budget, and stops at nine tenths of it.
- A model's key is typed in VeraXfer's own window, never in the chat page, and kept with your server passwords. Calls go only to that provider's own address, or to a server on this PC, and redirects are not followed.
- Voice for Ask, off until you turn it on in Ask's Settings. The first time you press Mic, VeraXfer downloads MindBot's English voice pack (40 MB) through Transfers, kept only if its SHA-256 matches. Speech is recognised on this PC; nothing is sent and the sound isn't kept. Only Ask's own page may use the microphone; any other permission is refused.
- With voice on, Ask's browser runs with WebAssembly (the speech engine needs it). Without voice it stays in its leaner mode.
- Ask can use your other apps in Connect mode (none until you add one under "Apps Ask can use", and External agents must be on in Ask's Settings). You choose each app's program; VeraXfer starts it and talks to it over its input and output, with no network port. A tool the app marks as only reading runs when asked. Anything else runs only if you allowed "Look and act" for that app, and then only after a yes on VeraXfer's Run bar, once per yes. The app ends when Ask closes.
- Ask from your phone (Telegram, off until you set it up under "Ask from your phone" and turn on Connected channels in Ask's Settings). You make your own bot with @BotFather and pair one phone with a code. From the phone Ask only answers questions: it never starts, stops or changes anything, and doesn't take in things to remember. VeraXfer keeps the bot's token and makes the requests to Telegram; nothing listens on this PC. It answers while Ask's window is open.
- Model keys and the phone's bot token are kept until VeraXfer closes, or on this PC (encrypted for your Windows account) when you tick Remember.
- Ask's message box has its own full-width line, with the model and mode pickers, Mic and Send under it. Menus and controls fit narrow windows and follow VeraXfer's light or dark theme. Ask's window opens where you last left it.
- Ask runs MindBot 9614ea6, MindBot's latest.
- The page is built into VeraXfer. MindBot's files are unpacked into the data folder once per MindBot version, in the background after start-up; VeraXfer's own page files once per build. Old copies are removed file by file, never with a folder-wide delete.

**Security**
- .NET 10 instead of .NET 8, which gets no more security fixes.
- SSH.NET 2026.0.1: a hostile SFTP server can no longer use up the PC's memory.

**AI apps and agents** (off by default)
- AI apps on this PC (Claude, VS Code and others that use MCP) can list transfers, servers and history, and download, send, fetch, pause and resume. Settings › AI apps and agents: Off, Look only, or Look and act.
- Agents come in through AppDoor, MindBot's door for agents (appdoor.dll, beside VeraXfer.exe). Each download or transfer they start waits for your yes on AppDoor's card, in VeraXfer's colours and font. The card opens without taking the keyboard, and Allow counts only after it has been in front of you for 1.5 seconds, so a key meant for another window never says yes. AppDoor keeps a record of each call.
- Agents can ask Ask a question and see its status. Ask opens out of sight for that and closes again after 3 quiet minutes.
- Downloads go to your default folder. Files are sent only from there, and only to servers you added. On this PC only: no port, nothing over the network.
- Settings › Copy setup for an AI app gives the lines to paste. The app runs `VeraXfer.exe --mcp`.
- One program for people and agents: VeraXfer.exe opens the window, and the same file runs commands in a terminal (`VeraXfer queue`, `VeraXfer get <url>`, `VeraXfer --help`) through AppDoor, with the same tools and the same yes as agents. Exit codes are as before: 12 when you didn't allow it. There is no `vxcli.exe` or `VeraXferRemote.exe` any more; remote control runs as a second VeraXfer.exe process, still with no reach into your passwords or transfers.
- `VeraXfer deliver <url> --server <name> --sha256 <hash>`: download, check the SHA-256, deliver to your servers, check it there, and keep the copy it replaces. Nothing reaches a server unless the download matched. Agents can do the same with the download tool's `servers`.

**Terminal**
- A Terminal on the left rail, as in AdeeboMeter: your transfers as commands (queue, download, deliver, wait and the rest of VeraXfer's commands; lines written for `vxcli` still work), with pipes, scripts, grep, sed, awk and jq.
- It works in /downloads and /data only, and reads your list, servers and history as /transfers, /servers and /history. It never starts another program.

**Remote control** (not yet through an independent security test)
- Several of your PCs in one window: see, type, paste. Straight between your PCs, encrypted, no account.
- Off by default, for a limited time, on one network. You choose what each PC may use, and change it any time.
- Your PCs are servers like any other: queue, pieces, resume, SHA-256, backups, Explorer.
- Routers and switches behind a PC: SSH, Telnet or console cable, and files with SFTP, SCP or FTP through that PC.
- Run commands on several routers at once, line by line, stopping at the first error.

**Web Capture** (command line so far)
- `VeraXfer web get` saves a website you may copy into one `.brickweb` file that PDFBrick opens offline.

**Fixed**
- After a restart, a download that no SHA-256 vouched for could run a server's after-delivery command without asking. It can't now, and a file changed since it was checked is never sent after a restart.
- A delivery that failed to start on one server failed all of them. Now only that server fails and the rest go on.
- Polite network mode counted VeraXfer's own traffic as other apps' and slowed itself down.
- Pause pressed just after Resume could be ignored, including the pause on battery.
- Opening Servers asked for the master password once per server after the vault locked.
- A name with a drive in it (`D:x`) could put a renamed file or new folder outside the folder shown.
- A running deployment or script no longer stops Windows from signing out or shutting down.
- The Folder button in a transfer's details did nothing for most transfers.
- The transfer list, map and live view redraw only what changed, and no longer animate while a download runs.
- Over IPv6, a PC with a public address could answer devices on the internet. An SSH session through a PC could sign in with that PC's own keys.
- SCP uploads and SFTP sign-ins now stop when you press Pause or Stop.
- An AI app's yes is now for exactly the call it showed. An agent's request that's cancelled closes its question, and is never sent twice.
- In the Terminal, some sums could close VeraXfer, a name ending in a space or dot could reach the top folders, and `cmd &` didn't run.
- Test builds since the new layout closed at start, and could log an error on closing.
- Buttons and text cut off at 125% in many windows. "Use my Windows sign-in" was hidden at 100%.
- Web Capture could lose a file that many addresses on a page share.
- Transfers showed up to four different speeds at once. The header, the row, the details and the links now show the same figure.
- Elapsed started again at 0 after Resume. A finished row showed its finish time under Left. The details cut off the SHA-256 line.
- When the person says no to an agent's download, the command now exits 12, not 1.
- Settings took seconds to open. Servers says so when there are none yet.

## [0.2.1] - 2026-12-02

**Deployment Studio**
- One image to a group of devices as one workflow: check the file, check each device, back up its configuration,
  deliver and verify, install, test.
- Canary devices first, asked before the rest; then a few at once. Stop on the first failure.
- Rehearse shows every command for every device before anything is sent. Roll back is a button, per device.
- Configuration backups taken before a deployment are kept 30 days. Signed deployment report.

**Look**
- New layout: a quiet rail, an Inspector beside the list, a live view with what limits the transfer.
- Sharp at 125% and 150% and when a window moves screens. Server tabs, the transfer table and dialogs work with the
  keyboard and screen readers.

**Browser**
- One extension for Chrome, Edge and Firefox; minimum size and file types; "Download with the browser" when you want it.
- Sign-in cookies only for sites you allow, one at a time. Company-policy blocks are named in Settings.
- Drop links on the window or the taskbar button. "Download all links" bookmark, works without the extension.

**Download**
- Live view: 96 pieces, disk filling, speed against your link, the pipeline and what limits it, CPU, RAM and disk.
- Refresh an expired address on a paused download. Number ranges in a link: `report_[001-120].pdf`.
- Polite network mode: makes room while other apps use the network.

**Deliver**
- Big SFTP uploads over several connections; S3 multipart. Pauses and retries send only missing pieces.
- Send to many: device groups, a few at once, try the first ones before the rest; one delivery report.
- Verify on the device with its own command (Junos, IOS, sha256sum).
- Changed blocks only: an updated file sends only the 4 MB blocks that differ, then checks the whole file.
- After-delivery command (install, reload), only once the file is verified; asked each time unless you choose otherwise.
- Lab server: devices fetch chosen files over TFTP or HTTP; one adapter, read-only, stops by itself. Shows DHCP 66/67 for ZTP.

**Devices**
- Import lab devices from containerlab or CSV, as a group.
- Check devices: which ones have your file (same SHA-256, different, missing), read-only.
- Config backups on a schedule, kept only when changed; compare any two copies.
- Run script: send a script and run it on each device, or run a program on this PC per device (gNMIc, Python);
  preview, first device alone, time limits, output per device.

**Explorer**
- File manager: rename, new folder, delete (moved aside), permissions, bookmarks, hidden files, sorting, keys.
- Tabs for several servers, a filter box, folder size. Import sites from FileZilla, WinSCP and PuTTY (no passwords).
- FTP active mode; SOCKS5 or HTTP proxy for SFTP and FTP.

**Also**
- New logo. Privacy page; delete History rows; remove a download together with its unfinished file.
- Clean up sync backups and unfinished uploads on a server.
- Upload rows show their pieces; folder uploads show one cell per file. New link preview image.
- After a restart, uploads keep "at once", "try first", their folder grouping and after-delivery approvals.

**Hardening** (three review rounds, every fix tested)
- Settings, history and secrets: a damaged file is held back as a `.broken-` copy, never overwritten; one writer at
  a time across VeraXfer windows; no freeze at the master-password prompt.
- Delivery: the original backup is kept across retries and resumes; cleanup over a fresh connection; an
  after-delivery command can never fail a delivery; links are never written through.
- Downloads: no leaked connections; https never drops to http; a re-signed link finds its checkpoint; empty files.
- Explorer: no tab mix-ups while a folder loads; closing a busy tab waits for its transfer.
- Sleep, lock and shutdown: transfers hold and resume; battery respected.
- The quick CI now runs the tests too. The Theory of Everything (`docs/VeraXfer-Theory-of-Everything.pdf`).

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
