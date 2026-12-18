import { report } from "./browser-connection.js";
import type { Send, SyncQueue } from "./sync.js";

type Viewer = { id: string; handle?: string };
type List = "bookmarks" | "folder" | "likes" | "posts" | "reposts";
type Data = {
  account?: string;
  viewer?: Viewer;
  folders?: { id: string; name?: string }[];
  list?: List;
  folderId?: string;
  firstPage?: boolean;
  postIds?: string[];
};

const operations = { bookmarks: "Bookmarks", folder: "BookmarkFolderTimeline", likes: "Likes",
  posts: "UserTweetsAndReplies", reposts: "UserRepostsTimeline" };

export function xCapture(send: Send, queue: SyncQueue) {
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
    site.observe(tabId, kind, data);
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

  const site = queue.site<Data>("x", send, async run => {
    await loadViewer();
    const account = viewer;
    if (!await run.start(account?.handle ? account.id : undefined) || !account) return;
    const key = "xAnchors:" + account.id;
    const anchors = (await chrome.storage.local.get<Record<string, Record<string, string>>>(key))[key] ?? {};
    const targets: { list: List; url: string; folderId?: string; name?: string }[] = [
      { list: "bookmarks", url: "https://x.com/i/bookmarks" },
      { list: "likes", url: `https://x.com/${account.handle}/likes` },
      { list: "posts", url: `https://x.com/${account.handle}/all` },
      { list: "reposts", url: `https://x.com/${account.handle}/reposts` },
    ];
    for (const { list, url, folderId, name: folderName } of targets) {
      let folders: Data["folders"];
      const pages: string[][] = [];
      const summary = run.summary(list, folderName);
      await run.open(url, (kind, data) => {
        if (kind === "folders" && list === "bookmarks") folders = data.folders;
        if (kind === "list_read" && list === data.list && folderId === data.folderId &&
            data.firstPage === (pages.length === 0)) pages.push(data.postIds!);
      });
      await run.wait(() => pages.length > 0 && (list !== "bookmarks" || !!folders));
      if (list === "bookmarks") {
        if (!folders) {
          run.fail("BookmarkFoldersSlice");
          run.lists.push({ list: "folder", pages: 0, posts: 0, ok: false, error: "folders_unread" });
        } else {
          const extra = folders.map(({ id, name }) => ({
            list: "folder" as const, url: url + "/" + id, folderId: id, name,
          }));
          if (!run.checkUrls([...targets, ...extra].map(item => item.url))) return;
          targets.splice(1, 0, ...extra);
        }
      }
      if (!pages.length) {
        summary.error ??= "timeout";
        run.fail(operations[list], await seen(run.tabId));
        continue;
      }

      const name = folderId ? "folder/" + folderId : list;
      const anchor = anchors[name];
      const reached = () => !!anchor && pages.some(ids => ids.includes(anchor));
      while (!reached() && pages.length < 5 && pages.at(-1)!.length) {
        const count = pages.length;
        await run.scroll(() => pages.length > count);
        if (pages.length === count) break;
      }
      Object.assign(summary, { pages: pages.length, posts: pages.flat().length, ok: true });
      if (reached()) {
        if (run.result === "empty") run.result = "anchor_reached";
      } else if ((anchor || pages[0].length) && run.result !== "failed") run.result = "anchor_missing";
      if (pages[0].length) anchors[name] = pages[0][0];
      else delete anchors[name];
      await chrome.storage.local.set({ [key]: anchors });
    }
  });

  async function status() {
    await loadViewer();
    return { viewer, ...await site.status() };
  }
  return { ...site, observe, status };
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
