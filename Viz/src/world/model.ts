// What the world is built from: one cell per five minutes at a computer, and what else a single day holds.
import { each } from "../api"
import { addDays, startOfDay } from "../data"
import { add, appKey, bins, eventsUrl, nightOf, readActivity, type Activity, type Day, type Night, type Sleep } from "../range"
import { tracks } from "../tracks"
import { isProject, keyOf as laneOf, projectOf, projects as rest } from "../tracks/projects"
import type { EventLine, Rec } from "../tracks/track"
import { keyOf, type Code } from "./keys"

export type Cell = {
  day: number; bin: number; deck: 0 | 1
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
    const decks: (Cell | undefined)[][] = [[], []]
    const put = (bin: number, deck: 0 | 1, app: string, share: number, kind: Cell["kind"]) => {
      const cell: Cell = { day, bin, deck, app, share, kind, left: false, right: false, run: 0, length: 1, under: deck ? decks[0][bin] : undefined }
      decks[deck][bin] = cell
      out.push(cell)
    }
    for (let bin = 0; bin < d.states.length; bin++) {
      const [vr, share] = [d.states[bin] === "vr", d.share[bin]]
      if (share > 0.04 || vr) put(bin, 0, vr ? "VRChat" : (d.fronts[bin] ?? ""), vr ? Math.max(0.55, share) : share, vr ? "vr" : "desk")
      else if (d.states[bin] === "unsure") put(bin, 0, d.fronts[bin] ?? "", 0, "unsure")
      // Where the room is what counts, the other computer is the one that something else is in front on.
      const other = vr && d.seconds[bin]?.toLowerCase() === "vrchat" ? d.fronts[bin] : d.seconds[bin]
      if (other && share > 0.04) put(bin, 1, other, 1, "desk")
    }
    for (const deck of decks) {
      let run: Cell[] = []
      const close = () => { for (const c of run) c.length = run.length; run = [] }
      for (let bin = 0; bin <= bins; bin++) {
        const c = deck[bin]
        const last = run.at(-1)
        if (last && (!c || c.app !== last.app || c.kind !== last.kind)) close()
        if (!c) continue
        if (run.length) { run.at(-1)!.right = true; c.left = true; c.run = run.length }
        run.push(c)
      }
      close()
    }
  })
  return out
}

// A row of the day's floor: a project with its agents' work, or what a track has of the day.
export type Lane = {
  key: string; name: string
  calls: Float32Array // tool calls per minute
  records: Rec[]
}
export type Detail = {
  date: string
  keys: Float32Array // pressed per minute
  clicks: Float32Array
  presses: Press[] // every one of them, in order
  steps: Float32Array // per minute
  heart: (number | undefined)[] // mean of five minutes, from `before` bins ahead of the day
  lanes: Lane[]
  night: Night // every stage that touches the day or the night before it
  fronts: Front[] // on all computers
  all: Computer[]
  computers: Computer[] // the two of them that were used most
}
// A key or a button that went down: when, in bins and in milliseconds; which one, if it has a place; and into which app. A click
// also says where on the screen.
export type Press = { at: number; ms: number; device: string; click: boolean; key?: number; app: string; held: number; x?: number; y?: number }
// What was in front of a computer, and the other one that it showed.
export type Front = { a: number; b: number; device: string; app: string; title: string; remote?: string }
type Span = [from: number, to: number]
// Its size is that of the screen, in the points its clicks are written down in. Someone was at it, or nothing tells whether.
export type Computer = { device: string; name: string; w: number; h: number; fronts: Front[]; active: Span[]; unknown: Span[] }

export const before = 108 // a night may begin nine hours before the day does
// Whether nothing at all is known of a day.
export const isBlank = (day: Day, detail?: Detail) =>
  !day.records.length && !day.states.some(Boolean) && !day.asleepMs && !detail?.lanes.length && !detail?.heart.slice(before).some(Boolean)
const most = 7
const agents = ["claude", "codex", "antigravity"]

type Input = EventLine & { data: Code & { x?: number | null; y?: number | null; held_ms?: number | null; value?: { steps?: number } } }

// Beyond the records of the range: every press, every tool call, and the pulse of one day.
export async function readMeasures(date: string, live: boolean, signal: AbortSignal) {
  const start = startOfDay(date)
  const size = (startOfDay(addDays(date, 1)) - start) / bins
  const minute = size / 5
  const steps = new Float32Array(bins * 5)
  const beats = Array.from({ length: bins + before }, () => [] as number[])
  const calls = new Map<string, Float32Array>()
  const projectNames = new Map<string, string>()
  const homes = new Map<string, string>()
  const tools: [string, number][] = []
  const sleeps: Night[] = []
  const pressed: Press[] = []
  const early = new Date(start - before * size).toISOString()
  const url = (kinds: string[], { sources, from }: { sources?: string[]; from?: string } = {}) => {
    const plain = eventsUrl(date, date, kinds, sources)
    return from ? plain.replace(/from=[^&]*/, `from=${encodeURIComponent(from)}`) : plain
  }
  const at = (l: EventLine, unit: number) => Math.floor((Date.parse(l.at) - start) / unit)
  const [activity] = await Promise.all([
    live ? undefined : readActivity(date, signal),
    each<Input>(url(["key_press", "mouse_press", "steps"]), ({ at, device, source, kind, data: d }) => {
      const ms = Date.parse(at)
      if (kind === "steps") {
        const v = d?.value?.steps, m = Math.floor((ms - start) / minute)
        if (v && m >= 0 && m < steps.length) steps[m] += v
        return
      }
      pressed.push({ at: (ms - start) / size, ms, device, click: kind === "mouse_press", key: keyOf(source, d), app: "", held: d.held_ms ?? 0, x: d.x ?? undefined, y: d.y ?? undefined })
    }, signal, "timeline"),
    each<EventLine<{ id?: string; cwd?: string | null; session?: string }>>(url(["session", "tool"], { sources: agents }), (l) => {
      if (l.kind === "tool") tools.push([`${l.source} ${l.data?.session}`, at(l, minute)])
      else if (l.data?.id) homes.set(`${l.source} ${l.data.id}`, l.data.cwd ?? "")
    }, signal, "timeline"),
    each<EventLine<{ value?: { bpm?: number } }> & Sleep>(url(["heart_rate", "sleep"], { from: early }), (l) => {
      if (l.kind === "sleep") sleeps.push(nightOf(l))
      else if (l.data?.value?.bpm) beats[at(l, size) + before]?.push(l.data.value.bpm)
    }, signal),
  ])
  for (const [session, m] of tools) {
    if (m < 0 || m >= steps.length) continue
    const name = projectOf(homes.get(session))
    const key = laneOf(name)
    projectNames.set(key, name)
    let list = calls.get(key)
    if (!list) calls.set(key, (list = new Float32Array(bins * 5)))
    list[m]++
  }
  return { activity, steps, calls, projectNames, sleeps, pressed, beats }
}

export function detailOf(day: Day, names: Map<string, string>, measures: Awaited<ReturnType<typeof readMeasures>>, activity: Activity): Detail {
  const { steps, calls, sleeps, pressed, beats } = measures
  const projectNames = new Map(measures.projectNames)
  const keys = new Float32Array(bins * 5), clicks = new Float32Array(bins * 5)
  const fronts: Front[] = []
  const called = new Map<string, string>()
  const present = new Map<string, Pick<Computer, "active" | "unknown">>()
  for (const l of activity.presence) {
    const state = l.data?.state
    if (!l.end || state !== "active" && state !== "unknown") continue
    if (!present.has(l.device)) present.set(l.device, { active: [], unknown: [] })
    present.get(l.device)![state].push([Date.parse(l.at), Date.parse(l.end)])
  }
  for (const l of activity.attention) {
    if (!l.end) continue
    called.set(l.device, l.device_name ?? l.device)
    const app = names.get(appKey(l)) ?? ""
    fronts.push({ a: Date.parse(l.at), b: Date.parse(l.end), device: l.device, app, title: titleOf(app, l.data?.title ?? ""), remote: l.data?.remote?.device })
  }
  const byDevice = Map.groupBy(fronts, (f) => f.device)
  const presses = once(pressed.map((p) => ({ ...p })), byDevice).filter((p) => p.at >= 0 && p.at < bins)
  for (const p of presses) (p.click ? clicks : keys)[Math.floor(p.at * 5)]++
  const records = Map.groupBy(day.records, (r) => r.key)
  for (const [key, list] of records) if (isProject(key)) projectNames.set(key, list[0].label)
  const quiet = new Float32Array(bins * 5)
  const projects = [...projectNames].map(([key, name]): Lane => ({ key, name, calls: calls.get(key) ?? quiet, records: records.get(key) ?? [] }))
    .sort((a, b) => b.records.length - a.records.length || sum(b.calls) - sum(a.calls))
  // Those that do not fit share the last row, so nothing goes missing.
  if (projects.length > most + 1) {
    const others = projects.splice(most)
    const together = new Float32Array(bins * 5)
    for (const p of others) p.calls.forEach((n, i) => (together[i] += n))
    projects.push({ key: rest.key, name: `其他 ${others.length} 个项目`, calls: together, records: others.flatMap((p) => p.records).sort((a, b) => a.at - b.at) })
  }
  const all = [...byDevice].filter(([device]) => present.has(device)).map(([device, list]): Computer => {
    // No smaller than the farthest click says.
    let [w, h] = [1280, 800]
    for (const p of pressed) if (p.device === device) [w, h] = [Math.max(w, (p.x ?? 0) + 1), Math.max(h, (p.y ?? 0) + 1)]
    return { device, name: called.get(device)!.replace(/\.local$/, ""), w, h: Math.max(h, w / 1.6), fronts: list, ...present.get(device)! }
  })
  const computers = all.toSorted((a, b) => long(b.active) - long(a.active) || long(b.unknown) - long(a.unknown)).slice(0, 2)
    .sort((a, b) => b.device.localeCompare(a.device)) // always the same one on the left
  return {
    date: day.date, keys, clicks, presses, steps, computers, all, fronts, night: sleeps.flat().filter((s) => s.start < day.end).map((s) => ({ ...s, end: Math.min(s.end, day.end) })).sort((a, b) => a.start - b.start),
    lanes: [...projects, ...tracks.flatMap(({ key, name, untimed }) => (records.has(key) && !untimed ? [{ key, name, calls: quiet, records: records.get(key)! }] : []))],
    heart: beats.map((b) => (b.length ? b.reduce((n, v) => n + v, 0) / b.length : undefined)),
  }
}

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
const sum = (list: Float32Array) => list.reduce((n, v) => n + v, 0)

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
