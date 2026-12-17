/// <reference lib="dom" />
import type { Scope } from "./outbox.js";
import { $, ago, channel, channels, connection, dot, el, lines, listName, outcome, ringer, summary, time, type Status } from "./view.js";

type Card = { article: HTMLElement; dot: HTMLElement; when: HTMLElement; summary: HTMLElement; bars: HTMLElement[];
  axis: HTMLElement; stats: HTMLElement };
const cards = new Map<Scope, Card>();
const ring = ringer();

// X: the sync result and controls. B站: the endpoints seen so far.
const sync = {
  progress: el("div", "progress"), state: el("p"), lists: el("ul"),
  auto: Object.assign(el("input"), { type: "checkbox" }), next: el("span", "muted"), run: el("button", "", "立即补读"),
};
sync.run.addEventListener("click", async () => {
  sync.run.disabled = true;
  await chrome.runtime.sendMessage({ type: "x-sync" });
  await refresh();
});
sync.auto.addEventListener("change", async () => {
  await chrome.runtime.sendMessage({ type: "x-auto", value: sync.auto.checked });
  await refresh();
});
const endpoints = el("div", "endpoints");

for (const { scope, name, about } of channels) {
  const site = scope === "x" || scope === "bilibili";
  const card: Card = { article: el("article"), dot: el("span", "dot idle"), when: el("span", "when"), summary: el("p", "summary"),
    bars: Array.from({ length: 60 }, () => el("span", "none")), axis: el("span"), stats: el("dl") };
  const delivery = el("div", "", "",
    el("h2", "", "", card.dot, document.createTextNode(name), el("small", "", about), card.when),
    card.summary, el("div", "bars", "", ...card.bars), el("div", "axis", "", card.axis, el("span", "", "现在")), card.stats);
  card.article.id = scope;
  if (!site) card.article.append(delivery);
  else {
    card.article.className = "wide";
    const extra = scope === "x"
      ? el("div", "extra", "", el("b", "", "列表补读"), sync.progress, sync.state, sync.lists,
        el("div", "controls", "", el("label", "", "", sync.auto, document.createTextNode("本机自动补读（每 4 小时）")), sync.next), sync.run)
      : el("div", "extra", "", el("b", "", "已发现的接口"), endpoints);
    card.article.append(delivery, extra);
  }
  cards.set(scope, card);
  $(site ? "sites" : "browser").append(card.article);
}

// Highlight the card the popup pointed at, then let it fade.
function flash() {
  const card = cards.get(location.hash.slice(1) as Scope)?.article;
  if (!card) return;
  card.scrollIntoView({ block: "start" });
  card.classList.remove("flash");
  void card.offsetWidth;
  card.classList.add("flash");
}
addEventListener("hashchange", flash);

function stat(name: string, value: string, bad = false) {
  return [el("dt", "", name), el("dd", bad ? "bad" : "", value)];
}

function render(status: Status) {
  const now = Date.now();
  const { dev, state, notice } = connection(status);
  $("instance").hidden = !dev;
  $("instance").textContent = status.instance?.toUpperCase() ?? "";
  $("state").className = "state" + (status.connected ? "" : " offline");
  $("stateText").textContent = state;
  $("notice").hidden = status.connected;
  $("notice").textContent = notice;
  $("since").textContent = time(status.activity.startedAt);
  for (const code of document.querySelectorAll(".cli")) code.textContent = dev ? "orisumi-dev" : "orisumi";

  // Extension and receiver are built together; show one version unless they differ.
  const item = (name: string, value: string, bad = false) => el("div", "", "", el("span", "", name), el("b", bad ? "bad" : "", value));
  const versions = !status.receiverVersion || status.receiverVersion === status.extensionVersion
    ? [item("版本", status.extensionVersion ?? "未知")]
    : [item("扩展版本", status.extensionVersion ?? "未知", true), item("接收端版本", status.receiverVersion, true)];
  $("connection").replaceChildren(item("待发", `${status.pending.toLocaleString("zh-CN")} 条`, status.pending > 0),
    item("统计起点", time(status.activity.startedAt)), ...versions);

  const minute = Math.floor(now / 60_000);
  for (const { scope } of channels) {
    const card = cards.get(scope)!;
    const data = channel(status, scope);
    const [text, tone] = summary(status, scope, "page");
    card.summary.textContent = text;
    card.summary.className = "summary" + (tone === "bad" ? " bad" : "");
    card.when.textContent = data?.lastConfirmedAt ? `${ago(data.lastConfirmedAt, now)}送达` : "暂无送达";
    const base = dot(status, tone);
    if (card.dot.dataset.base !== base) card.dot.className = card.dot.dataset.base = base;
    ring(scope, card.dot, data?.confirmed ?? 0);

    // Low traffic should not fill the chart: scale to at least 5 per minute.
    const counts = card.bars.map((_, i) => data?.minutes[minute - 59 + i] ?? 0);
    const sum = counts.reduce((a, b) => a + b, 0);
    const peak = Math.max(...counts);
    const max = Math.max(5, peak);
    card.bars.forEach((bar, i) => {
      bar.className = counts[i] ? "" : "none";
      bar.style.height = counts[i] ? `${Math.max(6, Math.round(counts[i] / max * 100))}%` : "";
      bar.title = `${time((minute - 59 + i) * 60_000)} · ${counts[i]} 条`;
    });
    card.axis.textContent = sum ? `近 1 小时 ${sum.toLocaleString("zh-CN")} 条 · 最多 ${peak} 条/分` : "近 1 小时没有送达";

    const rows = stat("已送达", `${(data?.confirmed ?? 0).toLocaleString("zh-CN")} 条`);
    if (data?.rejected) rows.push(...stat("被拒收", `${data.rejected} 条 · ${ago(data.lastRejectedAt!, now)}`, true));
    if (data?.failure) rows.push(...stat("读取失败", `${ago(data.failure.at, now)} · ${data.failure.message}`, true));
    card.stats.replaceChildren(...rows);
  }

  const { viewer, running, current, last, auto, nextAt } = status.x;
  const known = !!viewer?.handle;
  sync.progress.hidden = !running;
  sync.lists.hidden = running || !last;
  if (running) sync.state.replaceChildren(el("span", "muted", `正在补读${current ? listName(current) : ""}…`));
  else if (!known) sync.state.replaceChildren(el("span", "muted", "在普通窗口打开并登录 x.com，认出账号后即可补读。"));
  else if (!last) sync.state.replaceChildren(el("span", "muted", "还没有补读过。"));
  else {
    const [text, tone] = outcome(last);
    sync.state.replaceChildren(el("span", "muted", `上次${last.trigger === "manual" ? "手动" : "自动"}补读 `),
      document.createTextNode(time(last.endedAt) + " · "), el("span", tone === "bad" ? "bad" : "", text));
    sync.lists.replaceChildren(...lines(last.lists).map(([name, value, failed]) =>
      el("li", "", "", el("span", "muted", name), el("span", failed ? "bad" : "", value))));
  }
  sync.auto.checked = auto;
  sync.next.textContent = !auto ? "已关闭" : !known ? "认出账号后生效" : nextAt ? `下次 ${time(nextAt)}` : "";
  sync.run.disabled = running || !known;
  sync.run.textContent = running ? "补读中…" : "立即补读";

  const names = status.bilibili.endpoints;
  endpoints.replaceChildren(...(names.length ? names.map(name => el("div", "", name)) : [el("span", "", "打开 B站页面后，这里列出页面请求过的接口。")]));
}

let first = true;
async function refresh() {
  const status = await chrome.runtime.sendMessage<object, Status | undefined>({ type: "status" });
  if (!status) return;
  render(status);
  if (first) { first = false; flash(); }
}
void refresh();
setInterval(() => void refresh(), 1000);
