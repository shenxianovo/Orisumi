/// <reference lib="dom" />
import type { Activity, Channel } from "./activity.js";
import type { Scope } from "./outbox.js";
import type { ListSummary, SyncSummary } from "./sync.js";

// Shared by the popup and the status page. Counts start when Chrome opens or the extension updates.
export type Status = {
  instance?: string;
  extensionIdentity: string | null;
  receiverIdentity?: string;
  connected: boolean;
  pending: number;
  activity: Activity;
  open: { windows?: number; tabs?: number; downloads?: number; bookmarks?: number };
  bilibili: SyncState & { account?: string };
  x: SyncState & { viewer?: { id: string; handle?: string } };
};
type SyncState = { running: boolean; current?: ListSummary; last?: SyncSummary; auto: boolean; nextAt?: number };
export type Tone = "ok" | "idle" | "bad";

export const channels: { scope: Scope; name: string; about: string }[] = [
  { scope: "tabs", name: "标签与窗口", about: "变化时记，每分钟核对一次" },
  { scope: "history", name: "浏览记录", about: "每分钟从浏览器历史读一次新访问" },
  { scope: "downloads", name: "下载", about: "变化时记，每 5 分钟核对一次" },
  { scope: "bookmarks", name: "书签", about: "变化时记，每 5 分钟核对一次" },
  { scope: "x", name: "X", about: "记下浏览时的操作，可定时补读列表" },
  { scope: "bilibili", name: "B站", about: "记下播放和操作，可定时补读列表" },
];

export const $ = <T extends HTMLElement = HTMLElement>(id: string) => document.getElementById(id) as T;
export function el<K extends keyof HTMLElementTagNameMap>(tag: K, className = "", text = "", ...children: Node[]) {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (text) node.textContent = text;
  node.append(...children);
  return node;
}

// The X mark is filled; the others are strokes.
const icons: Record<Scope, string> = {
  tabs: `<rect x="3" y="4" width="18" height="16" rx="3"/><path d="M3 9.5h18M10 4v5.5"/>`,
  history: `<path d="M3 12a9 9 0 1 0 3-6.7L3 8"/><path d="M3 3v5h5M12 7.5V12l3 2"/>`,
  downloads: `<path d="M12 4v11M7 10.5l5 5 5-5M5 20h14"/>`,
  bookmarks: `<path d="M6 5.5A1.5 1.5 0 0 1 7.5 4h9A1.5 1.5 0 0 1 18 5.5V20l-6-4-6 4z"/>`,
  x: `<path fill="currentColor" stroke="none" d="M18.244 2.25h3.308l-7.227 8.26 8.502 11.24H16.17l-5.214-6.817L4.99 21.75H1.68l7.73-8.835L1.254 2.25H8.08l4.713 6.231Zm-1.161 17.52h1.833L7.084 4.126H5.117Z"/>`,
  bilibili: `<rect x="3" y="7" width="18" height="13" rx="3.5"/><path d="m8 3.5 2.5 3.5M16 3.5 13.5 7M8.5 12.5v2M15.5 12.5v2"/>`,
};
export function badge(scope: Scope) {
  const node = el("span", "badge idle");
  node.innerHTML = `<svg viewBox="0 0 24 24" aria-hidden="true">${icons[scope]}</svg>`;
  return node;
}

export function time(at: number) {
  const date = new Date(at);
  const clock = date.toLocaleTimeString("zh-CN", { hour: "2-digit", minute: "2-digit", hour12: false });
  const days = Math.round((new Date(date).setHours(0, 0, 0, 0) - new Date().setHours(0, 0, 0, 0)) / 86_400_000);
  const day = { [-1]: "昨天 ", 0: "", 1: "明天 " }[days] ?? `${date.getMonth() + 1}月${date.getDate()}日 `;
  return day + clock;
}

export function ago(at: number, now = Date.now()) {
  const seconds = Math.max(0, Math.round((now - at) / 1000));
  if (seconds < 10) return "刚刚";
  if (seconds < 60) return `${seconds} 秒前`;
  if (seconds < 3600) return `${Math.floor(seconds / 60)} 分钟前`;
  return time(at);
}

function connection(status: Status) {
  const dev = !!status.instance && status.instance !== "prod";
  const target = "本机 Orisumi" + (dev ? ` ${status.instance}` : "");
  return {
    dev,
    state: status.connected ? "已连接" : "未连接",
    notice: status.connected ? "" : status.pending
      ? `未连上${target}，${status.pending.toLocaleString("zh-CN")} 条暂存待发，连上后自动补发。`
      : `未连上${target}，请确认它已启动。`,
  };
}

// What each site calls its account, lists and favorites.
export type Site = "x" | "bilibili";
const texts: Record<Site, { home: string; reads: string; folder: string; lists: Record<string, string> }> = {
  x: { home: "x.com", reads: "X 的书签、点赞、帖子、关注、粉丝、互动和文章正文", folder: "书签文件夹",
    lists: { bookmarks: "书签", likes: "点赞", posts: "帖子与回复", reposts: "转帖", following: "关注", followers: "粉丝",
      likers: "点赞者", retweeters: "转帖者", replies: "帖子详情", quotes: "引用", article: "文章正文" } },
  bilibili: { home: "B站", reads: "B站的观看历史、点赞、投币、追番、关注和收藏夹", folder: "收藏夹",
    lists: { history: "观看历史", likes: "最近点赞", coins: "最近投币", seasons: "追番追剧", followings: "关注", folders: "收藏夹目录" } },
};
export const isSite = (scope: Scope): scope is Site => scope in texts;
export function account(status: Status, site: Site) {
  if (site === "bilibili") return status.bilibili.account && "UID " + status.bilibili.account;
  return status.x.viewer?.handle && "@" + status.x.viewer.handle;
}
export const unknownAccount = (site: Site) => `在普通窗口打开并登录${site === "x" ? " x.com" : " B站"}，认出账号后即可补读。`;
export const reads = (site: Site) => texts[site].reads;

const errors: Record<string, string> = {
  article_missing: "未读到正文", article_too_large: "正文超过 100 KiB",
  stalled: "翻页停滞，保留上次位置", partial: "尚未读完", tab_closed: "已关闭补读页", delivery_failed: "数据投递失败",
  timeout: "超时", account_switched: "中途切换了账号", folders_unread: "列表读取失败", invisible: "不可见",
  risk_blocked: "被风控拦下", schema_broken: "格式变了", status_401: "未登录", status_403: "未登录", status_429: "被限流",
};
const reason = (error?: string) => error ? errors[error] ?? error.replace("status_", "HTTP ") : "失败";
export const listName = (site: Site, item: ListSummary) =>
  item.list === "folder" ? `${texts[site].folder}「${item.name ?? ""}」` : [texts[site].lists[item.list], item.name].filter(Boolean).join(" ");

export function outcome(last: SyncSummary): [string, Tone] {
  switch (last.result) {
    case "skipped_no_account": return ["已跳过：未认出账号", "idle"];
    case "skipped_no_window": return ["已跳过：没有普通窗口", "idle"];
    case "anchor_missing": return ["部分列表未读完", "idle"];
    case "risk_blocked": return ["被风控拦下，本轮已停", "bad"];
    case "failed": return last.lists.some(item => item.ok) ? ["部分失败", "bad"] : ["失败", "bad"];
    default: return last.lists.some(item => item.list === "article" && !item.ok) ? ["部分文章未读到正文", "idle"] : ["完成", "ok"];
  }
}

// Folders are many and alike. Show them as one line, naming each failed one with its reason.
export function lines(site: Site, lists: ListSummary[]): [string, string, boolean][] {
  const { folder } = texts[site];
  const rows = lists.filter(item => item.list !== "folder" && !(item.list === "folders" && item.ok))
    .map(item => [listName(site, item), item.ok ? `${item.posts} 条` :
      (site === "x" && item.pages ? `${item.pages} 页 · ${item.posts} 条 · ` : "") + reason(item.error),
      !item.ok && item.error !== "invisible"] as [string, string, boolean]);
  const folders = lists.filter(item => item.list === "folder");
  const unread = folders.find(item => item.error === "folders_unread");
  const at = site === "x" ? 1 : rows.length;
  if (unread) rows.splice(at, 0, [folder, reason(unread.error), true]);
  else if (folders.length) {
    const failed = folders.filter(item => !item.ok);
    const posts = folders.reduce((sum, item) => sum + item.posts, 0);
    rows.splice(at, 0, [`${folders.length} 个${folder}`,
      failed.length ? failed.map(item => `${item.name ?? ""}${reason(item.error)}`).join("、") : `${posts} 条`, failed.length > 0]);
  }
  return rows;
}

// The top card, the same on both pages.
export function renderHero(status: Status) {
  const { dev, state, notice } = connection(status);
  $("hero").classList.toggle("offline", !status.connected);
  $("instance").hidden = !dev;
  $("instance").textContent = status.instance?.toUpperCase() ?? "";
  $("state").textContent = state;
  $("notice").hidden = status.connected;
  $("notice").textContent = notice;
  return dev;
}

export const delivered = (status: Status) => channels.reduce((sum, { scope }) => sum + (channel(status, scope)?.confirmed ?? 0), 0);
export const channel = (status: Status, scope: Scope): Channel | undefined => status.activity.channels[scope];
const recentRejection = (data?: Channel, now = Date.now()) => (data?.lastRejectedAt ?? 0) > now - 3600_000;

// What needs attention right now. Rejections stop counting after an hour.
export function problem(status: Status, scope: Scope): string | undefined {
  const data = channel(status, scope);
  if (data?.failure) return `读取失败：${data.failure.message}`;
  if (recentRejection(data)) return `被拒收 ${data!.rejected} 条，最近 ${ago(data!.lastRejectedAt!)}`;
}

// One line on what a channel sees. A site's line in the status page leaves the sync result to the sync block.
export function summary(status: Status, scope: Scope, place: "popup" | "page"): [string, Tone] {
  const data = channel(status, scope);
  const { open } = status;
  switch (scope) {
    case "tabs":
      return open.tabs === undefined ? ["等待首次核对", "idle"] : [`${open.windows} 个窗口 · ${open.tabs} 个标签`, "ok"];
    case "history": {
      const range = data?.range;
      if (!range) return ["等待首次读取", "idle"];
      if (range.direction === "backfill") return [`正在补读更早的历史 · 上一段 ${range.visits} 次访问`, "ok"];
      return [range.visits ? `上一次读到 ${range.visits} 次新访问` : "上一次没有新访问", "ok"];
    }
    case "downloads":
      return open.downloads === undefined ? ["等待首次核对", "idle"] : [open.downloads ? `下载列表 ${open.downloads} 条` : "下载列表为空", "ok"];
    case "bookmarks":
      return open.bookmarks === undefined ? ["等待首次核对", "idle"] : [`${open.bookmarks.toLocaleString("zh-CN")} 个书签`, "ok"];
    case "x": case "bilibili": {
      const name = account(status, scope);
      if (!name) return [`打开 ${texts[scope].home} 以认出账号`, "idle"];
      const { running, current, last } = status[scope];
      if (running) return [`正在补读${current ? listName(scope, current) : ""} · ${name}`, "ok"];
      if (!last || place === "page") return [name, "ok"];
      const [text, tone] = outcome(last);
      return [`${time(last.endedAt)} ${text} · ${name}`, tone];
    }
  }
}

// Offline keeps problems marked: a channel problem stays visible while deliveries wait.
export function paintBadge(node: HTMLElement, status: Status, scope: Scope) {
  const tone = problem(status, scope) ? "bad" : summary(status, scope, "popup")[1];
  const base = "badge " + (tone === "bad" ? "bad" : !status.connected || tone === "idle" ? "idle" : "ok");
  // Leave an unchanged class alone so a running ring finishes.
  if (node.dataset.base !== base) node.className = node.dataset.base = base;
}

// Ring a channel's badge when it has new confirmed deliveries, at most once every few seconds.
export function ringer() {
  const seen = new Map<string, { count: number; at: number }>();
  return (key: string, node: HTMLElement, count: number) => {
    const last = seen.get(key);
    const now = Date.now();
    if (last && count > last.count && now - last.at > 2500) {
      node.classList.remove("ring");
      void node.offsetWidth;
      node.classList.add("ring");
      seen.set(key, { count, at: now });
    } else seen.set(key, { count: last && count > last.count && now - last.at <= 2500 ? last.count : count, at: last?.at ?? 0 });
  };
}
