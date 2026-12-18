/// <reference lib="dom" />
import type { Scope } from "./outbox.js";
import { $, account, ago, badge, channel, channels, delivered, el, isSite, paintBadge, problem, reads, renderHero, ringer, summary, time, unknownAccount, type Site, type Status, type Tone } from "./view.js";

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
const syncButtons = new Map<Site, HTMLButtonElement>();
function syncButton(site: Site) {
  const button = el("button", "button tonal press sync", "补读");
  button.addEventListener("click", async () => {
    button.disabled = true;
    await chrome.runtime.sendMessage({ type: site + "-sync" });
    await refresh();
  });
  syncButtons.set(site, button);
  return button;
}
for (const { scope, name } of channels) {
  const row: Row = { badge: badge(scope), small: el("small"), when: el("span", "when"), progress: el("div", "progress") };
  const link = el("a", "channel press", "", row.badge, el("div", "text", "", el("b", "", name), row.small), row.when);
  link.setAttribute("href", "status.html#" + scope);
  link.addEventListener("click", event => { event.preventDefault(); void openDetails(scope); });
  row.progress.hidden = true;
  const item = el("li", "", "", link, row.progress);
  if (isSite(scope)) { item.classList.add("has-sync"); item.append(syncButton(scope)); }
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
    row.when.textContent = isSite(scope) ? "" : data?.lastConfirmedAt ? ago(data.lastConfirmedAt, now) : "—";
    paintBadge(row.badge, status, scope);
    ring(scope, row.badge, data?.confirmed ?? 0);
  }
  for (const [site, button] of syncButtons) {
    const { running } = status[site];
    const known = !!account(status, site);
    rows.get(site)!.progress.hidden = !running;
    button.disabled = running || !known;
    button.textContent = running ? "补读中" : "补读";
    button.title = running ? "正在补读" : known ? "立即补读 " + reads(site) : unknownAccount(site);
  }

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
