// Every day of one table, a month to a line: how much it wrote, and where it wrote nothing.
import { useMemo } from "react"
import { today } from "../data"
import { count, lastOf, monthsBetween } from "./data"
import { Blocks, dotted, tip, useSize, vars } from "./marks"

export function Months({ days, selected, color, small, onPick }: { days: Record<string, number>; selected?: string; color: string; small: boolean; onPick: (day: string) => void }) {
  const [ref, width] = useSize<HTMLDivElement>()
  const dates = Object.keys(days).sort()
  const months = useMemo(() => (dates.length ? monthsBetween(dates[0].slice(0, 7), [dates.at(-1)!, today()].sort()[1].slice(0, 7)) : []), [days])
  const [left, right] = small ? [44, 0] : [76, 84]
  const step = Math.max(0, width - left - right) / 31
  const deep = Math.min(6, step * 0.25)
  const [pitch, tall, top] = [40, 28, 20]
  const peak = Math.max(...Object.values(days), 1)
  const base = (i: number) => top + (i + 1) * pitch - 4
  const heightOf = (date: string) => (days[date] ? Math.max(1.6, Math.sqrt(days[date] / peak) * tall) : 0)
  const blockOf = (date: string) => ({ x: left + (Number(date.slice(8)) - 1) * step, w: Math.max(0.6, step - deep - 1), h: heightOf(date) })
  const spot = (e: React.PointerEvent | React.MouseEvent) => {
    const box = ref.current!.getBoundingClientRect()
    const i = Math.floor((e.clientY - box.top - top) / pitch), day = Math.floor((e.clientX - box.left - left) / step) + 1
    const date = `${months[i]}-${String(day).padStart(2, "0")}`
    return months[i] && day > 0 && date <= lastOf(months[i]) && date <= [today(), dates.at(-1)!].sort()[1] ? { i, date } : undefined
  }
  const move = (e: React.PointerEvent) => {
    const at = spot(e)
    ref.current!.style.cursor = at && days[at.date] ? "pointer" : ""
    if (!at) return tip(undefined)
    const box = ref.current!.getBoundingClientRect(), b = blockOf(at.date), h = b.h || 16
    tip({ x: box.left + b.x, y: box.top + base(at.i) - h, w: b.w, h, title: at.date, more: days[at.date] ? `${count(days[at.date])} 行` : "没有写入" }, e.pointerType)
  }
  return (
    <div ref={ref} className="relative" style={{ height: base(months.length - 1) + 8 }} onPointerMove={move} onPointerLeave={() => tip(undefined)} onClick={(e) => { const at = spot(e); if (at && days[at.date]) onPick(at.date) }}>
      {width > 0 && (
        <svg width={width} height={base(months.length - 1) + 8} className="absolute inset-0 overflow-visible" role="img" aria-label="这张表每天写入的行数">
          {[1, 5, 10, 15, 20, 25, 30].map((d) => <text key={d} x={left + (d - 1) * step} y={11} className="wide fill-muted text-[11px]">{d}</text>)}
          {months.map((m, i) => {
            const written = dates.filter((d) => d.startsWith(m)), chosen = (d: string) => !!selected && d.startsWith(selected)
            const end = [lastOf(m), today()].sort()[0]
            return (
              <g key={m}>
                <path d={`M${left} ${base(i)}H${left + Number((end < m ? lastOf(m) : end).slice(8)) * step}`} className="stroke-ink/15" />
                <g className="stand" style={vars({ "--after": `${Math.min(i, 16) * 18}ms` })}>
                  <Blocks blocks={written.filter((d) => !chosen(d)).map(blockOf)} base={base(i)} deep={deep} color={color} />
                  <Blocks blocks={written.filter(chosen).map(blockOf)} base={base(i)} deep={deep} color="#f7d800" />
                </g>
                {right > 0 && written.length > 0 && <text x={width} y={base(i)} textAnchor="end" onClick={(e) => { e.stopPropagation(); onPick(m) }} className="cursor-pointer fill-muted text-[11px] hover:fill-ink">{count(written.reduce((n, d) => n + days[d], 0))} 行</text>}
              </g>
            )
          })}
        </svg>
      )}
      {months.map((m, i) => dates.some((d) => d.startsWith(m)) ? (
        <button key={m} type="button" aria-pressed={selected === m} aria-label={`${m} 整月`} onClick={(e) => { e.stopPropagation(); onPick(m) }} className={`mark wide absolute left-0 -ml-1.5 px-1.5 py-1 text-[13px] leading-4 ${selected === m ? "bg-you text-[#17191c]" : ""}`} style={{ top: base(i) - 20 }}>{named(m, i)}</button>
      ) : <span key={m} className="wide absolute left-0 py-1 text-[13px] leading-4 text-muted" style={{ top: base(i) - 20 }}>{named(m, i)}</span>)}
    </div>
  )

  function named(month: string, i: number) { return !small && (i === 0 || month.endsWith("-01")) ? month.replace("-", ".") : dotted(month) }
}
