// VeraXfer browser extension: hands downloads to the VeraXfer app through native messaging.
// Only the cookies a download needs are sent, only to the app, and they are never stored.
const HOST = "com.veraxfer.host";
const MIN_BYTES = 1024 * 1024; /* small files stay with the browser */

async function settings() {
  const s = await chrome.storage.local.get({ capture: true });
  return s;
}

async function cookieHeader(url) {
  try {
    const cookies = await chrome.cookies.getAll({ url });
    return cookies.map(c => `${c.name}=${c.value}`).join("; ");
  } catch (e) {
    return "";
  }
}

async function sendToApp(url, referrer, filename) {
  const message = {
    type: "download",
    url,
    referrer: referrer || null,
    filename: filename || null,
    cookie: await cookieHeader(url),
    userAgent: navigator.userAgent,
  };
  return new Promise(resolve => {
    chrome.runtime.sendNativeMessage(HOST, message, response => {
      if (chrome.runtime.lastError) resolve({ ok: false, error: chrome.runtime.lastError.message });
      else resolve(response || { ok: false });
    });
  });
}

/* Verdicts that mean the browser has no objection. Anything else (a dangerous link or file
   type, a scan still running, a policy block) stays with the browser so its own warning shows. */
const NO_OBJECTION = new Set(["safe", "accepted", "allowlistedByPolicy", "deepScannedSafe"]);
const browserObjects = item => item.danger && !NO_OBJECTION.has(item.danger);

chrome.downloads.onCreated.addListener(async item => {
  const { capture } = await settings();
  if (!capture) return;
  if (!/^https?:/i.test(item.finalUrl || item.url)) return;
  if (item.fileSize > 0 && item.fileSize < MIN_BYTES) return;
  if (browserObjects(item)) return;
  const url = item.finalUrl || item.url;
  /* Pause first so the browser does not race the app, then look again: a verdict that
     arrived meanwhile wins, and the browser carries on with its own warning. */
  try { await chrome.downloads.pause(item.id); } catch (e) {}
  const [latest] = await chrome.downloads.search({ id: item.id }).catch(() => []);
  if (latest && browserObjects(latest)) {
    try { await chrome.downloads.resume(item.id); } catch (e) {}
    return;
  }
  /* The browser's content scan runs only after a download completes, so it never sees a file
     the app fetches. The app marks every file as downloaded from the internet, so Windows
     SmartScreen checks it before it runs. */
  const result = await sendToApp(url, item.referrer, item.filename);
  if (result.ok) {
    try { await chrome.downloads.cancel(item.id); await chrome.downloads.erase({ id: item.id }); } catch (e) {}
  } else {
    // App not reachable: let the browser carry on as normal.
    try { await chrome.downloads.resume(item.id); } catch (e) {}
  }
});

chrome.runtime.onInstalled.addListener(() => {
  chrome.contextMenus.create({ id: "vx-link", title: "Download with VeraXfer", contexts: ["link"] });
});

chrome.contextMenus.onClicked.addListener(async (info, tab) => {
  if (info.menuItemId === "vx-link" && info.linkUrl) await sendToApp(info.linkUrl, tab && tab.url, null);
});
