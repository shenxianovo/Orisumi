import { readHistory, type Range } from "./history.js";
import { openOutbox, type Playback, type Scope } from "./outbox.js";

const protocol = 3;
type Reply = { ok: boolean; protocol?: number; sequence?: number; rejected?: boolean; history?: Range; articles?: string[]; error?: string; receiverIdentity?: string; reload?: boolean };

export const report = (error: unknown) => console.error("Orisumi browser capture", error);

function browserName({ userAgentData, userAgent }: {
  userAgentData?: { brands: readonly { brand: string }[] };
  userAgent: string;
}) {
  return userAgentData?.brands.some(({ brand }) => /^Microsoft Edge$/i.test(brand)) || userAgent.includes("Edg/")
    ? "edge" : "chrome";
}

function initialize() {
  return Promise.all([
    openOutbox(),
    chrome.storage.local.get<{ profileId?: string }>("profileId"),
    chrome.storage.session.get<{ browserSession?: string }>("browserSession"),
  ]).then(async ([outbox, { profileId }, { browserSession }]) => {
    if (!profileId) await chrome.storage.local.set({ profileId: profileId = crypto.randomUUID() });
    if (!browserSession) await chrome.storage.session.set({ browserSession: browserSession = crypto.randomUUID() });
    return { outbox, browserSession, profileId, queueId: await outbox.queueId() };
  });
}

export async function readConfig() {
  const config = await fetch(chrome.runtime.getURL("config.json"));
  if (!config.ok) throw new Error("Missing Orisumi extension configuration");
  const { instance, port } = await config.json();
  if (typeof instance !== "string" || !/^[a-z0-9_]+$/.test(instance) ||
      !Number.isInteger(port) || port < 1 || port > 65535)
    throw new Error("Invalid Orisumi WebSocket configuration");
  return { instance: instance as string, port: port as number };
}

export type Delivered = (scope: Scope, kind: string, rejected: boolean, data: unknown) => void;

export function browserConnection(extensionIdentity: string | null, onReady: () => void,
  onConnection: (connected: boolean) => void, onDelivered: Delivered = () => {}) {
  let identity: ReturnType<typeof initialize> | undefined;
  const loadIdentity = () => identity ??= initialize().catch(error => {
    identity = undefined;
    throw error;
  });
  let port: number | undefined;
  let connected = false;
  let receiver: string | undefined;
  let wake = () => {};
  let poll = true;
  let readingHistory = false;
  let retryDelay = 1000;
  let reloading = false;
  let articles: { account: string; resolve: (ids: string[]) => void } | undefined;
  function missingArticles(account: string) {
    // The lists can still be queued offline. Defer choosing articles until the next sync.
    if (!connected) return Promise.resolve([]);
    return new Promise<string[]>(resolve => {
      articles = { account, resolve };
      wake();
    });
  }
  let retry: ReturnType<typeof setTimeout> | undefined;
  async function enqueue(scope: Scope, kind: string, data: unknown, observedAtUtcMs = Date.now(), session?: string) {
    const { outbox, browserSession } = await loadIdentity();
    await outbox.add({ scope, kind, data, observedAtUtcMs, browserSession: session ?? browserSession });
    wake();
  }
  const session = async () => (await loadIdentity()).browserSession;
  async function playback(tabId: number, documentId: string, data: Playback) {
    const { outbox, browserSession } = await loadIdentity();
    await outbox.playback(browserSession, tabId, documentId, data);
    if (data.phase !== "start" && data.phase !== "progress") wake();
  }
  async function closePlayback(tabId: number) {
    const { outbox, browserSession } = await loadIdentity();
    await outbox.finishPlayback(browserSession, tabId);
    wake();
  }
  async function recoverPlayback(tabId?: number, currentDocument?: string) {
    const { outbox, browserSession } = await loadIdentity();
    for (const saved of await outbox.active()) {
      if (tabId !== undefined && saved.tabId !== tabId) continue;
      if (saved.browserSession === browserSession) {
        const live = currentDocument ?? await chrome.webNavigation.getFrame({ tabId: saved.tabId, frameId: 0 })
          .then(frame => frame?.documentId, () => undefined);
        if (live === saved.documentId) continue;
      }
      await outbox.finishPlayback(saved.browserSession, saved.tabId, saved.documentId);
      wake();
    }
  }
  async function history(range: Range) {
    readingHistory = true;
    try { await enqueue("history", "range", await readHistory(range)); }
    catch (error) { await enqueue("history", "read_failed", String(error)); }
    finally { readingHistory = false; wake(); }
  }
  async function connect() {
    const { outbox, browserSession, profileId, queueId } = await loadIdentity();
    const socket = new WebSocket(`ws://127.0.0.1:${port ??= (await readConfig()).port}/`);
    let closed = false;
    let changed = true;
    let waiting: (() => void) | undefined;
    let response: ((reply: Reply) => void) | undefined;
    let disconnected: ((error: Error) => void) | undefined;
    wake = () => { changed = true; waiting?.(); };
    const ready = new Promise<void>((resolve, reject) => {
      socket.addEventListener("open", () => resolve(), { once: true });
      const offline = () => {
        if (closed) return;
        const error = new Error("Orisumi WebSocket disconnected");
        closed = true;
        reject(error);
        disconnected?.(error);
        wake();
      };
      socket.addEventListener("error", offline);
      socket.addEventListener("close", offline);
    });
    socket.addEventListener("message", ({ data }) => {
      if (closed) return;
      try {
        const message = JSON.parse(data);
        if (message?.type === "heartbeat") return;
        if (typeof message?.ok !== "boolean") throw new Error("Invalid Orisumi WebSocket reply");
        response?.(message);
      } catch (error) {
        disconnected?.(error instanceof Error ? error : new Error(String(error)));
      }
    });
    async function exchange(value: object) {
      if (closed) throw new Error("Orisumi WebSocket disconnected");
      return new Promise<Reply>((resolve, reject) => {
        response = resolve;
        disconnected = reject;
        socket.send(JSON.stringify(value));
      }).finally(() => { response = undefined; disconnected = undefined; });
    }
    async function request(value: object) {
      const reply = await exchange(value);
      if (!reply.ok) throw new Error(reply.error ?? "Orisumi did not confirm the request");
      return reply;
    }
    async function reloadOnce(target: string) {
      const { reloadTarget } = await chrome.storage.local.get("reloadTarget");
      if (reloadTarget === target) return false;
      await chrome.storage.local.set({ reloadTarget: target });
      if (socket.readyState < WebSocket.CLOSING) socket.close();
      chrome.runtime.reload();
      reloading = true;
      return true;
    }
    try {
      await ready;
      if (!extensionIdentity?.trim()) throw new Error("Missing Orisumi extension identity");
      const browser = browserName(navigator);
      const reply = await exchange({ type: "open", protocol, browserSession, profileId, queueId, extensionIdentity, browser });
      const { receiverIdentity, reload } = reply;
      if (!reply.ok || reply.protocol !== protocol) {
        if (reload === true && await reloadOnce("protocol:" + reply.protocol)) return;
        throw new Error(reply.error ?? "Orisumi browser handshake failed");
      }
      if (typeof receiverIdentity !== "string" || !receiverIdentity.trim())
        throw new Error("Missing Orisumi receiver identity");
      receiver = receiverIdentity;
      if (reload === true) {
        if (await reloadOnce(receiver)) return;
      } else if (receiver === extensionIdentity) {
        // A later rollback or redeploy can legitimately request the same build again.
        await chrome.storage.local.remove("reloadTarget");
      }
      connected = true;
      onConnection(true);
      onReady();
      poll = true;
      while (!closed) {
        changed = false;
        const entry = await outbox.first();
        if (entry) {
          const reply = await request({ type: "delivery", ...entry });
          if (reply.sequence !== entry.sequence) throw new Error("Orisumi confirmed a different sequence");
          // The host confirms both committed facts and durably recorded rejections.
          await outbox.remove(entry.sequence);
          onDelivered(entry.scope, entry.kind, reply.rejected === true, entry.data);
          retryDelay = 1000;
          if (reply.history && !readingHistory && !closed) void history(reply.history).catch(report);
        } else if (articles) {
          // The list deliveries must be committed before deciding which articles are missing.
          const reply = await request({ type: "x_articles", account: articles.account });
          if (!Array.isArray(reply.articles)) throw new Error("Missing X article list");
          articles.resolve(reply.articles);
          articles = undefined;
        } else if (poll && !readingHistory) {
          poll = false;
          const reply = await request({ type: "history_poll" });
          if (reply.history && !closed) void history(reply.history).catch(report);
        } else if (!changed && !closed) {
          await new Promise<void>(resolve => { waiting = resolve; });
          waiting = undefined;
        }
      }
    } finally {
      closed = true;
      connected = false;
      articles?.resolve([]);
      articles = undefined;
      if (socket.readyState < WebSocket.CLOSING) socket.close();
    }
  }
  function start() {
    void connect().catch(report).finally(() => {
      if (reloading) return;
      onConnection(false);
      retry = setTimeout(() => { retry = undefined; start(); }, retryDelay);
      retryDelay = Math.min(2 * retryDelay, 30_000);
    });
  }
  async function status() {
    const { outbox } = await loadIdentity();
    return { connected, pending: await outbox.count(), receiverIdentity: receiver };
  }
  // An open popup should not wait out the backoff after the user starts Orisumi.
  function retryNow() {
    if (retry === undefined) return;
    clearTimeout(retry);
    retry = undefined;
    retryDelay = 1000;
    start();
  }
  return { session, playback, closePlayback, recoverPlayback, enqueue, start, status, retryNow, missingArticles,
    pollHistory: () => { poll = true; wake(); } };
}
