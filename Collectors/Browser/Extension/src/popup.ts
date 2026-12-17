/// <reference lib="dom" />
import type { Scope } from "./outbox.js";
import { $, ago, channel, channels, connection, dot, el, ringer, summary, time, type Status } from "./view.js";

// Reuse an open status page instead of piling up tabs.
async function openDetails(scope?: Scope) {
  const base = chrome.runtime.getURL("status.html");
  const url = base + (scope ? "#" + scope : "");
  const [open] = await chrome.tabs.query({ url: base + "*" });
  if (open?.id === undefined) await chrome.tabs.create({ url });
  else {
    await chrome.tabs.update(open.id, { url, active: true });
    if (open.windowId !== undefined) await chrome.windows.update(open.windowId, { focused: true });
  }
  window.close();
}

type Row = { dot: HTMLElement; small: HTMLElement; when: HTMLElement; progress: HTMLElement };
const rows = new Map<Scope, Row>();
const ring = ringer();
const syncButton = el("button", "quiet sync", "补读");
syncButton.addEventListener("click", async () => {
  syncButton.disabled = true;
  await chrome.runtime.sendMessage({ type: "x-sync" });
  await refresh();
});
for (const { scope, name } of channels) {
  const row: Row = { dot: el("span", "dot idle"), small: el("small"), when: el("span", "when"), progress: el("div", "progress") };
  const link = el("a", "channel", "", row.dot, el("div", "text", "", el("b", "", name), row.small), row.when, el("span", "chevron", "›"));
  link.setAttribute("href", "status.html#" + scope);
  link.addEventListener("click", event => { event.preventDefault(); void openDetails(scope); });
  row.progress.hidden = true;
  const item = el("li", "", "", link, row.progress);
  if (scope === "x") { item.classList.add("has-sync"); item.append(syncButton); }
  rows.set(scope, row);
  $("channels").append(item);
}

let reconnecting = false;
function render(status: Status) {
  const now = Date.now();
  const { dev, state, notice } = connection(status);
  $("instance").hidden = !dev;
  $("instance").textContent = status.instance?.toUpperCase() ?? "";
  $("state").className = "state" + (status.connected ? "" : " offline");
  $("stateText").textContent = state;
  $("notice").hidden = status.connected;
  $("notice").textContent = notice;
  // Skip the backoff once when the popup opens on a disconnected extension.
  if (!status.connected && !reconnecting) {
    reconnecting = true;
    void chrome.runtime.sendMessage({ type: "reconnect" });
  }

  let total = 0;
  for (const { scope } of channels) {
    const row = rows.get(scope)!;
    const data = channel(status, scope);
    const [text, tone] = summary(status, scope);
    row.small.textContent = text;
    row.small.className = tone === "bad" ? "bad" : "";
    row.when.textContent = scope === "x" ? "" : data?.lastConfirmedAt ? ago(data.lastConfirmedAt, now) : "—";
    const base = dot(status, tone);
    if (row.dot.dataset.base !== base) row.dot.className = row.dot.dataset.base = base;
    ring(scope, row.dot, data?.confirmed ?? 0);
    total += data?.confirmed ?? 0;
  }
  const x = rows.get("x")!;
  x.progress.hidden = !status.x.running;
  const known = !!status.x.viewer?.handle;
  syncButton.disabled = status.x.running || !known;
  syncButton.textContent = status.x.running ? "补读中" : "补读";
  syncButton.title = status.x.running ? "正在补读" : known ? "立即补读 X 的书签、点赞和帖子" : "先在普通窗口打开 x.com，认出账号后才能补读";

  const pending = status.connected && status.pending ? ` · 待发 ${status.pending.toLocaleString("zh-CN")} 条` : "";
  $("total").textContent = `${time(status.activity.startedAt)} 以来送达 ${total.toLocaleString("zh-CN")} 条${pending}`;
}

async function refresh() {
  const status = await chrome.runtime.sendMessage<object, Status | undefined>({ type: "status" });
  if (status) render(status);
}

$("details").addEventListener("click", event => { event.preventDefault(); void openDetails(); });
void refresh();
setInterval(() => void refresh(), 1000);
