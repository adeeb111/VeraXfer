(() => {
  "use strict";
  const $ = id => document.getElementById(id);
  const reduce = matchMedia("(prefers-reduced-motion: reduce)").matches;

  // ---------- the bar at the top ----------
  const nav = $("nav"), solid = () => nav.classList.toggle("solid", scrollY > innerHeight * .7);
  addEventListener("scroll", solid, { passive: true }); solid();

  // ---------- hero: pull a cable ----------
  const hero = $("top"), net = new Net($("net")), box = $("lines");
  let heroRaf = 0, heroLast = 0, heroSeen = true;
  const chips = Net.LINES.map((l, i) => {
    const b = document.createElement("button"); b.type = "button"; b.style.setProperty("--c", l.color); b.append(document.createElement("i"), l.name);
    b.addEventListener("click", () => pull(i)); box.append(b); return b;
  });
  function chipsSay() { chips.forEach((b, i) => { b.setAttribute("aria-pressed", net.on[i]); b.title = net.on[i] ? "Pull this cable" : "Plug it back in"; }); }
  function pull(i, u) { net.toggle(i, u); chipsSay(); if (!heroRaf) net.draw(); }
  function heroSize() {
    net.size(hero.clientWidth, hero.clientHeight, Math.min(2, devicePixelRatio || 1));
    const g = net.grid; box.style.left = g.x + "px"; box.style.top = g.y + g.h + (g.wide ? 62 : 44) + "px";
    /* On a phone the words start under the buttons. That makes the hero taller, so the picture is measured once more. */
    const over = hero.querySelector(".over"), top = g.wide ? "" : g.y + g.h + 44 + box.offsetHeight + 34 + "px";
    if (over.style.paddingTop !== top) { over.style.paddingTop = top; net.size(hero.clientWidth, hero.clientHeight, Math.min(2, devicePixelRatio || 1)); }
    if (!heroRaf) net.draw();
  }
  function heroFrame(now) {
    net.step(Math.min(.05, (now - heroLast) / 1000 || 0)); heroLast = now; net.draw();
    heroRaf = heroSeen ? requestAnimationFrame(heroFrame) : 0;
  }
  $("net").addEventListener("click", e => { const r = e.target.getBoundingClientRect(), i = net.near(e.clientX - r.left, e.clientY - r.top); if (i >= 0) pull(i, net.hit); });
  chipsSay(); heroSize(); addEventListener("resize", heroSize); document.fonts?.ready.then(() => { if (!heroRaf) net.draw(); });
  if (reduce) { for (let i = 0; i < 130; i++) net.step(.05); net.draw(); }
  else new IntersectionObserver(es => { heroSeen = es[0].isIntersecting; if (heroSeen && !heroRaf) { heroLast = performance.now(); heroRaf = requestAnimationFrame(heroFrame); } }).observe(hero);

  // ---------- film and clips: they play while in view, each with its own buttons ----------
  const ICON = { play: '<path d="M7 5l11 7-11 7z"/>', pause: '<path d="M8 5v14M16 5v14"/>', mute: '<path d="M4 10v4h3l5 4V6L7 10z"/><path d="M16 10l4 4M20 10l-4 4" fill="none"/>', loud: '<path d="M4 10v4h3l5 4V6L7 10z"/><path d="M16 9a4 4 0 010 6" fill="none"/>' };
  document.querySelectorAll("video").forEach(v => {
    const wrap = v.parentElement.classList.contains("vid") ? v.parentElement : Object.assign(document.createElement("div"), { className: "vid" });
    if (!wrap.contains(v)) { v.before(wrap); wrap.append(v); }
    const bar = Object.assign(document.createElement("div"), { className: "vc" }); let stopped = reduce;
    const button = click => { const b = Object.assign(document.createElement("button"), { type: "button" }); b.addEventListener("click", click); bar.append(b); return b; };
    const show = (b, icon, say) => { b.innerHTML = `<svg viewBox="0 0 24 24" aria-hidden="true">${ICON[icon]}</svg>`; b.setAttribute("aria-label", say); };
    const go = button(() => { stopped = !v.paused; v.paused ? v.play() : v.pause(); }), said = () => show(go, v.paused ? "play" : "pause", v.paused ? "Play" : "Pause");
    v.addEventListener("play", said); v.addEventListener("pause", said); said();
    if (v.id === "fv") { const s = button(() => { v.muted = !v.muted; hears(); }), hears = () => show(s, v.muted ? "mute" : "loud", v.muted ? "Turn the sound on" : "Turn the sound off"); hears(); }
    wrap.append(bar);
    new IntersectionObserver(es => { if (es[0].isIntersecting) { if (!stopped) v.play().catch(() => {}); } else if (!v.paused) v.pause(); }, { threshold: .35 }).observe(v);
  });

  // ---------- one byte ----------
  /* The real SHA-256 of "VeraXfer 1.0.0 file" and of "VeraXfer 1.0.1 file". */
  const GOOD = "3f3e188c760e34c8af97cb574c0fd9d4482d957e4c4007ebdc7fc4fce743bddc", BAD = "c7faa1c83822e5d211ebef90f1a189dcf6cbb8c89b010d74f634972bf65b2960";
  let changed = false;
  $("byte").addEventListener("click", () => {
    changed = !changed; const mine = $("mine"); mine.textContent = "";
    for (let i = 0; i < 64; i++) { const c = (changed ? BAD : GOOD)[i]; if (c === GOOD[i]) mine.append(c); else mine.append(Object.assign(document.createElement("b"), { textContent: c })); }
    $("proof").classList.toggle("bad", changed); $("mark").setAttribute("d", changed ? "M6 6l12 12M18 6L6 18" : "M5 12.5l4.500 4.500L19 7.500");
    $("verdict").textContent = changed ? "Doesn't match. It stays a .part file." : "Verified. The same bytes."; $("byte").textContent = changed ? "Put it back" : "Change one byte";
  });

  // ---------- units calculator ----------
  const fmt = (n, d = 1) => (Math.round(n * 10 ** d) / 10 ** d).toLocaleString("en-US", { minimumFractionDigits: d, maximumFractionDigits: d });
  /* Rounded first, then split, so it never reads "1 min 60 s". */
  const dur = s => {
    if (!isFinite(s) || s <= 0) return "-";
    if (s < 1) return "under a second";
    if (s < 59.5) return `${Math.round(s)} s`;
    if (s < 3570) { const t = Math.round(s); return `${Math.floor(t / 60)} min ${t % 60} s`; }
    const m = Math.round(s / 60); return `${Math.floor(m / 60)} h ${m % 60} min`;
  };
  function calc() {
    const v = Math.max(0, parseFloat($("kIn").value) || 0), u = $("kUnit").value;
    let MBps;
    if (u === "Mbps") { MBps = v / 8; $("kOut").textContent = `${fmt(MBps)} MB/s`; $("kWhy").textContent = `${fmt(v, v % 1 ? 1 : 0)} Mbps ÷ 8 = ${fmt(MBps)} MB/s`; }
    else if (u === "Gbps") { MBps = v * 1000 / 8; $("kOut").textContent = `${fmt(MBps)} MB/s`; $("kWhy").textContent = `${fmt(v, v % 1 ? 1 : 0)} Gbps = ${fmt(v * 1000, 0)} Mbps, ÷ 8 = ${fmt(MBps)} MB/s`; }
    else { MBps = v; $("kOut").textContent = `${fmt(v * 8)} Mbps`; $("kWhy").textContent = `${fmt(v, v % 1 ? 1 : 0)} MB/s × 8 = ${fmt(v * 8)} Mbps`; }
    const sizeMB = Math.max(0, parseFloat($("kSize").value) || 0) * parseFloat($("kSizeUnit").value);
    const secs = MBps > 0 ? sizeMB / MBps : Infinity;
    $("kTime").textContent = dur(secs);
    $("kTimeWhy").textContent = MBps > 0 ? `${fmt(sizeMB, 0)} MB ÷ ${fmt(MBps)} MB/s = ${fmt(secs, 0)} s, best case` : "Enter a speed above zero";
  }
  ["kIn", "kUnit", "kSize", "kSizeUnit"].forEach(id => $(id).addEventListener("input", calc));
  calc();

  // ---------- download simulation ----------
  // A faithful miniature of the app: probe, split into 96 cells, ramp connections on link 0 while speed rises >10%,
  // link 1 on trial (dropped if it adds <5%), checkpoints, SHA-256. Time is compressed; numbers are real-scale.
  const cv = $("simCanvas"), ctx = cv.getContext("2d");
  const CELLS = 96, FILE_MB = 6200;            /* a 6.2 GB disk image */
  const colors = ["#5B5BF7", "#0DAFA0", "#F0961E"];
  const LINK_NAMES = ["Wi-Fi", "5G"];
  let S, raf = 0, last = 0, visible = true;

  function reset() {
    const plan = +$("cPlan").value;
    S = {
      t: 0, phase: "probe", done: new Float32Array(CELLS), owner: new Int8Array(CELLS).fill(-1),
      workers: [], links: [{ cap: plan * 0.94, on: true, trial: false, dropped: false }],
      second: $("cSecond").checked, shared: $("cShared").checked,
      lastRamp: 0, lastSpeed: 0, speed: 0, smooth: 0, story: [], steps: 0, nextCheckpoint: 2.5, checkpoints: 0, hash: 0,
      dots: [], compress: 0,
    };
    if (S.second) S.links.push({ cap: S.shared ? 0 : 200 * 0.94, on: false, trial: false, dropped: false });
    $("simStory").innerHTML = "";
    tell(`Asking the server about ${$("simFile").textContent}…`);
    setStep(0);
    $("simState").textContent = "Asking the server";
  }

  function tell(text) {
    const li = document.createElement("li"); li.textContent = text;
    const ul = $("simStory"); ul.appendChild(li);
    while (ul.children.length > 5) ul.removeChild(ul.firstChild);
  }
  function setStep(i) {
    document.querySelectorAll("#steps li").forEach(li => li.classList.toggle("on", +li.dataset.step === i));
  }

  // biggest unowned stretch → new worker takes its second half (the app's work stealing)
  function claim(link) {
    let best = -1, bestLen = 0, runStart = -1;
    for (let i = 0; i <= CELLS; i++) {
      const free = i < CELLS && S.owner[i] === -1 && S.done[i] < 1;
      if (free && runStart < 0) runStart = i;
      if (!free && runStart >= 0) { if (i - runStart > bestLen) { bestLen = i - runStart; best = runStart; } runStart = -1; }
    }
    if (best < 0) {
      // nothing unowned: split the busiest worker's remaining range
      let w = null, rem = 0;
      for (const x of S.workers) { const r = x.end - x.pos; if (r > rem) { rem = r; w = x; } }
      if (!w || rem < 2) return null;
      const mid = Math.ceil(w.pos + rem / 2);
      const nw = { link, pos: mid, end: w.end }; w.end = mid;
      for (let i = mid; i < nw.end; i++) S.owner[i] = S.workers.length;
      return nw;
    }
    const start = bestLen > 1 && S.workers.length ? best + Math.floor(bestLen / 2) : best;
    const nw = { link, pos: start, end: best + bestLen };
    for (let i = start; i < nw.end; i++) S.owner[i] = S.workers.length;
    return nw;
  }
  function spawn(link) {
    const w = claim(link); if (!w) return false;
    S.workers.push(w);
    const n = S.workers.length;
    tell(`Connection ${n} opened on ${LINK_NAMES[link]}: it takes the largest piece nobody owns.`);
    return true;
  }

  // per-connection throughput: one connection gets ~30% of the line (distance, server share), more fill it up
  function linkSpeed(li) {
    const L = S.links[li]; if (!L.on || L.dropped) return 0;
    const n = S.workers.filter(w => w.link === li && w.pos < w.end).length;
    return L.cap * Math.min(1, 0.3 * n) ;            /* Mbps carried by this link */
  }

  function step(dt) {
    S.t += dt;
    if (S.phase === "probe") {
      if (S.t > 1.1) {
        tell("Server answered in 84 ms: 6.2 GB, accepts byte ranges, strong ETag. Safe to split.");
        tell("Reserved 6.2 GB on disk as a .part file, split into pieces.");
        setStep(1); S.phase = "split"; S.t = 0;
        $("simState").textContent = "Splitting";
      }
      return;
    }
    if (S.phase === "split") {
      if (S.t > 0.9) { spawn(0); setStep(2); S.phase = "dl"; S.t = 0; S.lastRamp = 0; $("simState").textContent = "Downloading"; }
      return;
    }
    if (S.phase === "dl") {
      // ramp every 1.6 s of sim time, like the app's 2 s loop
      if (S.t - S.lastRamp > 1.6) {
        S.lastRamp = S.t;
        const total = S.smooth;
        const trial = S.links.find(l => l.trial);
        if (trial) {
          trial.trial = false;
          if (total < S.beforeTrial * 1.05) { trial.dropped = true; tell(`5G added less than 5% speed - it shares the same line - so it was dropped.`); }
          else tell(`5G helped: ${fmt(S.beforeTrial, 0)} → ${fmt(total, 0)} Mbps. It stays.`);
          setStep(3);
        } else if (S.lastSpeed === 0 || total > S.lastSpeed * 1.10) {
          const second = S.links[1];
          const conns0 = S.workers.filter(w => w.link === 0 && w.pos < w.end).length;
          if (second && !second.on && conns0 >= 3) {
            second.on = true; second.trial = true; S.beforeTrial = total;
            spawn(1); spawn(1); setStep(3);
            tell("Speed still rising, so 5G joins on trial.");
          } else if (conns0 < 4) {
            spawn(0);
            tell(`Speed rose more than 10% - adding a connection (${S.workers.filter(w => w.pos < w.end).length} now).`);
          }
        }
        S.lastSpeed = total;
      }
      // move bytes
      const active = S.workers.filter(w => w.pos < w.end);
      let mbps = 0;
      for (let li = 0; li < S.links.length; li++) {
        const sp = linkSpeed(li); mbps += sp;
        const mine = active.filter(w => w.link === li);
        if (!mine.length) continue;
        const MBperSec = sp / 8 / mine.length;
        for (const w of mine) {
          let cells = MBperSec * dt * S.compress / (FILE_MB / CELLS);
          while (cells > 0 && w.pos < w.end) {
            const take = Math.min(cells, 1 - S.done[w.pos]);
            S.done[w.pos] += take; S.owner[w.pos] = li + 10; cells -= take;
            if (S.done[w.pos] >= 0.999) { S.done[w.pos] = 1; w.pos++; }
          }
          if (Math.random() < dt * 6) S.dots.push({ li, x: 1, w });
        }
      }
      S.speed = mbps;
      // dropped links finish nothing new: give their remaining ranges back
      for (const w of active) if (S.links[w.link].dropped && w.pos < w.end) {
        for (let i = w.pos; i < w.end; i++) S.owner[i] = -1;
        w.end = w.pos;
      }
      // idle workers steal
      for (const w of S.workers) if (w.pos >= w.end && !S.links[w.link].dropped) {
        const n = claim(w.link); if (n) { w.pos = n.pos; w.end = n.end; }
      }
      if (S.t > S.nextCheckpoint) { S.nextCheckpoint += 2.5; S.checkpoints++; if (S.checkpoints === 1) { tell("Flushed to disk, checkpoint saved. A pause now keeps everything up to here."); setStep(4); } }
      if (S.done.every(d => d >= 1)) {
        S.phase = "hash"; S.t = 0; setStep(5); $("simState").textContent = "Checking SHA-256";
        tell("All pieces in. Reading the file back to compute its SHA-256…");
      }
      return;
    }
    if (S.phase === "hash") {
      S.hash = Math.min(1, S.t / 1.8); S.speed = 0;
      if (S.hash >= 1) {
        S.phase = "done"; $("simState").textContent = "Verified";
        tell("Fingerprint matches the publisher's. Verified, renamed from .part, ready.");
      }
    }
  }

  function draw() {
    const dpr = Math.min(2, window.devicePixelRatio || 1);
    const W = cv.clientWidth || 720;
    // the canvas lays itself out for its own width: a phone gets fewer, bigger pieces and readable text
    const LW = W < 520 ? 400 : 720, cols = W < 520 ? 16 : 24, rows = CELLS / cols;
    const lanes = Math.max(S.links.length, 1), laneY = i => 50 + i * 44;
    const top = 50 + lanes * 44 + 6, gap = 4, cw = (LW - 36 - (cols - 1) * gap) / cols, ch = W < 520 ? 22 : 24;
    const LH = top + 16 + rows * (ch + gap) + 20;
    const k = W / LW;
    if (cv.width !== Math.round(W * dpr) || cv.height !== Math.round(LH * k * dpr)) {
      cv.width = Math.round(W * dpr); cv.height = Math.round(LH * k * dpr); cv.style.height = Math.round(LH * k) + "px";
    }
    ctx.setTransform(dpr * k, 0, 0, dpr * k, 0, 0);
    ctx.clearRect(0, 0, LW, LH);
    const x0 = W < 520 ? 70 : 110, x1 = LW - (W < 520 ? 86 : 110);
    ctx.font = "600 14px Barlow, system-ui, sans-serif"; ctx.textBaseline = "middle";
    ctx.fillStyle = "#94A3B8";
    ctx.fillText("Your PC", 18, 20); ctx.textAlign = "right"; ctx.fillText("Server", LW - 18, 20); ctx.textAlign = "left";
    for (let i = 0; i < lanes; i++) {
      const L = S.links[i], y = laneY(i), live = L.on && !L.dropped;
      ctx.strokeStyle = live ? colors[i] : "#33415C"; ctx.globalAlpha = live ? .4 : 1; ctx.lineWidth = 2; ctx.setLineDash(L.dropped || !L.on ? [4, 6] : []);
      ctx.beginPath(); ctx.moveTo(x0, y); ctx.lineTo(x1, y); ctx.stroke(); ctx.setLineDash([]); ctx.globalAlpha = 1;
      ctx.fillStyle = live ? "#E2E8F0" : "#64748B";
      ctx.fillText(LINK_NAMES[i], 18, y);
      ctx.textAlign = "right"; ctx.fillStyle = live ? colors[i] : "#64748B";
      ctx.fillText(L.dropped ? "dropped" : !L.on ? "waiting" : fmt(linkSpeed(i), 0) + " Mbps", LW - 18, y); ctx.textAlign = "left";
    }
    S.dots = S.dots.filter(d => d.x > 0);
    for (const d of S.dots) {
      d.x -= 0.018 + (S.links[d.li].cap / 8000);
      const y = laneY(d.li) + ((d.w.pos * 7) % 9) - 4;
      ctx.fillStyle = colors[d.li]; ctx.beginPath(); ctx.arc(x0 + d.x * (x1 - x0), y, 3.4, 0, Math.PI * 2); ctx.fill();
    }
    if (S.phase === "probe") {
      const p = Math.min(1, S.t / 1.1), out = p < .5;
      ctx.fillStyle = "#A5A5FF"; ctx.font = "600 13px JetBrains Mono, monospace"; ctx.textAlign = "center";
      ctx.fillText(out ? "→ size? parts? version?" : "← 6.2 GB · ranges · ETag", (x0 + x1) / 2, 30); ctx.textAlign = "left";
    }
    ctx.fillStyle = "#94A3B8"; ctx.font = "600 14px Barlow, system-ui, sans-serif";
    ctx.fillText("The file, 96 pieces", 18, top + 2);
    for (let i = 0; i < CELLS; i++) {
      const x = 18 + (i % cols) * (cw + gap), y = top + 16 + Math.floor(i / cols) * (ch + gap);
      ctx.fillStyle = "#1C2740"; roundRect(x, y, cw, ch, 4); ctx.fill();
      const f = S.done[i];
      if (f > 0) {
        const o = S.owner[i] >= 10 ? S.owner[i] - 10 : 0;
        ctx.fillStyle = colors[o]; ctx.globalAlpha = S.phase === "hash" && i / CELLS > S.hash ? .5 : 1;
        roundRect(x, y + ch * (1 - f), cw, ch * f, 4); ctx.fill(); ctx.globalAlpha = 1;
      }
    }
    if (S.phase === "hash" || S.phase === "done") {
      const y = top + 16 + rows * (ch + gap) + 4;
      ctx.fillStyle = "#1C2740"; roundRect(18, y, LW - 36, 8, 4); ctx.fill();
      ctx.fillStyle = S.phase === "done" ? "#22C55E" : "#A5A5FF"; roundRect(18, y, (LW - 36) * S.hash, 8, 4); ctx.fill();
    }
  }
  function roundRect(x, y, w, h, r) { ctx.beginPath(); r = Math.min(r, h / 2, w / 2); ctx.moveTo(x + r, y); ctx.arcTo(x + w, y, x + w, y + h, r); ctx.arcTo(x + w, y + h, x, y + h, r); ctx.arcTo(x, y + h, x, y, r); ctx.arcTo(x, y, x + w, y, r); ctx.closePath(); }

  let readoutT = 0;
  function readout(dt) {
    S.smooth += (S.speed - S.smooth) * Math.min(1, dt * 3);
    readoutT += dt; if (readoutT < .25) return; readoutT = 0;   /* numbers change 4× a second, readable */
    const mbps = S.smooth, MBps = mbps / 8;
    $("rMB").textContent = fmt(MBps); $("rMb").textContent = fmt(mbps);
    $("rConn").textContent = S.workers.filter(w => w.pos < w.end).length;
    const left = FILE_MB * (1 - S.done.reduce((a, b) => a + b, 0) / CELLS);
    const sl = MBps > 1 ? Math.round(left / MBps) : 0;
    $("rLeft").textContent = S.phase === "done" ? "done" : sl > 0 ? `${Math.floor(sl / 60)}:${String(sl % 60).padStart(2, "0")}` : "-";
    $("rMath").textContent = mbps > 1 ? `${fmt(MBps)} MB/s × 8 = ${fmt(mbps)} Mbps` : S.phase === "done" ? "Verified: SHA-256 matches" : "MB/s × 8 = Mbps";
  }

  function frame(now) {
    const dt = Math.min(.05, (now - last) / 1000 || 0); last = now;
    // compress time so the whole 6.2 GB plays in about 14 s, whatever the plan
    if (!S.compress) S.compress = (FILE_MB / ((S.links[0].cap * 1.5 + (S.second && !S.shared ? 140 : 0)) / 8)) / 14;
    step(dt); readout(dt); draw();
    raf = S.phase === "done" || !visible ? 0 : requestAnimationFrame(frame);
    if (S.phase === "done") draw();
  }
  function start() { cancelAnimationFrame(raf); reset(); last = performance.now(); raf = requestAnimationFrame(frame); }

  // reduced motion: compute the run instantly and show the finished state with its story
  function runInstant() { reset(); S.compress = 1e9; for (let i = 0; i < 4000 && S.phase !== "done"; i++) { step(.05); } S.smooth = 0; readoutT = 1; readout(0); draw(); }

  const io = new IntersectionObserver(es => { visible = es[0].isIntersecting; if (visible && !raf && S && S.phase !== "done" && !reduce) { last = performance.now(); raf = requestAnimationFrame(frame); } }, { threshold: .15 });
  io.observe($("sim"));
  ["cPlan", "cSecond", "cShared"].forEach(id => $(id).addEventListener("change", () => reduce ? runInstant() : start()));
  $("cReplay").addEventListener("click", () => reduce ? runInstant() : start());
  $("cShared").addEventListener("change", () => { if ($("cShared").checked) $("cSecond").checked = true; });
  addEventListener("resize", () => { if (S && !raf) draw(); });
  document.fonts?.ready.then(() => { if (S && !raf) draw(); });
  reduce ? runInstant() : start();
})();
