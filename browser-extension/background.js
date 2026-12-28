/* VeraXfer browser extension: hands downloads to the VeraXfer app on this PC through native messaging.
   It asks for no site access up front. A site's cookies are read only for sites you allowed (in the popup),
   only for the download you started, sent only to the app, and never stored. Works in Chrome, Edge and Firefox. */
const api = globalThis.browser ?? globalThis.chrome;
const HOST = "com.veraxfer.host";
const DEFAULTS = { capture: true, minMb: 1, types: "" };

/* Links the user chose to keep in the browser ("Download with the browser"), for the next minute. */
const keepInBrowser = new Map();

async function settings() {
  return await api.storage.local.get(DEFAULTS);
}

/* Kept in memory too, so a new download is checked (and paused) at once, before a small one can finish in the browser. */
let cached = null;
settings().then(s => { cached = s; });
api.storage.onChanged.addListener(() => { settings().then(s => { cached = s; }); });

/* Cookies only where you allowed this site; otherwise none (public links don't need them). */
async function cookieHeader(url) {
  try {
    const origin = new URL(url).origin + "/*";
    if (!(await api.permissions.contains({ origins: [origin] }))) return "";
    const cookies = await api.cookies.getAll({ url });
    return cookies.map(c => `${c.name}=${c.value}`).join("; ");
  } catch (e) {
    return "";
  }
}

function sendNative(message) {
  return new Promise(resolve => {
    try {
      const p = api.runtime.sendNativeMessage(HOST, message, reply => {
        const err = api.runtime.lastError;
        resolve(err ? { ok: false, error: err.message } : (reply || { ok: false }));
      });
      /* Firefox returns a promise instead of calling back. */
      if (p && typeof p.then === "function") p.then(r => resolve(r || { ok: false }), e => resolve({ ok: false, error: String(e) }));
    } catch (e) {
      resolve({ ok: false, error: String(e) });
    }
  });
}

async function sendToApp(url, referrer, filename) {
  return sendNative({
    type: "download",
    url,
    referrer: referrer || null,
    filename: filename || null,
    cookie: await cookieHeader(url),
    userAgent: navigator.userAgent,
  });
}

function fileName(item) {
  const raw = item.filename || item.finalUrl || item.url || "";
  return raw.split(/[\\/]/).pop().split("?")[0];
}

/* "pdf zip iso": only those types are captured. Empty: every type. */
function typeWanted(name, types) {
  const list = types.split(/[\s,;]+/).map(t => t.replace(/^\*?\./, "").toLowerCase()).filter(Boolean);
  if (list.length === 0) return true;
  const ext = (name.includes(".") ? name.split(".").pop() : "").toLowerCase();
  return list.includes(ext);
}

/* Verdicts that mean the browser has no objection. Anything else (a dangerous link or file type, a scan
   still running, a policy block) stays with the browser so its own warning shows. */
const NO_OBJECTION = new Set(["safe", "accepted", "allowlistedByPolicy", "deepScannedSafe"]);
const browserObjects = item => item.danger && !NO_OBJECTION.has(item.danger);

function tooSmall(item, s) {
  const size = item.fileSize > 0 ? item.fileSize : item.totalBytes;
  return size > 0 && size < s.minMb * 1024 * 1024;
}

api.downloads.onCreated.addListener(async item => {
  /* Private windows stay private: never handed to the app (it keeps a History and would use the normal profile's cookies). */
  if (item.incognito) return;
  const s = cached || await settings();
  if (!s.capture) return;
  const url = item.finalUrl || item.url;
  if (!/^https?:/i.test(url)) return;
  /* "Download with the browser": the link may have been redirected by now, so both addresses count. */
  for (const key of [item.url, item.finalUrl]) {
    const until = key && keepInBrowser.get(key);
    if (until && until > Date.now()) { keepInBrowser.delete(key); return; }
  }
  if (tooSmall(item, s)) return;
  if (!typeWanted(fileName(item), s.types)) return;
  if (browserObjects(item)) return;
  /* Pause at once so the browser does not race the app, then look again: a verdict that arrived meanwhile
     wins, and the browser carries on with its own warning. */
  try { await api.downloads.pause(item.id); } catch (e) {}
  const [latest] = await api.downloads.search({ id: item.id }).catch(() => []);
  /* Done already (it was too quick to pause), or stopped by you: the app must not fetch it a second time.
     Firefox calls a download we paused "interrupted" too, with paused set: that one goes on. */
  const held = latest && latest.state === "interrupted" && latest.paused === true;
  if (latest && latest.state && latest.state !== "in_progress" && !held) return;
  /* The size is often known only now. One the site never tells can't be measured, and goes to the app. */
  if (!latest || browserObjects(latest) || tooSmall(latest, s)) {
    try { await api.downloads.resume(item.id); } catch (e) {}
    return;
  }
  /* The browser's content scan runs only after a download completes, so it never sees a file the app fetches.
     The app marks every file as downloaded from the internet, so Windows SmartScreen checks it before it runs. */
  const result = await sendToApp(url, item.referrer, item.filename);
  if (result.ok) {
    try { await api.downloads.cancel(item.id); await api.downloads.erase({ id: item.id }); } catch (e) {}
  } else {
    /* App not reachable: the browser carries on as normal. */
    try { await api.downloads.resume(item.id); } catch (e) {}
  }
});

api.runtime.onInstalled.addListener(() => {
  api.contextMenus.create({ id: "vx-link", title: "Download with VeraXfer", contexts: ["link"] });
  api.contextMenus.create({ id: "vx-browser", title: "Download with the browser", contexts: ["link"] });
});

api.contextMenus.onClicked.addListener(async (info, tab) => {
  if (!info.linkUrl || !/^https?:/i.test(info.linkUrl)) return;
  /* Private windows stay private here too. A download started from here would land in the normal profile, so neither
     choice does anything, and the icon says why. */
  if (tab && tab.incognito) {
    try {
      await api.action.setBadgeText({ text: "!", tabId: tab.id });
      await api.action.setTitle({ title: "Private window: VeraXfer stays out. Use the browser's own \"Save link as\".", tabId: tab.id });
    } catch (e) {}
    return;
  }
  if (info.menuItemId === "vx-link") await sendToApp(info.linkUrl, tab && tab.url, null);
  if (info.menuItemId === "vx-browser") {
    keepInBrowser.set(info.linkUrl, Date.now() + 60_000);
    try { await api.downloads.download({ url: info.linkUrl }); } catch (e) {}
  }
});
