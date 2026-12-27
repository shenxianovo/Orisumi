import { lines, read, zone } from "../api"
import { isDate } from "../data"

// Shapes of `orisumi raw` lines; see Docs/content/docs/query/raw.mdx.
export type Field = {
  name: string; type: string; declared: boolean; unit: string; channel: string; together: string; empty_meaning: string; description: string
}
export type Counts = [filled: number, empty: number, unknown: number, cleared: number]
export type Part = {
  device: string; device_name: string | null; stream: string; segment: string; month: string
  rows: number; first?: number; last?: number; ops: Record<string, number>; fields: Record<string, Counts>
}
export type Shape = "state" | "event" | "shared"
export type Table = {
  table: string; shape: Shape; mode: string; key_meaning: string; description: string; limitations: string
  observation?: "continuous" | "sampled" | "event"; identity_scope?: "device" | "profile" | "account" | "global"
  fields: Field[]; parts: Part[]
}
export type Scalar = string | number | { bytes: number }
export type Values = {
  field: string; rows: number; gone: number; filled: number; empty: number; unknown: number; cleared: number
  distinct?: number; top?: { value: Scalar; count: number; length?: number }[]
  days?: Record<string, number>; percentiles?: number[]; lengths?: number[]; sizes?: number[]; lag_ms?: number[]
  objects?: number; keys?: Record<string, number>
}
export type Row = { cursor: string; ref?: string; device: string; segment: string; row: Record<string, Scalar>; cut?: Record<string, number> }
export type Span = {
  device: string; ref: string; run: number; key: string; field: string; at: number
  value?: Scalar; length?: number; state?: "unknown" | "cleared"
} & (
  | { observation?: "continuous"; from: number; to: number }
  | { observation: "sampled"; requested_at?: number; confirmed_at?: number; confirmed_requested_at?: number; confirmed_run?: number; last_known: boolean; total?: number; truncated?: boolean }
)

// `day` is a date, or a month as its dates begin: "2026-11".
export type Filter = { where: string[]; day?: string; device?: string }
export const isMonth = (text: string) => /^\d{4}-\d\d$/.test(text) && isDate(`${text}-01`)
export const lastOf = (day: string) => (isMonth(day) ? new Date(Date.UTC(Number(day.slice(0, 4)), Number(day.slice(5)), 0)).toISOString().slice(0, 10) : day)

function query(params: Record<string, string | string[] | undefined>) {
  const search = new URLSearchParams()
  for (const [key, value] of Object.entries(params))
    for (const v of Array.isArray(value) ? value : value === undefined ? [] : [value]) search.append(key, v)
  return search
}

const ranged = (f: Filter) => ({ device: f.device, where: f.where, from: f.day && (isMonth(f.day) ? `${f.day}-01` : f.day), to: f.day && lastOf(f.day), "time-zone": zone })

export const readTables = async () => lines<Table>(await read("/api/raw/tables"))
export const readValues = async (table: string, filter: Filter, signal?: AbortSignal, field?: string, limit?: number) =>
  lines<Values>(await read(`/api/raw/values?${query({ table, field, ...ranged(filter), limit: limit?.toString() })}`, signal))

// The column the from and to parameters cut by.
export const timeOf = (table: Table) =>
  ({ _coverage: "start_at", _runs: "started_at", _progress: "" })[table.table.split(".")[1]] ?? "at"

// How many rows each day wrote. Every table is asked for them at once, and the service takes only so many readings at a time.
let free = 4
const waiting: (() => void)[] = []
export async function readDays(table: Table, filter: Filter, signal?: AbortSignal): Promise<Record<string, number>> {
  if (free > 0) free--
  else await new Promise<void>((go) => waiting.push(go))
  try {
    signal?.throwIfAborted()
    return (await readValues(table.table, filter, signal, timeOf(table)))[0]?.days ?? {}
  } finally {
    const next = waiting.shift()
    if (next) next(); else free++
  }
}
// The same days are asked for by the table, by the calendar and by the numbers of one day.
export const daysOf = (table: Table, { where, device }: Filter) => ({
  queryKey: ["raw", "days", table.table, where.length || device ? { where, device } : {}],
  queryFn: ({ signal }: { signal: AbortSignal }) => readDays(table, { where, device }, signal),
})
export const pageSize = 100
export const readRows = async (table: string, filter: Filter, after?: string, signal?: AbortSignal) =>
  lines<Row>(await read(`/api/raw/rows?${query({ table, ...ranged(filter), limit: String(pageSize), after })}`, signal))
export const readState = async (table: string, range: { device?: string; from: string; to?: string; key?: string; limit?: number }, signal?: AbortSignal) =>
  lines<Span>(await read(`/api/raw/state?${query({ table, ...range, limit: range.limit?.toString(), "time-zone": zone })}`, signal))
export const readShown = async (ref: string) => lines<{ row: Record<string, unknown>; raw?: unknown; confirmed?: Record<string, unknown> }>(await read(`/api/show?${query({ ref })}`))[0]

// What one field's rows hold. `silent` is NULL that no list explains: not mentioned in a state row, not recorded in an event.
export type Makeup = { base: number; value: number; empty: number; unknown: number; cleared: number; silent: number }

function makeup(base: number, filled: number, empty: number, unknown: number, cleared: number): Makeup {
  return { base, value: filled - empty, empty, unknown, cleared, silent: Math.max(0, base - filled - unknown - cleared) }
}

// A disappearance row names the object and nothing else, so it says nothing about the declared fields.
export function makeupOf(field: Field, parts: Part[]): Makeup {
  let [base, filled, empty, unknown, cleared] = [0, 0, 0, 0, 0]
  for (const part of parts) {
    const c = part.fields[field.name]
    if (!c) continue
    base += part.rows - (field.declared ? (part.ops.gone ?? 0) : 0)
    filled += c[0]
    empty += c[1]
    unknown += c[2]
    cleared += c[3]
  }
  return makeup(base, filled, empty, unknown, cleared)
}

export const makeupOfValues = (field: Field, v: Values) =>
  makeup(v.rows - (field.declared ? v.gone : 0), v.filled, v.empty, v.unknown, v.cleared)

export const rowsOf = (parts: Part[]) => parts.reduce((s, p) => s + p.rows, 0)

export function byMonth(parts: Part[]) {
  const months = new Map<string, Part[]>()
  for (const part of parts) {
    const list = months.get(part.month)
    if (list) list.push(part)
    else months.set(part.month, [part])
  }
  return months
}

export function monthsBetween(first: string, last: string) {
  const out: string[] = []
  for (let [y, m] = first.split("-").map(Number); ; m === 12 ? (y++, (m = 1)) : m++) {
    const month = `${y}-${String(m).padStart(2, "0")}`
    if (month > last) return out
    out.push(month)
  }
}

export const describe = (field: Field) => field.description

export const shapes: Record<Shape, { label: string; hint: string }> = {
  state: { label: "状态", hint: "首行记初值，后续仅记变更字段" },
  event: { label: "事件", hint: "每次发生记一行" },
  shared: { label: "内置", hint: "各分段内置，记录采集运行本身" },
}

// NULL that no list explains, in the words of each shape.
export const silence = (shape: Shape) => (shape === "state" ? "没提到" : "未记录")

export const count = (n: number) => n.toLocaleString("zh-CN")
export const short = (n: number) => (n >= 1e8 ? `${(n / 1e8).toFixed(1)} 亿` : n >= 1e4 ? `${(n / 1e4).toFixed(n >= 1e5 ? 0 : 1)} 万` : count(n))

export function percent(part: number, whole: number) {
  if (whole === 0 || part === 0) return "0%"
  const p = (part / whole) * 100
  if (p > 99 && part < whole) return p > 99.9 ? ">99.9%" : `${Math.floor(p * 10) / 10}%`
  return p < 0.1 ? "<0.1%" : `${p < 10 ? p.toFixed(1).replace(/\.0$/, "") : Math.round(p)}%`
}

const clock = new Intl.DateTimeFormat("sv-SE", { dateStyle: "short", timeStyle: "medium" })
export function moment(ms: number) {
  return Number.isFinite(ms) && Math.abs(ms) < 8.6e15 ? clock.format(ms) : String(ms)
}
export const dayOf = (ms: number) => moment(ms).slice(0, 10)

export function measure(value: number, unit: string) {
  if (unit === "utc_ms") return moment(value)
  if (unit === "bytes") return value < 1024 ? `${value} B` : value < 1048576 ? `${(value / 1024).toFixed(1)} KB` : `${(value / 1048576).toFixed(1)} MB`
  if (unit === "ms") return value < 1000 ? `${value} ms` : value < 60_000 ? `${(value / 1000).toFixed(1)} 秒` : span(value)
  return Number.isInteger(value) ? (Math.abs(value) >= 1e5 ? value.toLocaleString("zh-CN") : String(value)) : Math.abs(value) < 1 ? String(Number(value.toPrecision(2))) : value.toFixed(1)
}

export function span(ms: number): string {
  if (ms < 0) return `-${span(-ms)}`
  const s = Math.round(ms / 1000)
  if (s < 60) return `${s} 秒`
  if (s < 3600) return `${Math.floor(s / 60)} 分`
  if (s < 86400) return `${Math.floor(s / 3600)} 小时${s % 3600 >= 60 ? ` ${Math.floor((s % 3600) / 60)} 分` : ""}`
  return `${Math.floor(s / 86400)} 天`
}

// Keys share their beginning (profile, session, stream); the end tells them apart.
export const tail = (key: string, room = 28) => (key.length > room ? `…${key.slice(1 - room)}` : key)

export const textOf = (value: Scalar, unit = "") =>
  typeof value === "object" ? measure(value.bytes, "bytes") : typeof value === "number" ? (unit === "utc_ms" ? moment(value) : String(value)) : value

// The rows that hold this value. Long text is not listed whole, so its beginning has to do.
const cut = 400
export const holds = (field: string, value: string | number, length?: number) =>
  typeof value === "string" && (length || value.length > cut) ? `${field}~${value.slice(0, cut).replace(/[\uD800-\uDBFF]$/, "")}` : `${field}=${value}`

// The rows whose own time falls on a day or in a month, and back: which day or month a condition picks.
export const within = (field: string, day: string) => `${field}:${isMonth(day) ? `${day}-01` : day}..${lastOf(day)}`
export function dayIn(where: string[], field: string) {
  for (const w of where.toReversed()) {
    const [, first] = w.match(/:(\d{4}-\d\d-\d\d)\.\./) ?? []
    const day = first && [first, first.slice(0, 7)].find((d) => within(field, d) === w)
    if (day) return day
  }
}

// "title=foo" → what a person reads on the filter chip.
export function readable(where: string, table: Table) {
  const at = where.search(/[=~:]/)
  const [field, op, value] = [where.slice(0, at), where[at], where.slice(at + 1)]
  if (op === ":" && value.includes("..")) {
    const day = dayIn([where], field)
    if (day) return `${field} ${day.replaceAll("-", ".")}`
    const { type, unit = "" } = table.fields.find((f) => f.name === field) ?? {}
    const long = value.startsWith("length:"), [from, to] = value.slice(long ? 7 : 0).split("..")
    const name = !long ? field : `${field} ${type === "BLOB" ? "体积" : "长度"}`
    const say = (end: string) => (unit === "utc_ms" ? end : measure(Number(end), !long ? unit : type === "BLOB" ? "bytes" : ""))
    return !to ? `${name} ≥ ${say(from)}` : !from ? `${name} ≤ ${say(to)}` : `${name} ${say(from)} – ${say(to)}`
  }
  if (op === "~") return `${field} 包含 “${value}”`
  if (op === "=") return value === "" ? `${field} 明确为空` : `${field} = ${table.fields.find((f) => f.name === field)?.unit === "utc_ms" ? moment(Number(value)) : value}`
  return `${field} ${{ value: "有值", null: silence(table.shape), unknown: "读不到", cleared: "明确清空" }[value] ?? value}`
}

export const sourceOf = (table: Table) => table.table.slice(0, table.table.indexOf("."))
export const nameOf = (table: Table) => table.table.slice(table.table.indexOf(".") + 1)
export const ownOf = (table: Table) => table.fields.filter((f) => f.declared || table.shape === "shared")
export const makeupsOf = (table: Table) => ownOf(table).map((field) => ({ field, makeup: makeupOf(field, table.parts) }))

// A field called like a table of objects of its source holds their keys: the `process` of a window is a key of `process`.
// Not where those objects have a field of that name themselves: then both say the same thing of different objects.
export function targetOf(tables: Table[], table: Table, field: string) {
  const to = tables.find((t) => t.shape === "state" && t.table === `${sourceOf(table)}.${field}`)
  return to && !to.fields.some((f) => f.declared && f.name === field) ? to : undefined
}
export const pointingAt = (tables: Table[], table: Table) =>
  tables.filter((t) => rowsOf(t.parts) > 0 && t.fields.some((f) => f.declared && f.name === nameOf(table)) && targetOf(tables, t, nameOf(table)) === table)

// Two machines can share a host name; the end of the device key then tells them apart.
export function namesOf(parts: Part[]): Map<string, string> {
  const names = new Map(parts.filter((p) => p.rows > 0).map((p) => [p.device, (p.device_name ?? p.device).replace(/\.local$/, "")]))
  const all = [...names.values()]
  return new Map([...names].map(([key, name]) => [key, all.filter((n) => n === name).length > 1 ? `${name} …${key.slice(-4)}` : name]))
}

export type Source = { name: string; tables: Table[]; rows: number }

// By how much each has written; the tables every segment has are counted for nobody.
export function sourcesOf(tables: Table[]): Source[] {
  const rows = (t: Table) => rowsOf(t.parts)
  return [...Map.groupBy(tables, sourceOf)].map(([name, list]) => ({
    name, rows: list.filter((t) => t.shape !== "shared").reduce((n, t) => n + rows(t), 0),
    tables: list.sort((a, b) => Number(a.shape === "shared") - Number(b.shape === "shared") || rows(b) - rows(a)),
  })).sort((a, b) => b.rows - a.rows)
}
