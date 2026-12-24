// What the numbers on the left count, one to a line: the sources, the tables, the columns, the devices. Any heading sorts them.
import { useMemo, useState, type ReactNode } from "react"
import type { Colors } from "../world/paint"
import { count, describe, makeupsOf, moment, nameOf, ownOf, percent, rowsOf, shapes, sourceOf, type Part, type Source, type Table } from "./data"
import { labelOf, makeupText, paintOf, textures, vars, type Kind } from "./marks"

export const lists = ["sources", "tables", "fields", "devices"] as const
export type ListOf = (typeof lists)[number]

type Column<T> = { name: string; sort: (row: T) => number | string; show?: (row: T) => ReactNode; right?: boolean; up?: boolean }

function Sheet<T>({ rows, columns, sorted, id, onOpen }: { rows: T[]; columns: Column<T>[]; sorted: string; id: (row: T) => string; onOpen: (row: T) => void }) {
  const [by, setBy] = useState({ name: sorted, turned: false })
  const column = columns.find((c) => c.name === by.name) ?? columns[0]
  // Numbers from the largest, names from A; a second click turns it round.
  const up = (typeof (rows[0] && column.sort(rows[0])) === "string" || !!column.up) !== by.turned
  const list = useMemo(() => rows.toSorted((a, b) => {
    const [x, y] = [column.sort(a), column.sort(b)]
    return (typeof x === "string" ? x.localeCompare(String(y)) : x - Number(y)) * (up ? 1 : -1)
  }), [rows, column.name, up])
  return (
    <div className="sheet" style={{ maxHeight: "calc(100dvh - 8.5rem)" }}>
      <table>
        <thead><tr>{columns.map((c) => <th key={c.name} aria-sort={c === column ? (up ? "ascending" : "descending") : undefined} className={c.right ? "text-right" : ""}>
          <button type="button" onClick={() => setBy({ name: c.name, turned: c === column && !by.turned })} className="mark -mx-1.5 px-1.5 py-0.5">{c.name}<span aria-hidden className={c === column ? "" : "invisible"}> {up ? "↑" : "↓"}</span></button></th>)}</tr></thead>
        <tbody>{list.map((r) => (
          <tr key={id(r)} className="line" tabIndex={0} onClick={() => onOpen(r)} onKeyDown={(e) => { if (e.key === "Enter" && e.target === e.currentTarget) onOpen(r) }}>
            {columns.map((c) => <td key={c.name} className={`whitespace-nowrap ${c.right ? "text-right" : ""}`}>{c.show ? c.show(r) : typeof c.sort(r) === "number" ? count(c.sort(r) as number) : c.sort(r)}</td>)}
          </tr>
        ))}</tbody>
      </table>
    </div>
  )
}

const written = (tables: Table[]) => tables.flatMap((t) => t.parts.filter((p) => p.rows > 0))
const devicesOf = (parts: Part[]) => new Set(parts.map((p) => p.device)).size
const firstOf = (parts: Part[]) => Math.min(...parts.flatMap((p) => p.first ?? []))
const latestOf = (parts: Part[]) => Math.max(...parts.flatMap((p) => p.last ?? []))
const time = (ms: number) => (Number.isFinite(ms) ? moment(ms).slice(0, 16) : <span className="text-muted">—</span>)

const Bar = ({ n, most, color }: { n: number; most: number; color: string }) => (
  <span className="flex items-center justify-end gap-2.5">{count(n)}<span className="h-2 w-24 bg-well small:hidden"><i className="block h-full ring-1 ring-edge" style={{ width: `${(n / Math.max(1, most)) * 100}%`, background: color }} /></span></span>
)
const Named = ({ color, children }: { color: string; children: ReactNode }) => <span className="flex items-center gap-2"><i className="size-2.5 shrink-0 ring-1 ring-edge" style={{ background: color }} /><span>{children}</span></span>

export function List({ of, sources, every, names, colors, wanted, lit, that, onSource, onTable, onDevice }: {
  of: ListOf; sources: Source[]; every: Source[]; names: Map<string, string>; colors: Colors; wanted: string; lit?: Kind; that?: Map<string, number>
  onSource: (source: string) => void; onTable: (table: string, field?: string) => void; onDevice: (device: string, source?: string) => void
}) {
  // On one day only what wrote on it, and by how much; the segments know no more of a day.
  const rowsIn = (tables: Table[]) => tables.reduce((n, t) => n + (that ? that.get(t.table) ?? 0 : rowsOf(t.parts)), 0)
  const kept = that ? sources.map((s) => ({ ...s, tables: s.tables.filter((t) => that.get(t.table)) })).filter((s) => s.tables.length) : sources
  const tables = kept.flatMap((s) => s.tables)
  const most = Math.max(...(of === "sources" ? kept.map((s) => rowsIn(s.tables)) : tables.map((t) => rowsIn([t]))), 1)
  const span = <T,>(parts: (row: T) => Part[]): Column<T>[] => that ? [] : [
    { name: "最早", sort: (r) => firstOf(parts(r)), show: (r) => time(firstOf(parts(r))), up: true },
    { name: "最近", sort: (r) => latestOf(parts(r)), show: (r) => time(latestOf(parts(r))) },
  ]

  if (of === "sources") return <Sheet key={of} rows={kept} id={(s) => s.name} sorted="行" onOpen={(s) => onSource(s.name)} columns={[
    { name: "来源", sort: (s) => s.name, show: (s) => <Named color={paintOf(colors, s.name)}>{s.name}</Named> },
    { name: "行", right: true, sort: (s) => rowsIn(s.tables), show: (s) => <Bar n={rowsIn(s.tables)} most={most} color={paintOf(colors, s.name)} /> },
    { name: "表", right: true, sort: (s) => s.tables.length },
    { name: "字段", right: true, sort: (s) => s.tables.reduce((n, t) => n + ownOf(t).length, 0) },
    ...(that ? [] : [{ name: "设备", right: true, sort: (s: Source) => devicesOf(written(s.tables)) }]),
    ...span((s: Source) => written(s.tables)),
  ]} />

  if (of === "tables") return <Sheet key={of} rows={tables} id={(t) => t.table} sorted="行" onOpen={(t) => onTable(t.table)} columns={[
    { name: "表", sort: (t) => t.table, show: (t) => <Named color={paintOf(colors, sourceOf(t))}><span className="text-muted">{sourceOf(t)}.</span>{nameOf(t)}</Named> },
    { name: "行", right: true, sort: (t) => rowsIn([t]), show: (t) => <Bar n={rowsIn([t])} most={most} color={paintOf(colors, sourceOf(t))} /> },
    { name: "类型", sort: (t) => shapes[t.shape].label },
    { name: "字段", right: true, sort: (t) => ownOf(t).length },
    ...(that ? [] : [{ name: "设备", right: true, sort: (t: Table) => devicesOf(written([t])) }]),
    ...span((t: Table) => written([t])),
  ]} />

  if (of === "devices") {
    // All of them, also while one is picked: this is where another one is.
    const rows = [...names].map(([device, name]) => {
      const own = every.map((s) => ({ name: s.name, tables: s.tables.filter((t) => t.parts.some((p) => p.device === device && p.rows > 0)) })).filter((s) => s.tables.length)
      return { device, name, own, parts: written(own.flatMap((s) => s.tables)).filter((p) => p.device === device) }
    }).filter((d) => d.parts.length)
    const most = Math.max(...rows.map((d) => rowsOf(d.parts)), 1)
    type Device = (typeof rows)[number]
    return <Sheet key={of} rows={rows} id={(d) => d.device} sorted="行" onOpen={(d) => onDevice(d.device)} columns={[
      { name: "设备", sort: (d) => d.name },
      { name: "行", right: true, sort: (d) => rowsOf(d.parts), show: (d) => <Bar n={rowsOf(d.parts)} most={most} color="var(--ink)" /> },
      { name: "表", right: true, sort: (d) => d.own.reduce((n, s) => n + s.tables.length, 0) },
      ...span((d: Device) => d.parts),
      { name: "来源", sort: (d) => d.own.length, show: (d) => <span className="flex min-w-64 flex-wrap gap-x-3">{d.own.map((s) => <button key={s.name} type="button" onClick={(e) => { e.stopPropagation(); onDevice(d.device, s.name) }} className="mark -mx-1 px-1"><Named color={paintOf(colors, s.name)}>{s.name}</Named></button>)}</span> },
    ]} />
  }

  // Columns no row has yet come last whichever way they are sorted by.
  const rows = tables.flatMap((table) => makeupsOf(table).map((m) => ({ table, ...m }))).filter((f) => !wanted || f.table.table.includes(wanted) || f.field.name.includes(wanted)).filter((f) => !lit || f.makeup[lit] > 0)
  type Line = (typeof rows)[number]
  const share = (kind: Kind, up = false) => (f: Line) => (f.makeup.base ? f.makeup[kind] / f.makeup.base : up ? 2 : -1)
  return <Sheet key={`${of} ${lit}`} rows={rows} id={(f) => `${f.table.table}.${f.field.name}`} sorted={lit ? textures.find((t) => t.key === lit)!.label : "有值"} onOpen={(f) => onTable(f.table.table, f.field.name)} columns={[
    { name: "字段", sort: (f) => f.field.name, show: (f) => <Named color={paintOf(colors, sourceOf(f.table))}>{f.field.name}</Named> },
    { name: "表", sort: (f) => f.table.table, show: (f) => <><span className="text-muted">{sourceOf(f.table)}.</span>{nameOf(f.table)}</> },
    { name: "填写", sort: share("value", true), up: true, show: (f) => (
      <span className="flex h-3 w-40 bg-well" style={vars({ "--fill": "var(--ink)" })} title={makeupText(f.makeup, f.table.shape)}>
        {textures.slice(0, 4).filter((t) => f.makeup[t.key] > 0).map((t) => <i key={t.key} className={t.className} style={{ width: `max(${(f.makeup[t.key] / f.makeup.base) * 100}%, 2px)` }} />)}
      </span>) },
    ...textures.map((t): Column<Line> => ({ name: t.label, right: true, up: t.key === "value" && !lit, sort: share(t.key, t.key === "value" && !lit), show: (f) => (f.makeup.base ? <span className={f.makeup[t.key] ? "" : "text-muted/50"} title={labelOf(t, f.table.shape)}>{percent(f.makeup[t.key], f.makeup.base)}</span> : <span className="text-muted/50">—</span>) })),
    { name: "说明", sort: (f) => describe(f.field), show: (f) => <span className="block max-w-72 truncate text-muted" title={describe(f.field)}>{describe(f.field)}</span> },
  ]} />
}
