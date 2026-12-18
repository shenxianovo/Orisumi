import assert from "node:assert/strict";
import test from "node:test";
import { setImmediate as turn } from "node:timers/promises";
import { bilibiliCapture } from "../bin/test-extension/bilibili.js";
import { syncQueue } from "../bin/test-extension/sync.js";
import { xCapture } from "../bin/test-extension/x.js";

const key = "bilibiliProgress:1";
const user = "https://space.bilibili.com/1";
function harness(t, saved = {}) {
  const timers = new Map();
  t.mock.method(globalThis, "setTimeout", (fn, ms) => { timers.set(fn, ms); return fn; });
  t.mock.method(globalThis, "clearTimeout", fn => timers.delete(fn));
  async function tick(delay) {
    await turn();
    const found = [...timers].find(([, ms]) => delay ? ms === delay : ms >= 2000 && ms <= 4000);
    assert.ok(found, "missing timer: " + (delay ?? "navigation"));
    found[0]();
    await turn();
  }
  const storage = {
    get: async k => ({ [k]: structuredClone(saved[k]) }),
    set: async data => Object.assign(saved, structuredClone(data)),
    remove: async k => { delete saved[k]; },
  };
  const calls = [], messages = [];
  let navigate;
  globalThis.chrome = {
    storage: { local: storage, session: storage },
    tabs: {
      onUpdated: { addListener: fn => { navigate = fn; } },
      create: async ({ url, active }) => { assert.equal(active, false); calls.push(url); return { id: 8 }; },
      update: async (id, { url }) => { assert.equal(id, 8); calls.push(url); },
      remove: async id => { calls.push("close " + id); },
    },
    windows: { getLastFocused: async () => ({ id: 2, type: "normal" }) },
    scripting: { executeScript: async () => { calls.push("scroll"); } },
  };
  const queue = syncQueue(async () => "session");
  const blocked = [];
  function send(site) {
    return async (kind, data, at, session) => {
      if (kind === "observation" && blocked.length) await blocked.shift();
      messages.push({ site, kind, data, at, session });
    };
  }
  const b = bilibiliCapture(send("bilibili"), queue);
  const x = xCapture(send("x"), queue);
  const list = (list, extra) => b.observe(8, "observation", { account: "1", list, firstPage: true, keys: [], ...extra });
  const history = (times, firstPage = true) => list("history", { history: times.map(viewed_at => ({ viewed_at })),
    keys: times.map(String), firstPage, historyEnd: !times.length });
  const block = () => b.observe(8, "diagnostic", { evidence: "risk_blocked", operation: "navigation" });
  return { tick, b, x, queue, list, history, block, calls, messages, saved, blocked,
    visit: (url, tab = 8) => navigate(tab, { url }) };
}

test("Bilibili waits for durable complete pages across the boundary second, and for each expected response", async t => {
  const h = harness(t, { bilibiliAccount: "1", [key]: { through: 100, counts: { 3: 2, 4: 1, 5: 1 }, rotated: "4" } });
  const done = h.b.sync("manual");
  await turn();
  assert.deepEqual(h.calls, ["https://www.bilibili.com/history"]);
  h.history([200, 100]);
  await turn();
  assert.equal(h.calls.at(-1), "scroll");
  let release;
  h.blocked.push(new Promise(resolve => { release = resolve; }));
  h.history([100, 90], false);
  await turn();
  assert.equal(h.saved[key].through, 100);
  release();
  await h.tick();
  assert.equal(h.saved[key].through, 200);
  assert.equal(h.calls.at(-1), user);
  h.list("coins", { invisible: true });
  await turn();
  assert.equal(h.calls.at(-1), user);
  h.list("likes");
  await h.tick();
  assert.equal(h.calls.at(-1), user + "/bangumi");
  h.list("seasons");
  await h.tick();
  assert.equal(h.calls.at(-1), user + "/relation/follow");
  h.list("followings");
  await h.tick();
  assert.equal(h.calls.at(-1), user + "/favlist?ftype=create");
  h.list("folder", { folderId: "2" });
  h.list("folders", { keys: ["2", "3", "4", "5"], folders: [
    { folder_id: "2", default: true, name: "默认", media_count: 3 },
    { folder_id: "3", name: "变动", media_count: 3 },
    { folder_id: "4", name: "上轮", media_count: 1 },
    { folder_id: "5", name: "本轮", media_count: 1 },
  ] });
  await h.tick();
  assert.equal(h.calls.at(-1), user + "/favlist?fid=3&ftype=create");
  h.list("folder", { folderId: "3", keys: ["av:2"] });
  await h.tick();
  assert.equal(h.calls.at(-1), user + "/favlist?fid=5&ftype=create");
  h.list("folder", { folderId: "5" });
  await done;
  assert.equal(h.calls.at(-1), "close 8");
  assert.deepEqual(h.saved[key], { through: 200, counts: { 2: 3, 3: 3, 4: 1, 5: 1 }, rotated: "5" });
  const last = await h.b.lastSync();
  assert.equal(last.result, "anchor_reached");
  assert.equal(last.lists.find(row => row.list === "coins").error, "invisible");
  assert.equal(last.lists.find(row => row.list === "history").pages, 2);
  assert.ok(h.messages.every(m => m.data.syncId === h.messages.at(-1).data.syncId));
});

test("Bilibili reports a history gap once on scroll timeout and keeps the last successful count on folder timeout", async t => {
  const h = harness(t, { bilibiliAccount: "1", [key]: { through: 100, counts: { 2: 1 } } });
  const done = h.b.sync("alarm");
  await turn();
  h.history([200, 151]);
  await h.tick(5000);
  await h.tick();
  h.list("likes");
  h.list("seasons");
  h.list("folders", { keys: ["2"], folders: [{ folder_id: "2", default: true, name: "默认", media_count: 2 }] });
  h.list("coins");
  await h.tick();
  assert.equal(h.calls.at(-1), user + "/relation/follow");
  h.list("followings");
  await h.tick();
  await h.tick(45000);
  await done;
  assert.deepEqual(h.saved[key], { through: 200, counts: { 2: 1 } });
  assert.equal((await h.b.lastSync()).lists.at(-1).error, "timeout");
});

test("Risk stops the cycle during an inter-page delay, with a single pending job per site", async t => {
  const h = harness(t, { bilibiliAccount: "1", xViewer: { id: "4", handle: "A" } });
  const first = h.b.sync("manual");
  const next = h.x.sync("alarm");
  assert.equal(h.x.sync("manual"), next);
  await turn();
  assert.ok(h.queue.owns(8));
  h.visit("https://www.bilibili.com/ja/history");
  h.visit("https://unrelated.example.com/");
  h.visit("https://www.bilibili.com/other", 4);
  h.list("history", { history: [{ viewed_at: 200 }], historyEnd: true });
  await turn();
  h.block();
  await first;
  await turn();
  const result = h.messages.find(m => m.kind === "sync").data;
  assert.equal(result.result, "risk_blocked");
  assert.deepEqual(result.urls, ["https://www.bilibili.com/history", "https://www.bilibili.com/ja/history"]);
  assert.deepEqual(h.calls, [result.urls[0], "close 8", "https://x.com/i/bookmarks"]);
  h.x.observe(8, "page", { account: "5" });
  await next;
  assert.equal((await h.x.lastSync()).result, "failed");
  assert.equal(h.queue.owns(8), false);
});

test("Recovery records the interrupted sync with visited URLs and closes only a same-session tab", async t => {
  const saved = { activeSync: { site: "bilibili", browserSession: "session", syncId: "sync", tabId: 8,
    trigger: "manual", startedAt: 123, urls: [user, user + "/bangumi"] } };
  const h = harness(t, saved);
  await h.queue.recover();
  assert.deepEqual(h.calls, ["close 8"]);
  assert.equal(saved.activeSync, undefined);
  assert.equal(h.messages[0].data.result, "failed");
  assert.equal(h.messages[0].session, "session");
  assert.deepEqual(h.messages[0].data.urls, [user, user + "/bangumi"]);
});

test("A previous browser session is reported with its original identity, without closing a reused tab", async t => {
  const h = harness(t, { activeSync: { site: "x", browserSession: "old", syncId: "sync", tabId: 8,
    trigger: "alarm", startedAt: 123, urls: ["https://x.com/i/bookmarks"] } });
  await h.queue.recover();
  assert.deepEqual(h.calls, []);
  assert.equal(h.messages[0].session, "old");
  assert.equal((await h.x.lastSync()).result, "failed");
});

test("Bilibili reports a gap once after five history pages, then continues from the newest entry, and reserves a rotation slot among ten folders", async t => {
  const h = harness(t, { bilibiliAccount: "1", [key]: { through: 100, counts: { 80: 3, 81: 3 }, rotated: "80" } });
  const done = h.b.sync("manual");
  await turn();
  for (let i = 0; i < 5; ++i) {
    h.history([300 - i * 25], i === 0);
    await turn();
  }
  assert.equal(h.saved[key].through, 300);
  assert.equal(h.calls.filter(call => call === "scroll").length, 4);
  await h.tick();
  const ids = ["80", "81", ...Array.from({ length: 12 }, (_, i) => String(10 + i)), "99"];
  h.list("folders", { keys: ids, folders: ids.map(folder_id => ({
    folder_id, name: folder_id, default: folder_id === "99", media_count: 3,
  })) });
  for (const name of ["likes", "seasons", "coins"]) h.list(name);
  await h.tick();
  h.list("followings");
  for (const id of ["99", "10", "11", "12", "13", "14", "15", "16", "17", "81"]) {
    await h.tick();
    assert.equal(h.calls.at(-1), user + "/favlist?fid=" + id + "&ftype=create");
    h.list("folder", { folderId: id, keys: ["av:3"] });
  }
  await done;
  assert.equal(h.saved[key].through, 300);
  assert.equal(h.saved[key].rotated, "81");
  assert.equal(h.saved[key].counts["18"], undefined);
  assert.equal((await h.b.lastSync()).result, "anchor_missing");
});

test("The first Bilibili sync reads further history pages, and settles for what a background tab loads", async t => {
  const h = harness(t, { bilibiliAccount: "1" });
  const done = h.b.sync("manual");
  await turn();
  h.history([200, 151]);
  await turn();
  assert.equal(h.calls.at(-1), "scroll");
  h.history([150], false);
  await h.tick(5000);
  assert.equal(h.saved[key].through, 200);
  h.block();
  await done;
  const { lists } = await h.b.lastSync();
  assert.equal(lists[0].pages, 2);
});

test("A sync that cannot record its result does not block the next one", async t => {
  const h = harness(t, { bilibiliAccount: "1" });
  const stored = globalThis.chrome.storage.local.remove;
  globalThis.chrome.storage.local.remove = async () => { throw new Error("storage"); };
  const first = h.b.sync("manual");
  await turn();
  h.block();
  await assert.rejects(first);
  globalThis.chrome.storage.local.remove = stored;
  const second = h.b.sync("manual");
  await turn();
  h.block();
  await second;
  assert.equal((await h.b.lastSync()).result, "risk_blocked");
});
