/* The browser extension's own script with a stand-in browser: node --test tests/extension */
import { test } from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import vm from "node:vm";

const source = readFileSync(new URL("../../browser-extension/background.js", import.meta.url), "utf8");
const MB = 1024 * 1024;

function browser({ pauseFails = false, later = {}, reply = { ok: true } } = {}) {
  const calls = { sent: [], done: [], badge: [] };
  const on = {};
  const event = name => ({ addListener: f => { on[name] = f; } });
  let item = null;
  const chrome = {
    storage: { local: { get: async d => ({ ...d }) }, onChanged: event("changed") },
    permissions: { contains: async () => false },
    cookies: { getAll: async () => [] },
    runtime: { lastError: null, onInstalled: event("installed"), sendNativeMessage: (host, m, cb) => { calls.sent.push(m); cb(reply); } },
    contextMenus: { create() {}, onClicked: event("menu") },
    action: { setBadgeText: async b => { calls.badge.push(b); }, setTitle: async () => {} },
    downloads: {
      onCreated: event("created"),
      pause: async () => { calls.done.push("pause"); if (pauseFails) throw new Error("cannot pause"); },
      resume: async () => { calls.done.push("resume"); },
      cancel: async () => { calls.done.push("cancel"); },
      erase: async () => { calls.done.push("erase"); },
      download: async () => { calls.done.push("download"); },
      search: async () => [{ ...item, ...later }],
    },
  };
  vm.runInNewContext(source, { chrome, navigator: { userAgent: "test" }, URL, Map, Set, Date, Promise });
  return {
    calls,
    download: async i => { item = { id: 1, url: "https://x.test/a.zip", state: "in_progress", danger: "safe", totalBytes: 50 * MB, ...i }; await on.created(item); return calls; },
    menu: async (menuItemId, tab) => { await on.menu({ menuItemId, linkUrl: "https://x.test/a.zip" }, tab); return calls; },
  };
}

test("a normal download goes to the app and leaves the browser", async () => {
  const c = await browser().download({});
  assert.equal(c.sent.length, 1);
  assert.deepEqual(c.done, ["pause", "cancel", "erase"]);
});

test("nothing from a private window reaches the app", async () => {
  assert.equal((await browser().download({ incognito: true })).sent.length, 0);
  for (const id of ["vx-link", "vx-browser"]) {
    const c = await browser().menu(id, { id: 7, url: "https://x.test/", incognito: true });
    assert.deepEqual([c.sent.length, c.done.length, c.badge.length], [0, 0, 1]);
  }
});

test("the right-click choice still works in a normal window", async () => {
  assert.equal((await browser().menu("vx-link", { id: 7, url: "https://x.test/", incognito: false })).sent.length, 1);
});

test("one that finished before it could be paused is not fetched again", async () => {
  const c = await browser({ pauseFails: true, later: { state: "complete" } }).download({});
  assert.equal(c.sent.length, 0);
  assert.ok(!c.done.includes("erase"));
});

test("one you cancelled meanwhile is not fetched", async () => {
  assert.equal((await browser({ later: { state: "interrupted" } }).download({})).sent.length, 0);
});

test("Firefox reports the pause as interrupted: the download still goes to the app", async () => {
  const later = { state: "interrupted", paused: true };
  const c = await browser({ later }).download({});
  assert.equal(c.sent.length, 1);
  assert.deepEqual(c.done, ["pause", "cancel", "erase"]);
  assert.deepEqual((await browser({ later, reply: { ok: false } }).download({})).done, ["pause", "resume"]);
});

test("a size that becomes known counts for the smallest size", async () => {
  const c = await browser({ later: { totalBytes: 1000 } }).download({ totalBytes: -1 });
  assert.equal(c.sent.length, 0);
  assert.deepEqual(c.done, ["pause", "resume"]);
});

test("a dangerous verdict stays with the browser", async () => {
  assert.equal((await browser({ later: { danger: "file" } }).download({})).sent.length, 0);
});

test("without the app the browser carries on", async () => {
  assert.deepEqual((await browser({ reply: { ok: false } }).download({})).done, ["pause", "resume"]);
});
