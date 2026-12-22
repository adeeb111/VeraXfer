'use strict';
/* One remote screen inside a box: its picture, mouse, touch, keys and clipboard. The window shows several. */
const SHAPES = new Set(['text', 'pointer', 'wait', 'progress', 'crosshair', 'nwse-resize', 'nesw-resize', 'ew-resize', 'ns-resize', 'move', 'not-allowed']);
const MAC = /Mac|iPhone|iPad/.test(navigator.platform);

class RemoteScreen {
  /* hooks: state(mode, hidden), drawn(), closed(opened, reason), copied(text, yours), files(list), dropped(fileList), pasted() */
  constructor(box, hooks) {
    this.box = box;
    this.hooks = hooks;
    this.live = null;
    this.mode = 'view';
    this.may = { paste: false, files: false, network: false };
    this.rightNext = false;
    this.zoom = 1;
    this.x = this.y = 0;
    this.pointer = { x: 0, y: 0 };
    this.pace = 33;
    this.acted = -Infinity;
    this.heard = 0;
    this.said = 0;
    this.coming = 0;
    this.screens = 1;
    this.showing = 0;
    this.canvas = box.appendChild(document.createElement('canvas'));
    this.canvas.tabIndex = 0;
    this.canvas.setAttribute('aria-label', 'The PC\'s screen');
    this.pen = this.canvas.getContext('2d', { alpha: false });
    this.dot = box.appendChild(document.createElement('div'));
    this.dot.className = 'dot';
    this.note = box.appendChild(document.createElement('p'));
    this.note.className = 'note';
    this.note.hidden = true;
    this.strip = box.appendChild(document.createElement('p'));
    this.strip.className = 'strip';
    this.strip.setAttribute('role', 'status');
    this.strip.textContent = 'A program running as administrator is in front there. Windows lets only that PC\'s own keyboard and mouse use it.';
    this.strip.hidden = true;
    new ResizeObserver(() => this.place()).observe(box);
    /* The PC says something at least every 3 seconds. Silence means the line is gone, though nobody said so: Wi-Fi lost, or this PC slept. */
    setInterval(() => {
      if (!this.live || this.live.readyState !== 1) return;
      if (performance.now() - this.heard > 12000 + this.coming / 16) this.lost(); else this.here();
    }, 2000);
    /* Nobody looks at a hidden window: a picture now and then is enough, and spares the other PC. */
    document.addEventListener('visibilitychange', () => this.setPace(this.pace));
    this.mouse();
    this.keys();
  }

  // ---- the line ----------------------------------------------------------------------------------

  open(ws) {
    let opened = false, drawing = Promise.resolve();
    this.live = ws;
    ws.binaryType = 'arraybuffer';
    ws.onopen = () => { opened = true; this.heard = performance.now(); this.setPace(this.pace); };
    ws.onmessage = e => {
      this.heard = performance.now();
      this.coming = 0;
      this.here();
      if (typeof e.data === 'string') this.told(JSON.parse(e.data));
      else drawing = drawing.then(() => this.draw(e.data)).catch(() => ws.close());
    };
    ws.onclose = e => { if (this.live === ws) this.live = null; this.hooks.closed(opened, e.reason); };
  }
  close() { if (this.live) this.live.close(); }
  /* A goodbye would wait for an answer that isn't coming. */
  lost() {
    const ws = this.live;
    this.live = null;
    ws.onmessage = ws.onclose = null;
    ws.close();
    this.hooks.closed(true, '');
  }
  nextScreen() { this.send({ t: 'screen', n: (this.showing + 1) % this.screens }); }
  send(m) { if (this.live && this.live.readyState === 1) { this.said = performance.now(); this.live.send(JSON.stringify(m)); } }
  /* The PC lets go of held keys, and then of the line, when it hears nothing for 8 seconds. */
  here() { if (performance.now() - this.said > 1500) this.send({ t: 'here' }); }
  act(m) {
    if (this.mode !== 'control') return;
    /* What is copied there just after you typed or clicked in this view is what you copied. */
    if (m.t === 'button' || m.t === 'key' || m.t === 'text') this.acted = performance.now();
    this.send(m);
  }
  setPace(ms) { this.pace = ms; this.send({ t: 'pace', ms: document.hidden ? 2000 : ms }); }
  focus() { this.canvas.focus({ preventScroll: true }); }

  told(m) {
    /* A large picture follows: at 16 KB a second it may take this long. */
    if (m.t === 'beat') this.coming = m.bytes || 0;
    else if (m.t === 'pointer') { this.pointer = m; this.place(); }
    else if (m.t === 'copied') this.hooks.copied(m.text, performance.now() - this.acted < 5000);
    else if (m.t === 'files') this.hooks.files(m.files);
    else if (m.t === 'shape') this.canvas.style.cursor = SHAPES.has(m.shape) ? m.shape : 'default';
    else if (m.t === 'state') {
      this.screens = m.screens || 1;
      this.showing = m.showing || 0;
      this.strip.hidden = !m.blocked;
      const hidden = m.state === 'hidden';
      if (!hidden) this.mode = m.state;
      this.may = m;
      this.say(hidden ? 'Locked, or asking for an administrator. The picture comes back by itself.' : '');
      this.hooks.state(this.mode, hidden);
    }
  }
  say(words) { this.note.textContent = words; this.note.hidden = !words; }

  // ---- the picture -------------------------------------------------------------------------------

  async draw(data) {
    const v = new DataView(data), n = v.getUint32(0, true), w = v.getUint16(4, true), h = v.getUint16(6, true), count = v.getUint32(8, true);
    const at = [], making = [];
    let moved = false;
    for (let i = 0, o = 12; i < count; i++) {
      const size = v.getUint32(o + 8, true);
      at.push([v.getUint16(o, true), v.getUint16(o + 2, true)]);
      making.push(createImageBitmap(new Blob([new Uint8Array(data, o + 12, size)], { type: 'image/jpeg' })));
      o += 12 + size;
      moved = data.byteLength - o === 10;
    }
    if (!count) moved = data.byteLength === 22;
    /* All pieces first, then all at once, so the picture never shows half an update. */
    const ready = await Promise.all(making), o = data.byteLength - 10;
    if (this.canvas.width !== w || this.canvas.height !== h) { this.canvas.width = w; this.canvas.height = h; this.place(); }
    /* What scrolled: a part of this picture moves first, then the new pieces go over it. */
    if (moved) {
      const [x, y, W, H, from] = [0, 2, 4, 6, 8].map(k => v.getUint16(o + k, true));
      this.pen.drawImage(this.canvas, x, from, W, H, x, y, W, H);
    }
    ready.forEach((b, i) => { this.pen.drawImage(b, at[i][0], at[i][1]); b.close(); });
    this.send({ t: 'shown', n });
    this.hooks.drawn();
  }

  place() {
    const W = this.box.clientWidth, H = this.box.clientHeight, c = this.canvas;
    const s = (Math.min(W / c.width, H / c.height) || 1) * this.zoom, w = c.width * s, h = c.height * s;
    this.x = w <= W ? (W - w) / 2 : Math.min(0, Math.max(W - w, this.x));
    this.y = h <= H ? (H - h) / 2 : Math.min(0, Math.max(H - h, this.y));
    c.style.transform = `translate(${this.x}px, ${this.y}px) scale(${s})`;
    this.dot.hidden = this.pointer.x < 0;
    this.dot.style.left = this.x + this.pointer.x * w + 'px';
    this.dot.style.top = this.y + this.pointer.y * h + 'px';
  }

  // ---- mouse and touch ---------------------------------------------------------------------------

  spot(e) {
    const r = this.canvas.getBoundingClientRect();
    return { x: Math.min(1, Math.max(0, (e.clientX - r.left) / r.width)), y: Math.min(1, Math.max(0, (e.clientY - r.top) / r.height)) };
  }
  /* The newest place only, once per drawn frame: a fast mouse says far more than a PC needs. */
  move(p) {
    if (!this.moved) requestAnimationFrame(() => { const m = this.moved; this.moved = null; if (m) this.act({ t: 'move', ...m }); });
    this.moved = p;
  }
  settle(p) { this.moved = null; this.act({ t: 'move', ...p }); }
  button(b, down) { this.act({ t: 'button', b, down }); }
  click(b) { this.button(b, true); this.button(b, false); }

  mouse() {
    const box = this.box, fingers = new Map();
    let touch = null;
    const two = () => {
      const [a, b] = [...fingers.values()];
      return { x: (a.clientX + b.clientX) / 2, y: (a.clientY + b.clientY) / 2, apart: Math.hypot(a.clientX - b.clientX, a.clientY - b.clientY) };
    };
    box.addEventListener('contextmenu', e => e.preventDefault());
    box.addEventListener('pointerdown', e => {
      if (e.target.closest('button')) return;
      if (e.pointerType === 'mouse') {
        box.classList.add('mouse');
        this.focus();
        box.setPointerCapture(e.pointerId);
        this.settle(this.spot(e));
        this.button(e.button, true);
        e.preventDefault();
        return;
      }
      box.classList.remove('mouse');
      fingers.set(e.pointerId, e);
      if (fingers.size === 1) {
        touch = { x: e.clientX, y: e.clientY, at: this.spot(e), kind: 'tap' };
        const t = touch;
        t.hold = setTimeout(() => { if (touch === t && t.kind === 'tap') { t.kind = 'drag'; this.settle(t.at); this.button(0, true); } }, 450);
      } else if (fingers.size === 2 && touch) {
        clearTimeout(touch.hold);
        if (touch.kind === 'drag') this.button(0, false);
        touch = { ...two(), kind: 'two', zoom: this.zoom, start: two() };
      }
    });
    box.addEventListener('pointermove', e => {
      if (e.pointerType === 'mouse') return this.move(this.spot(e));
      if (!fingers.has(e.pointerId) || !touch) return;
      fingers.set(e.pointerId, e);
      if (touch.kind === 'two') {
        const now = two();
        if (!touch.does && Math.abs(now.apart - touch.start.apart) > 24) touch.does = 'zoom';
        if (!touch.does && Math.hypot(now.x - touch.start.x, now.y - touch.start.y) > 12) touch.does = 'scroll';
        if (touch.does === 'zoom') {
          const before = this.zoom, r = box.getBoundingClientRect();
          this.zoom = Math.min(6, Math.max(1, touch.zoom * now.apart / touch.start.apart));
          const k = this.zoom / before;
          this.x = now.x - r.left - (touch.x - r.left - this.x) * k;
          this.y = now.y - r.top - (touch.y - r.top - this.y) * k;
          this.place();
        } else if (touch.does === 'scroll') this.act({ t: 'wheel', x: Math.round((touch.x - now.x) * 3), y: Math.round((touch.y - now.y) * 3) });
        if (touch.does) { touch.x = now.x; touch.y = now.y; }
        return;
      }
      if (touch.kind === 'drag') return this.move(this.spot(e));
      if (touch.kind === 'tap' && Math.hypot(e.clientX - touch.x, e.clientY - touch.y) < 8) return;
      clearTimeout(touch.hold);
      /* One finger moves the picture when it is larger than the window, and the pointer when it isn't. */
      if (this.zoom > 1) { this.x += e.clientX - touch.x; this.y += e.clientY - touch.y; this.place(); touch.x = e.clientX; touch.y = e.clientY; } else this.move(this.spot(e));
      touch.kind = 'move';
    });
    const up = e => {
      if (e.pointerType === 'mouse') { if (box.hasPointerCapture(e.pointerId) || e.type === 'pointerup') { this.settle(this.spot(e)); this.button(e.button, false); } return; }
      if (!fingers.delete(e.pointerId) || !touch) return;
      clearTimeout(touch.hold);
      if (touch.kind === 'tap' && e.type === 'pointerup') { this.settle(touch.at); this.click(this.rightNext ? 2 : 0); this.rightNext = false; if (this.live && this.live.readyState === 1) this.hooks.state(this.mode, false); }
      if (touch.kind === 'drag') { this.settle(this.spot(e)); this.button(0, false); }
      if (fingers.size === 0) touch = null; else touch.kind = 'over';
    };
    box.addEventListener('pointerup', up);
    box.addEventListener('pointercancel', up);
    box.addEventListener('wheel', e => { const k = e.deltaMode === 1 ? 40 : 1; this.act({ t: 'wheel', x: Math.round(e.deltaX * k), y: Math.round(e.deltaY * k) }); e.preventDefault(); }, { passive: false });
    box.addEventListener('dragover', e => { e.preventDefault(); box.classList.add('drop'); });
    box.addEventListener('dragleave', () => box.classList.remove('drop'));
    box.addEventListener('drop', e => { e.preventDefault(); box.classList.remove('drop'); if (e.dataTransfer.files.length) this.hooks.dropped([...e.dataTransfer.files]); });
  }

  // ---- keys and paste ----------------------------------------------------------------------------

  /* On a Mac the Command key does what Ctrl does on the PC. */
  code(e) { return MAC && e.code === 'MetaLeft' ? 'ControlLeft' : MAC && e.code === 'MetaRight' ? 'ControlRight' : e.code; }

  keys() {
    const pasting = e => !e.altKey && ((e.code === 'KeyV' && (e.ctrlKey || (MAC && e.metaKey))) || (e.code === 'Insert' && e.shiftKey && !e.ctrlKey));
    this.canvas.addEventListener('keydown', e => {
      if (this.mode !== 'control') return;
      /* The browser answers this key with a paste event, which carries what you copied here. */
      if (pasting(e)) { this.pasteKey = e.code; return; }
      this.act({ t: 'key', code: this.code(e), down: true });
      e.preventDefault();
    });
    this.canvas.addEventListener('keyup', e => {
      if (this.pasteKey === e.code) { this.pasteKey = null; return; }
      this.act({ t: 'key', code: this.code(e), down: false });
      e.preventDefault();
    });
    this.canvas.addEventListener('paste', e => {
      e.preventDefault();
      if (e.clipboardData.files.length) return this.hooks.pasted();
      const s = e.clipboardData.getData('text/plain');
      /* There first, then the same keys there: so it lands wherever that program puts a paste. */
      if (s) this.act({ t: 'paste', s });
      this.press(this.pasteKey || 'KeyV');
    });
    /* Looking away with a key down would leave it down on the PC. */
    this.canvas.addEventListener('blur', () => this.send({ t: 'release' }));
    addEventListener('blur', () => this.send({ t: 'release' }));
    addEventListener('pagehide', () => this.send({ t: 'release' }));
  }
  press(code) { this.act({ t: 'key', code, down: true }); this.act({ t: 'key', code, down: false }); }
  chord(...codes) { codes.forEach(code => this.act({ t: 'key', code, down: true })); codes.reverse().forEach(code => this.act({ t: 'key', code, down: false })); }
  type(s) { for (let i = 0; i < s.length; i += 400) this.act({ t: 'text', s: s.slice(i, i + 400) }); }
}

const sizeOf = n => n < 1e3 ? `${n} B` : n < 1e6 ? `${(n / 1e3).toFixed(0)} KB` : n < 1e9 ? `${(n / 1e6).toFixed(1)} MB` : `${(n / 1e9).toFixed(2)} GB`;

/* One line in a list of transfers: name, bar, state, and a button to stop it. */
function transferRow(list, name, size, where) {
  const li = list.appendChild(document.createElement('li'));
  const put = (tag, cls, text) => { const e = li.appendChild(document.createElement(tag)); e.className = cls; if (text) e.textContent = text; return e; };
  put('span', 'what', name).title = name;
  const bar = put('progress', 'bar');
  bar.max = 1;
  bar.value = 0;
  bar.setAttribute('aria-label', 'Progress of ' + name);
  const state = put('span', 'how', size ? `${sizeOf(size)} · ${where}` : where), x = put('button', 'x', '×');
  x.setAttribute('aria-label', 'Stop ' + name);
  li.classList.add('here');
  const row = {
    li, x,
    stopped: false,
    gone() { li.remove(); },
    /* One of VeraXfer's own transfers. */
    show(part, kind, words) {
      li.className = kind === 'done' ? 'ok' : kind === 'failed' ? 'bad' : '';
      bar.value = part;
      state.textContent = state.title = words ? `${words} · ${where}` : where;
    },
    stop: null,
    at(part) { bar.value = part; state.textContent = `${Math.min(99, Math.floor(part * 100))}% of ${sizeOf(size)} · ${where}`; },
    say(words) { state.textContent = `${words} · ${where}`; },
    step(n, all, wrong) { bar.value = n / all; state.textContent = `Line ${n + 1} of ${all}${wrong ? `, ${wrong} refused` : ''} · ${where}`; },
    end(ok, words) {
      row.over = true;
      bar.value = ok ? 1 : bar.value;
      li.classList.add(ok ? 'ok' : 'bad');
      state.textContent = state.title = `${words} · ${where}`;
      x.setAttribute('aria-label', 'Remove from the list');
    },
  };
  x.onclick = () => { if (row.over) return li.remove(); row.stopped = true; if (row.stop) row.stop(); else row.end(false, 'Stopped'); };
  list.hidden = false;
  li.scrollIntoView({ block: 'nearest' });
  return row;
}
