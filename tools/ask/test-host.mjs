/* Ask's host logic (src/Veraxfer.App/assets/ask/veraxferask.js), without MindBot: node --test tools/ask/test-host.mjs */
import test from 'node:test';
import assert from 'node:assert/strict';
import { stepsFor, missing, statusLines, serversIn, fileIn } from '../../src/Veraxfer.App/assets/ask/veraxferask.js';

const reg = {
  folder: 'C:\\Users\\me\\Downloads',
  servers: [{ name: 'web1' }, { name: 'backup' }, { name: 'web' }],
  files: ['report.pdf', 'ubuntu-24.04.iso', 'notes.txt'],
  transfers: [{ id: 'a1', file: 'big.zip', state: 'Running' }, { id: 'b2', file: 'movie.mkv', state: 'Paused' }],
};

test('a link is a download; a SHA-256 goes with a single link only', () => {
  assert.deepEqual(stepsFor('https://x.example/a/b.zip', reg).map(s => [s.step, s.url, s.sha256]), [['download', 'https://x.example/a/b.zip', undefined]]);
  const sha = 'a'.repeat(64);
  assert.equal(stepsFor(`get https://x.example/b.zip ${sha}`, reg)[0].sha256, sha);
  assert.equal(stepsFor(`https://x.example/1 https://x.example/2 ${sha}`, reg).every(s => !s.sha256), true);
  assert.equal(stepsFor('download https://x.example/a.zip).', reg)[0].url, 'https://x.example/a.zip');
});

test('only http and https links, at most ten', () => {
  assert.equal(stepsFor('download file:///C:/Windows/win.ini', reg).length, 0);
  assert.equal(stepsFor('download ftp://x.example/a', reg).length, 0);
  assert.equal(stepsFor(Array.from({ length: 15 }, (_, i) => `https://x.example/${i}`).join(' '), reg).length, 10);
});

test('a send names a file in the download folder and servers you have, by whole name', () => {
  assert.deepEqual(stepsFor('send report.pdf to web1', reg)[0], { step: 'send', file: 'report.pdf', servers: ['web1'], label: 'Send report.pdf to web1' });
  assert.deepEqual(serversIn('send it to web1', reg.servers), ['web1']);
  assert.deepEqual(serversIn('send it to webby', reg.servers), []);
  assert.deepEqual(serversIn('send to all servers', reg.servers), ['web1', 'backup', 'web']);
  assert.equal(fileIn('send the ubuntu iso to web1', reg.files), 'ubuntu-24.04.iso');
  assert.equal(fileIn('send C:\\Windows\\system.ini to web1', reg.files), null);
  assert.equal(stepsFor('send ../../secret.txt to web1', reg).length, 0);
});

test('a send with a missing piece asks, never guesses', () => {
  assert.match(missing('send report.pdf', reg), /Which server/);
  assert.match(missing('send secret.docx to web1', reg), /download folder/);
  assert.match(missing('send report.pdf to web1', { ...reg, servers: [] }), /no servers/);
  assert.equal(missing('send report.pdf to web1', reg), null);
});

test('pause and resume only what can be paused or resumed', () => {
  assert.deepEqual(stepsFor('pause everything', reg).map(s => s.id), ['a1']);
  assert.deepEqual(stepsFor('resume the movie', reg).map(s => s.id), ['b2']);
  assert.deepEqual(stepsFor('pause the movie', reg), []);
});

test('fetch needs a server and a path', () => {
  assert.deepEqual(stepsFor('fetch /var/log/syslog from web1', reg)[0], { step: 'fetch', server: 'web1', path: '/var/log/syslog', label: 'Copy /var/log/syslog from web1' });
  assert.equal(stepsFor('fetch something from web1', reg).length, 0);
});

test('status lists what is going on and what finished', () => {
  const l = statusLines({ transfers: [{ file: 'a.zip', state: 'Running', done: 50, total: 100, servers: [] }], history: [{ file: 'b.iso', result: 'Completed', checked: 'Verified' }] });
  assert.equal(l[0], 'One transfer is in the list:');
  assert.match(l[1], /a\.zip: downloading 50%/);
  assert.match(l.join('\n'), /b\.iso: completed, verified/);
  assert.equal(statusLines({ transfers: [], history: [] })[0], 'Nothing is downloading or sending right now.');
});

test('a short server name counts when only one server has it', async () => {
  const { namesOf } = await import('../../src/Veraxfer.App/assets/ask/veraxferask.js');
  const list = [{ name: 'PE1-OTT', host: '10.0.0.1' }, { name: 'PE2-OTT', host: '10.0.0.2' }, { name: 'web1', host: 'web1.example' }];
  assert.deepEqual(namesOf(list)[0], { name: 'PE1-OTT', short: ['pe1'] });
  assert.deepEqual(serversIn('send it to pe1', list), ['PE1-OTT']);
  assert.deepEqual(serversIn('send it to ott', [{ name: 'A-OTT', host: 'x' }, { name: 'ott-b', host: 'y' }, { name: 'ott-c', host: 'z' }]), []);
  assert.deepEqual(stepsFor('send report.pdf to pe1', { ...reg, servers: list })[0].servers, ['PE1-OTT']);
});

test('a speed question is answered with what VeraXfer measures', async () => {
  const { askBot, SPEED_Q } = await import('../../src/Veraxfer.App/assets/ask/veraxferask.js');
  for (const q of ['how fast is my download', 'How fast is it going?', 'how fast am i downloading right now?', "what's my download speed", 'what is the upload speed now']) assert.match(q, SPEED_Q);
  for (const q of ['how fast is SFTP', 'how fast is light', 'download https://x.example/how-fast-is-it', 'what is the speed limit in Ontario', 'how fast is my download of report.pdf to web1']) assert.doesNotMatch(q, SPEED_Q);
  const bridge = { call: async name => ({ ok: true, data: name === 'measure' ? { running: [{ file: 'a.zip', bps: 2097152, avg: 1048576 }], failed: [] } : reg }) };
  const { bot } = askBot({ mindbot: { createMindBot: () => ({ respond: () => { throw new Error('not MindBot\'s to answer'); } }) }, registry: reg, bridge });
  assert.match((await bot.respond('how fast is my download', {})).text, /a\.zip: 2\.0 MB\/s now/);
});

test('measuring says what VeraXfer sees, and never "fine" without a verdict', async () => {
  const { measured } = await import('../../src/Veraxfer.App/assets/ask/veraxferask.js');
  const m = measured({ running: [{ file: 'a.zip', bps: 2097152, avg: 1048576, connections: 4, verdict: 'The server is the limit.' }], failed: [], limit: 0 });
  assert.match(m.lines[0], /a\.zip: 2\.0 MB\/s now, 1\.0 MB\/s on average, 4 connections/);
  assert.equal(m.lines[1], 'Transfer Doctor: The server is the limit.');
  assert.equal(measured({ running: [{ file: 'b', bps: 1 }], failed: [] }).unmeasured, true);
  assert.match(measured({ running: [], failed: [] }).lead, /nothing to measure/);
});
