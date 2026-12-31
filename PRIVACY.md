# Privacy

VeraXfer runs on your PC. It has no accounts, no analytics and no telemetry. It sends nothing about you to its author.
Some parts, all off until you set them up, send what you give them to a company you chose. They are listed below.

The website veraxfer.com is separate from the app. It counts its visits with Cloudflare Web Analytics, without cookies: which page, from which country, and which site led there.

Last updated: 31 December 2026.

## What stays on your PC

Everything VeraXfer keeps is in `%LOCALAPPDATA%\VeraXfer`, apart from one file named at the end of this section, and never
leaves your PC on its own. Uninstalling VeraXfer leaves this folder in place: delete it to remove everything.

| File | What it holds | How to remove it |
|---|---|---|
| `history.json` | Finished transfers: file name, where it came from (with passwords and link tokens removed), where it went, size, SHA-256, result | History › Delete, or Clear History |
| `queue.json` | Transfers waiting or paused | Remove them from the list |
| `settings.json` | Your settings, servers and recipes (no passwords) | Delete the file |
| `secrets.bin` | Passwords, only those you ticked Remember for, encrypted by Windows for your user account. Also keys for Ask's models, the Telegram bot's token and a GitHub token, if you ticked or chose to remember them | Servers › Forget password; for the others, where you typed them |
| `known_hosts.json` | The SSH server keys you approved | Delete the file |
| `signing.key` | The key that signs your File Passports, encrypted by Windows | Delete the file (old passports stay checkable) |
| `flows.json`, `flows\` | Your flows, and what their last runs did | Delete the flow; delete the folder |
| `backups\` | Configuration backups of your devices | Delete the copies |
| `runs\` | What your scripts printed, per device | Delete the folder |
| `edit\`, `terminal\`, `dropped\` | Copies of server files you are editing, files you made in Terminal, files on their way to another PC | Edited and dropped copies are cleaned up; delete the rest |
| `browser\` | Sign-ins, cookies and cached pages of VeraXfer's own browser window | Sign out, in that window |
| `ask-webview\` | What you told Ask to remember, its settings, and its page's cache | In Ask's Memory, or delete the folder |
| `ask-page\` | Ask's own files. Nothing about you | Delete the folder |
| `ask.log` | What Ask's window did, never what you typed | Delete the file |
| `appdoor-*` | AI apps: what you allow them, and a record of each call | Delete the files |
| `remote-*` | Remote control: see below | Delete the files |
| `crash.log` | Errors, if VeraXfer ever crashes | Delete the file |
| `uploads\*.json` | For big uploads not yet finished: which pieces already reached the server, so a retry sends only the rest | Removed when the upload finishes; ones untouched for 30 days are removed at start |

One file is outside that folder: `%LOCALAPPDATA%\AppDoor\device`, a random name for this PC, made when AI apps are turned on and
shared by apps that use AppDoor. It says nothing about you or the PC.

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
| A flow uses GitHub | api.github.com, uploads.github.com | The repository and files you named, with your GitHub token if you gave one |
| A flow checks what people get | The public addresses in the flow | An ordinary download. Again after 5 minutes, 1 hour and 24 hours if you ticked that |
| You open a website in VeraXfer's window | That website | What any browser sends. The window is Microsoft Edge WebView2, which is part of Windows and follows Microsoft's own terms |
| You use a cloud model in Ask | Anthropic, OpenAI, Google or OpenRouter, whichever you added | See Ask, below |
| You use Ask from your phone | api.telegram.org | See Ask, below |
| You use Microsoft Store / winget | Microsoft, through Windows' own winget | The package you asked for |

## Ask

Ask runs on your PC and sends nothing, unless you add one of these:

- **A cloud model.** Your question, and what Ask adds so the model can answer it, go to that provider, with your key. That can
  include names of your files and servers. The provider's own privacy terms apply. A model on this PC (Ollama, LM Studio) sends nothing out.
- **Your phone.** You make a Telegram bot. What you write to it and Ask's answers pass through Telegram's servers. Only the
  phone you paired gets answers, while Ask's window is open.
- **Your other apps.** Ask starts the programs you choose and talks to them on this PC. What they send is up to them.

## AI apps on this PC

Off until you turn it on in Settings. An AI app you connect can then see your transfers, servers and history (never
passwords). That app may send what it reads to its own provider: VeraXfer can't see or control that.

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
