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
  return servers.filter(s => s.name && t.includes(' ' + low(s.name) + ' ')).map(s => s.name);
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

/** MindBot's host: what only VeraXfer has. reg() gives the registry as it is now. */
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
    busy: () => false,
  };
}

/** MindBot for its own screens: the same bot, with respond() answering VeraXfer's own questions first (what's
 *  downloading, which servers) from VeraXfer's live list. info(reply) says who answered. */
export function askBot({ mindbot, registry, bridge, store }) {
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
    const gap = missing(t, reg);
    if (gap) return say(gap, 'veraxfer', 'A send was asked, but a piece of it was missing; nothing was started.', s, t0);
    /* a link alone means "download it" */
    if (HAS_URL.test(t) && t.replace(URL_RE, '').replace(/[0-9a-f]{64}/i, '').trim().length === 0) t = 'download ' + t;
    const reply = await bot.respond(t, { ...(s || {}), docs: async () => [], attached: [], model: false, app: async () => knows });
    let out = reply;
    if (out.kind === 'none' && !(out.text || '').trim()) out = { ...out, text: NOT_UNDERSTOOD };
    infos.set(out, { by: 'mindbot', ms: performance.now() - t0 });
    return out;
  }
  const wrapped = new Proxy(bot, { get: (b, k) => (k === 'respond' ? respond : typeof b[k] === 'function' ? b[k].bind(b) : b[k]) });
  return { bot: wrapped, info: r => infos.get(r) || null };
}
