// A range of days out of `orisumi events` and `said`: for each day what state its five-minute bins were in, which app
// was in front, and the records. Only a single day keeps the windows for playback.
import { consume, each, lines, read, zone, type EventStream } from "./api"
import { addDays, appName, dateRange, dayOf, hostOf, startOfDay } from "./data"
import { asked, gather, within } from "./tracks"
import type { Visit } from "./tracks/browser"
import { saidOf, type SaidLine } from "./tracks/projects"
import type { EventLine, Rec } from "./tracks/track"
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

const span = (from: string, to: string) =>
  ({ from: new Date(startOfDay(from)).toISOString(), to: new Date(startOfDay(addDays(to, 1))).toISOString(), "time-zone": zone })

export const eventsUrl = (from: string, to: string, kinds: string[], sources: string[] = []) => {
  const query = new URLSearchParams(span(from, to))
  for (const kind of kinds) query.append("kind", kind)
  for (const source of sources) query.append("source", source)
  return `/api/events?${query}`
}

const readSaid = async (from: string, to: string, signal?: AbortSignal) =>
  lines<SaidLine>(await read(`/api/said?${new URLSearchParams(span(from, to))}`, signal)).map(saidOf)

const asleep = (night: Night) => total(union(night.filter((n) => n.stage !== "awake").map((n): Span => [n.start, n.end])))
// A short sleep comes without stages.
export type Sleep = EventLine<{ stages?: { at: string; end: string; stage: string }[] }>
export const nightOf = (l: Sleep): Night => l.data?.stages?.length
  ? l.data.stages.map((s) => ({ start: Date.parse(s.at), end: Date.parse(s.end), stage: s.stage }))
  : [{ start: Date.parse(l.at), end: Date.parse(l.end ?? l.at), stage: "asleep" }]

// Getting up for a while does not end a night.
function nightsOf(sleeps: Night[]) {
  const out: Night[] = []
  for (const sleep of sleeps.toSorted((a, b) => a[0].start - b[0].start)) {
    const last = out.at(-1)
    if (last && sleep[0].start - last.at(-1)!.end < 3 * 3_600_000) last.push(...sleep)
    else out.push([...sleep])
  }
  return out
}

type Span = [number, number]
type Front = { a: number; b: number; app: string; remote?: string }
type Use = { phone: boolean; active: Span[]; estimated: Span[]; unknown: Span[]; fronts: Front[] }

// Which app was in front on a device, and whether anyone was using it.
type Attention = EventLine<{ app?: string | null; app_id?: string | null; title?: string | null; remote?: { device: string } }> & { kind: "attention" }
type Presence = EventLine<{ state?: string; estimated?: boolean }> & { kind: "presence" }
type VisitLine = EventLine<Visit> & { kind: "visit" }
export const isPhone = (l: EventLine) => l.source === "android"
export const appKey = (l: Attention) => (l.data?.app_id ?? l.data?.app ?? "").toLowerCase()

// Presence and attention of every device. An app is known by its ID here: its name follows the version and the system
// language ("msedge", then "Microsoft Edge"). `called` gives the latest name, in one spelling for all apps of that name.
// A single day takes the names of the range around it, or it would call and color an app differently.
function collect() {
  const uses = new Map<string, Use>()
  const latest = new Map<string, string>()
  const at = (l: EventLine): [Use, Span] => {
    let use = uses.get(l.device)
    if (!use) uses.set(l.device, (use = { phone: isPhone(l), active: [], estimated: [], unknown: [], fronts: [] }))
    return [use, [Date.parse(l.at), Date.parse(l.end ?? l.at)]]
  }
  const attend = (l: Attention) => {
    const [use, [a, b]] = at(l)
    if (!l.data?.app && !l.data?.app_id) return
    if (l.data.app || !latest.has(appKey(l))) latest.set(appKey(l), appName(l.data.app, l.data.app_id))
    use.fronts.push({ a, b, app: appKey(l), remote: l.data.remote?.device })
  }
  const attest = (l: Presence) => {
    const [use, [a, b]] = at(l)
    if (l.data?.state === "active") {
      use.active.push([a, b])
      if (l.data.estimated) use.estimated.push([a, b])
    } else if (l.data?.state === "unknown") use.unknown.push([a, b])
  }
  return { uses, attend, attest, latest }
}

// Spans by app; what several devices had in front at once counts once.
function byApp(called: (app: string) => string) {
  const out = new Map<string, Span[]>()
  const put = (f: Front, a: number, b: number) => {
    const spans = out.get(called(f.app))
    if (spans) spans.push([a, b])
    else out.set(called(f.app), [[a, b]])
  }
  return { put, spans: () => [...out].flatMap(([app, spans]) => union(spans).map(([a, b]) => ({ app, a, b }))) }
}

// When each app was in use on any device. Time spent controlling another one counts there, while that one is active too.
function inUse(uses: Map<string, Pick<Use, "active" | "fronts">>, called: (app: string) => string) {
  const { put, spans } = byApp(called)
  for (const use of uses.values()) {
    // A window stays in front while the person is away, so only its part inside an active span counts.
    both(use.fronts.filter((f) => !f.remote), use.active, put)
    for (const [device, fronts] of Map.groupBy(use.fronts.filter((f) => f.remote), (f) => f.remote!))
      both(fronts, without(use.active, uses.get(device)?.active ?? []), put)
  }
  return spans()
}

// Today's windows and presence also drive the control room. Never retain a month's individual windows.
export type Activity = { attention: Attention[]; presence: Presence[] }
export async function readActivity(date: string, signal?: AbortSignal, visit?: (line: VisitLine) => void): Promise<Activity> {
  const activity: Activity = { attention: [], presence: [] }
  const kinds = visit ? ["attention", "presence", "visit"] : ["attention", "presence"]
  await each<Attention | Presence | VisitLine>(eventsUrl(date, date, kinds), (l) => {
    if (l.kind === "attention") activity.attention.push(l)
    else if (l.kind === "presence") activity.presence.push(l)
    else visit?.(l)
  }, signal)
  return activity
}

export async function readPeriod(from: string, to: string, signal?: AbortSignal, stream?: Promise<EventStream>) {
  const now = Date.now()
  const { uses, attend, attest, latest } = collect()
  const sites = new Map<string, Day["sites"]>()
  const sleeps: Night[] = []
  const { take, records } = gather()
  const visit = (l: VisitLine) => {
    const { url, browser } = l.data ?? {}
    const host = url && hostOf(url)
    if (!host || !browser) return
    const date = dayOf(Date.parse(l.at))
    if (!sites.has(date)) sites.set(date, new Map())
    const day = sites.get(date)!
    if (!day.has(browser)) day.set(browser, new Map())
    add(day.get(browser)!, host, 1)
  }
  const windows = async () => {
    if (!stream) return readActivity(from, signal, visit)
    await consume<Attention | Presence>(await stream, (l) => {
      if (l.kind === "attention") attend(l)
      else attest(l)
    })
  }
  const [said, activity] = await Promise.all([
    readSaid(from, to, signal),
    windows(),
    !stream ? undefined : each(eventsUrl(from, to, ["visit"]), visit, signal, "timeline"),
    // The first night began the day before, and the last may go on into the day after, which it then belongs to.
    each<Sleep>(eventsUrl(addDays(from, -1), addDays(to, 1), ["sleep"]), (l) => sleeps.push(nightOf(l)), signal),
    // A day later as well, for what began on the last one and was still going on at six.
    each(eventsUrl(from, addDays(to, 1), asked.kinds, asked.sources), take, signal),
  ])
  activity?.presence.forEach(attest)
  activity?.attention.forEach(attend)
  return { from, to, now, uses, latest, sites, sleeps, all: [...said, ...records()], activity }
}

// A later spelling may combine two apps. Recompute the bins from their spans without reading the day again.
export function rangeOf(input: Awaited<ReturnType<typeof readPeriod>>, known?: Map<string, string>): Range {
  const { from, to, now, uses, latest, sites, sleeps, all } = input
  const spelling = new Map<string, string>()
  const called = (app: string) => {
    const name = known?.get(app) ?? latest.get(app) ?? app
    if (!spelling.has(name.toLowerCase())) spelling.set(name.toLowerCase(), name)
    return spelling.get(name.toLowerCase())!
  }
  const dates = dateRange(from, to)
  const starts = [...dates, addDays(to, 1)].map(startOfDay)
  const days: Day[] = dates.map((date, i) => {
    const [start, end] = [starts[i], starts[i + 1]]
    const finished = now >= end
    return {
      date, start, end, finished, last: Math.max(0, Math.min(bins, Math.ceil(((now - start) / (end - start)) * bins))),
      states: [], active: Array(bins).fill(false), used: Array(bins).fill(undefined), fronts: Array(bins).fill(undefined), held: Array(bins).fill(false), others: Array(bins).fill([]), share: Array(bins).fill(0), activeMs: 0, estimatedMs: 0,
      apps: new Map(), unsureApps: new Map(), sites: sites.get(date) ?? new Map(), records: [], longest: new Map(), nights: [], asleepMs: 0,
    }
  })
  const index = new Map(dates.map((d, i) => [d, i]))
  const dayAt = (ms: number): Day | undefined => days[index.get(dayOf(ms)) ?? -1]


  for (const r of all) for (const d of r.end === undefined ? [dayAt(r.at)] : days) {
    const own = d && within(r, d.start, d.end)
    if (own) d.records.push(own)
  }
  const rooms = all.flatMap((r): Span[] => (r.key === vrchat.key ? [[r.at, r.end!]] : []))

  // Cuts [a, b) at the bins.
  const cut = (a: number, b: number, put: (day: Day, bin: number, ms: number, from: number) => void) => {
    let d = index.get(dayOf(Math.max(a, starts[0]))) ?? days.length
    for (let at = Math.max(a, starts[0]); d < days.length && at < b; d++) {
      const { start, end } = days[d]
      const size = (end - start) / bins
      for (let i = Math.floor((at - start) / size); i < bins && at < b; i++) {
        const stop = Math.min(b, start + (i + 1) * size)
        if (stop > at) put(days[d], i, stop - at, at)
        at = Math.max(at, stop)
      }
    }
  }
  const devices = [...uses.values()]
  const busy = new Map(days.map((d) => [d, new Float64Array(bins)]))
  const unsure = new Map(days.map((d) => [d, new Float64Array(bins)]))
  const ahead = new Map(days.map((d) => [d, Array<Map<string, number> | undefined>(bins).fill(undefined)])) // apps in front meanwhile
  const seated = new Map(days.map((d) => [d, new Uint8Array(bins)])) // whether a computer was in use
  for (const [a, b] of union(devices.flatMap((u) => u.active))) cut(a, b, (d, i, ms) => (busy.get(d)![i] += ms))
  for (const u of devices) if (!u.phone) for (const [a, b] of u.active) cut(a, b, (d, i) => (seated.get(d)![i] = 1))
  // Time another device observed is not an estimate.
  const observed = union(devices.flatMap((u) => without(union([...u.active]), union([...u.estimated]))))
  for (const [a, b] of without(union(devices.flatMap((u) => u.estimated)), observed)) cut(a, b, (d, _, ms) => (d.estimatedMs += ms))
  for (const [a, b] of union(devices.flatMap((u) => u.unknown))) cut(a, b, (d, i, ms) => (unsure.get(d)![i] += ms))
  // Away from an app for less than five minutes is still the same use of it.
  let stay: { app: string; at: number; end: number; ms: number } | undefined
  const keep = () => { const longest = stay && dayAt(stay.at)?.longest; if (longest && stay!.ms > (longest.get(stay!.app)?.ms ?? 0)) longest.set(stay!.app, stay!) }
  for (const { app, a, b } of inUse(uses, called)) {
    cut(a, b, (d, i, ms) => {
      add(d.used[i] ??= new Map(), app, ms)
      add(d.apps, app, ms)
    })
    if (stay?.app === app && a - stay.end < 300_000) { stay.end = b; stay.ms += b - a } else { keep(); stay = { app, at: a, end: b, ms: b - a } }
  }
  keep()
  // Per device, to tell when several were in use at once. A window that shows another computer is that one's work.
  const apart = devices.map((u) => {
    const seen = new Map<Day, (Front[] | undefined)[]>()
    both(u.fronts.filter((f) => !f.remote), u.active, (f, a, b) => cut(a, b, (d, i, ms, from) => {
      const list = seen.get(d) ?? Array<Front[] | undefined>(bins).fill(undefined)
      seen.set(d, list)
      ;(list[i] ??= []).push({ a: from, b: from + ms, app: called(f.app) })
    }))
    return { phone: u.phone, seen }
  })
  const vague = byApp(called)
  for (const u of devices) both(u.fronts, u.unknown, vague.put)
  for (const { app, a, b } of vague.spans()) cut(a, b, (d, i, ms) => {
    add(ahead.get(d)![i] ??= new Map(), app, ms)
    add(d.unsureApps, app, ms)
  })

  const nights = nightsOf(sleeps)
  for (const night of nights) dayAt(Math.max(...night.map((n) => n.end)))?.nights.push(night)
  for (const day of days) {
    const size = (day.end - day.start) / bins
    const around = (spans: Span[]) => spans.filter(([a, b]) => b > day.start && a < day.end)
    const [beds, worlds] = [around(nights.flat().map((n) => [n.start, n.end])), around(rooms)]
    const during = (spans: Span[], ms: number) => spans.some(([a, b]) => a <= ms && b > ms)
    const [here, maybe] = [busy.get(day)!, unsure.get(day)!]
    for (let i = 0; i < day.last; i++) {
      const at = day.start + (i + 0.5) * size
      const share = here[i] / size
      const used = [...(day.used[i] ?? (share ? [] : ahead.get(day)![i] ?? []))].sort((a, b) => b[1] - a[1])
      day.activeMs += here[i]
      day.share[i] = Math.min(1, share)
      day.active[i] = share > 0
      const [ground, ...others] = decksOf(apart.flatMap(({ phone, seen }) => { const list = seen.get(day)?.[i]; return list ? [{ phone, list }] : [] }), used[0]?.[0], size * 0.2)
      day.fronts[i] = ground?.app || used[0]?.[0]
      day.held[i] = ground ? ground.phone : share > 0 && !seated.get(day)![i]
      day.others[i] = others
      day.states.push(share < 0.5 && during(beds, at) ? "sleep"
        : during(worlds, at) && (share < 0.5 || used.some(([app]) => vrchat.app!.name.test(app))) ? "vr"
        : share > 0.6 ? "desk" : share > 0 ? "some" : maybe[i] > 0 ? "unsure" : "")
    }
    day.asleepMs = day.nights.reduce((n, night) => n + asleep(night), 0)
    day.records.sort((a, b) => a.at - b.at)
  }

  return { days, names: new Map([...latest.keys()].map((app) => [app, called(app)])) }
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

// What each device had in front while the one with the app in front was in use. A phone lies on top of the computers.
function decksOf(devices: { phone: boolean; list: Front[] }[], front: string | undefined, least: number): Deck[] {
  if (!devices.length) return []
  const time = (list: Front[], app?: string) => list.reduce((n, f) => n + (app === undefined || f.app === app ? f.b - f.a : 0), 0)
  const [main, ...others] = devices.sort((x, y) => time(y.list, front) - time(x.list, front) || time(y.list) - time(x.list))
  const shared = others.map(({ phone, list }) => {
    const sums = new Map<string, number>()
    for (const f of list) for (const g of main.list) { const ms = Math.min(f.b, g.b) - Math.max(f.a, g.a); if (ms > 0) add(sums, f.app, ms) }
    return { phone, total: [...sums.values()].reduce((n, v) => n + v, 0), app: [...sums].sort((x, y) => y[1] - x[1])[0]?.[0] }
  }).filter((o) => o.total > least).sort((x, y) => y.total - x.total)
  return [{ app: front ?? "", phone: main.phone }, ...shared.map(({ app, phone }) => ({ app, phone }))].sort((x, y) => Number(x.phone) - Number(y.phone))
}

// The same day on some of its devices only.
export function partOf(day: Day, devices: (Pick<Use, "active" | "fronts"> & { device: string })[]): Day {
  const size = (day.end - day.start) / bins
  const cut = (a: number, b: number, put: (bin: number, ms: number) => void) => {
    for (let i = Math.max(0, Math.floor((a - day.start) / size)); i < bins && day.start + i * size < b; i++)
      put(i, Math.min(b, day.start + (i + 1) * size) - Math.max(a, day.start + i * size))
  }
  const here = Array<number>(bins).fill(0), used = Array<Map<string, number> | undefined>(bins).fill(undefined), apps = new Map<string, number>()
  for (const [a, b] of union(devices.flatMap((d) => d.active))) cut(a, b, (i, ms) => (here[i] += ms))
  for (const { app, a, b } of inUse(new Map(devices.map((d) => [d.device, { ...d, fronts: d.fronts.filter((f) => f.app) }])), (app) => app)) cut(a, b, (i, ms) => { add(used[i] ??= new Map(), app, ms); add(apps, app, ms) })
  return {
    ...day, used, apps, activeMs: here.reduce((n, ms) => n + ms, 0), share: here.map((ms) => Math.min(1, ms / size)), active: here.map((ms) => ms > 0),
    states: here.map((ms) => (ms > 0 ? "desk" : "")), fronts: used.map((u) => u && [...u].sort((x, y) => y[1] - x[1])[0]?.[0]),
  }
}

export const add = <K,>(sums: Map<K, number>, key: K, value: number) => void sums.set(key, (sums.get(key) ?? 0) + value)

const total = (spans: Span[]) => spans.reduce((n, [a, b]) => n + b - a, 0)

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
