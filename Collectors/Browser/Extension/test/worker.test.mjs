import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { setTimeout as sleep } from "node:timers/promises";
import test from "node:test";
import { IDBFactory } from "fake-indexeddb";
import { openOutbox } from "../bin/test-extension/outbox.js";

function event() {
  const listeners = [];
  return { addListener: listener => listeners.push(listener), emit: (...args) => listeners.forEach(listener => listener(...args)),
    get count() { return listeners.length; } };
}
function storage(saved = {}) {
  return {
    saved,
    get: async name => ({ [name]: structuredClone(saved[name]) }),
    set: async values => Object.assign(saved, structuredClone(values)),
    remove: async name => { delete saved[name]; },
  };
}
const window = (id, incognito, tabs, focused = false) => ({ id, incognito, focused, tabs });
const tab = (id, windowId, incognito, title, active = true) => ({
  id, windowId, incognito, title, active, url: incognito ? "https://private.test" : "https://example.test",
});
let workerNumber = 0;
async function eventually(check) {
  for (let i = 0; i < 200; i++) {
    const value = await check();
    if (value) return value;
    await sleep(10);
  }
  assert.fail("extension did not reach the expected state");
}

async function harness(t, { worker = "worker-dev+test.js" } = {}) {
  t.mock.method(console, "error", () => {});
  globalThis.location = new URL("chrome-extension://fixture/" + worker);
  t.after(() => { delete globalThis.location; });
  globalThis.indexedDB = new IDBFactory();
  const retries = [];
  t.mock.method(globalThis, "setTimeout", (callback, delay) => retries.push({ callback, delay }));
  t.mock.method(globalThis, "clearTimeout", id => { if (retries[id - 1]) retries[id - 1].cleared = true; });

  const normalTab = tab(7, 1, false, "A");
  const privateTab = tab(55, 99, true, "private title");
  const windows = [window(1, false, [normalTab], true), window(99, true, [privateTab])];
  const items = [{ id: 3, incognito: false, filename: "/tmp/A", state: "in_progress" },
    { id: 44, incognito: true, filename: "/tmp/private" }];
  const base = {
    webNavigation: { onCommitted: event(), getFrame: async () => null },
    storage: {
      local: storage(),
      session: storage(),
    },
    alarms: { onAlarm: event(), get: async () => undefined, create: t.mock.fn(async () => {}), clear: t.mock.fn(async () => true) },
    action: { badge: undefined, setBadgeText: async ({ text }) => { base.action.badge = text; }, setBadgeBackgroundColor: async () => {},
      icon: undefined, title: undefined, setIcon: async ({ imageData }) => { base.action.icon = imageData[16]; },
      setTitle: async ({ title }) => { base.action.title = title; } },
    tabs: { onCreated: event(), onUpdated: event(), onRemoved: event(), onActivated: event(), onDetached: event(),
      onAttached: event(), onReplaced: event(), get: async id => windows.flatMap(window => window.tabs).find(tab => tab.id === id) },
    windows: { WINDOW_ID_NONE: -1, onCreated: event(), onRemoved: event(), onFocusChanged: event(),
      getLastFocused: async () => ({ id: 1, type: "normal", incognito: false }),
      getAll: async options => { assert.equal(options.populate, true); return structuredClone(windows); },
      get: async id => windows.find(window => window.id === id) },
    downloads: { onCreated: event(), onChanged: event(), onErased: event(),
      search: async query => query.id === undefined ? structuredClone(items) : items.filter(item => item.id === query.id) },
    bookmarks: { onCreated: event(), onChanged: event(), onRemoved: event(), onMoved: event(), onChildrenReordered: event(),
      getTree: async () => [{ id: "0", title: "", children: [{ id: "1", parentId: "0", title: "A", index: 0 }] }] },
    history: { onVisitRemoved: event(), search: async () => [], getVisits: async () => [] },
  };
  const harness = { ...base, ports: [], retries,
    controls: { hold: () => false, history: undefined, acceptOpen: true, manifest: {}, openReply: { ok: true, protocol: 3, receiverIdentity: "dev+test" } } };
  t.mock.method(globalThis, "fetch", async url => {
    if (url.startsWith("chrome-extension://fixture/icons/")) return new Response("png");
    assert.equal(url, "chrome-extension://fixture/config.json");
    return new Response(JSON.stringify({ instance: "dev_fixture", port: 47971 }));
  });
  globalThis.createImageBitmap = async () => ({});
  globalThis.OffscreenCanvas = class {
    getContext() {
      const drawn = { filter: "none", dot: false };
      return { drawImage() { drawn.filter = this.filter ?? "none"; }, beginPath() {}, arc() { drawn.dot = true; }, fill() {},
        getImageData: () => drawn };
    }
  };
  class MockWebSocket extends EventTarget {
    static CLOSING = 2;
    readyState = 0;
    messages = [];
    constructor(url) {
      super();
      assert.equal(url, "ws://127.0.0.1:47971/");
      harness.ports.push(this);
      queueMicrotask(() => {
        this.readyState = 1;
        this.dispatchEvent(new Event("open"));
      });
    }
    close() {
      if (this.readyState >= MockWebSocket.CLOSING) return;
      this.readyState = 3;
      this.dispatchEvent(new Event("close"));
    }
    reply(value) { this.dispatchEvent(new MessageEvent("message", { data: JSON.stringify(value) })); }
    ack(sequence) { this.reply(sequence === undefined ? { ok: true } : { ok: true, sequence }); }
    send(value) {
      assert.equal(this.readyState, 1);
      const request = JSON.parse(value);
      this.messages.push(request);
      if (request.type === "open") {
        if (harness.controls.acceptOpen) queueMicrotask(() => this.reply(harness.controls.openReply));
      } else if (request.type === "history_poll") {
        const history = harness.controls.history;
        harness.controls.history = undefined;
        queueMicrotask(() => this.reply({ ok: true, history }));
      } else if (request.type === "x_articles") {
        queueMicrotask(() => this.reply({ ok: true, articles: harness.controls.articles ?? [] }));
      } else if (!harness.controls.hold(request)) queueMicrotask(() => this.ack(request.sequence));
    }
  }
  const websocket = globalThis.WebSocket;
  globalThis.WebSocket = MockWebSocket;
  t.after(() => { globalThis.WebSocket = websocket; });
  const reload = t.mock.fn();
  globalThis.chrome = { ...base, runtime: { getURL: path => `chrome-extension://fixture/${path}`,
    getManifest: () => harness.controls.manifest, reload, onMessage: event(), onInstalled: event(), onStartup: event() } };
  harness.reload = reload;
  harness.worker = () => import(`../bin/test-extension/worker.js?worker=${++workerNumber}`);
  harness.ready = async () => {
    await harness.worker();
    const port = await eventually(() => {
      const port = harness.ports[0];
      return port?.messages.some(m => m.type === "history_poll") && deliveries(port).length >= 3 && port;
    });
    harness.outbox = await openOutbox();
    return port;
  };
  return harness;
}
const deliveries = port => port.messages.filter(message => message.type === "delivery");

for (const [signal, navigator] of Object.entries({
  brands: { userAgentData: { brands: [{ brand: "Chromium" }, { brand: "Microsoft Edge" }] }, userAgent: "Chrome/131" },
  userAgent: { userAgent: "Chrome/131 Safari/537.36 Edg/131" },
})) {
  test(`worker reports Edge in the open message using ${signal}`, async t => {
    t.mock.getter(globalThis, "navigator", () => navigator);
    const h = await harness(t);
    const port = await h.ready();
    assert.equal(port.messages[0].browser, "edge");
  });
}

test("a cached worker reports its own build even when Chrome has read the new manifest", async t => {
  const h = await harness(t);
  h.controls.manifest = { version_name: "dev+new" };
  h.controls.openReply = { ok: true, protocol: 3, receiverIdentity: "dev+new", reload: false };
  const port = await h.ready();
  assert.equal(port.messages[0].extensionIdentity, "dev+test");
  assert.equal(h.reload.mock.callCount(), 0);
});

test("incompatible handshakes reload once and keep the queue until a compatible retry", async t => {
  const h = await harness(t);
  const outbox = await openOutbox();
  await outbox.add({ scope: "tabs", kind: "tab_removed", data: { tabId: 7 }, observedAtUtcMs: 1000,
    browserSession: crypto.randomUUID() });
  const pending = await outbox.first();
  h.controls.openReply = { ok: false, protocol: 2, error: "browser protocol mismatch", reload: true };
  await h.worker();
  await eventually(() => h.reload.mock.callCount() === 1);
  assert.equal(h.retries.length, 0);
  await h.worker();
  await eventually(() => h.retries.length === 1);
  for (const reply of [
    { ok: false, protocol: 3, receiverIdentity: "dev+test" },
    { ok: true, protocol: 2, receiverIdentity: "dev+test" },
    { ok: true, receiverIdentity: "dev+test" },
  ]) {
    h.controls.openReply = reply;
    const retry = h.retries.length;
    h.retries.at(-1).callback();
    await eventually(() => h.retries.length > retry);
  }
  for (const port of h.ports) {
    assert.equal(port.readyState, 3);
    assert.deepEqual(port.messages.map(m => [m.type, m.protocol]), [["open", 3]]);
  }
  assert.equal(h.reload.mock.callCount(), 1);
  assert.deepEqual(await outbox.first(), pending);
  h.controls.openReply = { ok: true, protocol: 3, receiverIdentity: "dev+test" };
  h.retries.at(-1).callback();
  const replay = await eventually(() => deliveries(h.ports.at(-1))[0]);
  assert.deepEqual(replay, { type: "delivery", ...pending });
});

test("a requested reload closes the socket and preserves the pending outbox for the next worker", async t => {
  const h = await harness(t);
  h.controls.manifest = { version_name: "dev+new" };
  h.controls.openReply = { ok: true, protocol: 3, receiverIdentity: "dev+new", reload: true };
  const outbox = await openOutbox();
  await outbox.add({ scope: "tabs", kind: "tab_updated", data: { tabId: 7, change: { title: "Still pending" } },
    observedAtUtcMs: 1000, browserSession: crypto.randomUUID() });
  const pending = await outbox.first();

  await h.worker();
  await eventually(() => h.reload.mock.callCount() === 1);
  assert.equal(h.ports[0].readyState, 3);
  assert.deepEqual(h.ports[0].messages.map(message => message.type), ["open"]);
  assert.deepEqual(await outbox.first(), pending);
  assert.equal(h.retries.length, 0);

  await h.worker();
  const replay = await eventually(() => h.ports[1] && deliveries(h.ports[1])[0]);
  assert.deepEqual(replay, { type: "delivery", ...pending });
  assert.equal(h.reload.mock.callCount(), 1);
});

test("returning to a previous dev build can reload again after a matching connection", async t => {
  const h = await harness(t);
  h.controls.openReply = { ok: true, protocol: 3, receiverIdentity: "dev+new", reload: true };
  await h.worker();
  await eventually(() => h.reload.mock.callCount() === 1);
  h.controls.openReply = { ok: true, protocol: 3, receiverIdentity: "dev+test", reload: false };
  await h.worker();
  await eventually(() => h.ports[1]?.messages.some(m => m.type === "history_poll"));
  h.controls.openReply = { ok: true, protocol: 3, receiverIdentity: "dev+new", reload: true };
  await h.worker();
  await eventually(() => h.reload.mock.callCount() === 2 || h.ports[2]?.messages.some(m => m.type === "history_poll"));
  assert.equal(h.reload.mock.callCount(), 2);
});

test("retryable delivery replies back off without dropping or skipping the queue head", async t => {
  const h = await harness(t);
  const first = await h.ready();
  h.controls.hold = message => message.kind === "tab_updated";
  h.tabs.onUpdated.emit(7, { title: "B" }, tab(7, 1, false, "B"));
  h.tabs.onUpdated.emit(7, { title: "C" }, tab(7, 1, false, "C"));
  const pending = await eventually(() => deliveries(first).find(message => message.kind === "tab_updated"));
  first.reply({ ok: false, error: "busy" });
  await eventually(() => h.retries[0]);
  assert.equal(h.retries[0].delay, 1000);
  h.retries[0].callback();
  const replay = await eventually(() => h.ports[1]?.messages.find(message => message.type === "delivery"));
  assert.deepEqual(replay, pending);
  h.ports[1].reply({ ok: false, error: "busy" });
  await eventually(() => h.retries[1]);
  assert.equal(h.retries[1].delay, 2000);
  assert.equal((await h.outbox.first()).sequence, pending.sequence);
  h.retries[1].callback();
  await eventually(() => deliveries(h.ports[2] ?? { messages: [] }).length);
  h.ports[2].reply({ ok: true, rejected: true, sequence: pending.sequence });
  const following = await eventually(() => deliveries(h.ports[2])[1]);
  assert.equal(following.sequence, pending.sequence + 1);
  assert.equal(following.data.change.title, "C");
});

test("startup creates installation identity and forwards full snapshots and absolute events", async t => {
  const h = await harness(t);
  const port = await h.ready();
  const { profileId, extensionIdentity } = port.messages[0];
  assert.equal(port.messages[0].browser, "chrome");
  assert.equal(extensionIdentity, "dev+test");
  assert.match(profileId, /^[0-9a-f-]{36}$/);
  assert.deepEqual(h.storage.local.saved, { profileId });
  assert.equal(h.storage.session.saved.browserSession, port.messages[0].browserSession);
  assert.deepEqual(deliveries(port).map(message => message.scope).sort(), ["bookmarks", "downloads", "tabs"]);
  for (const delivery of deliveries(port)) assert.equal(delivery.kind, "snapshot");
  const bookmarkSnapshot = deliveries(port).find(message => message.scope === "bookmarks");
  assert.deepEqual(bookmarkSnapshot.data, [{ id: "0", title: "" }, { id: "1", parentId: "0", title: "A" }]);

  h.tabs.onUpdated.emit(7, { title: "B" }, tab(7, 1, false, "B"));
  h.tabs.onUpdated.emit(7, { title: "A" }, tab(7, 1, false, "A"));
  h.bookmarks.onMoved.emit("1", { parentId: "2", oldParentId: "0", index: 4, oldIndex: 0 });
  h.downloads.onChanged.emit({ id: 3, filename: { previous: "/tmp/A", current: "/tmp/B" } });
  await eventually(() => deliveries(port).length === 7);
  const events = deliveries(port).slice(3);
  assert.deepEqual(events.map(message => message.data), [
    { tabId: 7, change: { title: "B" } }, { tabId: 7, change: { title: "A" } }, { id: "1", parentId: "2" },
    { id: 3, filename: { previous: "/tmp/A", current: "/tmp/B" } },
  ]);
  assert.deepEqual(events.map(message => message.sequence), [4, 5, 6, 7]);
  assert.equal(h.bookmarks.onChildrenReordered.count, 0);
  h.alarms.onAlarm.emit({ name: "orisumi-capture" });
  await eventually(() => deliveries(port).length === 8);
  assert.equal(deliveries(port)[7].kind, "snapshot");
  assert.equal(deliveries(port)[7].scope, "tabs");
});

test("outbox survives a disconnected WebSocket, backs off and replays the exact pending sequence until ACK", async t => {
  const h = await harness(t);
  const first = await h.ready();
  h.controls.hold = message => message.kind === "tab_updated";
  h.tabs.onUpdated.emit(7, { title: "B" }, tab(7, 1, false, "B"));
  const pending = await eventually(() => deliveries(first).find(message => message.kind === "tab_updated"));
  assert.equal((await h.outbox.first()).sequence, pending.sequence);
  first.close();
  await eventually(() => h.retries.length === 1);
  assert.equal(h.retries[0].delay, 1000);

  h.tabs.onUpdated.emit(7, { title: "A" }, tab(7, 1, false, "A"));
  h.controls.acceptOpen = false;
  h.retries[0].callback();
  const second = await eventually(() => h.ports[1]?.messages.length && h.ports[1]);
  second.close();
  await eventually(() => h.retries.length === 2);
  assert.equal(h.retries[1].delay, 2000);
  assert.equal((await (await openOutbox()).first()).sequence, pending.sequence);

  h.controls.acceptOpen = true;
  h.retries[1].callback();
  const third = await eventually(() => deliveries(h.ports[2] ?? { messages: [] }).length && h.ports[2]);
  assert.deepEqual(deliveries(third)[0], pending);
  assert.equal(third.messages[0].queueId, first.messages[0].queueId);
  assert.equal(third.messages[0].profileId, first.messages[0].profileId);
  third.ack(pending.sequence);
  await eventually(() => deliveries(third).length >= 2);
  const next = deliveries(third)[1];
  assert.equal(next.sequence, pending.sequence + 1);
  assert.equal(next.data.change.title, "A");
  assert.equal((await h.outbox.first()).sequence, next.sequence);
  third.ack(next.sequence);
  await eventually(async () => !await h.outbox.first());
  third.close();
  await eventually(() => h.retries.length === 3);
  assert.equal(h.retries[2].delay, 1000);
});

test("incognito data is filtered before entering the queue, including focus and ID-only events", async t => {
  const h = await harness(t);
  const port = await h.ready();
  const privateTab = tab(55, 99, true, "private title");
  h.tabs.onCreated.emit(privateTab);
  h.tabs.onUpdated.emit(55, { title: "private change" }, privateTab);
  h.tabs.onActivated.emit({ tabId: 55, windowId: 99 });
  h.tabs.onAttached.emit(55, { newWindowId: 99, newPosition: 0 });
  h.tabs.onRemoved.emit(55, { windowId: 99 });
  h.windows.onCreated.emit(window(99, true, [privateTab]));
  h.windows.onFocusChanged.emit(99);
  h.windows.onRemoved.emit(99);
  h.downloads.onCreated.emit({ id: 44, incognito: true, filename: "/tmp/private" });
  h.downloads.onChanged.emit({ id: 44, filename: { current: "/tmp/private-change" } });
  h.downloads.onErased.emit(44);
  h.tabs.onUpdated.emit(7, { title: "ordinary change" }, tab(7, 1, false, "ordinary change"));
  await eventually(() => deliveries(port).some(message => message.kind === "tab_updated"));
  assert.deepEqual(deliveries(port).slice(3).map(message => [message.kind, message.data]), [
    ["window_focus_changed", { windowId: null }],
    ["tab_updated", { tabId: 7, change: { title: "ordinary change" } }],
  ]);
  const transported = JSON.stringify(deliveries(port).map(message => message.data));
  assert.doesNotMatch(transported, /private|\b(44|55|99)\b/);
  const manifest = JSON.parse(await readFile(new URL("../manifest.json", import.meta.url)));
  assert.equal(manifest.incognito, "not_allowed");
  assert.ok(!("version_name" in manifest));
  assert.equal(manifest.minimum_chrome_version, "116");
  assert.equal(manifest.action.default_popup, "popup.html");
  assert.ok(!manifest.permissions.some(name => ["nativeMessaging", "cookies", "debugger", "webRequest"].includes(name)));
  assert.deepEqual(manifest.host_permissions, ["https://x.com/*", "https://*.bilibili.com/*"]);
  for (const [site, match] of [["x", "https://x.com/*"], ["bilibili", "https://*.bilibili.com/*"]]) {
    const scripts = manifest.content_scripts.filter(script => script.js[0].startsWith(site + "-"));
    assert.deepEqual(scripts.map(script => [script.js, script.world ?? "ISOLATED"]), [
      [[site + "-bridge.js"], "ISOLATED"], [[site + "-page.js"], "MAIN"],
    ]);
    for (const script of scripts) {
      assert.equal(script.run_at, "document_start");
      assert.deepEqual(script.matches, [match]);
      if (site === "bilibili") assert.deepEqual(script.exclude_matches,
        ["live", "passport", "pay"].map(host => "https://" + host + ".bilibili.com/*"));
    }
  }
});

test("a new worker replays the pending delivery with the same queue and Chrome session identity", async t => {
  const h = await harness(t);
  const oldWorker = await h.ready();
  h.controls.hold = message => message.kind === "tab_updated";
  h.tabs.onUpdated.emit(7, { title: "Still pending" }, tab(7, 1, false, "Still pending"));
  const pending = await eventually(() => deliveries(oldWorker).find(message => message.kind === "tab_updated"));
  oldWorker.close();
  await h.worker();
  const restarted = await eventually(() => h.ports[1] && deliveries(h.ports[1]).length && h.ports[1]);
  assert.deepEqual(restarted.messages[0], oldWorker.messages[0]);
  assert.deepEqual(deliveries(restarted)[0], pending);
  restarted.ack(pending.sequence);
  await eventually(async () => !await h.outbox.first());
});

test("history follows the receiver's range and collects retained visits and history titles", async t => {
  const h = await harness(t);
  const queries = [];
  const visit = { id: "13", visitId: "12", visitTime: 750.25, transition: "link", referringVisitId: "0", isLocal: true };
  h.history.search = async query => { queries.push(query); return [{ url: "https://example.test", title: "From history" }]; };
  h.history.getVisits = async ({ url }) => { assert.equal(url, "https://example.test"); return [visit]; };
  h.controls.history = { direction: "forward", cursor: 65000, startTime: 5000, endTime: 90000 };
  const port = await h.ready();
  const range = await eventually(() => deliveries(port).find(message => message.kind === "range"));
  assert.deepEqual(queries, [{ text: "", startTime: 5000, endTime: 90000, maxResults: 10000 }]);
  assert.deepEqual(range.data, { ...{ direction: "forward", cursor: 65000, startTime: 5000, endTime: 90000 },
    pages: [{ url: "https://example.test", title: "From history", visits: [visit] }] });
});

test("large deliveries use one WebSocket message and heartbeats leave the request pending", async t => {
  const h = await harness(t);
  const port = await h.ready();
  const title = ("🧪\\\n").repeat(300_000);
  h.controls.hold = message => message.kind === "tab_updated";
  h.tabs.onUpdated.emit(7, { title }, tab(7, 1, false, title));
  const message = await eventually(() => deliveries(port).find(message => message.kind === "tab_updated"));
  assert.equal(port.messages.filter(frame => frame.kind === "tab_updated").length, 1);
  assert.equal(message.data.change.title, title);
  port.reply({ type: "heartbeat" });
  await sleep(20);
  assert.equal(h.retries.length, 0);
  assert.equal((await h.outbox.first()).sequence, message.sequence);
  port.ack(message.sequence);
  await eventually(async () => !await h.outbox.first());
});

test("X messages require this extension and a normal top-level X tab", async t => {
  const h = await harness(t);
  const port = await h.ready();
  chrome.runtime.id = "fixture";
  const sender = { id: "fixture", frameId: 0, origin: "https://x.com", tab: { id: 7, incognito: false } };
  const message = { type: "x", observedAt: 1234, kind: "action", data: { account: "1", action: "like", postId: "9" } };
  for (const other of [{ id: "other" }, { frameId: 1 }, { origin: "https://example.test" }, { tab: { id: 8, incognito: true } }, {}])
    chrome.runtime.onMessage.emit(message, { ...sender, ...other });
  chrome.tabs.onRemoved.emit(7, {});
  await eventually(() => deliveries(port).some(m => m.kind === "tab_removed"));
  const seen = deliveries(port).filter(m => m.scope === "x");
  assert.equal(seen.length, 1);
  assert.equal(seen[0].kind, "action");
  assert.equal(seen[0].observedAtUtcMs, message.observedAt);
  assert.deepEqual(seen[0].data, message.data);
});

test("Bilibili messages require a matching site, extension and normal top-level tab", async t => {
  const h = await harness(t);
  const port = await h.ready();
  chrome.runtime.id = "fixture";
  const sender = { id: "fixture", frameId: 0, origin: "https://www.bilibili.com", tab: { id: 7, incognito: false } };
  const message = { type: "bilibili", version: 5, kind: "schema", data: { schema: { variants: [] } } };
  for (const origin of ["https://x.com", "https://bilibili.com", "http://www.bilibili.com", "https://evilbilibili.com",
    "https://www.bilibili.com.example.test", "https://live.bilibili.com", "https://passport.bilibili.com", "https://pay.bilibili.com"])
    chrome.runtime.onMessage.emit(message, { ...sender, origin });
  chrome.runtime.onMessage.emit({ type: "x", observedAt: 1234, kind: "action", data: {} }, sender);
  chrome.runtime.onMessage.emit({ ...message, kind: "action" }, sender);
  for (const other of [{ id: "other" }, { frameId: 1 }, { tab: { id: 7, incognito: true } }, { tab: { id: -1 } }, {}])
    chrome.runtime.onMessage.emit(message, { ...sender, ...other });
  chrome.tabs.onRemoved.emit(7, {});
  await eventually(() => deliveries(port).some(m => m.kind === "tab_removed"));
  assert.deepEqual(deliveries(port).filter(m => ["x", "bilibili"].includes(m.scope)).map(m => [m.scope, m.kind, m.data]),
    [["bilibili", "schema", message.data]]);
});

test("an extension update reattaches both scripts to open normal X and Bilibili documents", async t => {
  const h = await harness(t);
  await h.ready();
  chrome.tabs.query = async filter => {
    if (filter.url === "https://*.bilibili.com/*") return [
      { id: 5, url: "https://www.bilibili.com/video/1" }, { id: 6, url: "https://live.bilibili.com/1" },
      { id: 7, incognito: true, url: "https://www.bilibili.com" }];
    assert.deepEqual(filter, { url: "https://x.com/*" });
    return [{ id: 1, incognito: true }, { id: 2, discarded: true }, { id: 3 }];
  };
  const injections = [];
  chrome.scripting = { executeScript: async args => injections.push(args) };
  chrome.runtime.onInstalled.emit();
  await eventually(() => injections.length === 4);
  assert.deepEqual(injections.filter(i => i.target.tabId === 5), [
    { target: { tabId: 5 }, files: ["bilibili-bridge.js"] },
    { target: { tabId: 5 }, files: ["bilibili-page.js"], world: "MAIN" }]);
  assert.deepEqual(injections.filter(i => i.target.tabId === 3), [{ target: { tabId: 3 }, files: ["x-bridge.js"] },
    { target: { tabId: 3 }, files: ["x-page.js"], world: "MAIN" }]);
});

test("X forwards explicit negatives without keeping an engagement index", async t => {
  const h = await harness(t);
  const port = await h.ready();
  const sender = { frameId: 0, origin: "https://x.com", tab: { id: 1, incognito: false } };
  const page = (account, posts) => chrome.runtime.onMessage.emit({ type: "x", observedAt: 1234, kind: "page",
    data: { account, viewer: { id: account }, posts, startedAt: Date.now() } }, sender);
  const inactive = { id: "9", liked: false, bookmarked: false };
  page("1", [{ id: "9", liked: true }]);
  page("2", [inactive]);
  page("1", [inactive, { ...inactive, id: "8" }]);
  chrome.tabs.onRemoved.emit(7, {});
  await eventually(() => deliveries(port).some(m => m.kind === "tab_removed"));
  const seen = deliveries(port).filter(m => m.scope === "x");
  assert.deepEqual(seen.map(m => m.data.posts), [[{ id: "9", liked: true }], [inactive], [inactive, { ...inactive, id: "8" }]]);
  assert.ok(!Object.keys(h.storage.local.saved).some(key => key.startsWith("x:")));
});

async function syncHarness(t) {
  const h = await harness(t);
  h.storage.local.saved.xAutoSync = true;
  const opened = [], closed = [], navigated = [], scrolled = [];
  h.tabs.create = async options => { opened.push(options); return { id: 23 }; };
  h.tabs.update = async (id, { url }) => { navigated.push({ id, url }); };
  h.tabs.remove = async id => { closed.push(id); };
  chrome.scripting = { executeScript: async ({ target, world }) => {
    if (world === "MAIN") return result.seen ? [{ result: result.seen.join("_") }] : [];
    scrolled.push(target.tabId);
  } };
  const port = await h.ready();
  const emit = (kind, data, tabId = 23) => chrome.runtime.onMessage.emit({ type: "x", observedAt: 1234, kind,
    data: { account: "15", viewer: { id: "15", handle: "Alice", name: "A" }, startedAt: Date.now(), ...data } }, { frameId: 0, origin: "https://x.com", tab: { id: tabId, incognito: false } });
  const list = (list, postIds, firstPage = true, extra) => emit("list_read", { list, postIds, firstPage, end: !postIds.length, ...extra });
  const relationships = async () => {
    for (const list of ["following", "followers"]) {
      await eventually(() => navigated.at(-1)?.url.endsWith("/" + list));
      emit("people", { list, firstPage: true, users: [], end: true });
    }
  };
  const messages = kind => deliveries(port).filter(m => m.scope === "x" && m.kind === kind).map(m => m.data);
  const complete = (n = 1) => eventually(() => messages("sync")[n - 1]);
  const viewer = () => emit("page", { viewer: { id: "15", handle: "Alice", name: "A" }, posts: [] }, 7);
  const timeout = async delay => {
    const timer = await eventually(() => h.retries.find(t => t.delay === delay && !t.cleared));
    timer.callback();
  };
  const result = { ...h, opened, closed, navigated, scrolled, emit, list, relationships, messages, complete, viewer, timeout };
  return result;
}

function popup(message) {
  return new Promise(resolve => chrome.runtime.onMessage.emit(message, { url: "chrome-extension://fixture/popup.html" }, resolve));
}

test("startup replays a collector tab and interrupted sync under their original browser session", async t => {
  const h = await harness(t);
  const browserSession = crypto.randomUUID(), syncId = crypto.randomUUID();
  h.storage.local.saved.activeSync = { site: "x", tabId: 7, browserSession, syncId, trigger: "alarm", startedAt: 123 };
  const port = await h.ready();
  const sync = await eventually(() => deliveries(port).find(m => m.kind === "sync"));
  assert.notEqual(h.storage.session.saved.browserSession, browserSession);
  assert.deepEqual(deliveries(port).filter(m => m.browserSession === browserSession).map(m => [m.scope, m.kind, m.data]), [
    ["tabs", "collector_tab", { tabId: 7 }],
    ["x", "sync", { syncId, trigger: "alarm", startedAt: 123, endedAt: sync.observedAtUtcMs, result: "failed" }],
  ]);
});

test("X alarm and manual sync require a known account and a normal window", async t => {
  const h = await syncHarness(t);
  assert.ok(h.alarms.create.mock.calls.some(call =>
    call.arguments[0] === "orisumi-x" && call.arguments[1].periodInMinutes === 240));
  h.alarms.onAlarm.emit({ name: "orisumi-x" });
  const skipped = await h.complete();
  assert.equal(skipped.trigger, "alarm");
  assert.equal(skipped.result, "skipped_no_account");
  h.viewer();
  h.windows.getLastFocused = async () => { throw new Error("no windows"); };
  await popup({ type: "x-sync" });
  assert.equal((await h.complete(2)).result, "skipped_no_window");
  assert.deepEqual(h.opened, []);
  assert.ok(!deliveries(h.ports[0]).some(m => m.kind === "collector_tab"));
});

test("X runs one background sync, reads folders in order, stops at anchors or five pages", async t => {
  const h = await syncHarness(t);
  h.storage.local.saved["xAnchors:15"] = { bookmarks: ["1"], "folder/30": ["5"], likes: ["6"], posts: ["9"] };
  h.viewer();
  await popup({ type: "x-sync" });
  h.alarms.onAlarm.emit({ name: "orisumi-x" });
  const marker = await eventually(() => deliveries(h.ports[0]).find(m => m.kind === "collector_tab"));
  assert.equal(marker.scope, "tabs");
  assert.deepEqual(marker.data, { tabId: 23 });
  assert.equal(marker.browserSession, h.storage.session.saved.browserSession);
  assert.equal(h.storage.local.saved.activeSync.tabId, 23);
  assert.deepEqual(h.messages("sync"), []);
  assert.deepEqual(h.storage.local.saved["xAnchors:15"], { bookmarks: ["1"], "folder/30": ["5"], likes: ["6"], posts: ["9"] });
  h.list("bookmarks", ["2"]);
  h.emit("folders", { folders: [{ id: "30", name: "A" }, { id: "31", name: "B" }] });
  await eventually(() => h.scrolled.length === 1);
  h.list("bookmarks", ["1"], false);
  await eventually(() => h.navigated.length === 2);
  h.list("folder", ["5"], true, { folderId: "30" });
  await eventually(() => h.navigated.length === 3);
  h.list("folder", [], true, { folderId: "31" });
  await eventually(() => h.navigated.length === 4);
  for (let i = 0; i < 5; ++i) {
    h.list("likes", [String(i + 1)], i === 0);
    if (i < 4) await eventually(() => h.scrolled.length === i + 2);
  }
  await eventually(() => h.navigated.length === 5);
  h.list("posts", ["10", "9"]);
  await eventually(() => h.navigated.length === 6);
  h.list("reposts", []);
  await h.relationships();
  const sync = await h.complete();
  const urls = ["i/bookmarks", "i/bookmarks/30", "i/bookmarks/31", "Alice/likes", "Alice/all", "Alice/reposts", "Alice/following", "Alice/followers"]
    .map(path => "https://x.com/" + path);
  assert.deepEqual(h.opened, [{ windowId: 1, active: false, url: "about:blank" }]);
  assert.deepEqual(h.navigated, urls.map(url => ({ id: 23, url })));
  assert.deepEqual(h.scrolled, Array(5).fill(23));
  assert.deepEqual(h.closed, [23]);
  assert.equal(sync.trigger, "manual");
  assert.equal(sync.result, "anchor_missing");
  assert.deepEqual(deliveries(h.ports[0]).filter(m => m.kind === "collector_tab"), [marker]);
  assert.ok(sync.endedAt >= sync.startedAt);
  assert.deepEqual(Object.keys(sync).sort(), ["endedAt", "result", "startedAt", "syncId", "trigger"]);
  assert.ok(sync.syncId);
  assert.equal(h.messages("list_read").length, 11);
  assert.ok(h.messages("list_read").every(m => m.syncId === sync.syncId));
  assert.deepEqual(h.storage.local.saved["xAnchors:15"], { bookmarks: ["2", "1"], "folder/30": ["5"], likes: ["6"], posts: ["10", "9"] });
  assert.deepEqual(h.storage.local.saved.xViewer, { id: "15", handle: "Alice" });
  assert.deepEqual(h.messages("diagnostic"), []);
});

test("X alarm polls after delivery, waits for the target article and stops on 429", async t => {
  const h = await syncHarness(t);
  h.controls.articles = ["32", "31", "30"];
  h.viewer();
  h.alarms.onAlarm.emit({ name: "orisumi-x" });
  await eventually(() => h.opened.length);
  h.emit("folders", { folders: [] });
  for (const [i, list] of ["bookmarks", "likes", "posts", "reposts"].entries()) {
    await eventually(() => h.navigated.length === i + 1);
    h.list(list, []);
  }
  await h.relationships();
  await eventually(() => h.navigated.at(-1)?.url.endsWith("/status/32"));
  const requests = h.ports[0].messages;
  const poll = requests.findIndex(m => m.type === "x_articles");
  assert.equal(requests[poll].account, "15");
  assert.equal(requests[poll - 1].data.list, "followers");
  h.emit("page", { posts: [{ id: "32", content: { articleTitle: "title" } }, { id: "31", content: { articleText: "other" } }] });
  await eventually(() => h.messages("page").some(p => p.posts.length === 2));
  assert.ok(h.navigated.at(-1).url.endsWith("/status/32"));
  h.emit("page", { posts: [{ id: "32", articleText: "unrelated tab" }] }, 7);
  h.emit("page", { posts: [{ id: "32", articleText: "quoted body" }] });
  await eventually(() => h.navigated.at(-1)?.url.endsWith("/status/31"));
  h.emit("diagnostic", { evidence: "http_error", operation: "TweetDetail", field: "status_429" });
  const sync = await h.complete();
  assert.equal(sync.result, "failed");
  assert.deepEqual(h.navigated.slice(-2).map(n => n.url), ["https://x.com/i/status/32", "https://x.com/i/status/31"]);
  assert.equal(h.storage.local.saved["xLastArticle:15"], "32");
  assert.deepEqual(h.messages("page").slice(-2).map(p => p.posts[0].articleText), [undefined, "quoted body"]);
  assert.deepEqual(h.closed, [23]);
});

test("X leaves completed lists queued offline and defers the article lookup", async t => {
  const h = await syncHarness(t);
  h.viewer();
  h.alarms.onAlarm.emit({ name: "orisumi-x" });
  await eventually(() => h.opened.length);
  h.ports[0].close();
  h.emit("folders", { folders: [] });
  for (const [i, list] of ["bookmarks", "likes", "posts", "reposts"].entries()) {
    await eventually(() => h.navigated.length === i + 1);
    h.list(list, list === "likes" ? ["20"] : [], true, { end: true });
  }
  await h.relationships();
  const last = await eventually(() => h.storage.local.saved.xLastSync);
  assert.equal(last.result, "anchor_reached");
  assert.equal(last.lists.length, 6);
  assert.ok(await h.outbox.count() >= 7);
  assert.deepEqual(h.closed, [23]);
});

test("X ignores other tabs, continues after a page timeout and records a stalled scroll", async t => {
  const h = await syncHarness(t);
  h.viewer();
  h.alarms.onAlarm.emit({ name: "orisumi-x" });
  await eventually(() => h.opened.length);
  await eventually(() => h.navigated.length === 1);
  h.emit("folders", { folders: [] });
  h.emit("list_read", { list: "bookmarks", firstPage: true, postIds: ["20"] }, 7);
  h.seen = ["Viewer", "BookmarksV2"];
  await h.timeout(45_000);
  await eventually(() => h.navigated.length === 2);
  h.list("likes", ["7"]);
  await h.timeout(12_000);
  await eventually(() => h.navigated.length === 3);
  h.list("posts", []);
  await eventually(() => h.navigated.length === 4);
  h.list("reposts", []);
  await h.relationships();
  assert.equal((await h.complete()).result, "failed");
  assert.deepEqual(h.messages("diagnostic"), [{ evidence: "sync_failed", operation: "Bookmarks", field: "seen_Viewer_BookmarksV2" }]);
  assert.equal(h.messages("list_read")[0].syncId, undefined);
  assert.deepEqual(h.storage.local.saved["xAnchors:15"], {});
  assert.deepEqual(h.closed, [23]);
});

test("X sync loads saved configuration, recognizes a previous anchor and abandons a changed account", async t => {
  const h = await syncHarness(t);
  h.storage.local.saved.xViewer = { id: "15", handle: "Alice" };
  h.storage.local.saved["xAnchors:15"] = { bookmarks: ["1"] };
  await popup({ type: "x-sync" });
  await eventually(() => h.opened.length);
  await eventually(() => h.navigated.length === 1);
  h.emit("folders", { folders: [] });
  h.list("bookmarks", ["2", "1"]);
  await eventually(() => h.navigated.length === 2);
  h.list("likes", []);
  await eventually(() => h.navigated.length === 3);
  h.list("posts", []);
  await eventually(() => h.navigated.length === 4);
  h.list("reposts", []);
  await h.relationships();
  assert.equal((await h.complete()).result, "anchor_reached");
  await popup({ type: "x-sync" });
  await eventually(() => h.opened.length === 2);
  h.list("bookmarks", ["3"], true, { account: "16", viewer: { id: "16", handle: "Betty" } });
  assert.equal((await h.complete(2)).result, "failed");
  assert.deepEqual(h.storage.local.saved["xAnchors:15"], { bookmarks: ["2", "1"] });
  assert.deepEqual(h.storage.local.saved.xViewer, { id: "16", handle: "Betty" });
  assert.deepEqual(h.closed, [23, 23]);
});

test("the popup reads connection and X sync status, toggles automatic sync and the worker marks dev builds", async t => {
  const h = await syncHarness(t);
  assert.equal(h.action.badge, "DEV");
  h.viewer();
  let status = await eventually(async () => {
    const value = await popup({ type: "status" });
    return value?.x.viewer && value;
  });
  assert.equal(status.instance, "dev_fixture");
  assert.equal(status.connected, true);
  assert.equal(status.x.auto, true);
  assert.deepEqual(status.x.viewer, { id: "15", handle: "Alice" });
  assert.equal(await popup({ type: "x-auto", value: false }), true);
  assert.ok(h.alarms.clear.mock.calls.some(call => call.arguments[0] === "orisumi-x"));
  h.alarms.onAlarm.emit({ name: "orisumi-x" });
  assert.equal((await popup({ type: "status" })).x.auto, false);
  assert.deepEqual(h.opened, []);
  // Pages of the site cannot drive the popup API.
  let answered = false;
  chrome.runtime.onMessage.emit({ type: "x-sync" }, { frameId: 0, origin: "https://x.com", tab: { id: 7 } }, () => { answered = true; });
  await popup({ type: "x-sync" });
  await eventually(() => h.opened.length);
  await eventually(() => h.navigated.length === 1);
  h.emit("folders", { folders: [{ id: "30", name: "读书" }] });
  h.list("bookmarks", ["2"]);
  await eventually(() => h.scrolled.length === 1);
  h.list("bookmarks", [], false);
  await eventually(() => h.navigated.length === 2);
  status = await popup({ type: "status" });
  assert.equal(status.x.running, true);
  assert.deepEqual(status.x.current, { list: "folder", name: "读书", pages: 0, posts: 0, ok: false });
  h.list("folder", ["2"], true, { folderId: "30" });
  await eventually(() => h.scrolled.length === 2);
  h.list("folder", [], false, { folderId: "30" });
  await eventually(() => h.navigated.length === 3);
  h.list("likes", []);
  await eventually(() => h.navigated.length === 4);
  h.list("posts", []);
  await eventually(() => h.navigated.length === 5);
  h.list("reposts", []);
  await h.relationships();
  await h.complete();
  status = await eventually(async () => { const value = await popup({ type: "status" }); return !value.x.running && value; });
  assert.deepEqual(status.x.last.lists.map(item => [item.list, item.name, item.posts, item.ok]),
    [["bookmarks", undefined, 1, true], ["folder", "读书", 1, true], ["likes", undefined, 0, true], ["posts", undefined, 0, true], ["reposts", undefined, 0, true],
     ["following", undefined, 0, true], ["followers", undefined, 0, true]]);
  assert.equal(answered, false);
  assert.equal(h.opened.length, 1);
});

test("automatic X sync is off by default outside production", async t => {
  const h = await harness(t);
  await h.ready();
  const status = await popup({ type: "status" });
  assert.equal(status.x.auto, false);
  assert.ok(!h.alarms.create.mock.calls.some(call => call.arguments[0] === "orisumi-x"));
});

test("X sends repeated schema to the receiver across tabs and worker restarts", async t => {
  const h = await harness(t);
  const port = await h.ready();
  const emit = (tabId, operation, shape = { legacy: {} }) => chrome.runtime.onMessage.emit({
    type: "x", observedAt: 1234, kind: "schema", data: { schema: { operation, variants: [
      { path: "operation", value: operation, shape: { data: {} } },
      { path: "__typename", value: "Tweet", shape },
    ] } },
  }, { frameId: 0, origin: "https://x.com", tab: { id: tabId, incognito: false } });
  emit(1, "First");
  emit(2, "First");
  emit(3, "Another");
  emit(3, "First", { legacy: {}, extra: true });
  chrome.tabs.onRemoved.emit(7, {});
  await eventually(() => deliveries(port).some(m => m.kind === "tab_removed"));
  const reports = port => deliveries(port).filter(m => m.kind === "schema").map(m => m.data.schema.variants);
  assert.deepEqual(reports(port).map(group => group.map(v => v.value)), [["First", "Tweet"], ["First", "Tweet"], ["Another", "Tweet"], ["First", "Tweet"]]);
  assert.equal(reports(port)[3][1].shape.extra, true);
  chrome.runtime.onMessage = event();
  await h.worker();
  const second = await eventually(() => h.ports[1]?.messages.some(m => m.type === "history_poll") && h.ports[1]);
  emit(4, "First");
  emit(4, "Last");
  await eventually(() => reports(second).some(group => group.some(v => v.value === "Last")));
  assert.deepEqual(reports(second).flat().map(v => v.value), ["First", "Tweet", "Last", "Tweet"]);
});

test("the toolbar icon fades while disconnected and gets a dot after a failed X sync until one succeeds", async t => {
  const h = await syncHarness(t);
  await eventually(() => h.action.title === "Orisumi");
  assert.deepEqual(h.action.icon, { filter: "none", dot: false });

  h.viewer();
  h.alarms.onAlarm.emit({ name: "orisumi-x" });
  await eventually(() => h.opened.length);
  await eventually(() => h.navigated.length === 1);
  await h.timeout(45_000);
  await eventually(() => h.navigated.length === 2);
  h.list("likes", []);
  await eventually(() => h.navigated.length === 3);
  h.list("posts", []);
  await eventually(() => h.navigated.length === 4);
  h.list("reposts", []);
  await h.relationships();
  assert.equal((await h.complete()).result, "failed");
  await eventually(() => h.action.title === "Orisumi：有采集需要注意，点开查看");
  assert.deepEqual(h.action.icon, { filter: "none", dot: true });

  h.ports[0].close();
  await eventually(() => h.action.title === "Orisumi：未连接");
  assert.deepEqual(h.action.icon, { filter: "grayscale(1)", dot: false });
  (await eventually(() => h.retries.find(t => t.delay === 1000))).callback();
  await eventually(() => h.action.title === "Orisumi：有采集需要注意，点开查看");

  h.alarms.onAlarm.emit({ name: "orisumi-x" });
  await eventually(() => h.opened.length === 2);
  await eventually(() => h.navigated.length === 7);
  h.emit("folders", { folders: [] });
  h.list("bookmarks", []);
  await eventually(() => h.navigated.length === 8);
  h.list("likes", []);
  await eventually(() => h.navigated.length === 9);
  h.list("posts", []);
  await eventually(() => h.navigated.length === 10);
  h.list("reposts", []);
  await h.relationships();
  await eventually(() => h.action.title === "Orisumi");
  assert.deepEqual(h.action.icon, { filter: "none", dot: false });
  // The icon clears before the final ACK writes activity to the shared chrome mock.
  await eventually(() => deliveries(h.ports[1]).some(m => m.scope === "x" && m.kind === "sync"));
  await eventually(async () => !await h.outbox.first());
});

test("status reports per-channel deliveries, rejections, read failures and open counts to both extension pages", async t => {
  const h = await harness(t);
  h.controls.manifest = { version_name: "dev+receiver" };
  h.controls.openReply = { ok: true, protocol: 3, receiverIdentity: "dev+receiver" };
  const port = await h.ready();
  const ask = (url, sender = {}) => new Promise(resolve =>
    chrome.runtime.onMessage.emit({ type: "status" }, { url, ...sender }, resolve));
  let status = await eventually(async () => {
    const value = await ask("chrome-extension://fixture/status.html#x");
    return value?.activity.channels.bookmarks?.confirmed && value;
  });
  assert.equal(status.extensionIdentity, "dev+test");
  assert.equal(status.receiverIdentity, "dev+receiver");
  assert.deepEqual(status.open, { windows: 1, tabs: 1, downloads: 1, bookmarks: 0 });
  assert.equal(status.bilibili.auto, false);
  assert.equal(status.bilibili.running, false);
  assert.equal(status.activity.channels.tabs.confirmed, 1);
  assert.equal(Object.values(status.activity.channels.tabs.minutes).reduce((a, b) => a + b), 1);
  // The receiver rejects the next tab event.
  h.controls.hold = request => request.type === "delivery" && request.scope === "tabs" && request.kind === "tab_updated";
  chrome.tabs.onUpdated.emit(7, { title: "B" }, tab(7, 1, false, "B"));
  const held = await eventually(() => deliveries(port).find(m => m.kind === "tab_updated"));
  port.reply({ ok: true, rejected: true, sequence: held.sequence });
  status = await eventually(async () => { const value = await ask("chrome-extension://fixture/popup.html");
    return value.activity.channels.tabs.rejected && value; });
  assert.equal(status.activity.channels.tabs.confirmed, 1);
  assert.ok(status.activity.channels.tabs.lastRejectedAt);
  // A rejection within the last hour marks the toolbar icon.
  await eventually(() => h.action.title === "Orisumi：有采集需要注意，点开查看");
  // Web pages and content scripts get no answer.
  let answered = false;
  chrome.runtime.onMessage.emit({ type: "status" }, { url: "https://x.com/home", tab: { id: 7 } }, () => { answered = true; });
  await sleep(20);
  assert.equal(answered, false);
});

const bili = (tabId, documentId, kind, data, version = 5) => chrome.runtime.onMessage.emit({
  type: "bilibili", version, kind, data, observedAt: 12345,
}, { id: chrome.runtime.id, frameId: 0, origin: "https://www.bilibili.com", documentId, tab: { id: tabId, incognito: false } });

test("Bilibili preserves observation time, rejects the old protocol, separates toggles and suppresses sync playback", async t => {
  const h = await syncHarness(t);
  const observation = { operation: "x.web-interface.nav", account: "23", startedAt: 12300 };
  bili(7, "d", "observation", observation, 2);
  bili(7, "d", "observation", { ...observation, operation: "x.web-interface.archive.like.triple",
    actions: [{ action: "triple", media_key: "av:8" }] }, 3);
  bili(7, "d", "observation", { ...observation, operation: "x.relation.modify",
    follows: [{ target: "mid:2", following: true }] }, 4);
  bili(7, "d", "observation", observation);
  const messages = () => deliveries(h.ports[0]).filter(m => m.scope === "bilibili");
  await eventually(() => messages().length);
  assert.deepEqual(messages().map(m => [m.observedAtUtcMs, m.data]), [[12345, observation]]);
  await popup({ type: "bilibili-auto", value: true });
  assert.equal((await popup({ type: "status" })).bilibili.account, "23");
  assert.equal(h.storage.local.saved.xAutoSync, true);
  assert.equal(h.storage.local.saved.bilibiliAutoSync, true);
  await popup({ type: "bilibili-sync" });
  const marker = await eventually(() => deliveries(h.ports[0]).find(m => m.kind === "collector_tab"));
  assert.deepEqual([marker.scope, marker.data], ["tabs", { tabId: 23 }]);
  bili(23, "d", "playback", { phase: "start", play_id: "play1", segment: 1, ended_at: 1000, account: "23" });
  bili(23, "d", "diagnostic", { evidence: "risk_blocked", operation: "navigation" });
  const done = await eventually(() => messages().find(m => m.kind === "sync"));
  assert.deepEqual(Object.keys(done.data).sort(), ["endedAt", "result", "startedAt", "syncId", "trigger"]);
  assert.equal(marker.browserSession, done.browserSession);
  assert.deepEqual([done.data.result, h.closed, h.navigated], ["risk_blocked", [23], [{ id: 23, url: "https://www.bilibili.com/history" }]]);
  assert.deepEqual(await h.outbox.active(), []);
});

test("Bilibili checkpoints survive a worker restart and close once on navigation, removal or replacement", async t => {
  const h = await harness(t);
  const port = await h.ready();
  const emit = (tab, doc, phase, time) => bili(tab, doc, "playback", {
    account: "9", phase, play_id: "play-" + doc, segment: 1, started_at: 1000, ended_at: time, to_ms: time - 1000,
    ...phase === "end" ? { end: "pause" } : {},
  });
  emit(7, "one", "start", 1000);
  emit(8, "two", "start", 1000);
  emit(7, "one", "progress", 16000);
  await eventually(async () => (await h.outbox.active()).length === 2);
  port.close();
  // Replace the suspended worker's listeners as Chrome would.
  chrome.runtime.onMessage = event();
  chrome.webNavigation.onCommitted = event();
  chrome.webNavigation.getFrame = async ({ tabId }) => ({ documentId: tabId === 7 ? "one" : "two" });
  chrome.tabs.onRemoved = event();
  chrome.tabs.onReplaced = event();
  await h.worker();
  const records = () => deliveries(h.ports[1]).filter(m => m.kind === "playback");
  await eventually(() => h.ports[1]?.messages.some(m => m.type === "history_poll"));
  assert.deepEqual(records(), []);
  chrome.webNavigation.onCommitted.emit({ tabId: 7, frameId: 0, documentId: "new" });
  emit(7, "new", "start", 1000);
  // The old document reports its own ending after the navigation committed.
  emit(7, "one", "end", 17000);
  emit(7, "one", "progress", 18000);
  chrome.tabs.onRemoved.emit(8, {});
  await eventually(() => records().length === 1);
  const expire = () => { for (const r of h.retries) if (r.delay === 2000 && !r.cleared) { r.cleared = true; r.callback(); } };
  expire();
  await eventually(() => records().length === 2);
  assert.deepEqual((await h.outbox.active()).map(s => s.documentId), ["new"]);
  chrome.tabs.onReplaced.emit(7, 7);
  expire();
  await eventually(() => records().length === 3);
  assert.deepEqual(records().map(m => [m.data.play_id, m.data.end, m.observedAtUtcMs]),
    [["play-one", "pause", 17000], ["play-two", "lost", 1000], ["play-new", "lost", 1000]]);
  assert.deepEqual(await h.outbox.active(), []);
});

test("Bilibili delivers a previous Chrome session's unfinished segment at its last checkpoint", async t => {
  const h = await harness(t);
  const outbox = await openOutbox();
  const previous = crypto.randomUUID();
  await outbox.playback(previous, 7, "doc", { account: "7", phase: "start", play_id: "old", segment: 1, ended_at: 500 });
  const port = await h.ready();
  const record = await eventually(() => deliveries(port).find(m => m.kind === "playback"));
  assert.notEqual(port.messages[0].browserSession, previous);
  assert.deepEqual([record.browserSession, record.data.end, record.data.ended_at], [previous, "lost", 500]);
});
