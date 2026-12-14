import { scaleLinear } from "d3-scale"
import { cellOf } from "./calendar"
import { dateRange, formatValue, hours, sources, type OverviewRow } from "./data"

// One thin lane per source above the calendar: a week is marked when any of its days has that source.
export function CoverageBand({ rows, from, to, devices }: { rows: OverviewRow[]; from: string; to: string; devices: Set<string> }) {
  const weeks = cellOf(from, to).col + 1
  return (
    <div className="ml-6 space-y-[2px]" aria-label="各来源覆盖">
      {sources.map((source) => {
        const marked = new Set<number>()
        for (const row of rows)
          if (devices.has(row.device) && row.date >= from && row.date <= to && source.has(row)) marked.add(cellOf(from, row.date).col)
        return (
          <div key={source.key} className="flex items-center gap-2" style={{ width: weeks * 14 + 72 }}>
            <div className="relative h-[5px] flex-none bg-stone-100" style={{ width: weeks * 14 }}>
              {[...marked].map((col) => (
                <span key={col} className="absolute top-0 h-full w-3 bg-sky-500" style={{ left: col * 14 }} />
              ))}
            </div>
            <span className="text-[10px] leading-none text-stone-500">{source.label}</span>
          </div>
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

function Legend() {
  return (
    <div className="flex flex-wrap gap-3 text-xs text-stone-600">
      <span><i className="mr-1 inline-block size-2.5 bg-emerald-600" />活跃</span>
      <span><i className="mr-1 inline-block size-2.5 bg-emerald-300" />远控另一台</span>
      {idleParts.map((p) => <span key={p.key}><i className="mr-1 inline-block size-2.5" style={{ background: p.color }} />idle·{p.label}</span>)}
      <span><i className="mr-1 inline-block size-2.5 bg-stone-200" />idle</span>
    </div>
  )
}

// Active first, idle faded; idle beyond `cap` is folded into a marked break unless the full day is shown.
function DesktopBar({ d, scale, cap }: { d: NonNullable<OverviewRow["desktop"]>; scale: (ms: number) => number; cap: number }) {
  const known = idleParts.reduce((s, p) => s + d.idle_while[p.key], 0)
  const segments = [
    { ms: d.active_ms, fill: "#059669" },
    { ms: d.remote_ms, fill: "#6ee7b7" },
    ...idleParts.map((p) => ({ ms: d.idle_while[p.key], fill: p.color })),
    { ms: Math.max(0, d.idle_ms - known), fill: "#e7e5e4" },
  ]
  let left = 0
  let budget = d.active_ms + d.remote_ms + Math.min(cap, d.idle_ms)
  const folded = d.idle_ms > cap
  return (
    <>
      {segments.map((s, i) => {
        const ms = Math.min(s.ms, Math.max(0, budget))
        budget -= ms
        const x = scale(left)
        left += ms
        return ms > 0 ? <rect key={i} x={x} y={0} width={Math.max(0.5, scale(left) - x)} height={10} fill={s.fill} /> : null
      })}
      {folded && (
        <text x={scale(left) + 4} y={9} fontSize={9} fill="#78716c">
          +{hours(d.idle_ms - cap)} idle
        </text>
      )}
    </>
  )
}

export function Trend({
  rows,
  devices,
  folded,
  selected,
  onSelect,
}: {
  rows: OverviewRow[]
  devices: Set<string>
  folded: boolean
  selected: string | null
  onSelect: (date: string) => void
}) {
  const shown = rows.filter((r) => r.desktop && devices.has(r.device)).sort((a, b) => a.date.localeCompare(b.date) || a.device.localeCompare(b.device))
  if (shown.length === 0) return <p className="text-sm text-stone-500">这段时间没有桌面采集。</p>
  const cap = folded ? 2 * 3_600_000 : 24 * 3_600_000
  const max = Math.max(...shown.map((r) => r.desktop!.active_ms + r.desktop!.remote_ms + Math.min(cap, r.desktop!.idle_ms)))
  const scale = scaleLinear().domain([0, max]).range([0, 520])
  return (
    <div className="space-y-2">
      <Legend />
      <svg width={760} height={shown.length * 14} className="block" role="list" aria-label="每天每台设备的活跃与 idle">
        {shown.map((r, i) => (
          <g key={r.date + r.device} transform={`translate(0 ${i * 14})`} role="listitem"
            className="cursor-pointer" onClick={() => onSelect(r.date)}>
            <text x={0} y={9} fontSize={9} fill={r.date === selected ? "#b45309" : "#57534e"}>
              {r.date.slice(5)} {(r.device_name ?? r.device).slice(0, 12)}
            </text>
            <g transform="translate(110 0)">
              <DesktopBar d={r.desktop!} scale={scale} cap={cap} />
            </g>
            <title>{`${r.date} ${r.device_name}：活跃 ${hours(r.desktop!.active_ms)}，远控 ${hours(r.desktop!.remote_ms)}，idle ${hours(r.desktop!.idle_ms)}`}</title>
          </g>
        ))}
      </svg>
    </div>
  )
}

export function DayDetail({ date, rows }: { date: string; rows: OverviewRow[] }) {
  const list = rows.filter((r) => r.date === date)
  if (list.length === 0) return <p className="text-sm text-stone-500">{date} 没有任何记录。</p>
  return (
    <div className="space-y-3">
      <h3 className="font-medium">{date}</h3>
      {list.map((r) => (
        <section key={r.device} className="rounded border border-stone-200 p-3 text-sm">
          <h4 className="mb-1 font-medium text-stone-700">{r.device_name ?? r.device}</h4>
          {r.desktop && (
            <>
              <p>
                活跃 {hours(r.desktop.active_ms)}
                {r.desktop.remote_ms > 0 && <>，远控 {hours(r.desktop.remote_ms)}</>}
                ，idle {hours(r.desktop.idle_ms)}
                {idleParts.filter((p) => r.desktop!.idle_while[p.key] > 0).map((p) => (
                  <span key={p.key} className="text-stone-500">（{p.label} {hours(r.desktop!.idle_while[p.key])}）</span>
                ))}
              </p>
              <p className="text-stone-600">
                按键 {r.desktop.key_presses.toLocaleString()} · 点击 {r.desktop.mouse_presses.toLocaleString()} · 切换应用 {r.desktop.app_switches.toLocaleString()}
              </p>
              <p className="text-stone-600">
                {r.desktop.apps.map((a) => `${a.app ?? a.app_id} ${formatValue(a.active_ms, "ms")}`).join(" · ")}
              </p>
            </>
          )}
          {r.agents && (
            <p>
              {Object.entries(r.agents).map(([k, a]) => `${k} ${a.prompts} 条提示 / ${a.sessions} 个会话`).join(" · ")}
            </p>
          )}
          {r.browser && (
            <p className="text-stone-600">
              访问 {r.browser.visits} · 下载 {r.browser.downloads} · 加书签 {r.browser.bookmarks_added} · 用书签 {r.browser.bookmarks_used}
            </p>
          )}
          {r.vrchat && (
            <p>VRChat {hours(r.vrchat.game_ms)}，{r.vrchat.worlds} 个世界，同场 {r.vrchat.players} 人</p>
          )}
        </section>
      ))}
    </div>
  )
}

export function Stats({ rows, devices, onSelect }: { rows: OverviewRow[]; devices: Set<string>; onSelect: (date: string) => void }) {
  const mine = rows.filter((r) => devices.has(r.device))
  const desk = mine.filter((r) => r.desktop)
  const total = (f: (r: OverviewRow) => number) => mine.reduce((s, r) => s + f(r), 0)
  const byDate = (f: (r: OverviewRow) => number) => {
    const m = new Map<string, number>()
    for (const r of mine) m.set(r.date, (m.get(r.date) ?? 0) + f(r))
    const top = [...m].sort((a, b) => b[1] - a[1])[0]
    return top && top[1] > 0 ? top : undefined
  }
  const promptDays = new Set(mine.filter((r) => r.agents).map((r) => r.date))
  let streak = { length: 0, end: "" }
  let run = 0
  for (const d of dateRange([...promptDays].sort()[0] ?? "9999-01-01", [...promptDays].sort().at(-1) ?? "0000-01-01")) {
    run = promptDays.has(d) ? run + 1 : 0
    if (run > streak.length) streak = { length: run, end: d }
  }
  const prompts = (r: OverviewRow) => (r.agents ? Object.values(r.agents).reduce((s, a) => s + a.prompts, 0) : 0)
  const topKeys = byDate((r) => r.desktop?.key_presses ?? 0)
  const topPrompts = byDate(prompts)
  const cards: { title: string; value: string; note: string; date?: string }[] = [
    {
      title: "按键 / 点击 / 切换应用",
      value: `${total((r) => r.desktop?.key_presses ?? 0).toLocaleString()} / ${total((r) => r.desktop?.mouse_presses ?? 0).toLocaleString()} / ${total((r) => r.desktop?.app_switches ?? 0).toLocaleString()}`,
      note: `桌面采集覆盖 ${new Set(desk.map((r) => r.date)).size} 天`,
    },
    { title: "按键最多的一天", value: topKeys ? topKeys[1].toLocaleString() : "—", note: topKeys?.[0] ?? "", date: topKeys?.[0] },
    { title: "对助手的提示", value: total(prompts).toLocaleString(), note: `有对话的日子 ${promptDays.size} 天` },
    { title: "提示最多的一天", value: topPrompts ? topPrompts[1].toLocaleString() : "—", note: topPrompts?.[0] ?? "", date: topPrompts?.[0] },
    { title: "连续每天和助手说话", value: `${streak.length} 天`, note: streak.end ? `到 ${streak.end}` : "", date: streak.end || undefined },
    { title: "下载 / 加书签", value: `${total((r) => r.browser?.downloads ?? 0).toLocaleString()} / ${total((r) => r.browser?.bookmarks_added ?? 0).toLocaleString()}`, note: "浏览器历史里能找到的" },
  ]
  const vr = total((r) => r.vrchat?.game_ms ?? 0)
  if (vr > 0) cards.push({ title: "VRChat", value: hours(vr), note: `${mine.filter((r) => r.vrchat).length} 天` })
  return (
    <div className="grid grid-cols-2 gap-3 md:grid-cols-3">
      {cards.map((c) => (
        <button key={c.title} type="button" disabled={!c.date} onClick={() => c.date && onSelect(c.date)}
          className="rounded border border-stone-200 p-3 text-left enabled:hover:border-stone-400">
          <div className="text-xs text-stone-500">{c.title}</div>
          <div className="text-lg font-medium tabular-nums">{c.value}</div>
          <div className="text-xs text-stone-500">{c.note}</div>
        </button>
      ))}
    </div>
  )
}
