import { useQuery, useQueryClient } from "@tanstack/react-query"
import { getRouteApi } from "@tanstack/react-router"
import { useMemo, useState } from "react"
import { Choice } from "../components/ui/controls"
import { isDate } from "../data"
import { About, Header } from "../header"
import { count, monthsBetween, readable, readTables, readValues, rowsOf, shapes, sharedTables, type Filter, type Table } from "./data"
import { FieldList, timeOf } from "./fields"
import { TableMap } from "./map"
import { Legend } from "./marks"
import { RowList } from "./rows"
import { Moment, ObjectLife } from "./state"

// Like the readings page, the URL is the whole view. `at` is the instant the moment view stands at.
export type RawView = { table?: string; view: "fields" | "rows" | "moment" | "object"; where: string[]; device?: string; day?: string; key?: string; at?: number }

export function rawViewOf(search: Record<string, unknown>): RawView {
  const { table, view, where, device, day, key, at } = search
  return {
    table: typeof table === "string" && /^[a-z0-9_-]+\.[a-z0-9_]+$/.test(table) ? table : undefined,
    view: view === "rows" || view === "moment" || (view === "object" && key !== undefined) ? view : "fields",
    where: Array.isArray(where) ? where.filter((w) => typeof w === "string" && /^\w+[=~:]/.test(w)) : [],
    device: typeof device === "string" ? device : undefined,
    day: typeof day === "string" && isDate(day) ? day : undefined,
    // The router reads "?key=12" as a number.
    key: key === undefined ? undefined : String(key),
    at: typeof at === "number" && Number.isFinite(at) ? at : undefined,
  }
}

const route = getRouteApi("/raw")

export function RawPage() {
  const search = route.useSearch()
  const navigate = route.useNavigate()
  const client = useQueryClient()
  const go = (change: Partial<RawView>) => navigate({ search: (prev) => rawViewOf({ ...prev, ...change }) })
  const tables = useQuery({ queryKey: ["raw", "tables"], queryFn: readTables })
  const table = tables.data?.find((t) => t.table === search.table)

  async function refresh() {
    await client.cancelQueries()
    await fetch("/api/refresh", { method: "POST" })
    await client.invalidateQueries()
  }

  return (
    <main className="mx-auto max-w-[80rem] space-y-5 px-8 pb-10 text-ink">
      <Header onRefresh={refresh}>{tables.isFetching && "读取中…"}</Header>
      {tables.error && <p className="rounded bg-red-50 p-3 text-sm text-red-700">读取失败：{tables.error.message}</p>}
      {tables.data && !search.table && (
        <>
          {search.day && <DayNote day={search.day} onClear={() => go({ day: undefined })} />}
          <TableMap tables={tables.data} onOpen={(name) => go({ table: name, view: search.day ? "rows" : "fields", where: [] })} />
        </>
      )}
      {tables.data && search.table && !table && <p className="text-sm text-stone-600">未找到表 {search.table}。<button type="button" className="text-sky-800 hover:underline" onClick={() => go({ table: undefined })}>返回全部表</button></p>}
      {table && <TablePage key={table.table} table={table} search={search} go={go} />}
      <About />
    </main>
  )
}

function DayNote({ day, onClear }: { day: string; onClear: () => void }) {
  return <p className="text-sm text-stone-700">已筛选日期：{day} 0–24 点（打开任意表仅显示当天数据）。<button type="button" onClick={onClear} className="ml-2 text-sky-800 hover:underline">清除日期</button></p>
}

function TablePage({ table, search, go }: { table: Table; search: RawView; go: (change: Partial<RawView>) => void }) {
  const { view, where, device, key } = search
  // Cursors have no time, so a day carried over from another table does not apply.
  const day = timeOf(table) ? search.day : undefined
  const filter = useMemo<Filter>(() => ({ where, day, device }), [where, day, device])
  const name = table.table.split(".")[1]
  const values = useQuery({
    queryKey: ["raw", "values", table.table, filter],
    queryFn: ({ signal }) => readValues(table.table, filter, signal),
    enabled: view === "fields",
  })
  const byField = useMemo(() => (values.data ? new Map(values.data.map((v) => [v.field, v])) : null), [values.data])
  const devices = namesOf(table)
  // Counting only the chosen device's segments keeps the catalog's numbers in step with the asked ones.
  const scoped = useMemo(() => (device ? { ...table, parts: table.parts.filter((p) => p.device === device) } : table), [table, device])
  const filled = scoped.parts.filter((p) => p.rows > 0)
  const months = filled.map((p) => p.month).sort()
  const last = Math.max(...filled.map((p) => p.last ?? 0))
  const matched = values.data?.[0]?.rows
  const narrowed = where.length > 0 || !!day
  const add = (condition: string) => { if (!where.includes(condition)) go({ where: [...where, condition] }) }
  // Two devices can use the same key, so an object is opened on its own device.
  const openObject = (key: string, device: string, day: string) => go({ view: "object", key, device, day })

  return (
    <div className="space-y-5">
      <div className="space-y-1">
        <p className="text-sm"><button type="button" onClick={() => go({ table: undefined, view: "fields", where: [], device: undefined, key: undefined, at: undefined })} className="text-sky-800 hover:underline">← 全部表</button></p>
        <h2 className="font-mono text-lg font-medium">{table.table}</h2>
        <p className="text-sm text-stone-700">{table.description || sharedTables[name]} {table.limitations && <span className="text-stone-500">{table.limitations}</span>}</p>
        <p className="text-sm text-stone-500">
          <span title={shapes[table.shape].hint}>{shapes[table.shape].label}表</span>
          {table.key_meaning && <> · key：<span className="font-mono text-xs">{table.key_meaning}</span></>}
          {" · "}
          {filled.length ? `${count(rowsOf(scoped.parts))} 行` : "暂无数据"}
          {table.shape !== "shared" && (table.has_reader ? " · 有读取器" : " · 无读取器")}
        </p>
      </div>
      {view !== "object" ? (
        <div className="flex flex-wrap items-center gap-3">
          <Choice label="视图" value={view} onChange={(v) => go({ view: v, at: v === "moment" ? (search.at ?? (day ? Math.min(Date.now(), new Date(`${day}T12:00`).getTime()) : last || Date.now())) : search.at })}
            options={[{ value: "fields" as const, label: "字段" }, { value: "rows" as const, label: "原始行" },
              ...(table.shape === "state" ? [{ value: "moment" as const, label: "某一刻" }] : [])]} />
          {devices.length > 1 && <Choice label="设备" value={device ?? ""} onChange={(d) => go({ device: d || undefined })}
            options={[{ value: "", label: "全部设备" }, ...devices.map(([key, name]) => ({ value: key, label: name }))]} />}
          {view === "fields" && <Legend />}
        </div>
      ) : (
        <div className="flex flex-wrap items-center gap-3 text-sm">
          <button type="button" onClick={() => go({ view: "rows", key: undefined, day: undefined })} className="text-sky-800 hover:underline">← 原始行</button>
          <span>{key ? <>对象 <span className="font-mono text-xs break-all">{key}</span></> : "唯一对象"}{device && ` · ${devices.find(([d]) => d === device)?.[1] ?? device}`}</span>
        </div>
      )}
      {(view === "fields" || view === "rows") && (
        <Filters where={where} day={day} table={table} onChange={(change) => go(change)}>
          {narrowed && view === "fields" && matched !== undefined && `匹配 ${count(matched)} 行`}
        </Filters>
      )}
      {values.error && view === "fields" && <p className="rounded bg-red-50 p-3 text-sm text-red-700">读取失败：{values.error.message}</p>}
      {view === "fields" && <FieldList table={scoped} values={byField} filter={filter} onWhere={add} onDay={(d) => go({ day: d })}
        months={months.length ? monthsBetween(months[0], months.at(-1)!) : []} />}
      {view === "rows" && <RowList table={table} filter={filter} onDay={(d) => go({ day: d })} onObject={table.shape === "state" ? (r, d) => openObject(String(r.row.key), r.device, d) : undefined} />}
      {view === "moment" && <Moment table={table} device={device} deviceNames={new Map(devices)} at={search.at ?? Date.now()} onAt={(at) => go({ at })} onObject={openObject} />}
      {view === "object" && (
        <>
          <ObjectLife table={table} device={device} objectKey={key!} day={day} onDay={(d) => go({ day: d })} />
          <h3 className="text-sm font-medium">该对象的原始行</h3>
          <ObjectRows table={table} device={device} objectKey={key!} day={day} go={go} />
        </>
      )}
    </div>
  )
}

// Two machines can share a host name; the end of the device key then tells them apart.
function namesOf(table: Table): [key: string, name: string][] {
  const names = new Map(table.parts.filter((p) => p.rows > 0).map((p) => [p.device, (p.device_name ?? p.device).replace(/\.local$/, "")]))
  const all = [...names.values()]
  return [...names].map(([key, name]) => [key, all.filter((n) => n === name).length > 1 ? `${name} …${key.slice(-4)}` : name])
}

function ObjectRows({ table, device, objectKey, day, go }: { table: Table; device?: string; objectKey: string; day?: string; go: (change: Partial<RawView>) => void }) {
  const filter = useMemo<Filter>(() => ({ where: [`key=${objectKey}`], day, device }), [objectKey, day, device])
  return <RowList table={table} filter={filter} onDay={(d) => go({ day: d })} />
}

function Filters({ where, day, table, onChange, children }: {
  where: string[]; day?: string; table: Table; onChange: (change: Partial<RawView>) => void; children?: React.ReactNode
}) {
  const texts = table.fields.filter((f) => f.type === "TEXT" && !["op", "unknown", "cleared"].includes(f.name))
  const [field, setField] = useState(() => (texts.find((f) => f.declared) ?? texts[0])?.name ?? "")
  const [text, setText] = useState("")
  const chip = "rounded bg-stone-900 py-1 pr-1.5 pl-2.5 text-xs text-white"
  const remove = (label: string, onClick: () => void) => <button type="button" aria-label={`移除筛选 ${label}`} onClick={onClick} className="ml-1.5 px-1 text-stone-400 hover:text-white">×</button>
  return (
    <div className="flex flex-wrap items-center gap-2 text-sm">
      {day && <span className={chip}>{timeOf(table)}：{day} 0–24 点{remove(day, () => onChange({ day: undefined }))}</span>}
      {where.map((w) => (
        <span key={w} className={chip}><span className="inline-block max-w-96 truncate align-bottom" title={readable(w)}>{readable(w)}</span>
          {remove(readable(w), () => onChange({ where: where.filter((o) => o !== w) }))}</span>
      ))}
      {texts.length > 0 && (
        <form className="flex items-center gap-1" onSubmit={(e) => { e.preventDefault(); if (text) onChange({ where: [...where.filter((w) => w !== `${field}~${text}`), `${field}~${text}`] }); setText("") }}>
          <select aria-label="筛选字段" value={field} onChange={(e) => setField(e.target.value)} className="rounded border border-stone-300 px-1.5 py-1 font-mono text-xs">
            {texts.map((f) => <option key={f.name}>{f.name}</option>)}
          </select>
          <input value={text} onChange={(e) => setText(e.target.value)} placeholder="筛选包含内容，回车确认" aria-label="筛选内容" className="w-48 rounded border border-stone-300 px-2 py-1 text-xs" />
        </form>
      )}
      <span className="text-stone-500">{children}</span>
    </div>
  )
}
