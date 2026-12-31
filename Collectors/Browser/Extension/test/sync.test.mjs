import assert from "node:assert/strict";
import test from "node:test";
import { setImmediate as turn } from "node:timers/promises";
import { bilibiliCapture } from "../bin/test-extension/bilibili.js";
import { syncQueue } from "../bin/test-extension/sync.js";
import { xCapture } from "../bin/test-extension/x.js";

const key = "bilibiliProgress:1";
const user = "https://space.bilibili.com/1";
function harness(t, saved = {}, articles = async () => []) {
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
  const calls = [], messages = [], activation = [];
  const markers = [];
  const removed = [];
  globalThis.chrome = {
    storage: { local: storage, session: storage },
    tabs: {
      onRemoved: { addListener: fn => removed.push(fn) },
      create: async ({ url, active }) => { activation.push(active); calls.push(url); return { id: 8 }; },
      update: async (id, { url }) => { assert.equal(id, 8); calls.push(url); },
      remove: async id => { calls.push("close " + id); },
    },
    windows: { getLastFocused: async () => ({ id: 2, type: "normal" }) },
    scripting: { executeScript: async () => { calls.push("scroll"); } },
  };
  const queue = syncQueue(async () => "session", (tabId, session) => {
    markers.push({ tabId, session, savedId: saved.activeSync.tabId, lastCall: calls.at(-1) });
  });
  const blocked = [];
  function send(site) {
    return async (kind, data, at, session) => {
      if ((kind === "observation" || kind === "list_read") && blocked.length) await blocked.shift();
      messages.push({ site, kind, data, at, session });
    };
  }
  const b = bilibiliCapture(send("bilibili"), queue);
  const x = xCapture(send("x"), queue, articles);
  const list = (list, extra) => b.observe(8, "observation", { account: "1", list, firstPage: true, keys: [], ...extra });
  const history = (times, firstPage = true) => list("history", { history: times.map(viewed_at => ({ viewed_at })),
    keys: times.map(String), firstPage, historyEnd: !times.length });
  const block = () => b.observe(8, "diagnostic", { evidence: "risk_blocked", operation: "navigation" });
  return { tick, b, x, queue, list, history, block, calls, messages, saved, blocked, activation,
    markers, close: id => removed.forEach(f => f(id)) };
}

test("X saves the navigation handle locally and forwards only the observed viewer", async t => {
  const h = harness(t);
  for (const [viewer, handle] of [[{ id: "4" }, "before"], [{ id: "4", handle: "after", name: "New" }, "after"]]) {
    const data = { account: "4", viewer, viewerHandle: "before", posts: [] };
    h.x.observe(7, "page", data, 105);
    await turn();
    assert.deepEqual(h.saved.xViewer, { id: "4", handle });
    assert.equal(data.viewerHandle, "before");
    assert.deepEqual(h.messages.at(-1).data, { account: "4", viewer, posts: [] });
  }
  // A mismatched viewer must not overwrite the saved navigation handle via viewerHandle.
  h.x.observe(7, "page", { account: "4", viewer: { id: "9" }, viewerHandle: "other", posts: [] }, 106);
  await turn();
  assert.deepEqual(h.saved.xViewer, { id: "4", handle: "after" });
});

test("X advances an anchor only after the complete list response is durable", async t => {
  const h = harness(t, { xViewer: { id: "4", handle: "A" }, "xAnchors:4": { bookmarks: ["9"] } });
  const job = h.x.sync("alarm");
  await turn();
  h.x.observe(8, "folders", { account: "4", folders: [] });
  let release;
  h.blocked.push(new Promise(resolve => { release = resolve; }));
  const data = { account: "4", list: "bookmarks", postIds: ["10", "9"], firstPage: true,
    posts: [{ id: "10", bookmarked: true }, { id: "9", bookmarked: true }], startedAt: 100 };
  h.x.observe(8, "list_read", data, 105);
  await turn();
  assert.deepEqual(h.saved["xAnchors:4"].bookmarks, ["9"]);
  release();
  await turn();
  const [list] = h.messages.filter(m => m.kind === "list_read");
  assert.equal(list.at, 105);
  assert.deepEqual(list.data, { ...data, syncId: h.saved.activeSync.syncId });
  assert.deepEqual(h.saved["xAnchors:4"].bookmarks, ["10", "9"]);
  h.x.observe(8, "diagnostic", { evidence: "account_mismatch" });
  await job;
});

test("X preserves the last confirmed anchor when scrolling stalls", async t => {
  const h = harness(t, { xViewer: { id: "4", handle: "A" }, "xAnchors:4": { bookmarks: ["9"] } });
  const job = h.x.sync("alarm");
  await turn();
  h.x.observe(8, "folders", { account: "4", folders: [] });
  h.x.observe(8, "list_read", { account: "4", list: "bookmarks", postIds: ["10"], firstPage: true });
  await h.tick(12000);
  h.x.observe(8, "diagnostic", { evidence: "account_mismatch" });
  await job;
  assert.deepEqual(h.saved["xAnchors:4"].bookmarks, ["9"]);
});

test("Bilibili waits for durable complete pages across the boundary second, and for each expected response", async t => {
  const h = harness(t, { bilibiliAccount: "1", [key]: { through: 100, counts: { 3: 2, 4: 1, 5: 1 }, rotated: "4" } });
  const done = h.b.sync("manual");
  await turn();
  assert.deepEqual(h.calls, ["about:blank", "https://www.bilibili.com/history"]);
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
  assert.deepEqual(h.markers, [{ tabId: 8, session: "session", savedId: 8, lastCall: "about:blank" }]);
  const { syncId, startedAt } = h.saved.activeSync;
  h.list("history", { history: [{ viewed_at: 200 }], historyEnd: true });
  await turn();
  h.block();
  await first;
  await turn();
  const result = h.messages.find(m => m.kind === "sync").data;
  assert.deepEqual(result, { syncId, trigger: "manual", startedAt, endedAt: result.endedAt, result: "risk_blocked" });
  assert.deepEqual(h.calls, ["about:blank", "https://www.bilibili.com/history", "close 8", "about:blank", "https://x.com/i/bookmarks"]);
  h.x.observe(8, "page", { account: "5" });
  await next;
  assert.equal((await h.x.lastSync()).result, "failed");
  assert.equal(h.queue.owns(8), false);
});

test("Recovery marks the saved tab before closing it and reports the interrupted sync", async t => {
  const saved = { activeSync: { site: "bilibili", browserSession: "session", syncId: "sync", tabId: 8,
    trigger: "manual", startedAt: 123 } };
  const h = harness(t, saved);
  await h.queue.recover();
  assert.deepEqual(h.calls, ["close 8"]);
  assert.equal(saved.activeSync, undefined);
  assert.deepEqual(h.markers, [{ tabId: 8, session: "session", savedId: 8, lastCall: undefined }]);
  assert.equal(h.messages[0].session, "session");
  assert.deepEqual(h.messages[0].data, { syncId: "sync", trigger: "manual", startedAt: 123,
    endedAt: h.messages[0].at, result: "failed" });
});

test("A previous browser session is reported with its original identity, without closing a reused tab", async t => {
  const h = harness(t, { activeSync: { site: "x", browserSession: "old", syncId: "sync", tabId: 8,
    trigger: "alarm", startedAt: 123 } });
  let ownedDuringMark;
  const orig = h.queue.owns;
  const saved = { activeSync: { site: "x", browserSession: "old", syncId: "sync", tabId: 8,
    trigger: "alarm", startedAt: 123, marked: true } };
  await h.queue.recover();
  assert.deepEqual(h.calls, []);
  assert.deepEqual(h.markers, [{ tabId: 8, session: "old", savedId: 8, lastCall: undefined }]);
  assert.equal(h.messages[0].session, "old");
  assert.equal((await h.x.lastSync()).result, "failed");
  assert.equal(orig(8), false);

  const already = harness(t, saved);
  await already.queue.recover();
  assert.deepEqual(already.markers, []);
  assert.equal(already.messages[0].data.result, "failed");

  const failingSaved = { activeSync: { site: "bilibili", browserSession: "session", syncId: "sync2", tabId: 8,
    trigger: "manual", startedAt: 123 } };
  const failing = harness(t, failingSaved);
  let blocked;
  const q = syncQueue(async () => "session", async () => {
    blocked = q.owns(8);
    throw new Error("mark failed");
  });
  const s = [];
  q.site("bilibili", (kind, data) => { s.push({ kind, data }); }, { scroll() {}, scrollTimeoutMs: 5000, stopOn() {} }, async () => {});
  await q.recover();
  assert.equal(blocked, true);
  assert.equal(q.owns(8), false);
  assert.deepEqual(failing.calls, ["close 8"]);
  assert.equal(failingSaved.activeSync, undefined);
  assert.equal(s[0].data.result, "failed");
  assert.equal(ownedDuringMark, undefined);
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

test("X continues beyond a page budget and rotates only the owner's interaction pages", async t => {
  const saved = { xViewer: { id: "4", handle: "A" }, "xAnchors:4": { likes: ["10", "9"] }, "xDepth:4": { likes: 10 } };
  const h = harness(t, saved);
  const job = h.x.sync("alarm");
  const emit = async (kind, data) => { h.x.observe(8, kind, { account: "4", ...data }); await turn(); };
  const list = (list, postIds = [], firstPage = true) => emit("list_read", { list, postIds, firstPage, end: !postIds.length });
  await turn();
  await emit("folders", { folders: [] });
  await list("bookmarks");
  for (let i = 0; i < 6; i++) await list("likes", [String(14 - i)], i === 0);
  assert.equal(h.calls.at(-1), "https://x.com/A/all");
  assert.equal(saved["xDepth:4"].likes, undefined);
  await emit("list_read", { list: "posts", firstPage: true, end: true, postIds: ["4"], posts: ["4", "5"].map(id => ({ id, content: { author: { id },
    metrics: { likes: 7, reposts: 1, quotes: 1, replies: 1 } } })) });
  await list("reposts");
  for (const list of ["following", "followers"]) await emit("people", { list, users: [], firstPage: true, end: true });
  assert.equal(h.calls.at(-1), "https://x.com/A/status/4");
  await emit("page", { detailId: "4", posts: [], firstPage: true, end: true });
  assert.equal(h.calls.at(-1), "https://x.com/A/status/4/quotes");
  await emit("page", { quoteId: "4", posts: [], firstPage: true, end: true });
  assert.equal(h.calls.at(-1), "https://x.com/A/status/4/likes");
  await emit("people", { list: "likers", postId: "4", users: [{ id: "9" }], firstPage: true, end: true });
  assert.equal(h.calls.at(-1), "https://x.com/A/status/4/retweets");
  await emit("people", { list: "retweeters", postId: "4", users: [], firstPage: true, end: true });
  await job;
  assert.equal(h.calls.at(-1), "close 8");
  assert.ok(!h.calls.some(c => c.includes("notifications") || c.includes("status/5")));
  assert.equal((await h.x.lastSync()).result, "anchor_reached");
});

test("X rotates past a completed article, limits attempts and continues after a missing or oversized body", async t => {
  const saved = { xViewer: { id: "4", handle: "A" }, "xLastArticle:4": "3" };
  const h = harness(t, saved, async () => ["6", "5", "4", "2", "1"]);
  const emit = async (kind, data) => { h.x.observe(8, kind, { account: "4", ...data }); await turn(); };
  const job = h.x.sync("alarm");
  await turn();
  await emit("folders", { folders: [] });
  for (const list of ["bookmarks", "likes", "posts", "reposts"])
    await emit("list_read", { list, firstPage: true, postIds: list === "bookmarks" ? ["2"] : [], end: true });
  for (const list of ["following", "followers"])
    await emit("people", { list, firstPage: true, users: [], end: true });
  for (const id of ["2", "1", "6", "5"]) {
    assert.equal(h.calls.at(-1), "https://x.com/i/status/" + id);
    if (id === "2") await h.tick(45000);
    else if (id === "1") {
      await emit("page", { posts: [{ id, articleTooLarge: true }] });
      h.x.observe(8, "diagnostic", { evidence: "delivery_rejected", field: "articleText", bytes: 105000 });
      await turn();
    } else await emit("page", { posts: [{ id, content: { articleText: "body" } }] });
  }
  await job;
  assert.equal(h.calls.at(-1), "close 8");
  assert.equal(saved["xLastArticle:4"], "5");
  const last = await h.x.lastSync();
  assert.equal(last.result, "anchor_reached");
  assert.equal(last.lists.find(l => l.name === "2").error, "article_missing");
  assert.equal(last.lists.find(l => l.name === "1").error, "article_too_large");
  assert.equal(last.lists.filter(l => l.list === "article" && l.ok).length, 2);
});

test("X deep refresh ignores old anchors and stops on a rate limit without advancing", async t => {
  const h = harness(t, { xViewer: { id: "4", handle: "A" }, "xAnchors:4": { bookmarks: ["9"] } });
  const job = h.x.sync("manual", true);
  await turn();
  assert.deepEqual(h.activation, [true]);
  h.x.observe(8, "folders", { account: "4", folders: [] });
  h.x.observe(8, "list_read", { account: "4", list: "bookmarks", postIds: ["10", "9"], firstPage: true });
  await turn();
  assert.equal(h.calls.at(-1), "scroll");
  h.x.observe(8, "diagnostic", { evidence: "http_error", field: "status_429" });
  await job;
  assert.equal((await h.x.lastSync()).result, "failed");
  assert.deepEqual(h.saved["xAnchors:4"].bookmarks, ["9"]);
  assert.equal(h.calls.at(-1), "close 8");
});

test("an empty partial X response does not erase the last known head", async t => {
  const saved = { xViewer: { id: "4", handle: "A" }, "xAnchors:4": { bookmarks: ["9"] } };
  const h = harness(t, saved);
  const job = h.x.sync("alarm");
  await turn();
  h.x.observe(8, "folders", { account: "4", folders: [] });
  h.x.observe(8, "list_read", { account: "4", list: "bookmarks", postIds: [], firstPage: true });
  await turn();
  h.x.observe(8, "diagnostic", { evidence: "account_mismatch" });
  await job;
  assert.deepEqual(saved["xAnchors:4"].bookmarks, ["9"]);
});

test("closing the visible deep refresh immediately stops the run and leaves other tabs alone", async t => {
  const h = harness(t, { xViewer: { id: "4", handle: "A" } });
  const job = h.x.sync("manual", true);
  await turn();
  h.close(7);
  assert.ok((await h.x.status()).running);
  h.close(8);
  await job;
  assert.equal((await h.x.lastSync()).lists[0].error, "tab_closed");
  assert.deepEqual(h.calls, ["about:blank", "https://x.com/i/bookmarks"]);
});

test("a partial X response containing the old anchor cannot confirm a refresh", async t => {
  const saved = { xViewer: { id: "4", handle: "A" }, "xAnchors:4": { bookmarks: ["9"] } };
  const h = harness(t, saved);
  const job = h.x.sync("manual");
  await turn();
  h.x.observe(8, "folders", { account: "4", folders: [] });
  h.x.observe(8, "list_read", { account: "4", list: "bookmarks", postIds: ["10", "9"], firstPage: true, partial: true });
  await turn();
  h.x.observe(8, "diagnostic", { evidence: "account_mismatch" });
  await job;
  assert.deepEqual(saved["xAnchors:4"].bookmarks, ["9"]);
});

test("X does not stop at one resurfaced post and forgets deleted interaction targets", async t => {
  const saved = { xViewer: { id: "4", handle: "A" }, "xAnchors:4": { bookmarks: ["9","8","7"] },
    "xAudience:4": { "likers/6": { postId: "6", list: "likers", count: 1, checked: 0, depth: 5 } } };
  const h = harness(t, saved);
  h.x.observe(7, "action", { account: "4", action: "delete", postId: "6" });
  const job = h.x.sync("alarm");
  await turn();
  h.x.observe(8, "folders", { account: "4", folders: [] });
  h.x.observe(8, "list_read", { account: "4", list: "bookmarks", postIds: ["12","9","11"], firstPage: true });
  await turn();
  assert.equal(h.calls.at(-1), "scroll");
  h.x.observe(8, "list_read", { account: "4", list: "bookmarks", postIds: ["10","8","7"], firstPage: false });
  await turn();
  assert.equal(h.calls.at(-1), "https://x.com/A/likes");
  h.x.observe(8, "diagnostic", { evidence: "account_mismatch" });
  await job;
  assert.deepEqual(saved["xAudience:4"], {});
});
