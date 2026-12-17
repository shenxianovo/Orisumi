// Shapes of `orisumi overview --from --to` lines; see Docs/content/docs/query/overview.mdx.
export type IdleWhile = { audio_playing: number; agent_running: number; in_vr: number }

export type OverviewRow = {
  date: string
  device: string
  device_name: string | null
  desktop?: {
    observed_ms: number
    active_ms: number
    remote_ms: number
    unknown_ms: number
    idle_ms: number
    idle_while: IdleWhile
    key_presses: number
    mouse_presses: number
    app_switches: number
    apps: { app: string | null; app_id: string | null; active_ms: number }[]
  }
  browser?: { visits: number; downloads: number; bookmarks_added: number; bookmarks_used: number }
  agents?: Record<string, { sessions: number; prompts: number }>
  vrchat?: { launches: number; game_ms: number; rooms: number; room_ms: number; worlds: number; players: number }
}

// Without input capture nobody can tell whether the person was there or typing: the zeros are unknown, not zero.
// Seconds before the first reading after a start do not make a day unknown.
type Desktop = NonNullable<OverviewRow["desktop"]>
export const told = (d: Desktop) => d.active_ms + d.remote_ms + d.idle_ms > 0 || d.unknown_ms < 60_000
export const typed = (d: Desktop) => d.key_presses + d.mouse_presses > 0 || told(d)

export type Device = { key: string; name: string; short: string; thisHost: boolean }

// `overview` without a range: per device, source and table, the earliest and latest value of each time field.
export type Inventory = {
  devices: {
    device: string
    device_name: string | null
    this_host: boolean
    sources: { source: string; kinds: { kind: string; times: { field: string; min: string; max: string }[] }[] }[]
  }[]
}

// Host names repeat each other (shenxianovo-mac-mini.local next to SHENXIANOVO): drop ".local" and a shared prefix.
function shortNames(names: string[]) {
  const bare = names.map((n) => n.replace(/\.local$/i, ""))
  return bare.map((n) => {
    const prefix = bare.find((o) => o !== n && n.toLowerCase().startsWith(`${o.toLowerCase()}-`))
    return prefix ? n.slice(prefix.length + 1) : n
  })
}

// Two machines can share a host name; the months each was observed tell a person which is which.
// Short enough for the narrow labels: the year appears only when it is not this one.
function months(device: Inventory["devices"][number]) {
  const at = device.sources.flatMap((s) => s.kinds.flatMap((k) => k.times.filter((t) => t.field === "at")))
  const [first, last] = [at.map((t) => t.min).sort()[0], at.map((t) => t.max).sort().at(-1)]
  if (!first || !last) return device.device.slice(-4)
  const year = today().slice(0, 4)
  const [a, b] = [first, last].map((t) => ({ y: t.slice(0, 4), m: Number(t.slice(5, 7)) }))
  if (a.y !== b.y) return `${a.y.slice(2)}年${a.m}月–${b.y.slice(2)}年${b.m}月`
  const span = a.m === b.m ? `${a.m}月` : `${a.m}–${b.m}月`
  return a.y === year ? span : `${a.y.slice(2)}年${span}`
}

export function devicesOf(inventory: Inventory): Device[] {
  const list = inventory.devices.map((d) => ({ key: d.device, name: d.device_name ?? d.device, thisHost: d.this_host }))
  const short = shortNames(list.map((d) => d.name))
  return list
    .map((d, i) => ({ ...d, short: short.filter((n) => n === short[i]).length > 1 ? `${short[i]} ${months(inventory.devices[i])}` : short[i] }))
    .sort((a, b) => Number(b.thisHost) - Number(a.thisHost) || a.short.localeCompare(b.short))
}

export type Metric = "active" | "keys" | "prompts" | "visits" | "saved" | "vrchat"

type MetricSpec = {
  label: string
  unit: "ms" | "count"
  // The number for one device-day, or undefined when this device did not observe it that day.
  value: (row: OverviewRow) => number | undefined
  // The device recorded this metric's day, but cannot tell the number (no input capture).
  unsure?: (row: OverviewRow) => boolean
  // Desktop numbers exist only where a desktop collector ran (per day). History-backed sources are complete
  // from the first record of these tables, read from the inventory.
  since?: { source: (s: string) => boolean; kinds: string[] }
}

const sum = (values: number[]) => values.reduce((a, b) => a + b, 0)
const agentSources = (s: string) => s === "claude" || s === "codex" || s === "antigravity"

export const metrics: Record<Metric, MetricSpec> = {
  active: { label: "活跃时长", unit: "ms", value: (r) => (r.desktop && told(r.desktop) ? r.desktop.active_ms : undefined), unsure: (r) => !!r.desktop && !told(r.desktop) },
  keys: { label: "按键", unit: "count", value: (r) => (r.desktop && typed(r.desktop) ? r.desktop.key_presses : undefined), unsure: (r) => !!r.desktop && !typed(r.desktop) },
  prompts: {
    label: "对助手说",
    unit: "count",
    value: (r) => (r.agents ? sum(Object.values(r.agents).map((a) => a.prompts)) : 0),
    since: { source: agentSources, kinds: ["event", "item", "step"] },
  },
  visits: { label: "网页访问", unit: "count", value: (r) => r.browser?.visits ?? 0, since: { source: (s) => s === "browser", kinds: ["visit"] } },
  saved: {
    label: "下载和书签",
    unit: "count",
    value: (r) => (r.browser ? r.browser.downloads + r.browser.bookmarks_added : 0),
    since: { source: (s) => s === "browser", kinds: ["download", "bookmark"] },
  },
  vrchat: { label: "VRChat", unit: "ms", value: (r) => r.vrchat?.game_ms ?? 0, since: { source: (s) => s === "vrchat", kinds: ["launch"] } },
}

// The first local date any selected device has a business time in the metric's tables.
export function startOf(inventory: Inventory, metric: Metric, devices: Set<string>): string | undefined {
  const since = metrics[metric].since
  if (!since) return undefined
  const dates = inventory.devices.filter((d) => devices.has(d.device)).flatMap((d) =>
    d.sources.filter((s) => since.source(s.source)).flatMap((s) =>
      s.kinds.filter((k) => since.kinds.includes(k.kind)).flatMap((k) =>
        k.times.filter((t) => t.field !== "at" || k.times.length === 1).map((t) => t.min.slice(0, 10)))))
  return dates.filter((d) => d >= "2000").sort()[0]
}

// unobserved: nothing recorded this metric yet (or the desktop collector did not run);
// clue: unobserved, but the day has other records; unsure: recorded, but the number cannot be told;
// zero / value: observed.
export type Cell = { date: string; state: "unobserved" | "clue" | "unsure" | "observed"; value: number }

export function cells(rows: OverviewRow[], metric: Metric, devices: Set<string>, dates: string[], start: string | undefined): Map<string, Cell> {
  const spec = metrics[metric]
  const byDate = new Map<string, OverviewRow[]>()
  for (const row of rows) {
    if (!devices.has(row.device)) continue
    const list = byDate.get(row.date)
    if (list) list.push(row)
    else byDate.set(row.date, [row])
  }
  const result = new Map<string, Cell>()
  for (const date of dates) {
    const list = byDate.get(date) ?? []
    const values = list.map(spec.value).filter((v): v is number => v !== undefined)
    const observed = spec.since ? start !== undefined && date >= start : values.length > 0
    result.set(date, observed
      ? { date, state: "observed", value: sum(values) }
      : { date, state: spec.unsure && list.some(spec.unsure) ? "unsure" : list.length > 0 ? "clue" : "unobserved", value: 0 })
  }
  return result
}

export type Source = "desktop" | "visits" | "saved" | "agents" | "vrchat"

export const sources: { key: Source; label: string; metric: Metric; has: (r: OverviewRow) => boolean }[] = [
  { key: "desktop", label: "桌面", metric: "active", has: (r) => !!r.desktop },
  { key: "visits", label: "网页访问", metric: "visits", has: (r) => (r.browser?.visits ?? 0) > 0 },
  { key: "saved", label: "下载书签", metric: "saved", has: (r) => !!r.browser && r.browser.downloads + r.browser.bookmarks_added > 0 },
  { key: "agents", label: "助手", metric: "prompts", has: (r) => !!r.agents },
  { key: "vrchat", label: "VRChat", metric: "vrchat", has: (r) => !!r.vrchat },
]

// What a day held, for a cell whose metric was not collected yet.
export function held(rows: OverviewRow[], date: string, devices: Set<string>) {
  const list = rows.filter((r) => r.date === date && devices.has(r.device))
  const parts: string[] = []
  const total = (f: (r: OverviewRow) => number) => sum(list.map(f))
  const desktops = list.flatMap((r) => r.desktop ?? [])
  if (desktops.some(told)) parts.push(`活跃 ${duration(sum(desktops.map((d) => d.active_ms)))}`)
  else if (desktops.length) parts.push(`桌面 ${duration(sum(desktops.map((d) => d.unknown_ms)))}，无法判断是否活跃`)
  if (total((r) => r.browser?.visits ?? 0)) parts.push(`网页访问 ${total((r) => r.browser?.visits ?? 0)} 次`)
  if (total((r) => r.browser?.downloads ?? 0)) parts.push(`下载 ${total((r) => r.browser?.downloads ?? 0)}`)
  if (total((r) => r.browser?.bookmarks_added ?? 0)) parts.push(`新增书签 ${total((r) => r.browser?.bookmarks_added ?? 0)}`)
  if (total(promptsOf)) parts.push(`对助手说 ${total(promptsOf)} 句`)
  if (list.some((r) => r.vrchat)) parts.push(`VRChat ${duration(total((r) => r.vrchat?.game_ms ?? 0))}`)
  return parts.join("，")
}

export function promptsOf(r: OverviewRow) {
  return r.agents ? sum(Object.values(r.agents).map((a) => a.prompts)) : 0
}

export function formatValue(value: number, unit: "ms" | "count") {
  return unit === "count" ? value.toLocaleString("zh-CN") : duration(value)
}

// One duration format for the whole page: "5 小时 6 分", "54 分", "<1 分".
export function duration(ms: number) {
  const minutes = Math.floor(ms / 60_000)
  if (minutes < 1) return ms > 0 ? "<1 分" : "0 分"
  if (minutes < 60) return `${minutes} 分`
  const m = minutes % 60
  return `${Math.floor(minutes / 60)} 小时${m ? ` ${m} 分` : ""}`
}

const assistantNames: Record<string, string> = { claude: "Claude", codex: "Codex", antigravity: "Antigravity" }
export const assistant = (key: string) => assistantNames[key] ?? key

export function hours(ms: number) {
  return `${(ms / 3_600_000).toFixed(1)} 小时`
}

// Local calendar dates as YYYY-MM-DD without time zone arithmetic.
export function addDays(date: string, days: number) {
  const d = new Date(`${date}T00:00:00Z`)
  d.setUTCDate(d.getUTCDate() + days)
  return d.toISOString().slice(0, 10)
}

export function dateRange(from: string, to: string) {
  const out: string[] = []
  for (let d = from; d <= to; d = addDays(d, 1)) out.push(d)
  return out
}

export function weekday(date: string) {
  return (new Date(`${date}T00:00:00Z`).getUTCDay() + 6) % 7 // Monday = 0
}

export function weekdayName(date: string) {
  return `周${"一二三四五六日"[weekday(date)]}`
}

export function today() {
  const now = new Date()
  return new Date(now.getTime() - now.getTimezoneOffset() * 60_000).toISOString().slice(0, 10)
}

// A real calendar date: Date.parse rolls "2026-02-30" over to March 2.
export function isDate(value: string) {
  const time = Date.parse(`${value}T00:00:00Z`)
  return /^\d{4}-\d{2}-\d{2}$/.test(value) && !Number.isNaN(time) && new Date(time).toISOString().startsWith(value)
}
