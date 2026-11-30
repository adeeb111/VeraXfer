const box = document.getElementById("capture");
chrome.storage.local.get({ capture: true }, s => { box.checked = s.capture; });
box.addEventListener("change", () => chrome.storage.local.set({ capture: box.checked }));
chrome.runtime.sendNativeMessage("com.veraxfer.host", { type: "ping" }, r => {
  document.getElementById("status").textContent = chrome.runtime.lastError
    ? "VeraXfer app not found. Open VeraXfer › Settings › Connect browser."
    : "Connected to VeraXfer.";
});
