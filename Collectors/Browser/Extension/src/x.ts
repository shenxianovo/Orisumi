import { report } from "./browser-connection.js";
import type { Send, SitePolicy, SyncQueue } from "./sync.js";

type Viewer = { id: string; handle?: string };
type Audience = "replies" | "quotes" | "likers" | "retweeters";
type List = "bookmarks" | "folder" | "likes" | "posts" | "reposts" | "following" | "followers" | Audience;
type Target = { list: List; url: string; folderId?: string; name?: string; postId?: string };
type Metrics = { likes?: number; reposts?: number; replies?: number; quotes?: number };
type Check = { postId: string; list: Audience; count: number; checked: number; depth: number };
type Data = {
  account?: string;
  action?: string;
  viewer?: Viewer;
  folders?: { id: string; name?: string }[];
  list?: List;
  folderId?: string;
  firstPage?: boolean;
  postIds?: string[];
  postId?: string;
  detailId?: string;
  quoteId?: string;
  end?: boolean;
  partial?: boolean;
  users?: Viewer[];
  posts?: { id: string; articleText?: string; articleTooLarge?: boolean;
    content?: { author?: Viewer; retweetOfId?: string; metrics?: Metrics; articleText?: string } }[];
};

const operations = { bookmarks: "Bookmarks", folder: "BookmarkFolderTimeline", likes: "Likes",
  posts: "UserTweetsAndReplies", reposts: "UserRepostsTimeline", following: "Following", followers: "Followers",
  likers: "Favoriters", retweeters: "Retweeters", replies: "TweetDetail", quotes: "SearchTimeline" };
const paths = { replies: "", quotes: "/quotes", likers: "/likes", retweeters: "/retweets" };
const maxAutoPages = 30;

const policy: SitePolicy = {
  stopOn(kind, signal) {
    if (signal.evidence === "http_error" && signal.field === "status_429") return { error: signal.field };
    // The bridge still delivered the page when it dropped an oversized article.
    if (kind === "diagnostic" && signal.evidence === "delivery_rejected" &&
        !(signal.field === "articleText" && signal.bytes !== undefined)) return { error: "delivery_failed" };
  },
  scrollTimeoutMs: 12_000,
  scroll: () => {
    const bottom = () => window.scrollTo(0, document.documentElement.scrollHeight);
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
  },
};

// Only schedule lists for posts observed as our own. A changed count takes priority,
// but visit unchanged ones in rotation as well: a like can be replaced by another.
function schedule(checks: Record<string, Check>, account: string, data: Data) {
  for (const { id, content } of data.posts ?? []) {
    if (content?.author?.id !== account || content.retweetOfId || !content.metrics) continue;
    const { replies, quotes, likes: likers, reposts: retweeters } = content.metrics;
    const counts = { replies, quotes, likers, retweeters };
    for (const list of Object.keys(counts) as Audience[]) {
      const count = counts[list];
      if (count == null) continue;
      const key = list + "/" + id;
      if (!count) delete checks[key];
      else if (checks[key]?.count !== count) checks[key] = { postId: id, list, count, checked: 0, depth: 5 };
    }
  }
}

function pageIds(target: Target, kind: string, data: Data) {
  if (kind === "people" && data.list === target.list && data.postId === target.postId)
    return data.users?.map(user => user.id);
  if (kind === "list_read" && data.list === target.list && data.folderId === target.folderId)
    return data.postIds;
  if (kind === "page" && target.postId && (target.list === "replies" && data.detailId === target.postId ||
      target.list === "quotes" && data.quoteId === target.postId)) return data.posts?.map(post => post.id);
}

export function xCapture(send: Send, queue: SyncQueue, missingArticles: (account: string) => Promise<string[]>) {
  let viewer: Viewer | undefined;
  let article: { id: string; account: string } | undefined;
  let saving: Promise<void> | undefined;
  let audience: { key: string; checks: Record<string, Check> } | undefined;
  async function targetsFor(account: string) {
    const key = "xAudience:" + account;
    if (audience?.key === key) return audience;
    const stored = await chrome.storage.local.get<Record<string, Record<string, Check>>>(key);
    return audience = { key, checks: stored[key] ?? {} };
  }
  function loadViewer() {
    return saving ??= chrome.storage.local.get<{ xViewer?: Viewer }>("xViewer").then(data => { viewer = data.xViewer; });
  }

  function observe(tabId: number, kind: string, data: Data, observedAt: number) {
    const { account } = data;
    // Only the receiver's chosen article may bypass the normal relationship filter.
    if (kind === "page" || kind === "list_read") for (const post of data.posts ?? [])
      if (post.articleText !== undefined && (post.id !== article?.id || article.account !== account || !queue.owns(tabId)))
        delete post.articleText;
    if (account) {
      const handle = data.viewer?.id === account ? data.viewer.handle : undefined;
      saving = loadViewer().then(async () => {
        if (kind === "action" && data.action === "delete" && data.postId) {
          const { key, checks } = await targetsFor(account);
          for (const list of Object.keys(paths)) delete checks[list + "/" + data.postId];
          await chrome.storage.local.set({ [key]: checks });
        }
        if (account === viewer?.id && (!handle || viewer.handle === handle)) return;
        viewer = { id: account, handle };
        await chrome.storage.local.set({ xViewer: viewer });
      }).catch(report);
    }
    site.observe(tabId, kind, data, observedAt);
  }

  // Name the operations the page did request, so a renamed or missing one shows in coverage.
  async function seen(tabId: number) {
    const [frame] = await chrome.scripting.executeScript({ target: { tabId }, world: "MAIN",
      func: () => (Reflect.get(window, Symbol.for("orisumi.x.seen.v4")) as string[] | undefined)?.join("_") ?? "" })
      .catch(() => [undefined]) ?? [];
    // Coverage fields stop at 80 characters. Keep the latest names.
    const names = String(frame?.result || "none");
    return "seen_" + (names.length > 75 ? names.slice(-75) : names);
  }

  const site = queue.site<Data>("x", send, policy, async run => {
    await loadViewer();
    const account = viewer;
    if (!await run.start(account?.handle ? account.id : undefined) || !account) return;
    const key = "xAnchors:" + account.id;
    const depthKey = "xDepth:" + account.id;
    const { key: checkKey, checks } = await targetsFor(account.id);
    const saved = (await chrome.storage.local.get<Record<string, Record<string, string[] | string>>>(key))[key] ?? {};
    const anchors: Record<string, string[]> = {};
    let migrated = false;
    for (const [name, value] of Object.entries(saved)) {
      if (typeof value === "string") {
        anchors[name] = [value];
        migrated = true;
      } else anchors[name] = value;
    }
    if (migrated) await chrome.storage.local.set({ [key]: anchors });
    const depths = (await chrome.storage.local.get<Record<string, Record<string, number>>>(depthKey))[depthKey] ?? {};
    const profile = "https://x.com/" + account.handle;
    const targets: Target[] = [
      { list: "bookmarks", url: "https://x.com/i/bookmarks" },
      { list: "likes", url: profile + "/likes" },
      { list: "posts", url: profile + "/all" },
      { list: "reposts", url: profile + "/reposts" },
      { list: "following", url: profile + "/following" },
      { list: "followers", url: profile + "/followers" },
    ];

    async function read(target: Target, check?: Check) {
      const { list, url, folderId } = target;
      const name = folderId ? "folder/" + folderId : list;
      const head = anchors[name] ?? [];
      let lastMatch = -1;
      const limit = run.deep ? Infinity : Math.min(maxAutoPages, check?.depth ?? depths[name] ?? 5);
      const summary = run.summary(list, target.name);
      let folders: Data["folders"];
      const ids = new Set<string>();
      let ended = false, connected = false, stalled = false, incomplete = false;
      await run.open(url, (kind, data) => {
        if (kind === "folders" && list === "bookmarks") folders = data.folders;
        if ((kind === "page" || kind === "list_read") && !check) schedule(checks, account!.id, data);
        const page = pageIds(target, kind, data);
        if (!page || data.firstPage !== (summary.pages === 0) || ended || stalled) return;
        const before = ids.size;
        incomplete ||= data.partial === true;
        for (const id of page) {
          if (ids.has(id)) continue;
          ids.add(id);
          if (!run.deep && !check) {
            // Re-liked posts and older thread parents can reappear near the top.
            const index = head.indexOf(id);
            if (index >= 0 && (head.length === 1 || lastMatch >= 0 && index === lastMatch + 1)) connected = true;
            lastMatch = index;
          }
        }
        summary.pages++;
        summary.posts = ids.size;
        ended = data.end === true;
        stalled = !ended && ids.size === before;
      });
      await run.wait(() => summary.pages > 0 && (list !== "bookmarks" || !!folders));
      if (list === "bookmarks") {
        if (!folders) {
          run.fail("BookmarkFoldersSlice");
          run.lists.push({ list: "folder", pages: 0, posts: 0, ok: false, error: "folders_unread" });
        } else {
          const extra = folders.map(({ id, name }) => ({
            list: "folder" as const, url: url + "/" + id, folderId: id, name,
          }));
          targets.splice(1, 0, ...extra);
        }
      }
      if (!summary.pages) {
        summary.error ??= "timeout";
        run.fail(operations[list], await seen(run.tabId));
        return;
      }
      while (!ended && !connected && !stalled && summary.pages < limit) {
        const count = summary.pages;
        await run.scroll(() => summary.pages > count);
        stalled ||= summary.pages === count;
      }
      summary.ok = !incomplete && (ended || connected);
      if (!summary.ok) {
        summary.error ??= stalled ? "stalled" : "partial";
        if (run.result !== "failed") run.result = "anchor_missing";
        // The site owns its cursor. Reopen at the top next time with enough room to cross the gap.
        if (!run.deep) {
          const depth = Math.min(maxAutoPages, Math.max(limit, summary.pages + 5));
          if (check) check.depth = depth;
          else depths[name] = depth;
        }
      } else {
        if (run.result === "empty" && ids.size) run.result = "anchor_reached";
        if (check) check.depth = 5;
        else {
          delete depths[name];
          if (ids.size) anchors[name] = [...ids].slice(0, 20);
          else delete anchors[name];
        }
      }
      if (!check) await chrome.storage.local.set({ [key]: anchors, [depthKey]: depths });
    }

    for (const target of targets) await read(target);
    const pending = Object.values(checks).sort((a, b) => a.checked - b.checked);
    await chrome.storage.local.set({ [checkKey]: checks });
    for (const check of pending.slice(0, run.deep ? 24 : 4)) {
      const { postId, list } = check;
      if (!checks[list + "/" + postId]) continue;
      await read({ list, postId, name: postId, url: profile + "/status/" + postId + paths[list] }, check);
      check.checked = Date.now();
      await chrome.storage.local.set({ [checkKey]: checks });
    }

    const ids = await missingArticles(account.id);
    if (!ids.length) return;
    // Rotate past inaccessible articles rather than letting them occupy every slot.
    const cursor = "xLastArticle:" + account.id;
    const last = (await chrome.storage.local.get<Record<string, string>>(cursor))[cursor];
    // IDs are decimal strings in descending order. The last success is no longer in the list.
    const start = last ? Math.max(0, ids.findIndex(id => id.length < last.length || id.length === last.length && id < last)) : 0;
    for (const id of [...ids.slice(start), ...ids.slice(0, start)].slice(0, 4)) {
      const summary = run.summary("article", id);
      article = { id, account: account.id };
      try {
        await run.open("https://x.com/i/status/" + id, (kind, data) => {
          const target = kind === "page" && data.posts?.find(p => p.id === id);
          if (!target) return;
          if (target.articleTooLarge) summary.error = "article_too_large";
          if (!(target.content?.articleText ?? target.articleText)?.trim()) return;
          summary.pages = summary.posts = 1;
          summary.ok = true;
        });
        await run.wait(() => summary.ok || summary.error === "article_too_large");
      } finally { article = undefined; }
      if (!summary.ok) summary.error ??= "article_missing";
      await chrome.storage.local.set({ [cursor]: id });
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
