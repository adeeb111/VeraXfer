/* Builds Ask's page from a MindBot checkout, and pins it (from AdeeboMeter's Ask pilot).
     node tools/ask/build.mjs <MindBot checkout>
   The checkout must be clean (what is built is exactly a commit). It writes, in src/Veraxfer.App/assets/ask/ (packed
   into VeraXfer.exe by the app's project file):
     mindbot/          MindBot's package (its own `npm run build:lib`), unchanged but for its type files (they never run)
     app.js            tools/ask/main.ts, bundled (MindBot's shared screens are loaded from mindbot/ui.js)
     mindbot-ui.css    mindbot/ui.js's MINDBOT_UI_STYLES, as a file
     mindbot.css       MindBot's site/style.css, unchanged
     MINDBOT-PIN.txt   the commit, and a hash of mindbot/ to check it by
   It uses the checkout's own esbuild (npm ci there first). */
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { cpSync, existsSync, readdirSync, readFileSync, rmSync, statSync, writeFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { join, relative, resolve, sep } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = fileURLToPath(new URL('.', import.meta.url));
const repo = resolve(here, '..', '..'), ask = join(repo, 'src', 'Veraxfer.App', 'assets', 'ask');

/* the tree hash: sha256 of the lines "<sha256 of the file>  ./<path>" sorted by path (code units), as Linux's
   `find . -type f | LC_ALL=C sort | xargs sha256sum | sha256sum` gives it; Git Bash's sha256sum writes " *./path", so
   check with --check, not the shell */
function treeOf() {
  const files = [];
  const walk = d => { for (const n of readdirSync(d)) { const p = join(d, n); if (statSync(p).isDirectory()) walk(p); else files.push(p); } };
  walk(join(ask, 'mindbot'));
  const rel = p => './' + relative(join(ask, 'mindbot'), p).split(sep).join('/');
  const list = files.map(rel).sort().map(r => createHash('sha256').update(readFileSync(join(ask, 'mindbot', r))).digest('hex') + '  ' + r + '\n').join('');
  return { tree: createHash('sha256').update(list).digest('hex').slice(0, 16), count: files.length };
}
if (process.argv[2] === '--check') {
  const want = (/^tree .*: ([0-9a-f]{16})$/m.exec(readFileSync(join(ask, 'MINDBOT-PIN.txt'), 'utf8')) || [])[1];
  const { tree, count } = treeOf();
  console.log(tree === want ? `ask/mindbot matches the pin (${count} files, ${tree})` : `ask/mindbot does NOT match the pin: ${tree}, pinned ${want}`);
  process.exit(tree === want ? 0 : 1);
}
const mb = resolve(process.argv[2] || join(repo, '..', '..', 'MindBot'));
const git = (...a) => execFileSync('git', ['-C', mb, ...a], { encoding: 'utf8' }).trim();

if (!existsSync(join(mb, 'site', 'chat-view.ts'))) throw new Error('Not a MindBot checkout: ' + mb);
if (git('status', '--porcelain')) throw new Error('The MindBot checkout has changes: commit or stash them, so the pin is exactly one commit.');
const commit = git('rev-parse', 'HEAD'), branch = git('rev-parse', '--abbrev-ref', 'HEAD');

/* 1. MindBot's package, as MindBot builds it */
execFileSync(process.execPath, [join(mb, 'scripts', 'build-lib.mjs')], { cwd: mb, stdio: 'inherit' });
rmSync(join(ask, 'mindbot'), { recursive: true, force: true });
cpSync(join(mb, 'dist', 'mindbot'), join(ask, 'mindbot'), { recursive: true, filter: p => !p.endsWith('.d.ts') && !p.split(sep).includes('types') });

/* 2. the page: this host and MindBot's screens in one file; MindBot itself stays the package above */
const { build } = createRequire(join(mb, 'package.json'))('esbuild');
await build({
  entryPoints: [join(here, 'main.ts')], bundle: true, format: 'esm', target: 'es2022', minify: true, legalComments: 'none',
  outfile: join(ask, 'app.js'), alias: { 'mindbot-site': join(mb, 'site') }, external: ['../mindbot/*'], logLevel: 'warning',
  banner: { js: `/* Ask page, built by tools/ask/build.mjs from tools/ask/main.ts and MindBot ${commit.slice(0, 7)} site/ (MIT). Don't edit. */` },
});
cpSync(join(mb, 'site', 'style.css'), join(ask, 'mindbot.css'));
/* the shared screens' styles as mountMindBotUI would inject them (its own and the screens' under .mb-shell), as a file:
   the page's policy lets no style in but its own files. Taken from the checkout's src/sdk at this commit. */
const vars = /embedded\('\.mb-shell', '([^']*)'\)/.exec(readFileSync(join(mb, 'src', 'sdk', 'ui.ts'), 'utf8'));
if (!vars) throw new Error('mindbot/ui no longer embeds its screens\' styles the way this build reads them: look at src/sdk/ui.ts');
const styles = (await build({
  stdin: { contents: `import { MINDBOT_UI_STYLES } from './src/sdk/ui.ts'; import { embedded } from './src/sdk/screens/style.ts';
    export default MINDBOT_UI_STYLES + embedded('.mb-shell', ${JSON.stringify(vars[1])});`, resolveDir: mb, loader: 'ts' },
  bundle: true, format: 'esm', platform: 'neutral', write: false, logLevel: 'silent',
})).outputFiles[0].text;
/* no voice in VeraXfer: its button, bar and line in Settings are not shown (the page has no recognizer, and VeraXfer refuses the microphone) */
const noVoice = `\n.mb-shell [data-role="mic-btn"], .mb-shell [data-role="voice-bar"], .mb-shell .mb-setting:has([data-setting="voice"]) { display: none !important; }\n`;
writeFileSync(join(ask, 'mindbot-ui.css'), (await import('data:text/javascript;base64,' + Buffer.from(styles).toString('base64'))).default + noVoice);

/* 3. the pin */
const { tree, count } = treeOf();
const version = JSON.parse(readFileSync(join(ask, 'mindbot', 'package.json'), 'utf8')).version;
writeFileSync(join(ask, 'MINDBOT-PIN.txt'), [
  `commit ${commit}`,
  `MindBot pinned for Ask VeraXfer (branch ${branch} when built).`,
  `repo     github.com/adeeb111/MindBot`,
  `version  ${version} (dist/mindbot/package.json)`,
  `built    node tools/ask/build.mjs <checkout>: npm run build:lib -> src/Veraxfer.App/assets/ask/mindbot (${count} files, no type files);`,
  `         tools/ask/main.ts -> app.js; site/style.css -> mindbot.css; MINDBOT_UI_STYLES -> mindbot-ui.css`,
  `tree     sha256 of every file's sha256, sorted by path: ${tree}`,
  `         check: node tools/ask/build.mjs --check  (the same on Windows and Linux; files are kept byte for byte, .gitattributes)`,
  `options  createMindBot({ host, space: 'veraxfer', autoStudy: false }); respond(..., { model: false })`,
  `         research is not passed at all, so the research engine and research.conversation are off.`,
  `Never edit mindbot/, app.js, mindbot.css, or mindbot-ui.css. To move the pin: check out the new commit, run this again.`,
  ''].join('\n'));
console.log(`Ask built from MindBot ${commit.slice(0, 7)}: ${count} package files, tree ${tree}`);
