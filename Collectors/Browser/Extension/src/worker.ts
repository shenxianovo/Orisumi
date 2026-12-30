import { activityLog } from "./activity.js";
import { browserConnection, readConfig, report } from "./browser-connection.js";
import { showHealth, type Health } from "./icon.js";
import type { Scope } from "./outbox.js";
import { attachX, xCapture } from "./x.js";
import { bilibiliCapture } from "./bilibili.js";
import { syncQueue } from "./sync.js";

// A cached worker can see a newer manifest. Its own script URL identifies the code actually running.
const extensionIdentity = /^\/worker-(.+)\.js$/.exec(location.pathname)?.[1] ?? null;
const alarm = "orisumi-capture";
const activity = activityLog();
const link = browserConnection(extensionIdentity, () => sample(true), value => { connected = value; updateIcon(); },
  (scope, kind, rejected, data) => void activity.record(scope, kind, rejected, data)
    .then(() => { if (rejected || kind === "read_failed" || kind === "snapshot" || kind === "range") updateIcon(); }).catch(report));
const queue = syncQueue(link.session, (tabId, session) => send("tabs", "collector_tab", { tabId }, Date.now(), session));
const x = xCapture((...args) => send("x", ...args), queue, link.missingArticles);
const bilibili = bilibiliCapture((...args) => send("bilibili", ...args), queue);
// Counts stay unknown until the first snapshot of their kind.
const sampled = { tabs: false, downloads: false };
let bookmarkCount: number | undefined;
let connected = false;
let shown: Health | undefined;
let icon = Promise.resolve();
// Attention: a site sync failed, or a channel failed to read or had a rejection in the last hour.
async function attention() {
  if ((await x.lastSync())?.result === "failed" ||
      ["risk_blocked", "failed"].includes((await bilibili.lastSync())?.result ?? "")) return true;
  const hourAgo = Date.now() - 3600_000;
  return Object.values((await activity.read()).channels)
    .some(channel => channel.failure || (channel.lastRejectedAt ?? 0) > hourAgo);
}
function updateIcon() {
  icon = icon.then(async () => {
    const health = !connected ? "offline" : await attention() ? "attention" : "ok";
    if (health === shown) return;
    await showHealth(health);
    shown = health;
  }).catch(report);
}
const sites = { x, bilibili };
type Site = keyof typeof sites;
const syncSite = (site: Site, trigger: "alarm" | "manual") => sites[site].sync(trigger).finally(updateIcon);
const none = chrome.windows.WINDOW_ID_NONE;
const windows = new Set<number>();
const tabs = new Set<number>();
const downloads = new Set<number>();
const generation = { tabs: 0, downloads: 0, bookmarks: 0 };
type SnapshotScope = keyof typeof generation;
let ordered: Promise<unknown> = Promise.resolve();

function send(scope: Scope, kind: string, data: unknown | Promise<unknown>, observedAt = Date.now(), session?: string) {
  if (kind !== "snapshot" && (scope === "tabs" || scope === "downloads" || scope === "bookmarks")) generation[scope]++;
  // Some ID-only callbacks need a privacy lookup. Keep their original place in the queue.
  const ready = Promise.resolve(data).catch(error => { report(error); return undefined; });
  const write = ordered.then(async () => {
    const payload = await ready;
    if (payload !== undefined) await link.enqueue(scope, kind, payload, observedAt, session);
  });
  ordered = write.catch(report);
  return write;
}
const tabId = (tab: chrome.tabs.Tab) => tab.id !== undefined && tab.id >= 0 && !tab.incognito;
const windowId = (window: chrome.windows.Window) => window.id !== undefined && window.id >= 0 && !window.incognito;
const describeTab = ({ id, windowId, active, url, title }: chrome.tabs.Tab) => ({ id, windowId, active, url, title });
const describeWindow = ({ id, focused }: chrome.windows.Window) => ({ id, focused });

async function publicTab(id: number) {
  return tabs.has(id) || await chrome.tabs.get(id).then(tabId, () => false);
}
async function focusedWindow(id: number) {
  if (id === none) return { windowId: null };
  if (windows.has(id)) return { windowId: id };
  try {
    return { windowId: (await chrome.windows.get(id)).incognito ? null : id };
  } catch {
    return {};
  }
}

chrome.windows.onCreated.addListener(window => {
  if (!windowId(window)) return;
  windows.add(window.id!);
  send("tabs", "window_created", describeWindow(window));
});
chrome.windows.onRemoved.addListener(windowId => {
  if (windows.delete(windowId)) send("tabs", "window_removed", { windowId });
});
chrome.windows.onFocusChanged.addListener(id => {
  send("tabs", "window_focus_changed", focusedWindow(id));
});
chrome.tabs.onCreated.addListener(tab => {
  if (!tabId(tab)) return;
  tabs.add(tab.id!);
  send("tabs", "tab_created", describeTab(tab));
});
chrome.tabs.onUpdated.addListener((tabId, change, tab) => {
  if (tab.incognito || tabId < 0) return;
  tabs.add(tabId);
  if ("url" in change || "title" in change) send("tabs", "tab_updated", { tabId, change });
});
chrome.tabs.onActivated.addListener(info => {
  send("tabs", "tab_activated", publicTab(info.tabId).then(visible => visible ? info : undefined));
});
// Serialize checkpointing and navigation with document messages. A worker restart can
// happen with no tab snapshot in memory, so always consult the durable store.
let playback = Promise.resolve();
function playerTask(task: () => Promise<void>) {
  playback = playback.then(task).catch(report);
}
// The old document's own ending can arrive after these events and is more precise.
// If the worker stops first, the next start recovers the segment.
const afterLeave = (task: () => Promise<void>) => { setTimeout(() => playerTask(task), 2000); };
chrome.webNavigation.onCommitted.addListener(({ tabId, frameId, documentId }) => {
  if (frameId === 0) afterLeave(() => link.recoverPlayback(tabId, documentId));
});
chrome.tabs.onRemoved.addListener((tabId, info) => {
  afterLeave(() => link.closePlayback(tabId));
  if (tabs.delete(tabId)) send("tabs", "tab_removed", { tabId, ...info });
});
chrome.tabs.onDetached.addListener((tabId, info) => {
  if (tabs.has(tabId)) send("tabs", "tab_detached", { tabId, ...info });
});
chrome.tabs.onAttached.addListener((tabId, info) => {
  send("tabs", "tab_attached", publicTab(tabId).then(visible => visible ? { tabId, ...info } : undefined));
});
chrome.tabs.onReplaced.addListener((addedTabId, removedTabId) => {
  afterLeave(() => link.closePlayback(removedTabId));
  const known = tabs.delete(removedTabId);
  send("tabs", "tab_replaced", chrome.tabs.get(addedTabId).then(tab => {
    if (!tabId(tab)) return undefined;
    tabs.add(addedTabId);
    return { addedTabId, removedTabId, tab: describeTab(tab) };
  }, () => known ? { addedTabId, removedTabId } : undefined));
});

chrome.downloads.onCreated.addListener(item => {
  if (item.incognito) return;
  downloads.add(item.id);
  send("downloads", "created", item);
});
chrome.downloads.onChanged.addListener(delta => {
  send("downloads", "changed", downloads.has(delta.id) ? delta :
    chrome.downloads.search({ id: delta.id }).then(([item]) => item && !item.incognito ? delta : undefined));
});
chrome.downloads.onErased.addListener(id => {
  if (downloads.delete(id)) send("downloads", "erased", { id });
});

function bookmark({ id, parentId, title, url, dateAdded, dateLastUsed }: chrome.bookmarks.BookmarkTreeNode) {
  return { id, parentId, title, url, dateAdded, dateLastUsed };
}
chrome.bookmarks.onCreated.addListener((id, node) => send("bookmarks", "created", { id, node: bookmark(node) }));
chrome.bookmarks.onChanged.addListener((id, change) => send("bookmarks", "changed", { id, change }));
chrome.bookmarks.onMoved.addListener((id, { parentId }) => send("bookmarks", "moved", { id, parentId }));
chrome.bookmarks.onRemoved.addListener(id => send("bookmarks", "removed", { id }));
chrome.history.onVisitRemoved.addListener(info => send("history", "removed", info));

function bilibiliOrigin(origin?: string) {
  if (!origin?.startsWith("https://")) return false;
  try {
    const url = new URL(origin);
    return url.origin === origin && url.hostname.endsWith(".bilibili.com") &&
      !["live.bilibili.com", "passport.bilibili.com", "pay.bilibili.com"].includes(url.hostname);
  } catch { return false; }
}

chrome.runtime.onMessage.addListener((message, sender) => {
  if (sender.id !== chrome.runtime.id || sender.frameId !== 0 || !sender.tab || !tabId(sender.tab)) return;
  if (message?.type === "x" && sender.origin === "https://x.com" && Number.isSafeInteger(message.observedAt) && message.observedAt > 0)
    x.observe(sender.tab.id!, message.kind, message.data, message.observedAt);
  if (message?.type !== "bilibili" || message.version !== BiliProtocol.Version || !bilibiliOrigin(sender.origin)) return;
  const id = sender.tab.id!, doc = sender.documentId;
  if (message.kind === "playback") {
    if (doc && !queue.owns(id)) playerTask(() => link.playback(id, doc, message.data));
  } else if (["schema", "diagnostic", "observation", "logout"].includes(message.kind)) {
    bilibili.observe(id, message.kind, message.data, message.observedAt);
  }
});

const windowFilter = { populate: true, windowTypes: ["normal", "popup", "panel", "app", "devtools"] } satisfies chrome.windows.QueryOptions;
const readers = {
  tabs: () => chrome.windows.getAll(windowFilter),
  downloads: () => chrome.downloads.search({ limit: 0 }),
  bookmarks: () => chrome.bookmarks.getTree(),
};
function sampleData(scope: SnapshotScope, value: Awaited<ReturnType<typeof readers[SnapshotScope]>>) {
  if (scope === "tabs") {
    const normal = (value as chrome.windows.Window[]).filter(windowId);
    const open = normal.flatMap(window => window.tabs ?? []).filter(tabId);
    windows.clear();
    tabs.clear();
    sampled.tabs = true;
    normal.forEach(window => windows.add(window.id!));
    open.forEach(tab => tabs.add(tab.id!));
    return { windows: normal.map(describeWindow), tabs: open.map(describeTab),
      focusedWindowId: normal.find(window => window.focused)?.id ?? null };
  }
  if (scope === "downloads") {
    const normal = (value as chrome.downloads.DownloadItem[]).filter(item => !item.incognito);
    downloads.clear();
    normal.forEach(item => downloads.add(item.id));
    sampled.downloads = true;
    return normal;
  }
  const pending = [...value as chrome.bookmarks.BookmarkTreeNode[]];
  const nodes = [];
  while (pending.length) {
    const node = pending.pop()!;
    nodes.push(bookmark(node));
    if (node.children) pending.push(...node.children);
  }
  bookmarkCount = nodes.filter(node => node.url).length;
  return nodes;
}
const sampling = new Set<SnapshotScope>();
async function snapshot(scope: SnapshotScope) {
  if (sampling.has(scope)) return;
  sampling.add(scope);
  try {
    for (let attempt = 0; attempt < 3; attempt++) {
      const before = generation[scope];
      const value = await readers[scope]();
      if (generation[scope] !== before) continue;
      send(scope, "snapshot", sampleData(scope, value));
      return;
    }
    throw new Error("Chrome changed during the snapshot");
  } catch (error) {
    send(scope, "read_failed", String(error));
  } finally {
    sampling.delete(scope);
  }
}

let lastSlow = 0;
function sample(force = false) {
  void snapshot("tabs");
  if (force || Date.now() - lastSlow >= 5 * 60_000) {
    lastSlow = Date.now();
    void snapshot("downloads");
    void snapshot("bookmarks");
  }
}
// Each installation sees the same accounts. Only production syncs by default.
let config: ReturnType<typeof readConfig> | undefined;
const loadConfig = () => config ??= readConfig().catch(error => { config = undefined; throw error; });
const autoSync = async (site: Site) => (await chrome.storage.local.get<Record<string, boolean>>(site + "AutoSync"))[site + "AutoSync"] ??
  (await loadConfig()).instance === "prod";
const siteNames = Object.keys(sites) as Site[];
chrome.alarms.onAlarm.addListener(event => {
  for (const site of siteNames)
    if (event.name === "orisumi-" + site) void autoSync(site).then(on => on ? syncSite(site, "alarm") : undefined).catch(report);
  if (event.name !== alarm) return;
  sample();
  link.pollHistory();
});
async function alarms() {
  if (!await chrome.alarms.get(alarm)) await chrome.alarms.create(alarm, { periodInMinutes: 1 });
  for (const site of siteNames) {
    const name = "orisumi-" + site;
    if (!await autoSync(site)) await chrome.alarms.clear(name);
    else if (!await chrome.alarms.get(name)) await chrome.alarms.create(name, { periodInMinutes: 240 });
  }
}

async function siteStatus(site: Site) {
  const [status, auto, next] = await Promise.all([sites[site].status(), autoSync(site), chrome.alarms.get("orisumi-" + site)]);
  return { ...status, auto, nextAt: next?.scheduledTime };
}
async function popup(message: { type?: string; value?: unknown }) {
  switch (message.type) {
    case "x-deep":
      void x.sync("manual", true).finally(updateIcon).catch(report);
      return true;
    case "bilibili-sync": case "x-sync":
      void syncSite(message.type === "x-sync" ? "x" : "bilibili", "manual").catch(report);
      return true;
    case "bilibili-auto": case "x-auto":
      if (typeof message.value !== "boolean") return false;
      await chrome.storage.local.set({ [message.type === "x-auto" ? "xAutoSync" : "bilibiliAutoSync"]: message.value });
      await alarms();
      return true;
    case "status": {
      const [config, state, x, bilibili, log] = await Promise.all([loadConfig().catch(() => undefined),
        link.status(), siteStatus("x"), siteStatus("bilibili"), activity.read()]);
      return { instance: config?.instance, extensionIdentity, ...state,
        activity: log, open: { windows: sampled.tabs ? windows.size : undefined, tabs: sampled.tabs ? tabs.size : undefined,
          downloads: sampled.downloads ? downloads.size : undefined, bookmarks: bookmarkCount }, bilibili, x };
    }
    case "reconnect":
      link.retryNow();
      return true;
  }
}
chrome.runtime.onMessage.addListener((message, sender, respond) => {
  if (sender.id !== chrome.runtime.id || ![chrome.runtime.getURL("popup.html"), chrome.runtime.getURL("status.html")]
    .includes(sender.url?.split("#")[0] ?? "")) return;
  void popup(message).then(respond, error => { report(error); respond(undefined); });
  return true;
});
// The desktop apps mark development instances in indigo.
async function badge() {
  const { instance } = await loadConfig();
  if (instance === "prod") return;
  await chrome.action.setBadgeBackgroundColor({ color: "#5856d6" });
  await chrome.action.setBadgeText({ text: "DEV" });
}
let started = false;
function start() {
  if (started) return;
  started = true;
  void alarms().catch(report);
  void badge().catch(report);
  void queue.recover().catch(report);
  playerTask(() => link.recoverPlayback());
  link.start();
}
async function attachBilibili() {
  const tabs = await chrome.tabs.query({ url: "https://*.bilibili.com/*" });
  for (const tab of tabs) {
    if (!tabId(tab) || tab.discarded || !tab.url || !bilibiliOrigin(new URL(tab.url).origin)) continue;
    const target = { tabId: tab.id! };
    try {
      await chrome.scripting.executeScript({ target, files: ["bilibili-bridge.js"] });
      await chrome.scripting.executeScript({ target, files: ["bilibili-page.js"], world: "MAIN" });
    } catch { /* Closed or navigated. */ }
  }
}
chrome.runtime.onInstalled.addListener(() => {
  start();
  void attachX().catch(report);
  void attachBilibili().catch(report);
});
chrome.runtime.onStartup.addListener(start);
start();
