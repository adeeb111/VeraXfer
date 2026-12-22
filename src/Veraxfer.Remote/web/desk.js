'use strict';
const $ = id => document.getElementById(id);
/* The word that lets this window act. It is taken out of the address at once, and kept for a reload of this window only. */
const word = location.hash.slice(1) || sessionStorage.getItem('word') || '';
sessionStorage.setItem('word', word);
history.replaceState(null, '', '/');

async function api(path, body) {
  const r = await fetch('/api/' + path, { method: 'POST', headers: { 'X-Desk': word }, body: JSON.stringify(body || {}) });
  const a = await r.json();
  if (!r.ok) throw Object.assign(new Error(a.error || 'Something went wrong.'), a);
  return a;
}
/* A live line to this program on this PC, which carries it on to the other one. */
const line = (what, about) => new WebSocket(`ws://${location.host}/${what}?${new URLSearchParams(about)}`, ['vxr', word]);
let toasting;
function toast(words) {
  $('toast').textContent = words;
  $('toast').hidden = false;
  clearTimeout(toasting);
  toasting = setTimeout(() => { $('toast').hidden = true; }, 2500);
}
const icon = d => `<svg viewBox="0 0 24 24" aria-hidden="true">${d}</svg>`;

// ---- the tiles -----------------------------------------------------------------------------------

const tiles = new Map();
let chosen = null;

class Tile {
  constructor(id, name) {
    this.id = id;
    this.kind = 'pc';
    this.short = name;
    const el = this.el = $('tiles').appendChild(document.createElement('article'));
    el.className = 'tile';
    const head = el.appendChild(document.createElement('div'));
    head.className = 'head';
    head.append(Object.assign(document.createElement('span'), { className: 'name', textContent: this.short }));
    this.state = head.appendChild(Object.assign(document.createElement('span'), { className: 'state' }));
    const button = (label, d, act) => {
      const b = head.appendChild(document.createElement('button'));
      b.setAttribute('aria-label', `${label}: ${this.short}`);
      b.title = label;
      b.innerHTML = icon(d);
      b.onclick = act;
      return b;
    };
    this.net = button('Router or switch behind it', '<rect x="3" y="13" width="18" height="7" rx="1.5"/><path d="M7 16.5h.01M10.5 16.5h.01M12 13V8M8.5 6.5a5 5 0 0 1 7 0"/>', () => { choose(this); openRouting(this.id); });
    this.give = button('Send files', '<path d="M12 16V4M7 9l5-5 5 5M4 20h16"/>', () => { choose(this); openSending(this); });
    this.look = button('Browse its files', '<path d="M3 6.5A1.5 1.5 0 0 1 4.5 5H9l2 2.5h8.5A1.5 1.5 0 0 1 21 9v8.5a1.5 1.5 0 0 1-1.5 1.5h-15A1.5 1.5 0 0 1 3 17.5z"/>', () => { choose(this); want({ what: 'browse', pcs: [this.id] }); });
    this.which = button('Next screen', '', () => { choose(this); if (this.screen.may.allScreens) this.screen.nextScreen(); else toast(`${this.short} shows only its main screen to this PC. Change it there, under Remote.`); });
    this.task = button('Task Manager', '', () => { choose(this); this.screen.chord('ControlLeft', 'ShiftLeft', 'Escape'); });
    this.task.textContent = 'Tasks';
    this.leave = button('Disconnect', '<path d="M6 6l12 12M18 6L6 18"/>', () => { this.left = true; if (this.screen.live) this.screen.close(); else this.off('Disconnected.'); });
    const box = el.appendChild(document.createElement('div'));
    box.className = 'screen';
    this.wake = box.appendChild(Object.assign(document.createElement('div'), { className: 'wake', hidden: true }));
    this.wake.appendChild(Object.assign(document.createElement('button'), { className: 'main', textContent: 'Connect' })).onclick = () => { this.since = 0; this.connect(); };
    this.wake.appendChild(Object.assign(document.createElement('button'), { textContent: 'Remove' })).onclick = () => this.remove();
    el.addEventListener('pointerdown', () => choose(this), true);
    this.screen = new RemoteScreen(box, {
      state: (mode, hidden) => {
        this.on = true;
        /* A locked PC has no picture to wait for. */
        if (hidden) this.tries = this.since = 0;
        this.which.hidden = this.screen.screens < 2;
        this.which.textContent = `Screen ${this.screen.showing + 1} of ${this.screen.screens}`;
        this.wake.hidden = true;
        this.state.textContent = hidden ? 'Locked' : mode === 'control' ? '' : 'View only';
        this.leave.hidden = false;
        this.net.hidden = !this.screen.may.network;
        this.give.hidden = this.look.hidden = !this.screen.may.files;
        this.task.hidden = mode !== 'control';
        aim();
      },
      /* Only a picture proves the line works again; until then the pauses go on growing. */
      drawn: () => { this.tries = this.since = 0; },
      closed: (opened, reason) => {
        if (reason === 'again') { this.drop(); openAdding(this.short, `${this.short} no longer allows this PC. Add it again.`); return; }
        const words = { busy: 'Somebody else is connected to it.', stopped: 'Stopped on that PC. Somebody there has to let this one back in, under Remote.', off: 'Remote control was turned off there.' }[reason];
        /* A line that was working and broke is tried again by itself. Not when somebody there ended it, nor when you did. */
        if (!this.left && reason !== 'stopped' && reason !== 'off' && (this.on || this.since)) return this.retry();
        this.off(this.left ? 'Disconnected.' : words || reason || 'The connection ended.');
      },
      /* Straight into this PC's clipboard only just after you acted in this view; otherwise only when you say so. */
      copied: (text, yours) => {
        const ask = () => this.offer('Text copied there', 'Copy here', () => navigator.clipboard.writeText(text));
        if (yours) navigator.clipboard.writeText(text).then(() => toast(`Copied from ${this.short}`), ask); else ask();
      },
      files: list => this.offer(list.length === 1 ? list[0].folder ? list[0].name : `${list[0].name} · ${sizeOf(list[0].size)}` : `${list.length} items`, 'Save to this PC', () => want({ what: 'fetch', pcs: [this.id], paths: list.map(f => f.path) })),
      dropped: files => { choose(this); if (this.on && this.screen.may.files) drop(files, { pcs: [this.id] }); },
      pasted: () => this.screen.may.files ? want({ what: 'paste', pcs: [this.id] }) : toast(`${this.short} doesn't share files with this PC.`),
    });
    this.off('');
    this.connect();
  }

  connect() {
    clearTimeout(this.waiting);
    this.left = false;
    this.wake.hidden = true;
    this.screen.say(this.since ? 'Connection lost. Trying again…' : 'Connecting…');
    this.screen.open(line('live', { pc: this.id }));
  }
  /* After 1, 2, 4, 8 and then every 15 seconds, for ten minutes. */
  retry() {
    this.since = this.since || performance.now();
    if (performance.now() - this.since > 600000) return this.off('The connection was lost.');
    const since = this.since;
    this.off('Connection lost. Trying again…');
    this.since = since;
    this.state.textContent = 'Trying again';
    this.leave.hidden = false;
    this.tries = (this.tries || 0) + 1;
    this.waiting = setTimeout(() => this.connect(), Math.min(15000, 500 * 2 ** this.tries));
  }
  off(why) {
    clearTimeout(this.waiting);
    this.since = 0;
    this.on = false;
    this.state.textContent = 'Not connected';
    this.net.hidden = this.give.hidden = this.look.hidden = this.task.hidden = this.which.hidden = this.leave.hidden = true;
    this.screen.say(why || ' ');
    this.wake.hidden = !why;
    aim();
  }
  /* Something copied there, waiting for you to want it here. */
  offer(words, button, act) {
    if (this.offered) this.offered.remove();
    const o = this.offered = this.el.appendChild(document.createElement('div'));
    o.className = 'offer';
    o.append(Object.assign(document.createElement('span'), { textContent: words }));
    const b = o.appendChild(Object.assign(document.createElement('button'), { textContent: button }));
    b.onclick = () => { act(); o.remove(); };
  }
  drop() {
    tiles.delete(this.id);
    this.el.remove();
    if (chosen === this) choose([...tiles.values()][0] || null);
    arrange();
  }
  async remove() {
    clearTimeout(this.waiting);
    this.screen.hooks.closed = () => {};
    this.screen.close();
    this.drop();
    try { await api('forget', { pc: this.id }); } catch (e) { toast(e.message); }
  }
}

/* The chosen PC gets the keyboard and the smoothest picture; the others are kept live with fewer updates. */
function choose(t) {
  if (chosen === t) return;
  chosen = t;
  for (const x of tiles.values()) {
    x.el.classList.toggle('on', x === t);
    x.screen.setPace(x === t ? 33 : 200);
  }
  if (t) t.screen.focus();
  aim();
}
function aim() {
  const p = $('target');
  p.textContent = '';
  if (!chosen) return;
  if (!chosen.on) { p.textContent = `${chosen.short} isn't connected`; return; }
  p.append(chosen.screen.mode === 'control' ? 'Typing goes to ' : 'Looking at ', Object.assign(document.createElement('b'), { textContent: chosen.short }));
}
function arrange() {
  $('send').hidden = !tiles.size;
  $('add').classList.toggle('main', !tiles.size);
  $('push').hidden = ![...tiles.values()].some(t => t.kind === 'router');
  const n = tiles.size, one = $('tiles').classList.contains('one') && n > 1;
  $('tiles').style.setProperty('--across', n <= 1 ? 1 : n <= 4 ? 2 : n <= 9 ? 3 : 4);
  $('tiles').style.setProperty('--side', Math.max(1, n - 1));
  $('layout').hidden = n < 2;
  $('layout').setAttribute('aria-pressed', one);
  const empty = $('empty');
  if (n && empty) empty.remove();
  if (!n && !empty) {
    const e = $('tiles').appendChild(Object.assign(document.createElement('p'), { id: 'empty' }));
    e.append(Object.assign(document.createElement('b'), { textContent: 'No PCs yet' }), 'Add one and it shows here live. Or open a router or switch.');
  }
}
$('layout').onclick = () => { $('tiles').classList.toggle('one'); arrange(); if (chosen) chosen.screen.focus(); };
/* In full screen the browser hands over Alt+Tab, Ctrl+W and the Windows key too. Holding Esc leaves it. */
$('full').onclick = async () => {
  if (document.fullscreenElement) return document.exitFullscreen();
  await document.documentElement.requestFullscreen();
  if (navigator.keyboard && navigator.keyboard.lock) { await navigator.keyboard.lock(); toast('All keys go to the PC. Hold Esc to leave.'); }
  if (chosen) chosen.screen.focus();
};
// ---- files: VeraXfer itself sends and fetches them; this only says what, and shows how it goes ----

const want = body => api('do', body).catch(e => toast(e.message));
const canTake = t => t.on && (t.kind === 'pc' ? t.screen.may.files : t.about.kind !== 'console');
let dropped = null;

function openSending(to, files) {
  const all = [...tiles.values()].filter(canTake);
  if (!all.length) return toast('No PC or router here takes files now.');
  dropped = files || null;
  $('s-what').hidden = !dropped;
  $('s-what').textContent = dropped ? dropped.map(f => f.name).join(', ') : '';
  $('s-go').textContent = dropped ? 'Send' : 'Choose files';
  $('s-go-folder').hidden = $('s-go-paste').hidden = !!dropped;
  $('s-say').textContent = '';
  $('s-to').textContent = '';
  for (const t of all) {
    const l = $('s-to').appendChild(Object.assign(document.createElement('label'), { className: 'check' })), c = l.appendChild(Object.assign(document.createElement('input'), { type: 'checkbox', checked: t === to || all.length === 1 }));
    c.tile = t;
    c.onchange = sendable;
    l.append(t.short);
  }
  const r = [to, ...all].find(t => t && t.about && t.about.user);
  if (r) $('s-user').value = r.about.user;
  sendable();
  if (!$('sending').open) $('sending').showModal();
}
function sendable() {
  const to = [...$('s-to').querySelectorAll(':checked')].map(c => c.tile);
  $('s-router').hidden = !to.some(t => t.kind !== 'pc');
  for (const b of ['s-go', 's-go-folder', 's-go-paste']) $(b).disabled = !to.length;
}
const routerOf = t => {
  const how = $('s-with').value;
  return { via: t.via, host: t.about.host, port: how === 'ftp' ? 21 : t.about.kind === 'ssh' ? t.about.port : 22, user: $('s-user').value.trim() || t.about.user || '', with: how, old: !!t.about.old, folder: $('s-folder').value.trim() };
};
function sendNow(what) {
  const to = [...$('s-to').querySelectorAll(':checked')].map(c => c.tile), routers = to.filter(t => t.kind !== 'pc');
  if (routers.length && !$('s-user').value.trim()) { $('s-say').textContent = 'Type the user name for the routers.'; return; }
  const where = { pcs: to.filter(t => t.kind === 'pc').map(t => t.id), routers: routers.map(routerOf) };
  $('sending').close();
  if (dropped) drop(dropped, where); else want({ what, ...where });
}
$('send').onclick = () => openSending(chosen && canTake(chosen) ? chosen : null);
$('sending-form').onsubmit = e => { e.preventDefault(); sendNow('files'); };
$('s-go-folder').onclick = () => sendNow('folder');
$('s-go-paste').onclick = () => sendNow('paste');

/* A browser gives what is in a dropped file but not where it lies, so it is first taken in on this PC. */
async function drop(files, where) {
  $('work').hidden = false;
  const paths = [];
  for (const f of files) {
    const row = transferRow($('transfers'), f.name, f.size, 'from the drop'), x = new XMLHttpRequest();
    row.stop = () => x.abort();
    await new Promise(done => {
      x.upload.onprogress = e => row.at(e.loaded / Math.max(1, f.size));
      x.onloadend = () => {
        let r = {};
        try { r = JSON.parse(x.responseText); } catch { /* no answer */ }
        if (r.path) { paths.push(r.path); row.gone(); } else row.end(false, row.stopped ? 'Stopped' : r.error || 'For a folder, use Send files');
        done();
      };
      x.open('POST', `/api/drop?name=${encodeURIComponent(f.name)}`);
      x.setRequestHeader('X-Desk', word);
      x.send(f);
    });
  }
  if (paths.length) want({ what: 'dropped', ...where, paths });
}

const rows = new Map(), forgotten = new Set();
let first = true;
function showJobs(jobs) {
  const now = new Set();
  for (const j of jobs) {
    const key = j.id + j.with;
    /* What was finished before this window opened is in VeraXfer's history. */
    if (first && j.state === 'done') forgotten.add(key);
    if (forgotten.has(key)) continue;
    now.add(key);
    let row = rows.get(key);
    if (!row) {
      $('work').hidden = false;
      rows.set(key, row = transferRow($('transfers'), j.name, j.size, j.with));
      row.stop = null;
      row.act = row.li.insertBefore(Object.assign(document.createElement('button'), { className: 'act' }), row.x);
      row.act.onclick = () => want({ what: row.job.state === 'going' || row.job.state === 'waiting' ? 'pause' : 'resume', id: row.job.id });
      row.x.onclick = () => { if (row.job.state !== 'done') want({ what: 'remove', id: row.job.id }); forgotten.add(key); rows.delete(key); row.gone(); };
      row.x.setAttribute('aria-label', 'Remove ' + j.name);
      row.seen = [performance.now(), j.done];
    }
    const t = performance.now(), past = (t - row.seen[0]) / 1000;
    if (past > 0.9) { row.speed = Math.max(0, (j.done - row.seen[1]) / past); row.seen = [t, j.done]; }
    row.job = j;
    row.act.hidden = j.state === 'done';
    row.act.textContent = j.state === 'going' || j.state === 'waiting' ? 'Pause' : j.state === 'paused' ? 'Resume' : 'Try again';
    row.show(j.size ? j.done / j.size : j.state === 'done' ? 1 : 0, j.state,
      j.state === 'going' ? j.say || `${Math.floor(100 * j.done / Math.max(1, j.size))}% of ${sizeOf(j.size)}${row.speed ? ` · ${sizeOf(row.speed)}/s` : ''}` : j.state === 'waiting' ? 'Waiting' : j.state === 'paused' ? `Paused at ${Math.floor(100 * j.done / Math.max(1, j.size))}%` : j.say);
  }
  for (const [key, row] of rows) if (!now.has(key) && row.job.state !== 'done') { rows.delete(key); row.gone(); }
  first = false;
}
(async () => {
  for (;;) {
    try {
      const r = await fetch('/api/jobs', { method: 'POST', headers: { 'X-Desk': word }, body: '{}' });
      if (r.ok) await eachLine(r, l => showJobs(l.jobs));
    } catch { /* tried again */ }
    await new Promise(r => setTimeout(r, 1500));
  }
})();

// ---- adding a PC ---------------------------------------------------------------------------------

const HOW = 'On that PC, open VeraXfer, choose Remote and turn it on.';
async function openAdding(name, why) {
  $('pc-name').value = name || '';
  $('add-say').textContent = why || HOW;
  $('add-code').hidden = true;
  $('found').textContent = '';
  if (!$('adding').open) $('adding').showModal();
  try {
    for (const f of (await api('nearby')).found) {
      const b = $('found').appendChild(document.createElement('button'));
      b.type = 'button';
      b.innerHTML = icon('<rect x="3" y="4" width="18" height="12" rx="1.5"/><path d="M8 20h8M12 16v4"/>');
      b.append(f.name, Object.assign(document.createElement('span'), { className: 'where', textContent: f.address }));
      b.onclick = () => { $('pc-name').value = f.address; ask(f.name); };
    }
  } catch { /* the name can still be typed */ }
}
async function ask(name) {
  const address = $('pc-name').value.trim(), who = name || address, stop = new AbortController();
  if (!address) { $('add-say').textContent = 'Choose a PC, or type its address.'; return; }
  const closed = () => stop.abort();
  $('adding').addEventListener('close', closed, { once: true });
  $('add-say').textContent = `Calling ${who}…`;
  $('add-code').hidden = true;
  $('add-go').disabled = true;
  let last = {};
  try {
    const r = await fetch('/api/add', { method: 'POST', headers: { 'X-Desk': word }, body: JSON.stringify({ address }), signal: stop.signal });
    await eachLine(r, l => {
      last = l;
      if (!l.code) return;
      $('add-say').textContent = `Look at ${who}: allow it there only if it shows this same code.`;
      $('add-code').textContent = l.code.slice(0, 3) + ' ' + l.code.slice(3);
      $('add-code').hidden = false;
    });
  } catch { last = {}; }
  $('adding').removeEventListener('close', closed);
  $('add-go').disabled = false;
  $('add-code').hidden = true;
  if (!last.id) { $('add-say').textContent = last.error || 'It wasn\'t allowed on that PC.'; return; }
  $('adding').close();
  if (tiles.has(last.id)) tiles.get(last.id).connect(); else show(last.id, last.name);
  choose(tiles.get(last.id));
}
async function eachLine(r, act) {
  const read = r.body.pipeThrough(new TextDecoderStream()).getReader();
  let rest = '';
  for (;;) {
    const { done, value } = await read.read();
    if (done) return;
    const lines = (rest + value).split('\n');
    rest = lines.pop();
    for (const l of lines) act(JSON.parse(l));
  }
}
$('add').onclick = () => openAdding();
$('add-go').onclick = () => ask();
$('pc-name').addEventListener('keydown', e => { if (e.key === 'Enter') { e.preventDefault(); ask(); } });

function show(id, name) {
  const t = new Tile(id, name);
  tiles.set(id, t);
  arrange();
  if (!chosen) choose(t); else t.screen.setPace(200);
  return t;
}
for (const b of document.querySelectorAll('[data-close]')) b.onclick = () => b.closest('dialog').close();
/* A file dropped beside a PC must not replace this window. */
for (const what of ['dragover', 'drop']) addEventListener(what, e => e.preventDefault());
/* Transfers go on without this window. Only a drop being taken in, or commands being run, would stop. */
addEventListener('beforeunload', e => { if (document.querySelector('#transfers li.here:not(.ok):not(.bad)')) e.preventDefault(); });

(async () => {
  try {
    for (const p of (await api('pcs')).pcs) show(p.id, p.name);
    arrange();
  } catch (e) { arrange(); toast(e.message); }
})();
