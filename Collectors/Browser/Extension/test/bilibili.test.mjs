import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import { createContext, runInContext } from "node:vm";

const script = name => readFile(new URL("../bin/test-extension/bilibili-" + name + ".js", import.meta.url), "utf8");
const [page, bridge] = await Promise.all([script("page"), script("bridge")]);
const api = "https://api.bilibili.com/";
const secret = "sensitiveValue";

function setup(href = "https://www.bilibili.com/video/BV1xx411c7mD") {
  const document = new EventTarget();
  const messages = [], events = [], beacons = [];
  document.addEventListener("orisumi:bilibili", e => events.push(structuredClone(e.detail)));
  class XHR extends EventTarget {
    open(method, url) { this.url = url; }
    send(body) { this.body = body; }
    finish(response, type = "json") {
      this.responseType = type;
      if (type === "text") this.responseText = response;
      else this.response = response;
      this.dispatchEvent(new Event("loadend"));
    }
  }
  const navigator = { sendBeacon(url, body) { beacons.push([url, body]); return true; } };
  const window = { fetch: () => window.pending };
  const context = createContext({ document, window, navigator, location: new URL(href), CustomEvent, XMLHttpRequest: XHR,
    URL, URLSearchParams, FormData, Blob, Request });
  const isolated = createContext({ window: {}, document, TextEncoder, chrome: {
    runtime: { id: "fixture", sendMessage: async message => messages.push(structuredClone(message)) },
  } });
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
  return { messages, events, variants, load, XHR, document, window, navigator, beacons };
}

test("Bilibili normalizes endpoints, filters hosts and emits only key names and JSON types in MAIN", async () => {
  const { events, messages, load, variants } = setup();
  const name = "x.web-interface.wbi.view";
  const body = { code: 987654321, message: secret, data: { title: secret, active: true, missing: null,
    pages: [null, 3, { part: secret, owner: { name: secret } }, { ignored: true }], "invalid/key": secret } };
  const original = Response.json(body);
  await load(api + "x/web-interface/wbi/view?bvid=" + secret, original, JSON.stringify({ token: secret }));
  assert.deepEqual(await original.json(), body);
  assert.deepEqual(variants(), [
    { path: "request", value: name, shape: { bvid: "", token: "" } },
    { path: "endpoint", value: name, shape: { code: 0, message: "", data: {} } },
    { path: "data", value: name, shape: { title: "", active: false, missing: null, pages: [] } },
    { path: "item", value: name + ".pages", shape: { part: "", owner: {} } },
  ]);
  await load("https://api.vc.bilibili.com/feed/12345/BV1xx411c7mD/0123456789abcdef", new Response("binary"));
  assert.deepEqual(variants().at(-1), { path: "endpoint", value: "vc.feed._id._id._id", shape: {} });
  const before = events.length;
  for (const url of [api + "x/$invalid", api + "9invalid", api + "g".repeat(81), "https://evilbilibili.com/a",
    "https://api.bilibili.com.example.test/a", ...["live", "api.live", "pay", "cm", "data", "passport"]
      .map(host => "https://" + host + ".bilibili.com/view")]) await load(url, Response.json(body));
  assert.equal(events.length, before);
  await load(api + "x/keyed", Response.json({ data: { BV1xx411c7mD: { title: secret }, ["0123456789abcdef"]: [{ a: 1 }],
    kept: 1 } }));
  assert.deepEqual(variants().filter(v => v.value.startsWith("x.keyed")).map(v => [v.path, v.shape]),
    [["request", {}], ["endpoint", { data: {} }], ["data", { kept: 0 }]]);
  assert.ok(messages.every(m => m.type === "bilibili" && m.kind === "schema"));
  assert.deepEqual(events, messages.map(({ kind, data }) => ({ kind, data })));
  assert.doesNotMatch(JSON.stringify([events, messages]), /sensitiveValue|987654321|https:|BV1xx411c7mD|0123456789abcdef/);
});

test("Bilibili beacon and XHR project form, JSON and opaque bodies, deduplicating by new keys", () => {
  const { variants, navigator, beacons, XHR, events } = setup();
  const form = new FormData();
  form.append("upload", secret);
  const blob = new Blob([secret]);
  blob.text = () => assert.fail("must not read a Blob");
  const bodies = ["key=" + secret + "&key=" + secret, new URLSearchParams({ token: secret }), form,
    JSON.stringify({ nested: { key: secret } }), blob, secret, JSON.stringify(["&" + secret + "=1"])];
  for (const [index, body] of bodies.entries())
    assert.equal(navigator.sendBeacon(api + "report" + index + "?q=" + secret, body), true);
  assert.deepEqual(beacons.map(([, body]) => body), bodies);
  assert.deepEqual(variants().map(v => [v.path, v.shape]), [
    ["request", { q: "", key: "" }], ["request", { q: "", token: "" }], ["request", { q: "", upload: "" }],
    ["request", { q: "", nested: "" }], ["request", { q: "", _body: "" }], ["request", { q: "" }], ["request", { q: "" }],
  ]);
  const xhr = new XHR();
  for (const body of ["one=1", "one=2", "two=3", "one=4&two=5"]) {
    xhr.open("POST", api + "feed");
    xhr.send(body);
    assert.equal(xhr.body, body);
    xhr.finish({ data: [null, { name: secret }, { ignored: secret }] });
  }
  assert.deepEqual(variants().slice(bodies.length), [
    { path: "request", value: "feed", shape: { one: "" } },
    { path: "endpoint", value: "feed", shape: { data: [] } },
    { path: "data", value: "feed", shape: { name: "" } },
    { path: "request", value: "feed", shape: { two: "" } },
  ]);
  xhr.open("GET", api + "binary");
  xhr.send();
  xhr.finish(new ArrayBuffer(1), "arraybuffer");
  assert.deepEqual(variants().at(-1), { path: "endpoint", value: "binary", shape: {} });
  assert.doesNotMatch(JSON.stringify(events), /sensitiveValue/);
});

test("Bilibili reads the initial state once and up to five direct item arrays", async () => {
  const { variants, window, document, load, events } = setup();
  window.__INITIAL_STATE__ = { title: secret, videoData: { aid: 987654321, title: secret } };
  document.dispatchEvent(new Event("DOMContentLoaded"));
  assert.deepEqual(variants(), [
    { path: "initial_state", value: "www.video", shape: { title: "", videoData: {} } },
    { path: "initial_state", value: "www.video.videoData", shape: { aid: 0, title: "" } },
  ]);
  const data = Object.fromEntries(Array.from({ length: 6 }, (_, i) => ["list" + i, [{ name: secret }]]));
  await load(api + "view", Response.json({ data }));
  assert.deepEqual(variants().filter(v => v.path === "item").map(v => v.value),
    ["view.list0", "view.list1", "view.list2", "view.list3", "view.list4"]);
  assert.doesNotMatch(JSON.stringify(events), /sensitiveValue|987654321/);
  const space = setup("https://space.bilibili.com/123456");
  space.window.__INITIAL_STATE__ = { user: secret };
  space.document.dispatchEvent(new Event("DOMContentLoaded"));
  assert.equal(space.variants()[0].value, "space");
});

test("Bilibili bridge reprojects forged events and excludes invalid paths and oversized signals", () => {
  const { document, messages } = setup();
  const emit = (kind, data) => document.dispatchEvent(new CustomEvent("orisumi:bilibili", { detail: { kind, data } }));
  const send = (path, shape) => emit("schema", { schema: { variants: [{ path, value: "view", shape, extra: secret }] } });
  emit("action", { body: secret });
  emit("diagnostic", { evidence: "schema_broken", reason: secret });
  send("operation", {});
  send("item", Object.fromEntries(Array.from({ length: 6000 }, (_, i) => ["field" + i, secret])));
  send("data", { title: secret, nested: { body: secret }, "invalid/key": secret });
  assert.deepEqual(messages, [{ type: "bilibili", kind: "schema", data: {
    schema: { variants: [{ path: "data", value: "view", shape: { title: "", nested: {} } }] },
  } }]);
});

test("Bilibili hook errors never prevent requests and report only a fixed diagnostic", async () => {
  const { load, window, messages, navigator, beacons } = setup();
  Object.defineProperty(window, "__INITIAL_STATE__", { get() { throw new Error(secret); } });
  await load(api + "view", Response.json({}));
  assert.equal(navigator.sendBeacon(api + "view", secret), true);
  assert.equal(beacons.length, 1);
  assert.deepEqual(messages.filter(m => m.kind === "diagnostic"), [
    { type: "bilibili", kind: "diagnostic", data: { evidence: "schema_broken", reason: "hook" } },
  ]);
});
