import { report } from "./browser-connection.js";

type Site = string;
type MarkTab = (tabId: number, browserSession: string) => Promise<void> | void;
type Trigger = "manual" | "alarm";
export type Send = (kind: string, data: unknown, observedAt?: number, browserSession?: string) => Promise<void> | void;
export type ListSummary = { list: string; name?: string; pages: number; posts: number; ok: boolean; error?: string };
export type SyncSummary = { trigger: Trigger; startedAt: number; endedAt: number; result: string; lists: ListSummary[] };

type Journal = {
  site: Site; browserSession: string; syncId: string; trigger: Trigger; startedAt: number;
  tabId?: number; marked?: boolean;
};
type Signal = { evidence?: string; field?: string; bytes?: number };
type Message = Signal & { account?: string; list?: string; issues?: Signal[] };
export type SitePolicy = {
  scroll: () => void;
  scrollTimeoutMs: number;
  stopOn: (kind: string, signal: Signal) => { error: string; result?: string } | undefined;
};
const key = "activeSync";
const cancelled = Symbol();

async function finish(send: Send, journal: Journal, result: string, lists: ListSummary[]) {
  const { site, browserSession, syncId, trigger, startedAt } = journal;
  const endedAt = Date.now();
  // If interrupted between enqueue and remove, the receiver recognizes the same syncId.
  await send("sync", { syncId, trigger, startedAt, endedAt, result }, endedAt, browserSession);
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

  constructor(readonly journal: Journal, private send: Send, readonly deep: boolean,
    private policy: SitePolicy, private markTab: MarkTab) {}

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

  private stop(error: string, result?: string) {
    if (this.stopped) return;
    if (this.current && !this.current.ok) this.current.error = error;
    if (result) this.result = result;
    else this.fail("sync", error);
    this.stopped = true;
    this.wake?.();
  }

  // Interrupt waits immediately, but only let durable responses satisfy a list or advance a cursor.
  observe(kind: string, data: Data, observedAt?: number) {
    const signals = kind === "diagnostic" ? [data] : data.issues ?? [];
    for (const signal of signals) {
      const stop = this.policy.stopOn(kind, signal);
      if (stop) this.stop(stop.error, stop.result);
    }
    if (kind === "logout" || data.account && data.account !== this.account ||
        signals.some(s => s.evidence === "account_mismatch")) this.stop("account_switched");
    if (kind === "logout") return;
    const status = signals.find(s => s.evidence === "http_error");
    if (status && this.current) this.current.error ??= status.field;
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
      const tab = await chrome.tabs.create({ windowId: this.windowId, active: this.deep, url: "about:blank" });
      if (tab.id === undefined) throw new Error("Missing sync tab");
      this.journal.tabId = tab.id;
      await chrome.storage.local.set({ [key]: this.journal });
      await this.markTab(tab.id, this.journal.browserSession);
      this.journal.marked = true;
      await chrome.storage.local.set({ [key]: this.journal });
      await chrome.tabs.update(tab.id, { url });
    } else {
      await chrome.tabs.update(this.tabId, { url });
    }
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
    void chrome.scripting.executeScript({ target: { tabId: this.tabId }, func: this.policy.scroll }).catch(report);
    await this.wait(ready, this.policy.scrollTimeoutMs);
  }

  async close() {
    if (!this.closing && this.tabId !== undefined) {
      this.closing = true;
      await chrome.tabs.remove(this.tabId).catch(() => this.fail("sync"));
    }
    await finish(this.send, this.journal, this.result, this.lists);
  }
}

export type SyncQueue = ReturnType<typeof syncQueue>;

export function syncQueue(getSession: () => Promise<string>, markTab: MarkTab) {
  const senders = new Map<Site, Send>();
  let journal: Journal | undefined;

  async function resume() {
    const saved = (await chrome.storage.local.get<Record<string, Journal>>(key))[key];
    if (!saved) return;
    const sameSession = saved.browserSession === await getSession();
    if (sameSession) journal = saved;
    try {
      if (saved.tabId !== undefined) {
        // The worker may have stopped after saving the tab but before enqueueing its marker.
        if (!saved.marked) await Promise.resolve(markTab(saved.tabId, saved.browserSession)).catch(report);
        if (sameSession) await chrome.tabs.remove(saved.tabId).catch(() => {});
      }
      await finish(senders.get(saved.site)!, saved, "failed", []);
    } finally {
      journal = undefined;
    }
  }

  let tail: Promise<void> | undefined;
  const recover = () => tail ??= resume();
  function site<Data extends Message>(name: Site, send: Send, policy: SitePolicy, read: (run: SyncRun<Data>) => Promise<void>) {
    senders.set(name, send);
    let pending: Promise<void> | undefined;
    let active: SyncRun<Data> | undefined;
    chrome.tabs.onRemoved.addListener(tabId => {
      if (active?.deep && active.tabId === tabId) active.tabClosed();
    });
    async function run(trigger: Trigger, deep: boolean) {
      const browserSession = await getSession();
      journal = { site: name, browserSession, trigger, syncId: crypto.randomUUID(), startedAt: Date.now() };
      const job = active = new SyncRun<Data>(journal, send, deep, policy, markTab);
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
        finally { clearTimeout(timer!); journal = active = undefined; }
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
