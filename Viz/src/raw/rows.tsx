import { useInfiniteQuery, useQuery } from "@tanstack/react-query"
import { Link } from "@tanstack/react-router"
import { placeAt } from "../place"
import { Fragment, useState } from "react"
import { dayOf, describe, pageSize, readRows, readShown, tail, textOf, timeOf, type Field, type Filter, type Row, type Scalar, type Table } from "./data"
import { silence, State } from "./marks"

const quiet = new Set(["seq", "obs", "run", "via", "unknown", "cleared"])

export function RowList({ table, filter, onObject }: {
  table: Table; filter: Filter; onObject?: (row: Row, day: string) => void
}) {
  const [open, setOpen] = useState<string | null>(null)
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
            <tr>{columns.map((f) => <th key={f.name} title={describe(f)} >{f.name}</th>)}</tr>
          </thead>
          <tbody>
            {rows.map((r) => (
              <Fragment key={r.cursor}>
                <tr onClick={() => setOpen(open === r.cursor ? null : r.cursor)}
                  aria-expanded={open === r.cursor} className={`line ${r.row.op === "gone" || r.row.op === "carry" ? "text-muted" : ""}`}>
                  {columns.map((f) => <Cell key={f.name} field={f} row={r} table={table} />)}
                </tr>
                {open === r.cursor && (
                  <tr><td colSpan={columns.length} className="p-0">
                    <Detail row={r} table={table} onObject={onObject} />
                  </td></tr>
                )}
              </Fragment>
            ))}
          </tbody>
        </table>
      </div>
      <p className="text-xs text-muted">
        已显示 {rows.length} 行{timeOf(table) && "（按时间倒序）"}。
        {hidden.length > 0 && <>当前页均未写入：{hidden.map((f) => f.name).join("、")}。</>}
        {query.hasNextPage && (
          <button type="button" disabled={query.isFetchingNextPage} onClick={() => query.fetchNextPage()} className="mark ml-2 bg-well px-2 py-1 text-ink">
            {query.isFetchingNextPage ? "读取中…" : `加载更多（${pageSize} 行）`}
          </button>
        )}
      </p>
    </div>
  )
}

const has = (list: Scalar | undefined, field: string) => typeof list === "string" && list.split(",").includes(field)
const listed = (r: Row, field: string) => has(r.row.unknown, field) || has(r.row.cleared, field)

function Cell({ field, row, table }: { field: Field; row: Row; table: Table }) {
  const value = row.row[field.name]
  const box = "px-2 py-1 whitespace-nowrap"
  if (value === "") return <td className={box}><span title="明确为空" className="is-empty px-1.5">空</span></td>
  if (value !== undefined) {
    const text = textOf(value, field.name === timeOf(table) ? "utc_ms" : field.unit)
    return <td className={`${box} ${typeof value === "number" && field.unit !== "utc_ms" && field.name !== timeOf(table) ? "text-right" : ""} tabular-nums`}>
      <span className="block max-w-64 truncate" title={text}>{field.name === "key" ? tail(text) : text}</span></td>
  }
  if (has(row.row.unknown, field.name)) return <td className={box}><State kind="unknown">读不到</State></td>
  if (has(row.row.cleared, field.name)) return <td className={box}><State kind="cleared">清空</State></td>
  return <td className={`${box} text-muted/60`} title={row.row.op === "gone" ? "对象已消失" : silence(table.shape)}>·</td>
}

function Detail({ row, table, onObject }: {
  row: Row; table: Table; onObject?: (row: Row, day: string) => void
}) {
  // The list cuts long text and leaves the compressed original out; `show` has both whole.
  const shown = useQuery({ queryKey: ["show", row.ref], queryFn: () => readShown(row.ref!), enabled: !!row.ref })
  const at = row.row[timeOf(table)]
  const day = typeof at === "number" ? dayOf(at) : undefined
  const link = "mark bg-well px-2 py-1"
  return (
    <div className="sticky left-0 w-[min(70rem,calc(100vw-24rem))] space-y-3 border-l-4 border-you py-3 pr-2 pl-4 small:w-[calc(100vw-2.5rem)]">
      <p className="flex flex-wrap items-center gap-x-2 gap-y-1.5">
        {onObject && day && <button type="button" className={link} onClick={() => onObject(row, day)}>查看对象变化</button>}
        {day && <Link className={link} to="/" search={placeAt(at as number)}>查看「一天」</Link>}
        {row.ref && <span className="ml-2 text-muted select-all">{row.ref}</span>}
        <span className="text-muted">{row.segment}</span>
      </p>
      {row.cut && !row.ref && <p className="text-muted">以下字段过长，仅显示开头：{Object.entries(row.cut).map(([name, length]) => `${name}（共 ${length} 字符）`).join("、")}</p>}
      {shown.error && <p className="text-pulse">读取原文失败：{shown.error.message}</p>}
      <div className={`grid gap-3 ${shown.data?.raw !== undefined ? "lg:grid-cols-2" : ""}`}>
        <Json value={shown.data?.row ?? row.row} />
        {shown.data?.raw !== undefined && <Json value={shown.data.raw} title="raw_zstd 解压内容" />}
      </div>
    </div>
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
