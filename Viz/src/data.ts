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

export type Device = { key: string; name: string }

export function devicesOf(rows: OverviewRow[]): Device[] {
  const seen = new Map<string, string>()
  for (const row of rows) seen.set(row.device, row.device_name ?? row.device)
  return [...seen].map(([key, name]) => ({ key, name })).sort((a, b) => a.name.localeCompare(b.name))
}

export type Metric = "active" | "keys" | "prompts" | "visits" | "saved" | "vrchat"

type MetricSpec = {
  label: string
  unit: "ms" | "count"
  // The number for one device-day, or undefined when this device did not observe it that day.
  value: (row: OverviewRow) => number | undefined
  // Desktop numbers exist only where a desktop collector ran; history-backed sources are complete from their first day.
  perDay: boolean
}

const sum = (values: number[]) => values.reduce((a, b) => a + b, 0)

export const metrics: Record<Metric, MetricSpec> = {
  active: { label: "活跃时长", unit: "ms", value: (r) => r.desktop?.active_ms, perDay: true },
  keys: { label: "按键", unit: "count", value: (r) => r.desktop?.key_presses, perDay: true },
  prompts: {
    label: "对助手的提示",
    unit: "count",
    value: (r) => (r.agents ? sum(Object.values(r.agents).map((a) => a.prompts)) : 0),
    perDay: false,
  },
  visits: { label: "网页访问", unit: "count", value: (r) => r.browser?.visits ?? 0, perDay: false },
  saved: {
    label: "下载和书签",
    unit: "count",
    value: (r) => (r.browser ? r.browser.downloads + r.browser.bookmarks_added : 0),
    perDay: false,
  },
  vrchat: { label: "VRChat", unit: "ms", value: (r) => r.vrchat?.game_ms ?? 0, perDay: false },
}

// unobserved: nothing recorded this metric yet (or the desktop collector did not run);
// clue: unobserved, but the day has other records; zero / value: observed.
export type Cell = { date: string; state: "unobserved" | "clue" | "observed"; value: number }

export function cells(rows: OverviewRow[], metric: Metric, devices: Set<string>, dates: string[]): Map<string, Cell> {
  const spec = metrics[metric]
  const byDate = new Map<string, OverviewRow[]>()
  for (const row of rows) {
    if (!devices.has(row.device)) continue
    const list = byDate.get(row.date)
    if (list) list.push(row)
    else byDate.set(row.date, [row])
  }
  let start: string | undefined
  for (const [date, list] of byDate)
    if (list.some((r) => (spec.value(r) ?? 0) > 0) && (start === undefined || date < start)) start = date
  const result = new Map<string, Cell>()
  for (const date of dates) {
    const list = byDate.get(date) ?? []
    const values = list.map(spec.value).filter((v): v is number => v !== undefined)
    const observed = spec.perDay ? values.length > 0 : start !== undefined && date >= start
    result.set(date, observed
      ? { date, state: "observed", value: sum(values) }
      : { date, state: list.length > 0 ? "clue" : "unobserved", value: 0 })
  }
  return result
}

export type Source = "desktop" | "visits" | "saved" | "agents" | "vrchat"

export const sources: { key: Source; label: string; has: (r: OverviewRow) => boolean }[] = [
  { key: "desktop", label: "桌面", has: (r) => !!r.desktop },
  { key: "visits", label: "访问", has: (r) => (r.browser?.visits ?? 0) > 0 },
  { key: "saved", label: "下载书签", has: (r) => !!r.browser && r.browser.downloads + r.browser.bookmarks_added > 0 },
  { key: "agents", label: "助手", has: (r) => !!r.agents },
  { key: "vrchat", label: "VRChat", has: (r) => !!r.vrchat },
]

export function formatValue(value: number, unit: "ms" | "count") {
  if (unit === "count") return value.toLocaleString("zh-CN")
  const minutes = Math.round(value / 60_000)
  if (minutes < 60) return `${minutes} 分`
  return `${Math.floor(minutes / 60)} 时 ${minutes % 60} 分`
}

export function hours(ms: number) {
  return `${(ms / 3_600_000).toFixed(1)} h`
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

export function today() {
  const now = new Date()
  return new Date(now.getTime() - now.getTimezoneOffset() * 60_000).toISOString().slice(0, 10)
}
