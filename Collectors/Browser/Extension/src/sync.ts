import { report } from "./browser-connection.js";

type Site = "x" | "bilibili";
type Trigger = "manual" | "alarm";
export type Send = (kind: string, data: unknown, observedAt?: number, browserSession?: string) => Promise<void> | void;
export type ListSummary = { list: string; name?: string; pages: number; posts: number; ok: boolean; error?: string };
export type SyncSummary = { trigger: Trigger; startedAt: number; endedAt: number; result: string; lists: ListSummary[] };

type Journal = {
  site: Site; browserSession: string; syncId: string; trigger: Trigger; startedAt: number;
  tabId?: number; urls: string[];
};
type Signal = { evidence?: string; field?: string; bytes?: number };
type Message = Signal & { account?: string; list?: string; issues?: Signal[] };
const key = "activeSync";
const cancelled = Symbol();
const oversized = (urls: string[]) => new TextEncoder().encode(JSON.stringify(urls)).byteLength > 64 * 1024;

async function finish(send: Send, journal: Journal, result: string, lists: ListSummary[]) {
  const { site, browserSession, ...record } = journal;
  const { trigger, startedAt } = record;
  const endedAt = Date.now();
  // If interrupted between enqueue and remove, the receiver recognizes the same syncId.
  await send("sync", { ...record, endedAt, result }, endedAt, browserSession);
  await chrome.storage.local.remove(key);
  await chrome.storage.local.set({ [site + "LastSync"]: { trigger, startedAt, endedAt, result, lists } });
}

class SyncRun<Data extends Message> {
  result = "empty";
  lists: ListSummary[] = [];
  current?: ListSummary;
  private windowId?: number;
  private account?: string;
  private stopped = false;
  private closing = false;
  private wake?: () => void;
  private receive?: (kind: string, data: Data) => void;
  private writing = new Set<Promise<void>>();
  private saved = Promise.resolve();

  constructor(readonly journal: Journal, private send: Send, readonly deep: boolean) {}

  async start(account?: string) {
    this.account = account;
    if (!account) { this.result = "skipped_no_account"; return false; }
    const window = await chrome.windows.getLastFocused({ windowTypes: ["normal"] }).catch(() => undefined);
    if (window?.id === undefined || window.incognito || window.type !== "normal") {
      this.result = "skipped_no_window";
      return false;
    }
    this.windowId = window.id;
    return true;
  }

  summary(list: string, name?: string) {
    const row: ListSummary = { list, name, pages: 0, posts: 0, ok: false };
    this.lists.push(row);
    this.current = row;
    return row;
  }

  fail(operation: string, field?: string) {
    if (this.stopped) return;
    this.result = "failed";
    void Promise.resolve(this.send("diagnostic", { evidence: "sync_failed", operation, ...field ? { field } : {} })).catch(report);
  }

  private stop(error: string) {
    if (this.stopped) return;
    if (this.current && !this.current.ok) this.current.error = error;
    if (error === "risk_blocked") this.result = error;
    else this.fail("sync", error);
    this.stopped = true;
    this.wake?.();
  }

  // Interrupt waits immediately, but only let durable responses satisfy a list or advance a cursor.
  observe(kind: string, data: Data, observedAt?: number) {
    const signals = kind === "diagnostic" ? [data] : data.issues ?? [];
    if (signals.some(s => s.evidence === "risk_blocked")) this.stop("risk_blocked");
    if (kind === "logout" || data.account && data.account !== this.account ||
        signals.some(s => s.evidence === "account_mismatch")) this.stop("account_switched");
    if (kind === "logout") return;
    const status = signals.find(s => s.evidence === "http_error");
    if (status && this.current) this.current.error ??= status.field;
    if (this.journal.site === "x") {
      if (status?.field === "status_429") this.stop(status.field);
      // The X bridge still delivered the page when it dropped an oversized article.
      if (kind === "diagnostic" && data.evidence === "delivery_rejected" &&
          !(data.field === "articleText" && data.bytes !== undefined)) this.stop("delivery_failed");
    }
    const receive = this.receive;
    const payload = data.list ? { ...data, syncId: this.journal.syncId } : data;
    const writing = Promise.resolve(this.send(kind, payload, observedAt)).then(() => {
      if (this.stopped || !data.account || receive !== this.receive) return;
      receive?.(kind, data);
      this.wake?.();
    }).catch(error => { report(error); this.stop("delivery_failed"); });
    if (data.list || kind === "folders" || kind === "page") {
      this.writing.add(writing);
      void writing.then(() => this.writing.delete(writing));
    }
  }

  checkUrls(urls: string[]) {
    if (!oversized(urls)) return true;
    this.result = "failed";
    void Promise.resolve(this.send("diagnostic", { evidence: "delivery_rejected", operation: "sync", field: "urls" })).catch(report);
    this.stopped = true;
    this.wake?.();
    return false;
  }

  visit(url: string) {
    const { urls, site } = this.journal;
    if (urls.includes(url) || !(site === "x" ? url.startsWith("https://x.com/") :
        /^https:\/\/(?!live\.|passport\.|pay\.)[\w.-]+\.bilibili\.com\//i.test(url))) return;
    if (!this.checkUrls([...urls, url])) return;
    urls.push(url);
    this.saved = this.saved.then(() => chrome.storage.local.set({ [key]: this.journal }));
    void this.saved.catch(() => this.stop("journal_failed"));
  }

  get tabId() { return this.journal.tabId!; }

  tabClosed() {
    if (this.closing || this.stopped) return;
    this.closing = this.stopped = true;
    if (this.current) this.current.error = "tab_closed";
    if (this.result !== "failed") this.result = "anchor_missing";
    this.wake?.();
  }

  async open(url: string, receive: (kind: string, data: Data) => void) {
    if (this.stopped) throw cancelled;
    this.receive = receive;
    if (this.tabId === undefined) {
      const tab = await chrome.tabs.create({ windowId: this.windowId, active: this.deep, url });
      if (tab.id === undefined) throw new Error("Missing sync tab");
      this.journal.tabId = tab.id;
      this.visit(url);
      if (tab.url) this.visit(tab.url);
    } else {
      await chrome.tabs.update(this.tabId, { url });
      this.visit(url);
    }
    await this.saved;
    if (this.stopped) throw cancelled;
  }

  async wait(ready: () => boolean, timeout = 45_000) {
    if (!this.stopped && !ready()) await new Promise<void>(resolve => {
      const finish = () => {
        if (this.wake !== wake) return;
        clearTimeout(timer);
        this.wake = undefined;
        resolve();
      };
      // The timeout applies to network responses, not to writing responses
      // already received. An interruption can still wake this wait immediately.
      const timer = setTimeout(() => { void Promise.all(this.writing).then(finish); }, timeout);
      const wake = () => { if (this.stopped || ready()) finish(); };
      this.wake = wake;
    });
    if (this.stopped) throw cancelled;
  }

  async scroll(ready: () => boolean) {
    if (this.stopped) throw cancelled;
    // Let the site render the previous response. Background tabs may never request another page.
    void chrome.scripting.executeScript({ target: { tabId: this.tabId }, args: [this.journal.site], func: (site: Site) => {
      const bottom = () => window.scrollTo(0, document.documentElement.scrollHeight);
      if (site !== "x") { setTimeout(bottom, 500); return; }
      // Hidden tabs can suspend ResizeObserver. Follow mounted rows as the virtual list grows.
      const key = Symbol.for("orisumi.x.scroll");
      Reflect.get(window, key)?.();
      let timer: ReturnType<typeof setTimeout> | undefined;
      const observer = new MutationObserver(() => {
        if (timer === undefined) timer = setTimeout(() => { timer = undefined; bottom(); }, 100);
      });
      observer.observe(document.body, { childList: true, subtree: true });
      const stop = () => {
        observer.disconnect();
        clearTimeout(timer);
        clearTimeout(expire);
        Reflect.deleteProperty(window, key);
      };
      const expire = setTimeout(stop, 10_000);
      Reflect.set(window, key, stop);
      bottom();
    } }).catch(report);
    await this.wait(ready, this.journal.site === "x" ? 12_000 : 5_000);
  }

  async close() {
    if (!this.closing && this.tabId !== undefined) {
      this.closing = true;
      await chrome.tabs.remove(this.tabId).catch(() => this.fail("sync"));
    }
    await this.saved.catch(report);
    await finish(this.send, this.journal, this.result, this.lists);
  }
}

export type SyncQueue = ReturnType<typeof syncQueue>;

export function syncQueue(getSession: () => Promise<string>) {
  const senders = new Map<Site, Send>();
  let journal: Journal | undefined;
  let visit: ((url: string) => void) | undefined;
  chrome.tabs.onUpdated.addListener((tabId, change) => {
    if (change.url && tabId === journal?.tabId) visit?.(change.url);
  });

  async function resume() {
    const saved = (await chrome.storage.local.get<Record<string, Journal>>(key))[key];
    if (!saved) return;
    journal = saved;
    if (saved.tabId !== undefined && saved.browserSession === await getSession())
      await chrome.tabs.remove(saved.tabId).catch(() => {});
    await finish(senders.get(saved.site)!, saved, "failed", []);
    journal = undefined;
  }

  let tail: Promise<void> | undefined;
  const recover = () => tail ??= resume();
  function site<Data extends Message>(name: Site, send: Send, read: (run: SyncRun<Data>) => Promise<void>) {
    senders.set(name, send);
    let pending: Promise<void> | undefined;
    let active: SyncRun<Data> | undefined;
    chrome.tabs.onRemoved.addListener(tabId => {
      if (active?.deep && active.tabId === tabId) active.tabClosed();
    });
    async function run(trigger: Trigger, deep: boolean) {
      const browserSession = await getSession();
      journal = { site: name, browserSession, trigger, syncId: crypto.randomUUID(), startedAt: Date.now(), urls: [] };
      const job = active = new SyncRun<Data>(journal, send, deep);
      visit = url => job.visit(url);
      // Some pages need more than Chrome's idle worker timeout.
      let timer: ReturnType<typeof setTimeout>;
      function keepAlive() {
        timer = setTimeout(() => { void chrome.runtime.getPlatformInfo().catch(report); keepAlive(); }, 20_000);
      }
      keepAlive();
      try {
        await chrome.storage.local.set({ [key]: journal });
        await read(job);
      } catch (error) {
        if (error !== cancelled) { report(error); job.fail("sync"); }
      } finally {
        try { await job.close(); }
        finally { clearTimeout(timer!); visit = journal = active = undefined; }
      }
    }
    function sync(trigger: Trigger, deep = false) {
      if (pending) return pending;
      // One failed run must not block the queue.
      pending = recover().catch(report).then(() => run(trigger, deep)).finally(() => { pending = undefined; });
      tail = pending;
      return pending;
    }
    function observe(tabId: number, kind: string, data: Data, observedAt?: number) {
      if (active?.tabId === tabId) active.observe(kind, data, observedAt);
      else if (kind !== "logout") void Promise.resolve(send(kind, data, observedAt)).catch(report);
    }
    const lastSync = async () => (await chrome.storage.local.get<Record<string, SyncSummary>>(name + "LastSync"))[name + "LastSync"];
    const status = async () => ({ running: !!pending, current: active?.current, last: await lastSync() });
    return { sync, observe, lastSync, status };
  }
  return { site, recover, owns: (tabId: number) => journal?.tabId === tabId };
}
