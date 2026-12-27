import { useEffect, useLayoutEffect, useMemo, useRef, useState, type CSSProperties, type ReactNode } from "react"
import { trackPaints } from "../tracks"
import { day as tone, givenPaints, keepPaints, paintsOf, type Colors } from "../world/paint"
import { count, isMonth, measure, percent, silence, type Makeup, type Shape, type Source } from "./data"

// ---- paint ----

// A source with a lane has the paint of that. The others get these, in the order of their size.
const paints = ["#2f5fe8", "#2f3338", "#8d72e8", "#8a9aa8", "#5f9f38", "#8a5a34", "#a6dccb", "#cdb4f0"]
const place = "orisumi.sources"
export function useSourcePaints(sources: Source[]): Colors {
  const others = useMemo(() => paintsOf(sources.filter((s) => !trackPaints.has(s.name)), givenPaints(place, paints), paints), [sources])
  useEffect(() => { if (others.size) keepPaints(others, place) }, [others])
  return useMemo(() => new Map([...trackPaints, ...others]), [others])
}
export const paintOf = (colors: Colors, source: string) => colors.get(source) ?? tone.other

// What is written on a paint, once it has been thinned with white.
export function inkOn(paint: string, white = 0) {
  const [r, g, b] = [1, 3, 5].map((i) => { const v = parseInt(paint.slice(i, i + 2), 16); return v + (255 - v) * white })
  return r * 0.3 + g * 0.59 + b * 0.11 > 158 ? "#17191c" : "#ffffff"
}
export const vars = (v: Record<`--${string}`, string>, more?: CSSProperties) => ({ ...v, ...more }) as CSSProperties
export const thinned = (paint: string, white: number) => `color-mix(in srgb, ${paint}, #fff ${Math.round(white * 100)}%)`

// ---- the ways a column can be without a value, the same on every page ----

export const textures = [
  { key: "value", label: "有值", className: "bg-(--fill)" },
  { key: "empty", label: "明确为空", className: "is-empty" },
  { key: "cleared", label: "明确清空", className: "is-cleared" },
  { key: "unknown", label: "读不到", className: "is-unknown" },
  { key: "silent", label: "没提到", className: "bg-well" },
] as const
export type Kind = (typeof textures)[number]["key"]

export const labelOf = (t: (typeof textures)[number], shape: Shape) => (t.key === "silent" ? silence(shape) : t.label)
export const whereOf = (field: string, key: Kind) => (key === "empty" ? `${field}=` : `${field}:${key === "silent" ? "null" : key}`)

// One of them can be picked, if any column here has it: then only those stand out.
export function Legend({ makeups, shape = "state", lit, onLit }: { makeups: Makeup[]; shape?: Shape; lit?: Kind; onLit: (kind: Kind | undefined) => void }) {
  return (
    <ul className="-ml-1.5 flex flex-wrap gap-x-1 gap-y-0.5 text-xs text-muted" style={vars({ "--fill": "var(--ink)" })}>
      {textures.map((t) => <li key={t.key}><button type="button" disabled={!makeups.some((m) => m[t.key] > 0)} aria-pressed={lit === t.key} onClick={() => onLit(lit === t.key ? undefined : t.key)} className={`mark flex items-center gap-1.5 px-1.5 py-0.5 disabled:cursor-default ${lit === t.key ? "bg-you text-[#17191c]" : lit ? "opacity-45" : ""}`}><i className={`size-2.5 ${t.className}`} />{labelOf(t, shape)}</button></li>)}
    </ul>
  )
}

export function makeupText(m: Makeup, shape: Shape) {
  return m.base ? textures.filter((t) => m[t.key] > 0).map((t) => `${labelOf(t, shape)}\u00a0${percent(m[t.key], m.base)}`).join("　") : "没有数据"
}

// One column of a table as a slot that is filled as far as the rows have it. A sliver stays visible however rare the state is.
export function Slot({ makeup, className = "" }: { makeup: Makeup; className?: string }) {
  return (
    <span className={`flex flex-col-reverse overflow-hidden ${className}`}>
      {textures.slice(0, 4).filter((t) => makeup[t.key] > 0).map((t) => <i key={t.key} className={`flex-none ${t.className}`} style={{ height: `max(${(makeup[t.key] / makeup.base) * 100}%, 1.5px)` }} />)}
    </span>
  )
}

// The same ways inside a sheet, where the word has to be readable on them.
export const State = ({ kind, children }: { kind: "unknown" | "cleared"; children: ReactNode }) => <span className={`px-1.5 py-px ${kind === "unknown" ? "is-unknown" : "is-cleared"}`} style={vars({ "--fill": "var(--ink)" })}><span className="bg-ground px-1">{children}</span></span>

// ---- coming in ----

// What is there when the page comes takes its turn; what is added to it later comes at once.
export function useTurns(of: number) {
  const [born] = useState(() => performance.now())
  return (i: number) => (performance.now() - born < 300 ? Math.round(i * Math.min(9, 320 / of)) : 0)
}
// Its turn is given once: a thing that is drawn anew does not come in again.
export function useTurn(after: number) {
  const [kept] = useState(after)
  return `${kept}ms`
}

// Escape closes what is open here before the page takes it for itself.
export function useEscape(open: boolean, close: () => void) {
  useEffect(() => {
    if (!open) return
    const key = (e: KeyboardEvent) => { if (e.key === "Escape") { e.stopPropagation(); close() } }
    addEventListener("keydown", key, true)
    return () => removeEventListener("keydown", key, true)
  })
}

// ---- size ----

export function useSize<T extends HTMLElement>() {
  const ref = useRef<T>(null)
  const [width, setWidth] = useState(0)
  useLayoutEffect(() => {
    const watch = new ResizeObserver(([e]) => setWidth(e.contentRect.width))
    watch.observe(ref.current!)
    setWidth(ref.current!.clientWidth)
    return () => watch.disconnect()
  }, [])
  return [ref, width] as const
}

// ---- blocks in a row, many at a time ----

// Neighbours must stand at least `deep` apart: then none hides a part of another, and all of them are three shapes.
export function Blocks({ blocks, base, deep, color }: { blocks: { x: number; w: number; h: number }[]; base: number; deep: number; color: string }) {
  const up = deep * 0.8
  const [top, side, front] = [
    blocks.map((b) => `M${b.x} ${base - b.h}l${deep} ${-up}h${b.w}l${-deep} ${up}z`).join(""),
    blocks.map((b) => `M${b.x + b.w} ${base - b.h}l${deep} ${-up}v${b.h}l${-deep} ${up}z`).join(""),
    blocks.map((b) => `M${b.x} ${base - b.h}h${b.w}v${b.h}h${-b.w}z`).join(""),
  ]
  return <><path d={top} style={{ fill: thinned(color, 0.24) }} /><path d={side} style={{ fill: `color-mix(in srgb, ${color}, #1a1d22 30%)` }} /><path d={front} style={{ fill: color }} /></>
}

const dayMs = 86_400_000
export const dayNo = (date: string) => Math.round(Date.parse(date) / dayMs)
export const dateOf = (no: number) => new Date(no * dayMs).toISOString().slice(0, 10)
export const dotted = (date: string) => date.slice(5).replace("-", ".")
export const spelled = (day: string) => (isMonth(day) ? day.replace("-", ".") : `${dotted(day)}　0–24 点`)

// Rows per day, from the first one to the last. What is selected is a day or a month; where days are too thin to point at, months are what is picked.
export function DayBars({ days, selected, color, tall = 60, onPick }: { days: Record<string, number>; selected?: string; color: string; tall?: number; onPick?: (day: string | undefined) => void }) {
  const [ref, width] = useSize<HTMLDivElement>()
  const dates = Object.keys(days).sort()
  const [first, last] = [dates[0], dates.at(-1)].map((d) => (d ? dayNo(d) : 0))
  const step = Math.min(34, (width - 10) / (last - first + 1))
  const deep = Math.min(7, step * 0.28)
  const peak = Math.max(...Object.values(days), 1)
  const base = tall + 8
  const blockOf = (date: string) => ({ x: (dayNo(date) - first) * step, w: Math.max(0.6, step - deep - (step > 8 ? 1 : 0)), h: Math.max(1.5, Math.sqrt(days[date] / peak) * tall) })
  const every = [1, 2, 7, 14, 30, 61, 122, 365, 730, 1826].find((n) => n * step > (n < 365 ? 52 : 84)) ?? 3652
  // The first label of a year spells it, and needs the room of two.
  const spells = (no: number) => no === first || dateOf(no).slice(0, 4) !== dateOf(no - every).slice(0, 4)
  const labels = Array.from({ length: Math.ceil((last - first + 1) / every) }, (_, i) => first + i * every).filter((no) => no === first || ((every * step > 84 || !spells(no - every)) && (no - first) * step + (spells(no) ? 76 : 36) <= width))
  const months = useMemo(() => { const all: Record<string, number> = {}; for (const [d, n] of Object.entries(days)) all[d.slice(0, 7)] = (all[d.slice(0, 7)] ?? 0) + n; return all }, [days])
  const rows = step < 1.5 ? months : days
  const at = (e: React.PointerEvent | React.MouseEvent) => dateOf(first + Math.floor((e.clientX - ref.current!.getBoundingClientRect().left) / step)).slice(0, step < 1.5 ? 7 : 10)
  return (
    <div ref={ref} className={onPick ? "cursor-pointer" : ""} role="img" aria-label={dates.length ? `${dates[0]} 至 ${dates.at(-1)}，${dates.length} 天有数据` : "没有数据"}
      onPointerLeave={() => tip(undefined)} onClick={onPick && ((e) => { const d = at(e); if (rows[d]) onPick(d === selected ? undefined : d) })}
      onPointerMove={(e) => {
        const d = at(e), box = ref.current!.getBoundingClientRect()
        if (!rows[d]) return tip(undefined)
        const under = isMonth(d) ? dates.filter((o) => o.startsWith(d)).map(blockOf) : [blockOf(d)]
        const [b, last, h] = [under[0], under.at(-1)!, Math.max(...under.map((u) => u.h))]
        tip({ x: box.left + b.x, y: box.top + base - h, w: last.x + last.w - b.x, h, title: d, more: `${count(rows[d])} 行` }, e.pointerType)
      }}>
      {width > 0 && dates.length > 0 && (
        <svg width={width} height={base + 20} className="block overflow-visible">
          <path d={`M0 ${base}H${width}`} className="stroke-line" />
          <g className="stand">
            <Blocks blocks={dates.filter((d) => !selected || !d.startsWith(selected)).map(blockOf)} base={base} deep={deep} color={color} />
            {selected && <Blocks blocks={dates.filter((d) => d.startsWith(selected)).map(blockOf)} base={base} deep={deep} color="#f7d800" />}
          </g>
          {labels.map((no) => <text key={no} x={(no - first) * step} y={base + 16} className="wide fill-muted text-[11px]">{spells(no) ? dateOf(no).replaceAll("-", ".") : dotted(dateOf(no))}</text>)}
        </svg>
      )}
    </div>
  )
}

// Every row in a line, from the smallest value to the largest: the width is the rows, the height the value.
export function Profile({ values, lit, className = "" }: { values: number[]; lit?: End; className?: string }) {
  const [min, max] = [values[0], values[100]]
  const steep = isSteep(values)
  const y = (v: number) => { const k = max === min ? 1 : steep ? Math.log1p(v - min) / Math.log1p(max - min) : (v - min) / (max - min); return 100 - (6 + k * 94) }
  const over = (from: number, to: number) => Array.from({ length: to - from }, (_, i) => `V${y(values[from + i + 1])}H${from + i + 1}`).join("")
  const line = over(0, 100)
  return (
    <svg viewBox="0 0 100 100" preserveAspectRatio="none" className={`block overflow-visible ${className}`} aria-hidden>
      <path d={`M0 100${line}V100z`} className="fill-(--b)" />
      {lit && <path d={`M${lit.from} 100${over(lit.from, lit.to)}V100z`} className="fill-you" />}
      <path d={`M0 ${y(values[1])}${line}`} vectorEffect="non-scaling-stroke" strokeWidth={3} style={{ fill: "none", stroke: "color-mix(in srgb, var(--b), #fff 35%)" }} />
    </svg>
  )
}
export const isSteep = (values: number[]) => values[0] >= 0 && values[100] > 50 * Math.max(values[50], 1)

// From a place in that line to the nearer end of it, with every row that has the same value as there.
type End = { from: number; to: number; range: string; text: string }
function endAt(values: number[], place: number, unit: string): End | undefined {
  const [low, high] = [values[place], values[place + 1]]
  const up = { from: values.findIndex((v) => v >= low), to: 100, range: `${low}..`, text: `≥ ${measure(low, unit)}` }
  const down = { from: 0, to: values.findLastIndex((v) => v <= high), range: `..${high}`, text: `≤ ${measure(high, unit)}` }
  return (place < 50 ? [down, up] : [up, down]).find((e) => e.to - e.from < 100)
}

export function Spread({ values, unit, onRange }: { values: number[]; unit: string; onRange: (range: string) => void }) {
  const [lit, setLit] = useState<End>()
  if (values[0] === values[100]) return <p>全部为 {measure(values[0], unit)}</p>
  const under = (e: React.PointerEvent | React.MouseEvent) => { const { left, width } = e.currentTarget.getBoundingClientRect(); return endAt(values, Math.min(99, Math.max(0, Math.floor(((e.clientX - left) / width) * 100))), unit) }
  const at = (i: number, before = "") => <button type="button" onClick={() => onRange(i ? `${values[i]}..` : `..${values[i]}`)} className="mark -mx-1 px-1">{before}{measure(values[i], unit)}</button>
  return (
    <div>
      <div className="cursor-pointer" onClick={(e) => { const end = lit ?? under(e); if (end) onRange(end.range) }} onPointerLeave={() => { setLit(undefined); tip(undefined) }}
        onPointerMove={(e) => {
          if (e.pointerType === "touch") return
          const end = under(e), { left, top, width, height } = e.currentTarget.getBoundingClientRect()
          setLit(end)
          tip(end && { x: left + (end.from / 100) * width, y: top, w: ((end.to - end.from) / 100) * width, h: height, title: end.text, more: `约 ${end.to - end.from}%` })
        }}>
        <Profile values={values} lit={lit} className="h-14 w-full" />
      </div>
      <p className="mt-1.5 flex justify-between gap-3 text-[11px] whitespace-nowrap text-muted">
        {at(0)}<span className="text-ink">{at(50, "中位 ")}</span>{at(99, "1% ≥ ")}{at(100)}
      </p>
      {isSteep(values) && <p className="text-[11px] text-muted">对数刻度</p>}
    </div>
  )
}

// ---- what the pointer is on ----

type Tip = { x: number; y: number; w: number; h: number; title: string; more?: string; text?: string }
let show: ((t: Tip | undefined) => void) | undefined
// A finger does not hover: what it touched would stay marked.
export const tip = (t: Tip | undefined, pointer?: string) => show?.(pointer === "touch" ? undefined : t)
export const tipFor = (title: string, more?: string, text?: string) => ({
  onPointerEnter: (e: React.PointerEvent) => { const { left, top, width, height } = e.currentTarget.getBoundingClientRect(); tip({ x: left, y: top, w: width, h: height, title, more, text }, e.pointerType) },
  onPointerLeave: () => tip(undefined),
})

// Where a touch opens nothing, it says what is there.
export const tapFor = (title: string, more?: string, text?: string) => ({
  ...tipFor(title, more, text),
  onClick: (e: React.MouseEvent) => { e.stopPropagation(); const { left, top, width, height } = e.currentTarget.getBoundingClientRect(); tip({ x: left, y: top, w: width, h: height, title, more, text }) },
})

// Brackets around it and a line to what it is called, as in the picture of a day.
export function Tips(): ReactNode {
  const [t, setT] = useState<Tip>()
  const label = useRef<HTMLDivElement>(null)
  const [size, setSize] = useState({ w: 0, h: 0 })
  useEffect(() => {
    show = setT
    const away = () => setT(undefined)
    addEventListener("scroll", away, true); addEventListener("click", away)
    return () => { show = undefined; removeEventListener("scroll", away, true); removeEventListener("click", away) }
  }, [])
  useLayoutEffect(() => { if (t) setSize({ w: label.current!.offsetWidth, h: label.current!.offsetHeight }) }, [t])
  if (!t) return null
  const [x0, y0, x1, y1] = [t.x - 5, t.y - 5, t.x + t.w + 5, t.y + t.h + 5]
  const right = x1 + 30 + size.w < innerWidth - 12
  const up = y0 - size.h > 24
  const [fx, fy] = [right ? x1 : x0, up ? y0 : y1]
  const [tx, ty] = [fx + (right ? 18 : -18), fy + (up ? -18 : 18)]
  return (
    <div className="pointer-events-none fixed inset-0 z-30 overflow-hidden" aria-hidden>
      <div className="brackets absolute" style={{ left: x0, top: y0, width: x1 - x0, height: y1 - y0, backgroundSize: x1 - x0 < 30 ? "5px 2px, 2px 8px, 5px 2px, 2px 8px, 5px 2px, 2px 8px, 5px 2px, 2px 8px" : undefined }} />
      <svg className="absolute inset-0 size-full"><path d={`M${fx} ${fy}L${tx} ${ty}h${right ? 8 : -8}`} className="fill-none stroke-ink" strokeWidth={1.5} /></svg>
      <div ref={label} className="absolute w-max max-w-[min(24rem,100vw-1rem)]" style={{ left: Math.max(8, right ? tx + 8 : tx - 8 - size.w), top: up ? ty - size.h + 13 : ty - 13 }}>
        <p className="flex w-fit max-w-full flex-wrap gap-x-3 bg-ink px-2 py-[3px] text-[13px] leading-5 text-ground"><b className="font-semibold wrap-anywhere">{t.title}</b>{t.more && <span className="break-keep opacity-75">{t.more}</span>}</p>
        {t.text && <p className="w-fit max-w-full bg-glass px-2 py-1 text-xs wrap-anywhere text-ink">{t.text}</p>}
      </div>
    </div>
  )
}
