import { useQuery } from "@tanstack/react-query"
import { scaleTime } from "d3-scale"
import { useEffect, useMemo, useState } from "react"
import { addDays, today } from "../data"
import { count, describe, moment, readRows, readState, span as lasting, tail, textOf, type Field, type Span, type Table } from "./data"

const textOfSpan = (s: Span, field: Field) =>
  s.state === "unknown" ? "读不到" : s.state === "cleared" ? "明确清空" : s.value === "" ? "明确为空" : textOf(s.value!, field.unit)

// One object over time: a dot where a row mentions the column, a bar for as long as that value then held.
export function ObjectLife({ table, device, objectKey, day, onDay }: {
  table: Table; device?: string; objectKey: string; day?: string; onDay: (day: string | undefined) => void
}) {
  const range = day ? { from: day, to: day } : { from: "2000-01-01", to: undefined }
  const state = useQuery({
    queryKey: ["raw", "state", table.table, objectKey, day, device],
    queryFn: ({ signal }) => readState(table.table, { ...range, device, key: objectKey }, signal),
  })
  const filter = useMemo(() => ({ where: [`key=${objectKey}`], day, device }), [objectKey, day, device])
  const rows = useQuery({ queryKey: ["raw", "life", table.table, filter], queryFn: ({ signal }) => readRows(table.table, filter, undefined, signal) })
  const [hover, setHover] = useState<{ span: Span; field: Field } | null>(null)
  useEffect(() => setHover(null), [objectKey, day])
  const fields = table.fields.filter((f) => f.declared)
  const spans = state.data ?? []
  const error = state.error ?? rows.error
  const nav = "rounded border border-stone-200 px-2 py-1 hover:border-stone-400"

  const header = (
    <div className="flex flex-wrap items-center gap-2 text-sm">
      {day ? (
        <>
          <button type="button" className={nav} onClick={() => onDay(addDays(day, -1))}>前一天</button>
          <span className="tabular-nums">{day}</span>
          <button type="button" className={nav} disabled={day >= today()} onClick={() => onDay(addDays(day, 1))}>后一天</button>
          {objectKey !== "" && <button type="button" className={nav} onClick={() => onDay(undefined)}>查看全程</button>}
        </>
      ) : <span className="text-stone-600">全程</span>}
      {(state.isFetching || rows.isFetching) && <span className="text-stone-500">读取中…</span>}
    </div>
  )
  if (error) return <div className="space-y-3">{header}<p className="rounded bg-red-50 p-3 text-sm text-red-700">读取失败：{error.message}</p></div>
  if (!state.data) return header
  if (spans.length === 0) return <div className="space-y-3">{header}<p className="text-sm text-stone-500">此时段无有效状态记录。</p></div>

  // The same key in two streams is two records of the object, so each stream gets its own chart on one shared axis.
  const streams = [...new Set(spans.map((s) => s.ref.split("/")[1]))]
  const label = 130
  const width = 1080
  const start = Math.min(...spans.map((s) => s.from))
  const end = Math.max(...spans.map((s) => s.to))
  const x = scaleTime().domain([start, end]).range([label, width - 30])
  const lanes = fields.filter((f) => spans.some((s) => s.field === f.name))
  const never = fields.filter((f) => !lanes.includes(f))
  const bottom = 24 + lanes.length * 34
  return (
    <div className="space-y-3">
      {header}
      {streams.map((stream) => <div key={stream}>
      {streams.length > 1 && <p className="text-xs text-stone-500">流 <span className="font-mono">{stream}</span></p>}
      <svg viewBox={`0 0 ${width} ${bottom + 4}`} className="block w-full" onMouseLeave={() => setHover(null)}>
        <defs>
          <pattern id="unknown" width="6" height="6" patternUnits="userSpaceOnUse" patternTransform="rotate(135)">
            <rect width="6" height="6" fill="#fef3c7" /><rect width="3" height="6" fill="#f59e0b" />
          </pattern>
          <pattern id="cleared" width="4" height="4" patternUnits="userSpaceOnUse"><rect width="4" height="4" fill="#ffe4e6" /><circle cx="2" cy="2" r="1" fill="#be123c" /></pattern>
        </defs>
        {x.ticks(8).map((t) => (
          <g key={+t} transform={`translate(${x(t)} 0)`}>
            <line y1={16} y2={bottom} stroke="#f5f5f4" />
            <text y={11} fontSize={10} textAnchor="middle" fill="#78716c">{x.tickFormat(8, "%m-%d %H:%M")(t)}</text>
          </g>
        ))}
        {lanes.map((field, i) => (
          <g key={field.name} transform={`translate(0 ${24 + i * 34})`}>
            <text y={21} fontSize={11} className="font-mono" fill="#292524">{field.name}<title>{describe(field)}</title></text>
            {spans.filter((s) => s.field === field.name && s.ref.split("/")[1] === stream).map((s, n) => {
              const [a, w] = [x(s.from), Math.max(1, x(s.to) - x(s.from))]
              const text = textOfSpan(s, field)
              const plain = s.state === undefined && s.value !== ""
              const lit = hover?.span === s
              return (
                <g key={n} onMouseEnter={() => setHover({ span: s, field })}>
                  <rect x={a} y={10} width={Math.max(1, w - (w > 4 ? 1 : 0))} height={18}
                    fill={s.state ? `url(#${s.state})` : s.value === "" ? "white" : lit ? "#7dd3fc" : "#bae6fd"}
                    stroke={lit ? "#0c4a6e" : s.value === "" ? "#0369a1" : "none"} />
                  {w > 40 && plain && <text x={a + 5} y={22.5} fontSize={10} fill="#0c4a6e" className="pointer-events-none">{text.length * 6.2 > w - 8 ? `${text.slice(0, Math.max(1, Math.floor((w - 14) / 6.2)))}…` : text}</text>}
                </g>
              )
            })}
            {(rows.data ?? []).filter((r) => r.cursor.split("/")[1] === stream && mentions(r.row, field.name)).map((r) => {
              const at = r.row.at as number
              return at >= start && at <= end ? <circle key={r.cursor} cx={x(at)} cy={6} r={2} fill="#0c4a6e" /> : null
            })}
          </g>
        ))}
      </svg>
      </div>)}
      <p className="min-h-10 text-xs text-stone-600">
        {hover ? (
          <>
            <span className="font-mono">{hover.field.name}</span>：<span className="break-all text-stone-900">{textOfSpan(hover.span, hover.field)}</span>
            <br />{moment(hover.span.from)} 至 {moment(hover.span.to)}（持续 {lasting(hover.span.to - hover.span.from)}）· 写入于 {moment(hover.span.at)}
          </>
        ) : (
          <>圆点表示写入行，色条表示该值持续时间，空白表示未观测。
            {rows.data?.length === 100 && " 仅绘制最近 100 行圆点。"}
            {never.length > 0 && <><br />此时段无值的字段：<span className="font-mono">{never.map((f) => f.name).join("、")}</span></>}</>
        )}
      </p>
    </div>
  )
}

const mentions = (row: Record<string, unknown>, field: string) =>
  field in row || [row.unknown, row.cleared].some((l) => typeof l === "string" && l.split(",").includes(field))

const local = (at: number) => moment(at).slice(0, 16).replace(" ", "T")

// The whole table as it stood at one instant: every object still open, every column carried forward.
export function Moment({ table, device, deviceNames, at, onAt, onObject }: {
  table: Table; device?: string; deviceNames: Map<string, string>; at: number; onAt: (at: number) => void; onObject: (key: string, device: string, day: string) => void
}) {
  const [draft, setDraft] = useState(at)
  useEffect(() => setDraft(at), [at])
  const query = useQuery({
    queryKey: ["raw", "moment", table.table, at, device],
    queryFn: ({ signal }) => readState(table.table, { device, from: new Date(at).toISOString(), to: new Date(at + 1).toISOString() }, signal),
    placeholderData: (previous) => previous,
  })
  const objects = useMemo(() => {
    const map = new Map<string, { key: string; device: string; fields: Map<string, Span>; latest: number }>()
    for (const s of query.data ?? []) {
      const id = `${s.ref.split("/")[1]}/${s.run}/${s.key}`
      let object = map.get(id)
      if (!object) map.set(id, (object = { key: s.key, device: s.device, fields: new Map(), latest: 0 }))
      object.fields.set(s.field, s)
      object.latest = Math.max(object.latest, s.at)
    }
    return [...map].sort((a, b) => b[1].latest - a[1].latest)
  }, [query.data])
  const fields = table.fields.filter((f) => f.declared && objects.some(([, o]) => o.fields.has(f.name)))
  const midnight = new Date(at).setHours(0, 0, 0, 0)
  const nextMidnight = new Date(midnight).setDate(new Date(midnight).getDate() + 1)
  const devices = new Set(objects.map(([, o]) => o.device)).size
  const minute = Math.round((draft - midnight) / 60_000)
  const last = Math.min((nextMidnight - midnight) / 60_000 - 1, Math.floor((Date.now() - midnight) / 60_000))
  return (
    <div className="space-y-3">
      <div className="flex flex-wrap items-center gap-3 text-sm">
        <label>时间点 <input type="datetime-local" value={local(draft)} max={local(Date.now())}
          onChange={(e) => e.target.value && onAt(Math.min(Date.now(), new Date(e.target.value).getTime()))}
          className="rounded border border-stone-300 px-2 py-1" /></label>
        <input type="range" aria-label="当天时间" min={0} max={last} value={Math.min(minute, last)} className="min-w-60 flex-1 accent-sky-700"
          onChange={(e) => setDraft(midnight + Number(e.target.value) * 60_000)}
          onPointerUp={() => onAt(draft)} onKeyUp={() => onAt(draft)} />
        {query.isFetching && <span className="text-stone-500">读取中…</span>}
      </div>
      {query.error && <p className="rounded bg-red-50 p-3 text-sm text-red-700">读取失败：{query.error.message}</p>}
      {query.data && objects.length === 0 && <p className="text-sm text-stone-500">该时刻无存在对象。</p>}
      {objects.length > 0 && (
        // While another moment loads, the last one stays dimmed: its ages and links belong to that moment.
        <div inert={query.isPlaceholderData} className={`space-y-3 ${query.isPlaceholderData ? "opacity-40" : ""}`}>
          <p className="text-sm text-stone-600">该时刻共 {count(objects.length)} 个对象（灰字为该值已持续时间）。</p>
          <div className="max-h-[70vh] overflow-auto border border-stone-200">
            <table className="min-w-full text-xs">
              <thead className="sticky top-0 bg-stone-100 text-left"><tr>
                <th className="px-2 py-1.5 font-mono font-medium">key</th>
                {devices > 1 && <th className="px-2 py-1.5 font-medium">设备</th>}
                {fields.map((f) => <th key={f.name} title={describe(f)} className="px-2 py-1.5 font-mono font-medium whitespace-nowrap">{f.name}</th>)}
              </tr></thead>
              <tbody>
                {objects.map(([id, o]) => (
                  <tr key={id} className="cursor-pointer border-t border-stone-100 align-top hover:bg-amber-50" onClick={() => onObject(o.key, o.device, moment(at).slice(0, 10))}>
                    <td className="px-2 py-1"><span className="font-mono whitespace-nowrap" title={o.key}>{tail(o.key) || "（唯一对象）"}</span></td>
                    {devices > 1 && <td className="px-2 py-1 whitespace-nowrap">{deviceNames.get(o.device) ?? o.device}</td>}
                    {fields.map((f) => {
                      const s = o.fields.get(f.name)
                      return <td key={f.name} className="px-2 py-1">{s ? (
                        <span className="block max-w-72">
                          <span className={s.state ? `px-1 text-[11px] ${s.state === "unknown" ? "bg-unknown text-amber-950" : "bg-cleared text-rose-900"}` : s.value === "" ? "px-1 text-[11px] text-sky-800 shadow-[inset_0_0_0_1px_#0369a1]" : "block truncate font-mono"}
                            title={textOfSpan(s, f)}>{textOfSpan(s, f)}</span>
                          <span className="block text-[10px] text-stone-400" title={`写入于 ${moment(s.at)}`}>{lasting(Math.max(0, at - s.at))}</span>
                        </span>
                      ) : <span className="text-stone-300" title="尚未观测">·</span>}</td>
                    })}
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        </div>
      )}
    </div>
  )
}
