/* Ask: MindBot's shared four-tab screens (mindbot/ui: Ask, Memory, Academy, Settings) inside VeraXfer's WebView2 window.
   This file is only the host around them:
   - the bridge to VeraXfer (window.chrome.webview messages, named calls only, each answered once);
   - askBot (src/Veraxfer.App/assets/ask/veraxferask.js): MindBot with VeraXfer as its host;
   - an approved plan runs through VeraXfer, which asks again on its own bar below the page: a yes in the page alone
     starts nothing;
   - files in the download folder, read by MindBot's document readers (mindbot/documents) when a question names one.
   The page is served from its own folder beside MindBot's package (PageCopy), so MindBot is ../mindbot/.
   Built into src/Veraxfer.App/assets/ask/app.js by tools/ask/build.mjs. Never edit app.js. */
import * as mindbot from '../mindbot/index.js';
import { mountMindBotUI } from '../mindbot/ui.js';
import { readDocument, kindOf } from '../mindbot/documents.js';
import { Models } from '../mindbot/models.js';
import { VoicePack, ENGLISH, offlineRecognizer } from '../mindbot/speech.js';
import { ConnectedApps } from '../mindbot/apps.js';
import { Team } from '../mindbot/bots.js';
import { Channel, telegram } from '../mindbot/channels.js';
import { askBot, fileIn } from '../../src/Veraxfer.App/assets/ask/veraxferask.js';

type Msg = Record<string, any>;
const wv = (window as any).chrome && (window as any).chrome.webview;

/* ---------------------------------------------------------------- the bridge */
let seq = 0; const waiting = new Map<number, (m: Msg) => void>();
function call(name: string, args: Msg, ms = 60000): Promise<Msg> {
  if (!wv) return Promise.resolve({ ok: false, data: 'no bridge' });
  const id = ++seq;
  return new Promise(res => {
    const t = setTimeout(() => { waiting.delete(id); res({ ok: false, data: 'no answer in time' }); }, ms);
    waiting.set(id, v => { clearTimeout(t); res(v); });
    wv.postMessage(JSON.stringify({ t: 'call', id, name, args }));
  });
}
const tell = (m: Msg) => { if (wv) wv.postMessage(JSON.stringify(m)); };
/* other apps' lines, carried by VeraXfer (which starts them, and checks every line to them) */
const links = new Map<string, { lines: ((l: string) => void)[]; closes: ((why?: string) => void)[] }>();
if (wv) wv.addEventListener('message', (e: MessageEvent) => {
  let m: Msg; try { m = JSON.parse(e.data); } catch { return; }
  if (m.t === 'reply') { const f = waiting.get(m.id); if (f) { waiting.delete(m.id); f(m); } }
  else if (m.t === 'appLine') for (const f of links.get(m.id)?.lines ?? []) f(String(m.line));
  else if (m.t === 'appClose') { const h = links.get(m.id); links.delete(m.id); for (const f of h?.closes ?? []) f(m.why); }
});
async function openApp(id: string) {
  const r = await call('appOpen', { id }, 30000);
  if (!r.ok) throw new Error(typeof r.data === 'string' ? r.data : 'It did not start.');
  const h = { lines: [] as ((l: string) => void)[], closes: [] as ((why?: string) => void)[] };
  links.set(id, h);
  return {
    send: (line: string) => tell({ t: 'appLine', id, line }),
    onLine: (f: (l: string) => void) => { h.lines.push(f); },
    onClose: (f: (why?: string) => void) => { h.closes.push(f); },
    close: () => { if (links.get(id) === h) { links.delete(id); tell({ t: 'appClose', id }); } },
  };
}
const bridge = { call: (name: string, args: Msg) => call(name, args) };
/* what goes wrong in the page goes to VeraXfer's ask.log (no developer tools here): its message only, short */
const oops = (x: unknown) => tell({ t: 'error', text: String(x instanceof Error ? x.message : x).slice(0, 300) });
window.addEventListener('error', e => oops(e.message));
window.addEventListener('unhandledrejection', e => oops(e.reason));

/* ---------------------------------------------------------------- VeraXfer's colours */
function appColours(el: HTMLElement, c: Record<string, string> | undefined) {
  if (!c) return;
  const v: Record<string, string | undefined> = { bg: c.bg, card: c.card, soft: c.soft, line: c.line, ink: c.ink, text: c.ink, muted: c.muted, accent: c.blue, focus: c.blue };
  for (const [k, x] of Object.entries(v)) if (x && /^#[0-9a-f]{6}$/i.test(x)) el.style.setProperty(`--mb-${k}`, x);
  if (c.bg && /^#[0-9a-f]{6}$/i.test(c.bg)) document.body.style.setProperty('--mb-bg', c.bg);
}

/* ---------------------------------------------------------------- a plan's steps: VeraXfer asks first, on its own bar */
const KIND: Record<string, string> = { download: 'Downloading', upload: 'Sending', fetch: 'Copying' };
async function runStep(step: Msg, signal: AbortSignal): Promise<{ ok: boolean; text: string }> {
  if (signal.aborted) return { ok: false, text: 'Cancelled.' };
  const args: Msg = {};
  for (const k of ['url', 'sha256', 'file', 'servers', 'server', 'path', 'id']) if (step[k] != null) args[k] = step[k];
  const r = await call('run', { call: step.step, args }, 120000);
  if (!r.ok) return { ok: false, text: typeof r.data === 'string' ? r.data : 'That didn\'t work.' };
  const d = r.data || {};
  return { ok: true, text: step.step === 'pause' ? `Paused ${d.file}.` : step.step === 'resume' ? `${d.file} goes on.`
    : `${KIND[d.kind] || 'Started'} ${d.file}${d.servers && d.servers.length ? ' to ' + d.servers.map((x: Msg) => x.server).join(', ') : ''}. It's in Transfers.` };
}

/* ---------------------------------------------------------------- files in the download folder, for MindBot's readers */
const TEXT = /\.(?:txt|log|md|csv|json|xml|ya?ml|ini|conf|cfg|sha256|sha256sum|html?)$/i;
async function docsFor(q: string, files: string[]) {
  const name = fileIn(q, files);
  if (!name || (!kindOf(name) && !TEXT.test(name))) return [];
  const head = await call('read', { file: name, at: 0, length: 0 });
  if (!head.ok) return [];
  const size = Number(head.data.size) || 0;
  const source = {
    size,
    read: async (at: number, length: number) => {
      const out = new Uint8Array(Math.max(0, Math.min(length, size - at)));
      for (let got = 0; got < out.length;) {
        const r = await call('read', { file: name, at: at + got, length: Math.min(4 * 1048576, out.length - got) });
        if (!r.ok) throw new Error(typeof r.data === 'string' ? r.data : 'couldn\'t read it');
        const b = Uint8Array.from(atob(r.data.b64), ch => ch.charCodeAt(0));
        if (!b.length) break;
        out.set(b, got); got += b.length;
      }
      return out;
    },
  };
  try {
    if (!kindOf(name)) {
      if (size > 4 * 1048576) return [];
      const text = new TextDecoder().decode(await source.read(0, size));
      return [{ path: name, name, units: text.split(/\n/).filter(l => l.trim()).slice(0, 4000).map((l, i) => ({ where: `line ${i + 1}`, text: l })) }];
    }
    const d = await readDocument(name, source, {});
    return [{ path: name, name, units: d.parts.map(p => ({ where: p.where, text: p.text, ...(p.page ? { page: p.page } : {}) })) }];
  } catch { return []; }
}

/* ---------------------------------------------------------------- the phone */
/* a stand-in in the shape of a bot token: the real one stays in VeraXfer */
const PHONE_STAND_IN = '1000000000:' + 'x'.repeat(35);
let phoneListen = () => {};
/* telling, teaching or taking back is done at the PC; from the phone only questions and looking */
const KEEPS = /^\s*(?:(?:please|hey|ok|okay)[, ]+)*(?:remember|note|forget|don'?t forget|call (?:me|yourself)|my name is|when i (?:ask|say)|from now on|always|never|that'?s (?:wrong|not right)|undo|correct|learn|teach)\b/i;
const ASKS = /\?\s*$|^\s*(?:(?:please|hey|hi|ok|so)[, ]+)*(?:what|what's|why|how|where|when|who|which|is|are|was|were|does|do|did|has|have|can|could|will|would|should|show|list|check|tell|give|status|explain)\b/i;
async function fromPhone(text: string, bot: any): Promise<string> {
  if (KEEPS.test(text) || !ASKS.test(text)) return 'From the phone I only answer questions. Tell or teach me things at the PC.';
  const r = await bot.respond(text, {});
  if (r?.kind === 'plan' || r?.kind === 'shell' || r?.kind === 'written') return 'That would start something, which only happens at the PC after you press Run there.';
  const t = String(mindbot.replyText(r) ?? '').trim();
  return t || 'I have nothing to say to that.';
}

/* ---------------------------------------------------------------- AI agents, through AppDoor
   AppDoor (appdoor.dll in VeraXfer) carries the agents: the connection, the settings, its one yes card and the record. This
   page makes what agents may do from VeraXfer's commands (MindBot's abilitiesOf: 'agents-manifest') and answers ask and
   status ('agent-call' -> agentCalls -> 'agent-answer'). VeraXfer's own commands are run by VeraXfer, after AppDoor's yes.
   The card in VeraXfer's look: its name, icon, indigo and font, and Allow counting only after 1.5 s. */
const BRAND = { name: 'VeraXfer', accent: '#5B5BF7', icon: 'exe', theme: 'light', font: 'Barlow SemiBold', arm_ms: 1500 };
async function agentsManifest() {
  const c = await call('agentCatalog', {}, 30000);
  if (!c.ok || !c.data || !Array.isArray(c.data.commands)) return;
  const { abilitiesOf } = await import('../mindbot/agents.js');
  const manifest = abilitiesOf({ app: 'veraxfer', version: String(c.data.version || '1'), title: 'VeraXfer', catalog: c.data.commands, ask: true, status: true, from: 'VeraXfer\'s transfers, servers and history', dataClass: 'general', brand: BRAND });
  tell({ t: 'agents-manifest', json: JSON.stringify(manifest) });
}
/* an agent's question, answered as the phone's are: looking only; anything that would start a transfer is the agent's to call */
function agentsListen(bot: any, registry: Msg) {
  if (!wv) return;
  wv.addEventListener('message', async (e: MessageEvent) => {
    let m: Msg; try { m = JSON.parse(e.data); } catch { return; }
    if (m.t !== 'agent-call') return;
    let out: { ok: boolean; result: unknown };
    try {
      const { agentCalls } = await import('../mindbot/agents.js');
      const calls = agentCalls({
        title: 'VeraXfer',
        ask: async (q: string) => {
          const r = await bot.respond(q, {});
          if (r?.kind === 'plan' || r?.kind === 'shell' || r?.kind === 'written') return { kind: 'none', text: 'That would start something. Use the download, send or fetch ability: VeraXfer asks the person there.' } as any;
          return r;
        },
        status: async () => ({ ready: true, note: `${(registry.servers || []).length} servers, ${(registry.transfers || []).length} transfers` }),
      });
      out = await calls({ tool: String(m.tool || ''), args: m.args && typeof m.args === 'object' ? m.args : {} });
    } catch (x) { out = { ok: false, result: String((x as Error)?.message ?? x).slice(0, 300) }; }
    tell({ t: 'agent-answer', id: m.id, ok: out.ok, result: typeof out.result === 'string' ? out.result : JSON.stringify(out.result) });
  });
}

/* ---------------------------------------------------------------- the window */
(async () => {
  const reg = await call('registry', {}, 30000);
  const registry: Msg = reg.ok ? reg.data : { servers: [], files: [], transfers: [] };
  let files: string[] = registry.files || [];
  const ab = askBot({ mindbot, registry, bridge, docs: (q: string) => docsFor(q, files) });
  /* agents first: a page opened hidden for them never draws, so what follows may wait for a frame that never comes */
  agentsListen(ab.bot, registry);
  tell({ t: 'agents-ready' });
  void agentsManifest().catch(oops);
  /* models: offline until one is picked in the list; VeraXfer holds the keys and makes the calls */
  const models = new Models({ call: async ({ provider, base, path, body }: Msg) => {
    const r = await call('model', { provider, base: base ?? '', path, body: body ?? null }, 310000);
    if (!r.ok) throw new Error(typeof r.data === 'string' ? r.data : 'not reached');
    return r.data;
  } } as any, { store: localStorage, key: 'veraxferask.models' });
  /* voice: off until turned on in Settings; the pack (40 MB, once) comes through VeraXfer's Transfers when Mic is first
     pressed, and is checked again here before it is kept */
  let say: ((t: string) => void) | null = null;
  const pack = new VoicePack(ENGLISH, { fetch: (async (url: string, init?: RequestInit) => {
    if (url !== ENGLISH.url) throw new Error('Only the voice pack.');
    say?.('Getting the voice pack (40 MB, once). It shows in Transfers.');
    const r = await call('voicePack', {}, 31 * 60000);
    if (!r.ok) throw new Error(typeof r.data === 'string' ? r.data : 'The voice pack could not be fetched.');
    return fetch(r.data.url, { ...init, credentials: 'omit' });
  }) as typeof fetch });
  const ears = offlineRecognizer({ worker: new URL('speech.worker.js', location.href), pack });
  const speechRecognizer = {
    name: ears.name,
    async start(o: any) {
      try {
        if (!await pack.have()) await pack.get({ signal: o.signal });
        return await ears.start(o);
      } catch (x) { oops('voice: ' + (x instanceof Error ? x.message : String(x))); throw x; }
    },
  };
  /* other apps (Connect mode): the ones the person added in VeraXfer; a change runs only after VeraXfer's Run bar said yes */
  const apps = new ConnectedApps();
  const run = apps.run.bind(apps);
  (apps as any).run = async (a: any, args: Record<string, unknown>, o: { approved?: boolean } = {}) => {
    if (o.approved) {
      const r = await call('appYes', { id: a.app, label: a.title }, 120000);
      if (!r.ok) return { app: a.app, tool: a.tool, ok: false, lead: typeof r.data === 'string' && r.data ? r.data : 'Not now.', rows: [], worst: null };
    }
    return run(a, args, o);
  };
  const connectApps = async (list: Msg[]) => {
    for (const x of apps.list()) await apps.disconnect(x.id);
    for (const x of list || []) await apps.connect({ id: String(x.id), name: String(x.name), access: x.access === 'act' ? 'act' : 'look', open: () => openApp(String(x.id)) as any });
  };
  await connectApps(registry.apps);
  const team = new Team({ apps, store: localStorage, key: 'veraxferask.bots', showsWho: true } as any);
  const target = document.getElementById('mindbot')!;
  appColours(target, registry.colors);
  const ui = mountMindBotUI({
    target, bot: ab.bot as any, title: 'Ask', subtitle: 'VeraXfer', injectStyles: false,
    storageKey: 'veraxferask.chat', settingsKey: 'veraxferask.settings',
    docs: async (q: string) => { const f = await call('registry', {}); if (f.ok) files = f.data.files || files; return docsFor(q, files) as any; },
    speechRecognizer: speechRecognizer as any,
    models: models as any,
    addModel: () => { void (async () => {
      const r = await call('addModel', { list: models.list }, 600000);
      if (!r.ok || !r.data) return;
      for (const id of r.data.remove || []) models.remove(String(id));
      if (r.data.put) { const p = models.put(r.data.put); if ('entry' in p) { models.use.all = p.entry.id; models.save(); } }
      ui.drawModels();
    })(); },
    onSettingsChange: (st: any) => { tell({ t: 'voice', on: !!st.voice }); phoneListen(); },
    hostCapabilities: { externalAgents: true, connectedChannels: true },
    connect: async (text: string) => {
      if (!ui.permissions.isAllowed('externalAgents')) return { kind: 'say', text: 'Turn on External agents in Settings to let Ask use your other apps.' } as any;
      if (!apps.list().length) return { kind: 'say', text: 'No apps yet. Press "Apps Ask can use" below to add one.' } as any;
      const r = await team.turn(text);
      return r ? { kind: 'say', text: r.text, offers: r.offers } as any : null;
    },
    onApprovePlan: async (plan: any, _turn, { signal }) => {
      const done: string[] = []; let ok = true;
      for (const s of plan.steps || []) {
        const r = await runStep(s, signal);
        done.push(r.text);
        if (!r.ok) { ok = false; break; }
      }
      return { ok, summary: done.join(' ') };
    },
    onOffer: async (offer, _turn, { signal }) => {
      if (signal.aborted) return { ok: false, summary: 'Cancelled.' };
      if (offer.call.startsWith('team:')) { const r = await team.yes(offer.call); return { ok: r.ok, summary: r.summary }; }
      const r = await call('offer', { call: offer.call }, 120000);
      return { ok: !!r.ok, summary: typeof r.data === 'string' ? r.data : r.ok ? 'Done.' : 'That didn\'t work.' };
    },
  } as any);
  say = t => ui.note('', t);
  /* the phone (Telegram, through the person's own bot): VeraXfer keeps the token and makes the requests, so the page holds
     only a stand-in; from the phone Ask only looks */
  const tg = telegram(PHONE_STAND_IN, { fetch: (async (url: string, init?: RequestInit) => {
    const r = await call('tg', { method: String(url).split('/').pop(), body: typeof init?.body === 'string' ? init.body : '{}' }, 70000);
    if (!r.ok) throw new Error(typeof r.data === 'string' ? r.data : 'Telegram was not reached.');
    return new Response(r.data.body, { status: r.data.status, headers: { 'content-type': 'application/json' } });
  }) as typeof fetch });
  let phoneSaid = '';
  const channel = new Channel({
    provider: tg, store: localStorage, key: 'veraxferask.phone',
    answer: (text: string) => fromPhone(text, ab.bot),
    change: st => {
      const line = st.state === 'pairing' && st.code && st.account ? `Send ${st.code} to ${st.account ?? 'your bot'} from your phone, within 10 minutes. Ask answers only that phone.`
        : st.state === 'waiting' && st.with ? `Ask answers ${st.with} on Telegram while this window is open.`
        : st.state === 'refused' ? `Telegram: ${st.note ?? 'refused'}` : '';
      if (line && line !== phoneSaid) { phoneSaid = line; ui.note('', line); }
      if (st.state === 'trouble' && st.note) tell({ t: 'error', text: `phone: ${st.note}` });
    },
  });
  let phoneSet = !!registry.phone;
  const phoneOn = async () => {
    const want = phoneSet && ui.permissions.isAllowed('connectedChannels');
    if (want && !channel.state().on) { channel.start(); tell({ t: 'phone', on: true }); if (!channel.state().with && !paired()) channel.pair(); }
    else if (!want && channel.state().on) { await channel.stop(); tell({ t: 'phone', on: false }); phoneSaid = ''; }
  };
  const paired = () => { try { return !!JSON.parse(localStorage.getItem('veraxferask.phone') ?? '{}').chat; } catch { return false; } };
  phoneListen = () => void phoneOn();
  void phoneOn();
  document.getElementById('phone')?.addEventListener('click', async () => {
    const r = await call('phone', {}, 600000);
    if (!r.ok || !r.data.changed) return;
    await channel.stop(); tell({ t: 'phone', on: false }); phoneSaid = '';
    channel.unpair();
    phoneSet = !!r.data.on;
    if (phoneSet && !ui.permissions.isAllowed('connectedChannels')) ui.note('', 'Turn on Connected channels in Settings, and Ask starts answering your phone.');
    await phoneOn();
  });
  document.getElementById('apps')?.addEventListener('click', async () => {
    const r = await call('apps', {}, 600000);
    if (r.ok) await connectApps(r.data);
  });
  /* VeraXfer's look, not Windows' dark setting: the shell carries its own colours, so they go on it */
  appColours(ui.root, registry.colors);
  const bg = /^#([0-9a-f]{6})$/i.exec(registry.colors?.bg || '');
  if (bg) { const n = parseInt(bg[1], 16); ui.root.dataset.theme = ((n >> 16) * 299 + ((n >> 8) & 255) * 587 + (n & 255) * 114) / 1000 > 128 ? 'light' : 'dark'; document.documentElement.style.colorScheme = ui.root.dataset.theme; }
  tell({ t: 'ready', ms: Math.round(performance.now()) });
  tell({ t: 'voice', on: !!ui.settings().voice });
  const box = target.querySelector('textarea');
  if (box) { box.setAttribute('placeholder', 'Paste a link, or say what to send where'); box.setAttribute('aria-label', 'Message'); (box as HTMLElement).focus(); }
  let last = 0;
  new MutationObserver(() => { const n = ui.turns().length; if (n !== last) { last = n; tell({ t: 'turn' }); } }).observe(target, { childList: true, subtree: true });
})();
