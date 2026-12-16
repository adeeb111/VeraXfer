# Privacy

VeraXfer runs on your PC. It has no accounts, no analytics and no telemetry. It sends nothing about you to its author.

Last updated: 2 December 2026.

## What stays on your PC

Everything VeraXfer keeps is in `%LOCALAPPDATA%\VeraXfer` and never leaves your PC on its own:

| File | What it holds | How to remove it |
|---|---|---|
| `history.json` | Finished transfers: file name, where it came from (with passwords and link tokens removed), where it went, size, SHA-256, result | History › Delete, or Clear History |
| `queue.json` | Transfers waiting or paused | Remove them from the list |
| `settings.json` | Your settings, servers and recipes (no passwords) | Delete the file |
| `secrets.bin` | Passwords, only those you ticked Remember for, encrypted by Windows for your user account | Destinations › Forget password |
| `known_hosts.json` | The SSH server keys you approved | Delete the file |
| `signing.key` | The key that signs your File Passports, encrypted by Windows | Delete the file (old passports stay checkable) |
| `crash.log` | Errors, if VeraXfer ever crashes | Delete the file |
| `uploads\*.json` | For big uploads not yet finished: which pieces already reached the server, so a retry sends only the rest | Removed when the upload finishes; ones untouched for 30 days are removed at start |

An unfinished upload leaves a hidden `.vx-….part` file on the server until it finishes. Explorer offers to remove ones
older than a day (right-click in that folder).

An unfinished download keeps a `.part` file and a `.vxstate` file (which holds the download's address) next to it, so it can resume. Removing the download from the list deletes both.

## Copied links

While VeraXfer runs, it looks at text you copy to see whether it is a download link, so it can offer to download it. The text is checked on your PC only and is never stored or sent. Turn it off in Settings › Offer to download links I copy.

## What is sent, and only when

| When | Sent to | What |
|---|---|---|
| You download or upload | The address or server you chose | What any download or upload needs |
| You press Start in Check online | hashlookup.circl.lu | The file's SHA-256, never the file |
| | MalwareBazaar, VirusTotal | The SHA-256 with your own key, only if you added one |
| | NVD (nist.gov) | The product name and version |
| You click Check for update | api.github.com, api.osv.dev | The project name and release tag |
| | The site you downloaded from | A request for the same address, to see if the file changed |
| The release watcher (off unless you turn it on) | Same as Check for update | Same, every few days |
| You use Microsoft Store / winget | Microsoft, through Windows' own winget | The package you asked for |

## Browser extension

The extension reads nothing on the pages you visit. It sees a download when the browser starts one, and passes
its address to the VeraXfer app on your PC.

Cookies are sent only for sites you allowed, one at a time, with **Allow sign-in for this site** in the extension.
Your browser asks you first. They go only to VeraXfer on your PC, for the download you started, and are not stored.
You can take the permission back from the same button.

The "download all links" bookmark copies the page's links to your clipboard, then opens VeraXfer. Nothing else is read.

## Polite network mode

When it is on, VeraXfer reads Windows' traffic counters for your network adapters once a second to see how much other
programs are using. Only totals are read, on your PC; nothing is stored or sent.

## Lab server

Off until you press Start. While it runs, devices on your network can fetch the files you added, and nothing else,
over TFTP or HTTP. It listens on the one adapter you choose and stops by itself (after 8 hours at most) or when you
close its window. It accepts no uploads. The list of fetches (address, file, bytes) is shown in the window and not saved.

## Remote control

Off every time VeraXfer opens, until you turn it on for a limited time. It goes straight between your own PCs, encrypted;
there is no account and no server of ours. Another PC gets in only after you compare a code and allow it on this PC, and
you choose what it may use: mouse and keyboard, clipboard each way, files, and routers behind this PC. A bar stays on
screen while it is connected. While it is on, this PC tells others on the same network its name when they look for PCs.

Kept on your PC: the PCs you allowed (name, what they may use, when last seen; only a hash of their key), and, encrypted
for your Windows account, the PCs and routers you open from here. Router passwords typed in a terminal are not kept.
Files you drop on the window are copied once into VeraXfer's folder and deleted when they have been sent.

## Diagnostic reports

Time Machine can save a diagnostic report on your PC. Link tokens, your user folder, private IP addresses, e-mail addresses and token-like strings are replaced before it is written. Nothing is sent: you choose whether to share it.

## Questions

Open an issue at https://github.com/adeeb111/VeraXfer/issues.
