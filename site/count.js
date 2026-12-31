/* Counts visits to this website with Cloudflare Web Analytics. No cookies. Only on the real address, and not when the browser asks not to be tracked. */
(function () {
  "use strict";
  /* The public code of this site, 32 letters and digits. It is no password. While it is empty nothing is counted and nothing is loaded. */
  var code = "e7dd00d58dd54d1aa593757ce8b1f6d6";
  var here = /^(?:(?:www\.)?veraxfer\.com)$/.test(location.hostname);
  if (!here || !/^[a-f0-9]{32}$/i.test(code) || navigator.doNotTrack === "1" || navigator.globalPrivacyControl === true) return;
  var s = document.createElement("script");
  s.type = "module";
  s.src = "https://static.cloudflareinsights.com/beacon.min.js";
  s.setAttribute("data-cf-beacon", JSON.stringify({ token: code }));
  document.head.appendChild(s);
}());
