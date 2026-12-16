/// <reference lib="dom" />
import type { ListSummary, SyncSummary } from "./x.js";

type Status = {
  instance?: string;
  connected: boolean;
  pending: number;
  x: { viewer?: { id: string; handle?: string }; running: boolean; current?: ListSummary; last?: SyncSummary;
    auto: boolean; nextAt?: number };
};

const $ = <T extends HTMLElement = HTMLElement>(id: string) => document.getElementById(id) as T;
const names: Record<string, string> = { bookmarks: "书签", likes: "点赞", posts: "帖子与回复", folder: "书签文件夹" };
const errors: Record<string, string> = {
  timeout: "超时", account_switched: "中途切换了账号", folders_unread: "列表读取失败",
  status_401: "未登录", status_403: "未登录", status_429: "被限流",
};
const reason = (error?: string) => error ? errors[error] ?? error.replace("status_", "HTTP ") : "失败";

function time(at: number) {
  const date = new Date(at);
  const clock = date.toLocaleTimeString("zh-CN", { hour: "2-digit", minute: "2-digit", hour12: false });
  const days = Math.round((new Date(date).setHours(0, 0, 0, 0) - new Date().setHours(0, 0, 0, 0)) / 86_400_000);
  const day = { [-1]: "昨天 ", 0: "", 1: "明天 " }[days] ?? `${date.getMonth() + 1}月${date.getDate()}日 `;
  return day + clock;
}

function outcome(last: SyncSummary) {
  if (last.result === "skipped_no_account") return ["已跳过（未认出账号）", "muted"];
  if (last.result === "skipped_no_window") return ["已跳过（没有普通窗口）", "muted"];
  if (last.result !== "failed") return ["完成", ""];
  return last.lists.some(item => item.ok) ? ["部分失败", "bad"] : ["失败", "bad"];
}

// Folders are many and alike. Show them as one line, naming only the failed ones.
function lines(lists: ListSummary[]): [string, string, boolean][] {
  const rows = lists.filter(item => item.list !== "folder")
    .map(item => [names[item.list], item.ok ? `${item.posts} 条` : reason(item.error), !item.ok] as [string, string, boolean]);
  const folders = lists.filter(item => item.list === "folder");
  const unread = folders.find(item => item.error === "folders_unread");
  if (unread) rows.splice(1, 0, [names.folder, reason(unread.error), true]);
  else if (folders.length) {
    const failed = folders.filter(item => !item.ok);
    const posts = folders.reduce((sum, item) => sum + item.posts, 0);
    rows.splice(1, 0, [`${folders.length} 个书签文件夹`,
      failed.length ? `${failed.map(item => item.name).join("、")} ${reason(failed[0].error)}` : `${posts} 条`, failed.length > 0]);
  }
  return rows;
}

let shown = "";
function render(status: Status) {
  const key = JSON.stringify(status);
  if (key === shown) return;
  shown = key;

  const dev = status.instance && status.instance !== "prod";
  $("instance").hidden = !dev;
  $("instance").textContent = status.instance?.toUpperCase() ?? "";
  $("state").className = "state" + (status.connected ? "" : " bad");
  $("stateText").textContent = status.connected ? "正在采集" : "未连接";
  const target = "本机 Orisumi" + (dev ? ` ${status.instance}` : "");
  $("notice").hidden = status.connected;
  $("notice").textContent = status.pending
    ? `没连上${target}。${status.pending} 条记录暂存在浏览器里，连上后补发。`
    : `没连上${target}，请确认它已启动。`;

  const { viewer, running, current, last, auto, nextAt } = status.x;
  const known = !!viewer?.handle;
  $("account").textContent = known ? "@" + viewer!.handle : "未认出账号";
  $("hint").hidden = known;
  $("progress").hidden = !running;
  $("current").textContent = current ? current.list === "folder" ? `书签文件夹「${current.name ?? ""}」` : names[current.list] : "";
  $("last").hidden = running || !last;
  if (last) {
    const [text, tone] = outcome(last);
    $("lastText").replaceChildren(time(last.endedAt) + " · ", Object.assign(document.createElement("span"), { className: tone, textContent: text }));
    $("lists").replaceChildren(...lines(last.lists).map(([name, value, failed]) => {
      const item = document.createElement("li");
      item.append(Object.assign(document.createElement("span"), { className: "muted", textContent: name }),
        Object.assign(document.createElement("span"), { className: failed ? "bad" : "", textContent: value }));
      return item;
    }));
  }
  $<HTMLInputElement>("auto").checked = auto;
  $("next").textContent = !auto ? "每 4 小时" : !known ? "认出账号后生效" : nextAt ? `下次 ${time(nextAt)}` : "";
  const button = $<HTMLButtonElement>("run");
  button.disabled = running || !known;
  button.textContent = running ? "补读中…" : "立即补读";
}

async function refresh() {
  const status = await chrome.runtime.sendMessage<object, Status | undefined>({ type: "status" });
  if (status) render(status);
}

$("run").addEventListener("click", async () => {
  $<HTMLButtonElement>("run").disabled = true;
  await chrome.runtime.sendMessage({ type: "x-sync" });
  await refresh();
});
$("auto").addEventListener("change", async event => {
  await chrome.runtime.sendMessage({ type: "x-auto", value: (event.target as HTMLInputElement).checked });
  await refresh();
});
void refresh();
setInterval(() => void refresh(), 1000);
