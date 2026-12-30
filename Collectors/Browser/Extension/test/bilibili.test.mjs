import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import { createContext, runInContext } from "node:vm";

const script = name => readFile(new URL("../bin/test-extension/bilibili-" + name + ".js", import.meta.url), "utf8");
const [page, bridge] = await Promise.all([script("page"), script("bridge")]);
const api = "https://api.bilibili.com/";
const secret = "sensitiveValue";
const event = "orisumi:bilibili:v5";
const like = "x/web-interface/archive/like";
const nav = "x/web-interface/nav";
const ok = data => ({ code: 0, data });
const logged = (mid = 15) => ok({ isLogin: true, mid, uname: "A", wbi_img: { img_url: secret } });

function setup(status = 200, url = "https://www.bilibili.com/ja/video/BV1xx411c7mD", beforeInstall) {
  const document = new EventTarget(), window = new EventTarget(), video = new EventTarget();
  const messages = [], events = [], beacons = [], timers = new Map();
  let now = 1000, serial = 0;
  const tick = ms => {
    now += ms;
    for (const [key, timer] of timers) if (timer.at <= now) {
      timers.delete(key);
      timer.fn();
    }
  };
  Object.assign(video, { currentTime: 0, duration: 60, readyState: 4, paused: true, playbackRate: 1.25, muted: false });
  Object.assign(document, { querySelector: () => video, visibilityState: "visible", readyState: "loading" });
  window.setTimeout = (fn, delay) => { timers.set(++serial, { at: now + delay, fn }); return serial; };
  window.clearTimeout = key => timers.delete(key);
  document.addEventListener(event, e => events.push(structuredClone(e.detail)));
  class XHR extends EventTarget {
    open(method, url) { this.url = url; }
    send(body) { this.body = body; }
    finish(response, type = "json", status = 200) {
      this.status = status;
      this.responseType = type;
      if (type === "text") this.responseText = response;
      else this.response = response;
      this.dispatchEvent(new Event("loadend"));
    }
  }
  function xhr(path, body) {
    const x = new XHR();
    x.open("POST", api + path);
    x.send(body);
    return x;
  }
  const navigator = { sendBeacon(url, body) { beacons.push([url, body]); return true; } };
  window.fetch = () => window.pending;
  window[Symbol.for("orisumi.bilibili.observer")] = true;
  const context = createContext({ document, window, navigator, location: new URL(url),
    CustomEvent, XMLHttpRequest: XHR, URL, URLSearchParams, FormData, Blob, Request, Promise, crypto,
    MutationObserver: class { observe() {} }, Date: { now: () => now },
    performance: { getEntriesByType: () => [{ responseStatus: status }] } });
  const isolated = createContext({ window: {}, document, Event, TextEncoder, chrome: {
    runtime: { id: "fixture", sendMessage: async message => messages.push(structuredClone(message)) },
  } });
  beforeInstall?.(context, isolated);
  for (let i = 0; i < 2; i++) {
    runInContext(bridge, isolated);
    runInContext(page, context);
  }
  async function load(url, response, body) {
    window.pending = Promise.resolve(response);
    const result = window.fetch(url, { body });
    assert.equal(result, window.pending);
    await result;
    await new Promise(resolve => setImmediate(resolve));
  }
  const variants = () => messages.flatMap(m => m.data.schema?.variants ?? []);
  return { messages, events, variants, load, xhr, location: context.location, document, window, navigator, beacons, video, tick };
}

test("v5 installs beside v4 and delivers follows with present", () => {
  const old = "orisumi:bilibili:v4";
  function follow(document) {
    document.dispatchEvent(new CustomEvent(old, { detail: { kind: "observation", observedAt: 1000,
      data: { operation: "x.relation.modify", account: "15", startedAt: 1000, follows: [{ target: "mid:8", following: true }] } } }));
  }
  const { document, xhr, messages } = setup(200, undefined, (main, isolated) => {
    main.window[Symbol.for(old + ":page")] = true;
    isolated.window[Symbol.for(old + ":bridge")] = true;
    main.document.addEventListener(old, e => isolated.chrome.runtime.sendMessage({ type: "bilibili", version: 4, ...e.detail }));
    follow(main.document);
  });
  xhr(nav).finish(logged());
  follow(document);
  xhr("x/relation/modify", "act=1&fid=8").finish(ok(null));
  assert.equal(messages.filter(m => m.version === 4).length, 2);
  assert.deepEqual(messages.filter(m => m.version === 5).flatMap(m => m.data.follows ?? []), [{ target: "mid:8", present: true }]);
});

test("Bilibili reports only the successful parts of a triple", () => {
  const { xhr, messages } = setup();
  xhr(nav).finish(logged());
  for (const coin of [true, false])
    xhr(like + "/triple", "aid=8").finish(ok({ like: true, coin, fav: true, multiply: 2 }));
  assert.deepEqual(messages.flatMap(m => m.data.actions ?? []).map(a => a.action),
    ["like", "coin", "favorite", "like", "favorite"]);
  assert.ok(messages.every(m => m.kind === "observation"));
});

test("Unknown endpoints keep parameter names first, normalize IDs and expose no values", async () => {
  const { events, messages, load, variants } = setup();
  const body = { code: 987654321, message: secret, data: { title: secret, active: true, missing: null,
    pages: [{ part: secret }], "invalid/key": secret, BV1xx411c7mD: secret, "0123456789abcdef": secret } };
  const original = Response.json(body);
  await load(api + "x/web-interface/wbi/view?bvid=" + secret, original, JSON.stringify({ token: secret }));
  assert.deepEqual(await original.json(), body);
  assert.deepEqual(variants(), [{ path: "endpoint", value: "x.web-interface.wbi.view", shape: {
    "request.bvid": "", "request.token": "", code: 0, message: "", data: {}, "data.title": "", "data.active": false,
    "data.missing": null, "data.pages": [] } }]);
  assert.equal(Object.keys(variants()[0].shape)[0], "request.bvid");
  await load("https://api.vc.bilibili.com/feed/12345/BV1xx411c7mD/0123456789abcdef", new Response("binary"));
  assert.deepEqual(variants().at(-1), { path: "endpoint", value: "vc.feed._id._id._id", shape: {} });
  for (const url of [api + "x/$invalid", api + "9invalid", api + "g".repeat(81), "https://evilbilibili.com/a",
    api + "x/web-interface/archive/related", api + "x/v2/dm/web/view", api + "x/vip/order",
    "https://api.bilibili.com.example.test/a", ...["live", "api.live", "pay", "cm", "data", "passport"]
      .map(host => "https://" + host + ".bilibili.com/view")]) await load(url, Response.json(body));
  assert.equal(events.length, 2);
  assert.ok(messages.every(m => m.type === "bilibili" && m.version === 5 && m.kind === "schema"));
  assert.doesNotMatch(JSON.stringify([events, messages]), /sensitiveValue|987654321|https:|BV1xx411c7mD|0123456789abcdef/);
});

test("Beacon, XHR and fetch support form and JSON bodies, ignore binary player responses", async () => {
  const { variants, navigator, beacons, xhr, events, messages, load } = setup();
  const blob = new Blob([secret]);
  blob.text = () => assert.fail("must not read undeclared Blob");
  assert.equal(navigator.sendBeacon(api + "report?q=" + secret, blob), true);
  assert.equal(beacons[0][1], blob);
  assert.deepEqual(variants()[0].shape, { "request.q": "", "request._body": "" });
  for (const body of ["one=1", "one=2", "two=3", "one=4&two=5"])
    xhr("feed", body).finish({ data: [null, { name: secret }] });
  assert.equal(variants().length, 3);
  xhr(nav).finish(logged());
  const form = new FormData();
  form.append("aid", "45"); form.append("like", "1"); form.append("csrf", secret);
  for (const body of [form, new URLSearchParams(form), JSON.stringify({ aid: 45, like: 1 }), "aid=45&like=1"])
    xhr(like, body).finish(JSON.stringify(ok(null)), "text");
  const request = new Request(api + like, { method: "POST", body: "aid=45&like=2" });
  await load(request, Response.json(ok(null)));
  assert.equal(await request.text(), "aid=45&like=2");
  const binary = new Response(secret, { headers: { "content-type": "application/octet-stream" } });
  binary.clone = () => assert.fail("must not read binary responses");
  await load(api + "x/player/wbi/v2?aid=45&cid=81", binary);
  xhr("x/player/wbi/playurl?aid=45&cid=81").finish(new ArrayBuffer(5), "arraybuffer");
  navigator.sendBeacon(api + "x/click-interface/web/heartbeat", "aid=45&cid=81");
  assert.deepEqual(messages.flatMap(m => m.data.actions ?? []).map(a => a.action), ["like", "like", "like", "like", "unlike"]);
  assert.ok(!messages.some(m => m.kind === "diagnostic"));
  assert.doesNotMatch(JSON.stringify(events), /sensitiveValue/);
});

test("Late nav preserves observation time, account changes invalidate pending requests and stale nav", () => {
  const { xhr, messages, tick, events } = setup();
  const req = xhr(like, "aid=8&like=1");
  tick(100);
  req.finish(ok(null));
  assert.equal(messages.length, 0);
  tick(3000);
  xhr(nav).finish(logged());
  const likeMessage = messages.at(-1);
  assert.deepEqual([likeMessage.data.account, likeMessage.data.startedAt, likeMessage.observedAt], ["15", 1000, 1100]);
  const stale = xhr(nav), oldLike = xhr(like, "aid=8&like=2");
  xhr(nav).finish(logged(17));
  stale.finish(logged());
  oldLike.finish(ok(null));
  assert.equal(messages.at(-1).data.evidence, "account_mismatch");
  xhr(like, "aid=8&like=2").finish(ok(null));
  assert.equal(messages.at(-1).data.account, "17");
  xhr(nav).finish({ code: -101, data: { isLogin: false } });
  const before = events.length;
  xhr(like, "aid=9&like=2").finish(ok(null));
  tick(6000);
  assert.equal(events.length, before);
  const other = setup();
  other.xhr(like, "aid=8&like=2").finish(ok(null));
  other.tick(5000);
  other.xhr(nav).finish(logged());
  assert.deepEqual(other.messages.map(m => m.data.evidence), ["account_unresolved", undefined]);
});

test("A response delivers facts and shapes together, ignores foreign lists, and rejects missing or unsafe identifiers", () => {
  const { xhr, messages, events } = setup();
  xhr(nav).finish(logged());
  xhr("x/space/like/video?vmid=2").finish(ok([{ aid: 1, title: secret }]));
  assert.equal(messages.length, 1);
  xhr("x/web-interface/history/cursor").finish(ok({ list: [{ title: "A", history: { business: "archive", oid: 8 },
    view_at: 12, extra: secret }] }));
  assert.equal(messages.length, 2);
  assert.deepEqual(messages[1].data.schema.variants.map(v => v.path), ["endpoint", "data", "item"]);
  assert.equal(messages[1].data.history[0].viewed_at, 12000);
  xhr("x/v3/fav/resource/deal", "type=2&rid=45&add_media_ids=6,7&del_media_ids=8").finish(ok(null));
  assert.equal(messages.at(-1).data.actions.length, 3);
  xhr(like, "aid=8&like=1").finish({ code: 65006 });
  assert.deepEqual(messages.at(-1).data.codes, [65006]);
  xhr(like, "aid=8&like=3").finish(ok(null));
  xhr(like, "like=2").finish(ok(null));
  xhr("x/v2/reply/del", JSON.stringify({ oid: 8, type: 1, rpid: 123456789012345678 })).finish(ok(null));
  assert.deepEqual(messages.slice(-4).map(m => m.data.evidence), ["action_failed", "schema_broken", "schema_broken", "schema_broken"]);
  assert.equal(messages.flatMap(m => m.data.actions ?? []).length, 3);
  assert.doesNotMatch(JSON.stringify(events), /sensitiveValue/);
});

test("Risk preempts account and schema processing including main navigation failures", () => {
  const { xhr, document, messages } = setup(412);
  document.dispatchEvent(new Event("DOMContentLoaded"));
  xhr(like).finish(null, "text", 429);
  xhr(like).finish({ code: -352 });
  xhr(like).finish(ok({ v_voucher: secret }));
  assert.deepEqual(messages.map(m => m.data.evidence), Array(4).fill("risk_blocked"));
  assert.doesNotMatch(JSON.stringify(messages), /sensitiveValue/);
});

test("Only playback exposes initial metadata, not recommendations or credentials", () => {
  const { window, document, video, messages, events, xhr } = setup();
  window.__INITIAL_STATE__ = { videoData: { aid: 8, bvid: "BV1xx411c7mD", cid: 9, title: "Title",
    pages: [{ cid: 9, page: 1, part: "Clip", duration: 60 }] }, related: [{ title: secret }] };
  document.dispatchEvent(new Event("DOMContentLoaded"));
  assert.deepEqual(messages, []);
  xhr(nav).finish(logged());
  xhr("x/click-interface/click/web/h5", "aid=8&cid=9&part=1").finish(ok(null));
  video.paused = false;
  video.dispatchEvent(new Event("playing"));
  const start = messages.at(-1).data;
  assert.deepEqual([start.phase, start.media_key, start.rate, start.account, start.media[0].title], ["start", "av:8", 1.25, "15", "Title"]);
  xhr(nav).finish(logged(27));
  const end = messages.at(-2).data;
  assert.deepEqual([end.end, end.account], ["leave", "15"]);
  assert.doesNotMatch(JSON.stringify(events), /sensitiveValue/);
});

test("Bridge reprojects forged signals, excludes old protocol and rejects invalid or oversized attachments", () => {
  const { document, messages } = setup();
  const emit = (kind, data, name = event) => document.dispatchEvent(new CustomEvent(name, { detail: { kind, data, observedAt: 1000 } }));
  const send = (path, shape) => emit("schema", { schema: { variants: [{ path, value: "view", shape, extra: secret }] } });
  emit("schema", { schema: { variants: [] } }, "orisumi:bilibili");
  emit("schema", { schema: { variants: [] } }, "orisumi:bilibili:v2");
  emit("action", { body: secret });
  emit("collector_tab", { tabId: 23 });
  emit("sync", { syncId: crypto.randomUUID(), trigger: "alarm", startedAt: 100, endedAt: 101, result: "empty" });
  emit("diagnostic", { evidence: "schema_broken", reason: secret });
  send("request", {});
  send("item", Object.fromEntries(Array.from({ length: 6000 }, (_, i) => ["field" + i, secret])));
  send("data", { title: secret, nested: { body: secret }, "invalid/key": secret });
  assert.deepEqual(messages.map(m => m.data), [{ schema: { variants: [{ path: "data", value: "view", shape: { title: "", nested: {} } }] } }]);
  emit("observation", { operation: "fixture", account: "1", startedAt: 1, body: secret, users: [{ mid: "9", token: secret }] });
  assert.deepEqual(messages.at(-1).data.users, [{ mid: "9" }]);
  assert.doesNotMatch(JSON.stringify(messages), /sensitiveValue/);
});

test("Hook errors never prevent requests and report only a fixed diagnostic", async () => {
  const { load, window, messages, navigator, beacons } = setup();
  Object.defineProperty(window, "__INITIAL_STATE__", { get() { throw new Error(secret); } });
  await load(api + "view", Response.json({}));
  assert.equal(navigator.sendBeacon(api + "view", secret), true);
  assert.equal(beacons.length, 1);
  assert.deepEqual(messages.filter(m => m.kind === "diagnostic").map(m => m.data), [
    { evidence: "schema_broken", operation: "hook", reason: "hook" },
  ]);
});

test("Foreign space responses cannot consume drift signals or surface another account's failed request", () => {
  const { messages, xhr } = setup();
  xhr(nav).finish(logged());
  const likes = mid => xhr("x/space/like/video?vmid=" + mid);
  likes(66).finish(ok([{ aid: 7, future_key: 1 }]));
  likes(66).finish({ code: -403, data: null });
  likes(15).finish(ok([{ aid: 7, future_key: 1 }]));
  assert.equal(messages.length, 2);
  assert.ok(messages[1].data.schema.variants.some(v => v.path === "item" && "future_key" in v.shape));
});

test("Risk signals stop processing even if the request body has not finished reading", () => {
  const { xhr, messages } = setup();
  const body = new Blob(["aid=7"]);
  body.text = () => new Promise(() => {});
  xhr(like, body).finish(null, "text", 412);
  xhr(like, body).finish({ code: -352 });
  assert.deepEqual(messages.map(m => m.data.evidence), ["risk_blocked", "risk_blocked"]);
});

test("Bilibili player parameter checks follow the initiating page and preserve risk and shape signals", async () => {
  const search = "https://search.bilibili.com/all?keyword=test";
  const watch = "https://www.bilibili.com/zh-Hans/video/av11";
  const playurl = "x/player/wbi/playurl";
  for (const url of [search, "https://www.bilibili.com/"]) {
    const { xhr, messages, variants, location } = setup(200, url);
    for (const path of [playurl, playurl + "?cid=0", "x/player/wbi/v2", "x/click-interface/web/heartbeat",
      "x/click-interface/click/web/h5"]) xhr(path).finish(ok(null));
    xhr(playurl).finish(null, "text", 412);
    xhr(playurl).finish({ code: -352 });
    const delayed = xhr(playurl, new Blob(["cid=0"]));
    location.href = watch;
    delayed.finish(ok(null));
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(variants().filter(v => v.path === "endpoint").length, 4);
    assert.deepEqual(messages.filter(m => m.kind === "diagnostic").map(m => m.data.evidence), ["risk_blocked", "risk_blocked"]);
  }
  const { xhr, messages, location } = setup(200, watch);
  xhr(playurl + "?aid=11").finish(ok(null));
  xhr(playurl + "?cid=81").finish(ok(null));
  xhr("x/click-interface/click/web/h5?aid=11&cid=81").finish(ok(null));
  const delayed = xhr(playurl, new Blob(["cid=0"]));
  location.href = search;
  delayed.finish(ok(null));
  await new Promise(resolve => setImmediate(resolve));
  assert.deepEqual(messages.filter(m => m.data.evidence === "schema_broken").map(m => m.data.field), ["cid", "aid", "part", "cid"]);
});

test("The bridge preserves a BV and forwards late metadata without emitting premature drift", () => {
  const { xhr, document, video, messages, window, tick } = setup();
  xhr(nav).finish(logged());
  video.paused = false;
  video.dispatchEvent(new Event("playing"));
  tick(5001);
  const first = messages.at(-1).data;
  assert.equal(first.bvid, "BV1xx411c7mD");
  assert.equal(first.candidates.route.bvid, first.bvid);
  assert.equal(messages.some(m => m.data.reason === "identity_unresolved"), false);
  window.__INITIAL_STATE__ = { videoData: { aid: 8, bvid: first.bvid, cid: 9, title: "Late",
    pages: [{ cid: 9, page: 1, part: "Clip", duration: 60 }] } };
  document.dispatchEvent(new Event("DOMContentLoaded"));
  const late = messages.at(-1).data;
  assert.deepEqual([late.phase, late.play_id, late.media[0].title, late.cid], ["identity", first.play_id, "Late", "9"]);
});

test("One late View completes five held ends and a live segment through the bridge and outbox", async () => {
  const { IDBFactory } = await import("fake-indexeddb");
  const { openOutbox } = await import("../bin/test-extension/outbox.js");
  globalThis.indexedDB = new IDBFactory();
  const box = await openOutbox();
  const { messages, video, window, xhr, tick } = setup();
  xhr(nav).finish(logged());
  const fire = (name, fields) => {
    Object.assign(video, fields);
    video.dispatchEvent(new Event(name));
  };
  async function drain() {
    for (const message of messages.splice(0)) {
      assert.notEqual(message.kind, "diagnostic");
      if (message.kind === "playback") await box.playback("session", 5, "doc", message.data);
    }
  }
  fire("playing", { paused: false });
  tick(5001);
  for (const currentTime of [6, 12, 18, 24]) {
    tick(1000);
    fire("pause", { currentTime, paused: true });
    fire("playing", { paused: false });
  }
  fire("timeupdate", { currentTime: 30 });
  fire("seeking", { currentTime: 26, seeking: true });
  fire("seeked", { seeking: false });
  await drain();
  assert.equal(await box.count(), 0);
  xhr("x/web-interface/wbi/view/detail").finish(ok({ View: {
    aid: 8, bvid: "BV1xx411c7mD", title: "Late", pages: [{ cid: 9, page: 1, duration: 60 }] } }));
  await drain();
  assert.equal(await box.count(), 5);
  video.currentTime = 51;
  window.dispatchEvent(new Event("pagehide"));
  await drain();
  const rows = [];
  for (let row; (row = await box.first()); await box.remove(row.sequence)) rows.push(row.data);
  assert.deepEqual(rows.map(r => [r.end, r.from_ms, r.to_ms]), [
    ["pause", 0, 6000], ["pause", 6000, 12000], ["pause", 12000, 18000], ["pause", 18000, 24000],
    ["seek", 24000, 30000], ["leave", 26000, 51000],
  ]);
  assert.equal(new Set(rows.map(r => r.play_id)).size, 1);
  assert.ok(rows.every(r => r.bvid === "BV1xx411c7mD" && r.media_key === "av:8" && r.cid === "9" && r.page === 1 &&
    !r.identity_issue && !r.candidates));
});
