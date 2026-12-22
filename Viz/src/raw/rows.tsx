import { useInfiniteQuery, useQuery } from "@tanstack/react-query"
import { Link } from "@tanstack/react-router"
import { placeAt } from "../App"
import { Fragment, useState } from "react"
import { dayOf, describe, pageSize, readRows, readShown, tail, textOf, type Field, type Filter, type Row, type Scalar, type Table } from "./data"
import { silence } from "./marks"
import { timeOf } from "./fields"

const quiet = new Set(["seq", "obs", "run", "via", "unknown", "cleared"])

export function RowList({ table, filter, onObject, onDay }: {
  table: Table; filter: Filter; onObject?: (row: Row, day: string) => void; onDay: (day: string) => void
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
  if (query.error) return <p className="rounded bg-red-50 p-3 text-sm text-red-700">读取失败：{query.error.message}</p>
  if (query.isPending) return <p className="text-sm text-stone-500">读取中…</p>
  if (rows.length === 0) return <p className="text-sm text-stone-500">无符合条件的行。</p>
  return (
    <div className="space-y-3">
      <div className="max-h-[70vh] overflow-auto border border-stone-200">
        <table className="min-w-full text-xs">
          <thead className="sticky top-0 z-10 bg-stone-100 text-left">
            <tr>{columns.map((f) => <th key={f.name} title={describe(f)} className="px-2 py-1.5 font-mono font-medium whitespace-nowrap">{f.name}</th>)}</tr>
          </thead>
          <tbody>
            {rows.map((r) => (
              <Fragment key={r.cursor}>
                <tr onClick={() => setOpen(open === r.cursor ? null : r.cursor)}
                  className={`cursor-pointer border-t border-stone-100 hover:bg-amber-50 ${open === r.cursor ? "bg-amber-50" : ""} ${r.row.op === "gone" || r.row.op === "carry" ? "text-stone-400" : ""}`}>
                  {columns.map((f) => <Cell key={f.name} field={f} row={r} table={table} />)}
                </tr>
                {open === r.cursor && (
                  <tr><td colSpan={columns.length} className="border-y border-amber-200 bg-amber-50/50 p-0">
                    <Detail row={r} table={table} onObject={onObject} onDay={onDay} />
                  </td></tr>
                )}
              </Fragment>
            ))}
          </tbody>
        </table>
      </div>
      <p className="text-xs text-stone-500">
        已显示 {rows.length} 行{timeOf(table) && "（按时间倒序）"}。
        {hidden.length > 0 && <>当前页均未写入：<span className="font-mono">{hidden.map((f) => f.name).join("、")}</span>。</>}
        {query.hasNextPage && (
          <button type="button" disabled={query.isFetchingNextPage} onClick={() => query.fetchNextPage()} className="ml-2 text-sky-800 hover:underline">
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
  if (value === "") return <td className={box}><span title="明确为空" className="px-1 text-[11px] text-sky-800 shadow-[inset_0_0_0_1px_#0369a1]">空</span></td>
  if (value !== undefined) {
    const text = textOf(value, field.name === timeOf(table) ? "utc_ms" : field.unit)
    return <td className={`${box} ${typeof value === "number" && field.unit !== "utc_ms" ? "text-right" : ""} tabular-nums`}>
      <span className="block max-w-64 truncate font-mono" title={text}>{field.name === "key" ? tail(text) : text}</span></td>
  }
  if (has(row.row.unknown, field.name)) return <td className={box}><span className="bg-unknown px-1 text-[11px] text-amber-950">读不到</span></td>
  if (has(row.row.cleared, field.name)) return <td className={box}><span title="明确清空" className="bg-cleared px-1 text-[11px] text-rose-900">清空</span></td>
  return <td className={`${box} text-stone-300`} title={row.row.op === "gone" ? "对象已消失" : silence(table.shape)}>·</td>
}

function Detail({ row, table, onObject, onDay }: {
  row: Row; table: Table; onObject?: (row: Row, day: string) => void; onDay: (day: string) => void
}) {
  // The list cuts long text and leaves the compressed original out; `show` has both whole.
  const shown = useQuery({ queryKey: ["show", row.ref], queryFn: () => readShown(row.ref!), enabled: !!row.ref })
  const at = row.row[timeOf(table)]
  const day = typeof at === "number" ? dayOf(at) : undefined
  const link = "text-sky-800 hover:underline"
  return (
    <div className="sticky left-0 w-[min(76rem,calc(100vw-5rem))] space-y-2 p-3">
      <p className="flex flex-wrap gap-x-4 gap-y-1">
        {onObject && day && <button type="button" className={link} onClick={() => onObject(row, day)}>查看对象变化</button>}
        {day && <button type="button" className={link} onClick={() => onDay(day)}>筛选当天数据</button>}
        {day && <Link className={link} to="/" search={placeAt(at as number)}>查看「一天」</Link>}
        {row.ref && <span className="font-mono text-stone-500 select-all">{row.ref}</span>}
        <span className="text-stone-500">{row.segment}</span>
      </p>
      {row.cut && !row.ref && <p className="text-stone-600">以下字段过长，仅显示开头：{Object.entries(row.cut).map(([name, length]) => `${name}（共 ${length} 字符）`).join("、")}</p>}
      {shown.error && <p className="text-red-700">读取原文失败：{shown.error.message}</p>}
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
      {title && <p className="mb-1 text-stone-500">{title}</p>}
      <pre className="max-h-96 overflow-auto bg-white p-2 text-[11px] leading-relaxed break-all whitespace-pre-wrap">{typeof value === "string" ? value : JSON.stringify(value, null, 2)}</pre>
    </div>
  )
}
