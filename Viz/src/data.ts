// Dates, names and numbers as every page writes them.

// A day runs from six to six, so a late evening and the sleep after it stay together.
const dayHour = 6
export const startOfDay = (date: string) => new Date(`${date}T0${dayHour}:00`).getTime()
export function dayOf(ms: number) {
  const d = new Date(ms)
  d.setHours(d.getHours() - dayHour) // by the clock, not by elapsed time: the two differ when clocks change
  return localDate(d)
}
export const thisDay = () => dayOf(Date.now())

export type Device = { key: string; name: string; short: string }

export type Inventory = {
  first: string | null
  devices: { key: string; name: string | null; phone: boolean; first: string | null; last: string | null }[]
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
  const { first, last } = device
  if (!first || !last) return device.key.slice(-4)
  const year = today().slice(0, 4)
  const [a, b] = [first, last].map((t) => ({ y: t.slice(0, 4), m: Number(t.slice(5, 7)) }))
  if (a.y !== b.y) return `${a.y.slice(2)}年${a.m}月–${b.y.slice(2)}年${b.m}月`
  const span = a.m === b.m ? `${a.m}月` : `${a.m}–${b.m}月`
  return a.y === year ? span : `${a.y.slice(2)}年${span}`
}

export function devicesOf(inventory: Inventory): Map<string, Device> {
  // A phone does not say what it is called.
  const names = inventory.devices.map((d) => d.name ?? (d.phone ? "手机" : d.key))
  const short = shortNames(names)
  return new Map(inventory.devices.map((d, i) => [d.key, {
    key: d.key, name: names[i],
    short: short.filter((n) => n === short[i]).length > 1 ? `${short[i]} ${months(d)}` : short[i],
  }]))
}

const agents: Record<string, string> = { claude: "Claude", codex: "Codex", chatgpt: "ChatGPT", antigravity: "Antigravity" }
export const agent = (key: string) => agents[key] ?? key

const clocks = new Intl.DateTimeFormat("zh-CN", { hour: "2-digit", minute: "2-digit", hourCycle: "h23" })
export const clock = (ms: number) => clocks.format(ms)

// The clock a five-minute bin stands for on an ordinary day.
export const atBin = (bin: number) => `${String(Math.floor(bin / 12 + dayHour) % 24).padStart(2, "0")}:${String(Math.floor(bin % 12) * 5).padStart(2, "0")}`

// One duration format for the whole page: "5 小时 6 分", "54 分", "<1 分".
export function duration(ms: number) {
  const minutes = Math.floor(ms / 60_000)
  if (minutes < 1) return ms > 0 ? "<1 分" : "0 分"
  if (minutes < 60) return `${minutes} 分`
  const m = minutes % 60
  return `${Math.floor(minutes / 60)} 小时${m ? ` ${m} 分` : ""}`
}

// Where durations are compared: "3.2" hours, from a hundred on without the decimal.
export function hours(ms: number) {
  const tenths = Math.round(ms / 360_000)
  return tenths < 1000 ? (tenths / 10).toFixed(1) : Math.round(tenths / 10).toLocaleString("en")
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

export const monthDay = (date: string) => `${Number(date.slice(5, 7))}.${date.slice(8)}`
const weekday = (date: string) => (new Date(`${date}T00:00:00Z`).getUTCDay() + 6) % 7 // Monday = 0
export const weekdayName = (date: string) => `周${"一二三四五六日"[weekday(date)]}`

const localDate = (d: Date) => new Date(d.getTime() - d.getTimezoneOffset() * 60_000).toISOString().slice(0, 10)
export const today = () => localDate(new Date())

// A real calendar date: Date.parse rolls "2026-02-30" over to March 2.
export function isDate(value: string) {
  const time = Date.parse(`${value}T00:00:00Z`)
  return /^\d{4}-\d{2}-\d{2}$/.test(value) && !Number.isNaN(time) && new Date(time).toISOString().startsWith(value)
}
