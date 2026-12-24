import { readActivity } from "./activity"
import { get } from "./api"
import { addDays, startOfDay } from "./data"
import { readSites, readTracks, within } from "./tracks"
import { readMessages } from "./tracks/agents"
import type { Rec } from "./tracks/track"
import { vrchat } from "./tracks/vrchat"

export const bins = 288 // five minutes each; a day with a clock change stretches them
type State = "" | "some" | "desk" | "unsure" | "vr" | "sleep"
export type Night = { start: number; end: number; stage: string }[]

export type Day = {
  date: string
  start: number
  end: number
  last: number // bins already begun
  states: State[]
  finished: boolean
  active: boolean[] // whether any device was in use, per bin
  used: (Map<string, number> | undefined)[] // milliseconds per app and bin
  fronts: (string | undefined)[] // the app in front longest, also where nothing tells whether anyone was there
  held: boolean[] // whether that was on a phone
  others: Deck[][] // what was in front on other devices in use at the same time
  share: number[] // how much of the bin some device was in use, 0 to 1
  activeMs: number // on any device, counted once when several were
  estimatedMs: number // the part worked out from keys and clicks, in recordings that had no idle detection
  apps: Map<string, number>
  unsureApps: Map<string, number> // in front, but nothing tells whether anyone was there
  sites: Map<string, Map<string, number>> // visits per browser and host
  records: Rec[]
  longest: Map<string, { at: number; ms: number }> // the longest use of each app that began this day
  nights: Night[] // those that ended this day
  asleepMs: number
}

// An app in front, and whether that was on a phone.
export type Deck = { app: string; phone: boolean }
export type Range = { days: Day[]; names: Map<string, string> }

type Sleep = { date: string; stages: Night; asleepMs: number }

// The month keeps the grid and its records. Only the live day also needs individual windows.
export async function readPeriod(from: string, to: string, known?: Map<string, string>, signal?: AbortSignal, detail = false) {
  const now = Date.now()
  const [activity, messages, sites, nights, records] = await Promise.all([
    readActivity(from, to, known, detail, signal),
    readMessages(from, to, signal),
    readSites(from, to, signal),
    get<Sleep[]>("nights", { from, to }, signal),
    readTracks(from, to, signal),
  ])
  const all = [...messages, ...records]
  const stages = nights.flatMap((n) => n.stages)
  const days: Day[] = activity.days.map(({ unsure, ...day }) => {
    const { date, share, used } = day
    const start = startOfDay(date), end = startOfDay(addDays(date, 1))
    const size = (end - start) / bins
    const last = Math.max(0, Math.min(bins, Math.ceil((now - start) / size)))
    const own: Rec[] = []
    for (const record of all) {
      const part = within(record, start, end)
      if (part) own.push(part)
    }
    own.sort((a, b) => a.at - b.at)
    const rooms = own.filter((r) => r.key === vrchat.key)
    const beds = stages.filter((s) => s.end > start && s.start < end)
    const ended = nights.filter((n) => n.date === date)
    const states: State[] = []
    for (let i = 0; i < last; i++) {
      const at = start + (i + 0.5) * size
      const fraction = share[i]
      const asleep = beds.some((s) => s.start <= at && s.end > at)
      const vr = rooms.some((r) => r.at <= at && r.end! > at)
      states.push(fraction < 0.5 && asleep ? "sleep"
        : vr && (fraction < 0.5 || [...(used[i]?.keys() ?? [])].some((app) => vrchat.app!.name.test(app))) ? "vr"
        : fraction > 0.6 ? "desk" : fraction > 0 ? "some" : unsure[i] ? "unsure" : "")
    }
    return {
      ...day, start, end, last, finished: now >= end, states, active: share.map((s) => s > 0),
      sites: sites.get(date) ?? new Map(), records: own, nights: ended.map((n) => n.stages),
      asleepMs: ended.reduce((ms, n) => ms + n.asleepMs, 0),
    }
  })
  return { days, names: activity.names, activity: activity.activity }
}

export type App = { name: string; ms: number; sure: boolean }

// How long each app was in use, the longest first. Where nothing tells that of any: how long it was in front.
export function appsOf(days: Day[]): App[] {
  const list = (of: (d: Day) => Map<string, number>, sure: boolean) => {
    const sums = new Map<string, App>() // two ranges may spell one name differently
    for (const d of days) for (const [name, ms] of of(d)) {
      const app = sums.get(name.toLowerCase())
      if (app) app.ms += ms
      else sums.set(name.toLowerCase(), { name, ms, sure })
    }
    return [...sums.values()].sort((a, b) => b.ms - a.ms)
  }
  const used = list((d) => d.apps, true)
  return used.length ? used : list((d) => d.unsureApps, false)
}

// Device selection in the control room uses the windows already loaded for playback.
type Span = [number, number]
type Front = { a: number; b: number; app: string; remote?: string }
type Use = { active: Span[]; fronts: Front[] }

function inUse(uses: Map<string, Use>) {
  const out = new Map<string, Span[]>()
  const put = (f: Front, a: number, b: number) => {
    if (!out.has(f.app)) out.set(f.app, [])
    out.get(f.app)!.push([a, b])
  }
  for (const use of uses.values()) {
    both(use.fronts.filter((f) => !f.remote), use.active, put)
    for (const [device, fronts] of Map.groupBy(use.fronts.filter((f) => f.remote), (f) => f.remote!))
      both(fronts, without(use.active, uses.get(device)?.active ?? []), put)
  }
  return [...out].flatMap(([app, spans]) => union(spans).map(([a, b]) => ({ app, a, b })))
}

// The same day on some of its devices only.
export function partOf(day: Day, devices: (Use & { device: string })[]): Day {
  const size = (day.end - day.start) / bins
  const cut = (a: number, b: number, put: (bin: number, ms: number) => void) => {
    for (let i = Math.max(0, Math.floor((a - day.start) / size)); i < bins && day.start + i * size < b; i++)
      put(i, Math.min(b, day.start + (i + 1) * size) - Math.max(a, day.start + i * size))
  }
  const here = Array<number>(bins).fill(0), used = Array<Map<string, number> | undefined>(bins).fill(undefined), apps = new Map<string, number>()
  for (const [a, b] of union(devices.flatMap((d) => d.active))) cut(a, b, (i, ms) => (here[i] += ms))
  for (const { app, a, b } of inUse(new Map(devices.map((d) => [d.device, { ...d, fronts: d.fronts.filter((f) => f.app) }])))) cut(a, b, (i, ms) => { add(used[i] ??= new Map(), app, ms); add(apps, app, ms) })
  return {
    ...day, used, apps, activeMs: here.reduce((n, ms) => n + ms, 0), share: here.map((ms) => Math.min(1, ms / size)), active: here.map((ms) => ms > 0),
    states: here.map((ms) => (ms > 0 ? "desk" : "")), fronts: used.map((u) => u && [...u].sort((x, y) => y[1] - x[1])[0]?.[0]),
  }
}

export const add = <K,>(sums: Map<K, number>, key: K, value: number) => void sums.set(key, (sums.get(key) ?? 0) + value)

function union(spans: Span[]) {
  const out: Span[] = []
  for (const [a, b] of spans.sort((x, y) => x[0] - y[0])) {
    const last = out.at(-1)
    if (last && a <= last[1]) last[1] = Math.max(last[1], b)
    else out.push([a, b])
  }
  return out
}

// What is left of the spans outside the holes; both in order and without overlap of their own.
function without(spans: Span[], holes: Span[]) {
  const out: Span[] = []
  let first = 0
  for (const [a, b] of spans) {
    let at = a
    while (first < holes.length && holes[first][1] <= a) first++
    for (let k = first; k < holes.length && holes[k][0] < b; k++) {
      if (holes[k][0] > at) out.push([at, holes[k][0]])
      at = Math.max(at, holes[k][1])
    }
    if (at < b) out.push([at, b])
  }
  return out
}

// Where two lists of spans, each in order and without overlap of its own, coincide.
function both(fronts: Front[], counted: Span[], put: (f: Front, a: number, b: number) => void) {
  let first = 0
  for (const f of fronts) {
    while (first < counted.length && counted[first][1] <= f.a) first++
    for (let k = first; k < counted.length && counted[k][0] < f.b; k++) {
      const [a, b] = [Math.max(counted[k][0], f.a), Math.min(counted[k][1], f.b)]
      if (b > a) put(f, a, b)
    }
  }
}

export function runs<T>(list: readonly T[], from = 0) {
  const out: { value: T; a: number; b: number }[] = []
  list.forEach((value, i) => {
    const last = out.at(-1)
    if (last && last.value === value) last.b = from + i + 1
    else out.push({ value, a: from + i, b: from + i + 1 })
  })
  return out
}

const middle = (values: number[]) => values.sort((a, b) => a - b)[Math.floor(values.length / 2)] as number | undefined

// When a day begins. Who is still there past six and then gone for three hours or more has slept: such a day begins after that.
export function beginOf(d: Day) {
  const first = d.active.indexOf(true)
  return first < 12 && runs(d.active).find((r) => !r.value && r.a > first && r.a < 144 && r.b < bins && r.b - r.a >= 36)?.b || first
}
export const finishOf = (d: Day) => d.active.lastIndexOf(true) + 1

// The usual day, over finished days with a known presence.
export function typical(days: Day[]) {
  const whole = days.filter((d) => d.finished && d.activeMs > 0)
  return { begin: middle(whole.map(beginOf)), finish: middle(whole.map(finishOf)) }
}

// How long one app was among them, however its name is spelled.
export const spentOn = (sums: Map<string, number> | undefined, app: string) => [...(sums ?? [])].reduce((n, [name, ms]) => n + (name.toLowerCase() === app.toLowerCase() ? ms : 0), 0)
