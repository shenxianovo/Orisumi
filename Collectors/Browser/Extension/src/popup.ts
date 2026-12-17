/// <reference lib="dom" />
import type { Scope } from "./outbox.js";
import { $, ago, badge, channel, channels, delivered, el, paintBadge, problem, renderHero, ringer, summary, time, type Status, type Tone } from "./view.js";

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

type Row = { badge: HTMLElement; small: HTMLElement; when: HTMLElement; progress: HTMLElement };
const rows = new Map<Scope, Row>();
const ring = ringer();
const syncButton = el("button", "button tonal press sync", "补读");
syncButton.addEventListener("click", async () => {
  syncButton.disabled = true;
  await chrome.runtime.sendMessage({ type: "x-sync" });
  await refresh();
});
for (const { scope, name } of channels) {
  const row: Row = { badge: badge(scope), small: el("small"), when: el("span", "when"), progress: el("div", "progress") };
  const link = el("a", "channel press", "", row.badge, el("div", "text", "", el("b", "", name), row.small), row.when);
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
  renderHero(status);
  // Skip the backoff once when the popup opens on a disconnected extension.
  if (!status.connected && !reconnecting) {
    reconnecting = true;
    void chrome.runtime.sendMessage({ type: "reconnect" });
  }

  for (const { scope } of channels) {
    const row = rows.get(scope)!;
    const data = channel(status, scope);
    const trouble = problem(status, scope);
    const [text, tone]: [string, Tone] = trouble ? [trouble, "bad"] : summary(status, scope, "popup");
    row.small.textContent = row.small.title = text;
    row.small.className = tone === "bad" ? "bad" : "";
    row.when.textContent = scope === "x" ? "" : data?.lastConfirmedAt ? ago(data.lastConfirmedAt, now) : "—";
    paintBadge(row.badge, status, scope);
    ring(scope, row.badge, data?.confirmed ?? 0);
  }
  const x = rows.get("x")!;
  x.progress.hidden = !status.x.running;
  const known = !!status.x.viewer?.handle;
  syncButton.disabled = status.x.running || !known;
  syncButton.textContent = status.x.running ? "补读中" : "补读";
  syncButton.title = status.x.running ? "正在补读" : known ? "立即补读 X 的书签、点赞和帖子" : "先在普通窗口打开 x.com，认出账号后才能补读";

  const pending = status.connected && status.pending ? ` · 待发 ${status.pending.toLocaleString("zh-CN")} 条` : "";
  $("total").textContent = delivered(status).toLocaleString("zh-CN");
  $("since").textContent = `条已送达 · ${time(status.activity.startedAt)} 起${pending}`;
}

async function refresh() {
  const status = await chrome.runtime.sendMessage<object, Status | undefined>({ type: "status" });
  if (status) render(status);
}

$("details").addEventListener("click", event => { event.preventDefault(); void openDetails(); });
void refresh();
setInterval(() => void refresh(), 1000);
