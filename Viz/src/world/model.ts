// What the world is built from: one cell per five minutes on a device, and what else a single day holds.
import { readWindows, type Activity } from "../activity"
import { get } from "../api"
import { addDays, startOfDay } from "../data"
import { add, bins, type Day, type Night } from "../range"
import { tracks } from "../tracks"
import { isAgent } from "../tracks/agents"
import type { Rec } from "../tracks/track"
import { keyOf } from "./keys"

export type Cell = {
  day: number; bin: number; deck: number
  phone: boolean
  app: string // empty where that is unknown
  share: number; kind: "desk" | "vr" | "unsure"
  left: boolean; right: boolean // the same app goes on in the neighbouring five minutes
  run: number // how many cells of the run come before this one
  length: number // cells in the whole run
  under?: Cell
}

export const unnamed = "未知应用"
export const nameOf = (c: Cell) => c.app || (c.kind === "unsure" ? "无法判断" : unnamed)

export function cellsOf(days: Day[]): Cell[] {
  const out: Cell[] = []
  days.forEach((d, day) => {
    const decks: (Cell | undefined)[][] = []
    const put = (bin: number, deck: number, app: string, share: number, kind: Cell["kind"], phone = false) => {
      const cell: Cell = { day, bin, deck, phone, app, share, kind, left: false, right: false, run: 0, length: 1, under: decks[deck - 1]?.[bin] }
      ;(decks[deck] ??= [])[bin] = cell
      out.push(cell)
    }
    for (let bin = 0; bin < d.states.length; bin++) {
      const [vr, share] = [d.states[bin] === "vr", d.share[bin]]
      if (share > 0.04 || vr) put(bin, 0, vr ? "VRChat" : (d.fronts[bin] ?? ""), vr ? Math.max(0.55, share) : share, vr ? "vr" : "desk", !vr && d.held[bin])
      else if (d.states[bin] === "unsure") put(bin, 0, d.fronts[bin] ?? "", 0, "unsure")
      if (share <= 0.04) continue
      // Where the room is what counts, the other device is the one that something else is in front on.
      const others = d.others[bin].map((o) => (vr && o.app.toLowerCase() === "vrchat" ? { app: d.fronts[bin] ?? "", phone: d.held[bin] } : o))
      // A phone used by itself meanwhile lies on the room.
      if (vr && d.held[bin]) others.push({ app: d.fronts[bin] ?? "", phone: true })
      others.filter((o) => o.app).forEach((o, i) => put(bin, i + 1, o.app, 1, "desk", o.phone))
    }
    for (const deck of decks) {
      let run: Cell[] = []
      const close = () => { for (const c of run) c.length = run.length; run = [] }
      for (let bin = 0; bin <= bins; bin++) {
        const c = deck[bin]
        const last = run.at(-1)
        if (last && (!c || c.app !== last.app || c.kind !== last.kind || c.phone !== last.phone)) close()
        if (!c) continue
        if (run.length) { run.at(-1)!.right = true; c.left = true; c.run = run.length }
        run.push(c)
      }
      close()
    }
  })
  return out
}

// A row of the day's floor: what one track has of the day.
export type Lane = {
  key: string; name: string
  records: Rec[]
  calls: Float32Array // of an agent, its tool calls per minute
  sessions: Session[] // and what they were made in
}
// A conversation with an agent, as far as this day has of it.
export type Session = {
  id: string; title: string; folder: string
  sent: boolean // out by another agent: the person never said a word in it
  records: Rec[]
  calls: Map<number, number> // in each minute that has any
  bins: number[] // the five minutes that have something in them
}
// What the band measures all day. Stress and blood oxygen are taken every ten minutes at most, and stress not while one moves.
export type Curve = "pulse" | "stress" | "oxygen"
export const curveNames: Record<Curve, string> = { pulse: "心率", stress: "压力", oxygen: "血氧" }
// Of one sleep as a whole; a short one has none.
export type Vitals = { start: number; end: number; spo2: number | null; lowest: number | null; hrv: number | null; breaths: number | null }
export type Detail = {
  date: string
  keys: Float32Array // pressed per minute
  clicks: Float32Array
  presses: Press[] // every one of them, in order
  steps: Float32Array // per minute
  measured: Record<Curve, (number | undefined)[]> // mean of five minutes, from `before` bins ahead of the day
  vitals: Vitals[]
  lanes: Lane[]
  night: Night // every stage that touches the day or the night before it
  fronts: Front[] // on all devices
  all: Computer[] // phones as well
  computers: Computer[] // the two of them that were used most
}
// A key or a button that went down: when, in bins and in milliseconds; which one, if it has a place; and into which app. A click
// also says where on the screen.
export type Press = { at: number; ms: number; device: string; click: boolean; key?: number; app: string; held: number; x?: number; y?: number }
// What was in front on a device, and the other one that it showed.
export type Front = { a: number; b: number; device: string; phone: boolean; app: string; title: string; remote?: string }
type Span = [from: number, to: number]
// Its size is that of the screen, in the points its clicks are written down in. Someone was at it, or nothing tells whether;
// at other times it may not have been observed at all.
export type Computer = { device: string; phone: boolean; name: string; w: number; h: number; fronts: Front[]; active: Span[]; unknown: Span[]; seen: Span[] }

export const before = 108 // a night may begin nine hours before the day does
// Whether nothing at all is known of a day.
export const isBlank = (day: Day, detail?: Detail) =>
  !day.records.length && !day.states.some(Boolean) && !day.asleepMs && !detail?.lanes.length && !detail?.measured.pulse.slice(before).some(Boolean)

type Measures = {
  controls: { device: string; source: string; code: number | null; scan: number | null; extended: boolean | null; button: number | null }[]
  presses: [ms: number, control: number, held: number | null, x?: number | null, y?: number | null][]
  calls: Record<string, [minute: number, count: number][]>
  about: Record<string, Pick<Session, "title" | "folder">>
}

// Beyond the records of the range: every press, every tool call, and the pulse of one day.
export async function readMeasures(date: string, live: boolean, signal: AbortSignal) {
  const start = startOfDay(date)
  const size = (startOfDay(addDays(date, 1)) - start) / bins
  const span = { from: date, to: date }
  const [activity, data, pulse] = await Promise.all([
    live ? undefined : readWindows(date, signal),
    get<Measures>("measures", span, signal),
    get<{ heart: (number | null)[]; stress: (number | null)[]; spo2: (number | null)[]; steps: number[]; night: Night; vitals: Vitals[] }>("pulse", span, signal),
  ])
  const controls = data.controls.map(({ device, source, code, scan, extended, button }) => ({
    device, click: button != null,
    key: keyOf(source, { code: code ?? undefined, scan_code: scan, is_extended: extended ? 1 : 0, button: button ?? undefined }),
  }))
  const pressed: Press[] = data.presses.map(([ms, index, held, x, y]) => ({
    ...controls[index], at: (ms - start) / size, ms, app: "", held: held ?? 0, x: x ?? undefined, y: y ?? undefined,
  }))
  const calls = new Map(Object.entries(data.calls).map(([id, counts]) => [id, new Map(counts)]))
  const known = (list: (number | null)[]) => list.map((v) => v ?? undefined)
  return {
    activity, pressed, calls, about: data.about, steps: new Float32Array(pulse.steps),
    night: pulse.night, vitals: pulse.vitals, measured: { pulse: known(pulse.heart), stress: known(pulse.stress), oxygen: known(pulse.spo2) },
  }
}

export function detailOf(day: Day, days: Day[], names: Map<string, string>, measures: Awaited<ReturnType<typeof readMeasures>>, activity: Activity): Detail {
  const { steps, night, vitals, pressed, measured } = measures
  const keys = new Float32Array(bins * 5), clicks = new Float32Array(bins * 5)
  const fronts: Front[] = []
  const called = new Map<string, string>()
  const present = new Map<string, Pick<Computer, "phone" | "active" | "unknown" | "seen">>()
  for (const l of activity.presence) {
    const { state } = l
    if (state === "unobserved") continue
    if (!present.has(l.device)) present.set(l.device, { phone: l.phone, active: [], unknown: [], seen: [] })
    const own = present.get(l.device)!, span: Span = [l.a, l.b], last = own.seen.at(-1)
    if (state === "active" || state === "unknown") own[state].push(span)
    if (last?.[1] === span[0]) last[1] = span[1]
    else own.seen.push([...span])
  }
  for (const l of activity.attention) {
    called.set(l.device, l.name)
    const app = names.get(l.app) ?? ""
    fronts.push({ a: l.a, b: l.b, device: l.device, phone: l.phone, app, title: titleOf(app, l.title), remote: l.remote })
  }
  const byDevice = Map.groupBy(fronts, (f) => f.device)
  const presses = once(pressed.map((p) => ({ ...p })), byDevice).filter((p) => p.at >= 0 && p.at < bins)
  for (const p of presses) (p.click ? clicks : keys)[Math.floor(p.at * 5)]++
  const records = Map.groupBy(day.records, (r) => r.key)
  const spoken = new Set(days.flatMap((d) => d.records.map((r) => r.talk))) // also on the days before
  const lanes = tracks.filter((t) => !t.untimed).map(({ key, name }): Lane => {
    const own = records.get(key) ?? [], calls = new Float32Array(bins * 5)
    const sessions = isAgent(key) ? sessionsOf(key, own, spoken, day, measures) : []
    for (const s of sessions) for (const [m, n] of s.calls) calls[m] += n
    return { key, name, records: own, calls, sessions }
  }).filter((l) => l.records.length || l.sessions.length)
  const told = (c?: Pick<Computer, "phone" | "active" | "unknown">) => !!c && (c.phone || c.active.length + c.unknown.length > 0)
  const all = [...byDevice].filter(([device]) => told(present.get(device))).map(([device, list]): Computer => {
    // No smaller than the farthest click says.
    let [w, h] = [1280, 800]
    for (const p of pressed) if (p.device === device) [w, h] = [Math.max(w, (p.x ?? 0) + 1), Math.max(h, (p.y ?? 0) + 1)]
    return { device, name: called.get(device)!.replace(/\.local$/, ""), w, h: Math.max(h, w / 1.6), fronts: list, ...present.get(device)! }
  })
  const computers = all.filter((c) => !c.phone).sort((a, b) => long(b.active) - long(a.active) || long(b.unknown) - long(a.unknown)).slice(0, 2)
    .sort((a, b) => b.device.localeCompare(a.device)) // always the same one on the left
  return { date: day.date, keys, clicks, presses, steps, computers, all, fronts, night, vitals, lanes, measured }
}

function sessionsOf(agent: string, records: Rec[], spoken: Set<string | undefined>, { start, end }: Day, { calls, about }: Awaited<ReturnType<typeof readMeasures>>): Session[] {
  const said = Map.groupBy(records, (r) => r.talk!)
  const ids = new Set([...said.keys(), ...[...calls.keys()].filter((id) => id.startsWith(`${agent} `))])
  return [...ids].map((id): Session => {
    const [own, made] = [said.get(id) ?? [], calls.get(id) ?? new Map<number, number>()], { title, folder } = about[id] ?? { title: "", folder: "" }
    const at = new Set([...own.map((r) => Math.floor(((r.at - start) / (end - start)) * bins)), ...[...made.keys()].map((m) => Math.floor(m / 5))])
    return { id, title: title || own[0]?.title || own[0]?.text || folder || "无标题", folder, sent: !spoken.has(id), records: own, calls: made, bins: [...at].sort((x, y) => x - y) }
  }).sort((x, y) => x.bins[0] - y.bins[0])
}
export const callsIn = (s: Session) => [...s.calls.values()].reduce((n, v) => n + v, 0)

// How many of them went into each app, the most first.
export function pressesIn(presses: Press[]) {
  const sums = new Map<string, number>()
  for (const p of presses) add(sums, p.app, 1)
  return [...sums].map(([app, n]) => ({ app, n })).sort((a, b) => b.n - a.n)
}

// The title of a window without what stands next to it anyway: the name of its app, and in a browser that of the profile.
function titleOf(app: string, title: string) {
  const end = app === "Microsoft Edge" ? / - [^-]+ - Microsoft Edge$/ : new RegExp(`\\s*[-–—|]\\s*${app.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")}( - [^-]+)?$`, "i")
  const short = app ? title.replaceAll("\u200b", "").replace(end, "") : title
  return short.toLowerCase() === app.toLowerCase() ? "" : short
}

const long = (spans: Span[]) => spans.reduce((n, [a, b]) => n + b - a, 0)

// Into which app each of them went. What is pressed in a window that shows another computer arrives there too, and both write
// it down: it counts where it arrived. Their clocks differ by a fraction of a second, and a key may arrive as another one. What
// never arrived, as when the window was only being closed, stays.
function once(presses: Press[], fronts: Map<string, Front[]>): Press[] {
  const kind = (device: string, p: Press) => `${device} ${p.click ? p.key : "key"}`
  const arrived = new Map([...Map.groupBy(presses, (p) => kind(p.device, p))].map(([k, list]) => [k, { list, next: 0 }]))
  const reached = new Map<string, number>() // the front of each computer that time has come to
  const met = new Set<Press>() // what another one was found to be, which is not looked for in its turn
  return presses.filter((p) => {
    const list = fronts.get(p.device) ?? []
    let i = reached.get(p.device) ?? 0
    while (i < list.length && list[i].b <= p.ms) i++
    reached.set(p.device, i)
    const front = i < list.length && list[i].a <= p.ms ? list[i] : undefined
    p.app = front?.app || unnamed
    const there = front?.remote ? arrived.get(kind(front.remote, p)) : undefined
    if (!there || met.has(p)) return true
    while (there.next < there.list.length && there.list[there.next].ms < p.ms - 1000) there.next++
    if (!(there.list[there.next]?.ms <= p.ms + 1000)) return true
    met.add(there.list[there.next++])
    return false
  })
}
