import { useQueries, useQuery, useQueryClient } from "@tanstack/react-query"
import { getRouteApi, Link, useRouterState } from "@tanstack/react-router"
import { useEffect, useMemo, useRef, useState, useSyncExternalStore, type ReactNode } from "react"
import { read } from "../api"
import { Choice } from "../components/ui/controls"
import { isDate } from "../data"
import { IconButton } from "../hud/icons"
import { Nav, views } from "../hud/nav"
import { Count, Figure } from "../hud/summary"
import { isNight, light } from "../light"
import type { Colors } from "../world/paint"
import { Calendar } from "./calendar"
import { count, dayOf, daysOf, isMonth, lastOf, makeupsOf, monthsBetween, namesOf, nameOf, ownOf, pointingAt, readable, readTables, readValues, rowsOf, shapes, sourceOf, sourcesOf, timeOf, type Filter, type Source, type Table } from "./data"
import { FieldList } from "./fields"
import { List, lists, type ListOf } from "./list"
import { DayBars, Legend, paintOf, spelled, tapFor, Tips, useSourcePaints, type Kind } from "./marks"
import { Months } from "./months"
import { RowList } from "./rows"
import { Moment, ObjectLife } from "./state"
import { WaysProvider, type Ways } from "./ways"
import { about, Yard } from "./yard"

// The URL is the whole view. Over all the tables `list` is what the lines are and `source` the only one shown; of one table `day` can also be a month. `at` is the instant the moment view stands at, `until` the last day the calendar shows, `field` the column that was asked for.
export type RawView = { table?: string; view: "fields" | "days" | "list" | "rows" | "moment" | "object"; list?: ListOf; source?: string; where: string[]; device?: string; day?: string; key?: string; at?: number; until?: string; field?: string }

export function rawViewOf(search: Record<string, unknown>): RawView {
  const { table, view, list, source, where, device, day, key, at, until, field } = search
  const named = typeof table === "string" && /^[a-z0-9_-]+\.[a-z0-9_]+$/.test(table) ? table : undefined
  const listed = named || view !== "list" ? undefined : lists.find((l) => l === list)
  // Of one day only the rows are known: not which columns they filled, nor for which devices they stand.
  const whole = listed === "fields" || listed === "devices"
  const seen = !named ? (view === "days" || listed ? view as "days" | "list" : "fields") : view === "days" || view === "rows" || view === "moment" || (view === "object" && key !== undefined) ? view : "fields"
  return {
    table: named,
    view: seen,
    list: listed,
    source: !named && typeof source === "string" ? source : undefined,
    where: Array.isArray(where) ? where.filter((w) => typeof w === "string" && /^\w+[=~:]/.test(w)) : [],
    device: typeof device === "string" ? device : undefined,
    day: typeof day === "string" && ((isDate(day) && !whole) || (isMonth(day) && named && seen !== "object")) ? day : undefined,
    // The router reads "?key=12" as a number.
    key: key === undefined ? undefined : String(key),
    at: typeof at === "number" && Number.isFinite(at) ? at : undefined,
    until: typeof until === "string" && isDate(until) ? until : undefined,
    field: typeof field === "string" ? field : undefined,
  }
}

const route = getRouteApi("/raw")
// "enter" follows a link, and leaving leads back here; "fresh" forgets the way that led here.
type Go = (change: Partial<RawView>, how?: "replace" | "enter" | "fresh") => void
// Each entry of the browser's history keeps the way that led to it, so its own back and forward stay in step.
declare module "@tanstack/history" { interface HistoryState { trail?: RawView[] } }
const none: RawView[] = []
const placeOf = (to: RawView | undefined, table: string) => (!to?.table ? "全部表" : to.table !== table ? to.table : { fields: "字段", days: "每天", rows: "原始行", moment: "某一刻", object: "对象", list: "" }[to.view])

// How much each table wrote on one day, as far as it has been read.
function useRowsOn(tables: Table[], device: string | undefined, day: string | undefined) {
  const dated = day ? tables.filter((t) => timeOf(t) && rowsOf(t.parts) > 0) : []
  const read = useQueries({ queries: dated.map((t) => daysOf(t, { where: [], device })) })
  return day ? new Map(dated.flatMap((t, i) => { const days = read[i].data; return days ? [[t.table, days[day] ?? 0] as const] : [] })) : undefined
}

const narrow = matchMedia("(max-width: 820px)")
const useSmall = () => useSyncExternalStore((f) => { narrow.addEventListener("change", f); return () => narrow.removeEventListener("change", f) }, () => narrow.matches)

export function RawPage() {
  const search = route.useSearch()
  const navigate = route.useNavigate()
  const client = useQueryClient()
  // An instant belongs to the day it was chosen on.
  const trail = useRouterState({ select: (s) => s.location.state.trail }) ?? none
  const go: Go = (change, how) => void navigate({ search: (prev) => rawViewOf({ ...prev, ...("day" in change && { at: undefined }), ...change }), replace: how === "replace", state: { trail: how === "enter" ? [...trail, search] : how === "fresh" ? [] : trail } })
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
  const [lit, setLit] = useState<Kind>() // the columns that have this way of being without a value, or with one
  const { source: only, device } = search
  const setOnly = (source: string | undefined) => go({ source })
  // What one device wrote is counted as if there were no other.
  const all = useMemo(() => (device && !search.table ? sourcesOf((tables.data ?? []).map((t) => ({ ...t, parts: t.parts.filter((p) => p.device === device) })).filter((t) => rowsOf(t.parts) > 0)) : every), [every, tables.data, device, search.table])
  const names = useMemo(() => namesOf((tables.data ?? []).flatMap((t) => (t.shape === "shared" ? [] : t.parts))), [tables.data])
  // What is shown, the same whatever the device, and all that could be.
  const [sources, whole, beside] = useMemo(() => {
    const keep = (list: Source[], some: boolean) => list.filter((s) => !some || !only || s.name === only).map((s) => ({ ...s, tables: s.tables.filter((t) => (shared || t.shape !== "shared") && (!some || !wanted || t.table.includes(wanted) || ownOf(t).some((f) => f.name.includes(wanted)))) })).filter((s) => s.tables.length)
    return [keep(all, true), keep(every, true), keep(all, false)]
  }, [all, every, only, shared, wanted])
  const that = useRowsOn(beside.flatMap((s) => s.tables), device, search.table ? undefined : search.day)
  // The month of a table is a month or a year in the scene, but no one day.
  const scene = (view: (typeof views)[number][0]) => void navigate({ to: "/", search: { view, day: !search.day || !isMonth(search.day) ? search.day : view === "month" || view === "year" ? `${search.day}-01` : undefined } })

  const leave = () => {
    const to = trail.at(-1) ?? (search.view === "object" ? { table: search.table, view: "rows", where: [] } : { view: search.until && search.table ? "days" : "fields", until: search.until, day: search.table && search.day && !isMonth(search.day) ? search.day : undefined, where: [] }) satisfies RawView
    void navigate({ search: () => rawViewOf(to), state: { trail: trail.slice(0, -1) } })
  }
  // Another view of the same thing begins where it can be seen: on a narrow page it stands below the numbers.
  const stood = useRef<string>(undefined)
  useEffect(() => {
    const same = stood.current === (search.table ?? "")
    stood.current = search.table ?? ""
    if (search.field) return
    scrollTo(0, 0)
    const main = document.querySelector("main")
    if (same && small && main && main.getBoundingClientRect().top > innerHeight * 0.7) main.scrollIntoView()
  }, [search.table, search.view, search.list])
  useEffect(() => {
    const key = (e: KeyboardEvent) => {
      if (e.metaKey || e.ctrlKey || e.altKey) return
      if (e.key === "Escape") { if (!search.table && (searching || text)) { setSearching(false); setText("") } else if (lit) setLit(undefined); else if (search.table || search.list || trail.length) leave(); else if (only || device || search.day) go({ source: undefined, device: undefined, day: undefined }); return }
      if (e.target instanceof HTMLInputElement || e.target instanceof HTMLSelectElement) return
      if (e.key === "/" && !search.table) { e.preventDefault(); setSearching(true) }
      else if (views[Number(e.key) - 1]) scene(views[Number(e.key) - 1][0])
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
      <Nav on="raw" tight={searching} onView={scene}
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
        : table ? <TablePage key={table.table} table={table} tables={tables.data} color={paintOf(colors, sourceOf(table))} search={search} lit={lit} small={small} onLit={setLit} go={go} from={search.view === "object" && !trail.length ? "原始行" : placeOf(trail.at(-1), table.table)} onLeave={leave} />
        : search.table ? <Frame side={<><Back onClick={leave}>全部表</Back><p>没有 {search.table} 这张表</p></>}>{null}</Frame>
        : (
          <Frame side={<Figures beside={beside} sources={sources} whole={whole} that={that} wanted={wanted} colors={colors} search={search} devices={names} lit={lit} shared={shared} onLit={setLit} onShared={setShared} onOnly={setOnly} onLeave={leave} go={go} />}>
            {sources.length === 0 ? <p className="text-muted">没有叫这个名字的表或字段</p>
              : search.list ? <List of={search.list} sources={sources} every={whole} names={names} colors={colors} wanted={wanted} lit={lit} that={that} onSource={(source) => go({ view: "fields", source }, "enter")} onDevice={(device, source) => go({ view: "fields", device, ...(source && { source }) }, "enter")} onTable={(name, field) => go({ table: name, field, view: search.day ? "rows" : "fields", where: [] }, "enter")} />
              : search.view === "days" ? <Calendar sources={sources} colors={colors} device={device} day={search.day} until={search.until} small={small} onUntil={(until) => go({ until }, "replace")} onDay={(day, until) => go({ day, until }, "replace")} onSource={(name) => setOnly(only === name ? undefined : name)}
                onOpen={(name, day) => go({ table: name, view: day ? "rows" : "fields", day: day ?? search.day, where: [] }, "enter")} />
              : <Yard sources={sources} colors={colors} wanted={wanted} lit={lit} that={that} onSource={(name) => setOnly(only === name ? undefined : name)} onOpen={(name, field) => go({ table: name, field, view: search.day && !field ? "rows" : "fields", where: [] }, "enter")} />}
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
const figures = "grid w-fit grid-cols-[auto_auto] gap-x-8 gap-y-4 small:grid-cols-[repeat(4,auto)] small:gap-x-5"

const Chip = ({ children, label, onRemove }: { children: ReactNode; label: string; onRemove: () => void }) => (
  <span className="flex w-fit max-w-full items-center bg-ink pl-2 text-xs leading-6 text-ground"><span className="min-w-0 truncate" title={label}>{children}</span>
    <button type="button" aria-label={`去掉 ${label}`} onClick={onRemove} className="shrink-0 px-2 opacity-60 hover:opacity-100">×</button></span>
)

function Figures({ beside, sources, whole, that, wanted, colors, search, devices, lit, shared, onLit, onShared, onOnly, onLeave, go }: { beside: Source[]; sources: Source[]; whole: Source[]; that?: Map<string, number>; wanted: string; colors: Colors; search: RawView; devices: Map<string, string>; lit?: Kind; shared: boolean; onLit: (kind: Kind | undefined) => void; onShared: (on: boolean) => void; onOnly: (source: string | undefined) => void; onLeave: () => void; go: Go }) {
  const { view, list, day, device, source: only } = search
  // They count what is shown, so a list has as many lines as its number says. With a day picked it is the rows of that day.
  const tables = sources.flatMap((s) => s.tables)
  const rowsIn = (tables: Table[]) => tables.reduce((n, t) => n + (that ? that.get(t.table) ?? 0 : rowsOf(t.parts)), 0)
  const fields = tables.reduce((n, t) => n + ownOf(t).filter((f) => !wanted || t.table.includes(wanted) || f.name.includes(wanted)).length, 0)
  const present = new Set(whole.flatMap((s) => s.tables).flatMap((t) => t.parts.filter((p) => p.rows > 0).map((p) => p.device)))
  const rows = rowsIn(tables)
  const [big, unit] = rows >= 1e8 ? [(rows / 1e8).toFixed(1), "亿行"] : rows >= 1e5 ? [Math.round(rows / 1e4).toLocaleString("en"), "万行"] : rows >= 1e4 ? [(rows / 1e4).toFixed(1), "万行"] : [rows.toLocaleString("en"), "行"]
  const open = (of: ListOf) => () => (list === of ? onLeave() : go({ view: "list", list: of }, list ? undefined : "enter"))
  return (
    <>
      <h1 className="wide text-[58px] leading-[0.8] whitespace-nowrap small:text-[42px]" aria-label={`原始数据，${big}${unit}`}><button type="button" title="每张表的行数" onClick={open("tables")} className="mark -m-1.5 p-1.5 [font:inherit] tracking-[inherit]">{big}<span className="ml-2 font-sans text-[15px] font-semibold tracking-normal [font-stretch:100%]">{unit}</span></button></h1>
      {(day || device) && <div className="flex flex-wrap items-center gap-1.5">
        {day && <Chip label={day} onRemove={() => go({ day: undefined })}>{spelled(day)}</Chip>}
        {device && <Chip label={device} onRemove={() => go({ device: undefined })}>{devices.get(device) ?? device}</Chip>}
        {day && <Link to="/" search={{ view: "day", day }} className="mark resting px-2 text-xs leading-6">查看「一天」</Link>}
      </div>}
      <div className={figures}>
        <Figure label="来源" on={list === "sources"} onClick={open("sources")}><Count n={that ? sources.filter((s) => rowsIn(s.tables) > 0).length : sources.length} /></Figure>
        <Figure label="表" on={list === "tables"} onClick={open("tables")}><Count n={that ? tables.filter((t) => that.get(t.table)).length : tables.length} /></Figure>
        {!that && <>
          <Figure label="字段" on={list === "fields"} onClick={open("fields")}><Count n={fields} /></Figure>
          <Figure label="设备" on={list === "devices"} onClick={open("devices")}><Count n={[...devices.keys()].filter((d) => present.has(d)).length} /></Figure>
        </>}
      </div>
      <Choice label="看法" value={view} options={[{ value: "fields" as RawView["view"], label: "字段" }, { value: "days", label: "每天" }]} onChange={(v) => go({ view: v, until: undefined }, "fresh")} />
      <ul className="max-w-64 text-[13px] small:max-w-none small:columns-2 small:gap-x-6">
        {beside.map((s) => {
          const n = rowsIn(s.tables)
          return (
            <li key={s.name} className="break-inside-avoid"><button type="button" aria-pressed={only === s.name} onClick={() => onOnly(only === s.name ? undefined : s.name)} className={`mark -mx-1.5 flex w-[calc(100%+0.75rem)] items-center gap-2 px-1.5 py-0.5 text-left ${sources.some((o) => o.name === s.name) && (n || !that) ? "" : "opacity-40"}`}>
              <i className="size-2.5 shrink-0 ring-1 ring-edge" style={{ background: paintOf(colors, s.name) }} /><span className="grow truncate">{s.name}</span>
              <span className="wide text-[15px]">{n >= 1e5 ? Math.round(n / 1e4) : n >= 1e4 ? (n / 1e4).toFixed(1) : n.toLocaleString("en")}</span><span className="w-3.5 text-[11px] text-muted">{n >= 1e4 ? "万" : "行"}</span>
            </button></li>
          )
        })}
      </ul>
      {(view === "fields" || list === "fields") && <Legend makeups={sources.flatMap((s) => s.tables).flatMap(makeupsOf).map((m) => m.makeup)} lit={lit} onLit={onLit} />}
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
      <br />Query {about.data.version.replace(/(\+\w{8})\w+/, "$1")}<br />{about.data.store ?? "默认目录"}
    </p>
  )
}

function TablePage({ table, tables, color, search, lit, small, from, onLit, go, onLeave }: { table: Table; tables: Table[]; color: string; search: RawView; lit?: Kind; small: boolean; from: string; onLit: (kind: Kind | undefined) => void; go: Go; onLeave: () => void }) {
  const { where, device, key } = search
  // Cursors have no time, so a day carried over from another table does not apply.
  const time = timeOf(table)
  const view = search.view === "days" && !time ? "fields" : search.view
  const day = time ? search.day : undefined
  const filter = useMemo<Filter>(() => ({ where, day, device }), [where, day, device])
  const listing = view === "fields" || view === "rows" || view === "days"
  const values = useQuery({
    queryKey: ["raw", "values", table.table, filter],
    queryFn: ({ signal }) => readValues(table.table, filter, signal),
    enabled: view === "fields",
  })
  // All the days that meet the other conditions, so another one can be picked while one is.
  const days = useQuery({
    ...daysOf(table, { where, device }),
    enabled: !!time && rowsOf(table.parts) > 0,
    placeholderData: (previous) => previous,
  })
  const byField = useMemo(() => (values.data ? new Map(values.data.map((v) => [v.field, v])) : null), [values.data])
  const devices = [...namesOf(table.parts)]
  // Counting only the chosen device's segments keeps the catalog's numbers in step with the asked ones.
  const scoped = useMemo(() => (device ? { ...table, parts: table.parts.filter((p) => p.device === device) } : table), [table, device])
  const makeups = useMemo(() => makeupsOf(scoped).map((m) => m.makeup), [scoped])
  // Picked over all the tables, it says nothing about one that has none of it.
  const shown = lit && makeups.some((m) => m[lit] > 0) ? lit : undefined
  const filled = scoped.parts.filter((p) => p.rows > 0)
  const months = filled.map((p) => p.month).sort()
  const last = Math.max(...filled.map((p) => p.last ?? 0))
  const noon = () => (day ? Math.min(Date.now(), new Date(`${lastOf(day)}T12:00`).getTime()) : last || Date.now())
  const matched = values.data?.[0]?.rows
  const narrowed = where.length > 0 || !!day
  const inside = view === "fields" // of its columns: one leads to another without going anywhere
  const ways: Ways = {
    tables,
    wheres: where,
    field: (field) => go({ view: "fields", field, key: undefined }, inside ? undefined : "enter"),
    // From an object it leads to the rows of all of them, on all days: what holds on this one can be older.
    where: (condition) => view === "object" ? go({ view: "rows", where: [condition], key: undefined, day: undefined }, "enter") : go({ where: where.includes(condition) ? where.filter((w) => w !== condition) : [...where, condition], field: undefined }),
    span: (day) => go({ day }),
    // Two devices can use the same key, so an object is opened on its own device.
    object: (key, device, day, of = table) => go({ table: of.table, view: "object", key, device, day, where: of === table ? where : [], field: undefined }, "enter"),
    rows: (table, where, device) => go({ table, view: "rows", where, device, day: undefined, key: undefined, field: undefined }, "enter"),
  }
  const pointing = view === "object" ? pointingAt(tables, table) : []
  const name = nameOf(table)
  const title = name.split("_").map((w, i) => <span key={i}>{i > 0 && <>_<wbr /></>}{w}</span>)
  const longest = Math.max(...name.split("_").map((w) => w.length + 1))

  const side = (
    <>
      <div>
        <Back onClick={onLeave}>{from}</Back>
        <button type="button" onClick={() => go({ table: undefined, view: "fields", source: sourceOf(table), where: [], device: undefined, day: undefined, key: undefined, field: undefined }, "fresh")} className="mark mt-2.5 -ml-1.5 flex items-center gap-1.5 px-1.5 py-0.5 font-semibold"><i className="size-2.5 ring-1 ring-edge" style={{ background: color }} />{sourceOf(table)}</button>
        <h1 className="wide mt-1 leading-[0.95]" style={{ fontSize: Math.min(44, 256 / (longest * 0.74)) }}>{view === "object" ? <button type="button" onClick={() => go({ view: "fields", key: undefined, day: undefined, where: [] }, "enter")} className="mark -mx-1.5 px-1.5 text-left [font:inherit] tracking-[inherit]">{title}</button> : title}</h1>
        <p className="mt-3 text-xs leading-relaxed text-muted">{about(table)} {table.limitations}</p>
        {table.key_meaning && <p className="text-xs leading-relaxed wrap-anywhere text-muted">key：{table.key_meaning}</p>}
      </div>
      {view === "object" ? (
        <div className="text-[13px]"><p className="text-xs text-muted">对象</p><p className="wrap-anywhere select-text">{key || "唯一对象"}</p>{device && <button type="button" onClick={() => go({ view: "rows", key: undefined, day: undefined, where: [] }, "enter")} className="mark mt-2 -ml-1.5 px-1.5 text-xs text-muted">{devices.find(([d]) => d === device)?.[1] ?? device}</button>}
          {pointing.length > 0 && <div className="mt-4"><p className="text-xs text-muted">提到它的行</p>{pointing.map((t) => <button key={t.table} type="button" onClick={() => ways.rows(t.table, [`${name}=${key}`], device)} className="mark -ml-1.5 block px-1.5 py-0.5">{nameOf(t)} ›</button>)}</div>}</div>
      ) : <>
        <div className={figures}>
          <Figure label={narrowed && matched !== undefined && view === "fields" ? "符合条件" : "写下"} on={view === "rows"} onClick={filled.length ? () => go({ view: "rows", field: undefined }) : undefined}><span title={count(narrowed && matched !== undefined && view === "fields" ? matched : rowsOf(scoped.parts))}><Rows n={narrowed && matched !== undefined && view === "fields" ? matched : rowsOf(scoped.parts)} /></span></Figure>
          <Figure label="字段" on={view === "fields"} onClick={filled.length ? () => go({ view: "fields", field: undefined }) : undefined}><Count n={ownOf(table).length} /></Figure>
          {days.data && !days.isPlaceholderData && <Figure label="有数据" on={view === "days"} onClick={() => go({ view: "days", field: undefined })}><Count n={Object.keys(days.data).length} unit="天" /></Figure>}
          <Figure label="类型"><span className="cursor-help text-[15px] leading-[30px] font-semibold" {...tapFor(shapes[table.shape].label, undefined, shapes[table.shape].hint)}>{shapes[table.shape].label}</span></Figure>
        </div>
        {filled.length > 0 && <Choice label="看法" value={view} onChange={(v) => go({ view: v, field: undefined, at: v === "moment" ? (search.at ?? noon()) : search.at })}
          options={[{ value: "fields" as RawView["view"], label: "字段" }, ...(time ? [{ value: "days" as const, label: "每天" }] : []), { value: "rows", label: "原始行" }, ...(table.shape === "state" ? [{ value: "moment" as const, label: "某一刻" }] : [])]} />}
        {devices.length > 1 && (
          <ul className="max-w-64 text-[13px]" aria-label="设备">
            {devices.map(([key, name]) => <li key={key}><button type="button" aria-pressed={device === key} onClick={() => go({ device: device === key ? undefined : key })} className={`mark -mx-1.5 flex w-[calc(100%+0.75rem)] items-center gap-2 px-1.5 py-0.5 text-left ${device && device !== key ? "opacity-45" : ""}`}>
              <span className="min-w-0 grow truncate">{name}</span><span className="text-xs text-muted">{count(rowsOf(table.parts.filter((p) => p.device === key)))} 行</span></button></li>)}
          </ul>
        )}
        {listing && filled.length > 0 && <Filters where={where} day={day} table={table} onChange={go} />}
        {view === "fields" && <Legend makeups={makeups} shape={table.shape} lit={shown} onLit={onLit} />}
      </>}
    </>
  )
  const bars = days.error ? <p className="w-fit bg-red-600 px-3 py-2 text-[13px] text-white">读取失败：{days.error.message}</p>
    : days.data && <div inert={days.isPlaceholderData} className={days.isPlaceholderData ? "opacity-30" : ""}>{view === "days" ? <Months days={days.data} selected={day} color={color} small={small} onPick={(d) => go(d === day ? { day: undefined } : { view: "rows", day: d })} /> : <DayBars days={days.data} selected={day} color={color} onPick={ways.span} />}</div>
  return (
    <WaysProvider value={ways}>
      <Frame side={side}>
        {filled.length === 0 ? <p className="mb-8 text-muted">还没有写入过</p> : listing && time && <div className={view === "days" ? "" : "mb-7 h-[88px]"}>{bars}</div>}
        {values.error && view === "fields" && <p className="mb-4 w-fit bg-red-600 px-3 py-2 text-[13px] text-white">读取失败：{values.error.message}</p>}
        {view === "fields" && <FieldList table={scoped} values={byField} filter={filter} color={color} aimed={search.field} lit={shown} months={months.length ? monthsBetween(months[0], months.at(-1)!) : []} />}
        {view === "rows" && <RowList table={table} filter={filter} />}
        {view === "moment" && <Moment table={table} device={device} deviceNames={new Map(devices)} at={search.at ?? noon()} onAt={(at) => go({ at, ...(day && !dayOf(at).startsWith(day) && { day: dayOf(at) }) })} />}
        {view === "object" && <div className="space-y-7"><ObjectLife table={table} device={device} objectKey={key!} day={day} color={color} onDay={ways.span} /><ObjectRows table={table} device={device} objectKey={key!} day={day} /></div>}
      </Frame>
    </WaysProvider>
  )
}

function ObjectRows({ table, device, objectKey, day }: { table: Table; device?: string; objectKey: string; day?: string }) {
  const filter = useMemo<Filter>(() => ({ where: [`key=${objectKey}`], day, device }), [objectKey, day, device])
  return <RowList table={table} filter={filter} ofObject />
}

function Filters({ where, day, table, onChange }: { where: string[]; day?: string; table: Table; onChange: Go }) {
  const texts = table.fields.filter((f) => f.type === "TEXT" && !["op", "unknown", "cleared"].includes(f.name))
  const [field, setField] = useState(() => (texts.find((f) => f.declared) ?? texts[0])?.name ?? "")
  const [text, setText] = useState("")
  return (
    <div className="max-w-64 space-y-1.5">
      {day && <Chip label={day} onRemove={() => onChange({ day: undefined })}>{spelled(day)}</Chip>}
      {where.map((w) => <Chip key={w} label={readable(w, table)} onRemove={() => onChange({ where: where.filter((o) => o !== w) })}>{readable(w, table)}</Chip>)}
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
