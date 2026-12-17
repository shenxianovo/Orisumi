/// <reference lib="dom" />
/// <reference lib="dom.iterable" />

(() => {
  const installed = Symbol.for("orisumi.bilibili.observer");
  if (Reflect.has(window, installed)) return;
  Reflect.set(window, installed, true);

  type Row = Record<string, unknown>;
  type Variant = { path: string; value: string; shape: Row };
  const isObject = (v: unknown): v is Row => !!v && typeof v === "object" && !Array.isArray(v);
  const isName = (v: string) => /^[A-Za-z_][A-Za-z0-9_.-]{0,79}$/.test(v);
  const isId = (part: string) => /^(?:\d+|[a-f\d]{16,}|BV[a-z\d]{10,})$/i.test(part);
  const suffix = ".bilibili.com";
  const skip = new Set(["data", "cm", "passport", "pay", "api.live", "live"]);
  const dispatch = (kind: string, data: Row) =>
    document.dispatchEvent(new CustomEvent("orisumi:bilibili", { detail: { kind, data } }));
  let reported = false;
  function hookError() {
    if (reported) return;
    reported = true;
    try { dispatch("diagnostic", { evidence: "schema_broken", reason: "hook" }); }
    catch { /* The page's event dispatch itself may have failed. */ }
  }

  // Only placeholders and the union of known keys survive each observation.
  // Objects keyed by video, user or hash IDs would leak those IDs as key names: drop such keys.
  const seen = new Map<string, Set<string>>();
  function record(variants: Variant[], path: string, value: string, row: Row) {
    if (!isName(value)) return;
    const id = path + ":" + value;
    const keys = seen.get(id) ?? new Set<string>();
    const before = keys.size;
    const shape: Row = Object.create(null);
    let count = 0;
    for (const [key, v] of Object.entries(row)) {
      if (!isName(key) || isId(key) || ++count > 200) continue;
      keys.add(key);
      shape[key] = v === null ? null : Array.isArray(v) ? [] :
        typeof v === "object" ? {} : typeof v === "string" ? "" : typeof v === "boolean" ? false : 0;
    }
    if (seen.has(id) && keys.size === before) return;
    seen.set(id, keys);
    variants.push({ path, value, shape });
  }

  function emit(variants: Variant[]) {
    if (variants.length) dispatch("schema", { schema: { variants } });
  }

  let readState = false;
  function initialState() {
    if (readState) return;
    try {
      const state = Reflect.get(window, "__INITIAL_STATE__");
      if (!isObject(state)) return;
      readState = true;
      const host = location.hostname.slice(0, -suffix.length);
      const first = location.pathname.split("/")[1];
      const name = first && !isId(first) ? host + "." + first : host;
      const variants: Variant[] = [];
      record(variants, "initial_state", name, state);
      if (isObject(state.videoData)) record(variants, "initial_state", name + ".videoData", state.videoData);
      emit(variants);
    } catch { hookError(); }
  }
  document.addEventListener("DOMContentLoaded", initialState, { once: true });
  initialState();

  function parameters(url: URL, body: unknown) {
    const keys: Row = Object.create(null);
    const add = (key: string) => { if (isName(key)) keys[key] = ""; };
    for (const key of url.searchParams.keys()) add(key);
    if (body instanceof URLSearchParams || body instanceof FormData) {
      for (const key of body.keys()) add(key);
    } else if (typeof body === "string") {
      const first = body.trimStart()[0];
      if (first === "{") {
        try { Object.keys(JSON.parse(body)).forEach(add); }
        catch { /* An unparseable payload has no known fields. */ }
      } else if (first !== "[" && first !== '"') {
        // Do not interpret strings embedded in JSON or bare values as form keys.
        const pairs = body.split("&");
        if (pairs.every(pair => !pair || pair.includes("=")))
          for (const key of new URLSearchParams(body).keys()) add(key);
      }
    } else if (body != null) {
      // Blob, binary payload or Request stream: never read its contents.
      add("_body");
    }
    return keys;
  }

  function request(target: string, body: unknown) {
    const url = new URL(target, document.baseURI ?? location.href);
    if (!url.hostname.endsWith(suffix)) return;
    const host = url.hostname.slice(0, -suffix.length);
    if (skip.has(host)) return;
    const prefix = host === "api" ? "" : host.replace(/^api\./, "") + ".";
    const path = url.pathname.slice(1).split("/").map(part => isId(part) ? "_id" : part).join(".");
    const name = prefix + path;
    if (!isName(name)) return;
    const variants: Variant[] = [];
    record(variants, "request", name, parameters(url, body));
    emit(variants);
    initialState();
    return name;
  }

  function response(name: string, raw: unknown) {
    if (typeof raw === "string") {
      try { raw = JSON.parse(raw); }
      catch { raw = null; }
    }
    const root = isObject(raw) ? raw : {};
    const variants: Variant[] = [];
    record(variants, "endpoint", name, root);
    const data = Array.isArray(root.data) ? root.data.find(isObject) : root.data;
    if (isObject(data)) {
      record(variants, "data", name, data);
      let count = 0;
      for (const [key, items] of Object.entries(data)) {
        if (!Array.isArray(items) || !isName(key) || isId(key) || !isName(name + "." + key)) continue;
        const item = items.find(isObject);
        if (!item) continue;
        record(variants, "item", name + "." + key, item);
        if (++count === 5) break;
      }
    }
    emit(variants);
  }

  const fetch = window.fetch;
  window.fetch = function(input, init) {
    const pending = fetch.call(this, input, init);
    try {
      const name = input instanceof Request ? request(input.url, init?.body ?? input.body) : request(String(input), init?.body);
      if (name) void pending.then(async result => {
        const binary = /protobuf|octet-stream/i.test(result.headers.get("content-type") ?? "");
        response(name, binary ? null : await result.clone().text());
      }, () => response(name, null)).catch(hookError);
    } catch { hookError(); }
    return pending;
  };

  const { open, send } = XMLHttpRequest.prototype;
  const urls = new WeakMap<XMLHttpRequest, string>();
  XMLHttpRequest.prototype.open = function(this: XMLHttpRequest, ...args: Parameters<typeof open>) {
    Reflect.apply(open, this, args);
    try { urls.set(this, String(args[1])); }
    catch { hookError(); }
  } as typeof open;
  XMLHttpRequest.prototype.send = function(body) {
    try {
      const url = urls.get(this);
      const name = url && request(url, body);
      if (name) this.addEventListener("loadend", () => {
        try {
          const raw = this.responseType === "json" ? this.response :
            !this.responseType || this.responseType === "text" ? this.responseText : null;
          response(name, raw);
        } catch { hookError(); }
      }, { once: true });
    } catch { hookError(); }
    return Reflect.apply(send, this, [body]);
  };

  const beacon = navigator.sendBeacon;
  navigator.sendBeacon = function(url, body) {
    const result = beacon.call(this, url, body);
    try { request(String(url), body); }
    catch { hookError(); }
    return result;
  };
})();
