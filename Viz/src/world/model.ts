// What the world is built from: one cell per five minutes at a computer, and what else a single day holds.
import { each } from "../api"
import { appKey, bins, eventsUrl, nightOf, type Day, type Night } from "../range"
import { isProject, projectOf, things, type EventLine, type Rec } from "../records"

export type Cell = {
  day: number; bin: number; deck: 0 | 1
  app: string // empty where that is unknown
  share: number; kind: "desk" | "vr" | "unsure"
  left: boolean; right: boolean // the same app goes on in the neighbouring five minutes
  run: number // how many cells of the run come before this one
  length: number // cells in the whole run
  under?: Cell
}

export const nameOf = (c: Cell) => c.app || (c.kind === "unsure" ? "无法判断" : "未知应用")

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

// A row of the day's floor: a project with its agents' work, or a site.
export type Lane = {
  key: string; name: string
  calls: Float32Array // tool calls per minute
  records: Rec[]
}
export type Detail = {
  date: string
  keys: Float32Array // presses and clicks per minute
  heart: (number | undefined)[] // mean of five minutes, from `before` bins ahead of the day
  lanes: Lane[]
  night: Night // every stage that touches the day or the night before it
  windows: Window[]
}
type Window = { a: number; b: number; app: string; title: string; device: string }

export const before = 108 // a night may begin nine hours before the day does
// Whether nothing at all is known of a day.
export const isBlank = (day: Day, detail?: Detail) =>
  !day.records.length && !day.states.some(Boolean) && !day.asleepMs && !detail?.lanes.length && !detail?.heart.slice(before).some(Boolean)
const most = 7
const agents = ["claude", "codex", "antigravity"]
const sites = ["x", "bilibili", "vrchat", "download", "bookmark"]

// Beyond the records of the range: every press, every tool call, and the pulse of one day.
export async function readDetail(day: Day, names: Map<string, string>, signal?: AbortSignal): Promise<Detail> {
  const size = (day.end - day.start) / bins
  const minute = size / 5
  const keys = new Float32Array(bins * 5)
  const beats = Array.from({ length: bins + before }, () => [] as number[])
  const calls = new Map<string, Float32Array>()
  const projectNames = new Map<string, string>()
  const homes = new Map<string, string>()
  const tools: [string, number][] = []
  const night: Night = []
  const windows: Window[] = []
  const early = new Date(day.start - before * size).toISOString()
  const url = (kinds: string[], { sources = [], from }: { sources?: string[]; from?: string } = {}) => {
    const plain = eventsUrl(day.date, day.date, kinds) + sources.map((s) => `&source=${s}`).join("")
    return from ? plain.replace(/from=[^&]*/, `from=${encodeURIComponent(from)}`) : plain
  }
  const at = (l: EventLine, unit: number) => Math.floor((Date.parse(l.at) - day.start) / unit)
  await Promise.all([
    each<EventLine>(url(["key_press", "mouse_press"]), (l) => { const m = at(l, minute); if (m >= 0 && m < keys.length) keys[m]++ }, signal),
    each<EventLine & { data: { id?: string; cwd?: string | null } }>(url(["session"], { sources: agents }), (l) => { if (l.data.id) homes.set(`${l.source} ${l.data.id}`, l.data.cwd ?? "") }, signal),
    each<EventLine & { data: { session?: string } }>(url(["tool"], { sources: agents }), (l) => tools.push([`${l.source} ${l.data.session}`, at(l, minute)]), signal),
    each<EventLine>(url(["heart_rate"], { from: early }), (l) => { const v = l.data?.value?.bpm; if (v) beats[at(l, size) + before]?.push(v) }, signal),
    each<EventLine>(url(["sleep"], { from: early }), (l) => night.push(...nightOf(l)), signal),
    each<EventLine>(url(["attention"]), (l) => {
      if (l.data?.title && l.end) windows.push({ a: Date.parse(l.at), b: Date.parse(l.end), app: names.get(appKey(l)) ?? "", title: l.data.title, device: l.device })
    }, signal),
  ])
  for (const [session, m] of tools) {
    if (m < 0 || m >= keys.length) continue
    const name = projectOf(homes.get(session))
    const key = `p:${name.toLowerCase()}`
    projectNames.set(key, name)
    let list = calls.get(key)
    if (!list) calls.set(key, (list = new Float32Array(bins * 5)))
    list[m]++
  }
  const records = Map.groupBy(day.records, (r) => r.key)
  for (const [key, list] of records) if (isProject(key)) projectNames.set(key, list[0].label)
  const quiet = new Float32Array(bins * 5)
  const projects = [...projectNames].map(([key, name]): Lane => ({ key, name, calls: calls.get(key) ?? quiet, records: records.get(key) ?? [] }))
    .sort((a, b) => b.records.length - a.records.length || sum(b.calls) - sum(a.calls))
  // Those that do not fit share the last row, so nothing goes missing.
  if (projects.length > most + 1) {
    const rest = projects.splice(most)
    const together = new Float32Array(bins * 5)
    for (const p of rest) p.calls.forEach((n, i) => (together[i] += n))
    projects.push({ key: "rest", name: `其他 ${rest.length} 个项目`, calls: together, records: rest.flatMap((p) => p.records).sort((a, b) => a.at - b.at) })
  }
  return {
    date: day.date, keys, windows: windows.sort((a, b) => a.a - b.a), night: night.filter((s) => s.start < day.end).map((s) => ({ ...s, end: Math.min(s.end, day.end) })).sort((a, b) => a.start - b.start),
    lanes: [...projects, ...sites.flatMap((key) => (records.has(key) ? [{ key, name: things[key], calls: quiet, records: records.get(key)! }] : []))],
    heart: beats.map((b) => (b.length ? b.reduce((n, v) => n + v, 0) / b.length : undefined)),
  }
}

const sum = (list: Float32Array) => list.reduce((n, v) => n + v, 0)
