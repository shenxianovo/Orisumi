import { Link } from "@tanstack/react-router"
import { scaleLinear } from "d3-scale"
import { cellOf } from "./calendar"
import {
  addDays, assistant, dateRange, duration, promptsOf, sources, weekdayName,
  type Device, type Metric, type OverviewRow,
} from "./data"

export const gutter = 64

// One lane per source above the calendar, by week. The lane of the shown metric stands out; a click shows its metric.
export function CoverageBand({
  rows, from, to, devices, metric, onMetric,
}: {
  rows: OverviewRow[]; from: string; to: string; devices: Set<string>; metric: Metric; onMetric: (m: Metric) => void
}) {
  const weeks = cellOf(from, to).col + 1
  return (
    <div className="space-y-[3px]">
      <div className="text-[11px] text-stone-500" style={{ marginLeft: gutter }}>各来源采集覆盖（按周）</div>
      {sources.map((source) => {
        const days = rows.filter((r) => devices.has(r.device) && r.date >= from && r.date <= to && source.has(r)).map((r) => r.date)
        const marked = new Set(days.map((d) => cellOf(from, d).col))
        const unique = [...new Set(days)].sort()
        const current = source.metric === metric
        return (
          <button key={source.key} type="button" onClick={() => onMetric(source.metric)}
            title={unique.length ? `${source.label}：${unique[0]} 至 ${unique.at(-1)}，${unique.length} 天有记录` : `${source.label}：这段时间没有记录`}
            className="flex items-center text-left">
            <span className={`flex-none pr-2 text-right text-[11px] leading-none ${current ? "font-medium text-stone-900" : "text-stone-500"}`}
              style={{ width: gutter }}>{source.label}</span>
            <span className="relative h-[5px] flex-none bg-stone-100" style={{ width: weeks * 14 }}>
              {[...marked].map((col) => (
                <span key={col} className={`absolute top-0 h-full w-3 ${current ? "bg-sky-600" : "bg-sky-300"}`} style={{ left: col * 14 }} />
              ))}
            </span>
          </button>
        )
      })}
    </div>
  )
}

const idleParts = [
  { key: "agent_running", label: "Agent 在跑", color: "#c4b5fd" },
  { key: "audio_playing", label: "有声音", color: "#fcd34d" },
  { key: "in_vr", label: "VR 中", color: "#f9a8d4" },
] as const

type Desktop = NonNullable<OverviewRow["desktop"]>

function idleNote(d: Desktop) {
  const parts = idleParts.filter((p) => d.idle_while[p.key] >= 60_000).map((p) => `${p.label} ${duration(d.idle_while[p.key])}`)
  return parts.length ? `（其中 ${parts.join("、")}）` : ""
}

function desktopLine(d: Desktop) {
  return [
    `活跃 ${duration(d.active_ms)}`,
    d.remote_ms >= 60_000 ? `远控另一台 ${duration(d.remote_ms)}` : "",
    `idle ${duration(d.idle_ms)}${idleNote(d)}`,
  ].filter(Boolean).join(" · ")
}

function Legend() {
  const swatch = (color: string) => <i className="mr-1 inline-block size-2.5 align-[-1px]" style={{ background: color }} />
  return (
    <div className="flex flex-wrap items-center gap-x-3 gap-y-1 text-xs text-stone-600">
      <span>{swatch("#059669")}活跃</span>
      <span>{swatch("#6ee7b7")}远控另一台</span>
      <span className="text-stone-400">|</span>
      <span className="text-stone-500">没碰键鼠时：</span>
      {idleParts.map((p) => <span key={p.key}>{swatch(p.color)}{p.label}</span>)}
      <span>{swatch("#e7e5e4")}纯空闲</span>
    </div>
  )
}

const hour = 3_600_000

// Active first, idle faded after it. Folding cuts only plain idle beyond two hours; idle with something going on stays whole.
function bar(d: Desktop, folded: boolean) {
  const accompanied = idleParts.reduce((s, p) => s + d.idle_while[p.key], 0)
  const plain = Math.max(0, d.idle_ms - accompanied)
  const shownPlain = folded ? Math.min(plain, 2 * hour) : plain
  const segments = [
    { ms: d.active_ms, fill: "#059669" },
    { ms: d.remote_ms, fill: "#6ee7b7" },
    ...idleParts.map((p) => ({ ms: d.idle_while[p.key], fill: p.color })),
    { ms: shownPlain, fill: "#e7e5e4" },
  ]
  return { segments, total: segments.reduce((s, x) => s + x.ms, 0), hidden: plain - shownPlain }
}

export function Trend({
  rows, devices, names, folded, selected, onSelect,
}: {
  rows: OverviewRow[]; devices: Set<string>; names: Map<string, Device>; folded: boolean; selected: string | null; onSelect: (date: string) => void
}) {
  const shown = rows.filter((r) => r.desktop && devices.has(r.device))
    .sort((a, b) => a.date.localeCompare(b.date) || (names.get(a.device)?.short ?? "").localeCompare(names.get(b.device)?.short ?? ""))
  const bars = shown.map((r) => ({ row: r, ...bar(r.desktop!, folded) }))
  const max = Math.max(...bars.map((b) => b.total), hour)
  const label = 176
  const plot = 600
  const width = label + plot + 150
  const scale = scaleLinear().domain([0, max]).range([0, plot])
  const step = Math.max(1, Math.ceil(max / hour / 6)) * hour
  const ticks = Array.from({ length: Math.floor(max / step) + 1 }, (_, i) => i * step)
  let y = 18
  const placed = bars.map((b, i) => {
    if (i > 0 && b.row.date !== bars[i - 1].row.date) y += 6
    const at = y
    y += 16
    return { ...b, y: at, first: i === 0 || b.row.date !== bars[i - 1].row.date }
  })
  return (
    <div className="space-y-2">
      <Legend />
      <svg viewBox={`0 0 ${width} ${y + 4}`} className="block w-full" role="list" aria-label="每天每台设备的活跃与 idle">
        {ticks.map((t) => (
          <g key={t} transform={`translate(${label + scale(t)} 0)`}>
            <line y1={12} y2={y} stroke="#f5f5f4" />
            <text y={9} fontSize={10} textAnchor="middle" fill="#a8a29e">{t / hour} 小时</text>
          </g>
        ))}
        {placed.map(({ row, segments, hidden, y: top, first }) => {
          const d = row.desktop!
          const name = names.get(row.device)?.short ?? row.device
          const active = row.date === selected
          let left = 0
          return (
            <g key={row.date + row.device} transform={`translate(0 ${top})`} role="listitem"
              className="group cursor-pointer" onClick={() => onSelect(row.date)}>
              <rect x={0} y={-2} width={width} height={16} fill={active ? "#fef3c7" : "transparent"} className="group-hover:fill-stone-100" />
              <text x={0} y={10} fontSize={11} fill="#57534e">{first ? `${row.date.slice(5)} ${weekdayName(row.date)}` : ""}</text>
              <text x={label - 6} y={10} fontSize={11} fill="#57534e" textAnchor="end">{name.length > 13 ? `${name.slice(0, 12)}…` : name}</text>
              {segments.map((s, i) => {
                const x = scale(left)
                left += s.ms
                return s.ms > 0 ? <rect key={i} x={label + x} y={1} width={Math.max(0.5, scale(left) - x)} height={10} fill={s.fill} /> : null
              })}
              {hidden > 0 && (
                <>
                  <path d={`M${label + scale(left) + 2} 12 l4 -12 M${label + scale(left) + 5} 12 l4 -12`} stroke="#a8a29e" />
                  <text x={label + scale(left) + 13} y={10} fontSize={10} fill="#78716c">+{duration(hidden)} 空闲</text>
                </>
              )}
              <title>{`${row.date} ${names.get(row.device)?.name ?? row.device}：${desktopLine(d)}`}</title>
            </g>
          )
        })}
      </svg>
    </div>
  )
}

function Line({ label, children }: { label: string; children: React.ReactNode }) {
  return (
    <div className="flex gap-3">
      <span className="w-16 flex-none text-stone-400">{label}</span>
      <div className="min-w-0 flex-1">{children}</div>
    </div>
  )
}

export function DayDetail({
  date, rows, devices, names, from, to, onSelect,
}: {
  date: string; rows: OverviewRow[]; devices: Set<string>; names: Map<string, Device>; from: string; to: string
  onSelect: (date: string | null) => void
}) {
  const list = rows.filter((r) => r.date === date && devices.has(r.device))
    .sort((a, b) => Number(names.get(b.device)?.thisHost) - Number(names.get(a.device)?.thisHost))
  const step = (n: number) => {
    const next = addDays(date, n)
    return next >= from && next <= to ? () => onSelect(next) : undefined
  }
  const nav = "rounded border border-stone-200 px-2 py-0.5 text-sm enabled:hover:border-stone-400 disabled:opacity-40"
  return (
    <div className="space-y-3">
      <div className="flex items-center gap-2">
        <h3 className="mr-auto font-medium">{date} {weekdayName(date)}</h3>
        <button type="button" className={nav} disabled={!step(-1)} onClick={step(-1)}>← 前一天</button>
        <button type="button" className={nav} disabled={!step(1)} onClick={step(1)}>后一天 →</button>
        <Link to="/raw" search={{ view: "fields", where: [], day: date }} className={nav}>原始数据</Link>
        <button type="button" className={nav} onClick={() => onSelect(null)}>收起</button>
      </div>
      {list.length === 0 && <p className="text-sm text-stone-500">所选设备这天没有任何记录。</p>}
      <div className="grid gap-3 md:grid-cols-2">
        {list.map((r) => {
          const device = names.get(r.device)
          const browser = r.browser && [
            r.browser.visits ? `访问 ${r.browser.visits}` : "",
            r.browser.downloads ? `下载 ${r.browser.downloads}` : "",
            r.browser.bookmarks_added ? `加书签 ${r.browser.bookmarks_added}` : "",
            r.browser.bookmarks_used ? `用书签 ${r.browser.bookmarks_used}` : "",
          ].filter(Boolean).join(" · ")
          return (
            <section key={r.device} className="space-y-1 rounded border border-stone-200 p-3 text-sm">
              <h4 className="mb-1 font-medium text-stone-700" title={device?.name}>
                {device?.short ?? r.device}
                {device?.thisHost && <span className="ml-2 rounded bg-stone-100 px-1.5 text-xs font-normal text-stone-500">本机</span>}
              </h4>
              {r.desktop && (
                <>
                  <Line label="时长">{desktopLine(r.desktop)}</Line>
                  <Line label="键鼠">
                    按键 {r.desktop.key_presses.toLocaleString()} · 点击 {r.desktop.mouse_presses.toLocaleString()} · 切换应用 {r.desktop.app_switches.toLocaleString()}
                  </Line>
                  <Line label="常用应用">
                    <span className="flex flex-wrap gap-x-3 gap-y-0.5">
                      {r.desktop.apps.map((a) => (
                        <span key={a.app_id ?? a.app} className="whitespace-nowrap">
                          {(a.app ?? a.app_id ?? "").replace(/\.exe$/i, "")} <span className="text-stone-500">{duration(a.active_ms)}</span>
                        </span>
                      ))}
                    </span>
                  </Line>
                </>
              )}
              {r.agents && (
                <Line label="助手">
                  {Object.entries(r.agents).map(([k, a]) => `${assistant(k)} ${a.prompts} 条（${a.sessions} 个会话）`).join(" · ")}
                </Line>
              )}
              {browser && <Line label="浏览器">{browser}</Line>}
              {r.vrchat && (
                <Line label="VRChat">{duration(r.vrchat.game_ms)} · {r.vrchat.worlds} 个世界 · 同场 {r.vrchat.players} 人</Line>
              )}
            </section>
          )
        })}
      </div>
    </div>
  )
}

type Card = { title: string; value: string; note: string; date?: string }

export function Stats({ rows, devices, from, to, onSelect }: {
  rows: OverviewRow[]; devices: Set<string>; from: string; to: string; onSelect: (date: string) => void
}) {
  const mine = rows.filter((r) => devices.has(r.device))
  const total = (f: (r: OverviewRow) => number) => mine.reduce((s, r) => s + f(r), 0)
  const days = (f: (r: OverviewRow) => boolean) => new Set(mine.filter(f).map((r) => r.date)).size
  const peak = (f: (r: OverviewRow) => number) => {
    const m = new Map<string, number>()
    for (const r of mine) m.set(r.date, (m.get(r.date) ?? 0) + f(r))
    const top = [...m].sort((a, b) => b[1] - a[1])[0]
    return top && top[1] > 0 ? { date: top[0], value: top[1] } : undefined
  }
  const short = (date: string) => (date.slice(0, 4) === to.slice(0, 4) ? date.slice(5) : date)
  const cards: Card[] = []
  const missing: string[] = []

  const deskDays = days((r) => !!r.desktop)
  if (deskDays) {
    const active = peak((r) => r.desktop?.active_ms ?? 0)
    const keys = peak((r) => r.desktop?.key_presses ?? 0)
    const switches = peak((r) => r.desktop?.app_switches ?? 0)
    const keyTotal = total((r) => r.desktop?.key_presses ?? 0)
    const switchTotal = total((r) => r.desktop?.app_switches ?? 0)
    cards.push(
      { title: "累计活跃", value: duration(total((r) => r.desktop?.active_ms ?? 0)), note: `桌面采集 ${deskDays} 天 · 最忙 ${active ? `${short(active.date)}（${duration(active.value)}）` : "—"}`, date: active?.date },
      { title: "累计按键", value: `${keyTotal.toLocaleString()} 次`, note: `日均 ${Math.round(keyTotal / deskDays).toLocaleString()} · 最多 ${keys ? `${keys.value.toLocaleString()}（${short(keys.date)}）` : "—"}`, date: keys?.date },
      { title: "切换应用", value: `${switchTotal.toLocaleString()} 次`, note: `日均 ${Math.round(switchTotal / deskDays).toLocaleString()} · 点击 ${total((r) => r.desktop?.mouse_presses ?? 0).toLocaleString()} 次 · 最多 ${switches ? short(switches.date) : "—"}`, date: switches?.date },
    )
    const agentIdle = total((r) => r.desktop?.idle_while.agent_running ?? 0)
    const audioIdle = total((r) => r.desktop?.idle_while.audio_playing ?? 0)
    if (agentIdle + audioIdle > 0)
      cards.push({ title: "没碰键鼠时", value: `Agent 在跑 ${duration(agentIdle)}`, note: `有声音在放 ${duration(audioIdle)} · 各设备分别计` })
  } else missing.push("桌面")

  const promptDays = [...new Set(mine.filter((r) => r.agents).map((r) => r.date))].sort()
  if (promptDays.length) {
    const top = peak(promptsOf)
    const bySource = new Map<string, number>()
    for (const r of mine) for (const [k, a] of Object.entries(r.agents ?? {})) bySource.set(k, (bySource.get(k) ?? 0) + a.prompts)
    cards.push({
      title: "助手提示", value: `${total(promptsOf).toLocaleString()} 条`,
      note: `${[...bySource].sort((a, b) => b[1] - a[1]).map(([k, n]) => `${assistant(k)} ${n.toLocaleString()}`).join(" · ")} · 最多 ${top ? `${top.value}（${short(top.date)}）` : "—"}`,
      date: top?.date,
    })
    const set = new Set(promptDays)
    let best = { length: 0, end: "" }
    let run = 0
    for (const d of dateRange(promptDays[0], promptDays.at(-1)!)) {
      run = set.has(d) ? run + 1 : 0
      if (run > best.length) best = { length: run, end: d }
    }
    cards.push({ title: "最长连续和助手说话", value: `${best.length} 天`, note: `${short(addDays(best.end, 1 - best.length))} 至 ${short(best.end)}（只算这段时间内）`, date: best.end })
  } else missing.push("助手")

  const visits = total((r) => r.browser?.visits ?? 0)
  const downloads = total((r) => r.browser?.downloads ?? 0)
  const bookmarks = total((r) => r.browser?.bookmarks_added ?? 0)
  if (visits) cards.push({ title: "网页访问", value: `${visits.toLocaleString()} 次`, note: `下载 ${downloads} · 加书签 ${bookmarks}` })
  else if (downloads + bookmarks) {
    const top = peak((r) => r.browser?.downloads ?? 0)
    cards.push({ title: "下载和书签", value: `下载 ${downloads} · 书签 ${bookmarks}`, note: `浏览记录还没采集 · 下载最多 ${top ? short(top.date) : "—"}`, date: top?.date })
  }
  if (!visits) missing.push("网页访问")

  const vrDays = days((r) => !!r.vrchat)
  if (vrDays) cards.push({ title: "VRChat", value: duration(total((r) => r.vrchat?.game_ms ?? 0)), note: `${vrDays} 天 · 启动 ${total((r) => r.vrchat?.launches ?? 0)} 次` })

  return (
    <div className="space-y-2">
      <div className="grid grid-cols-2 gap-3 md:grid-cols-3">
        {cards.map((c) => {
          const body = (
            <>
              <div className="text-xs text-stone-500">{c.title}</div>
              <div className="text-lg font-medium tabular-nums">{c.value}</div>
              <div className="text-xs text-stone-500">{c.note}{c.date && <span className="text-sky-600"> ↗</span>}</div>
            </>
          )
          return c.date ? (
            <button key={c.title} type="button" onClick={() => onSelect(c.date!)}
              className="cursor-pointer rounded border border-stone-200 p-3 text-left hover:border-stone-500">{body}</button>
          ) : <div key={c.title} className="rounded border border-stone-200 p-3">{body}</div>
        })}
      </div>
      {missing.length > 0 && (
        <p className="text-xs text-stone-500">{from} 至 {to} 没有采集：{missing.join("、")}。</p>
      )}
    </div>
  )
}
