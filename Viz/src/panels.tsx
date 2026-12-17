import { scaleLinear } from "d3-scale"
import { cellOf } from "./calendar"
import {
  addDays, assistant, dateRange, duration, promptsOf, sources, told, typed, weekdayName,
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
      <div className="text-[11px] text-muted" style={{ marginLeft: gutter }}>各来源采集情况（按周）</div>
      {sources.map((source) => {
        const days = rows.filter((r) => devices.has(r.device) && r.date >= from && r.date <= to && source.has(r)).map((r) => r.date)
        const marked = new Set(days.map((d) => cellOf(from, d).col))
        const unique = [...new Set(days)].sort()
        const current = source.metric === metric
        return (
          <button key={source.key} type="button" onClick={() => onMetric(source.metric)}
            title={unique.length ? `${source.label}：${unique[0]} 至 ${unique.at(-1)}，共 ${unique.length} 天（点击切换日历指标）` : `${source.label}：此时段无记录`}
            className="flex items-center text-left">
            <span className={`flex-none pr-2 text-right text-[11px] leading-none ${current ? "font-medium text-ink" : "text-muted"}`}
              style={{ width: gutter }}>{source.label}</span>
            <span className="relative h-[5px] flex-none bg-level-0" style={{ width: weeks * 14 }}>
              {[...marked].map((col) => (
                <span key={col} className={`absolute top-0 h-full w-3 ${current ? "bg-accent" : "bg-level-2"}`} style={{ left: col * 14 }} />
              ))}
            </span>
          </button>
        )
      })}
    </div>
  )
}

const idleParts = [
  { key: "agent_running", label: "Agent 运行中", color: "var(--agent)" },
  { key: "audio_playing", label: "播放音频", color: "var(--audio)" },
  { key: "in_vr", label: "在 VR 中", color: "var(--vr)" },
] as const

type Desktop = NonNullable<OverviewRow["desktop"]>

function idleNote(d: Desktop) {
  const parts = idleParts.filter((p) => d.idle_while[p.key] >= 60_000).map((p) => `${p.label} ${duration(d.idle_while[p.key])}`)
  return parts.length ? `（其中 ${parts.join("、")}）` : ""
}

function desktopLine(d: Desktop) {
  return [
    told(d) && `活跃 ${duration(d.active_ms)}`,
    d.remote_ms >= 60_000 ? `远控其他设备 ${duration(d.remote_ms)}` : "",
    told(d) && `空闲 ${duration(d.idle_ms)}${idleNote(d)}`,
    d.unknown_ms >= 60_000 ? `无法判断是否活跃 ${duration(d.unknown_ms)}` : "",
  ].filter(Boolean).join(" · ")
}

function Legend() {
  const swatch = (color: string) => <i className="mr-1 inline-block size-2.5 align-[-1px]" style={{ background: color }} />
  return (
    <div className="flex flex-wrap items-center gap-x-3 gap-y-1 text-xs text-muted">
      <span>{swatch("var(--accent)")}活跃</span>
      <span>{swatch("var(--level-2)")}远控其他设备</span>
      <span className="text-muted">|</span>
      <span className="text-muted">空闲：</span>
      {idleParts.map((p) => <span key={p.key}>{swatch(p.color)}{p.label}</span>)}
      <span>{swatch("var(--idle)")}纯空闲</span>
      <span><i className="bg-hatch mr-1 inline-block size-2.5 align-[-1px]" />无法判断是否活跃</span>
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
    { ms: d.active_ms, fill: "var(--accent)" },
    { ms: d.remote_ms, fill: "var(--level-2)" },
    ...idleParts.map((p) => ({ ms: d.idle_while[p.key], fill: p.color })),
    { ms: shownPlain, fill: "var(--idle)" },
    { ms: d.unknown_ms, fill: "url(#unknown)" },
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
      <svg viewBox={`0 0 ${width} ${y + 4}`} className="block w-full" role="list" aria-label="每日各设备桌面时长">
        <pattern id="unknown" width="3" height="3" patternUnits="userSpaceOnUse" patternTransform="rotate(45)"><rect width="1.2" height="3" fill="var(--app-other)" /></pattern>
        {ticks.map((t) => (
          <g key={t} transform={`translate(${label + scale(t)} 0)`}>
            <line y1={12} y2={y} stroke="var(--well)" />
            <text y={9} fontSize={10} textAnchor="middle" fill="var(--muted)">{t / hour} 小时</text>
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
              <rect x={0} y={-2} width={width} height={16} fill={active ? "var(--hero)" : "transparent"} className="group-hover:fill-well" />
              <text x={0} y={10} fontSize={11} fill="var(--ink)">{first ? `${row.date.slice(5)} ${weekdayName(row.date)}` : ""}</text>
              <text x={label - 6} y={10} fontSize={11} fill="var(--ink)" textAnchor="end">{name.length > 13 ? `${name.slice(0, 12)}…` : name}</text>
              {segments.map((s, i) => {
                const x = scale(left)
                left += s.ms
                return s.ms > 0 ? <rect key={i} x={label + x} y={1} width={Math.max(0.5, scale(left) - x)} height={10} fill={s.fill} /> : null
              })}
              {hidden > 0 && (
                <>
                  <path d={`M${label + scale(left) + 2} 12 l4 -12 M${label + scale(left) + 5} 12 l4 -12`} stroke="var(--muted)" />
                  <text x={label + scale(left) + 13} y={10} fontSize={10} fill="var(--muted)">+{duration(hidden)} 纯空闲</text>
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

type Card = { title: string; value: string; note: string; date?: string }

export function Stats({ rows, devices, to, onSelect }: {
  rows: OverviewRow[]; devices: Set<string>; to: string; onSelect: (date: string) => void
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
  const toldDays = days((r) => !!r.desktop && told(r.desktop))
  const typedDays = days((r) => !!r.desktop && typed(r.desktop))
  if (deskDays) {
    const active = peak((r) => r.desktop?.active_ms ?? 0)
    const keys = peak((r) => r.desktop?.key_presses ?? 0)
    const switches = peak((r) => r.desktop?.app_switches ?? 0)
    const keyTotal = total((r) => r.desktop?.key_presses ?? 0)
    const switchTotal = total((r) => r.desktop?.app_switches ?? 0)
    cards.push(
      { title: "累计活跃", value: toldDays ? duration(total((r) => r.desktop?.active_ms ?? 0)) : "无法判断", note: `桌面采集 ${deskDays} 天${toldDays && toldDays < deskDays ? `（其中 ${toldDays} 天可判断是否活跃）` : ""}${toldDays ? ` · 最高 ${active ? `${short(active.date)}（${duration(active.value)}）` : "—"}` : ""}`, date: active?.date },
      ...(typedDays ? [{ title: "累计按键", value: `${keyTotal.toLocaleString()} 次`, note: `日均 ${Math.round(keyTotal / typedDays).toLocaleString()} · 最高 ${keys ? `${short(keys.date)}（${keys.value.toLocaleString()}）` : "—"}`, date: keys?.date }] : []),
      { title: "切换应用", value: `${switchTotal.toLocaleString()} 次`, note: `日均 ${Math.round(switchTotal / deskDays).toLocaleString()}${typedDays ? ` · 鼠标点击 ${total((r) => r.desktop?.mouse_presses ?? 0).toLocaleString()} 次` : ""} · 最高 ${switches ? short(switches.date) : "—"}`, date: switches?.date },
    )
    const agentIdle = total((r) => r.desktop?.idle_while.agent_running ?? 0)
    const audioIdle = total((r) => r.desktop?.idle_while.audio_playing ?? 0)
    if (agentIdle + audioIdle > 0)
      cards.push({ title: "空闲时", value: `Agent 运行中 ${duration(agentIdle)}`, note: `播放音频 ${duration(audioIdle)} · 各设备累加` })
  } else missing.push("桌面")

  const promptDays = [...new Set(mine.filter((r) => r.agents).map((r) => r.date))].sort()
  if (promptDays.length) {
    const top = peak(promptsOf)
    const bySource = new Map<string, number>()
    for (const r of mine) for (const [k, a] of Object.entries(r.agents ?? {})) bySource.set(k, (bySource.get(k) ?? 0) + a.prompts)
    cards.push({
      title: "对助手说", value: `${total(promptsOf).toLocaleString()} 句`,
      note: `${[...bySource].sort((a, b) => b[1] - a[1]).map(([k, n]) => `${assistant(k)} ${n.toLocaleString()}`).join(" · ")} · 最高 ${top ? `${short(top.date)}（${top.value}）` : "—"}`,
      date: top?.date,
    })
    const set = new Set(promptDays)
    let best = { length: 0, end: "" }
    let run = 0
    for (const d of dateRange(promptDays[0], promptDays.at(-1)!)) {
      run = set.has(d) ? run + 1 : 0
      if (run > best.length) best = { length: run, end: d }
    }
    cards.push({ title: "最长连续使用助手", value: `${best.length} 天`, note: `${short(addDays(best.end, 1 - best.length))} 至 ${short(best.end)}`, date: best.end })
  } else missing.push("助手")

  const visits = total((r) => r.browser?.visits ?? 0)
  const downloads = total((r) => r.browser?.downloads ?? 0)
  const bookmarks = total((r) => r.browser?.bookmarks_added ?? 0)
  if (visits) cards.push({ title: "网页访问", value: `${visits.toLocaleString()} 次`, note: `下载 ${downloads} · 新增书签 ${bookmarks}` })
  else if (downloads + bookmarks) {
    const top = peak((r) => r.browser?.downloads ?? 0)
    cards.push({ title: "下载和书签", value: `下载 ${downloads} · 新增书签 ${bookmarks}`, note: `未采集网页访问 · 下载最多 ${top ? short(top.date) : "—"}`, date: top?.date })
  }
  if (!visits) missing.push("网页访问")

  const vrDays = days((r) => !!r.vrchat)
  if (vrDays) cards.push({ title: "VRChat", value: duration(total((r) => r.vrchat?.game_ms ?? 0)), note: `${vrDays} 天 · 启动 ${total((r) => r.vrchat?.launches ?? 0)} 次` })

  return (
    <div className="space-y-2">
      <div className="grid grid-cols-2 items-start gap-x-6 gap-y-5 md:grid-cols-4">
        {cards.map((c) => {
          const body = (
            <>
              <div className="text-xs text-muted">{c.title}</div>
              <div className="text-lg font-medium">{c.value}</div>
              <div className="text-xs text-muted">{c.note}{c.date && <span className="text-accent">&nbsp;↗</span>}</div>
            </>
          )
          return c.date
            ? <button key={c.title} type="button" title={`查看 ${c.date}`} onClick={() => onSelect(c.date!)} className="press -m-2 cursor-pointer rounded-control p-2 text-left align-top">{body}</button>
            : <div key={c.title}>{body}</div>
        })}
      </div>
      {missing.length > 0 && (
        <p className="text-xs text-muted">此时段未采集：{missing.join("、")}。</p>
      )}
    </div>
  )
}
