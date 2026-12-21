// A range of days out of `orisumi events` and `said`: for each day what state its five-minute bins were in, which app
// was in front, and the records. Presence and attention are summed while they stream in, not kept.
import { each, lines, read, zone } from "./api"
import { appName, dateRange, dayOf, startOfDay, addDays } from "./data"
import { recordKinds, recordOf, saidOf, type EventLine, type Rec, type SaidLine } from "./records"

export const bins = 288 // five minutes each; a day with a clock change stretches them
export type State = "" | "some" | "desk" | "unsure" | "vr" | "sleep"
export type Night = { start: number; end: number; stage: string }[]

export type Day = {
  date: string
  start: number
  end: number
  last: number // bins already begun; less than `bins` only today
  states: State[]
  finished: boolean
  active: boolean[] // whether any computer had input, per bin
  used: (Map<string, number> | undefined)[] // milliseconds per app and bin
  fronts: (string | undefined)[] // the app in front longest
  activeMs: number // at any computer, counted once when several were
  estimatedMs: number // the part worked out from keys and clicks, in recordings that had no idle detection
  apps: Map<string, number>
  unsureApps: Map<string, number> // in front, but nothing tells whether anyone was there
  sites: Map<string, number>
  records: Rec[]
  nights: Night[] // those that ended this day
  asleepMs: number
}

export type Range = { days: Day[]; apps: { name: string; ms: number }[]; colors: Map<string, string>; names: Map<string, string> }

export const span = (from: string, to: string) =>
  ({ from: new Date(startOfDay(from)).toISOString(), to: new Date(startOfDay(addDays(to, 1))).toISOString(), "time-zone": zone })

export const eventsUrl = (from: string, to: string, kinds: string[]) => {
  const query = new URLSearchParams(span(from, to))
  for (const kind of kinds) query.append("kind", kind)
  return `/api/events?${query}`
}

export const readSaid = async (from: string, to: string, signal?: AbortSignal) =>
  lines<SaidLine>(await read(`/api/said?${new URLSearchParams(span(from, to))}`, signal)).map(saidOf)

const asleep = (night: Night) => total(union(night.filter((n) => n.stage !== "awake").map((n): Span => [n.start, n.end])))
// A short sleep comes without stages.
export const nightOf = (l: EventLine): Night => l.data?.stages?.length
  ? l.data.stages.map((s) => ({ start: Date.parse(s.at), end: Date.parse(s.end), stage: s.stage }))
  : [{ start: Date.parse(l.at), end: Date.parse(l.end ?? l.at), stage: "asleep" }]

// Getting up for a while does not end a night.
function nightsOf(sleeps: Night[]) {
  const out: Night[] = []
  for (const sleep of sleeps.sort((a, b) => a[0].start - b[0].start)) {
    const last = out.at(-1)
    if (last && sleep[0].start - last.at(-1)!.end < 3 * 3_600_000) last.push(...sleep)
    else out.push([...sleep])
  }
  return out
}

export const hostOf = (url: string) => {
  try { return new URL(url).hostname.replace(/^www\./, "") } catch { return undefined }
}

const vrchat = /^vrchat$/i

export type Span = [number, number]
type Front = { a: number; b: number; app: string; remote?: string }
export type Use = { active: Span[]; estimated: Span[]; unknown: Span[]; fronts: Front[] }

export const appKey = (l: EventLine) => (l.data?.app_id ?? l.data?.app ?? "").toLowerCase()

// Presence and attention of every device. An app is known by its ID here: its name follows the version and the system
// language ("msedge", then "Microsoft Edge"). `called` gives the latest name, in one spelling for all apps of that name.
// A single day takes the names of the range around it, or it would call and color an app differently.
export function collect(known?: Map<string, string>) {
  const uses = new Map<string, Use>()
  const latest = new Map<string, string>()
  const spelling = new Map<string, string>()
  const called = (app: string) => {
    const name = known?.get(app) ?? latest.get(app) ?? app
    if (!spelling.has(name.toLowerCase())) spelling.set(name.toLowerCase(), name)
    return spelling.get(name.toLowerCase())!
  }
  const take = (l: EventLine) => {
    let use = uses.get(l.device)
    if (!use) uses.set(l.device, (use = { active: [], estimated: [], unknown: [], fronts: [] }))
    const [a, b] = [Date.parse(l.at), Date.parse(l.end ?? l.at)]
    if (l.kind === "attention") {
      if (!l.data?.app && !l.data?.app_id) return
      if (l.data.app || !latest.has(appKey(l))) latest.set(appKey(l), appName(l.data.app, l.data.app_id))
      use.fronts.push({ a, b, app: appKey(l), remote: l.data.remote?.device })
    } else if (l.data?.state === "active") {
      use.active.push([a, b])
      if (l.data.estimated) use.estimated.push([a, b])
    } else if (l.data?.state === "unknown") use.unknown.push([a, b])
  }
  return { uses, take, called, names: () => new Map([...latest.keys()].map((app) => [app, called(app)])) }
}

// When each app was in use on any computer. Time spent controlling another one counts there, while that one is active too.
export function appSpans(uses: Map<string, Use>, called: (app: string) => string) {
  const out = new Map<string, Span[]>()
  for (const use of uses.values()) {
    // A window stays in front while the person is away, so only its part inside an active span counts.
    const put = (f: Front, a: number, b: number) => {
      const app = called(f.app)
      const spans = out.get(app)
      if (spans) spans.push([a, b])
      else out.set(app, [[a, b]])
    }
    both(use.fronts.filter((f) => !f.remote), use.active, put)
    for (const [device, fronts] of Map.groupBy(use.fronts.filter((f) => f.remote), (f) => f.remote!))
      both(fronts, without(use.active, uses.get(device)?.active ?? []), put)
  }
  for (const [app, spans] of out) out.set(app, union(spans))
  return out
}

export async function readRange(from: string, to: string, signal?: AbortSignal): Promise<Range> {
  const dates = dateRange(from, to)
  const starts = [...dates, addDays(to, 1)].map(startOfDay)
  const now = Date.now()
  const days: Day[] = dates.map((date, i) => {
    const [start, end] = [starts[i], starts[i + 1]]
    const finished = now >= end
    return {
      date, start, end, finished, last: finished ? bins : Math.max(0, Math.min(bins - 1, Math.ceil(((now - start) / (end - start)) * bins))),
      states: [], active: Array(bins).fill(false), used: Array(bins).fill(undefined), fronts: Array(bins).fill(undefined), activeMs: 0, estimatedMs: 0,
      apps: new Map(), unsureApps: new Map(), sites: new Map(), records: [], nights: [], asleepMs: 0,
    }
  })
  const index = new Map(dates.map((d, i) => [d, i]))
  const dayAt = (ms: number): Day | undefined => days[index.get(dayOf(ms)) ?? -1]

  const { uses, take: use, called, names } = collect()
  const sleeps: Night[] = []
  const rooms: Span[] = []
  const take = (l: EventLine) => {
    if (l.kind === "presence" || l.kind === "attention") return use(l)
    if (l.kind === "sleep") return void sleeps.push(nightOf(l))
    if (l.kind === "visit") {
      const host = l.data?.url && hostOf(l.data.url)
      const sites = host && dayAt(Date.parse(l.at))?.sites
      if (sites) add(sites, host, 1)
      return
    }
    const record = recordOf(l)
    if (!record) return
    if (l.kind === "room") rooms.push([record.at, record.end!])
    dayAt(record.at)?.records.push(record)
  }
  const [said] = await Promise.all([
    readSaid(from, to, signal),
    // Apart, so that no single answer grows past what a string can hold.
    each(eventsUrl(from, to, ["presence"]), take, signal),
    each(eventsUrl(from, to, ["attention"]), take, signal),
    each(eventsUrl(from, to, ["visit"]), take, signal),
    each(eventsUrl(addDays(from, -1), to, ["sleep"]), take, signal), // the first night began the day before
    each(eventsUrl(from, to, recordKinds), take, signal),
  ])
  for (const r of said) dayAt(r.at)?.records.push(r)

  // Cuts [a, b) at the bins.
  const cut = (a: number, b: number, put: (day: Day, bin: number, ms: number) => void) => {
    let d = index.get(dayOf(Math.max(a, starts[0]))) ?? days.length
    for (let at = Math.max(a, starts[0]); d < days.length && at < b; d++) {
      const { start, end } = days[d]
      const size = (end - start) / bins
      for (let i = Math.floor((at - start) / size); i < bins && at < b; i++) {
        const stop = Math.min(b, start + (i + 1) * size)
        if (stop > at) put(days[d], i, stop - at)
        at = Math.max(at, stop)
      }
    }
  }
  const all = [...uses.values()]
  const busy = new Map(days.map((d) => [d, new Float64Array(bins)]))
  const unsure = new Map(days.map((d) => [d, new Float64Array(bins)]))
  for (const [a, b] of union(all.flatMap((u) => u.active))) cut(a, b, (d, i, ms) => (busy.get(d)![i] += ms))
  // Time another computer observed is not an estimate.
  const observed = union(all.flatMap((u) => without(union([...u.active]), union([...u.estimated]))))
  for (const [a, b] of without(union(all.flatMap((u) => u.estimated)), observed)) cut(a, b, (d, _, ms) => (d.estimatedMs += ms))
  for (const [a, b] of union(all.flatMap((u) => u.unknown))) cut(a, b, (d, i, ms) => (unsure.get(d)![i] += ms))
  for (const [app, spans] of appSpans(uses, called)) for (const [a, b] of spans) cut(a, b, (d, i, ms) => {
    add(d.used[i] ??= new Map(), app, ms)
    add(d.apps, app, ms)
  })
  for (const u of all) both(u.fronts, u.unknown, (f, a, b) => cut(a, b, (d, _, ms) => add(d.unsureApps, called(f.app), ms)))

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
      const used = [...(day.used[i] ?? [])].sort((a, b) => b[1] - a[1])
      day.activeMs += here[i]
      day.active[i] = share > 0
      day.fronts[i] = used[0]?.[0]
      day.states.push(share < 0.5 && during(beds, at) ? "sleep"
        : during(worlds, at) && (share < 0.5 || used.some(([app]) => vrchat.test(app))) ? "vr"
        : share > 0.6 ? "desk" : share > 0 ? "some" : maybe[i] > 0 ? "unsure" : "")
    }
    day.asleepMs = day.nights.reduce((n, night) => n + asleep(night), 0)
    day.records.sort((a, b) => a.at - b.at)
  }

  const sums = new Map<string, number>()
  for (const day of days) for (const [app, ms] of day.apps) add(sums, app, ms)
  for (const day of days) for (const app of day.unsureApps.keys()) add(sums, app, 0)
  const apps = [...sums].map(([name, ms]) => ({ name, ms })).sort((a, b) => b.ms - a.ms)
  return { days, apps, names: names(), colors: new Map(apps.slice(0, 8).map((a, i) => [a.name.toLowerCase(), `var(--app-${i + 1})`])) }
}

export const colorOf = (colors: Map<string, string>, app: string) => colors.get(app.toLowerCase()) ?? "var(--app-other)"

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

export type Stretch = { kind: "desk" | "away" | "vr" | "sleep" | "unsure"; a: number; b: number }

export function runs<T>(list: readonly T[], from = 0) {
  const out: { value: T; a: number; b: number }[] = []
  list.forEach((value, i) => {
    const last = out.at(-1)
    if (last && last.value === value) last.b = from + i + 1
    else out.push({ value, a: from + i, b: from + i + 1 })
  })
  return out
}

// The day as a person would tell it: short breaks belong to what surrounds them, a moment at the desk does not end an absence.
export function stretches(states: State[]): Stretch[] {
  const raw = states.map((s): Stretch["kind"] => (s === "" ? "away" : s === "some" ? "desk" : s))
  const flat = [...raw]
  const put = (a: number, b: number, kind: Stretch["kind"]) => flat.fill(kind, a, b)
  for (const kind of ["vr", "sleep", "desk", "unsure"] as const) {
    const list = runs(flat)
    list.forEach((r, i) => {
      if (r.value !== kind && r.value !== "sleep" && r.b - r.a <= 6 && list[i - 1]?.value === kind && list[i + 1]?.value === kind) put(r.a, r.b, kind)
    })
  }
  for (const r of runs(flat)) if (r.value !== "away" && r.b - r.a < 3 && r.a > 0 && r.b < flat.length) put(r.a, r.b, "away")
  for (const r of runs(flat)) {
    if (r.value !== "away" || r.b - r.a >= 3) continue
    const next = runs(flat).find((o) => o.b === r.a || o.a === r.b)
    if (next) put(r.a, r.b, next.value)
  }
  // More than five hours in one piece is split at its longest break of ten minutes, if that leaves an hour on both sides.
  for (let again = true; again;) {
    again = false
    for (const r of runs(flat)) {
      if (r.value !== "desk" || r.b - r.a <= 60) continue
      const gap = runs(raw.slice(r.a, r.b), r.a).filter((g) => g.value === "away" && g.b - g.a >= 2 && g.a - r.a >= 12 && r.b - g.b >= 12)
        .sort((x, y) => y.b - y.a - (x.b - x.a))[0]
      if (gap) { put(gap.a, gap.b, "away"); again = true }
    }
  }
  return runs(flat).map((r) => ({ kind: r.value, a: r.a, b: r.b }))
}

export const lastActive = (day: Day) => day.active.lastIndexOf(true)

const middle = (values: number[]) => values.sort((a, b) => a - b)[Math.floor(values.length / 2)] as number | undefined

// The usual day, over finished days with a known presence. A morning begins after the longest absence before 18:00,
// so a night that ran past six does not count as an early start.
export function typical(days: Day[]) {
  const whole = days.filter((d) => d.finished && d.activeMs > 0)
  const begins = whole.flatMap((d) => {
    const gaps = runs(d.active).filter((r) => !r.value && r.a < 144 && r.b < bins)
    return gaps.length ? [gaps.reduce((x, y) => (y.b - y.a > x.b - x.a ? y : x)).b] : []
  })
  const ends = whole.map((d) => ({ date: d.date, bin: lastActive(d) + 1 })).filter((e) => e.bin > 0)
  return {
    begin: middle(begins), finish: middle(ends.map((e) => e.bin)),
    latest: ends.length ? ends.reduce((x, y) => (y.bin > x.bin ? y : x)) : undefined,
    mean: whole.length ? whole.reduce((n, d) => n + d.activeMs, 0) / whole.length : undefined,
  }
}
