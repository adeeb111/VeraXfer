"""Build docs/VeraXfer-Theory-of-Everything.pdf: how every part of VeraXfer works, one idea per slide.

The slides live here (VeraXfer's site has no slide deck). Fonts come from site/fonts, colours from the site's palette.
Printed at 1280 x 720 with Chromium.   python3 tools/toe/build_pdf.py
For the next release: change VERSION, rewrite the "New in" slides, run it again."""
import asyncio
from pathlib import Path
from playwright.async_api import async_playwright

ROOT = Path(__file__).resolve().parents[2]
OUT = ROOT / "docs" / "VeraXfer-Theory-of-Everything.pdf"
FONTS = (ROOT / "site" / "fonts").as_uri()
VERSION = "0.2.1"

# Line icons, 24 x 24, drawn with the current text colour.
ICONS = {
    "down": '<path d="M12 4v12m0 0-5-5m5 5 5-5M5 20h14"/>',
    "check": '<path d="M5 12.5 10 17l9-10"/>',
    "send": '<path d="M12 20V8m0 0-5 5m5-5 5 5M5 4h14"/>',
    "shield": '<path d="M12 3 5 6v6c0 4 3 7 7 9 4-2 7-5 7-9V6z"/><path d="m9 12 2 2 4-4"/>',
    "lock": '<rect x="5" y="11" width="14" height="9" rx="2"/><path d="M8 11V8a4 4 0 0 1 8 0v3"/>',
    "user": '<circle cx="12" cy="8" r="4"/><path d="M4 20c1.5-4 4.5-6 8-6s6.5 2 8 6"/>',
    "eye": '<path d="M2 12s4-7 10-7 10 7 10 7-4 7-10 7S2 12 2 12z"/><circle cx="12" cy="12" r="3"/><path d="M4 20 20 4"/>',
    "box": '<path d="M4 8 12 4l8 4v8l-8 4-8-4z"/><path d="m4 8 8 4 8-4M12 12v8"/>',
    "code": '<path d="m8 8-4 4 4 4m8-8 4 4-4 4"/>',
    "link": '<path d="M10 14a4 4 0 0 0 6 0l3-3a4 4 0 0 0-6-6l-1 1"/><path d="M14 10a4 4 0 0 0-6 0l-3 3a4 4 0 0 0 6 6l1-1"/>',
    "server": '<rect x="4" y="4" width="16" height="7" rx="1.5"/><rect x="4" y="13" width="16" height="7" rx="1.5"/><path d="M8 7.5h.01M8 16.5h.01"/>',
    "folder": '<path d="M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z"/>',
    "undo": '<path d="M9 14 4 9l5-5"/><path d="M4 9h10a6 6 0 0 1 0 12h-3"/>',
    "clock": '<circle cx="12" cy="12" r="8"/><path d="M12 8v4l3 2"/>',
    "layers": '<path d="m12 3 9 5-9 5-9-5z"/><path d="m3 13 9 5 9-5"/>',
    "globe": '<circle cx="12" cy="12" r="9"/><path d="M3 12h18M12 3c3 3 3 15 0 18M12 3c-3 3-3 15 0 18"/>',
    "term": '<rect x="3" y="4" width="18" height="16" rx="2"/><path d="m7 9 3 3-3 3m5 1h5"/>',
    "key": '<circle cx="8" cy="15" r="4"/><path d="m11 12 8-8m-3 3 2 2"/>',
    "pulse": '<path d="M3 12h4l2-6 4 12 2-6h6"/>',
    "flag": '<path d="M5 21V4m0 0h11l-2 4 2 4H5"/>',
}


def icon(name, cls="ic"):
    return (f'<span class="{cls}"><svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.75" '
            f'stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">{ICONS[name]}</svg></span>')


def slide(kicker, title, body, cls=""):
    head = (f'<div class="kicker">{kicker}</div>' if kicker else "") + (f"<h2>{title}</h2>" if title else "")
    return (f'<section class="slide {cls}"><div class="in">{head}<div class="body">{body}</div>'
            '<div class="foot"><span><b>VeraXfer</b> · Theory of Everything</span><span class="n"></span></div>'
            '</div></section>')


def cards(cols, items):
    """items: (tone, icon or "", heading, text); tone "a" = the accent card, "" = plain."""
    out = []
    for tone, ic, h, p in items:
        out.append(f'<div class="card {tone}">{icon(ic) if ic else ""}<h3>{h}</h3><p>{p}</p></div>')
    return f'<div class="grid g{cols}">' + "".join(out) + "</div>"


def steps(items, note=""):
    """A row of numbered stops joined by a line."""
    stops = "".join(f'<div class="stop"><div class="c">{i}</div><b>{h}</b><span>{p}</span></div>'
                    for i, (h, p) in enumerate(items, 1))
    return f'<div class="path">{stops}</div>' + (f'<p class="note">{note}</p>' if note else "")


def table(head, rows):
    th = "".join(f"<th>{h}</th>" for h in head)
    tr = "".join("<tr>" + "".join(f"<td>{c}</td>" for c in r) + "</tr>" for r in rows)
    return f"<table><thead><tr>{th}</tr></thead><tbody>{tr}</tbody></table>"


ARCH = """
<svg class="arch" viewBox="0 0 1120 380" role="img" aria-label="Three front ends share one engine, which talks to servers and devices">
 <defs><marker id="ar" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="7" markerHeight="7" orient="auto-start-reverse"><path d="M0 0 10 5 0 10z" fill="#8A97AD"/></marker></defs>
 <g font-size="17" fill="#0F172A">
  <rect x="10" y="20" width="230" height="78" rx="12" fill="#fff" stroke="#D5DAE6"/><text x="30" y="52" font-weight="700">VeraXfer app</text><text x="30" y="78" fill="#5B6B82" font-size="15">WinForms window, tray</text>
  <rect x="10" y="150" width="230" height="78" rx="12" fill="#fff" stroke="#D5DAE6"/><text x="30" y="182" font-weight="700">VeraXfer commands</text><text x="30" y="208" fill="#5B6B82" font-size="15">scripts, exit codes 0-8</text>
  <rect x="10" y="280" width="230" height="78" rx="12" fill="#fff" stroke="#D5DAE6"/><text x="30" y="312" font-weight="700">Browser extension</text><text x="30" y="338" fill="#5B6B82" font-size="15">via the native host</text>
  <rect x="320" y="20" width="470" height="338" rx="14" fill="#EEEEFF" stroke="#5B5BF7" stroke-width="2"/>
  <text x="344" y="56" font-weight="700" font-size="19">Engine</text><text x="430" y="56" fill="#5B6B82" font-size="15">one library, no UI, fully tested</text>
  <g font-size="16">
   <rect x="344" y="78" width="200" height="56" rx="10" fill="#fff" stroke="#D5DAE6"/><text x="362" y="112" font-weight="600">Download</text>
   <rect x="566" y="78" width="200" height="56" rx="10" fill="#fff" stroke="#D5DAE6"/><text x="584" y="112" font-weight="600">Verify</text>
   <rect x="344" y="148" width="200" height="56" rx="10" fill="#fff" stroke="#D5DAE6"/><text x="362" y="182" font-weight="600">Delivery + Deploy</text>
   <rect x="566" y="148" width="200" height="56" rx="10" fill="#fff" stroke="#D5DAE6"/><text x="584" y="182" font-weight="600">Jobs (queue)</text>
   <rect x="344" y="218" width="200" height="56" rx="10" fill="#fff" stroke="#D5DAE6"/><text x="362" y="252" font-weight="600">Store (files, secrets)</text>
   <rect x="566" y="218" width="200" height="56" rx="10" fill="#fff" stroke="#D5DAE6"/><text x="584" y="252" font-weight="600">Lab server</text>
   <rect x="344" y="288" width="422" height="48" rx="10" fill="#fff" stroke="#D5DAE6"/><text x="362" y="318" font-weight="600">Links</text><text x="420" y="318" fill="#5B6B82" font-size="15">each connection bound to an adapter you allow</text>
  </g>
  <rect x="870" y="20" width="240" height="160" rx="12" fill="#fff" stroke="#D5DAE6"/><text x="890" y="52" font-weight="700">Internet</text>
  <text x="890" y="80" fill="#5B6B82" font-size="15">HTTP/HTTPS, mirrors,</text><text x="890" y="102" fill="#5B6B82" font-size="15">Metalink, GitHub releases,</text><text x="890" y="124" fill="#5B6B82" font-size="15">cloud share links</text>
  <rect x="870" y="198" width="240" height="160" rx="12" fill="#fff" stroke="#D5DAE6"/><text x="890" y="230" font-weight="700">Your servers + devices</text>
  <text x="890" y="258" fill="#5B6B82" font-size="15">SFTP, SCP, FTP/FTPS,</text><text x="890" y="280" fill="#5B6B82" font-size="15">shares, WebDAV, S3;</text><text x="890" y="302" fill="#5B6B82" font-size="15">routers over SSH</text>
 </g>
 <g fill="none" stroke="#8A97AD" stroke-width="1.6">
  <path d="M240 59H318" marker-end="url(#ar)"/><path d="M240 189H318" marker-end="url(#ar)"/><path d="M240 319H318" marker-end="url(#ar)"/>
  <path d="M792 100H868" marker-end="url(#ar)" marker-start="url(#ar)"/><path d="M792 278H868" marker-end="url(#ar)" marker-start="url(#ar)"/>
 </g>
</svg>"""

PUBLISH = """
<svg class="flow" viewBox="0 0 1120 210" role="img" aria-label="A file only takes the real name after it was checked on the server">
 <defs><marker id="ap" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="7" markerHeight="7" orient="auto"><path d="M0 0 10 5 0 10z" fill="#8A97AD"/></marker></defs>
 <g font-size="17" fill="#0F172A">
  <rect x="10" y="40" width="190" height="96" rx="12" fill="#fff" stroke="#D5DAE6"/><text x="30" y="76" font-weight="700">Send</text><text x="30" y="102" fill="#5B6B82" font-size="15">to a staged name,</text><text x="30" y="122" fill="#5B6B82" font-size="15">never the real one</text>
  <rect x="236" y="40" width="190" height="96" rx="12" fill="#fff" stroke="#D5DAE6"/><text x="256" y="76" font-weight="700">Check there</text><text x="256" y="102" fill="#5B6B82" font-size="15">SHA-256 read back</text><text x="256" y="122" fill="#5B6B82" font-size="15">on the server</text>
  <rect x="462" y="40" width="190" height="96" rx="12" fill="#fff" stroke="#D5DAE6"/><text x="482" y="76" font-weight="700">Old copy aside</text><text x="482" y="102" fill="#5B6B82" font-size="15">kept, not deleted,</text><text x="482" y="122" fill="#5B6B82" font-size="15">across retries</text>
  <rect x="688" y="40" width="190" height="96" rx="12" fill="#EEEEFF" stroke="#5B5BF7" stroke-width="2"/><text x="708" y="76" font-weight="700">Swap in</text><text x="708" y="102" fill="#5B6B82" font-size="15">the real name, checked</text><text x="708" y="122" fill="#5B6B82" font-size="15">that it landed</text>
  <rect x="914" y="40" width="196" height="96" rx="12" fill="#fff" stroke="#D5DAE6"/><text x="934" y="76" font-weight="700">After-command</text><text x="934" y="102" fill="#5B6B82" font-size="15">only now, and it can</text><text x="934" y="122" fill="#5B6B82" font-size="15">never fail the delivery</text>
  <text x="248" y="186" fill="#5B6B82" font-size="15">Mismatch: the staged file is removed and the real file was never touched.</text>
 </g>
 <g fill="none" stroke="#8A97AD" stroke-width="1.6"><path d="M200 88H234" marker-end="url(#ap)"/><path d="M426 88H460" marker-end="url(#ap)"/><path d="M652 88H686" marker-end="url(#ap)"/><path d="M878 88H912" marker-end="url(#ap)"/><path d="M331 136V166" stroke-dasharray="4 4"/></g>
</svg>"""

DEPLOY = """
<div class="strip">
 <div><b>Check file</b><span>SHA-256, signature</span></div>
 <div><b>Check device</b><span>reach, space, a command</span></div>
 <div><b>Back up</b><span>config, pinned 30 days</span></div>
 <div class="on"><b>Deliver</b><span>staged, verified there</span></div>
 <div><b>Install</b><span>your command</span></div>
 <div><b>Test</b><span>must exit 0</span></div>
</div>"""

SLIDES = [
    # 1 cover
    f"""<section class="slide hero"><div class="in">
      <div class="kicker">The Theory of Everything · version {VERSION}</div>
      <div class="body cover">
       <div><div class="h1">VeraXfer</div>
        <p class="lead">Get a file. Prove it's the right one. Put it where it goes.</p>
        <p class="sub">A download, delivery and deployment manager for Windows 10 and 11.<br>No admin rights. No telemetry. Free and open source.</p></div>
       <div class="mock">
        <div class="mrow"><span class="mname">junos-srx-24.4R1.tgz</span><span class="mtag ok">Verified</span></div>
        <div class="bar"><i style="width:100%"></i></div>
        <div class="mrow small"><span>2 links · 16 connections</span><span>SHA-256 matches vendor</span></div>
        <div class="sep"></div>
        <div class="mrow"><span class="mname">→ lab-srx · 6 devices</span><span class="mtag">4 / 6</span></div>
        <div class="bar"><i style="width:66%"></i></div>
        <div class="mrow small"><span>Canary passed</span><span>Next wave running</span></div>
       </div>
      </div>
      <div class="foot"><span><b>VeraXfer</b> · Theory of Everything</span><span class="n"></span></div></div></section>""",

    slide("The idea in one breath", "Four jobs, one app.",
          steps([("Get", "fast, over every link you allow, with resume"),
                 ("Check", "SHA-256, signature, the source"),
                 ("Deliver", "to servers and devices, checked at the other end"),
                 ("Prove", "a signed receipt anyone can check")],
                "Most tools stop at the first step. A network engineer's day doesn't: the image still has to reach the router, intact.")),

    slide("Five promises", "The rules every part follows.",
          cards(3, [("a", "user", "No admin rights", "Per-user install. Everything runs as you."),
                    ("", "eye", "No telemetry", "No account, no cloud. Online checks run only when you click Start."),
                    ("", "lock", "Passwords stay with you", "Saved only when you tick Remember, sealed by Windows (DPAPI)."),
                    ("", "undo", "Nothing silently deleted", "Replaced and removed files are moved aside, not erased."),
                    ("", "check", "Nothing named until checked", "A file takes its real name only after it was verified."),
                    ("", "code", "Open source", "GPL-3.0. Every rule here has a test in the repo.")])),

    slide("The big picture", "Three front ends. One engine.",
          ARCH + '<p class="note">The engine has no window code, so the window, its commands and the tests all run the same paths.</p>'),

    slide("Get · the life of a download", "From link to file, nothing guessed.",
          steps([("Ask", "Does the server send ranges and a strong version tag?"),
                 ("Plan", "Split into pieces; each piece leased to one worker."),
                 ("Fetch", "Workers spread over your links, up to 8 each."),
                 ("Save", "Data flushed to disk before every checkpoint."),
                 ("Name", "Verified first, then the real file name.")],
                "No ranges or no reliable tag: VeraXfer says a pause will start again, instead of pretending it can resume.")),

    slide("Get · many links, one file", "Use every connection you allow.",
          cards(3, [("a", "link", "Links", "Wi-Fi, Ethernet, a phone: each connection is bound to an adapter you allowed."),
                    ("", "layers", "Mirrors", "Several addresses for one file; a slow or broken one is dropped, not trusted."),
                    ("", "pulse", "Speed limits", "Per link and overall; the wait for a limit never counts as a stall."),
                    ("", "clock", "Polite mode", "Makes room while other apps use the network."),
                    ("", "flag", "Live view", "Pieces, disk filling, speed against your link and what limits it."),
                    ("", "down", "Sources", "Metalink, GitHub releases, Drive, Dropbox, OneDrive, winget packages.")])),

    slide("Get · resume you can trust", "A resumed file is the same file.",
          table(["Rule", "Why"], [
              ["Strong validator only", "If the server's version tag changed, the old pieces are thrown away, not stitched in."],
              ["Address key without signing parameters", "A refreshed, re-signed link still finds its checkpoint."],
              ["https never drops to http", "A redirect to plain http is refused."],
              ["One .part per address", "Two downloads can't write the same unfinished file."],
              ["Expired link?", "Refresh the address on a paused download; progress is kept."]])),

    slide("Check", "Right file, right sender.",
          cards(2, [("a", "shield", "SHA-256 on every file", "From you, a recipe, or the <code>file.sha256</code> next to it. Only those can unlock an after-command."),
                    ("", "key", "Code signature", "Who signed a program, and whether it's the same signer as last time."),
                    ("", "globe", "Online checks, on request", "Hash lookups and known vulnerabilities from sources you pick; never blocks or deletes."),
                    ("", "flag", "Mark of the Web", "Set on downloads like a browser would; the result is reported as it really is.")])),

    slide("Deliver · where files go", "Seven ways out, one safety rule.",
          table(["Destination", "How the old file is protected"], [
              ["SFTP, SCP", "Staged name, checked, then renamed; big files over several connections."],
              ["FTP, FTPS", "One operation at a time per connection; the rename is checked to have landed."],
              ["Network share, folder", "Never writes through a link; data flushed to disk before the swap."],
              ["WebDAV (https)", "The old copy is moved aside before the new one takes its name."],
              ["S3-compatible", "Multipart upload with checksums; an unused upload is cancelled."]])),

    slide("Deliver · the safe publish", "The real name is the last thing to change.",
          PUBLISH + '<p class="note">Retries and resumes keep the <b>original</b> backup, so a second attempt can never back up a half-sent file.</p>'),

    slide("Deliver · to many", "A fleet, not one server at a time.",
          cards(3, [("a", "server", "Device groups", "Import from containerlab or CSV. Send to the group, a few at once."),
                    ("", "flag", "Try first", "The first devices go alone; the rest wait for them to pass."),
                    ("", "layers", "Changed blocks", "An updated file sends only the 4 MB blocks that differ, then checks the whole file."),
                    ("", "term", "Check on the device", "Its own command: Junos, IOS, <code>sha256sum</code>."),
                    ("", "pulse", "Pause and retry", "Only the missing pieces are sent again."),
                    ("", "check", "One report", "Every device, every result, in one place.")])),

    slide("New in 0.2.1 · Deployment Studio", "One image to a group of devices, as one workflow.",
          DEPLOY + cards(3, [("a", "flag", "Canary first", "One device (or more) goes first. You're asked before the rest."),
                             ("", "undo", "Rollback is a button", "Per device, only when you choose it. Never on its own."),
                             ("", "shield", "Signed report", "What ran where, the SHA-256, the result, signed on this PC.")])
          + '<p class="note">Rehearse shows every command, filled in for every device, before anything is sent.</p>'),

    slide("Devices", "Know your fleet before you touch it.",
          cards(2, [("", "check", "Check devices", "Which ones already have the file: same SHA-256, different, or missing. Read-only."),
                    ("", "clock", "Config backups", "On a schedule, kept only when changed; compare any two copies."),
                    ("", "term", "Run script", "On each device, or a program on this PC per device. Preview, first device alone, time limits."),
                    ("a", "server", "Lab server", "TFTP or HTTP, read-only, chosen files only, your own subnet; stops by itself.")])),

    slide("Explorer", "A file manager for your servers.",
          cards(3, [("a", "folder", "Tabs", "Several servers side by side; switch while one is still loading."),
                    ("", "layers", "Sync with preview", "See every change first; removed files are moved aside."),
                    ("", "code", "Edit in place", "Open a server file in your editor; saving sends it back."),
                    ("", "term", "SSH terminal", "Opens Windows Terminal; titles can't run commands."),
                    ("", "user", "Imports", "Sites from FileZilla, WinSCP and PuTTY. Never their passwords."),
                    ("", "globe", "Proxies", "SOCKS5 or HTTP for SFTP and FTP; FTP active mode.")])),

    slide("Coming next · Remote control", "Your other PCs, and what is behind them.",
          cards(3, [("a", "user", "See, type, paste", "Several of your PCs in one window. Straight between them, encrypted, no account."),
                    ("", "lock", "Off until you turn it on", "For 30 minutes, 2 or 8 hours, on one network. Always off when VeraXfer opens."),
                    ("", "key", "Same code on both screens", "The first time you compare six digits and press Allow on the PC being controlled."),
                    ("", "shield", "You choose its rights", "Mouse, paste, files, routers: each on its own, changed any time. A bar with Stop stays on screen."),
                    ("", "layers", "One transfer engine", "A PC is a server like any other: queue, resume, SHA-256, backups."),
                    ("", "server", "Routers behind a PC", "SSH, Telnet or console cable; files with SFTP, SCP or FTP through that PC.")])
          + '<p class="note">Not yet through an independent security test, nor released.</p>'),

    slide("Coming next · Web Capture", "A website in one file.",
          steps([("Fetch", "a page or a whole site you own or may copy"),
                 ("Check", "every address, also after a redirect"),
                 ("Pack", "one .brickweb file, each part with its SHA-256"),
                 ("Open", "offline, in PDFBrick")],
                "Command line so far: <code>VeraXfer web get &lt;url&gt; --out site.brickweb</code>. Stopped halfway? The same command goes on where it was.")),

    slide("Prove", "Show someone the file is the one you sent.",
          cards(3, [("a", "shield", "Signed receipts", "The History record plus an ECDSA P-256 signature. Any change breaks it."),
                    ("", "key", "File Passport", "A readable page that carries the receipt; checked against its own contents."),
                    ("", "layers", "Recipes", "Where a file comes from, its SHA-256, where it goes. Share as a file.")])),

    slide("Secrets", "Passwords: asked, used, forgotten.",
          table(["What", "How"], [
              ["Saved passwords", "Only when you choose Remember. Sealed with Windows DPAPI, readable only by you on this PC."],
              ["Master password", "Optional extra lock over the saved ones."],
              ["Links in the queue", "Signed download addresses are sealed on disk too."],
              ["Remote names", "One path segment, no control characters: a server can't steer a file elsewhere."],
              ["Commands", "Passwords are never part of a command line or a log."]])),

    slide("Never lose your work", "Crashes, sleep, two windows: handled.",
          cards(3, [("a", "lock", "Unreadable? Held back", "A damaged settings file is kept as a <code>.broken-</code> copy, never overwritten."),
                    ("", "layers", "One writer at a time", "A lock shared across VeraXfer processes guards every store."),
                    ("", "clock", "Sleep and wake", "Transfers hold on sleep and resume on wake; battery is respected."),
                    ("", "undo", "Restart Windows", "The queue comes back with its order, groups and approvals."),
                    ("", "check", "History", "Changes are re-read from disk under the lock, so nothing is lost."),
                    ("", "box", "Package moved?", "The browser link repairs itself to the new folder.")])),

    slide("The browser", "Click download. VeraXfer takes it.",
          cards(3, [("a", "globe", "One extension", "Chrome, Edge and Firefox. Minimum size and file types you choose."),
                    ("", "lock", "Cookies, if you allow", "Sign-in cookies only for sites you allow, one at a time. Incognito is skipped."),
                    ("", "link", "Without the extension", "Drop links on the window or taskbar; a \"Download all links\" bookmark.")])),

    slide("New in 0.2.1 · the look", "Calmer, and easier to read.",
          cards(3, [("a", "layers", "Rail and Inspector", "Sections on a quiet rail; details beside the list, not in pop-ups."),
                    ("", "pulse", "Live view", "Speed graph, pieces and the one thing slowing you down."),
                    ("", "user", "Keyboard and readers", "Server tabs, the transfer table and dialogs work with the keyboard and screen readers."),
                    ("", "box", "Sharp at 125% and 150%", "Layouts follow the screen scale, including when a window moves screens."),
                    ("", "folder", "Explorer chrome", "Quick connect, tabs that shrink to fit, a footer with free space."),
                    ("", "check", "Restrained palette", "One accent colour; amber only for what's limiting a transfer.")])),

    slide("New in 0.2.1 · three review rounds", "Every finding fixed and tested.",
          table(["Area", "What changed"], [
              ["Stores and secrets", "Damaged files held back; cross-process lock; no UI freeze at the master-password prompt."],
              ["Delivery", "Backups kept across retries; cleanup over a fresh connection; FTP one operation at a time."],
              ["Deployment", "Rollback only where something changed; CLI error lines count as failures; image held open."],
              ["Downloads", "Piece leases; no leaked connections; empty files; honest Mark of the Web."],
              ["Explorer and app", "No tab mix-ups while loading; closing a busy tab waits; sleep, lock and shutdown handled."]])),

    slide("How it's checked", "If it isn't tested, it isn't done.",
          f"""<div class="stats">
            <div><span class="big">522</span><span>tests pass</span><i class="mini"><b style="width:96%"></b></i></div>
            <div><span class="big">17</span><span>need a live server or a special setup</span><i class="mini"><b style="width:4%"></b></i></div>
            <div><span class="big">0</span><span>failed</span></div></div>"""
          + cards(3, [("", "code", "Build rules", "Security rules are build errors; no comment after code on a line."),
                      ("", "check", "Quick CI", "Every push: build, all the tests, and the app is opened on Windows."),
                      ("a", "box", "Full CI", "On a PR: the package and installer, then the package itself is started.")])),

    slide("Honest limits", "Known, and on the list.",
          table(["Limit", "Effect"], [
              ["Browser cancels its copy first", "A link that only works once can be lost."],
              ["Size often unknown at start", "The extension's minimum-size rule is often skipped."],
              ["One Chromium extension ID", "A second ID (another store, a dev build) can't connect."],
              ["Two PCs, one staged name", "Rare clash when both send to the same file at once."],
              ["SFTP dry run", "Says \"atomic\" even when the real run will fall back."]])),

    f"""<section class="slide end"><div class="in"><div class="kicker">Get it</div>
      <div class="body"><div class="h1">veraxfer.com</div>
       <p class="lead">Unzip or run the per-user setup. No admin rights.</p>
       <p class="lead">Source, releases and the security policy: github.com/adeeb111/VeraXfer</p></div>
      <div class="foot"><span><b>VeraXfer</b> · Theory of Everything · {VERSION}</span><span class="n"></span></div></div></section>""",
]

CSS = """
@font-face{font-family:"Barlow";font-weight:500;src:url(FONTS/barlow-latin-500-normal.woff2)}
@font-face{font-family:"Barlow";font-weight:600;src:url(FONTS/barlow-latin-600-normal.woff2)}
@font-face{font-family:"Barlow";font-weight:700;src:url(FONTS/barlow-latin-700-normal.woff2)}
@font-face{font-family:"Barlow Semi Condensed";font-weight:700;src:url(FONTS/barlow-semi-condensed-latin-700-normal.woff2)}
@font-face{font-family:"JetBrains Mono";font-weight:400;src:url(FONTS/jetbrains-mono-latin-400-normal.woff2)}
@page{size:1280px 720px;margin:0}
*{box-sizing:border-box;margin:0;padding:0}
body{font-family:"Barlow",system-ui,sans-serif;color:#0F172A;-webkit-print-color-adjust:exact;print-color-adjust:exact;counter-reset:s}
.slide{width:1280px;height:720px;position:relative;overflow:hidden;background:#fff;break-after:page;counter-increment:s}
.slide .in{position:absolute;inset:0;padding:56px 72px 64px;display:flex;flex-direction:column;font-size:19px}
.kicker{font-size:16px;font-weight:600;color:#5B5BF7;letter-spacing:.01em}
h2{font-family:"Barlow Semi Condensed","Barlow",sans-serif;font-size:44px;line-height:1.08;font-weight:700;letter-spacing:-.01em;margin:8px 0 0;color:#0B1220}
.h1{font-family:"Barlow Semi Condensed","Barlow",sans-serif;font-size:96px;line-height:1;font-weight:700;letter-spacing:-.02em;color:#0B1220}
h3{font-size:20px;font-weight:700;margin-bottom:4px;color:#0B1220}
p{line-height:1.42;color:#5B6B82}
code{font-family:"JetBrains Mono",Consolas,monospace;font-size:.86em;color:#121B2E;background:#F4F6FB;padding:1px 5px;border-radius:4px}
.body{flex:1;display:flex;flex-direction:column;justify-content:center;gap:22px;min-height:0}
.foot{position:absolute;left:72px;right:72px;bottom:26px;display:flex;justify-content:space-between;font-size:13px;color:#8A97AD}
.foot b{color:#0F172A;font-weight:600}
.foot .n::before{content:counter(s,decimal-leading-zero)}
.note{font-size:17px;color:#5B6B82;max-width:60em}
.grid{display:grid;gap:16px}.g2{grid-template-columns:1fr 1fr}.g3{grid-template-columns:repeat(3,1fr)}
.card{border:1px solid #E4E7F0;border-radius:14px;padding:18px 20px;background:#fff}
.card p{font-size:17px}
.card.a{background:#EEEEFF;border-color:#C9C9FB}
.ic{display:inline-grid;place-items:center;width:38px;height:38px;border-radius:10px;background:#F4F6FB;color:#5B5BF7;margin-bottom:10px}
.card.a .ic{background:#fff}
.ic svg{width:22px;height:22px}
table{width:100%;border-collapse:collapse;font-size:18px}
th{text-align:left;font-size:13px;letter-spacing:.08em;text-transform:uppercase;color:#8A97AD;font-weight:600;padding:8px 14px;border-bottom:1px solid #E4E7F0}
td{padding:13px 14px;border-bottom:1px solid #E4E7F0;color:#5B6B82;vertical-align:top;line-height:1.35}
td:first-child{color:#0B1220;font-weight:600;width:32%}
.path{display:flex;justify-content:space-between;position:relative;gap:18px}
.path::before{content:"";position:absolute;left:6%;right:6%;top:30px;height:3px;background:#E4E7F0;border-radius:2px}
.stop{position:relative;flex:1;text-align:center}
.stop .c{width:60px;height:60px;border-radius:50%;margin:0 auto 14px;display:grid;place-items:center;background:#fff;border:2px solid #C9C9FB;color:#5B5BF7;font-weight:700;font-size:22px;box-shadow:0 0 0 6px #fff}
.stop b{display:block;font-size:21px;color:#0B1220;margin-bottom:4px}
.stop span{font-size:16px;color:#5B6B82;line-height:1.35;display:block;padding:0 6px}
.arch,.flow{width:100%;height:auto;font-family:"Barlow",sans-serif}
.strip{display:grid;grid-template-columns:repeat(6,1fr);border:1px solid #E4E7F0;border-radius:14px;overflow:hidden}
.strip div{padding:14px 16px;border-right:1px solid #E4E7F0}
.strip div:last-child{border-right:0}
.strip b{display:block;font-size:18px;color:#0B1220}
.strip span{font-size:14px;color:#5B6B82}
.strip .on{background:#EEEEFF;box-shadow:inset 0 -3px 0 #5B5BF7}
.stats{display:grid;grid-template-columns:repeat(3,1fr);gap:16px}
.stats>div{display:flex;flex-direction:column;gap:4px}
.big{font-family:"Barlow Semi Condensed","Barlow",sans-serif;font-size:64px;font-weight:700;line-height:1;color:#0B1220}
.stats span:not(.big){font-size:17px;color:#5B6B82}
.mini{display:block;height:6px;background:#EEF0F6;border-radius:3px;overflow:hidden;width:70%;margin-top:6px}
.mini b{display:block;height:100%;background:#5B5BF7}
.hero{background:#F4F6FB}
.cover{flex-direction:row!important;align-items:center;justify-content:space-between!important}
.lead{font-size:28px;color:#121B2E;margin-top:18px;line-height:1.3;max-width:20em}
.sub{font-size:19px;margin-top:20px}
.mock{width:430px;background:#0B1220;border-radius:16px;padding:22px 24px;color:#E2E8F0}
.mrow{display:flex;justify-content:space-between;align-items:center;font-size:17px}
.mrow.small{font-size:14px;color:#94A3B8;margin-top:8px}
.mname{font-family:"JetBrains Mono",monospace;font-size:15px}
.mtag{font-size:13px;font-weight:600;padding:3px 10px;border-radius:99px;background:#1C2740;color:#C9C9FB}
.mtag.ok{background:#123524;color:#86EFAC}
.mock .bar{height:6px;background:#1C2740;border-radius:3px;margin-top:10px;overflow:hidden}
.mock .bar i{display:block;height:100%;background:#5B5BF7}
.sep{height:1px;background:#26324D;margin:18px 0}
.end{background:#0B1220}
.end .h1{color:#fff}.end .lead{color:#E2E8F0;font-size:24px}.end .kicker{color:#A5A5FB}
.end .foot{color:#94A3B8}.end .foot b{color:#E2E8F0}
"""


async def main():
    html = ('<!doctype html><html lang="en"><head><meta charset="utf-8"><title>VeraXfer - Theory of Everything</title>'
            f'<style>{CSS.replace("FONTS", FONTS)}</style></head><body>' + "".join(SLIDES) + "</body></html>")
    tmp = OUT.with_name("_toe_print.html")
    tmp.write_text(html, encoding="utf-8")
    try:
        async with async_playwright() as p:
            b = await p.chromium.launch()
            pg = await b.new_page(viewport={"width": 1280, "height": 720})
            await pg.goto(tmp.as_uri(), wait_until="load")
            await pg.evaluate("document.fonts.ready")
            await pg.pdf(path=str(OUT), width="1280px", height="720px", print_background=True)
            await b.close()
    finally:
        tmp.unlink(missing_ok=True)
    print("slides:", len(SLIDES), "->", OUT.relative_to(ROOT))


if __name__ == "__main__":
    asyncio.run(main())
