// What happened that day: one row per thing on one clock. Dragging across the clock narrows everything below it.
import { keepPreviousData, useQuery } from "@tanstack/react-query"
import { Link } from "@tanstack/react-router"
import { useEffect, useMemo, useRef, useState, type PointerEvent, type ReactNode } from "react"
import { useDevices, useRange, useView } from "./App"
import { atBin, clock, duration, monthDay, span, weekdayName, type Device } from "./data"
import { readDay, type Bin, type DayDetail, type Lane } from "./day"
import { Bars, Failed, Records, Search, Tip, useWidth } from "./list"
import { add, bins, colorOf, lastActive, typical, type Day } from "./range"
import { isProject, matches, things, type Rec } from "./records"

const average = (values: number[]) => values.reduce((a, b) => a + b, 0) / values.length
const saidIn = (day: Day) => day.records.filter((r) => isProject(r.key)).length
const held = (day: Day) => day.activeMs > 0 || day.unsureApps.size > 0 || day.records.length > 0 || day.asleepMs > 0

export function DayPage() {
  const { days, colors, names } = useRange().data!
  const { day: asked, set } = useView()
  const devices = useDevices()
  const index = asked ? days.findIndex((d) => d.date === asked) : days.findLastIndex(held)
  const day = days[index] ?? days.at(-1)!
  const query = useQuery({ queryKey: ["day", day.date, days[0].date], queryFn: ({ signal }) => readDay(day.date, names, signal), placeholderData: keepPreviousData })
  const go = (step: number) => days[index + step] && set({ day: days[index + step].date })
  useEffect(() => {
    const press = (e: KeyboardEvent) => {
      if (e.target instanceof HTMLInputElement || e.metaKey || e.ctrlKey || e.altKey) return
      if (e.key === "ArrowLeft") go(-1)
      if (e.key === "ArrowRight") go(1)
    }
    addEventListener("keydown", press)
    return () => removeEventListener("keydown", press)
  })

  const peak = Math.max(...days.map((d) => d.activeMs), 1)
  const step = "size-8 rounded-control text-center text-lg leading-none hover:bg-well disabled:opacity-30"
  return (
    <>
      <div className="mb-4 flex flex-wrap items-center gap-2">
        <button type="button" aria-label="前一天" className={step} disabled={index <= 0} onClick={() => go(-1)}>‹</button>
        <button type="button" aria-label="后一天" className={step} disabled={index >= days.length - 1} onClick={() => go(1)}>›</button>
        <h2 className="mx-1 text-[22px] font-semibold">{Number(day.date.slice(5, 7))} 月 {Number(day.date.slice(8))} 日<small className="ml-1.5 text-sm font-normal text-muted">{weekdayName(day.date)}</small></h2>
        <div className="flex h-9 min-w-0 flex-1 items-end gap-px" style={{ maxWidth: days.length * 11 }}>
          {days.map((d) => (
            <button key={d.date} type="button" aria-label={d.date} title={`${monthDay(d.date)} ${weekdayName(d.date)}　${d.activeMs || !d.unsureApps.size ? duration(d.activeMs) : "无法判断"}`} onClick={() => set({ day: d.date })}
              className="group flex h-full min-w-0 flex-1 items-end">
              <i className={`block w-full rounded-[1px] ${d === day ? "bg-ink" : held(d) ? "bg-[#d0d0d0] group-hover:bg-[#8a8a8a]" : "bg-line"}`} style={{ height: `${Math.max(d === day ? 12 : 4, (d.activeMs / peak) * 100)}%` }} />
            </button>
          ))}
        </div>
        <Link to="/raw" search={{ view: "fields", where: [], day: day.date }} className="ml-auto text-sm text-muted hover:text-ink">当天原始数据</Link>
      </div>
      <Facts day={day} days={days} detail={query.isPlaceholderData ? undefined : query.data} />
      {query.error && <Failed error={query.error} />}
      {query.data
        ? <div className={query.isPlaceholderData ? "opacity-50" : ""} inert={query.isPlaceholderData}><Detail key={query.data.start} detail={query.data} last={day.last} colors={colors} devices={devices} /></div>
        : !query.error && <p className="py-10 text-sm text-muted">读取中…</p>}
    </>
  )
}

function Facts({ day, days, detail }: { day: Day; days: Day[]; detail?: DayDetail }) {
  const whole = days.filter((d) => d.finished && d.activeMs > 0)
  const said = saidIn(day)
  const usual = typical(days).finish
  const end = lastActive(day)
  const beats = detail?.heart.flatMap((p) => p ?? []) ?? []
  const facts: [string, string, string?][] = []
  const mean = whole.length > 1 && `平均 ${duration(average(whole.map((d) => d.activeMs)))}`
  if (day.activeMs) facts.push(["在电脑前", duration(day.activeMs), [day.estimatedMs > day.activeMs / 2 && "按键鼠估算", mean].filter(Boolean).join("，") || undefined])
  else if (day.unsureApps.size) facts.push(["在电脑前", "无法判断"])
  if (said) facts.push(["Agent 对话", `${said} 句`, whole.length > 1 ? `平均 ${Math.round(average(whole.map(saidIn)))}` : undefined])
  if (day.asleepMs) facts.push(["睡眠", duration(day.asleepMs)])
  if (beats.length) facts.push(["心率", `${Math.min(...beats.map((p) => p.min))}–${Math.max(...beats.map((p) => p.max))}`])
  if (end >= 0 && day.finished) facts.push(["最后离开电脑", clock(day.start + ((end + 1) * (day.end - day.start)) / bins), usual === undefined ? undefined : `通常 ${atBin(usual)}`])
  return (
    <dl className="mb-4 flex min-h-7 flex-wrap items-baseline gap-x-7 gap-y-1 text-[13px] text-muted">
      {facts.map(([name, value, beside]) => <div key={name} className="flex items-baseline gap-1.5"><dt>{name}</dt><dd><b className="text-[17px] font-semibold text-ink">{value}</b>{beside && ` ${beside}`}</dd></div>)}
    </dl>
  )
}

const stageNames: Record<string, string> = { deep: "深睡", light: "浅睡", rem: "REM", awake: "醒着" }
const stageColors: Record<string, string> = { deep: "var(--sleep-deep)", light: "var(--sleep-light)", rem: "var(--sleep-rem)", asleep: "var(--sleep-plain)" }
const restNames: Record<NonNullable<Bin["rest"]>, string> = {
  agent_running: "空闲 · Agent 运行中", audio_playing: "空闲 · 播放音频", in_vr: "在 VR 中", idle: "空闲", off: "锁屏或休眠", unknown: "无法判断是否活跃",
}

type Row = { id: string; label: string; height: number; draw: ReactNode; records?: Rec[] }
const [left, right, top] = [132, 46, 18]
const few = 7

function Detail({ detail, last, colors, devices }: { detail: DayDetail; last: number; colors: Map<string, string>; devices: Map<string, Device> }) {
  const [box, width] = useWidth<HTMLDivElement>()
  const [chosen, setChosen] = useState<[number, number] | null>(null) // milliseconds
  const [thing, setThing] = useState<string | null>(null)
  const [all, setAll] = useState(false)
  const [search, setSearch] = useState("")
  const [hover, setHover] = useState<{ x: number; y: number; at: number; row?: string } | null>(null)
  const grab = useRef<{ at: number; moved: boolean } | null>(null)

  const { start, end, heart, stages } = detail
  const size = (end - start) / bins
  const x = (ms: number) => left + ((ms - start) / (end - start)) * Math.max(0, width - left - right)
  // Likes have no certain moment, so they stay off the clock and out of the table.
  const timed = useMemo(() => detail.records.filter((r) => r.key !== "liked"), [detail])
  const liked = useMemo(() => detail.records.filter((r) => r.key === "liked"), [detail])
  const lanes = detail.lanes.filter((l) => l.bins.some((b) => b.active > 0 || b.unsure))

  const rows = useMemo(() => {
    const out: Row[] = []
    if (heart.some(Boolean)) out.push({ id: "heart", label: "心率", height: 58, draw: <Heart heart={heart} x={x} start={start} size={size} width={width} /> })
    if (stages.length) out.push({ id: "sleep", label: "睡眠", height: 26, draw: stages.map((s, i) => <rect key={i} x={x(s.start)} width={Math.max(0.5, x(s.end) - x(s.start) - 0.5)} y={6} height={14} fill={stageColors[s.stage] ?? "var(--line)"} />) })
    for (const l of lanes) out.push({ id: `device ${l.device}`, label: devices.get(l.device)?.short ?? "", height: 34, draw: <Device lane={l} x={x} start={start} size={size} colors={colors} /> })
    const groups = [...Map.groupBy(timed, (r) => r.key)]
    const projects = groups.filter(([key]) => isProject(key)).sort((a, b) => b[1].length - a[1].length)
    const shown = all ? projects : projects.slice(0, few)
    for (const [key, records] of shown) out.push({ id: key, label: records[0].label, height: 24, records, draw: <Marks records={records} x={x} /> })
    if (projects.length > shown.length) out.push({ id: "more", label: `其余 ${projects.length - shown.length} 个项目`, height: 24, draw: null })
    for (const key of Object.keys(things)) {
      const records = groups.find(([k]) => k === key)?.[1]
      if (records) out.push({ id: key, label: things[key], height: 24, records, draw: <Marks records={records} x={x} /> })
    }
    return out
  }, [detail, width, all, colors, devices])

  let bottom = top
  const placed = rows.map((row) => ({ ...row, y: (bottom += row.height) - row.height }))
  const height = bottom + 6
  const inside = (ms: number, until = ms) => !chosen || (until >= chosen[0] && ms < chosen[1])
  const query = search.trim().toLowerCase()
  const listed = timed.filter((r) => inside(r.at, r.end) && (!thing || r.key === thing) && (!query || matches(r, query)))

  const point = (e: PointerEvent) => {
    const b = box.current!.getBoundingClientRect()
    const at = start + Math.max(0, Math.min(1, (e.clientX - b.left - left) / (width - left - right))) * (end - start)
    return { at, onClock: e.clientX - b.left >= left - 4, row: placed.find((r) => e.clientY - b.top >= r.y && e.clientY - b.top < r.y + r.height)?.id }
  }
  const down = (e: PointerEvent<HTMLDivElement>) => {
    const p = point(e)
    if (!p.onClock || e.button) return
    grab.current = { at: p.at, moved: false }
    e.currentTarget.setPointerCapture(e.pointerId)
  }
  const move = (e: PointerEvent) => {
    const p = point(e)
    const from = grab.current
    if (!from) return setHover(p.onClock ? { x: e.clientX, y: e.clientY, at: p.at, row: p.row } : null)
    if (Math.abs(x(p.at) - x(from.at)) < 5 && !from.moved) return
    from.moved = true
    setHover(null)
    const snap = (ms: number, round: (n: number) => number) => start + round((ms - start) / size) * size
    setChosen([snap(Math.min(from.at, p.at), Math.floor), snap(Math.max(from.at, p.at), Math.ceil)])
  }
  const up = () => {
    if (grab.current && !grab.current.moved) setChosen(null)
    grab.current = null
  }
  const pick = (id: string) => (id === "more" ? setAll(true) : setThing(thing === id ? null : id))

  const apps = new Map<string, number>()
  detail.used.forEach((used, i) => { if (inside(start + i * size)) for (const [app, ms] of used) add(apps, app, ms) })
  const sites = new Map<string, number>()
  for (const v of detail.visits) if (inside(v.at)) add(sites, v.host, 1)
  const rank = (sums: Map<string, number>, least: number) => [...sums].filter(([, n]) => n >= least).sort((a, b) => b[1] - a[1]).slice(0, 8)
  const chip = "rounded-[5px] bg-[#e7f0fc] px-2 py-0.5 text-[13px] text-[#12539d] hover:bg-[#d3e4fa]"
  const now = start + last * size
  return (
    <>
      <div ref={box} className="relative cursor-crosshair touch-pan-y select-none" style={{ height }} onPointerDown={down} onPointerMove={move} onPointerUp={up} onPointerCancel={up} onPointerLeave={() => setHover(null)}>
        {width > 0 && (
          <svg width={width} height={height} className="text-[11px]" role="img" aria-label="这一天的时间线">
            {Array.from({ length: 9 }, (_, i) => start + (i * (end - start)) / 8).map((ms, i) => (
              <g key={i}><line x1={x(ms)} x2={x(ms)} y1={top} y2={height} stroke="var(--line)" /><text x={x(ms)} y={11} textAnchor="middle" fill="var(--muted)">{clock(ms).slice(0, 2)}</text></g>
            ))}
            {placed.map((r) => <g key={r.id} transform={`translate(0 ${r.y})`} opacity={thing && r.records && r.id !== thing ? 0.3 : 1}>{r.draw}</g>)}
            {last < bins && <line x1={x(now)} x2={x(now)} y1={top} y2={height} stroke="var(--ink)" strokeDasharray="2 3" />}
            {chosen && (
              <>
                <rect x={left} width={x(chosen[0]) - left} y={top} height={height - top} fill="var(--ground)" opacity={0.75} />
                <rect x={x(chosen[1])} width={width - right - x(chosen[1])} y={top} height={height - top} fill="var(--ground)" opacity={0.75} />
                <path d={`M${x(chosen[0])} ${top}V${height}M${x(chosen[1])} ${top}V${height}`} stroke="var(--accent)" strokeWidth={1.5} />
              </>
            )}
            {hover && <line x1={x(hover.at)} x2={x(hover.at)} y1={top} y2={height} stroke="var(--ink)" />}
          </svg>
        )}
        {placed.map((r) => {
          const place = { top: r.y, height: r.height, width: left - 8, lineHeight: `${r.height}px` }
          const count = r.records?.filter((e) => inside(e.at, e.end)).length
          const label = "absolute left-0 truncate rounded-control px-1 text-left text-[13px]"
          return (
            <div key={r.id}>
              {r.records || r.id === "more"
                ? <button type="button" title={r.label} aria-pressed={thing === r.id} onClick={() => pick(r.id)} className={`${label} hover:bg-well ${thing === r.id ? "font-semibold" : r.id === "more" ? "text-muted" : ""}`} style={place}>{r.label}</button>
                : <span title={r.label} className={label} style={place}>{r.label}</span>}
              {!!count && <span className="pointer-events-none absolute right-0 text-[11px] text-muted" style={{ top: r.y, lineHeight: `${r.height}px` }}>{count}</span>}
            </div>
          )
        })}
      </div>
      <Tip at={hover}>{hover && <Moment detail={detail} lanes={lanes} at={hover.at} devices={devices} records={placed.find((r) => r.id === hover.row)?.records} reach={((end - start) / (width - left - right)) * 6} />}</Tip>

      <div className="mt-5 grid gap-12 lg:grid-cols-[minmax(0,1fr)_17rem]">
        <section>
          <div className="mb-2 flex min-h-8 flex-wrap items-center gap-2">
            <h3 className="text-[15px] font-semibold">{listed.length} 条记录</h3>
            {chosen && <button type="button" className={chip} onClick={() => setChosen(null)}>{clock(chosen[0])}–{clock(chosen[1])}　✕</button>}
            {thing && <button type="button" className={chip} onClick={() => setThing(null)}>{rows.find((r) => r.id === thing)?.label}　✕</button>}
            <span className="ml-auto"><Search value={search} onChange={setSearch} placeholder="搜索这一天" /></span>
          </div>
          <Records records={listed} query={query} />
        </section>
        <aside className="space-y-6 self-start lg:sticky lg:top-4">
          <Bars title="应用" rows={rank(apps, 60_000).map(([name, ms]) => ({ name, value: ms, shown: span(ms), color: colorOf(colors, name) }))} />
          <Bars title="网站" rows={rank(sites, 1).map(([name, n]) => ({ name, value: n, shown: String(n) }))} />
          {liked.length > 0 && (
            <details className="text-[13px]">
              <summary className="cursor-pointer font-semibold">赞过 {liked.length} 条</summary>
              <ul className="mt-2 max-h-96 overflow-auto">
                {liked.map((r, i) => <li key={i} className="border-t border-line py-1.5"><a href={r.url ?? undefined} target="_blank" rel="noreferrer" className="line-clamp-2 hover:underline" title={r.text}>{r.text}</a><span className="text-xs text-muted">{r.note}</span></li>)}
              </ul>
            </details>
          )}
        </aside>
      </div>
    </>
  )
}

type Scale = (ms: number) => number

// One scale for ordinary days, so they compare; it only grows for a hard run. The line is the mean, the bars reach from lowest to highest.
function Heart({ heart, x, start, size, width }: { heart: DayDetail["heart"]; x: Scale; start: number; size: number; width: number }) {
  const ceiling = Math.max(130, ...heart.map((p) => p?.max ?? 0))
  const floor = Math.min(40, ...heart.map((p) => p?.min ?? 40))
  const y = (bpm: number) => 53 - ((bpm - floor) / (ceiling - floor)) * 46
  const wide = x(start + size) - x(start)
  // Broken where nothing was recorded; a lone bin gets a line of its own width.
  const path = heart.map((p, i) => {
    if (!p) return ""
    const at = x(start + (i + 0.5) * size)
    return heart[i - 1] ? `L${at} ${y(p.mean)}` : heart[i + 1] ? `M${at} ${y(p.mean)}` : `M${at - wide / 2} ${y(p.mean)}h${wide}`
  }).join("")
  return (
    <>
      {[60, 100, 140, 180].filter((v) => v < ceiling).map((v) => <g key={v}><line x1={left} x2={width - right} y1={y(v)} y2={y(v)} stroke="var(--line)" /><text x={width - right + 6} y={y(v) + 4} fill="var(--muted)">{v}</text></g>)}
      {heart.map((p, i) => p && <rect key={i} x={x(start + i * size)} width={wide} y={y(p.max)} height={Math.max(1, y(p.min) - y(p.max))} fill="var(--pulse)" opacity={0.16} />)}
      <path d={path} fill="none" stroke="var(--pulse)" strokeWidth={1.6} strokeLinejoin="round" />
    </>
  )
}

// Height is how much of the five minutes was active; low and faint where the window is known and the person is not.
function Device({ lane, x, start, size, colors }: { lane: Lane; x: Scale; start: number; size: number; colors: Map<string, string> }) {
  const wide = x(start + size) - x(start) + 0.3
  return (
    <>
      <line x1={x(start)} x2={x(start + bins * size)} y1={30} y2={30} stroke="#dcdcdc" />
      {lane.bins.map((b, i) => {
        if (!b.active && !b.unsure) return null
        const h = b.unsure ? 9 : Math.max(2, b.active * 25)
        return <rect key={i} x={x(start + i * size)} width={wide} y={30 - h} height={h} fill={b.remote ? "#dcdcdc" : colorOf(colors, b.app ?? "")} opacity={b.unsure ? 0.45 : 1} />
      })}
    </>
  )
}

// A stroke per record, on a band where they follow each other closely; things with a duration are drawn at their length.
function Marks({ records, x }: { records: Rec[]; x: Scale }) {
  if (records.some((r) => r.end)) return records.map((r, i) => <rect key={i} x={x(r.at)} width={Math.max(2, x(r.end ?? r.at) - x(r.at) - 1)} y={7} height={10} rx={2} fill="#5a5a5a" />)
  const bands: [number, number][] = []
  for (const { at } of records) {
    const band = bands.at(-1)
    if (band && at - band[1] <= 25 * 60_000) band[1] = at
    else bands.push([at, at])
  }
  return (
    <>
      {bands.map(([a, b]) => <rect key={a} x={x(a) - 3} width={x(b) - x(a) + 6} y={5} height={14} rx={4} fill="var(--line)" />)}
      {records.map((r, i) => <rect key={i} x={x(r.at) - 1} width={2} y={7} height={10} rx={1} fill="#3d3d3d" />)}
    </>
  )
}

function Moment({ detail, lanes, at, devices, records, reach }: { detail: DayDetail; lanes: Lane[]; at: number; devices: Map<string, Device>; records?: Rec[]; reach: number }) {
  const bin = Math.min(bins - 1, Math.floor(((at - detail.start) / (detail.end - detail.start)) * bins))
  const pulse = detail.heart[bin]
  const stage = detail.stages.find((s) => s.start <= at && s.end > at)?.stage
  const away = (r: Rec) => (r.end && at >= r.at && at < r.end ? 0 : Math.abs(r.at - at))
  const near = records?.filter((r) => away(r) < reach).sort((a, b) => away(a) - away(b))[0]
  return (
    <>
      <p>{clock(detail.start + (bin * (detail.end - detail.start)) / bins)}{pulse && `　♥ ${Math.round(pulse.mean)}`}{stage && `　${stageNames[stage] ?? "睡眠"}`}</p>
      {lanes.map((l) => {
        const b = l.bins[bin]
        if (!b.active && !b.unsure && (!b.rest || b.rest === "off")) return null
        return (
          <div key={l.device}>
            <p>{b.active || b.unsure ? (b.remote ? `远控 ${b.remote}` : b.app ?? "无前台应用") : restNames[b.rest!]}{b.unsure && `（${restNames.unknown}）`} <span className="opacity-60">{devices.get(l.device)?.short}</span></p>
            {(b.active > 0 || b.unsure) && !b.remote && b.title && <p className="line-clamp-1 opacity-60">{b.title}</p>}
          </div>
        )
      })}
      {near && <p className="line-clamp-3 border-t border-white/20 pt-1"><span className="opacity-60">{clock(near.at)}</span> {near.text}</p>}
    </>
  )
}
