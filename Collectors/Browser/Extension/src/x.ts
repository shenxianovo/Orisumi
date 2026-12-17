import { report } from "./browser-connection.js";

type Viewer = { id: string; handle?: string };
type List = "bookmarks" | "folder" | "likes" | "posts";
type Data = {
  account?: string;
  viewer?: Viewer;
  folders?: { id: string; name?: string }[];
  list?: List;
  folderId?: string;
  firstPage?: boolean;
  postIds?: string[];
};
type Page = {
  list: List;
  folderId?: string;
  pages: string[][];
  folders?: { id: string; name?: string }[];
  wake?: () => void;
};

// What the popup shows about the last sync. Counts are post IDs in the pages read.
// error is timeout, status_<code>, account_switched or folders_unread.
export type ListSummary = { list: List; name?: string; pages: number; posts: number; ok: boolean; error?: string };
export type SyncSummary = { trigger: "alarm" | "manual"; startedAt: number; endedAt: number; result: string; lists: ListSummary[] };

const operations = { bookmarks: "Bookmarks", folder: "BookmarkFolderTimeline", likes: "Likes", posts: "UserTweetsAndReplies" };

function waitFor(page: Page, ready: () => boolean, timeout: number) {
  return new Promise<void>(resolve => {
    const finish = () => {
      page.wake = undefined;
      clearTimeout(timer);
      resolve();
    };
    const timer = setTimeout(finish, timeout);
    page.wake = () => { if (ready()) finish(); };
    page.wake();
  });
}

export function xCapture(send: (kind: string, data: unknown) => void) {
  let running = false;
  let current: ListSummary | undefined;
  let active: { tabId: number; syncId: string; account: string; page: Page; switched?: boolean } | undefined;
  let viewer: Viewer | undefined;
  let saving: Promise<void> | undefined;
  function loadViewer() {
    return saving ??= chrome.storage.local.get<{ xViewer?: Viewer }>("xViewer").then(data => { viewer = data.xViewer; });
  }

  function observe(tabId: number, kind: string, data: Data) {
    const { account } = data;
    if (account) {
      const handle = data.viewer?.id === account ? data.viewer.handle : undefined;
      saving = loadViewer().then(async () => {
        if (account === viewer?.id && (!handle || viewer.handle === handle)) return;
        viewer = { id: account, handle };
        await chrome.storage.local.set({ xViewer: viewer });
      }).catch(report);
    }

    const sync = active?.tabId === tabId ? active : undefined;
    const diagnostic = data as { evidence?: string; field?: string };
    if (sync && kind === "diagnostic" && diagnostic.evidence === "http_error" && current) current.error ??= diagnostic.field;
    send(kind, sync && kind === "list_read" ? { ...data, syncId: sync.syncId } : data);
    if (!sync || !account) return;
    const page = sync.page;
    if (account !== sync.account) sync.switched = true;
    if (kind === "folders" && page.list === "bookmarks") page.folders = data.folders!.map(({ id, name }) => ({ id, name }));
    if (kind === "list_read" && page.list === data.list && page.folderId === data.folderId &&
        data.firstPage === (page.pages.length === 0)) page.pages.push(data.postIds!);
    page.wake?.();
  }

  async function sync(trigger: "alarm" | "manual") {
    if (running) return;
    running = true;
    // Pages took up to 35 s in practice. An extension API call every 20 s keeps the worker
    // alive while it waits; Chrome otherwise stops it after 30 idle seconds.
    let alive: ReturnType<typeof setTimeout> | undefined;
    const keepAlive = () => {
      alive = setTimeout(() => { void chrome.runtime.getPlatformInfo().catch(() => {}); keepAlive(); }, 20_000);
    };
    keepAlive();
    const syncId = crypto.randomUUID();
    const startedAt = Date.now();
    const urls: string[] = [];
    const lists: ListSummary[] = [];
    let result = "empty";
    function failed(operation: string, field?: string) {
      result = "failed";
      send("diagnostic", { evidence: "sync_failed", operation, ...field ? { field } : {} });
    }
    // Name the operations the page did request, so a renamed or missing one shows in coverage.
    async function seen(tabId: number) {
      const [frame] = await chrome.scripting.executeScript({ target: { tabId }, world: "MAIN",
        func: () => (Reflect.get(window, Symbol.for("orisumi.x.seen")) as string[] | undefined)?.join("_") ?? "" })
        .catch(() => [undefined]) ?? [];
      // Coverage fields stop at 80 characters. Keep the latest names.
      const names = String(frame?.result || "none");
      return "seen_" + (names.length > 75 ? names.slice(-75) : names);
    }
    try {
      await loadViewer();
      const account = viewer;
      if (!account?.handle) { result = "skipped_no_account"; return; }
      const focused = await chrome.windows.getLastFocused({ windowTypes: ["normal"] }).catch(() => undefined);
      if (focused?.id === undefined || focused.incognito || focused.type !== "normal") { result = "skipped_no_window"; return; }

      const key = "xAnchors:" + account.id;
      const anchors = (await chrome.storage.local.get<Record<string, Record<string, string>>>(key))[key] ?? {};
      const targets: { list: List; url: string; folderId?: string; name?: string }[] = [
        { list: "bookmarks", url: "https://x.com/i/bookmarks" },
        { list: "likes", url: `https://x.com/${account.handle}/likes` },
        { list: "posts", url: `https://x.com/${account.handle}/with_replies` },
      ];
      for (const { list, url, folderId, name: folderName } of targets) {
        const page: Page = { list, folderId, pages: [] };
        const summary: ListSummary = { list, name: folderName, pages: 0, posts: 0, ok: false };
        lists.push(summary);
        current = summary;
        if (!active) {
          const tabId = (await chrome.tabs.create({ windowId: focused.id, active: false, url })).id!;
          active = { syncId, tabId, page, account: account.id };
          // Chrome may stop an idle worker mid-sync. The next start closes the tab left behind.
          await chrome.storage.session.set({ xSyncTab: tabId });
        } else {
          active.page = page;
          await chrome.tabs.update(active.tabId, { url });
        }
        urls.push(url);

        await waitFor(page, () => !!active?.switched || page.pages.length > 0 && (list !== "bookmarks" || !!page.folders), 45_000);
        if (active.switched) { summary.error = "account_switched"; failed(operations[list]); break; }
        if (list === "bookmarks") {
          if (!page.folders) {
            failed("BookmarkFoldersSlice");
            lists.push({ list: "folder", pages: 0, posts: 0, ok: false, error: "folders_unread" });
          }
          else {
            const folders = page.folders.map(({ id, name }) => ({
              list: "folder" as const, url: url + "/" + id, folderId: id, name,
            }));
            const planned = [...targets, ...folders].map(item => item.url);
            if (new TextEncoder().encode(JSON.stringify(planned)).byteLength > 64 * 1024) {
              send("diagnostic", { evidence: "delivery_rejected", operation: "sync", field: "urls" });
              result = "failed";
              break;
            }
            targets.splice(1, 0, ...folders);
          }
        }
        if (!page.pages.length) {
          summary.error ??= "timeout";
          failed(operations[list], await seen(active.tabId));
          continue;
        }

        const name = folderId ? "folder/" + folderId : list;
        const anchor = anchors[name];
        const reached = () => !!anchor && page.pages.some(ids => ids.includes(anchor));
        while (!reached() && page.pages.length < 5 && page.pages.at(-1)!.length) {
          const count = page.pages.length;
          // X renders asynchronously after the response. Background tabs may never
          // render enough to request another page, so bound the wait independently.
          const next = waitFor(page, () => !!active?.switched || page.pages.length > count, 5_000);
          void chrome.scripting.executeScript({ target: { tabId: active.tabId }, func: () => {
            setTimeout(() => window.scrollTo(0, document.documentElement.scrollHeight), 500);
          } }).catch(report);
          await next;
          if (active.switched || page.pages.length === count) break;
        }
        if (active.switched) { summary.error = "account_switched"; failed(operations[list]); break; }
        Object.assign(summary, { pages: page.pages.length, posts: page.pages.flat().length, ok: true });
        if (reached()) {
          if (result === "empty") result = "anchor_reached";
        } else if ((anchor || page.pages[0].length) && result !== "failed") result = "anchor_missing";
        if (page.pages[0].length) anchors[name] = page.pages[0][0];
        else delete anchors[name];
        await chrome.storage.local.set({ [key]: anchors });
      }
    } catch {
      failed("sync");
    } finally {
      const tabId = active?.tabId;
      if (tabId !== undefined) {
        await chrome.tabs.remove(tabId).catch(() => failed("sync"));
        await chrome.storage.session.remove("xSyncTab").catch(report);
      }
      active = undefined;
      const endedAt = Date.now();
      send("sync", { syncId, trigger, tabId, startedAt, endedAt, urls, result });
      const last: SyncSummary = { trigger, startedAt, endedAt, result, lists };
      await chrome.storage.local.set({ xLastSync: last }).catch(report);
      clearTimeout(alive);
      running = false;
    }
  }

  const lastSync = async () =>
    (await chrome.storage.local.get<{ xLastSync?: SyncSummary }>("xLastSync")).xLastSync;

  async function status() {
    await loadViewer();
    return { viewer, running, current: running ? current : undefined, last: await lastSync() };
  }

  return { observe, sync, status, lastSync };
}

export async function closeOrphanSync() {
  const { xSyncTab } = await chrome.storage.session.get<{ xSyncTab?: number }>("xSyncTab");
  if (xSyncTab === undefined) return;
  await chrome.tabs.remove(xSyncTab).catch(() => {});
  await chrome.storage.session.remove("xSyncTab");
}

// Static content scripts cover new documents. An extension update invalidates
// the old bridge on pages already open in Chrome.
export async function attachX() {
  const tabs = await chrome.tabs.query({ url: "https://x.com/*" });
  for (const tab of tabs) {
    if (tab.id === undefined || tab.incognito || tab.discarded) continue;
    const target = { tabId: tab.id };
    try {
      await chrome.scripting.executeScript({ target, files: ["x-bridge.js"] });
      await chrome.scripting.executeScript({ target, files: ["x-page.js"], world: "MAIN" });
    } catch { /* The tab may have navigated or closed. */ }
  }
}
