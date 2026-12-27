import { useQuery } from "@tanstack/react-query"
import { Link } from "@tanstack/react-router"
import { scaleTime } from "d3-scale"
import { useEffect, useMemo, useState } from "react"
import { addDays, today } from "../data"
import { IconButton } from "../hud/icons"
import { Count } from "../hud/summary"
import { dayOf, describe, moment, pageSize, readRows, readState, span as lasting, tail, targetOf, textOf, type Field, type Row, type Span, type Table } from "./data"
import { Blocks, dotted, inkOn, State, tipFor, useEscape, useSize } from "./marks"
import { Detail, Heading, Names } from "./rows"
import { useWays } from "./ways"

const textOfSpan = (s: Span, field: Field) =>
  s.state === "unknown" ? "读不到" : s.state === "cleared" ? "明确清空" : s.value === "" ? "明确为空" : textOf(s.value!, field.unit)

// One object over time: a dot where a row mentions the column, a bar for as long as that value then held. Either opens the row that wrote it.
export function ObjectLife({ table, device, objectKey, day, color, onDay }: {
  table: Table; device?: string; objectKey: string; day?: string; color: string; onDay: (day: string | undefined) => void
}) {
  const ways = useWays()
  const [picked, setPicked] = useState<{ row: Row; span?: Span }>()
  useEffect(() => setPicked(undefined), [objectKey, day, device])
  useEscape(!!picked, () => setPicked(undefined))
  const range = day ? { from: day, to: day } : { from: "2000-01-01", to: undefined }
  const state = useQuery({
    queryKey: ["raw", "state", table.table, objectKey, day, device],
    queryFn: ({ signal }) => readState(table.table, { ...range, device, key: objectKey }, signal),
  })
  const sampled = table.observation === "sampled"
  const filter = useMemo(() => ({ where: [`key=${objectKey}`, ...(sampled ? ["op=gone"] : [])], day, device }), [objectKey, day, device, sampled])
  const rows = useQuery({ queryKey: ["raw", "life", table.table, filter], queryFn: ({ signal }) => readRows(table.table, filter, undefined, signal) })
  const [ref, width] = useSize<HTMLDivElement>()
  const fields = table.fields.filter((f) => f.declared)
  const spans = state.data ?? []
  const error = state.error ?? rows.error

  // Of the row that wrote a value only the address is known here, until it is shown.
  const rowOf = (s: Span): Row => rows.data?.find((r) => r.ref === s.ref) ?? { cursor: s.ref, ref: s.ref, device: s.device, segment: "", row: {} }

  // The same key in two streams is two records of the object, so each stream gets its own chart on one shared axis.
  const gone = sampled ? rows.data ?? [] : []
  const removals = gone.map((r) => r.row.at as number)
  const streams = [...new Set([...spans.map((s) => s.ref.split("/")[1]), ...gone.map((r) => r.cursor.split("/")[1])])]
  const label = width < 600 ? 92 : 140
  const start = Math.min(...removals, ...spans.map((s) => s.observation === "sampled" ? s.at : s.from))
  const end = Math.max(...removals, ...spans.map((s) => s.observation === "sampled" ? s.confirmed_at ?? s.at : s.to))
  const x = scaleTime().domain([start, end]).range([label, width - 12])
  const lanes = fields.filter((f) => spans.some((s) => s.field === f.name))
  const never = fields.filter((f) => !lanes.includes(f))
  const pitch = 38
  const bottom = 24 + (lanes.length + (gone.length ? 1 : 0)) * pitch
  const ticks = Math.max(2, Math.floor((width - label) / 130))
  return (
    <div ref={ref} className="space-y-3">
      <div className="flex items-center gap-1">
        {day ? <>
          <Link to="/" search={{ view: "day", day }} title="查看「一天」" className="mark wide mr-1 -ml-1.5 px-1.5 text-[30px] leading-none">{dotted(day)}</Link>
          <IconButton icon="back" label="前一天" onClick={() => onDay(addDays(day, -1))} />
          <IconButton icon="next" label="后一天" className="p-2 disabled:opacity-25" disabled={day >= today()} onClick={() => onDay(addDays(day, 1))} />
          {objectKey !== "" && <button type="button" className="mark resting ml-2 px-2 py-1 text-[13px]" onClick={() => onDay(undefined)}>看全程</button>}
        </> : <span className="wide text-[30px] leading-none">全程</span>}
        {(state.isFetching || rows.isFetching) && <span className="ml-3 text-xs text-muted">读取中…</span>}
      </div>
      {error && <p className="w-fit bg-red-600 px-3 py-2 text-[13px] text-white">读取失败：{error.message}</p>}
      {state.data && rows.data && streams.length === 0 && <p className="text-muted">这段时间没有它的状态</p>}
      {!error && streams.length > 0 && width > 0 && <>
        {streams.map((stream) => <div key={stream}>
          {streams.length > 1 && <p className="text-xs text-muted">流 {stream}</p>}
          <svg width={width} height={bottom + 4} className="block overflow-visible">
            <defs>
              <pattern id="unknown" width="4" height="4" patternUnits="userSpaceOnUse"><circle cx="2" cy="2" r="1.15" className="fill-(--lost)" /></pattern>
              <pattern id="cleared" width="5" height="5" patternUnits="userSpaceOnUse" patternTransform="rotate(45)"><rect width="1.6" height="5" className="fill-ink" /></pattern>
            </defs>
            {x.ticks(ticks).map((t) => (
              <g key={+t} transform={`translate(${x(t)} 0)`}>
                <line y1={16} y2={bottom} className="stroke-ink/10" />
                <text y={11} textAnchor="middle" onClick={day ? undefined : () => onDay(dayOf(+t))} className={`wide fill-muted text-[10.5px] ${day ? "" : "cursor-pointer hover:fill-ink"}`}>{x.tickFormat(ticks, day && table.observation !== "sampled" ? (end - start < 600_000 ? "%H:%M:%S" : "%H:%M") : "%m.%d %H:%M")(t)}</text>
              </g>
            ))}
            {lanes.map((field, i) => (
              <g key={field.name} transform={`translate(0 ${24 + i * pitch})`}>
                <text y={26} className="cursor-pointer fill-ink text-xs font-semibold" onClick={() => ways.field(field.name)} {...tipFor(field.name, undefined, describe(field))}>{field.name}</text>
                {spans.filter((s) => s.field === field.name && s.ref.split("/")[1] === stream).map((s, n) => {
                  const text = textOfSpan(s, field)
                  const chosen = s.ref === picked?.row.ref
                  if (s.observation === "sampled") return (
                    <g key={n} className="cursor-pointer" onClick={() => setPicked(picked?.span === s ? undefined : { row: rowOf(s), span: s })}>
                      <circle cx={x(s.at)} cy={24} r={5} fill={chosen ? "#f7d800" : color} {...tipFor(text.slice(0, 300), "首次观测", moment(s.at))} />
                      {s.confirmed_at !== undefined && <circle cx={x(s.confirmed_at)} cy={24} r={5} fill="transparent" stroke={chosen ? "#f7d800" : color} strokeWidth={2} {...tipFor(text.slice(0, 300), "再次确认", moment(s.confirmed_at))} />}
                    </g>
                  )
                  const [a, w] = [x(s.from), Math.max(1, x(s.to) - x(s.from))]
                  const plain = s.state === undefined && s.value !== ""
                  const wide = Math.max(1, w - (w > 8 ? 4.5 : w > 4 ? 1 : 0))
                  return (
                    <g key={n} className="cursor-pointer" onClick={() => setPicked(picked?.span === s ? undefined : { row: rowOf(s), span: s })} {...tipFor(text.slice(0, 300), `持续 ${lasting(s.to - s.from)}`, `${moment(s.from)} 至 ${moment(s.to)}，写入于 ${moment(s.at)}`)}>
                      {plain && w > 8 ? <Blocks blocks={[{ x: a, w: wide, h: 20 }]} base={34} deep={4} color={chosen ? "#f7d800" : color} />
                        : <rect x={a + 0.5} y={14.5} width={wide} height={19} className={s.state ? "" : plain ? "" : "fill-transparent stroke-ink"} style={s.state ? { fill: `url(#${s.state})` } : plain ? { fill: chosen ? "#f7d800" : color } : undefined} />}
                      {chosen && !plain && <rect x={a - 1} y={13} width={wide + 3} height={22} className="fill-none stroke-you" strokeWidth={2} />}
                      {w > 40 && plain && <text x={a + 6} y={28} fill={chosen ? "#17191c" : inkOn(color)} className="pointer-events-none text-[11px] font-semibold">{text.length * 6.6 > w - 14 ? `${text.slice(0, Math.max(1, Math.floor((w - 20) / 6.6)))}…` : text}</text>}
                    </g>
                  )
                })}
                {/* The dots lie above all that a finger may hit around them: close together each still answers for itself. */}
                {table.observation !== "sampled" && [7, 0].map((around) => (rows.data ?? []).filter((r) => r.cursor.split("/")[1] === stream && mentions(r.row, field.name)).map((r) => {
                  const at = r.row.at as number, chosen = r.ref === picked?.row.ref
                  return at >= start && at <= end ? <circle key={`${around} ${r.cursor}`} cx={x(at)} cy={7} r={around || (chosen ? 4 : 2)} className={`cursor-pointer ${around ? "fill-transparent" : chosen ? "fill-you stroke-ink" : "fill-ink"}`}
                    onClick={() => setPicked(chosen ? undefined : { row: r })} {...tipFor(moment(at), String(r.row.op ?? ""))} /> : null
                }))}
              </g>
            ))}
            {gone.length > 0 && <g transform={`translate(0 ${bottom - pitch})`}>
              <text y={26} className="fill-ink text-xs font-semibold">对象消失</text>
              {gone.filter((r) => r.cursor.split("/")[1] === stream).map((r) => {
                const at = r.row.at as number, chosen = r.ref === picked?.row.ref
                return <circle key={r.cursor} cx={x(at)} cy={24} r={5} className={`cursor-pointer stroke-ink ${chosen ? "fill-you" : "fill-ink"}`}
                  onClick={() => setPicked(chosen ? undefined : { row: r })} {...tipFor("对象消失", "gone", moment(at))} />
              })}
            </g>}
          </svg>
        </div>)}
        <p className="space-x-3 text-xs text-muted">
          {table.observation === "sampled" ? <span>实心点为观测，空心点为最后确认。含查询开始前的最后已知值。</span> : null}
          {rows.data?.length === pageSize && <span>{sampled ? "消失记录" : "圆点"}仅最近 {pageSize} 行</span>}
          {never.length > 0 && <span>这段时间没有值：<Names fields={never} /></span>}
        </p>
        {picked && <div>
          {picked.span && <p className="mb-1 flex flex-wrap gap-x-3 text-[13px]">
            <b className="font-semibold">{picked.span.field}</b>
            {picked.span.observation === "sampled"
              ? <><span>观测于 {moment(picked.span.at)}</span>{picked.span.confirmed_at !== undefined && <span>确认于 {moment(picked.span.confirmed_at)}</span>}</>
              : <><span>{moment(picked.span.from)} 至 {moment(picked.span.to)}</span><span className="text-muted">持续 {lasting(picked.span.to - picked.span.from)}</span></>}
          </p>}
          <Detail key={picked.row.ref} row={picked.row} table={table} ofObject />
        </div>}
      </>}
    </div>
  )
}

const mentions = (row: Record<string, unknown>, field: string) =>
  field in row || [row.unknown, row.cleared].some((l) => typeof l === "string" && l.split(",").includes(field))

const local = (at: number) => moment(at).slice(0, 16).replace(" ", "T")

// The whole table as it stood at one instant: every object still open, every column carried forward.
export function Moment({ table, device, deviceNames, at, onAt }: {
  table: Table; device?: string; deviceNames: Map<string, string>; at: number; onAt: (at: number) => void
}) {
  const ways = useWays()
  const [draft, setDraft] = useState(at)
  useEffect(() => setDraft(at), [at])
  const limit = table.observation === "sampled" ? 100 : undefined
  const query = useQuery({
    queryKey: ["raw", "moment", table.table, at, device, limit],
    queryFn: ({ signal }) => readState(table.table, { device, limit, from: new Date(at).toISOString(), to: new Date(at + 1).toISOString() }, signal),
    placeholderData: (previous) => previous,
  })
  const first = query.data?.[0]
  const objects = useMemo(() => {
    const map = new Map<string, { key: string; device: string; fields: Map<string, Span>; latest: number }>()
    for (const s of query.data ?? []) {
      if (s.observation === "sampled" && !s.last_known) continue
      const id = `${s.ref.split("/")[1]}/${s.observation === "sampled" ? "" : s.run}/${s.key}`
      let object = map.get(id)
      if (!object) map.set(id, (object = { key: s.key, device: s.device, fields: new Map(), latest: 0 }))
      object.fields.set(s.field, s)
      object.latest = Math.max(object.latest, s.observation === "sampled" ? s.confirmed_at ?? s.at : s.at)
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
        <input type="datetime-local" aria-label="时间点" value={local(draft)} max={local(Date.now())}
          onChange={(e) => e.target.value && onAt(Math.min(Date.now(), new Date(e.target.value).getTime()))}
          className="wide border-b-2 border-ink bg-transparent py-1 text-[18px] outline-none focus-visible:border-you" />
        <input type="range" aria-label="当天时间" min={0} max={last} value={Math.min(minute, last)} className="min-w-60 flex-1 accent-you"
          onChange={(e) => setDraft(midnight + Number(e.target.value) * 60_000)}
          onPointerUp={() => onAt(draft)} onKeyUp={() => onAt(draft)} />
        {query.isFetching && <span className="text-xs text-muted">读取中…</span>}
      </div>
      {query.error && <p className="w-fit bg-red-600 px-3 py-2 text-[13px] text-white">读取失败：{query.error.message}</p>}
      {query.data && objects.length === 0 && <p className="text-muted">这一刻什么都没有</p>}
      {objects.length > 0 && (
        // While another moment loads, the last one stays dimmed: its ages and links belong to that moment.
        <div inert={query.isPlaceholderData} className={`space-y-3 ${query.isPlaceholderData ? "opacity-40" : ""}`}>
          <p>{first?.observation === "sampled" && first.truncated
            ? <>共 {first.total} 个对象，按最近观测时间仅显示前 {objects.length} 个</>
            : <Count n={objects.length} unit="个" />}</p>
          <div className="sheet">
            <table>
              <thead><tr>
                {table.fields.filter((f) => f.name === "key").map((f) => <Heading key="key" field={f} />)}
                {devices > 1 && <th>设备</th>}
                {fields.map((f) => <Heading key={f.name} field={f} />)}
              </tr></thead>
              <tbody>
                {objects.map(([id, o]) => (
                  <tr key={id} tabIndex={0} className="line align-top" onKeyDown={(e) => { if (e.key === "Enter" && e.target === e.currentTarget) ways.object(o.key, o.device, moment(at).slice(0, 10)) }} onClick={() => ways.object(o.key, o.device, moment(at).slice(0, 10))}>
                    <td className="px-2 py-1"><span className="whitespace-nowrap" title={o.key}>{tail(o.key) || "唯一对象"}</span></td>
                    {devices > 1 && <td className="px-2 py-1 whitespace-nowrap">{deviceNames.get(o.device) ?? o.device}</td>}
                    {fields.map((f) => {
                      const s = o.fields.get(f.name), to = typeof s?.value === "string" && s.value !== "" ? targetOf(ways.tables, table, f.name) : undefined
                      return <td key={f.name} className="px-2 py-1">{s ? (
                        <span className="block max-w-72">
                          {s.state ? <State kind={s.state}>{textOfSpan(s, f)}</State> : to ? <button type="button" title={`查看 ${f.name}`} onClick={(e) => { e.stopPropagation(); ways.object(String(s.value), o.device, moment(at).slice(0, 10), to) }} className="mark -mx-1 block max-w-full truncate px-1 underline decoration-line underline-offset-2">{textOfSpan(s, f)}</button> : <span className={s.value === "" ? "is-empty px-1.5" : "block truncate"} title={textOfSpan(s, f)}>{textOfSpan(s, f)}</span>}
                          <span className="block text-[10px] text-muted" title={`写入于 ${moment(s.at)}`}>
                            {s.observation === "sampled" ? `最后观测 ${moment(s.confirmed_at ?? s.at)}` : `已沿用 ${lasting(Math.max(0, at - s.at))}`}
                          </span>
                        </span>
                      ) : <span className="text-muted/60" title="尚未观测">·</span>}</td>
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
