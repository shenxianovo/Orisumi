import { useInfiniteQuery, useQuery } from "@tanstack/react-query"
import { Link } from "@tanstack/react-router"
import { Fragment, useState } from "react"
import { placeAt } from "../place"
import { dayOf, describe, holds, moment, nameOf, pageSize, readRows, readShown, silence, tail, targetOf, textOf, timeOf, type Field, type Filter, type Row, type Scalar, type Table } from "./data"
import { State, useEscape } from "./marks"
import { useWays } from "./ways"

const quiet = new Set(["seq", "obs", "run", "via", "unknown", "cleared"])

export function RowList({ table, filter, ofObject }: { table: Table; filter: Filter; ofObject?: boolean }) {
  const [open, setOpen] = useState<string | null>(null)
  useEscape(open !== null, () => setOpen(null))
  const query = useInfiniteQuery({
    queryKey: ["raw", "rows", table.table, filter],
    queryFn: ({ pageParam, signal }) => readRows(table.table, filter, pageParam, signal),
    initialPageParam: undefined as string | undefined,
    getNextPageParam: (last) => (last.length < pageSize ? undefined : last.at(-1)!.cursor),
  })
  const rows = query.data?.pages.flat() ?? []
  // Declared columns that hold something on this page; the rest only widen the table.
  const columns = table.fields.filter((f) => (f.declared || !quiet.has(f.name) || table.shape === "shared") &&
    (!f.declared || rows.some((r) => f.name in r.row || listed(r, f.name))))
  const hidden = table.fields.filter((f) => f.declared && !columns.includes(f))
  if (query.error) return <p className="w-fit bg-red-600 px-3 py-2 text-[13px] text-white">读取失败：{query.error.message}</p>
  if (query.isPending) return <p className="text-muted">读取中…</p>
  if (rows.length === 0) return <p className="text-muted">没有符合条件的行</p>
  return (
    <div className="space-y-3">
      <div className="sheet">
        <table>
          <thead>
            <tr>{columns.map((f) => <Heading key={f.name} field={f} />)}</tr>
          </thead>
          <tbody>
            {rows.map((r) => (
              <Fragment key={r.cursor}>
                <tr tabIndex={0} onClick={() => setOpen(open === r.cursor ? null : r.cursor)} onKeyDown={(e) => { if (e.key === "Enter" && e.target === e.currentTarget) setOpen(open === r.cursor ? null : r.cursor) }}
                  aria-expanded={open === r.cursor} className={`line ${r.row.op === "gone" || r.row.op === "carry" ? "text-muted" : ""}`}>
                  {columns.map((f) => <Cell key={f.name} field={f} row={r} table={table} />)}
                </tr>
                {open === r.cursor && (
                  <tr><td colSpan={columns.length} className="p-0">
                    <Detail row={r} table={table} ofObject={ofObject} />
                  </td></tr>
                )}
              </Fragment>
            ))}
          </tbody>
        </table>
      </div>
      <p className="text-xs text-muted">
        已显示 {rows.length} 行{timeOf(table) && "（按时间倒序）"}。
        {hidden.length > 0 && <>当前页均未写入：<Names fields={hidden} /></>}
        {query.hasNextPage && (
          <button type="button" disabled={query.isFetchingNextPage} onClick={() => query.fetchNextPage()} className="mark resting ml-2 px-2 py-1">
            {query.isFetchingNextPage ? "读取中…" : `加载更多（${pageSize} 行）`}
          </button>
        )}
      </p>
    </div>
  )
}

// The name of a column leads to all that is known of it.
export function Heading({ field }: { field: Field }) {
  const ways = useWays()
  return <th><button type="button" title={describe(field)} onClick={() => ways.field(field.name)} className="mark -mx-1.5 px-1.5 py-0.5">{field.name}</button></th>
}

export function Names({ fields }: { fields: Field[] }) {
  const ways = useWays()
  return <span className="text-ink">{fields.map((f) => <button key={f.name} type="button" title={describe(f)} onClick={() => ways.field(f.name)} className="mark px-1">{f.name}</button>)}</span>
}

const has = (list: Scalar | undefined, field: string) => typeof list === "string" && list.split(",").includes(field)
const listed = (r: Row, field: string) => has(r.row.unknown, field) || has(r.row.cleared, field)

function Cell({ field, row, table }: { field: Field; row: Row; table: Table }) {
  const value = row.row[field.name]
  const box = "px-2 py-1 whitespace-nowrap"
  if (value === "") return <td className={box}><span className="is-empty px-1.5">明确为空</span></td>
  if (value !== undefined) {
    const text = textOf(value, field.name === timeOf(table) ? "utc_ms" : field.unit)
    return <td className={`${box} ${typeof value === "number" && field.unit !== "utc_ms" && field.name !== timeOf(table) ? "text-right" : ""} tabular-nums`}>
      <span className={`block max-w-64 truncate ${field.name === "key" ? "font-mono text-[11px]" : ""}`} title={text}>{field.name === "key" ? tail(text) : text}</span></td>
  }
  if (has(row.row.unknown, field.name)) return <td className={box}><State kind="unknown">读不到</State></td>
  if (has(row.row.cleared, field.name)) return <td className={box}><State kind="cleared">明确清空</State></td>
  return <td className={`${box} text-muted/60`} title={row.row.op === "gone" ? "对象已消失" : silence(table.shape)}>·</td>
}

export function Detail({ row, table, ofObject }: { row: Row; table: Table; ofObject?: boolean }) {
  const ways = useWays()
  // The list cuts long text and leaves the compressed original out; `show` has both whole.
  const shown = useQuery({ queryKey: ["show", row.ref], queryFn: () => readShown(row.ref!), enabled: !!row.ref })
  const whole = shown.data?.row ?? row.row
  const at = whole[timeOf(table)]
  const day = typeof at === "number" ? dayOf(at) : undefined
  const link = "mark resting px-2 py-1"
  return (
    <div className="sticky left-0 w-[min(70rem,calc(100vw-24rem))] text-xs space-y-3 border-l-4 border-you py-3 pr-2 pl-4 small:w-[calc(100vw-2.5rem)]">
      <p className="flex flex-wrap items-center gap-x-2 gap-y-1.5">
        {table.shape === "state" && !ofObject && day && <button type="button" className={link} onClick={() => ways.object(String(row.row.key), row.device, day)}>查看对象变化</button>}
        {day && <Link className={link} to="/" search={placeAt(at as number)}>查看「一天」</Link>}
        {row.ref && <span className="ml-2 text-muted select-all">{row.ref}</span>}
        <span className="text-muted">{row.segment}</span>
      </p>
      {row.cut && !row.ref && <p className="text-muted">以下字段过长，仅显示开头：{Object.entries(row.cut).map(([name, length]) => `${name}（共 ${length} 字符）`).join("、")}</p>}
      {shown.error && <p className="text-pulse">读取原文失败：{shown.error.message}</p>}
      <div className={`grid gap-3 ${shown.data?.raw !== undefined ? "lg:grid-cols-2" : ""}`}>
        <Values values={whole} row={row} cut={shown.data ? undefined : row.cut} table={table} day={day} ofObject={ofObject} />
        {shown.data?.confirmed && <Json value={shown.data.confirmed} title="字段最后确认" />}
        {shown.data?.raw !== undefined && <Json value={shown.data.raw} title="raw_zstd 解压内容" />}
      </div>
    </div>
  )
}

// A line for each column that was written: its name leads to the column, and its value to the rows that hold the same one.
function Values({ values, row, cut, table, day, ofObject }: { values: Record<string, unknown>; row: Row; cut?: Row["cut"]; table: Table; day?: string; ofObject?: boolean }) {
  const ways = useWays()
  const act = "mark shrink-0 px-1.5 font-sans text-muted"
  return (
    <dl className="max-h-96 min-w-0 overflow-auto bg-well p-2.5 text-[11px] leading-relaxed">
      {Object.entries(values).map(([name, value]) => {
        const field = table.fields.find((f) => f.name === name)
        const plain = typeof value === "string" || typeof value === "number"
        // What `show` takes apart is written as text, and the row in the list has the beginning of it.
        const text = plain ? value : typeof row.row[name] === "string" ? row.row[name] : undefined
        const same = field && text !== undefined ? holds(name, text, (plain ? cut : row.cut)?.[name]) : undefined
        const to = plain && value !== "" ? targetOf(ways.tables, table, name) : undefined
        return (
          <div key={name} className="group flex items-start gap-3 hover:bg-well">
            <dt className="w-32 shrink-0 small:w-24"><button type="button" disabled={!field} title={field && describe(field)} onClick={() => ways.field(name)} className="mark -ml-1 max-w-full truncate px-1 text-muted">{name}</button></dt>
            <dd className="min-w-0 grow font-mono wrap-anywhere whitespace-pre-wrap select-text">{value === "" ? <span className="is-empty px-1.5 font-sans">明确为空</span> : plain ? String(value) : JSON.stringify(value)}
              {typeof value === "number" && (field?.unit === "utc_ms" || name === timeOf(table)) && <span className="ml-3 text-muted">{moment(value)}</span>}
              {to && <button type="button" className="mark ml-3 px-1.5 font-sans underline decoration-line underline-offset-2" onClick={() => ways.object(String(value), row.device, day, to)}>查看 {nameOf(to)}</button>}</dd>
            {same && <button type="button" className={`${act} opacity-0 group-focus-within:opacity-100 group-hover:opacity-100 [@media(hover:none)]:opacity-100`} onClick={() => ways.where(same)}>{!ofObject && ways.wheres.includes(same) ? "取消筛选" : "筛选"}</button>}
          </div>
        )
      })}
    </dl>
  )
}

function Json({ value, title }: { value: unknown; title?: string }) {
  return (
    <div className="min-w-0">
      {title && <p className="mb-1 text-muted">{title}</p>}
      <pre className="max-h-96 overflow-auto bg-well p-2.5 font-mono text-[11px] leading-relaxed break-all whitespace-pre-wrap">{typeof value === "string" ? value : JSON.stringify(value, null, 2)}</pre>
    </div>
  )
}
