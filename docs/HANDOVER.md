# Handover, 2026-12-20

For the coding session that takes over. Rules are in [CLAUDE.md](../CLAUDE.md).

## Where things stand

`v0.2.1-dev` holds everything: 0.2.1 plus **Web Capture** and **Remote control**, combined. `web-capture` and
`remote-control` are merged and can be deleted once the owner agrees. `main` is untouched. Nothing was released.
Built with .NET 10 since 2026-12-20 (`dotnet-10` is merged too). The owner's PC has 0.2.1 installed from the full CI's setup file.

**Owner's decision needed before release:** an independent security test of remote control. The review asks to freeze new
features until then; so do that first.

## What was added

```
VeraXfer.exe (App) ── JobManager: the one transfer engine
   │  stdin/stdout, JSON lines (RemoteLink)
   ├─ VeraXfer.exe --remote --list   this PC is controlled:  Host, Rights, Files, Reach, Terminals
   └─ VeraXfer.exe --remote --desk   controls other PCs:     Desk (page on 127.0.0.1) ─ TLS ─► Host on the other PC
                                     ▲ HTTP /pc/<id>/fs/…   RemotePcTarget: a PC as a server type
                                     ▲ HTTP CONNECT         SFTP, SCP, FTP to routers behind a PC
```

| Where | What |
|---|---|
| `src/Veraxfer.Remote` | Runs in its own process (VeraXfer.exe --remote). No reference to the engine, so it can't reach saved passwords |
| `…/Secure.cs` | Certificates, pairing code, TLS, DPAPI |
| `…/Host.cs`, `Rights.cs`, `Files.cs` | The controlled PC: sessions, what is allowed, file requests |
| `…/Desk.cs`, `web/` | The window. The page only says what you want; `RemoteTransfers` does it |
| `…/Terminals.cs`, `WindowsTerminals.cs` | Telnet, ssh.exe in a ConPTY, serial port |
| `…/Frames.cs`, `Jpeg.cs`, `Windows.cs` | Picture, input |
| `src/Veraxfer.Engine/Remote` | `RemoteLink`, `RemoteGateway`, `RemotePcTarget`, `RemoteTransfers` |
| `src/Veraxfer.App/RemoteView.cs` | The Remote section, the question, the rights dialog, the bar |
| `src/Veraxfer.Engine/Web`, `VeraXfer web` | Web Capture. No screen in the app yet |

Security: [docs/security/REMOTE-CONTROL.md](security/REMOTE-CONTROL.md) (boundaries, review answers, known gaps).

## Proven, and not

| Proven automatically | Not proven |
|---|---|
| Pairing, a certificate swap and somebody in between (real TLS, also on Windows) | **Two real PCs, real firewall prompt** |
| The app opens, shows every section and closes (every push); a 60 MB download by hand | 150% scaling; sleep and wake; the hand-off from Firefox |
| Every right on its own, changed during a session | The Remote page and its dialogs open and fit at 100% and 125%; nobody has used them with a second PC |
| 80 MB pause and resume through the real `JobManager`; folders both ways | Multi-gigabyte files over a real network |
| VeraXfer's SFTP and SCP through a PC to a real SSH server (Linux CI) | FTP through a PC; a real SR OS router; SFTP absent on a router |
| ConPTY, screen grab, DPAPI on a Windows runner | ssh.exe in the ConPTY; the console cable; mouse and keyboard on a desktop |

Found on 2026-12-20 by starting the app for the first time since the redesign: it crashed at start, and no test noticed
because none opened it on a push. `quick-check` now does. Windows that size themselves go through `Ui.SizeTo`, text boxes
are `TextField`: plain pixels and plain `TextBox` cut text off at 125%.

One lesson worth keeping: repeated CI runs showed downloads losing their last bytes now and then (the hash check refused
them, nothing damaged was kept). Cause: closing a socket with something unread. `Wire.LeaveAsync` and `Wire.JoinAsync`
are the only places that end a connection; keep it so. `The_last_bytes_always_arrive` guards it.

## Try it on two PCs (owner, about 20 minutes)

1. PC B: Remote › choose the network › Turn on. Note whether Windows Firewall asks, and whether it needs an administrator.
2. PC A: Control other PCs › Add a PC. **The codes must be the same.** Allow on B with the usual ticks.
3. Type, paste both ways, Task Manager, lock B and unlock it there.
4. Send a file over 5 GB. Pause, resume. Close the window: it goes on. Press Stop on B: it ends and stays ended.
5. Explorer on A: B's downloads folder opens, anything above it is refused.
6. B: What it may use › Routers. From A open a router by SSH, send a file to `cf3:/`, then a console cable.
7. Close VeraXfer on B: A is cut off, and Task Manager on B shows no second `VeraXfer.exe`.

## Next, in this order

1. The two-PC run above; fix what it shows.
2. Independent security test, starting at the list at the end of REMOTE-CONTROL.md.
3. Then release, all together, once the full CI is green on that commit (it runs on `main`, pull requests and on demand).

Parked by the owner: Web Capture screen, Mac/Linux package of the command line. Missing on purpose: control between different
networks without a VPN (needs a small server), phone, sound, second monitor, lock screen, starting by itself after a reboot.

## How to work on it

```
dotnet build Veraxfer.sln -c Release
dotnet test tests/Veraxfer.Tests --filter FullyQualifiedName~RemoteControlTests
python3 tools/ci_checks.py
```

`quick-check` runs on every pushed branch except `main`: Linux (build, all tests, an SSH server of its own) and Windows
(the app opens, remote control and Web Capture tests). The SFTP-through-a-PC test needs `VX_VIA_*`; see `quick.yml`.

The owner wants: plain words, no sugar-coating, short text on screen, the restrained palette, fixes at the cause, and to be
asked before a release or a package is made.
