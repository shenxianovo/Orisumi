// Every table on one line of days: which days it wrote on, and how much. Below it all the days there are, and the part that is shown.
import { useQueries } from "@tanstack/react-query"
import { memo, useMemo, useState, type PointerEvent } from "react"
import { addDays, today } from "../data"
import type { Colors } from "../world/paint"
import { count, dayOf, daysOf, nameOf, rowsOf, timeOf, type Source, type Table } from "./data"
import { Blocks, dateOf, dayNo, dotted, paintOf, tip, useSize, useTurn, useTurns, vars } from "./marks"

type Lane = { table: Table; color: string; y: number; source?: string }
const deep = 4

export function Calendar({ sources, colors, device, day, until, small, onUntil, onDay, onSource, onOpen }: {
  sources: Source[]; colors: Colors; device?: string; day?: string; until?: string; small: boolean; onUntil: (day: string) => void; onDay: (day: string | undefined, until: string | undefined) => void; onSource: (source: string) => void; onOpen: (table: string, day?: string) => void
}) {
  const [ref, width] = useSize<HTMLDivElement>()
  const written = useMemo(() => sources.map((s) => ({ ...s, tables: s.tables.filter((t) => rowsOf(t.parts) > 0 && timeOf(t)) })).filter((s) => s.tables.length), [sources])
  const tables = written.flatMap((s) => s.tables)
  const turn = useTurns(tables.length)
  const read = useQueries({ queries: tables.map((t) => daysOf(t, { where: [], device })) })
  const failed = read.find((r) => r.error)?.error
  const missing = read.filter((r) => r.isPending).length

  // ---- across: the days ----
  const left = small ? 112 : 172
  const room = Math.max(0, width - left - 8)
  // The months of segments are those of UTC, the days are the reader's: around midnight they are not the same.
  const earliest = tables.flatMap((t) => t.parts.filter((p) => p.rows > 0 && p.first !== undefined).map((p) => dayOf(p.first!))).sort()[0] ?? today()
  const first = dayNo(`${earliest.slice(0, 7)}-01`)
  const total = dayNo(today()) - first + 1
  const shown = Math.min(total, Math.max(14, Math.min(60, Math.floor(room / 19))))
  const end = until ?? (day && day <= addDays(today(), -shown) ? addDays(day, Math.floor(shown / 2)) : today())
  const start = Math.max(0, Math.min(total - shown, dayNo(end) - first - shown + 1))
  const step = room / shown
  const x = (no: number) => left + (no - first - start) * step

  // ---- down: the tables ----
  const gap = small ? 22 : 6
  const pitch = small ? 21 : Math.max(9.6, (innerHeight - 88 - 102 - 14 - written.length * gap) / Math.max(1, tables.length))
  const lanes: Lane[] = []
  let y = 14
  for (const s of written) { y += gap; for (const [i, table] of s.tables.entries()) lanes.push({ table, color: paintOf(colors, s.name), y: (y += pitch), source: i === 0 ? s.name : undefined }) }
  const bottom = y

  const stamp = read.reduce((n, r) => n + r.dataUpdatedAt, 0) + read.length
  const sums = useMemo(() => {
    const all = new Float64Array(total)
    for (const r of read) for (const [d, n] of Object.entries(r.data ?? {})) { const i = dayNo(d) - first; if (i >= 0 && i < total) all[i] += n }
    return all
  }, [stamp, first, total])
  const most = Math.max(...sums, 1)

  // Each table against its own busiest day of those shown: tables differ a thousandfold.
  const tall = Math.min(24, pitch * 1.65)
  const heights = useMemo(() => read.map((r) => {
    const list = Array.from({ length: shown }, (_, i) => r.data?.[dateOf(first + start + i)] ?? 0)
    const peak = Math.max(...list, 1)
    return list.map((n) => (n ? Math.max(1.6, Math.sqrt(n / peak) * tall) : 0))
  }), [stamp, first, start, shown, tall])

  const [over, setOver] = useState<{ lane: number; no: number }>()
  const spot = (e: PointerEvent | React.MouseEvent) => {
    const box = ref.current!.getBoundingClientRect()
    const no = first + start + Math.floor((e.clientX - box.left - left) / step)
    if (no < first + start || no >= first + start + shown) return
    // A tall block stands before the lanes above its own: the nearest one that covers the spot, or else the lane itself.
    const down = e.clientY - box.top, along = e.clientX - box.left - x(no)
    let lane = lanes.findLastIndex((l, i) => { const h = heights[i]?.[no - first - start]; return !!h && down <= l.y + 1 && down >= l.y - h - Math.min(along, deep) * 0.8 })
    if (lane < 0) lane = lanes.findIndex((l) => down <= l.y + 1 && down > l.y - pitch + 1)
    return lane >= 0 ? { lane, no } : undefined
  }
  const move = (e: PointerEvent) => {
    const at = spot(e)
    if (at?.lane === over?.lane && at?.no === over?.no) return
    setOver(e.pointerType === "touch" ? undefined : at)
    if (!at) return tip(undefined)
    const box = ref.current!.getBoundingClientRect(), l = lanes[at.lane], days = read[at.lane].data
    const n = days?.[dateOf(at.no)]
    const h = heights[at.lane]?.[at.no - first - start] || Math.min(pitch, 16)
    tip({ x: box.left + x(at.no), y: box.top + l.y - h, w: step - deep, h, title: l.table.table, more: `${dotted(dateOf(at.no))}　${!days ? "读取中" : n ? `${count(n)} 行` : "没有写入"}` }, e.pointerType)
  }
  // Below the lanes stand the days themselves.
  const along = (e: PointerEvent | React.MouseEvent) => first + start + Math.max(0, Math.min(shown - 1, Math.floor((e.clientX - ref.current!.getBoundingClientRect().left - left) / step)))
  const days = Array.from({ length: shown }, (_, i) => first + start + i)
  const picked = day ? dayNo(day) : undefined
  const pick = (no: number) => onDay(no === picked ? undefined : dateOf(no), start === total - shown ? undefined : dateOf(first + start + shown - 1))
  const month = (no: number) => dateOf(no).endsWith("-01")
  const starts = Array.from({ length: total }, (_, i) => first + i).filter(month)
  const every = [1, 2, 3, 6, 12].find((n) => (n * room) / starts.length > 30) ?? 12
  const monday = (no: number) => (no + 3) % 7 === 0

  return (
    <div className="-mb-9 small:mb-0">
      {failed && <p className="mb-3 w-fit bg-red-600 px-3 py-2 text-[13px] text-white">读取失败：{failed.message}</p>}
      <div ref={ref} className="relative" style={{ height: bottom + 4 }} onPointerMove={move} onPointerLeave={() => { setOver(undefined); tip(undefined) }}
        onClick={(e) => { const at = spot(e); if (at && read[at.lane].data?.[dateOf(at.no)]) onOpen(lanes[at.lane].table.table, dateOf(at.no)) }}>
        {width > 0 && (
          <svg width={width} height={bottom + 4} className={`absolute inset-0 overflow-visible ${over && read[over.lane]?.data?.[dateOf(over.no)] ? "cursor-pointer" : ""}`} role="img" aria-label="每张表每天写入的行数">
            {day && dayNo(day) >= first + start && dayNo(day) < first + start + shown && <rect x={x(dayNo(day)) - 1} y={8} width={step - 1} height={bottom - 4} className="fill-you/35" />}
            {days.map((no) => (month(no) || monday(no)) && <path key={no} d={`M${x(no) - 1.5} 8V${bottom}`} className={month(no) ? "stroke-ink/35" : "stroke-ink/10"} />)}
            {lanes.map((l) => <path key={l.table.table} d={`M${left} ${l.y}H${width - 8}`} className="stroke-ink/8" />)}
            {lanes.map((l, i) => read[i].data && <Row key={l.table.table} heights={heights[i]} left={left} step={step} base={l.y} color={l.color} after={turn(i)} />)}
          </svg>
        )}
        {lanes.map((l, i) => (
          <div key={l.table.table}>
            {l.source && <button type="button" onClick={(e) => { e.stopPropagation(); onSource(l.source!) }} className="mark wide absolute -left-1 px-1 py-0.5 text-[11px] leading-none" style={{ top: l.y - (small ? 32 : 11) }}>{l.source}</button>}
            <button type="button" onClick={(e) => { e.stopPropagation(); onOpen(l.table.table) }} className={`mark absolute px-1 text-[10px] leading-[10px] small:text-[11px] ${over?.lane === i ? "bg-ink text-ground" : ""}`} style={small ? { left: -4, top: l.y - 10 } : { right: width - left + 6, top: l.y - 9.5 }}>{nameOf(l.table)}</button>
          </div>
        ))}
      </div>
      <div className="floor sticky bottom-0 z-10 -mx-2 px-2 pb-3">
        <svg width={width} height={18} className="block cursor-pointer overflow-visible" onPointerMove={(e) => { if (e.pointerType !== "touch") setOver({ lane: -1, no: along(e) }) }} onPointerLeave={() => setOver(undefined)} onClick={(e) => pick(along(e))}>
          <rect x={left} width={room} height={18} fill="transparent" />
          {day && dayNo(day) >= first + start && dayNo(day) < first + start + shown && <rect x={x(dayNo(day)) - 3} width={38} height={18} onPointerMove={(e) => { e.stopPropagation(); setOver(undefined) }} onClick={(e) => { e.stopPropagation(); pick(picked!) }} className="fill-you" />}
          {days.map((no) => {
            const own = no === over?.no, chosen = no === picked
            const near = (other?: number) => other !== undefined && Math.abs(no - other) * step <= 44
            // A label is wider than its day: it answers for the date it says.
            return (chosen || (own && !near(picked)) || (monday(no) && !near(picked) && !near(over?.no))) && <text key={no} onClick={(e) => { e.stopPropagation(); pick(no) }} x={x(no)} y={14} className={`wide text-[11px] ${chosen ? "pointer-events-none fill-[#17191c]" : own ? "fill-ink" : "fill-muted"}`}>{dotted(dateOf(no))}</text>
          })}
        </svg>
        <div className="relative mt-2" style={{ marginLeft: left, width: room }}>
          <svg width={room} height={46} className="block overflow-visible">
            <path d={`M0 30H${room}`} className="stroke-ink" />
            <path className="fill-ink" d={[...sums].map((n, i) => (n ? `M${(i / total) * room} 30v${-Math.max(1, Math.sqrt(n / most) * 26)}h${Math.max(0.8, room / total - 0.4)}V30z` : "")).join("")} />
            {starts.map((no, i) => (i % every === 0 && (i !== 1 || small || room / starts.length > 66)) && (
              <text key={no} x={((no - first) / total) * room} y={44} onClick={() => onUntil(dateOf(Math.min(first + total, Math.max(first, no) + shown) - 1))} className="wide cursor-pointer fill-muted text-[11px] hover:fill-ink">{(dateOf(no).slice(5, 7) === "01" || i === 0) && !small ? dateOf(no).slice(0, 7).replace("-", ".") : dateOf(no).slice(5, 7)}</text>
            ))}
          </svg>
          {total > shown && (
            <input type="range" min={0} max={total - shown} value={start} aria-label="看哪一段" aria-valuetext={`${dateOf(first + start)} 至 ${dateOf(first + start + shown - 1)}`}
              onChange={(e) => onUntil(dateOf(first + Number(e.target.value) + shown - 1))} className="reach absolute inset-x-0 top-0 m-0 h-8.5 w-full touch-pan-y" style={vars({ "--window": `${(shown / total) * room}px`, "--tall": "34px" })} />
          )}
        </div>
      </div>
      {missing > 0 && <p className="text-xs text-muted">读取中… {tables.length - missing} / {tables.length}</p>}
    </div>
  )
}

const Row = memo(function Row({ heights, left, step, base, color, after }: { heights: number[]; left: number; step: number; base: number; color: string; after: number }) {
  const turn = useTurn(after)
  return <g className="stand" style={vars({ "--after": turn })}><Blocks blocks={heights.flatMap((h, i) => (h ? { x: left + i * step, w: step - deep - 0.5, h } : []))} base={base} deep={deep} color={color} /></g>
})
