/// <reference lib="dom" />
import type { Scope } from "./outbox.js";
import { $, account, ago, badge, channel, channels, delivered, el, isSite, lines, listName, outcome, paintBadge, problem, renderHero, ringer, summary, time, unknownAccount, type Site, type Status } from "./view.js";

type Card = { article: HTMLElement; badge: HTMLElement; when: HTMLElement; summary: HTMLElement; count: HTMLElement;
  bars: HTMLElement[]; axis: HTMLElement; problems: HTMLElement };
const cards = new Map<Scope, Card>();
const ring = ringer();

// The last sync and its controls, one block per site.
function syncBlock(site: Site) {
  const progress = el("div", "progress"), state = el("p"), list = el("ul"), next = el("small");
  const auto = Object.assign(el("input", "switch"), { type: "checkbox" }), run = el("button", "button press", "立即补读");
  run.addEventListener("click", async () => {
    run.disabled = true;
    await chrome.runtime.sendMessage({ type: site + "-sync" });
    await refresh();
  });
  auto.addEventListener("change", async () => {
    await chrome.runtime.sendMessage({ type: site + "-auto", value: auto.checked });
    await refresh();
  });
  const node = el("div", "well", "", el("h4", "", "列表补读"), progress, state, list,
    el("div", "controls", "", el("label", "", "", auto, el("span", "", "每 4 小时自动补读", next)), run));
  const deep = el("button", "button press", "从头翻到底");
  if (site === "x") {
    node.append(el("div", "controls", "", el("small", "", "在新标签页从头补读，请保持它在前台。每轮最多查 24 个互动列表。"), deep));
    deep.addEventListener("click", async () => {
      deep.disabled = true;
      await chrome.runtime.sendMessage({ type: "x-deep" });
      await refresh();
    });
  }

  function render(status: Status) {
    const { running, current, last, auto: on, nextAt } = status[site];
    const known = !!account(status, site);
    progress.hidden = !running;
    list.hidden = running || !last;
    if (running) state.replaceChildren(el("span", "muted", `正在补读${current ? listName(site, current) : ""}…`));
    else if (!known) state.replaceChildren(el("span", "muted", unknownAccount(site)));
    else if (!last) state.replaceChildren(el("span", "muted", "还没有补读过。"));
    else {
      const [text, tone] = outcome(last);
      state.replaceChildren(el("span", "muted", `上次${last.trigger === "manual" ? "手动" : "自动"}补读 `),
        document.createTextNode(time(last.endedAt) + " · "), el("span", tone === "bad" ? "bad" : "", text));
      list.replaceChildren(...lines(site, last.lists).map(([name, value, failed]) =>
        el("li", "", "", el("span", "muted", name), el("span", failed ? "bad" : "", value))));
    }
    auto.checked = on;
    next.textContent = !on ? "已关闭" : !known ? "认出账号后生效" : nextAt ? `下次 ${time(nextAt)}` : "";
    run.disabled = deep.disabled = running || !known;
    run.textContent = running ? "补读中…" : "立即补读";
  }
  return { node, render };
}
const syncs: ReturnType<typeof syncBlock>[] = [];

for (const { scope, name, about } of channels) {
  const card: Card = { article: el("article"), badge: badge(scope), when: el("span", "when"), summary: el("p"), count: el("b"),
    bars: Array.from({ length: 60 }, () => el("span", "none")), axis: el("span"), problems: el("dl", "problems") };
  const delivery = el("div", "", "",
    el("div", "head", "", card.badge, el("div", "", "", el("h3", "", name), el("p", "", about)), card.when),
    el("div", "line", "", card.summary, card.count),
    el("div", "bars", "", ...card.bars), el("div", "axis", "", card.axis, el("span", "", "现在")), card.problems);
  card.article.id = scope;
  if (!isSite(scope)) card.article.append(delivery);
  else {
    card.article.className = "wide";
    const sync = syncBlock(scope);
    syncs.push(sync);
    card.article.append(delivery, sync.node);
  }
  cards.set(scope, card);
  $(isSite(scope) ? "sites" : "browser").append(card.article);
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

  // Compare the full build identities even though the summary only shows a short hash.
  const item = (name: string, value: string, bad = false) => el("div", "", "", ...entry(name, value, bad));
  const versions = !status.receiverIdentity || status.receiverIdentity === status.extensionIdentity
    ? [item("构建", status.extensionIdentity?.slice(0, 8) ?? "未知")]
    : [item("扩展构建", status.extensionIdentity ?? "未知", true), item("接收端构建", status.receiverIdentity, true)];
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

  for (const sync of syncs) sync.render(status);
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
