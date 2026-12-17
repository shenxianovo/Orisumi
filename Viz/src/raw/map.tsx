import { useMemo, useState } from "react"
import { byMonth, count, describe, makeupOf, monthsBetween, percent, rowsOf, shapes, sharedTables, short, type Table } from "./data"
import { Legend, MakeupBar, makeupText } from "./marks"

// Every table on one month axis, with its columns drawn as a strip: what exists, since when, and how full it is.
export function TableMap({ tables, onOpen }: { tables: Table[]; onOpen: (table: string) => void }) {
  const [withShared, setWithShared] = useState(false)
  const [search, setSearch] = useState("")
  const wanted = search.trim().toLowerCase()
  const hits = (t: Table) => t.table.toLowerCase().includes(wanted) || t.fields.some((f) => f.declared && f.name.includes(wanted))
  const months = useMemo(() => {
    const all = tables.flatMap((t) => t.parts.filter((p) => p.rows > 0).map((p) => p.month)).sort()
    return all.length ? monthsBetween(all[0], all.at(-1)!) : []
  }, [tables])
  const sources = useMemo(() => {
    const groups = new Map<string, Table[]>()
    for (const t of tables) {
      const source = t.table.split(".")[0]
      groups.set(source, [...(groups.get(source) ?? []), t])
    }
    return [...groups]
  }, [tables])
  const peak = Math.max(...tables.map((t) => rowsOf(t.parts)), 1)
  const silent = useMemo(() => tables.filter((t) => t.shape !== "shared" && rowsOf(t.parts) > 0).flatMap((t) =>
    t.fields.filter((f) => f.declared).map((f) => ({ table: t.table, field: f, m: makeupOf(f, t.parts) }))
      .filter(({ m }) => m.base > 0 && m.value + m.empty + m.cleared === 0)), [tables])
  const business = tables.filter((t) => t.shape !== "shared")
  const devices = new Set(tables.flatMap((t) => t.parts.map((p) => p.device))).size

  return (
    <div className="space-y-6">
      <p className="text-sm text-stone-600">
        {sources.length} 个来源、{business.length} 张表、{devices} 台设备，共 {short(business.reduce((s, t) => s + rowsOf(t.parts), 0))} 行。
        这里是写下来的原样：没去重，没合并，也没沿用旧值。
      </p>
      <div className="flex flex-wrap items-center gap-x-6 gap-y-2">
        <Legend />
        <input type="search" value={search} onChange={(e) => setSearch(e.target.value)} placeholder="找表名或字段名" aria-label="找表名或字段名"
          className="w-48 rounded border border-stone-300 px-2 py-1 text-xs" />
        <label className="text-xs text-stone-600">
          <input type="checkbox" checked={withShared} onChange={(e) => setWithShared(e.target.checked)} className="mr-1.5 align-[-1px]" />
          也列出采集自己的表（运行、覆盖、通道、进度）
        </label>
      </div>
      <div className="overflow-x-auto">
        <table className="w-full min-w-4xl border-separate border-spacing-0 text-sm">
          <thead className="text-left align-bottom text-xs text-stone-500">
            <tr>
              <th className="pb-1 font-normal">表</th>
              <th className="pb-1 font-normal">类型</th>
              <th className="pb-1 pr-4 text-right font-normal">行数</th>
              <th className="pb-1 font-normal">每个字段一格，填得越高越满</th>
              <th className="pb-1 font-normal">
                <span className="flex items-end">{months.map((m, i) => (
                  <span key={m} className="w-8 flex-none text-center whitespace-nowrap">
                    {(i === 0 || m.endsWith("-01")) && <span className="block text-stone-400">{m.slice(0, 4)}</span>}{Number(m.slice(5))} 月
                  </span>
                ))}</span>
              </th>
            </tr>
          </thead>
          {sources.map(([source, list]) => {
            const shown = list.filter((t) => (withShared || t.shape !== "shared") && hits(t))
              .sort((a, b) => Number(a.shape === "shared") - Number(b.shape === "shared") || rowsOf(b.parts) - rowsOf(a.parts))
            return shown.length > 0 && (
              <tbody key={source}>
                <tr><th colSpan={5} scope="rowgroup" className="border-b border-stone-200 pt-5 pb-1 text-left font-medium">{source}</th></tr>
                {shown.map((t) => <MapRow key={t.table} table={t} months={months} peak={peak} wanted={wanted} onOpen={onOpen} />)}
              </tbody>
            )
          })}
        </table>
      </div>
      {silent.length > 0 && (
        <details className="text-sm">
          <summary className="cursor-pointer text-stone-700">{silent.length} 个字段有行却从没写过值</summary>
          <ul className="mt-2 columns-1 gap-8 md:columns-2">
            {silent.map(({ table, field, m }) => (
              <li key={table + field.name} className="break-inside-avoid py-0.5">
                <button type="button" onClick={() => onOpen(table)} className="font-mono text-xs text-sky-800 hover:underline">{table}.{field.name}</button>
                <span className="ml-2 text-xs text-stone-500">{field.description}{m.unknown > 0 && ` ${percent(m.unknown, m.base)} 读不到`}</span>
              </li>
            ))}
          </ul>
        </details>
      )}
    </div>
  )
}

function MapRow({ table, months, peak, wanted, onOpen }: { table: Table; months: string[]; peak: number; wanted: string; onOpen: (table: string) => void }) {
  const rows = rowsOf(table.parts)
  const name = table.table.split(".")[1]
  const monthly = byMonth(table.parts)
  const busiest = Math.max(...[...monthly.values()].map(rowsOf), 1)
  return (
    <tr className="group cursor-pointer hover:bg-stone-50" onClick={() => onOpen(table.table)}>
      <td className="max-w-72 py-1 pr-4">
        <button type="button" className="font-mono text-[13px] text-sky-900 group-hover:underline">{name}</button>
        <div className="truncate text-xs text-stone-500" title={table.description}>{table.description || sharedTables[name]}</div>
      </td>
      <td className="pr-4 text-xs whitespace-nowrap text-stone-500" title={shapes[table.shape].hint}>{shapes[table.shape].label}</td>
      <td className="pr-4 text-right text-xs tabular-nums" title={`${count(rows)} 行`}>
        {short(rows)}
        <span className="ml-auto block h-1 bg-stone-400" style={{ width: rows ? Math.max(1, (Math.log10(rows + 1) / Math.log10(peak + 1)) * 48) : 0 }} />
      </td>
      <td className="pr-6">
        <span className="flex gap-px">
          {table.fields.filter((f) => f.declared || table.shape === "shared").map((f) => {
            const m = makeupOf(f, table.parts)
            return (
              <span key={f.name} title={`${f.name}：${describe(f)}\n${m.base ? makeupText(m, table.shape) : "没有行"}`}
                className={wanted && f.name.includes(wanted) ? "outline-2 outline-offset-1 outline-amber-500" : ""}>
                <MakeupBar makeup={m} shape={table.shape} vertical />
              </span>
            )
          })}
        </span>
      </td>
      <td>
        <span className="flex h-6 items-end">
          {months.map((m) => {
            const n = rowsOf(monthly.get(m) ?? [])
            return (
              <span key={m} className="flex h-full w-8 flex-none items-end border-b border-stone-200 px-px" title={`${m}：${count(n)} 行`}>
                {n > 0 && <i className="block w-full bg-stone-500" style={{ height: `${Math.max(8, Math.sqrt(n / busiest) * 100)}%` }} />}
              </span>
            )
          })}
        </span>
      </td>
    </tr>
  )
}
