/// <reference lib="dom" />
/// <reference lib="dom.iterable" />

declare const bilibiliEndpoints: [string, boolean][];
(() => {
  const installed = Symbol.for(BiliProtocol.Channel + ":page");
  if (Reflect.has(window, installed)) return;
  Reflect.set(window, installed, true);

  const endpoints = new Map(bilibiliEndpoints);
  const ignored = bilibiliEndpoints.filter(([name, ignore]) => ignore && name.endsWith("*")).map(([name]) => name.slice(0, -1));
  const isObject = (v: unknown): v is BiliRow => !!v && typeof v === "object" && !Array.isArray(v);
  const isName = (v: string) => /^[A-Za-z_][A-Za-z0-9_.-]{0,79}$/.test(v);
  const isId = (part: string) => /^(?:\d+|[a-f\d]{16,}|BV[a-z\d]{10,})$/i.test(part);
  const suffix = ".bilibili.com";
  const skip = new Set(["data", "cm", "passport", "pay", "api.live", "live"]);
  const dispatch = (kind: string, data: BiliRow, observedAt = Date.now()) =>
    document.dispatchEvent(new CustomEvent(BiliProtocol.Channel, { detail: { kind, data, observedAt } }));
  let reported = false;
  function hookError() {
    if (reported) return;
    reported = true;
    try { dispatch("diagnostic", { evidence: "schema_broken", operation: "hook", reason: "hook" }); }
    catch { /* The page's event dispatch itself may have failed. */ }
  }

  let intercepted = false;
  let silence: number | undefined;
  function foreground() {
    window.clearTimeout(silence);
    if (document.visibilityState === "visible" && !intercepted) silence = window.setTimeout(() => {
      if (!intercepted) dispatch("diagnostic", { evidence: "hook_silent", operation: "hook" });
    }, 30_000);
  }
  document.addEventListener("visibilitychange", foreground);
  foreground();
  function navigation() {
    const entry = performance.getEntriesByType("navigation")[0] as PerformanceNavigationTiming | undefined;
    const status = entry?.responseStatus;
    if (status === 412 || status === 429)
      dispatch("diagnostic", { evidence: "risk_blocked", operation: "navigation", field: "status_" + status });
  }
  if (document.readyState === "loading") document.addEventListener("DOMContentLoaded", navigation, { once: true });
  else navigation();

  // Undefined means no nav response yet. A confirmed logout discards pending facts silently.
  let account: string | null | undefined;
  let generation = 0, requestNo = 0, latestNav = 0;
  const waiting = new Set<() => void>();
  function withAccount(operation: string, observedAt: number, read: (id: string) => void) {
    if (account === null) return;
    if (account) return read(account);
    const expire = () => {
      waiting.delete(flush);
      dispatch("diagnostic", { evidence: "account_unresolved", operation }, observedAt);
    };
    const flush = () => {
      window.clearTimeout(timer);
      waiting.delete(flush);
      if (!account) return;
      if (Date.now() - observedAt > 5000) expire();
      else read(account);
    };
    const timer = window.setTimeout(expire, Math.max(0, 5000 - (Date.now() - observedAt)));
    waiting.add(flush);
  }

  const player = bilibiliPlayer((row: BiliRow) => {
    withAccount("playback", row.ended_at, id => {
      // Carry metadata in the saved start so even a lost segment has its context.
      if (row.phase === "start" || row.phase === "identity") facts.attach(row, row.media_key);
      dispatch("playback", { ...row, account: id }, row.ended_at);
    });
  }, reason => withAccount("playback", Date.now(), () =>
    dispatch("diagnostic", { evidence: "schema_broken", reason, operation: "playback" })));
  const facts = bilibiliFacts(player);
  let readState = false;
  function initialState() {
    if (readState) return;
    try {
      const state = Reflect.get(window, "__INITIAL_STATE__");
      if (!isObject(state) || !isObject(state.videoData)) return;
      readState = true;
      const v = state.videoData;
      if (v.aid ?? state.aid) facts.detail({ ...v, aid: v.aid ?? state.aid, bvid: v.bvid ?? state.bvid,
        cid: state.cid ?? v.cid, p: state.p ?? v.p }, state.tags, true);
    } catch { hookError(); }
  }
  document.addEventListener("DOMContentLoaded", initialState, { once: true });
  initialState();

  function parameters(url: URL, body: unknown, captured: boolean) {
    const p: BiliParams = Object.create(null);
    const add = (key: string, v: unknown) => {
      if (!isName(key) || isId(key)) return;
      if (!captured) p[key] = "";
      else if (typeof v === "string" || Number.isSafeInteger(v)) p[key] = String(v);
    };
    url.searchParams.forEach((v, k) => add(k, v));
    if (body instanceof URLSearchParams || body instanceof FormData) {
      for (const [k, v] of body) add(k, v);
    } else if (typeof body === "string") {
      const first = body.trimStart()[0];
      if (first === "{") {
        try {
          const parsed = JSON.parse(body);
          if (isObject(parsed)) for (const key of Object.keys(parsed)) add(key, captured ? parsed[key] : "");
        } catch { /* Only declared parameters may enter facts. */ }
      } else if (first !== "[" && first !== '"' && body.split("&").every(pair => !pair || pair.includes("="))) {
        new URLSearchParams(body).forEach((v, k) => add(k, v));
      }
    } else if (body != null) add("_body", "");
    return p;
  }

  const seen = new Map<string, Set<string>>();
  function inspect(name: string, captured: boolean, params: BiliParams, root: BiliRow, playerRequest: boolean) {
    const variants: BiliRow[] = [];
    function record(path: string, rows: BiliRow[]) {
      const key = path + ":" + name;
      const keys = seen.get(key) ?? new Set<string>();
      const before = keys.size;
      const shape: BiliRow = Object.create(null);
      for (const row of rows) for (const [field, v] of Object.entries(row)) {
        if (!isName(field) || isId(field) || keys.size >= 200) continue;
        keys.add(field);
        shape[field] = v === null ? null : Array.isArray(v) ? [] : typeof v === "object" ? {} :
          typeof v === "string" ? "" : typeof v === "boolean" ? false : 0;
      }
      if (seen.has(key) && keys.size === before) return;
      seen.set(key, keys);
      variants.push({ path, value: name, shape });
    }
    const data = root.data;
    if (!captured) {
      const prefix = (prefix: string, row: BiliRow) => Object.fromEntries(Object.entries(row)
        .filter(([key]) => isName(key) && !isId(key)).map(([key, value]) => [prefix + key, value]));
      const item = Array.isArray(data) ? data.find(isObject) : data;
      record("endpoint", [prefix("request.", params), root, ...(isObject(item) ? [prefix("data.", item)] : [])]);
    } else {
      record("endpoint", [root]);
      if (!playerRequest) {
        if (isObject(data)) record("data", [data]);
        const items = Array.isArray(data) ? data : data?.list ?? data?.medias ?? data?.replies ?? data?.items ?? data?.total?.items;
        if (Array.isArray(items) && items.length) record("item", items.filter(isObject));
      }
    }
    return variants.length ? { variants } : undefined;
  }

  function request(target: string, body: unknown, input?: Request) {
    const url = new URL(target, document.baseURI ?? location.href);
    if (!url.hostname.endsWith(suffix)) return;
    const host = url.hostname.slice(0, -suffix.length);
    if (skip.has(host)) return;
    const prefix = host === "api" ? "" : host.replace(/^api\./, "") + ".";
    const operation = prefix + url.pathname.slice(1).split("/").map(part => isId(part) ? "_id" : part).join(".");
    if (!isName(operation)) return;
    intercepted = true;
    const policy = endpoints.get(operation);
    if (policy || policy === undefined && ignored.some(prefix => operation.startsWith(prefix))) return;
    initialState();
    const captured = policy === false;
    const startedAt = Date.now(), number = ++requestNo;
    const sent = account, epoch = generation;
    const token = player.token();
    const supportedPlayer = player.supported();
    const nav = operation === "x.web-interface.nav";
    const playerRequest = captured && /^(x\.click-interface\.|x\.player\.)/.test(operation);
    if (body == null && input?.body) {
      if (captured) {
        const copy = input.clone();
        body = /multipart\/form-data/i.test(copy.headers.get("content-type") ?? "") ? copy.formData() : copy.text();
      } else body = input.body;
    } else if (captured && body instanceof Blob && !/protobuf|octet-stream/i.test(body.type)) body = body.text();
    let params: BiliParams;
    let missing: string | undefined;
    function prepare(raw: unknown) {
      params = parameters(url, raw, captured);
      if (!playerRequest || !supportedPlayer || epoch !== generation) return;
      if (!biliId(params.cid)) missing = "cid";
      else if (!biliId(params.aid ?? params.avid) && !params.bvid) missing = "aid";
      else if (operation.endsWith(".web.h5") && !biliId(params.part)) missing = "part";
      player.request(operation, params, token);
    }
    const ready = body instanceof Promise ? body.then(prepare, () => prepare(undefined)).catch(hookError) : prepare(body);
    function receive(root: BiliRow, valid: boolean, status: number, at: number, beacon?: boolean, binary?: boolean) {
      // Only mark new keys as seen once the response is actually sent. Foreign
      // lists and stale viewer responses must not consume this page's first sample.
      const schema = () => inspect(operation, captured, params, root, playerRequest);
      const signal = (evidence: string, extra: BiliRow = {}) =>
        dispatch("diagnostic", { operation, evidence, ...extra, schema: schema() }, at);
      const shapeOnly = () => {
        const sample = schema();
        if (sample) dispatch("schema", { schema: sample }, at);
      };
      const broken = (field: string) => signal("schema_broken", { reason: "schema_mismatch", field });
      if (!captured) return shapeOnly();
      if (missing) return broken(missing);
      if (beacon || binary && playerRequest) return shapeOnly();
      if (status < 200 || status >= 300) return signal("http_error", { field: "status_" + status });
      if (!valid) return signal("schema_broken", { reason: "invalid_json" });
      const { code, data } = root;
      if (nav) {
        if (number < latestNav) return;
        latestNav = number;
        if (data?.isLogin !== false && code !== -101 && (data?.isLogin !== true || !biliId(data.mid))) return broken("isLogin");
        const next = code !== -101 && data.isLogin === true ? biliId(data.mid)! : null;
        if (account !== undefined && account !== next) {
          player.reset();
          facts.clear();
          generation++;
        }
        account = next;
        if (next) dispatch("observation", { account, operation, startedAt, schema: schema(),
          users: [{ mid: account, name: typeof data.uname === "string" ? data.uname : undefined }] }, at);
        else dispatch("logout", {}, at);
        for (const flush of waiting) flush();
        return;
      }
      if (sent !== undefined && sent !== account || epoch !== generation) return signal("account_mismatch");
      if (playerRequest) return shapeOnly();
      withAccount(operation, at, id => {
        try {
          if (!Number.isInteger(code)) return broken("code");
          if (code !== 0) {
            if (!facts.owned(operation, params, data, id)) return;
            return signal("action_failed", { codes: [code] });
          }
          const result = facts.project(operation, params, data, id);
          if (!result) return;
          if (!Object.keys(result).length) return shapeOnly();
          dispatch("observation", { account: id, operation, startedAt, ...result, schema: schema() }, at);
        } catch (error) {
          if (error instanceof BiliMismatch) broken(error.field);
          else hookError();
        }
      });
    }
    return (raw: unknown, status: number, beacon?: boolean, binary?: boolean) => {
      const at = Date.now();
      const risk = (field: string) => dispatch("diagnostic", { evidence: "risk_blocked", operation, field }, at);
      if (status === 412 || status === 429) return risk("status_" + status);
      if (typeof raw === "string") {
        try { raw = JSON.parse(raw); } catch { raw = undefined; }
      }
      const root = isObject(raw) ? raw : {};
      if (root.code === -352 || root.v_voucher || root.data?.v_voucher)
        return risk(root.code === -352 ? "code_352" : "v_voucher");
      const run = () => receive(root, isObject(raw), status, at, beacon, binary);
      if (ready) void ready.then(run).catch(hookError);
      else run();
    };
  }

  const fetch = window.fetch;
  window.fetch = function(input, init) {
    let observe;
    try {
      observe = input instanceof Request ? request(input.url, init?.body, input) : request(String(input), init?.body);
    } catch { hookError(); }
    const pending = fetch.call(this, input, init);
    if (observe) {
      const receive = observe;
      void pending.then(async result => {
        const binary = /protobuf|octet-stream/i.test(result.headers.get("content-type") ?? "");
        receive(binary || !result.ok ? undefined : await result.clone().text(), result.status, false, binary);
      }, () => receive(undefined, 0)).catch(hookError);
    }
    return pending;
  };

  const { open, send } = XMLHttpRequest.prototype;
  const urls = new WeakMap<XMLHttpRequest, string>();
  XMLHttpRequest.prototype.open = function(this: XMLHttpRequest, ...args: Parameters<typeof open>) {
    Reflect.apply(open, this, args);
    try { urls.set(this, String(args[1])); } catch { hookError(); }
  } as typeof open;
  XMLHttpRequest.prototype.send = function(body) {
    try {
      const url = urls.get(this);
      const receive = url && request(url, body);
      if (receive) this.addEventListener("loadend", () => {
        try {
          const binary = !["", "json", "text"].includes(this.responseType);
          receive(binary ? undefined : this.responseType === "json" ? this.response : this.responseText, this.status, false, binary);
        } catch { hookError(); }
      }, { once: true });
    } catch { hookError(); }
    return Reflect.apply(send, this, [body]);
  };
  const beacon = navigator.sendBeacon;
  navigator.sendBeacon = function(url, body) {
    const result = beacon.call(this, url, body);
    try { request(String(url), body)?.(undefined, 0, true); } catch { hookError(); }
    return result;
  };
})();
