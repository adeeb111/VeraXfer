/* Three networks carry one file. Pull a cable and the others carry on. Used by the page and by the film: it only moves when step() is called. */
"use strict";
class Net {
  static LINES = [
    { name: "Wi-Fi", color: "#7474FF", rate: 34 },
    { name: "Ethernet", color: "#12C2B1", rate: 40 },
    { name: "5G", color: "#F5A742", rate: 22 },
  ];

  constructor(canvas) {
    this.cv = canvas; this.ctx = canvas.getContext("2d");
    this.on = [true, true, true]; this.cutAt = [.45, .5, .55]; this.seed = 7;
    this.fresh();
  }

  rnd() { this.seed = (this.seed * 16807) % 2147483647; return this.seed / 2147483647; }

  fresh() {
    this.phase = "in"; this.t = 0; this.bits = []; this.due = [0, 0, 0];
    this.cells = Array.from({ length: Net.COLS * Net.ROWS }, () => ({ got: 0, sent: 0, line: 0 }));
  }

  size(w, h, dpr = 1) {
    this.W = w; this.H = h; this.dpr = dpr;
    this.cv.width = Math.round(w * dpr); this.cv.height = Math.round(h * dpr);
    const wide = w > 900, pad = Math.min(96, Math.max(20, w * .05));
    const gw = wide ? Math.min(w * .35, h * .62) : w - pad * 2, gap = wide ? 5 : 4;
    const c = (gw - gap * (Net.COLS - 1)) / Net.COLS, ch = wide ? c : Math.min(c, 16);
    this.grid = { x: w - pad - gw, y: wide ? h * .17 : 112, w: gw, c, ch, gap, h: ch * Net.ROWS + gap * (Net.ROWS - 1), wide };
    const g = this.grid;
    this.paths = Net.LINES.map((_, i) => {
      const y = g.y + g.h * (.18 + i * .32);
      return wide
        ? [[-40, h * (.12 + i * .13)], [w * .2, h * (.02 + i * .19)], [w * .36, y + (1 - i) * h * -.1], [g.x - 14, y]]
        : [[w * (.12 + i * .34), -30], [w * (.05 + i * .42), 30], [w * (.2 + i * .3), 62], [w * (.25 + i * .25), g.y - 8]];
    });
  }

  at(p, u) {
    const v = 1 - u, a = v * v * v, b = 3 * v * v * u, c = 3 * v * u * u, d = u * u * u;
    return [a * p[0][0] + b * p[1][0] + c * p[2][0] + d * p[3][0], a * p[0][1] + b * p[1][1] + c * p[2][1] + d * p[3][1]];
  }

  /* The line nearest to a click, or -1. */
  near(x, y) {
    let best = -1, far = 46;
    this.paths.forEach((p, i) => { for (let u = 0; u <= 1; u += .02) { const [a, b] = this.at(p, u), d = Math.hypot(a - x, b - y); if (d < far) { far = d; best = i; this.hit = u; } } });
    return best;
  }

  toggle(i, u) {
    this.on[i] = !this.on[i];
    if (this.on[i]) return;
    this.cutAt[i] = Math.min(.8, Math.max(.2, u ?? .5));
    /* What was on that line is lost on the way: its pieces go back and another line brings them. */
    for (const b of this.bits) if (b.line === i && !b.lost) { b.lost = .01; b.cell.sent--; }
  }

  /* Each line fills its own part first, then helps where something is missing. */
  next(i) {
    const n = this.cells.length, from = Math.floor(i * n / 3);
    for (let k = 0; k < n; k++) { const c = this.cells[(from + k) % n]; if (c.sent < Net.PER) return c; }
    return null;
  }

  step(dt) {
    this.t += dt;
    for (const b of this.bits) {
      if (b.lost) { b.lost += dt * 1.6; b.vy += 900 * dt; b.dy += b.vy * dt; continue; }
      b.u += dt * b.v;
      if (b.u >= 1) { b.cell.got++; b.cell.line = b.line; b.gone = true; }
    }
    this.bits = this.bits.filter(b => !b.gone && !(b.lost > 1));
    if (this.phase === "in") {
      Net.LINES.forEach((l, i) => {
        if (!this.on[i]) return;
        this.due[i] += dt * l.rate;
        while (this.due[i] >= 1) {
          this.due[i]--;
          const cell = this.next(i); if (!cell) continue;
          cell.sent++;
          this.bits.push({ line: i, u: 0, v: .42 + this.rnd() * .16, off: this.rnd() * 2 - 1, long: .5 + this.rnd(), cell, lost: 0, dy: 0, vy: 0 });
        }
      });
      if (this.cells.every(c => c.got >= Net.PER)) this.go("check");
    }
    else if (this.phase === "check" && this.t > 1.5) this.go("ok");
    else if (this.phase === "ok" && this.t > 1.3) this.go("out");
    else if (this.phase === "out" && this.t > 2) this.fresh();
  }

  go(phase) { this.phase = phase; this.t = 0; }
  get part() { return this.cells.reduce((a, c) => a + Math.min(c.got, Net.PER), 0) / (this.cells.length * Net.PER); }

  get says() {
    const n = this.on.filter(Boolean).length;
    if (this.phase === "check") return "Checking SHA-256";
    if (this.phase === "ok") return "Verified";
    if (this.phase === "out") return "Delivered to your server";
    return `${Math.floor(this.part * 100)}%  ` + (n === 0 ? "Waiting. Nothing is lost." : n === 1 ? "on 1 network" : `on ${n} networks`);
  }

  draw() {
    const { ctx, W, H, grid: g } = this;
    ctx.setTransform(this.dpr, 0, 0, this.dpr, 0, 0); ctx.clearRect(0, 0, W, H); ctx.lineCap = "round";
    const spread = g.wide ? 17 : 9;
    this.paths.forEach((p, i) => {
      const on = this.on[i];
      ctx.strokeStyle = Net.LINES[i].color; ctx.lineWidth = 1.2;
      for (let k = -2; k <= 2; k++) {
        ctx.globalAlpha = on ? .2 : .1;
        for (const [a, b] of on ? [[0, 1]] : [[0, this.cutAt[i] - .05], [this.cutAt[i] + .05, 1]]) {
          ctx.beginPath();
          for (let u = a; u <= b + .001; u += .025) { const [x, y] = this.at(p, Math.min(u, b)); const o = k * spread * .5 * (1 - .55 * u); u === a ? ctx.moveTo(x, y + o) : ctx.lineTo(x, y + o); }
          ctx.stroke();
        }
      }
      if (!on) for (const u of [this.cutAt[i] - .05, this.cutAt[i] + .05]) { const [x, y] = this.at(p, u); ctx.globalAlpha = 1; ctx.fillStyle = Net.LINES[i].color; ctx.beginPath(); ctx.arc(x, y, 6, 0, 7); ctx.fill(); }
    });
    for (const b of this.bits) {
      const p = this.paths[b.line], [x, y] = this.at(p, b.u), [x2, y2] = this.at(p, Math.min(1, b.u + .012)), o = b.off * spread * (1 - .55 * b.u), l = Math.hypot(x2 - x, y2 - y) || 1, len = (g.wide ? 11 : 6) * b.long;
      ctx.globalAlpha = b.lost ? Math.max(0, 1 - b.lost) : .95; ctx.strokeStyle = Net.LINES[b.line].color; ctx.lineWidth = g.wide ? 4 : 3;
      ctx.beginPath(); ctx.moveTo(x, y + o + b.dy); ctx.lineTo(x + (x2 - x) / l * len, y + o + b.dy + (y2 - y) / l * len); ctx.stroke();
    }
    this.cells.forEach((c, k) => {
      const col = k % Net.COLS, row = Math.floor(k / Net.COLS); let x = g.x + col * (g.c + g.gap), y = g.y + row * (g.ch + g.gap);
      ctx.globalAlpha = 1; ctx.fillStyle = "#1A2440"; this.box(x, y, g.c, g.ch);
      if (!c.got) return;
      let a = 1;
      if (this.phase === "check") a = k / this.cells.length < this.t / 1.4 ? 1 : .38;
      if (this.phase === "out") { const u = Math.min(1, Math.max(0, (this.t - (Net.COLS - col) * .05 - row * .012) / .55)), e = u * u * (3 - 2 * u); x += e * (W - g.x + 40); a = 1 - e * .4; }
      ctx.globalAlpha = a; ctx.fillStyle = Net.LINES[c.line].color; const f = Math.min(1, c.got / Net.PER); this.box(x, y + g.ch * (1 - f), g.c, g.ch * f);
    });
    ctx.globalAlpha = 1;
    const y = g.y + g.h + (g.wide ? 34 : 24), done = this.phase === "ok" || this.phase === "out"; let x = g.x;
    if (done) {
      ctx.fillStyle = "#22C55E"; ctx.beginPath(); ctx.arc(x + 10, y, 10, 0, 7); ctx.fill();
      ctx.strokeStyle = "#fff"; ctx.lineWidth = 2.4; ctx.lineJoin = "round"; ctx.beginPath(); ctx.moveTo(x + 5.5, y + .5); ctx.lineTo(x + 9, y + 4); ctx.lineTo(x + 15, y - 3.5); ctx.stroke(); x += 30;
    }
    ctx.fillStyle = "#fff"; ctx.font = `600 ${g.wide ? 20 : 16}px Barlow, system-ui, sans-serif`; ctx.textBaseline = "middle"; ctx.fillText(this.says, x, y);
  }

  box(x, y, w, h) { const { ctx } = this; ctx.beginPath(); ctx.roundRect(x, y, w, h, Math.min(5, w / 4, h / 2)); ctx.fill(); }
}
Net.COLS = 14; Net.ROWS = 9; Net.PER = 8;
if (typeof window !== "undefined") window.Net = Net;
