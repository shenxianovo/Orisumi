/// <reference lib="dom" />
import type { Scope } from "./outbox.js";
import { $, ago, badge, channel, channels, delivered, el, lines, listName, outcome, paintBadge, problem, renderHero, ringer, summary, time, type Status } from "./view.js";

type Card = { article: HTMLElement; badge: HTMLElement; when: HTMLElement; summary: HTMLElement; count: HTMLElement;
  bars: HTMLElement[]; axis: HTMLElement; problems: HTMLElement };
const cards = new Map<Scope, Card>();
const ring = ringer();

// X: the sync result and controls. B站: the endpoints seen so far.
const sync = {
  progress: el("div", "progress"), state: el("p"), lists: el("ul"),
  auto: Object.assign(el("input", "switch"), { type: "checkbox" }), next: el("small"), run: el("button", "button press", "立即补读"),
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
  const card: Card = { article: el("article"), badge: badge(scope), when: el("span", "when"), summary: el("p"), count: el("b"),
    bars: Array.from({ length: 60 }, () => el("span", "none")), axis: el("span"), problems: el("dl", "problems") };
  const delivery = el("div", "", "",
    el("div", "head", "", card.badge, el("div", "", "", el("h3", "", name), el("p", "", about)), card.when),
    el("div", "line", "", card.summary, card.count),
    el("div", "bars", "", ...card.bars), el("div", "axis", "", card.axis, el("span", "", "现在")), card.problems);
  card.article.id = scope;
  if (!site) card.article.append(delivery);
  else {
    card.article.className = "wide";
    const extra = scope === "x"
      ? el("div", "well", "", el("h4", "", "列表补读"), sync.progress, sync.state, sync.lists,
        el("div", "controls", "", el("label", "", "", sync.auto, el("span", "", "每 4 小时自动补读", sync.next)), sync.run))
      : el("div", "well", "", el("h4", "", "已发现的接口"), endpoints);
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

const entry = (name: string, value: string, bad = false) => [el("dt", "", name), el("dd", bad ? "bad" : "", value)];

function render(status: Status) {
  const now = Date.now();
  const dev = renderHero(status);
  for (const code of document.querySelectorAll(".cli")) code.textContent = dev ? "orisumi-dev" : "orisumi";

  // Extension and receiver are built together; show one version unless they differ.
  const item = (name: string, value: string, bad = false) => el("div", "", "", ...entry(name, value, bad));
  const versions = !status.receiverVersion || status.receiverVersion === status.extensionVersion
    ? [item("版本", status.extensionVersion ?? "未知")]
    : [item("扩展版本", status.extensionVersion ?? "未知", true), item("接收端版本", status.receiverVersion, true)];
  $("facts").replaceChildren(item("已送达", `${delivered(status).toLocaleString("zh-CN")} 条`), item("待发", `${status.pending.toLocaleString("zh-CN")} 条`, status.pending > 0),
    item("统计起点", time(status.activity.startedAt)), ...versions);

  const minute = Math.floor(now / 60_000);
  for (const { scope } of channels) {
    const card = cards.get(scope)!;
    const data = channel(status, scope);
    card.summary.textContent = summary(status, scope, "page")[0];
    card.count.textContent = `已送达 ${(data?.confirmed ?? 0).toLocaleString("zh-CN")} 条`;
    card.when.textContent = data?.lastConfirmedAt ? `${ago(data.lastConfirmedAt, now)}送达` : "暂无送达";
    paintBadge(card.badge, status, scope);
    ring(scope, card.badge, data?.confirmed ?? 0);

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

    card.problems.replaceChildren(
      ...data?.rejected ? entry("被拒收", `${data.rejected} 条 · ${ago(data.lastRejectedAt!, now)}`) : [],
      ...data?.failure ? entry("读取失败", `${ago(data.failure.at, now)} · ${data.failure.message}`) : []);
    card.problems.className = "problems" + (problem(status, scope) ? "" : " past");
    card.problems.hidden = !card.problems.childElementCount;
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
  endpoints.className = "endpoints" + (names.length ? " found" : "");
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
