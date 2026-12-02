# Privacy

VeraXfer runs on your PC. It has no accounts, no analytics and no telemetry. It sends nothing about you to its author.

Last updated: 1 December 2026.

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

The browser extension passes a site's cookies only to the VeraXfer app on your PC, over a local connection, for the download you started. They are not stored.

## Diagnostic reports

Time Machine can save a diagnostic report on your PC. Link tokens, your user folder, private IP addresses, e-mail addresses and token-like strings are replaced before it is written. Nothing is sent: you choose whether to share it.

## Questions

Open an issue at https://github.com/adeeb111/VeraXfer/issues.
