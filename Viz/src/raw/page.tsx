import { useQuery, useQueryClient } from "@tanstack/react-query"
import { getRouteApi, Link } from "@tanstack/react-router"
import { useEffect, useMemo, useRef, useState, useSyncExternalStore, type ReactNode } from "react"
import { read } from "../api"
import { Choice } from "../components/ui/controls"
import { isDate } from "../data"
import { IconButton } from "../hud/icons"
import { Nav, views } from "../hud/nav"
import { Count } from "../hud/summary"
import { isNight, light } from "../light"
import type { Colors } from "../world/paint"
import { Calendar } from "./calendar"
import { count, monthsBetween, nameOf, ownOf, readable, readDays, readTables, readValues, rowsOf, shapes, sourceOf, sourcesOf, timeOf, type Filter, type Source, type Table } from "./data"
import { FieldList } from "./fields"
import { DayBars, dotted, Legend, paintOf, Tips, useSourcePaints } from "./marks"
import { RowList } from "./rows"
import { Moment, ObjectLife } from "./state"
import { about, Yard } from "./yard"

// The URL is the whole view. `at` is the instant the moment view stands at, `until` the last day the calendar shows, `field` the column that was asked for.
export type RawView = { table?: string; view: "fields" | "days" | "rows" | "moment" | "object"; where: string[]; device?: string; day?: string; key?: string; at?: number; until?: string; field?: string }

export function rawViewOf(search: Record<string, unknown>): RawView {
  const { table, view, where, device, day, key, at, until, field } = search
  const named = typeof table === "string" && /^[a-z0-9_-]+\.[a-z0-9_]+$/.test(table) ? table : undefined
  return {
    table: named,
    view: !named ? (view === "days" ? view : "fields") : view === "rows" || view === "moment" || (view === "object" && key !== undefined) ? view : "fields",
    where: Array.isArray(where) ? where.filter((w) => typeof w === "string" && /^\w+[=~:]/.test(w)) : [],
    device: typeof device === "string" ? device : undefined,
    day: typeof day === "string" && isDate(day) ? day : undefined,
    // The router reads "?key=12" as a number.
    key: key === undefined ? undefined : String(key),
    at: typeof at === "number" && Number.isFinite(at) ? at : undefined,
    until: typeof until === "string" && isDate(until) ? until : undefined,
    field: typeof field === "string" ? field : undefined,
  }
}

const route = getRouteApi("/raw")
type Go = (change: Partial<RawView>, replace?: boolean) => void

const narrow = matchMedia("(max-width: 820px)")
const useSmall = () => useSyncExternalStore((f) => { narrow.addEventListener("change", f); return () => narrow.removeEventListener("change", f) }, () => narrow.matches)

export function RawPage() {
  const search = route.useSearch()
  const navigate = route.useNavigate()
  const client = useQueryClient()
  // An instant belongs to the day it was chosen on.
  const go: Go = (change, replace) => void navigate({ search: (prev) => rawViewOf({ ...prev, ...("day" in change && { at: undefined }), ...change }), replace })
  const tables = useQuery({ queryKey: ["raw", "tables"], queryFn: readTables })
  const table = tables.data?.find((t) => t.table === search.table)
  const every = useMemo(() => sourcesOf(tables.data ?? []), [tables.data])
  const colors = useSourcePaints(every)
  const small = useSmall()

  const [dark, setDark] = useState(() => isNight(light.hour ?? new Date().getHours()))
  useEffect(() => {
    document.documentElement.toggleAttribute("data-dark", dark)
    return () => document.documentElement.removeAttribute("data-dark")
  }, [dark])

  const [searching, setSearching] = useState(false)
  const [text, setText] = useState("")
  const wanted = search.table ? "" : text.trim().toLowerCase()
  const [shared, setShared] = useState(false)
  const [only, setOnly] = useState<string>() // one source
  const sources = useMemo(() => every.filter((s) => !only || s.name === only).map((s) => ({ ...s, tables: s.tables.filter((t) => (shared || t.shape !== "shared") && (!wanted || t.table.includes(wanted) || ownOf(t).some((f) => f.name.includes(wanted)))) })).filter((s) => s.tables.length), [every, only, shared, wanted])

  // Leaving a table, or an object, leads back to what it was opened from.
  const before = useRef<{ all?: RawView; table?: RawView }>({})
  useEffect(() => {
    if (!search.table) before.current = { all: search }
    else if (search.view !== "object") before.current.table = search
  }, [search])
  const back = (to: RawView) => void navigate({ search: () => rawViewOf(to) })
  const leave = () => back(before.current.all ?? { view: search.until ? "days" : "fields", until: search.until, day: search.day, where: [] })
  const opened = () => (before.current.table?.table === search.table ? before.current.table : undefined)
  const leaveObject = () => back(opened() ?? { table: search.table, view: "rows", where: [], until: search.until })
  useEffect(() => { if (!search.field) scrollTo(0, 0) }, [search.table, search.view])
  useEffect(() => {
    const key = (e: KeyboardEvent) => {
      if (e.metaKey || e.ctrlKey || e.altKey) return
      if (e.key === "Escape") { if (!search.table && (searching || text)) { setSearching(false); setText("") } else if (!search.table && only) setOnly(undefined); else if (search.view === "object") leaveObject(); else if (search.table) leave(); return }
      if (e.target instanceof HTMLInputElement || e.target instanceof HTMLSelectElement) return
      if (e.key === "/" && !search.table) { e.preventDefault(); setSearching(true) }
      else if (views[Number(e.key) - 1]) void navigate({ to: "/", search: { view: views[Number(e.key) - 1][0], day: search.day } })
    }
    addEventListener("keydown", key)
    return () => removeEventListener("keydown", key)
  })

  const [stuck, setStuck] = useState<string>()
  async function refresh() {
    await client.cancelQueries()
    // What was cancelled has to be read again even when the service could not be told to forget.
    try { const res = await fetch("/api/refresh", { method: "POST" }); setStuck(res.ok ? undefined : `${res.status}`) }
    catch (e) { setStuck((e as Error).message) }
    finally { await client.invalidateQueries() }
  }

  return (
    <div className="floor relative min-h-dvh text-ink">
      <Nav on="raw" tight={searching} onView={(view) => void navigate({ to: "/", search: { view, day: search.day } })}
        raw={(look) => <Link to="/raw" search={{ view: "fields", where: [] }} aria-current="page" className={look}>原始数据</Link>}>
        {!search.table && (searching ? (
          <input autoFocus type="search" value={text} placeholder="表名或字段名" aria-label="搜索表名或字段名" onChange={(e) => setText(e.target.value)} onBlur={() => { if (!text) setSearching(false) }}
            className="mr-2 w-60 border-b-2 border-ink bg-transparent px-1 py-1 outline-none placeholder:text-muted narrow:w-36 small:w-28 [&::-webkit-search-cancel-button]:hidden" />
        ) : <IconButton icon="search" label="搜索" onClick={() => setSearching(true)} />)}
        <IconButton icon="again" label="重新读取" className="p-2" onClick={refresh} />
        <IconButton icon={dark ? "sun" : "moon"} label={dark ? "换成白天" : "换成夜里"} className="mr-3 p-2 small:mr-1" onClick={() => { light.hour = dark ? 13 : 22; setDark(!dark) }} />
      </Nav>
      {tables.isFetching && <p className="absolute top-3 left-8 text-xs text-muted small:top-12 small:right-4 small:left-auto">读取中…</p>}
      {stuck && <p className="absolute top-18 right-8 z-20 bg-red-600 px-3 py-2 text-[13px] text-white">重新读取失败：{stuck}</p>}
      {tables.error ? <p className="absolute top-24 left-8 max-w-md bg-red-600 px-3 py-2 text-[13px] text-white">读取失败：{tables.error.message}</p>
        : !tables.data ? null
        : table ? <TablePage key={table.table} table={table} color={paintOf(colors, sourceOf(table))} search={search} go={go} onLeave={search.view === "object" ? leaveObject : leave} />
        : search.table ? <Frame side={<><Back onClick={leave}>全部表</Back><p>没有 {search.table} 这张表</p></>}>{null}</Frame>
        : (
          <Frame side={<Figures all={every} sources={sources} colors={colors} view={search.view} day={search.day} shared={shared} only={only} onShared={setShared} onOnly={setOnly} go={go} />}>
            {sources.length === 0 ? <p className="text-muted">没有叫这个名字的表或字段</p>
              : search.view === "days" ? <Calendar sources={sources} colors={colors} day={search.day} until={search.until} small={small} onUntil={(until) => go({ until }, true)}
                onOpen={(name, day) => go({ table: name, view: day ? "rows" : "fields", day: day ?? search.day, where: [] })} />
              : <Yard sources={sources} colors={colors} wanted={wanted} onOpen={(name, field) => go({ table: name, field, view: search.day && !field ? "rows" : "fields", where: [] })} />}
          </Frame>
        )}
      <Tips />
    </div>
  )
}

// The numbers stand still on the left, or above it all where there is no room.
const Frame = ({ side, children }: { side: ReactNode; children: ReactNode }) => (
  <div className="grid grid-cols-[18rem_minmax(0,1fr)] small:block">
    <aside className="sticky top-0 max-h-dvh self-start overflow-y-auto pt-8 pb-8 pl-8 [scrollbar-width:none] small:static small:max-h-none small:px-4 small:pt-14 small:pb-0"><div className="entering space-y-6 small:space-y-4">{side}</div></aside>
    <main className="min-w-0 pt-22 pr-9 pb-10 pl-10.5 small:px-4 small:pt-6">{children}</main>
  </div>
)

const Back = ({ children, onClick }: { children: string; onClick: () => void }) => <button type="button" onClick={onClick} className="mark -ml-1.5 px-1.5 py-1 text-sm text-muted">‹ {children}</button>

// The large number and its unit, apart.
const Rows = ({ n }: { n: number }) => { const [big, unit] = n >= 1e8 ? [(n / 1e8).toFixed(1), "亿"] : n >= 1e5 ? [Math.round(n / 1e4), "万"] : n >= 1e4 ? [(n / 1e4).toFixed(1), "万"] : [n, ""]; return <Count n={big} unit={`${unit}行`} /> }
const Figure = ({ label, children }: { label: string; children: ReactNode }) => <div><p className="text-xs text-muted">{label}</p><p className="whitespace-nowrap">{children}</p></div>
const figures = "grid w-fit grid-cols-[auto_auto] gap-x-8 gap-y-4 small:grid-cols-[repeat(4,auto)] small:gap-x-5"

const Chip = ({ children, label, onRemove }: { children: ReactNode; label: string; onRemove: () => void }) => (
  <span className="flex w-fit max-w-full items-center bg-ink pl-2 text-xs leading-6 text-ground"><span className="min-w-0 truncate" title={label}>{children}</span>
    <button type="button" aria-label={`去掉 ${label}`} onClick={onRemove} className="shrink-0 px-2 opacity-60 hover:opacity-100">×</button></span>
)

function Figures({ all, sources, colors, view, day, shared, only, onShared, onOnly, go }: { all: Source[]; sources: Source[]; colors: Colors; view: RawView["view"]; day?: string; shared: boolean; only?: string; onShared: (on: boolean) => void; onOnly: (source: string | undefined) => void; go: Go }) {
  const business = all.flatMap((s) => s.tables).filter((t) => t.shape !== "shared")
  const rows = business.reduce((n, t) => n + rowsOf(t.parts), 0)
  const devices = new Set(business.flatMap((t) => t.parts.filter((p) => p.rows > 0).map((p) => p.device))).size
  const [big, unit] = rows >= 1e8 ? [(rows / 1e8).toFixed(1), "亿行"] : rows >= 1e4 ? [Math.round(rows / 1e4).toLocaleString("en"), "万行"] : [rows.toLocaleString("en"), "行"]
  return (
    <>
      <h1 className="wide text-[58px] leading-[0.8] whitespace-nowrap small:text-[42px]" aria-label={`原始数据，${big}${unit}`}>{big}<span className="ml-2 font-sans text-[15px] font-semibold tracking-normal [font-stretch:100%]">{unit}</span></h1>
      {day && <Chip label={day} onRemove={() => go({ day: undefined })}>{dotted(day)}　0–24 点</Chip>}
      <div className={figures}>
        <Figure label="来源"><Count n={all.length} /></Figure><Figure label="表"><Count n={business.length} /></Figure>
        <Figure label="字段"><Count n={business.reduce((n, t) => n + ownOf(t).length, 0)} /></Figure><Figure label="设备"><Count n={devices} /></Figure>
      </div>
      <Choice label="看法" value={view} options={[{ value: "fields", label: "字段" }, { value: "days", label: "每天" }]} onChange={(v) => go({ view: v, until: undefined })} />
      <ul className="max-w-64 text-[13px] small:max-w-none small:columns-2 small:gap-x-6">
        {all.map((s) => (
          <li key={s.name} className="break-inside-avoid"><button type="button" aria-pressed={only === s.name} onClick={() => onOnly(only === s.name ? undefined : s.name)} className={`mark -mx-1.5 flex w-[calc(100%+0.75rem)] items-center gap-2 px-1.5 py-0.5 text-left ${sources.some((o) => o.name === s.name) ? "" : "opacity-40"}`}>
            <i className="size-2.5 shrink-0 ring-1 ring-edge" style={{ background: paintOf(colors, s.name) }} /><span className="grow truncate">{s.name}</span>
            <span className="wide text-[15px]">{s.rows >= 1e5 ? Math.round(s.rows / 1e4) : s.rows >= 1e4 ? (s.rows / 1e4).toFixed(1) : s.rows.toLocaleString("en")}</span><span className="w-3.5 text-[11px] text-muted">{s.rows >= 1e4 ? "万" : "行"}</span>
          </button></li>
        ))}
      </ul>
      {view === "fields" && <Legend />}
      <button type="button" aria-pressed={shared} onClick={() => onShared(!shared)} className={`mark -ml-1.5 px-1.5 py-1 text-xs ${shared ? "bg-ink text-ground" : "text-muted"}`}>采集内置表</button>
      <About />
    </>
  )
}

// Which program and which store the numbers came from; they differ between a checkout and an installed release.
function About() {
  const about = useQuery({ queryKey: ["about"], queryFn: async () => JSON.parse(await read("/api/about")) as { version: string; viz: string; store: string | null } })
  if (!about.data) return null
  const [viz, commit] = about.data.viz.split("+") // the day and the hash of its commit, or "dev"
  return (
    <p className="max-w-60 text-[11px] wrap-anywhere text-muted">
      Viz {viz} {commit && <a href={`https://github.com/shenxianovo/Orisumi/tree/${commit}`} target="_blank" rel="noreferrer" className="underline underline-offset-2 hover:text-ink">{commit.slice(0, 8)}</a>}
      <br />CLI {about.data.version.replace(/(\+\w{8})\w+/, "$1")}<br />{about.data.store ?? "默认目录"}
    </p>
  )
}

// Two machines can share a host name; the end of the device key then tells them apart.
function namesOf(table: Table): [key: string, name: string][] {
  const names = new Map(table.parts.filter((p) => p.rows > 0).map((p) => [p.device, (p.device_name ?? p.device).replace(/\.local$/, "")]))
  const all = [...names.values()]
  return [...names].map(([key, name]) => [key, all.filter((n) => n === name).length > 1 ? `${name} …${key.slice(-4)}` : name])
}

function TablePage({ table, color, search, go, onLeave }: { table: Table; color: string; search: RawView; go: Go; onLeave: () => void }) {
  const { view, where, device, key } = search
  // Cursors have no time, so a day carried over from another table does not apply.
  const time = timeOf(table)
  const day = time ? search.day : undefined
  const filter = useMemo<Filter>(() => ({ where, day, device }), [where, day, device])
  const listing = view === "fields" || view === "rows"
  const values = useQuery({
    queryKey: ["raw", "values", table.table, filter],
    queryFn: ({ signal }) => readValues(table.table, filter, signal),
    enabled: view === "fields",
  })
  // All the days that meet the other conditions, so another one can be picked while one is.
  const whole = { where, device }
  const days = useQuery({
    queryKey: ["raw", "days", table.table, where.length || device ? whole : {}],
    queryFn: ({ signal }) => readDays(table, whole, signal),
    enabled: !!time && rowsOf(table.parts) > 0,
    placeholderData: (previous) => previous,
  })
  const byField = useMemo(() => (values.data ? new Map(values.data.map((v) => [v.field, v])) : null), [values.data])
  const devices = namesOf(table)
  // Counting only the chosen device's segments keeps the catalog's numbers in step with the asked ones.
  const scoped = useMemo(() => (device ? { ...table, parts: table.parts.filter((p) => p.device === device) } : table), [table, device])
  const filled = scoped.parts.filter((p) => p.rows > 0)
  const months = filled.map((p) => p.month).sort()
  const last = Math.max(...filled.map((p) => p.last ?? 0))
  const noon = () => (day ? Math.min(Date.now(), new Date(`${day}T12:00`).getTime()) : last || Date.now())
  const matched = values.data?.[0]?.rows
  const narrowed = where.length > 0 || !!day
  const add = (condition: string) => { if (!where.includes(condition)) go({ where: [...where, condition], field: undefined }) }
  // Two devices can use the same key, so an object is opened on its own device.
  const openObject = (key: string, device: string, day: string) => go({ view: "object", key, device, day })
  const pickDay = (d: string | undefined) => go({ day: d })
  const name = nameOf(table)
  const longest = Math.max(...name.split("_").map((w) => w.length + 1))

  const side = (
    <>
      <div>
        <Back onClick={onLeave}>{view === "object" ? "原始行" : "全部表"}</Back>
        <p className="mt-3 flex items-center gap-1.5 font-semibold"><i className="size-2.5 ring-1 ring-edge" style={{ background: color }} />{sourceOf(table)}</p>
        <h1 className="wide mt-1 leading-[0.95]" style={{ fontSize: Math.min(44, 256 / (longest * 0.74)) }}>{name.split("_").map((w, i) => <span key={i}>{i > 0 && <>_<wbr /></>}{w}</span>)}</h1>
        <p className="mt-3 text-xs leading-relaxed text-muted">{about(table)} {table.limitations}</p>
        {table.key_meaning && <p className="text-xs leading-relaxed wrap-anywhere text-muted">key：{table.key_meaning}</p>}
      </div>
      {view === "object" ? (
        <div className="text-[13px]"><p className="text-xs text-muted">对象</p><p className="wrap-anywhere select-text">{key || "唯一对象"}</p>{device && <p className="mt-2 text-xs text-muted">{devices.find(([d]) => d === device)?.[1] ?? device}</p>}</div>
      ) : <>
        <div className={figures}>
          <Figure label={narrowed && matched !== undefined && view === "fields" ? "符合条件" : "写下"}><span title={count(narrowed && matched !== undefined && view === "fields" ? matched : rowsOf(scoped.parts))}><Rows n={narrowed && matched !== undefined && view === "fields" ? matched : rowsOf(scoped.parts)} /></span></Figure>
          <Figure label="字段"><Count n={ownOf(table).length} /></Figure>
          {days.data && !days.isPlaceholderData && <Figure label="有数据"><Count n={Object.keys(days.data).length} unit="天" /></Figure>}
          <Figure label="类型"><span className="text-[15px] leading-[30px] font-semibold" title={shapes[table.shape].hint}>{shapes[table.shape].label}</span></Figure>
        </div>
        {filled.length > 0 && <Choice label="看法" value={view} onChange={(v) => go({ view: v, field: undefined, at: v === "moment" ? (search.at ?? noon()) : search.at })}
          options={[{ value: "fields" as RawView["view"], label: "字段" }, { value: "rows", label: "原始行" }, ...(table.shape === "state" ? [{ value: "moment" as const, label: "某一刻" }] : [])]} />}
        {devices.length > 1 && (
          <ul className="max-w-64 text-[13px]" aria-label="设备">
            {devices.map(([key, name]) => <li key={key}><button type="button" aria-pressed={device === key} onClick={() => go({ device: device === key ? undefined : key })} className={`mark -mx-1.5 flex w-[calc(100%+0.75rem)] items-center gap-2 px-1.5 py-0.5 text-left ${device && device !== key ? "opacity-45" : ""}`}>
              <span className="min-w-0 grow truncate">{name}</span><span className="text-xs text-muted">{count(rowsOf(table.parts.filter((p) => p.device === key)))} 行</span></button></li>)}
          </ul>
        )}
        {listing && filled.length > 0 && <Filters where={where} day={day} table={table} onChange={go} />}
        {view === "fields" && <Legend />}
      </>}
    </>
  )
  return (
    <Frame side={side}>
      {filled.length === 0 ? <p className="mb-8 text-muted">还没有写入过</p> : listing && time && <div className="mb-7 h-[88px]">{days.error ? <p className="w-fit bg-red-600 px-3 py-2 text-[13px] text-white">读取失败：{days.error.message}</p>
        : days.data && <div inert={days.isPlaceholderData} className={days.isPlaceholderData ? "opacity-30" : ""}><DayBars days={days.data} selected={day} color={color} onPick={pickDay} /></div>}</div>}
      {values.error && view === "fields" && <p className="mb-4 w-fit bg-red-600 px-3 py-2 text-[13px] text-white">读取失败：{values.error.message}</p>}
      {view === "fields" && <FieldList table={scoped} values={byField} filter={filter} color={color} aimed={search.field} onWhere={add} months={months.length ? monthsBetween(months[0], months.at(-1)!) : []} />}
      {view === "rows" && <RowList table={table} filter={filter} onObject={table.shape === "state" ? (r, d) => openObject(String(r.row.key), r.device, d) : undefined} />}
      {view === "moment" && <Moment table={table} device={device} deviceNames={new Map(devices)} at={search.at ?? noon()} onAt={(at) => go({ at })} onObject={openObject} />}
      {view === "object" && <div className="space-y-7"><ObjectLife table={table} device={device} objectKey={key!} day={day} color={color} onDay={pickDay} /><ObjectRows table={table} device={device} objectKey={key!} day={day} /></div>}
    </Frame>
  )
}

function ObjectRows({ table, device, objectKey, day }: { table: Table; device?: string; objectKey: string; day?: string }) {
  const filter = useMemo<Filter>(() => ({ where: [`key=${objectKey}`], day, device }), [objectKey, day, device])
  return <RowList table={table} filter={filter} />
}

function Filters({ where, day, table, onChange }: { where: string[]; day?: string; table: Table; onChange: Go }) {
  const texts = table.fields.filter((f) => f.type === "TEXT" && !["op", "unknown", "cleared"].includes(f.name))
  const [field, setField] = useState(() => (texts.find((f) => f.declared) ?? texts[0])?.name ?? "")
  const [text, setText] = useState("")
  return (
    <div className="max-w-64 space-y-1.5">
      {day && <Chip label={day} onRemove={() => onChange({ day: undefined })}>{dotted(day)}　0–24 点</Chip>}
      {where.map((w) => <Chip key={w} label={readable(w)} onRemove={() => onChange({ where: where.filter((o) => o !== w) })}>{readable(w)}</Chip>)}
      {texts.length > 0 && (
        <form className="flex items-end gap-2 text-[13px]" onSubmit={(e) => { e.preventDefault(); if (text) onChange({ where: [...where.filter((w) => w !== `${field}~${text}`), `${field}~${text}`] }); setText("") }}>
          <select aria-label="筛选字段" value={field} onChange={(e) => setField(e.target.value)} className="w-26 border-b border-line bg-transparent py-1 outline-none focus-visible:border-you">
            {texts.map((f) => <option key={f.name}>{f.name}</option>)}
          </select>
          <input value={text} onChange={(e) => setText(e.target.value)} placeholder="包含…" aria-label="筛选内容" className="min-w-0 grow border-b border-line bg-transparent py-1 outline-none placeholder:text-muted focus-visible:border-you" />
        </form>
      )}
    </div>
  )
}
