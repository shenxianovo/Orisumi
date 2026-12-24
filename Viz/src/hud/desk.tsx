// The hours on any device: on one day the stretches they came in, on which kind of device, over many days which were the longest, and one app by itself.
import { useMemo, useState } from "react"
import { atBin, clock, duration, hours, monthDay, weekdayName, type Device } from "../data"
import { appsOf, beginOf, bins, finishOf, partOf, runs, spentOn, typical, type App, type Day } from "../range"
import type { Detail } from "../world/model"
import { day as tone, type Colors } from "../world/paint"
import type { World } from "../world/world"
import { Panel } from "./panel"
import { reveal } from "./records"
import { paintsIn } from "./strip"
import { guessed, mean, Sites } from "./summary"

const Bar = ({ from = 0, part, color }: { from?: number; part: number; color?: string }) => <i className="mt-1 block h-0.5 bg-line"><i className="block h-full bg-current" style={{ marginLeft: `${from * 100}%`, width: `${part * 100}%`, background: color }} /></i>

// ---- one day ----

// Up to ten minutes without any use are part of it.
export function stretchesOf(day: Day) {
  const out: { a: number; b: number; ms: number }[] = []
  for (const r of runs(day.active)) {
    if (!r.value) continue
    const last = out.at(-1)
    if (last && r.a - last.b <= 2) last.b = r.b
    else out.push({ a: r.a, b: r.b, ms: 0 })
  }
  const size = (day.end - day.start) / bins
  for (const s of out) s.ms = day.share.slice(s.a, s.b).reduce((n, v) => n + v * size, 0)
  return out
}

type On = "all" | "computer" | "phone"
const names: Record<On, string> = { all: "设备使用", computer: "电脑", phone: "手机" }

export function DeskPanel({ world, day, detail, devices, colors, picked, onPick, onClose }: { world: World; day: Day; detail?: Detail; devices: Map<string, Device>; colors: Colors; picked?: number; onPick: (a: number, b: number) => void; onClose: () => void }) {
  const [wanted, setWanted] = useState<On>("all")
  const days = useMemo(() => {
    const [phones, computers] = [true, false].map((held) => detail?.all.filter((c) => c.phone === held && c.active.length) ?? [])
    // The day may have been read before a device handed in what is counted here, and then says less.
    return { all: detail ? { ...day, activeMs: partOf(day, detail.all).activeMs } : day, computer: partOf(day, computers), phone: partOf(day, phones) }
  }, [day, detail])
  const { all, computer, phone } = days
  const on = phone.activeMs ? wanted : "all"
  const shown = days[on]
  const list = stretchesOf(shown), longest = Math.max(...list.map((s) => s.b - s.a))
  const band = useMemo(() => paintsIn(shown, colors), [shown, colors])
  const clip = ([a, b]: [number, number]): [number, number] => [Math.max(a, day.start), Math.min(b, day.end)]
  const computers = (detail?.all ?? []).filter((c) => !c.phone).map((c) => ({ ...c, ms: c.active.map(clip).reduce((n, [a, b]) => n + Math.max(0, b - a), 0) })).filter((c) => c.ms > 0).sort((x, y) => y.ms - x.ms)
  const each = computers.map((c) => `${devices.get(c.device)?.short ?? c.name} ${duration(c.ms)}`)
  const seen = (detail?.all ?? []).filter((c) => c.phone).flatMap((c) => c.seen.map(clip)).filter(([a, b]) => b > a)
  const together = computer.activeMs + phone.activeMs - all.activeMs
  const below = {
    all: phone.activeMs ? [`电脑 ${duration(computer.activeMs)}`, `手机 ${duration(phone.activeMs)}`, together >= 60_000 && `同时 ${duration(together)}`] : each.length > 1 ? each : [],
    computer: each.length > 1 ? each : [],
    phone: ["有记录", ...seen.map(([a, b]) => `${clock(a)}–${clock(b)}`)],
  }[on].filter(Boolean).join("　")
  const apps = on === "all" ? [] : appsOf([shown]).filter((a, i) => !i || a.ms >= 60_000).slice(0, 8)
  const title = phone.activeMs ? (Object.keys(names) as On[]).map((key) => <button key={key} type="button" aria-pressed={key === on} onClick={() => setWanted(key)} className={`mark -my-1 mr-1.5 border-b-3 py-0.5 ${key === on ? "border-you" : "border-transparent font-normal text-muted"}`}>{names[key]}</button>) : names.all
  return (
    <Panel title={title} big={shown.activeMs < 3_600_000 ? Math.floor(shown.activeMs / 60_000) : hours(shown.activeMs)} unit={shown.activeMs < 3_600_000 ? "分" : "小时"} note={on !== "phone" && guessed([day]) && "按键鼠估算"} below={below} onClose={onClose}>
      {apps.length > 0 && (
        <ul key={`${on} apps`} className="mb-5 space-y-1 pr-1.5">
          {apps.map((a, i) => (
            <li key={a.name} {...reveal(i + 1)}>
              <span className="flex items-center gap-2"><i className="size-2.5 shrink-0 ring-1 ring-edge" style={{ background: colors.get(a.name.toLowerCase()) ?? tone.other }} /><span className="min-w-0 grow truncate">{a.name}</span><span className="text-xs text-muted">{duration(a.ms)}</span></span>
              <Bar part={a.ms / apps[0].ms} />
            </li>
          ))}
        </ul>
      )}
      <ul key={on}>
        {list.map((s, i) => (
          <li key={s.a} {...reveal(i + 1 + apps.length)}>
            <button type="button" aria-pressed={picked === s.a} onClick={() => onPick(s.a, s.b)} className={`mark block w-full px-1.5 py-1.5 text-left ${picked !== undefined && picked !== s.a ? "opacity-45" : ""}`}>
              <span className="flex items-baseline gap-3"><time className="grow">{clock(world.timeAt(s.a))}–{clock(world.timeAt(s.b))}</time><span className="text-xs text-muted">{duration(s.ms)}</span></span>
              <span className="mt-1 flex h-2" style={{ width: `${((s.b - s.a) / longest) * 100}%` }}>{runs(band.slice(s.a, s.b)).map((r) => <i key={r.a} style={{ flex: r.b - r.a, background: r.value || "var(--line)" }} />)}</span>
              <span className="mt-0.5 block truncate text-xs text-muted">{appsIn(shown, s.a, s.b).join("　")}</span>
            </button>
          </li>
        ))}
      </ul>
    </Panel>
  )
}

function appsIn(day: Day, a: number, b: number) {
  const sums = new Map<string, number>()
  for (const used of day.used.slice(a, b)) for (const [app, ms] of used ?? []) sums.set(app, (sums.get(app) ?? 0) + ms)
  return [...sums].filter(([, ms]) => ms >= 60_000).sort((x, y) => y[1] - x[1]).slice(0, 4).map(([app]) => app)
}

// ---- many days ----

export type By = "desk" | "sleep" | "span"
const page = 60

export function DaysPanel({ days, by, onBy, onDay, onClose }: { days: Day[]; by: By; onBy: (by: By) => void; onDay: (date: string) => void; onClose: () => void }) {
  const [turned, setTurned] = useState(false)
  const [most, setMost] = useState(page)
  const whole = days.filter((d) => d.finished && d.activeMs > 0), nights = days.filter((d) => d.asleepMs > 0)
  const span = by === "span"
  const value = (d: Day) => (by === "desk" ? d.activeMs : by === "sleep" ? d.asleepMs : turned ? beginOf(d) : -finishOf(d))
  const list = (by === "sleep" ? nights : whole).toSorted((x, y) => (span ? value(x) - value(y) : turned ? value(x) - value(y) : value(y) - value(x)))
  const top = Math.max(...list.map((d) => Math.abs(value(d))), 1)
  const about = (of: Day[]) => (by === "desk" && guessed(of) ? "≈" : "")
  const { begin, finish } = typical(days)
  const rest = (d: Day) => /[六日]/.test(weekdayName(d.date))
  const apart = [list.filter((d) => !rest(d)), list.filter(rest)]
  const tabs: [By, string, boolean][] = [["desk", "设备使用", whole.length > 0], ["sleep", "睡眠", nights.length > 0], ["span", "几点到几点", whole.length > 0]]
  const title = tabs.filter(([key, , there]) => there || key === by).map(([key, name]) => <button key={key} type="button" aria-pressed={key === by} onClick={() => { onBy(key); setTurned(false) }} className={`mark -my-1 mr-1.5 border-b-3 py-0.5 ${key === by ? "border-you" : "border-transparent font-normal text-muted"}`}>{name}</button>)
  if (!list.length) return <Panel title={title} onClose={onClose}><p className="text-muted">没有记录</p></Panel>
  return (
    <Panel title={title} big={span ? (begin === undefined || finish === undefined ? "" : `${atBin(begin)}–${atBin(finish)}`) : about(list) + hours(mean(list.map(value)))} unit={span ? undefined : "小时"}
      note={!span && apart.every((l) => l.length) && `工作日 ${hours(mean(apart[0].map(value)))}　周末 ${hours(mean(apart[1].map(value)))}`}
      below={<span className="-ml-1.5 flex gap-1">{(span ? ["最晚结束", "最早开始"] : ["最长", "最短"]).map((name, i) => <button key={name} type="button" aria-pressed={turned === !!i} onClick={() => setTurned(!!i)} className={`mark px-1.5 py-0.5 ${turned === !!i ? "font-semibold text-ink" : ""}`}>{name}</button>)}</span>} onClose={onClose}>
      <ul key={`${by} ${turned}`}>
        {list.slice(0, most).map((d, i) => {
          const [a, b] = [beginOf(d), finishOf(d)]
          return (
            <li key={d.date} {...reveal(i + 1)}>
              <button type="button" onClick={() => onDay(d.date)} className="mark block w-full px-1.5 py-1 text-left">
                <span className="flex items-baseline gap-2"><span className="wide w-13 text-[15px]">{monthDay(d.date)}</span><span className="grow text-xs text-muted">{weekdayName(d.date)}</span><span>{span ? `${atBin(a)}–${atBin(b)}` : about([d]) + duration(value(d))}</span></span>
                {span ? <Bar from={a / bins} part={(b - a) / bins} /> : <Bar part={value(d) / top} color={by === "sleep" ? tone.rem : undefined} />}
              </button>
            </li>
          )
        })}
      </ul>
      {list.length > most && <button type="button" className="mt-3 text-muted hover:text-ink" onClick={() => setMost(most + page)}>再显示 {Math.min(page, list.length - most)} 天，共 {list.length} 天</button>}
    </Panel>
  )
}

// ---- one app ----

export function AppPanel({ app, days, colors, onDay, onMonth, onSite, onClose }: { app: App; days: Day[]; colors: Colors; onDay: (date: string) => void; onMonth: () => void; onSite: (host: string) => void; onClose: () => void }) {
  const color = colors.get(app.name.toLowerCase()) ?? tone.other
  const { daily, hourly, longest } = useMemo(() => {
    const daily = days.map((day) => ({ day, ms: spentOn(app.sure ? day.apps : day.unsureApps, app.name) }))
    const hourly = new Float64Array(24)
    let longest = { ms: 0, date: "", at: 0 }
    if (app.sure) for (const day of days) {
      day.used.forEach((u, i) => (hourly[Math.floor(i / 12)] += spentOn(u, app.name)))
      for (const [name, { at, ms }] of day.longest) if (name.toLowerCase() === app.name.toLowerCase() && ms > longest.ms) longest = { ms, date: day.date, at }
    }
    return { daily, hourly: [...hourly], longest }
  }, [app, days])
  const [top, peak] = [Math.max(...daily.map((d) => d.ms), 1), Math.max(...hourly, 1)]
  const on = daily.filter((d) => d.ms > 0), whole = on.filter((d) => d.day.finished)
  const best = daily.reduce((x, y) => (y.ms > x.ms ? y : x))
  const fact = (name: string, value: string, date: string, i: number) => <li {...reveal(i)}><button type="button" onClick={() => onDay(date)} className="mark flex w-full items-baseline gap-3 px-1.5 py-1 text-left"><span className="grow">{name}</span><span className="text-xs text-muted">{monthDay(date)} {weekdayName(date)}</span><span>{value}</span></button></li>
  return (
    <Panel title={app.name} color={color} big={hours(app.ms)} unit="小时" note={`${on.length} 天用过，平均 ${duration(mean((whole.length ? whole : on).map((d) => d.ms)))}`} onClose={onClose}>
      <div {...reveal(1)}>
        <div className="flex h-24 items-end">
          {daily.map(({ day, ms }) => (
            <button key={day.date} type="button" title={`${monthDay(day.date)} ${weekdayName(day.date)}　${duration(ms)}`} aria-label={`${monthDay(day.date)}，${duration(ms)}`} onClick={() => onDay(day.date)} className="group flex h-full grow cursor-pointer items-end px-px hover:bg-well">
              <i className="block w-full ring-1 ring-edge ring-inset" style={{ height: ms ? `max(2px, ${(ms / top) * 100}%)` : 0, background: color }} />
            </button>
          ))}
        </div>
        <p className="flex justify-between border-t border-ink pt-0.5 text-[11px] text-muted"><span>{monthDay(days[0].date)}</span><span>{monthDay(days.at(-1)!.date)}</span></p>
      </div>
      {app.sure && (
        <div {...reveal(2, "mt-5")}>
          <div className="flex h-14 items-end">{hourly.map((ms, i) => <span key={i} title={`${String((i + 6) % 24).padStart(2, "0")} 点　${duration(ms)}`} className="flex h-full grow items-end px-px"><i className="block w-full bg-ink" style={{ height: ms ? `max(1px, ${(ms / peak) * 100}%)` : 0 }} /></span>)}</div>
          <p className="grid grid-cols-4 border-t border-ink pt-0.5 text-[11px] text-muted">{["06", "12", "18", "00"].map((h) => <span key={h}>{h}</span>)}</p>
        </div>
      )}
      <ul className="mt-4 -ml-1.5">
        {fact("用得最多的一天", duration(best.ms), best.day.date, 3)}
        {longest.ms >= 600_000 && fact("最长的一次", `${clock(longest.at)} 起 ${duration(longest.ms)}`, longest.date, 4)}
      </ul>
      <div className="mt-3"><Sites days={days} app={app.name} most={12} onSite={onSite} /></div>
      <button type="button" onClick={onMonth} className="mark mt-3 -ml-1.5 px-1.5 py-1 font-semibold">在一个月里看 ›</button>
    </Panel>
  )
}
