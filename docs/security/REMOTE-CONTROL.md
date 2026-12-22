# Remote control: what it opens, and what keeps it closed

Status: reviewed by its own developer, tested automatically. **Not yet tested by anybody independent, nor between two real
PCs.** Do that before a public release.

## What is open, and when

| | When | Where |
|---|---|---|
| TCP 7444 | Remote control is on (30 min, 2 h or 8 h; always off at start) | The one network you chose, or all if you choose that |
| UDP 7444 | The same | The same. Answers "who is here?" with name, port and certificate hash |
| 127.0.0.1, random port | The window for your other PCs, or a transfer to one, is open | This PC only |

## Who gets in

1. The address: private, VPN (100.64/10) and link-local addresses only, unless this PC itself has a public address
   (company networks that use such addresses inside: there the firewall decides).
2. TLS 1.2 or 1.3 from Windows. Nothing is answered before it.
3. First time: a 6-digit code on both screens. It covers the certificate and a number from each side, and the asking side
   seals its number first, so somebody in between matches once in a million tries. 5 questions per 10 minutes, none while
   somebody is connected. You press Allow on the controlled PC.
4. Later: that PC's 256-bit key (here only its hash is kept), over a line to exactly the certificate it knew.

## What it may do (`Rights`, set on the controlled PC, checked at every request)

| Right | Choices | Starts as |
|---|---|---|
| Mouse and keyboard | on, off | on |
| Paste into this PC / copy from this PC | on, off, each | on |
| Files | none, downloads folder only, all | downloads folder |
| Behind this PC | nothing; SSH/Telnet/FTP on private addresses; any | nothing |
| Transfers with the screen closed | on, off | on |
| Other screens than the main one | on, off | off |

**Mouse and keyboard is the big one.** Whoever has it can open any file and program you can, whatever the other rows say.
The other rows are real limits only for a PC without it.

**Files: all is nearly the same.** It can write to your Startup folder and to VeraXfer's own list of allowed PCs, so it can get
control the next time. The list in the app says so. Use "downloads folder" for a PC you don't trust with everything.

Always: the bar with Stop. Stop ends the session and transfers, and keeps that PC out until you press "Let back in" on the
controlled PC, also after a restart. The controlled PC decides this alone (`Devices.Stop`). Never reached
from outside: the PC's own loopback and own addresses, link-local and multicast.

The bar also says when a router or terminal session runs through this PC. Turning Mouse and keyboard off ends those sessions.
ssh.exe started for a session uses none of this PC's own SSH keys, agent or config: only a password typed for that session.
FTP through this PC opens a data port only when the server announces it (PASV/EPSV), once, for 15 seconds. Over FTPS
those replies are encrypted, so there any port from 1024 on that server stays open while you are signed in.

## Files

Written only to `.vx-….part`; put in place only after the controlled PC has hashed what is on its disk and it equals the
SHA-256 the sender gave. Never written through a link; with "downloads folder", not read through one either.

## Answers to the review of 2026-12-16

| Finding | Answer |
|---|---|
| Listens on all interfaces | One network by default; addresses from the internet get no answer. Over IPv6 that means ULA, link-local, or one of this PC's own prefixes; "Who is here?" follows the same rule |
| Broad file access | None / downloads folder / all; starts as downloads folder |
| Tunnel to any destination | Off / private addresses with SSH, Telnet, FTP / any. Names are resolved once, then that address is used |
| Transfers without a screen session | Its own right. The bar says "is transferring files" |
| Publication relies on the sender's check | The controlled PC now checks the hash itself and refuses otherwise |
| Negative content length | Was refused already (digits only, with a test). Now also said outright, with more tests |
| Clipboard permissions | Paste in and copy out are separate |

## Known and accepted for now

- Somebody on the same network can fill the 48 connection places, or use up the 5 questions, and so keep you out. Not in.
- The PC's name and that remote control is on are visible on its network while it is on.
- Programs running as the same Windows user can read what VeraXfer can (DPAPI protects against other users, not those).
- "Any address and port" and Telnet/FTP are as risky as they sound; the last two aren't encrypted beyond the PC.
- xterm.js 6.0.0 and its fit add-on 0.11.0 are copied into `src/Veraxfer.Remote/vendor`, declared in
  `security/vendored.cdx.json` for the SBOM and the scan (a test compares the hashes). The terminal needs `style-src 'unsafe-inline'` on the local page.

## For the independent test, start here

`Secure.cs` (pairing, certificates), `Web.cs` (`ReadAsync`, a parser of our own), `Host.ServeAsync` (order of the checks),
`Files.Place`/`NoLinks` (races between check and use), `Reach.FindAsync`, `Desk.ServeAsync` and `ProxyAsync` (other programs
and websites on the controlling PC), `WindowsTerminals.cs` (command line for ssh.exe).
