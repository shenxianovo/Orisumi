import { scaleLinear, scaleSymlog } from "d3-scale"
import { count, measure, percent, type Makeup, type Shape } from "./data"

// One texture per way a column can be without a value, used everywhere on the raw pages.
export const textures = [
  { key: "value", label: "有值", className: "bg-sky-700" },
  { key: "empty", label: "明确为空", className: "bg-white shadow-[inset_0_0_0_1px_#0369a1]" },
  { key: "cleared", label: "明确清空", className: "bg-cleared" },
  { key: "unknown", label: "读不到", className: "bg-unknown" },
  { key: "silent", label: "没提到", className: "bg-stone-200" },
] as const

export const silence = (shape: Shape) => (shape === "state" ? "没提到" : "没有记录")

export function Legend() {
  return (
    <div className="flex flex-wrap gap-x-4 gap-y-1 text-xs text-stone-600">
      {textures.map((t) => <span key={t.key}><i className={`mr-1.5 inline-block size-2.5 align-[-1px] ${t.className}`} />{t.label}</span>)}
    </div>
  )
}

export function makeupText(m: Makeup, shape: Shape) {
  return textures.filter((t) => m[t.key] > 0)
    .map((t) => `${t.key === "silent" ? silence(shape) : t.label} ${percent(m[t.key], m.base)}（${count(m[t.key])}）`).join(" · ")
}

export function MakeupBar({ makeup, shape, vertical }: { makeup: Makeup; shape: Shape; vertical?: boolean }) {
  return (
    <span title={vertical ? undefined : makeupText(makeup, shape)}
      className={`flex overflow-hidden ${vertical ? "h-6 w-2.5 flex-col-reverse" : "h-2.5 w-full"} bg-stone-200`}>
      {textures.slice(0, 4).filter((t) => makeup[t.key] > 0).map((t) => (
        // A sliver stays visible however rare the state is.
        <i key={t.key} className={`flex-none ${t.className}`}
          style={{ [vertical ? "height" : "width"]: `max(${(makeup[t.key] / makeup.base) * 100}%, 1px)` }} />
      ))}
    </span>
  )
}

// One tick per percentile, so ticks crowd where the rows are.
export function Rug({ values, unit }: { values: number[]; unit: string }) {
  const [min, max] = [values[0], values[100]]
  if (min === max) return <p className="text-xs text-stone-500">每行都是 {measure(min, unit)}</p>
  const wide = min >= 0 && max > 50 * Math.max(values[50], 1)
  const x = (wide ? scaleSymlog() : scaleLinear()).domain([min, max]).range([1, 279])
  return (
    <div className="w-84">
      <svg viewBox="0 0 280 18" preserveAspectRatio="none" className="block h-4.5 w-full" role="img" aria-label={`中位数 ${measure(values[50], unit)}，最大 ${measure(max, unit)}`}>
        <line x1={0} x2={280} y1={17.5} y2={17.5} stroke="#d6d3d1" />
        {values.map((v, i) => <line key={i} x1={x(v)} x2={x(v)} y1={3} y2={17} stroke="#0369a1" strokeOpacity={0.35} />)}
        <line x1={x(values[50])} x2={x(values[50])} y1={0} y2={18} stroke="#0c4a6e" strokeWidth={2} />
      </svg>
      <p className="flex justify-between gap-2 text-[11px] whitespace-nowrap text-stone-500" title={wide ? "对数刻度" : undefined}>
        <span>{measure(min, unit)}</span>
        <span className="text-stone-800">中位 {measure(values[50], unit)}</span>
        <span>99% ≤ {measure(values[99], unit)}</span>
        <span>{measure(max, unit)}</span>
      </p>
    </div>
  )
}

export function Days({ days, selected, onPick }: { days: Record<string, number>; selected?: string; onPick?: (day: string) => void }) {
  const dates = Object.keys(days)
  if (dates.length === 0) return null
  const from = Date.parse(dates[0])
  const total = Math.round((Date.parse(dates.at(-1)!) - from) / 86_400_000) + 1
  const peak = Math.max(...Object.values(days))
  const width = Math.max(1, 280 / total)
  return (
    <div className="w-70">
      <svg viewBox="0 0 280 26" className="block h-6.5 w-full" role="img" aria-label={`${dates[0]} 至 ${dates.at(-1)}，每天的行数`}>
        <line x1={0} x2={280} y1={25.5} y2={25.5} stroke="#d6d3d1" />
        {dates.map((date) => {
          const h = Math.max(1, Math.sqrt(days[date] / peak) * 24)
          const x = ((Date.parse(date) - from) / 86_400_000 / total) * 280
          return (
            <rect key={date} x={x} y={25 - h} width={Math.max(0.8, width - (width > 3 ? 1 : 0))} height={h} onClick={onPick && (() => onPick(date))}
              className={`${onPick ? "cursor-pointer hover:fill-amber-500" : ""} ${date === selected ? "fill-amber-500" : "fill-sky-700"}`}>
              <title>{`${date}：${count(days[date])} 行${onPick ? "，点击只看这天" : ""}`}</title>
            </rect>
          )
        })}
      </svg>
      <p className="flex justify-between text-[11px] text-stone-500"><span>{dates[0]}</span><span>{dates.length} 天有</span><span>{dates.at(-1)}</span></p>
    </div>
  )
}
