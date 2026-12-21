// When the days begin and end: every day on one clock, the share of days at the computer above, hours at the side.
import { useQuery } from "@tanstack/react-query"
import { Link } from "@tanstack/react-router"
import { Fragment, useMemo, useState, type PointerEvent } from "react"
import { useRange, useView } from "./App"
import { Choice } from "./components/ui/controls"
import { atBin, clock, duration, monthDay, span, weekday, weekdayName } from "./data"
import { readDay } from "./day"
import { Tip } from "./list"
import { add, bins, colorOf, runs, stretches, typical, type Day, type Range, type State, type Stretch } from "./range"
import { isProject, talksOf, type Rec } from "./records"

type By = "state" | "app"
const clockAt = (day: Day, bin: number) => clock(day.start + (bin * (day.end - day.start)) / bins)
const stateColors: Record<State, string | undefined> = { desk: "var(--desk)", some: "var(--desk-some)", vr: "var(--vr)", sleep: "var(--sleep)", unsure: "var(--unsure)", "": undefined }
const stateNames: Record<State, string> = { desk: "在电脑前", some: "在电脑前", vr: "VRChat", sleep: "睡眠", unsure: "无法判断是否活跃", "": "离开电脑" }
const stretchNames: Record<Stretch["kind"], string> = { desk: "电脑前", away: "离开电脑", vr: "VRChat", sleep: "睡眠", unsure: "无法判断" }
const columns = "grid grid-cols-[4.75rem_minmax(0,1fr)_8.5rem] gap-x-3"

export function RhythmPage() {
  const range = useRange().data!
  const { day: chosen, set } = useView()
  const [by, setBy] = useState<By>("state")
  const [open, setOpen] = useState(chosen)
  const [hover, setHover] = useState<{ x: number; y: number; day: Day; bin: number } | null>(null)
  const { colors, apps } = range
  // Years reach back further than any record of the computer.
  const days = range.days.slice(Math.max(0, range.days.findIndex((d) => d.states.some(Boolean))))
  const { begin, finish, latest, mean } = typical(days)
  const peak = Math.max(...days.map((d) => d.activeMs), 1)
  const many = days.length > 60
  const unsure = days.some((d) => d.states.includes("unsure"))
  const facts: [string, string, string?][] = []
  if (begin !== undefined) facts.push(["通常开始", atBin(begin)])
  if (finish !== undefined) facts.push(["通常结束", atBin(finish)])
  if (mean) facts.push(["平均在电脑前", duration(mean)])
  if (latest) facts.push(["最晚", atBin(latest.bin), monthDay(latest.date)])
  const key: [string, string][] = by === "state"
    ? [["在电脑前", stateColors.desk!], ["VRChat", stateColors.vr!], ["睡眠", stateColors.sleep!], ...(unsure ? [["无法判断是否活跃", stateColors.unsure!] as [string, string]] : [])]
    : [...apps.slice(0, colors.size).map((a): [string, string] => [a.name, colorOf(colors, a.name)]), ["其他应用", "var(--app-other)"]]

  if (!days.some((d) => d.states.some(Boolean))) return <p className="py-3 text-sm text-muted">没有电脑使用和睡眠的记录</p>

  const toggle = (date: string) => {
    setOpen(open === date ? undefined : date)
    set({ day: date })
  }
  const move = (e: PointerEvent<HTMLElement>, day: Day) => {
    const box = e.currentTarget.querySelector("svg")!.getBoundingClientRect()
    const bin = Math.floor(((e.clientX - box.left) / box.width) * bins)
    setHover(bin >= 0 && bin < bins ? { x: e.clientX, y: e.clientY, day, bin } : null)
  }
  return (
    <>
      <div className="mb-5 flex flex-wrap items-center gap-x-7 gap-y-2 text-[13px] text-muted">
        {facts.map(([name, value, beside]) => <span key={name} className="flex items-baseline gap-1.5">{name}<b className="text-[17px] font-semibold text-ink">{value}</b>{beside}</span>)}
        <span className="ml-auto"><Choice label="颜色表示" value={by} onChange={setBy} options={[{ value: "state", label: "状态" }, { value: "app", label: "应用" }]} /></span>
      </div>
      <ul className="mb-3 ml-[5.5rem] flex flex-wrap gap-x-4 gap-y-1 text-xs text-muted">
        {key.map(([name, color]) => <li key={name}><i className="mr-1.5 inline-block size-2.5 rounded-sm align-[-1px]" style={{ background: color }} />{name}</li>)}
      </ul>
      <Share days={days} />
      <div className="mt-1.5" onPointerLeave={() => setHover(null)}>
        {days.toReversed().map((d, i, all) => {
          const on = open === d.date
          const first = all[i - 1]?.date.slice(0, 7) !== d.date.slice(0, 7)
          return (
            <Fragment key={d.date}>
              <button type="button" aria-expanded={on} aria-label={`${monthDay(d.date)} ${weekdayName(d.date)}`} onClick={() => toggle(d.date)} onPointerMove={(e) => move(e, d)}
                className={`${columns} w-full items-center text-xs hover:bg-well ${on ? "bg-well font-semibold" : ""} ${many ? "h-[5px]" : "h-[21px] rounded"}`}>
                <span className={`pl-1 text-left whitespace-nowrap ${many ? "leading-none" : weekday(d.date) > 4 ? "" : "text-muted"}`}>{many ? (first || on) && <span className="block h-0">{on ? monthDay(d.date) : `${Number(d.date.slice(5, 7))} 月`}</span> : `${monthDay(d.date)} ${weekdayName(d.date)}`}</span>
                <Strip day={d} by={by} range={range} height={many ? 4 : 15} />
                <span className="grid grid-cols-[1fr_2rem] items-center gap-1.5">
                  <i className={`rounded-r-sm ${on ? "bg-ink" : "bg-[#c9c9c9]"} ${many ? "h-[3px]" : "h-[9px]"}`} style={{ width: `${(d.activeMs / peak) * 100}%` }} />
                  {!many && <span className="text-right text-muted">{d.activeMs > 0 && (d.activeMs / 3_600_000).toFixed(1)}</span>}
                </span>
              </button>
              {on && <Told day={d} range={range} />}
            </Fragment>
          )
        })}
      </div>
      <Tip at={hover}>{hover && (
        <p>{monthDay(hover.day.date)} {clockAt(hover.day, hover.bin)}　{hover.bin < hover.day.last ? stateNames[hover.day.states[hover.bin]] : "还没到"}{hover.day.fronts[hover.bin] && hover.day.states[hover.bin] !== "sleep" && <span className="opacity-60">　{hover.day.fronts[hover.bin]}</span>}</p>
      )}</Tip>
    </>
  )
}

const hours = [0, 3, 6, 9, 12, 15, 18, 21, 24]

function Share({ days }: { days: Day[] }) {
  // Days without any record of presence would pull every hour down.
  const counted = days.filter((d) => d.finished && d.activeMs > 0)
  const line = useMemo(() => Array.from({ length: bins }, (_, i) => `L${i + 0.5} ${(58 - (counted.filter((d) => d.active[i]).length / Math.max(1, counted.length)) * 54).toFixed(1)}`).join(""), [days])
  return (
    <div className={`${columns} items-end text-xs text-muted`}>
      <span className="self-start leading-tight">多少天<br />在电脑前</span>
      <div className="relative">
        <div className="relative h-4 text-[11px]">
          {hours.map((h) => <span key={h} className="absolute" style={{ left: `${(h / 24) * 100}%`, transform: `translateX(${h === 0 ? 0 : h === 24 ? -100 : -50}%)` }}>{atBin(h * 12).slice(0, 2)}</span>)}
        </div>
        <svg width="100%" height="60" viewBox="0 0 288 60" preserveAspectRatio="none" className="block" role="img" aria-label="各时刻有多少天在电脑前">
          <path d="M0 4H288M0 31H288" stroke="var(--line)" vectorEffect="non-scaling-stroke" />
          <path d={`M0 58${line}L288 58Z`} fill="#d7e6f9" stroke="var(--desk)" strokeWidth={1.5} vectorEffect="non-scaling-stroke" />
        </svg>
        <span className="absolute top-3 right-full mr-1 text-[11px]">100%</span>
        <span className="absolute top-[39px] right-full mr-1 text-[11px]">50%</span>
      </div>
      <span>在电脑前（小时）</span>
    </div>
  )
}

function Strip({ day, by, range, height }: { day: Day; by: By; range: Range; height: number }) {
  const list = useMemo(() => runs(day.states.map((s, i) => (by === "state" ? stateColors[s] : day.fronts[i] && s !== "sleep" ? colorOf(range.colors, day.fronts[i]) : undefined))), [day, by, range])
  return (
    <svg width="100%" height={height} viewBox="0 0 288 1" preserveAspectRatio="none" className="block" aria-hidden>
      <path d={hours.map((h) => `M${h * 12} 0V1`).join("")} stroke="var(--line)" vectorEffect="non-scaling-stroke" />
      {list.map((r) => r.value && <rect key={r.a} x={r.a} width={r.b - r.a + 0.05} height={1} fill={r.value} />)}
    </svg>
  )
}

// The day told piece by piece: what it was, the pulse, and what there was most of.
function Told({ day, range }: { day: Day; range: Range }) {
  const detail = useQuery({ queryKey: ["day", day.date, range.days[0].date], queryFn: ({ signal }) => readDay(day.date, range.names, signal) })
  const size = (day.end - day.start) / bins
  const pieces = useMemo(() => stretches(day.states).map((s) => {
    const [a, b] = [day.start + s.a * size, day.start + s.b * size]
    return { ...s, records: day.records.filter((r) => r.key !== "liked" && r.at >= a && r.at < b) }
  }), [day])
  const shown = pieces.filter((p, i) => p.records.length > 0 || p.kind !== "away" || (i > 0 && i < pieces.length - 1))
  return (
    <div className="mt-1 mb-3.5 ml-[5.5rem] border-b border-line pb-2.5 text-[13px]">
      {shown.map((p, i) => {
        const beats = detail.data?.heart.slice(p.a, p.b).flatMap((h) => h ?? []) ?? []
        return (
          <div key={p.a} className={`grid grid-cols-[6rem_4.5rem_5.25rem_minmax(0,1fr)] gap-x-3 py-1.5 ${i ? "border-t border-line" : ""}`}>
            <span>{clockAt(day, p.a)}–{clockAt(day, p.b)}</span>
            <span>{stretchNames[p.kind]}</span>
            <span className="text-muted">{beats.length > 0 && `♥ ${Math.min(...beats.map((b) => b.min))}–${Math.max(...beats.map((b) => b.max))}`}</span>
            <div className="min-w-0"><Most day={day} piece={p} /></div>
          </div>
        )
      })}
      {!shown.length && <p className="py-1.5 text-muted">没有记录</p>}
      <Link to="/" search={(prev) => ({ range: prev.range ?? "recent", day: day.date })} className="mt-1.5 inline-block text-accent hover:underline">在「一天」里看</Link>
    </div>
  )
}

function Most({ day, piece }: { day: Day; piece: Stretch & { records: Rec[] } }) {
  const groups = [...Map.groupBy(piece.records, (r) => r.key)]
  const projects = groups.filter(([key]) => isProject(key)).sort((a, b) => b[1].length - a[1].length)
  const rest = groups.filter(([key]) => !isProject(key))
  const lines = [
    ...projects.slice(0, 3).map(([key, list]) => {
      return { key, name: list[0].label, count: `${list.length} 句`, text: talksOf(list).slice(0, 2).map((t) => t.name).join("；") }
    }),
    ...(projects.length > 3 ? [{ key: "more", name: `另外 ${projects.length - 3} 个项目`, count: `${projects.slice(3).reduce((n, [, l]) => n + l.length, 0)} 句`, text: "" }] : []),
    ...rest.map(([key, list]) => ({ key, name: list[0].label, count: `${list.length} 条`, text: [...new Set(list.map((r) => r.text))].sort((a, b) => b.length - a.length).slice(0, 2).join("；") })),
  ]
  if (!lines.length && piece.kind === "desk") {
    const apps = new Map<string, number>()
    for (const used of day.used.slice(piece.a, piece.b)) for (const [app, ms] of used ?? []) add(apps, app, ms)
    return <p className="truncate text-muted">{[...apps].sort((a, b) => b[1] - a[1]).slice(0, 4).map(([app, ms]) => `${app} ${span(ms)}`).join("　")}</p>
  }
  return lines.map((l) => <p key={l.key} className="truncate"><b className="font-semibold">{l.name}</b> <span className="text-muted">{l.count}　{l.text}</span></p>)
}
