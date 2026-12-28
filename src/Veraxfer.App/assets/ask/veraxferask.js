/* Ask: MindBot as the engine, VeraXfer as the hands.
   MindBot understands and plans. VeraXfer downloads, sends and says what its transfers are doing, through a narrow bridge
   (named calls only). MindBot gets no shell, no files and no network of its own: it is made with model off, autoStudy off
   and no research engine, and the window it runs in refuses every request that isn't this folder.
   A step runs only through VeraXfer's own actions (the ones AI apps use, AgentDesk), and VeraXfer asks first on a strip
   below the page. This file only reads what was asked and picks the step. English only. */

const URL_RE = /\bhttps?:\/\/[^\s<>"'`]+/gi;
const HAS_URL = /\bhttps?:\/\/\S/i;
const SHA_RE = /\b[0-9a-f]{64}\b/i;
const DOING = ['download', 'get', 'grab', 'fetch', 'save', 'send', 'upload', 'deliver', 'push', 'put', 'copy', 'pause', 'stop', 'hold', 'resume', 'continue', 'retry', 'restart', 'start'];
const SEND = /\b(?:send|upload|deliver|push|put|copy)\b/i;
const FETCH = /\b(?:fetch|get|grab|copy|download|bring)\b.*\bfrom\b/i;
const PAUSE = /\b(?:pause|stop|hold)\b/i;
const RESUME = /\b(?:resume|continue|retry|restart|unpause)\b/i;
const STATUS = /\b(?:what(?:'s| is| are)?\s+(?:downloading|uploading|sending|happening|going on|running|in (?:the )?(?:queue|list))|status|progress|how(?:'s| is| are)\s+(?:my|the)\s+(?:download|transfer|upload)s?|(?:is|did|has)\s+.+\b(?:finish|finished|done|complete|completed)\b|what did i (?:download|send)|recent (?:downloads|transfers)|history)\b/i;
const SERVERS_Q = /\b(?:which|what|list|show)\b.*\b(?:servers?|destinations?)\b|\bmy servers\b/i;
const ONLY_ENGLISH = 'I only understand English. Paste a link, or say what to send where.';
const NOT_UNDERSTOOD = 'I didn\'t catch that. Paste a link to download it, say "send report.pdf to web1", or ask "what\'s downloading?".';

const low = s => String(s || '').toLowerCase();
const LITTLE = new Set('a an the my me i is are am be it its this that to of in on at for and or but with do does did can could would should will what why how when where which who please file files'.split(' '));
const words = s => low(s).replace(/[^a-z0-9.\- ]+/g, ' ').split(/\s+/).filter(w => w && !LITTLE.has(w));
/* a file's words: "ubuntu-24.04-desktop.iso" is ubuntu, 24, 04, desktop, iso */
const fileWords = f => words(String(f || '').replace(/[._\-]+/g, ' '));
const nameOf = u => { try { const p = new URL(u).pathname.split('/').filter(Boolean).pop(); return p ? decodeURIComponent(p) : new URL(u).host; } catch { return u; } };
const size = n => n == null ? '' : n >= 1073741824 ? (n / 1073741824).toFixed(1) + ' GB' : n >= 1048576 ? (n / 1048576).toFixed(1) + ' MB' : n >= 1024 ? Math.round(n / 1024) + ' KB' : n + ' B';
const STATE = { Queued: 'waiting', Running: 'downloading', Delivering: 'sending', Completed: 'done', VerificationFailed: 'failed its check', Failed: 'failed', Paused: 'paused', PartlyDelivered: 'partly sent' };

/** The servers named in the text, by whole name (case ignored). "all servers" names them all. */
export function serversIn(text, servers) {
  const t = ' ' + low(text).replace(/[,;]/g, ' ') + ' ';
  if (/\b(?:all|every|each)\s+(?:of\s+)?(?:my\s+)?(?:servers?|destinations?)\b/.test(t)) return servers.map(s => s.name);
  const whole = servers.filter(s => s.name && t.includes(' ' + low(s.name) + ' ')).map(s => s.name);
  /* a short name ("pe1" for PE1-OTT) counts only when one server has it */
  const count = new Map();
  const shorts = namesOf(servers);
  for (const n of shorts) for (const x of n.short) count.set(x, (count.get(x) || 0) + 1);
  const short = shorts.filter(n => !whole.includes(n.name) && n.short.some(x => count.get(x) === 1 && t.includes(' ' + x + ' '))).map(n => n.name);
  return [...whole, ...short];
}

/** The file named in the text, among the files in the download folder: the whole name first, then the best match of its words. */
export function fileIn(text, files) {
  const t = low(text);
  const whole = files.filter(f => t.includes(low(f))).sort((a, b) => b.length - a.length)[0];
  if (whole) return whole;
  const q = new Set(words(text.replace(/\bto\b.*$/i, '')));
  let best = null, score = 0;
  for (const f of files) {
    const w = fileWords(f);
    const n = w.filter(x => q.has(x)).length / Math.max(1, w.length);
    if (n > score) { score = n; best = f; }
  }
  return score >= 0.5 ? best : null;
}

/** The transfers a text names, by file name; "all" names every one the verb applies to. */
function transfersIn(text, list, can) {
  const mine = list.filter(can);
  if (/\b(?:all|everything|every)\b/i.test(text)) return mine;
  const named = mine.filter(j => low(text).includes(low(j.file)));
  if (named.length) return named;
  const q = new Set(words(text));
  return mine.filter(j => fileWords(j.file).some(w => w.length > 2 && q.has(w)));
}

/** The steps for a request, from VeraXfer's registry (its servers, the download folder's files, the transfers now). */
export function stepsFor(text, reg) {
  const steps = [], t = String(text || '');
  const urls = [...new Set(t.match(URL_RE) || [])].map(u => u.replace(/[).,;:!?\]]+$/, '')).slice(0, 10);
  if (urls.length && !SEND.test(t.replace(URL_RE, ''))) {
    const sha = urls.length === 1 ? (t.match(SHA_RE) || [])[0] : undefined;
    for (const url of urls) steps.push({ step: 'download', url, ...(sha ? { sha256: sha.toLowerCase() } : {}), label: 'Download ' + nameOf(url) + (sha ? ' (checked by SHA-256)' : '') });
    return steps;
  }
  if (FETCH.test(t)) {
    const server = serversIn(t, reg.servers || [])[0];
    const path = (t.match(/(?:^|\s)(\/[^\s]+)/) || [])[1];
    if (server && path) return [{ step: 'fetch', server, path, label: `Copy ${path} from ${server}` }];
  }
  if (SEND.test(t)) {
    const servers = serversIn(t, reg.servers || []);
    const file = fileIn(t, reg.files || []);
    if (servers.length && file) return [{ step: 'send', file, servers, label: `Send ${file} to ${servers.join(', ')}` }];
  }
  const list = reg.transfers || [];
  if (RESUME.test(t)) {
    for (const j of transfersIn(t, list, j => /Paused|Failed|PartlyDelivered|VerificationFailed/.test(j.state)).slice(0, 20))
      steps.push({ step: 'resume', id: j.id, label: 'Continue ' + j.file });
    return steps;
  }
  if (PAUSE.test(t)) {
    for (const j of transfersIn(t, list, j => /Queued|Running|Delivering/.test(j.state)).slice(0, 20))
      steps.push({ step: 'pause', id: j.id, label: 'Pause ' + j.file });
  }
  return steps;
}

/** A send or fetch that is missing a piece: what to say instead of guessing. Null when nothing is missing. */
export function missing(text, reg) {
  const t = String(text || '');
  const names = (reg.servers || []).map(s => s.name);
  if (SEND.test(t) && !HAS_URL.test(t)) {
    if (!names.length) return 'You have no servers yet. Add one under Servers, then tell me what to send there.';
    const servers = serversIn(t, reg.servers || []), file = fileIn(t, reg.files || []);
    if (!servers.length) return `Which server? Yours are: ${names.join(', ')}.`;
    if (!file) return `I send files from your download folder (${reg.folder}), and I couldn't find that one there. Say its name as it is, like "send ${(reg.files || [])[0] || 'report.pdf'} to ${names[0]}".`;
  }
  return null;
}

/** "what's downloading?": the transfers now and the last finished ones, from VeraXfer. */
export function statusLines(st) {
  const now = (st.transfers || []).filter(j => !/Completed/.test(j.state)), lines = [];
  if (now.length) {
    lines.push(now.length === 1 ? 'One transfer is in the list:' : `${now.length} transfers are in the list:`);
    for (const j of now.slice(0, 12)) {
      const pct = j.total ? ` ${Math.floor(100 * j.done / j.total)}% of ${size(j.total)}` : j.done ? ` ${size(j.done)}` : '';
      lines.push(`• ${j.file}: ${STATE[j.state] || j.state}${pct}${j.servers && j.servers.length ? ' → ' + j.servers.join(', ') : ''}${j.error ? ' (' + j.error + ')' : ''}`);
    }
  } else lines.push('Nothing is downloading or sending right now.');
  const past = (st.history || []).slice(0, 5);
  if (past.length) {
    lines.push('Last finished:');
    for (const r of past) lines.push(`• ${r.file}: ${low(r.result)}${r.checked && r.checked !== 'NotChecked' ? ', ' + low(r.checked) : ''}`);
  }
  return lines;
}

/** "how fast is my download?", "how long is left?": VeraXfer's own figures, not something to look up. */
export const SPEED_Q = /^(?:(?:hey|hi|ok|so|please|and)[, ]+)*(?:how fast (?:is|are) (?:it|this|that|(?:(?:my|the) )?(?:\S+ )?(?:downloads?|uploads?|transfers?|sending))(?: going| running)?|how fast (?:am i|is it|are we) (?:downloading|sending|uploading)|what(?:'s| is) (?:my|the) (?:current )?(?:download|upload|transfer) (?:speed|rate))(?: right)?(?: now)?\s*[?.!]*$/i;

/** MindBot's host: what only VeraXfer has. reg() gives the registry as it is now. */
/* "how do I …?": VeraXfer's own steps, from START-HERE.txt and the labels on its screens. Told, never run from chat. */
function inOrder(id, title, said, confirm = []) {
  const steps = said.map((_, i) => ({ id: `s${i + 1}`, tool: `${id}-${i + 1}`, authorization: confirm.includes(i + 1) ? 'confirm' : 'none',
    pre: i ? [{ fact: `s${i}`, holds: true }] : [], effects: [{ fact: `s${i + 1}`, holds: true }] }));
  return { title, procedure: { id, version: 1, steps }, labels: Object.fromEntries(said.map((w, i) => [`s${i + 1}`, w])) };
}
export const HOW_TOS = [
  inOrder('download', 'download a file', ['Paste the link in the box at the top of Transfers and press Enter (copying a file link also offers it)', 'Or press Add to choose the folder, a SHA-256 to check, or servers to deliver to', 'Watch it in Transfers: it resumes by itself after a dropped connection']),
  inOrder('check', 'check a download\'s SHA-256', ['Press Add and paste the link', 'Paste the publisher\'s SHA-256 in "Expected SHA-256 (from the vendor), optional"', 'Start it: VeraXfer checks the file when it finishes, and History shows verified or failed']),
  inOrder('server', 'add a server', ['Open Servers on the left', 'Add an SFTP, SCP, FTP(S), share, WebDAV or S3 server: its address, user and how to sign in', 'Tick "Remember on this PC" only if you want the password kept (encrypted for your Windows account)', 'Run Server Doctor to check it']),
  inOrder('send', 'send a file to a server', ['Add the server under Servers first', 'Use Send (or Upload files on the server) and choose the file', 'Pick one or more servers: "Send to many" sends to several, checked at the other end']),
  inOrder('deliver', 'download and then deliver to a server', ['Press Add and paste the link', 'Tick the servers under "Then deliver to"', 'Start it: VeraXfer downloads, checks, then sends it on']),
  inOrder('deploy', 'deploy an image to devices', ['Open Add > Deployment Studio, or right-click a finished download > Deploy to devices', 'Choose the devices and how many go first (Canary)', 'Deploy: if the first ones fail, the rest wait; roll back per device'], [3]),
  inOrder('browser', 'connect the browser', ['Open Settings > Connect browser', 'In Chrome or Edge open the extensions page and turn on Developer mode', 'Choose "Load unpacked" and pick the browser-extension folder']),
  inOrder('limit', 'limit the download speed', ['Open Settings', 'Under Speed limits, set the Mbps you want VeraXfer to use', 'Or turn on Polite: it makes room when other apps use the network']),
  inOrder('agents', 'let an AI app use VeraXfer', ['Open Settings', 'Under "AI apps and agents" choose Look only, or Look and act', 'Keep "Ask me before each download or transfer they start" on', 'Press "Copy setup for an AI app" and paste it into the AI app\'s MCP settings']),
];

/* a server's short names: "PE1-OTT" is also "pe1"; "web1.example.com" is also "web1" */
export function namesOf(servers) {
  return (servers || []).map(sv => {
    const short = new Set();
    const first = low(sv.name).split(/[-_. ]/)[0];
    if (first && first !== low(sv.name) && first.length >= 2) short.add(first);
    const host = low(sv.host).split('.')[0];
    if (host && host !== low(sv.name) && /[a-z]/.test(host) && host.length >= 2) short.add(host);
    return { name: sv.name, short: [...short] };
  });
}

const rate = b => b == null ? '?' : b >= 1048576 ? (b / 1048576).toFixed(1) + ' MB/s' : Math.round(b / 1024) + ' KB/s';
const pct = x => Math.round((x || 0) * 100) + '%';
/** "why is it slow?": VeraXfer's figures now and Transfer Doctor's verdict. */
export function measured(m) {
  const lines = [];
  const run = (m && m.running) || [];
  for (const j of run) {
    const part = [`${j.file}: ${rate(j.bps)} now`, `${rate(j.avg)} on average`];
    if (j.connections != null) part.push(`${j.connections} connection${j.connections === 1 ? '' : 's'}`);
    if (j.linkBps) part.push(`your link can do about ${rate(j.linkBps)}`);
    if (j.disk != null && j.disk > 0.5) part.push(`the disk is busy ${pct(j.disk)} of the time`);
    if (j.retries) part.push(`${j.retries} retr${j.retries === 1 ? 'y' : 'ies'} after the network dropped`);
    if (j.resume === false) part.push('this server can\'t resume, so a drop starts it over');
    lines.push(part.join(', ') + '.');
    if (j.verdict) lines.push(`Transfer Doctor: ${j.verdict}`);
  }
  if (m && m.limit) lines.push(`Your speed limit is on: ${rate(m.limit)}.`);
  for (const f of (m && m.failed) || []) lines.push(`${f.file} failed: ${f.error || 'no reason given'}.`);
  const lead = run.length ? (run.some(j => j.verdict) ? 'Here is what VeraXfer sees now.' : 'Here is what VeraXfer sees now; Transfer Doctor needs a few more seconds for a verdict.')
    : lines.length ? 'Nothing is running now.' : 'Nothing is downloading or sending now, so there is nothing to measure. Start one, then ask again.';
  return { lead, lines, ...(run.length && !run.some(j => j.verdict) ? { unmeasured: true } : {}) };
}

export function makeHost(reg, bridge) {
  const read = async text => {
    const steps = stepsFor(text, reg());
    return { steps, heard: [], fixed: [], questions: [], notes: [], name: steps.length ? steps[0].label : '', followUp: false, files: false };
  };
  return {
    name: 'VeraXfer',
    languages: ['en'],
    words: { otherLanguage: ONLY_ENGLISH, hello: 'Hi. Paste a link to download, or tell me what to send where.', own: ['VeraXfer', 'Ask'] },
    /* a transfer app: server and host names are what it's about */
    notPrivate: ['host name'],
    actsOnFiles: false,
    doingWords: DOING,
    onHang: h => { void bridge.call('hang', { ms: String(Math.round(h.lateMs)) }); },
    about: reg().about,
    help: reg().help,
    keepConversation: false,
    understand: read,
    propose: async text => ({ ...(await read(text)), from: 'rules' }),
    labelOf: id => id,
    procedures: () => HOW_TOS,
    names: () => namesOf(reg().servers),
    problems: [
      { id: 'slow', label: 'a slow download', examples: ['why is my download slow', 'downloads are slow', 'it is taking forever', 'the speed dropped'] },
      { id: 'failed', label: 'a failed transfer', examples: ['my download failed', 'why did it fail', 'the upload keeps failing', 'it stopped'] },
    ],
    /* only a problem: MindBot read trouble in the words, or surely one of VeraXfer's problems. Its last-resort guess
       ("write a poem about downloads" is not a slow download) is declined, so the message goes on as asked. */
    measure: async (q, ctx) => {
      if (ctx && ctx.by === 'last' && ctx.sure !== true) return null;
      const r = await bridge.call('measure', {});
      return r && r.ok ? measured(r.data) : null;
    },
    busy: () => false,
  };
}

/** MindBot for its own screens: the same bot, with respond() answering VeraXfer's own questions first (what's
 *  downloading, which servers) from VeraXfer's live list. info(reply) says who answered. */
export function askBot({ mindbot, registry, bridge, store, docs }) {
  let reg = registry;
  const host = makeHost(() => reg, bridge);
  const bot = mindbot.createMindBot({ host, space: 'veraxfer', autoStudy: false, ...(store ? { store } : {}) });
  const knows = { docs: [], code: [], commands: [], packages: [] };
  const infos = new WeakMap();
  const say = (text, by, why, s, t0) => {
    const out = { kind: 'say', text };
    infos.set(out, { by, ms: performance.now() - t0 });
    if (s && Array.isArray(s.why)) s.why.push(why);
    return out;
  };
  async function respond(text, s) {
    const t0 = performance.now();
    /* the list, the folder and the servers as they are now */
    const fresh = await bridge.call('registry', {});
    if (fresh && fresh.ok && fresh.data) reg = { ...reg, ...fresh.data };
    let t = String(text || '').trim();
    if (STATUS.test(t) && !HAS_URL.test(t)) {
      return say(statusLines(reg).join('\n'), 'veraxfer', 'Read now from VeraXfer\'s Transfers list and History; nothing was sent.', s, t0);
    }
    if (SERVERS_Q.test(t) && !SEND.test(t)) {
      const l = reg.servers || [];
      return say(l.length ? 'Your servers: ' + l.map(x => `${x.name} (${x.kind}, ${x.host})`).join(', ') + '.' : 'You have no servers yet. Add one under Servers.', 'veraxfer', 'Read now from VeraXfer\'s servers.', s, t0);
    }
    if (SPEED_Q.test(t)) {
      const r = await bridge.call('measure', {});
      if (r && r.ok) { const m = measured(r.data); return say([m.lead, ...m.lines].join('\n'), 'veraxfer', 'Measured now by VeraXfer; nothing was sent.', s, t0); }
    }
    const gap = missing(t, reg);
    if (gap) return say(gap, 'veraxfer', 'A send was asked, but a piece of it was missing; nothing was started.', s, t0);
    /* a link alone means "download it" */
    if (HAS_URL.test(t) && t.replace(URL_RE, '').replace(/[0-9a-f]{64}/i, '').trim().length === 0) t = 'download ' + t;
    const reply = await bot.respond(t, { ...(s || {}), docs: s && s.docs ? s.docs : docs ? () => docs(t) : async () => [], attached: [], model: false, app: async () => knows });
    let out = reply;
    if (out.kind === 'none' && !(out.text || '').trim()) out = { ...out, text: NOT_UNDERSTOOD };
    infos.set(out, { by: 'mindbot', ms: performance.now() - t0 });
    return out;
  }
  const wrapped = new Proxy(bot, { get: (b, k) => (k === 'respond' ? respond : typeof b[k] === 'function' ? b[k].bind(b) : b[k]) });
  return { bot: wrapped, info: r => infos.get(r) || null };
}
