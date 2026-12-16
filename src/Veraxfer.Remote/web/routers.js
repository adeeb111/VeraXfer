'use strict';
/* Routers and switches: a command line through one of your PCs, or from this one, and configs pushed line by line. */
const HERE = 'here';
const WITH = { ssh: 'SSH', telnet: 'Telnet', console: 'Console cable' };
const viaName = id => id === HERE ? 'this PC' : tiles.has(id) ? tiles.get(id).short : 'a PC that isn\'t open';
const USUAL = { ssh: 22, telnet: 23, console: 0 };
let numbered = 0;

class RouterTile {
  constructor(via, about) {
    this.id = 'router-' + ++numbered;
    this.kind = 'router';
    this.via = via;
    this.about = about;
    /* The port too when it isn't the usual one: a console server has one address for many routers. */
    this.short = (about.port && about.port !== USUAL[about.kind] ? `${about.host}:${about.port}` : about.host);
    this.log = [];
    this.kept = 0;
    this.heard = new Set();
    const el = this.el = $('tiles').appendChild(document.createElement('article'));
    el.className = 'tile';
    const head = el.appendChild(document.createElement('div'));
    head.className = 'head';
    const name = head.appendChild(Object.assign(document.createElement('span'), { className: 'name', textContent: this.short }));
    name.append(Object.assign(document.createElement('span'), { className: 'via', textContent: `${WITH[about.kind]} · from ${viaName(via)}` }));
    this.state = head.appendChild(Object.assign(document.createElement('span'), { className: 'state' }));
    const button = (label, d, act) => {
      const b = head.appendChild(document.createElement('button'));
      b.setAttribute('aria-label', `${label}: ${this.short}`);
      b.title = label;
      b.innerHTML = icon(d);
      b.onclick = act;
      return b;
    };
    button('Save what it said', '<path d="M6 3h9l4 4v14H6zM9 12h7M9 16h7"/>', () => this.save());
    if (about.kind !== 'console') {
      button('Send files', '<path d="M12 16V4M7 9l5-5 5 5M4 20h16"/>', () => { choose(this); openSending(this); });
      button('Browse its files', '<path d="M3 6.5A1.5 1.5 0 0 1 4.5 5H9l2 2.5h8.5A1.5 1.5 0 0 1 21 9v8.5a1.5 1.5 0 0 1-1.5 1.5h-15A1.5 1.5 0 0 1 3 17.5z"/>', () => {
        choose(this);
        if (!this.about.user && !$('s-user').value.trim()) return openSending(this);
        want({ what: 'browse', routers: [routerOf(this)] });
      });
    }
    button('Close', '<path d="M6 6l12 12M18 6L6 18"/>', () => this.close());
    const box = this.box = el.appendChild(document.createElement('div'));
    box.className = 'screen term';
    this.wake = box.appendChild(Object.assign(document.createElement('div'), { className: 'wake', hidden: true }));
    this.wake.appendChild(Object.assign(document.createElement('button'), { className: 'main', textContent: 'Connect again' })).onclick = () => this.connect();

    this.term = new Terminal({ fontFamily: '"Cascadia Mono", Consolas, monospace', fontSize: 13, scrollback: 20000, cursorBlink: false,
      theme: { background: '#070c16', foreground: '#e2e8f0', cursor: '#a5a5ff', cursorAccent: '#070c16', selectionBackground: '#3b4a75' } });
    this.fit = new FitAddon.FitAddon();
    this.term.loadAddon(this.fit);
    this.term.open(box);
    this.term.attachCustomKeyEventHandler(e => {
      if (e.type !== 'keydown' || !e.ctrlKey || e.altKey) return true;
      /* Ctrl+V pastes. Ctrl+C copies when something is marked, and is Ctrl+C when nothing is. */
      if (e.code === 'KeyV') return false;
      if (e.code === 'KeyC' && this.term.hasSelection()) { this.copy(); e.preventDefault(); return false; }
      return true;
    });
    if (about.kind !== 'console') {
      box.addEventListener('dragover', e => { e.preventDefault(); box.classList.add('drop'); });
      box.addEventListener('dragleave', () => box.classList.remove('drop'));
      box.addEventListener('drop', e => { e.preventDefault(); box.classList.remove('drop'); if (e.dataTransfer.files.length) { choose(this); openSending(this, [...e.dataTransfer.files]); } });
    }
    box.addEventListener('paste', e => {
      const s = (e.clipboardData.getData('text/plain') || '').replace(/\r\n?/g, '\n');
      e.preventDefault();
      e.stopPropagation();
      /* Several lines at once into a live router is how accidents happen: they are shown first, and sent one by one. */
      if (s.trimEnd().includes('\n')) openPushing(s, this); else this.type(s.replace(/\n/g, '\r'));
    }, true);
    this.term.onData(d => this.type(d));
    this.term.onBinary(d => this.send(Uint8Array.from(d, c => c.charCodeAt(0))));
    this.term.onResize(({ cols, rows }) => { if (this.ws && this.ws.readyState === 1) this.ws.send(JSON.stringify({ cols, rows })); });
    new ResizeObserver(() => { if (box.clientWidth > 60 && box.clientHeight > 40) this.fit.fit(); }).observe(box);
    el.addEventListener('pointerdown', () => choose(this), true);
    /* What the rest of the window expects of a tile. */
    this.screen = { mode: 'control', setPace() {}, focus: () => this.term.focus() };
    this.fit.fit();
    this.connect();
  }

  connect() {
    this.wake.hidden = true;
    this.state.textContent = 'Connecting…';
    const ws = this.ws = line('term', { pc: this.via, ...this.about, cols: this.term.cols, rows: this.term.rows }), read = new TextDecoder();
    ws.binaryType = 'arraybuffer';
    ws.onopen = () => { this.on = true; this.state.textContent = ''; aim(); };
    ws.onmessage = e => {
      if (typeof e.data === 'string') return;
      const s = read.decode(e.data, { stream: true });
      this.term.write(s);
      this.keep(s);
      for (const h of this.heard) h(s);
    };
    ws.onclose = e => {
      if (this.ws !== ws) return;
      this.ws = null;
      this.on = false;
      this.state.textContent = 'Closed';
      this.term.write(`\r\n${e.reason || 'The connection ended.'}\r\n`);
      this.wake.hidden = false;
      for (const h of this.heard) h(null);
      aim();
    };
  }
  send(bytes) { if (this.ws && this.ws.readyState === 1) this.ws.send(bytes); }
  type(s) { const b = new TextEncoder().encode(s); for (let i = 0; i < b.length; i += 8000) this.send(b.slice(i, i + 8000)); }
  copy() { const s = this.term.getSelection(); navigator.clipboard.writeText(s).then(() => { toast('Copied'); this.term.clearSelection(); }, () => toast('The browser didn\'t allow copying.')); }
  /* The last ten million characters, for "Save what it said". */
  keep(s) { this.log.push(s); this.kept += s.length; while (this.kept > 1e7) this.kept -= this.log.shift().length; }
  save() {
    const a = document.createElement('a'), at = new Date(), two = n => String(n).padStart(2, '0');
    a.href = URL.createObjectURL(new Blob([plain(this.log.join('')).replace(/\r\n|\n/g, '\r\n')], { type: 'text/plain' }));
    a.download = `${this.short.replace(/[^\w.-]/g, '_')} ${at.getFullYear()}-${two(at.getMonth() + 1)}-${two(at.getDate())} ${two(at.getHours())}${two(at.getMinutes())}.log`;
    a.click();
    setTimeout(() => URL.revokeObjectURL(a.href), 10000);
  }
  close() {
    const ws = this.ws;
    this.ws = null;
    if (ws) ws.close();
    for (const h of this.heard) h(null);
    this.term.dispose();
    tiles.delete(this.id);
    this.el.remove();
    if (chosen === this) { chosen = null; choose([...tiles.values()][0] || null); }
    arrange();
  }
}

/* What a terminal shows, without the codes that colour it and move the cursor. */
const plain = s => s.replace(/\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)/g, '').replace(/\x1b\[[0-?]*[ -/]*[@-~]/g, '').replace(/\x1b[@-_()=>78].?/g, '').replace(/[^\n]\x08/g, '').replace(/[\x00-\x07\x0b-\x0c\x0e-\x1f]/g, '');

function openRouter(via, about) {
  const t = new RouterTile(via, about);
  tiles.set(t.id, t);
  arrange();
  choose(t);
  return t;
}

// ---- opening one ---------------------------------------------------------------------------------

async function openRouting(via) {
  const s = $('r-via');
  s.textContent = '';
  s.append(new Option('This PC', HERE));
  for (const t of tiles.values()) if (t.kind === 'pc' && t.on && t.screen.mode === 'control') s.append(new Option(t.short, t.id));
  s.value = via && [...s.options].some(o => o.value === via) ? via : s.value;
  $('r-say').textContent = '';
  $('known').textContent = '';
  kindChosen();
  $('routing').showModal();
  $('r-host').focus();
  try {
    for (const r of (await api('routers')).routers) {
      if (![...s.options].some(o => o.value === r.via)) continue;
      const row = $('known').appendChild(document.createElement('div')), b = row.appendChild(document.createElement('button')), x = row.appendChild(document.createElement('button'));
      b.type = x.type = 'button';
      b.className = 'open';
      b.append(r.kind === 'console' ? r.host : (r.user ? r.user + '@' : '') + r.host + (r.port === USUAL[r.kind] ? '' : ':' + r.port), Object.assign(document.createElement('span'), { textContent: `${WITH[r.kind]} · from ${viaName(r.via)}` }));
      b.onclick = () => start(r.via, r);
      x.innerHTML = icon('<path d="M6 6l12 12M18 6L6 18"/>');
      x.setAttribute('aria-label', 'Forget ' + r.host);
      x.onclick = () => { row.remove(); api('router', { pc: r.via, ...r, forget: true }).catch(() => {}); };
    }
  } catch { /* it can still be typed */ }
}
async function kindChosen() {
  const kind = $('r-kind').value, via = $('r-via').value;
  $('r-net').hidden = kind === 'console';
  $('r-cable').hidden = kind !== 'console';
  $('r-login').hidden = kind !== 'ssh';
  $('r-port').placeholder = kind === 'telnet' ? '23' : '22';
  if (kind !== 'console') return;
  const c = $('r-com');
  c.textContent = '';
  let ports = [];
  try { ports = (await api('ports', { pc: via })).ports; } catch { /* none */ }
  if ($('r-via').value !== via) return;
  for (const p of ports) c.append(new Option(p, p));
  $('r-say').textContent = ports.length ? '' : 'No console cable found on that PC.';
}
$('r-kind').onchange = $('r-via').onchange = () => { $('r-say').textContent = ''; kindChosen(); };

function start(via, r) {
  $('routing').close();
  api('router', { pc: via, kind: r.kind, host: r.host, port: r.port, user: r.user, old: r.old, speed: r.speed }).catch(() => {});
  openRouter(via, { kind: r.kind, host: r.host, port: r.kind === 'console' ? 0 : r.port, user: r.user, old: r.old ? 1 : 0, speed: r.speed });
}
$('routing-form').onsubmit = e => {
  e.preventDefault();
  const kind = $('r-kind').value, host = kind === 'console' ? $('r-com').value : $('r-host').value.trim(), user = kind === 'ssh' ? $('r-user').value.trim() : '';
  const port = Number($('r-port').value || (kind === 'telnet' ? 23 : 22));
  const wrong = !host ? kind === 'console' ? 'Plug the console cable into that PC first.' : 'Type its address.' : kind === 'ssh' && !user ? 'Type the user name.' : !(port >= 1 && port <= 65535) ? 'The port is a number up to 65535.' : '';
  $('r-say').textContent = wrong;
  if (!wrong) start($('r-via').value, { kind, host, port, user, old: $('r-old').checked, speed: Number($('r-speed').value) });
};
$('router').onclick = () => openRouting(chosen && chosen.kind === 'pc' && chosen.on ? chosen.id : chosen && chosen.via);

// ---- running commands ----------------------------------------------------------------------------

const linesOf = s => s.replace(/\r\n?/g, '\n').split('\n').map(l => l.replace(/\t/g, '    ').trimEnd()).filter(l => l.trim());
/* What routers say when they don't accept a line (SR OS, and the other common command lines). */
const WRONG = /^\s*(?:(?:MINOR|MAJOR|CRITICAL|ERROR|Error|error|ERR)\b ?:.*|% ?(?:Invalid|Incomplete|Ambiguous|Unknown|Unrecognized|Error|Bad|Cannot|Can't).*|(?:syntax error|unknown command|invalid command|Invalid input).*)$/m;
const PROMPT = /[#>$%]\s?$/;

function openPushing(text, to) {
  const open = [...tiles.values()].filter(t => t.kind === 'router' && t.on);
  if (!open.length) return toast('Open a router or switch first.');
  if (text != null) $('p-text').value = text;
  $('p-to').textContent = '';
  for (const t of open) {
    const l = $('p-to').appendChild(Object.assign(document.createElement('label'), { className: 'check' })), c = l.appendChild(Object.assign(document.createElement('input'), { type: 'checkbox', checked: t === (to || chosen) || open.length === 1 }));
    c.tile = t;
    c.onchange = counted;
    l.append(`${t.short} (${WITH[t.about.kind]})`);
  }
  counted();
  $('pushing').showModal();
  $('p-text').focus();
}
function counted() {
  const n = linesOf($('p-text').value).length, to = $('p-to').querySelectorAll(':checked').length;
  $('p-count').textContent = n === 1 ? '1 line' : `${n} lines`;
  $('p-go').disabled = !n || !to;
  $('p-go').textContent = to > 1 ? `Run on ${to}` : 'Run';
}
$('p-text').oninput = counted;
$('push').onclick = () => openPushing(null, null);
$('p-load').onclick = () => {
  const i = Object.assign(document.createElement('input'), { type: 'file' });
  i.onchange = async () => {
    const f = i.files[0];
    if (!f) return;
    const s = f.size < 5e6 ? await f.text() : '\0';
    if (s.includes('\0')) return toast('That isn\'t a text file.');
    $('p-text').value = s;
    counted();
  };
  i.click();
};
$('pushing-form').onsubmit = e => {
  e.preventDefault();
  const lines = linesOf($('p-text').value), to = [...$('p-to').querySelectorAll(':checked')].map(c => c.tile), stop = $('p-stop').checked;
  $('pushing').close();
  $('work').hidden = false;
  for (const t of to) push(t, lines, stop);
};

/* Sends a line, waits until the router shows its prompt again, and only then the next one. */
async function push(tile, lines, stopAtError) {
  const row = transferRow($('transfers'), 'Commands', 0, 'to ' + tile.short), say = words => { row.say(words); };
  if (tile.pushing) return row.end(false, 'Other commands are still running there');
  tile.pushing = true;
  let heard = '', last = performance.now(), gone = false, wrong = 0;
  const hear = s => { if (s === null) gone = true; else { heard += s; last = performance.now(); } };
  tile.heard.add(hear);
  row.stop = () => {};
  /* Ready: something came back, a moment of silence, and the last line looks like a prompt rather than our own line. */
  const ready = async sent => {
    const until = performance.now() + 30000;
    while (performance.now() < until) {
      await new Promise(r => setTimeout(r, 15));
      if (gone || row.stopped) return false;
      if (performance.now() - last < 40) continue;
      const s = plain(heard).replace(/\r+\n/g, '\n'), end = s.slice(s.lastIndexOf('\n') + 1).replace(/^.*\r/, '');
      if (s.includes('\n') && PROMPT.test(end) && !(sent && end.trimEnd().endsWith(sent.trim()))) return true;
    }
    return false;
  };
  try {
    say('Waiting for the prompt');
    tile.type('\r');
    if (!await ready('')) return row.end(false, gone ? 'The connection ended' : row.stopped ? 'Stopped before the first line' : 'No prompt there. Sign in first');
    for (let i = 0; i < lines.length; i++) {
      heard = '';
      last = performance.now();
      row.step(i, lines.length, wrong);
      tile.type(lines[i] + '\r');
      const ok = await ready(lines[i]), bad = plain(heard).replace(/\r/g, '').split('\n').slice(1).join('\n').match(WRONG);
      if (bad) wrong++;
      if (bad && stopAtError) return row.end(false, `Line ${i + 1}: ${bad[0].trim()}`);
      if (!ok) return row.end(false, gone ? `The connection ended at line ${i + 1}` : row.stopped ? `Stopped after line ${i + 1}` : `No prompt after line ${i + 1}`);
    }
    row.end(!wrong, wrong ? `${lines.length} lines, ${wrong} refused` : `${lines.length} lines, no errors shown`);
  } finally { tile.heard.delete(hear); tile.pushing = false; }
}
