// The numbers of the days in view. The small squares are the colors these things have in the picture.
import type { ReactNode } from "react"
import { atBin, duration, hours, thisDay, weekdayName } from "../data"
import { add, typical, type App, type Day } from "../range"
import { timed, trackOf, tracks } from "../tracks"
import { isProject } from "../tracks/projects"
import { before, isBlank, type Detail } from "../world/model"
import { day as tone, dotted, you, type Colors } from "../world/paint"
import { IconButton } from "./icons"

// Beside the picture they run down, above it they run across.
const figures = "grid grid-cols-[auto_auto] justify-start gap-x-8 gap-y-4 small:grid-cols-[repeat(auto-fill,minmax(6.75rem,1fr))] small:gap-x-3 small:gap-y-2"
const list = "max-w-64 space-y-px text-[13px] small:max-w-none small:columns-[12rem] small:gap-x-6"

// Hours with one decimal, or minutes when it is less than one: the part that counts is the large one.
function Amount({ ms, small }: { ms: number; small?: boolean }) {
  const [big, rest] = (ms < 3_600_000 ? String(Math.floor(ms / 60_000)) : hours(ms)).split(".")
  return (
    <span className="shrink-0" title={duration(ms)}>
      <span className={`wide ${small ? "text-[15px]" : "text-[30px] leading-none small:text-[24px]"}`}>{big}</span>
      {rest && <span className={`wide ${small ? "text-[11px]" : "text-[17px] small:text-[14px]"}`}>.{rest}</span>}
      <span className={`ml-1 text-muted ${small ? "text-[11px]" : "text-xs"}`}>{ms < 3_600_000 ? "分" : "小时"}</span>
    </span>
  )
}

export const Count = ({ n, unit }: { n: number | string; unit?: string }) => <><span className="wide text-[30px] leading-none small:text-[24px]">{typeof n === "number" ? n.toLocaleString("en") : n}</span>{unit && <span className="ml-1 text-xs text-muted">{unit}</span>}</>

export function Figure({ label, color, children, note, wide = "", on, onClick }: { label: string; color?: string; children: ReactNode; note?: string; wide?: string; on?: boolean; onClick?: () => void }) {
  const inside = (
    <>
      <span className="flex items-center gap-1.5 text-xs text-muted">{color && <i className="size-2.5" style={{ background: color }} />}{label}{onClick && <span aria-hidden>›</span>}</span>
      <span className="block whitespace-nowrap">{children}</span>
      {note && <span className="block text-[11px] text-muted">{note}</span>}
    </>
  )
  return onClick ? <button type="button" aria-pressed={on} onClick={onClick} className={`mark -m-1.5 p-1.5 text-left ${on ? "resting" : ""} ${wide}`}>{inside}</button> : <div className={wide}>{inside}</div>
}

// The hours on any device. Of some days only the app in front is known.
const AtDesk = ({ label, ms, of, onClick }: { label: string; ms: number; of: Day[]; onClick: () => void }) => (
  <Figure label={label} onClick={ms ? onClick : undefined} note={ms && guessed(of) ? "按键鼠估算" : undefined}>
    {ms ? <Amount ms={ms} /> : <span className="text-[15px] leading-[30px]">无法判断</span>}
  </Figure>
)

export const mean = (list: number[]) => (list.length ? list.reduce((n, v) => n + v, 0) / list.length : 0)
const saidIn = (days: Day[]) => days.reduce((n, d) => n + d.records.filter((r) => isProject(r.key)).length, 0)
// Without idle detection the hours are worked out from keys and clicks.
export const guessed = (days: Day[]) => days.reduce((n, d) => n + d.estimatedMs, 0) > days.reduce((n, d) => n + d.activeMs, 0) / 2

type Opens = Record<"onDesk" | "onSleep" | "onSaid" | "onPulse" | "onWalked" | "onLiked", () => void>
export function DayFigures({ day, detail, onDesk, onSleep, onSaid, onPulse, onPressed, onWalked, onLiked }: { day: Day; detail: Detail | undefined; onPressed: (click: boolean) => void } & Opens) {
  const said = saidIn([day])
  const liked = day.records.filter((r) => r.key === "liked").length
  if (isBlank(day, detail)) return detail ? <p className="text-muted">没有记录</p> : null
  const beats = detail?.heart.slice(before).flatMap((h) => h ?? []) ?? []
  const [typed, clicked, walked] = [detail?.keys, detail?.clicks, detail?.steps].map((l) => l?.reduce((n, v) => n + v, 0) ?? 0)
  const [slow, fast] = [Math.min(...beats), Math.max(...beats)].map(Math.round)
  return (
    <div className={figures}>
      {(day.activeMs > 0 || day.unsureApps.size > 0) && <AtDesk label="设备使用" ms={day.activeMs} of={[day]} onClick={onDesk} />}
      {day.asleepMs > 0 && <Figure label="睡眠" color={tone.rem} onClick={detail && onSleep}><Amount ms={day.asleepMs} /></Figure>}
      {said > 0 && <Figure label="说的话" color={you} onClick={onSaid}><Count n={said} unit="句" /></Figure>}
      {beats.length > 0 && <Figure label="心率" color={tone.heart} onClick={onPulse}><Count n={slow === fast ? slow : `${slow}–${fast}`} /></Figure>}
      {typed > 0 && <Figure label="键盘" onClick={() => onPressed(false)}><Count n={typed} unit="次" /></Figure>}
      {clicked > 0 && <Figure label="鼠标" onClick={() => onPressed(true)}><Count n={clicked} unit="次" /></Figure>}
      {walked > 0 && <Figure label="走路" onClick={onWalked}><Count n={walked} unit="步" /></Figure>}
      {liked > 0 && <Figure label="赞过" onClick={onLiked}><Count n={liked} unit="条" /></Figure>}
    </div>
  )
}

export function RangeFigures({ days, onSaid, onDays }: { days: Day[]; onSaid: () => void; onDays: (by: "desk" | "sleep" | "span") => void }) {
  const whole = days.filter((d) => d.finished && d.activeMs > 0)
  const unsure = !days.some((d) => d.activeMs > 0) && days.some((d) => d.unsureApps.size > 0)
  const nights = days.filter((d) => d.asleepMs > 0)
  const { begin, finish } = typical(days)
  const said = saidIn(days)
  return (
    <div className={figures}>
      {(whole.length > 0 || unsure) && <AtDesk label="平均每天设备使用" ms={mean(whole.map((d) => d.activeMs))} of={whole} onClick={() => onDays("desk")} />}
      {nights.length > 0 && <Figure label="平均睡眠" color={tone.rem} onClick={() => onDays("sleep")}><Amount ms={mean(nights.map((d) => d.asleepMs))} /></Figure>}
      {begin !== undefined && finish !== undefined && <Figure label="通常从几点到几点" wide="col-span-2" onClick={() => onDays("span")}><Count n={`${atBin(begin)}–${atBin(finish)}`} /></Figure>}
      {said > 0 && <Figure label="说的话" color={you} onClick={onSaid}><Count n={said} unit="句" /></Figure>}
    </div>
  )
}

// Where a browser went: visits say which one they were made with, in a word that is part of its name.
export function Sites({ days, app, most = 6, chosen, onSite }: { days: Day[]; app: string; most?: number; chosen?: string; onSite: (host: string) => void }) {
  const sums = new Map<string, number>()
  for (const [browser, sites] of days.flatMap((d) => [...d.sites])) if (app.toLowerCase().includes(browser)) for (const [host, n] of sites) add(sums, host, n)
  return sums.size > 0 && (
    <ul className="pb-1.5 pl-[12px]">
      {[...sums].sort((a, b) => b[1] - a[1]).slice(0, most).map(([host, n]) => (
        <li key={host}>
          <button type="button" aria-pressed={chosen === host} onClick={() => onSite(host)} className={`mark flex w-full items-baseline gap-2 px-1.5 text-left ${chosen && chosen !== host ? "opacity-45" : ""}`}>
            <span className="min-w-0 grow truncate">{host}</span>
            <span className="shrink-0">{n.toLocaleString("en")}<span className="ml-1 text-[11px] text-muted">次</span></span>
          </button>
        </li>
      ))}
    </ul>
  )
}

export function Apps({ apps, days, colors, most = 8, chosen, site, onChoose, onSite }: { apps: App[]; days: Day[]; colors: Colors; most?: number; chosen?: string; site?: string; onChoose: (app: string | undefined) => void; onSite: (host: string) => void }) {
  return (
    <ul className={list}>
      {apps.filter((a) => a.ms >= 60_000).slice(0, most).map((a) => {
        const on = chosen?.toLowerCase() === a.name.toLowerCase()
        const color = colors.get(a.name.toLowerCase()) ?? tone.other
        return (
          <li key={a.name} className="break-inside-avoid">
            <button type="button" aria-pressed={on} onClick={() => onChoose(on ? undefined : a.name)} className={`mark -mx-1.5 flex w-[calc(100%+0.75rem)] items-center gap-2 px-1.5 py-0.5 text-left ${chosen && !on ? "opacity-45" : ""}`}>
              <i className="size-2.5 shrink-0 ring-1 ring-edge" style={{ background: a.sure ? color : dotted(color, 3.3) }} />
              <span className="min-w-0 grow truncate">{a.name}</span>
              <Amount ms={a.ms} small />
            </button>
            {on && <Sites days={days} app={a.name} chosen={site} onSite={onSite} />}
          </li>
        )
      })}
    </ul>
  )
}

// What the person said in each project, and below it what else they did.
export function Doings({ days, chosen, onChoose }: { days: Day[]; chosen?: string; onChoose: (key: string | undefined, name: string) => void }) {
  const all = Map.groupBy(days.flatMap((d) => d.records.filter(timed)), (r) => r.key)
  const projects = [...all].filter(([key]) => isProject(key)).sort((a, b) => b[1].length - a[1].length).slice(0, 6)
  const others = [...all].filter(([key]) => !isProject(key)).sort(([a], [b]) => tracks.indexOf(trackOf(a)) - tracks.indexOf(trackOf(b)))
  return [projects, others].map((group, i) => group.length > 0 && (
    <ul key={i} className={list}>
      {group.map(([key, records]) => (
        <li key={key}>
          <button type="button" aria-pressed={chosen === key} onClick={() => onChoose(chosen === key ? undefined : key, records[0].label)} className={`mark -mx-1.5 flex w-[calc(100%+0.75rem)] items-center gap-2 px-1.5 py-0.5 text-left ${chosen && chosen !== key ? "opacity-45" : ""}`}>
            <i className="size-2.5 shrink-0" style={{ background: you }} />
            <span className="min-w-0 grow truncate">{records[0].label}</span>
            <span className="shrink-0"><span className="wide text-[15px]">{records.length.toLocaleString("en")}</span><span className="ml-1 text-[11px] text-muted">{trackOf(key).unit}</span></span>
          </button>
        </li>
      ))}
    </ul>
  ))
}

// The large one leads to the days around it: from a day to its month, from there to the year.
export function Title({ big, children, up, onUp, onBack, onNext }: { big: string; children?: ReactNode; up?: string; onUp?: () => void; onBack?: () => void; onNext?: () => void }) {
  return (
    <div className="enter flex items-end gap-3">
      <h1 className="wide text-[58px] leading-[0.8] whitespace-nowrap small:text-[42px]">{onUp ? <button type="button" title={up} onClick={onUp} className="mark -m-1.5 p-1.5 [font:inherit] tracking-[inherit]">{big}</button> : big}</h1>
      <div className="-mb-1 shrink-0">
        <p className="mb-1 flex h-5 items-center gap-1.5 text-[13px] whitespace-nowrap">{children}</p>
        <nav className="-ml-1.5 flex">
          <IconButton icon="back" label="往前" className="p-1.5 disabled:opacity-25" onClick={onBack} disabled={!onBack} />
          <IconButton icon="next" label="往后" className="p-1.5 disabled:opacity-25" onClick={onNext} disabled={!onNext} />
        </nav>
      </div>
    </div>
  )
}

export function Today({ date, onToday }: { date: string; onToday: () => void }) {
  return <>{weekdayName(date)}{date === thisDay() ? <span className="bg-you px-1.5 text-xs leading-5 text-black">今天</span> : <button type="button" className="mark border border-line px-1.5 text-xs leading-[18px]" onClick={onToday}>回到今天</button>}</>
}
