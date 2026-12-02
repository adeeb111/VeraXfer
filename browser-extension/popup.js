const api = globalThis.browser ?? globalThis.chrome;
const $ = id => document.getElementById(id);
const DEFAULTS = { capture: true, minMb: 1, types: "" };

api.storage.local.get(DEFAULTS).then(s => {
  $("capture").checked = s.capture;
  $("minMb").value = s.minMb;
  $("types").value = s.types;
});
$("capture").addEventListener("change", () => api.storage.local.set({ capture: $("capture").checked }));
$("minMb").addEventListener("change", () => api.storage.local.set({ minMb: Math.max(0, Number($("minMb").value) || 0) }));
$("types").addEventListener("change", () => api.storage.local.set({ types: $("types").value.slice(0, 300) }));

/* Site access is asked for one site at a time, from this click, so the browser shows you exactly which. */
async function currentOrigin() {
  const [tab] = await api.tabs.query({ active: true, currentWindow: true });
  try { const u = new URL(tab.url); return /^https?:$/.test(u.protocol) ? u.origin + "/*" : null; } catch (e) { return null; }
}
(async () => {
  const origin = await currentOrigin();
  if (!origin) { $("allow").disabled = true; return; }
  if (await api.permissions.contains({ origins: [origin] })) {
    $("allow").textContent = "Stop sign-in for this site";
    $("allow").onclick = async () => { await api.permissions.remove({ origins: [origin] }); window.close(); };
  } else {
    $("allow").onclick = async () => { await api.permissions.request({ origins: [origin] }); window.close(); };
  }
})();

const ping = new Promise(resolve => {
  try {
    const p = api.runtime.sendNativeMessage("com.veraxfer.host", { type: "ping" }, r => resolve(!api.runtime.lastError && r && r.ok));
    if (p && typeof p.then === "function") p.then(r => resolve(!!(r && r.ok)), () => resolve(false));
  } catch (e) { resolve(false); }
});
ping.then(ok => {
  $("status").textContent = ok ? "Connected to VeraXfer." : "VeraXfer not found. Open VeraXfer › Settings › Connect browser.";
});
