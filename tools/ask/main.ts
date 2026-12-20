/* Ask: MindBot's own screens (Chat, Memory with its map, Academy) inside VeraXfer's WebView2 window.
   The screens are MindBot's site/chat-view.ts and site/mind-view.ts at the pinned commit, unchanged; this file is only
   the host around them, as MindBot's site/main.ts is for its chat page:
   - the bridge to VeraXfer (window.chrome.webview messages, named calls only, each answered once);
   - askBot (src/Veraxfer.App/assets/ask/veraxferask.js): MindBot with VeraXfer as its host;
   - a plan's steps as buttons; pressing one asks VeraXfer, which asks you on its own strip below the page.
   Built into src/Veraxfer.App/assets/ask/app.js by tools/ask/build.mjs. Never edit app.js. */
import * as mindbot from './mindbot/index.js';
import { askBot } from '../../src/Veraxfer.App/assets/ask/veraxferask.js';
import { chatView, type Turn } from 'mindbot-site/chat-view';
import { mindShell, chatHooks, type Shell } from 'mindbot-site/mind-view';
import { askedTwice } from 'mindbot-site/ask-twice';

type Msg = Record<string, any>;
const wv = (window as any).chrome && (window as any).chrome.webview;
const $ = <T extends HTMLElement>(id: string) => document.getElementById(id) as T;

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
const bridge = { call: (name: string, args: Msg) => call(name, args) };

/* ---------------------------------------------------------------- VeraXfer's colours as "System" */
try { const t = localStorage.getItem('mindbot.theme'); if (t) document.documentElement.dataset.theme = t; } catch { /* the app's */ }
function appColours(c: Record<string, string> | undefined) {
  if (!c) return;
  const sheet = [...document.styleSheets].find(s => /veraxferask\.css/.test(s.href || ''));
  const v = { ink: c.ink, text: c.ink, muted: c.muted, line: c.line, bg: c.bg, card: c.card, accent: c.blue, soft: c.soft };
  const body = Object.entries(v).filter(([, x]) => /^#[0-9a-f]{6}$/i.test(x || '')).map(([k, x]) => `--${k}: ${x};`).join(' ');
  if (sheet && body) sheet.insertRule(`:root:not([data-theme]) { ${body} color-scheme: light; }`, sheet.cssRules.length);
}

/* ---------------------------------------------------------------- a step: VeraXfer asks first, below the page */
let view: ReturnType<typeof chatView> | null = null;
const KIND: Record<string, string> = { download: 'Downloading', upload: 'Sending', fetch: 'Copying' };
async function run(step: Msg) {
  const args: Msg = {};
  for (const k of ['url', 'sha256', 'file', 'servers', 'server', 'path', 'id']) if (step[k] != null) args[k] = step[k];
  const r = await call('run', { call: step.step, args }, 120000);
  if (!r.ok) { view?.note('', typeof r.data === 'string' ? r.data : 'That didn\'t work.'); return; }
  const d = r.data || {};
  const what = step.step === 'pause' ? `Paused ${d.file}.` : step.step === 'resume' ? `${d.file} goes on.`
    : `${KIND[d.kind] || 'Started'} ${d.file}${d.servers && d.servers.length ? ' to ' + d.servers.map((x: Msg) => x.server).join(', ') : ''}. It's in Transfers; ask "what's downloading?" any time.`;
  view?.note('', what);
}

/* ---------------------------------------------------------------- the window */
let shell: Shell | undefined;
(async () => {
  const reg = await call('registry', {}, 30000);
  const registry: Msg = reg.ok ? reg.data : { servers: [], files: [], transfers: [] };
  appColours(registry.colors);
  const ab = askBot({ mindbot, registry, bridge });
  const q = $<HTMLTextAreaElement>('q');
  const hooks = chatHooks(() => shell, q);
  const greet = document.createElement('div'); greet.className = 'empty';
  greet.innerHTML = '<p><b></b></p><p></p>';
  greet.querySelector('b')!.textContent = registry.greeting || 'Hi.';
  greet.querySelectorAll('p')[1].textContent = registry.help || '';
  /* the chat lives through a rest (the window closes its browser after 3 min in the background and opens it again with
     #wake); a new Ask window starts empty */
  if (location.hash !== '#wake') try { localStorage.removeItem('veraxferask.chat'); } catch { /* nothing kept */ }
  view = chatView({
    chat: $('chat'), form: $<HTMLFormElement>('ask'), q, bot: Promise.resolve(ab.bot as any), docs: async () => [],
    storageKey: 'veraxferask.chat', keep: 'local', empty: greet.outerHTML,
    onBusy: hooks.onBusy,
    afterTurn: t => { hooks.afterTurn(t); tell({ t: 'turn' }); },
    chipsFor: (t: Turn) => {
      const more = hooks.chipsFor(t);
      const r: any = t.reply;
      if (r && r.kind === 'plan') for (const s of r.steps || []) more.unshift({ label: s.label || s.step, run: () => { void run(s); } });
      return more;
    },
  });
  shell = mindShell({ bot: Promise.resolve(ab.bot as any), q, bar: $('bar'), chat: $('chat') });
  view.draw();
  $('copy').addEventListener('click', async () => {
    const s = $('copy').querySelector('span')!;
    try { await navigator.clipboard.writeText(`Ask VeraXfer ${registry.version || ''}\n\n` + view!.text()); s.textContent = 'Copied'; } catch { s.textContent = 'Copy failed'; }
    setTimeout(() => { s.textContent = 'Copy chat'; }, 1500);
  });
  $<HTMLButtonElement>('forget').addEventListener('click', async () => {
    if (!askedTwice($('forget'), 'Forget everything?')) return;
    await ab.bot.forget(); view!.clear();
  });
  q.focus();
  tell({ t: 'ready', ms: Math.round(performance.now()) });
})();

if (wv) wv.addEventListener('message', (e: MessageEvent) => {
  let m: Msg; try { m = JSON.parse(e.data); } catch { return; }
  if (m.t === 'reply') { const f = waiting.get(m.id); if (f) { waiting.delete(m.id); f(m); } }
});
