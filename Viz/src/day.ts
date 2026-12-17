// One day out of `orisumi events`: what was in front on each device, what was said to which assistant, where VRChat was.
// The CLI decides what each line means; here lines are only placed on a clock and grouped.
import { read, lines, zone } from "./api"
import { addDays } from "./data"

type Line = {
  at: string
  end?: string
  device: string
  source: string
  kind: string
  summary: string
  ref?: string
  data?: {
    state?: string
    while?: string[]
    app?: string | null
    app_id?: string | null
    title?: string | null
    remote?: { device: string; device_name: string | null }
    role?: string
    session?: string
    id?: string
    cwd?: string | null
    prompts?: number
    world_name?: string | null
    players?: number
  }
}

const kinds = ["presence", "attention", "session", "message", "room", "download"]

export const readDay = async (date: string, signal?: AbortSignal) => {
  const query = new URLSearchParams({ from: date, to: date, "time-zone": zone })
  for (const kind of kinds) query.append("kind", kind)
  // Sync also has a table called session.
  return lines<Line>(await read(`/api/events?${query}`, signal)).filter((l) => l.source !== "sync")
}

// Names differ between systems only by ".exe" and case.
export const appName = (app: string | null | undefined, id: string | null | undefined) => (app ?? id ?? "?").replace(/\.exe$/i, "")

export const bins = 288 // five minutes each; a day with a clock change stretches them
export type Bin = {
  active: number // share of the bin, 0 to 1
  unsure?: boolean // something was in front, but nothing tells whether anyone was there
  app?: string
  title?: string | null
  remote?: string | null
  rest?: "agent_running" | "audio_playing" | "in_vr" | "idle" | "off" | "unknown"
}
export type Lane = { device: string; bins: Bin[] }
export type Said = { at: number; text: string }
export type Talk = { id: string; source: string; title: string; start: number; end: number; said: Said[] }
export type Project = { name: string; path: string | null; talks: Talk[]; said: number }
export type Room = { start: number; end: number; name: string; players: number; device: string }
export type DayStory = {
  start: number
  end: number
  lanes: Lane[]
  apps: { name: string; ms: number; unsureMs: number }[]
  unknownMs: number // nothing tells whether anyone was there, summed over devices
  said: { at: number; source: string }[]
  projects: Project[]
  quiet: number // sessions nobody typed into that day
  rooms: Room[]
  downloads: { at: number; name: string }[]
}

const rests = ["in_vr", "agent_running", "audio_playing"] as const

export function storyOf(all: Line[], date: string, devices: Set<string>): DayStory {
  const start = new Date(`${date}T00:00`).getTime()
  const end = new Date(`${addDays(date, 1)}T00:00`).getTime()
  const size = (end - start) / bins
  const list = all.filter((l) => devices.has(l.device))
  const from = (l: Line) => Date.parse(l.at)
  const to = (l: Line) => (l.end ? Date.parse(l.end) : Date.parse(l.at))
  const spread = (a: number, b: number, put: (bin: number, ms: number) => void) => {
    for (let i = Math.max(0, Math.floor((a - start) / size)); i < bins && start + i * size < b; i++) {
      const ms = Math.min(b, start + (i + 1) * size) - Math.max(a, start + i * size)
      if (ms > 0) put(i, ms)
    }
  }

  const apps = new Map<string, { name: string; ms: number; unsureMs: number }>()
  let unknownMs = 0
  const lanes: Lane[] = []
  for (const device of new Set(list.filter((l) => l.kind === "presence").map((l) => l.device))) {
    const presence = list.filter((l) => l.device === device && l.kind === "presence")
    if (presence.every((l) => l.data?.state === "unobserved")) continue
    // A window stays in front while the person is away, so its idle part does not count.
    const counted = presence.filter((l) => l.data?.state === "active" || l.data?.state === "unknown")
      .map((l) => ({ a: from(l), b: to(l), unsure: l.data?.state === "unknown" })).sort((x, y) => x.a - y.a)
    unknownMs += counted.reduce((s, c) => s + (c.unsure ? c.b - c.a : 0), 0)
    const busy = new Float64Array(bins)
    const rest = Array.from({ length: bins }, () => new Map<Bin["rest"], number>())
    for (const l of presence) {
      const state = l.data?.state
      const why = state === "idle" ? (rests.find((r) => l.data?.while?.includes(r)) ?? "idle") : state === "unknown" ? "unknown" : "off"
      spread(from(l), to(l), (i, ms) => {
        if (state === "active") busy[i] += ms
        else if (state !== "unobserved") rest[i].set(why, (rest[i].get(why) ?? 0) + ms)
      })
    }
    const front = Array.from({ length: bins }, () => new Map<string, { ms: number; line: Line }>())
    let first = 0
    for (const l of list.filter((l) => l.device === device && l.kind === "attention" && (l.data?.app ?? l.data?.app_id)).sort((a, b) => from(a) - from(b))) {
      const name = appName(l.data?.app, l.data?.app_id)
      while (first < counted.length && counted[first].b <= from(l)) first++
      for (let k = first; k < counted.length && counted[k].a < to(l); k++) {
        const { unsure } = counted[k]
        const [a, b] = [Math.max(counted[k].a, from(l)), Math.min(counted[k].b, to(l))]
        if (b <= a) continue
        // Remote time is the overview's to count: only the part the other device was active for is taken off.
        if (!l.data?.remote || unsure) {
          const use = apps.get(name.toLowerCase()) ?? { name, ms: 0, unsureMs: 0 }
          if (unsure) use.unsureMs += b - a
          else use.ms += b - a
          apps.set(name.toLowerCase(), use)
        }
        spread(a, b, (i, ms) => {
          const prior = front[i].get(name)
          front[i].set(name, { ms: (prior?.ms ?? 0) + ms, line: prior && prior.ms > ms ? prior.line : l })
        })
      }
    }
    lanes.push({
      device,
      bins: Array.from({ length: bins }, (_, i) => {
        const top = [...front[i]].sort((a, b) => b[1].ms - a[1].ms)[0]
        const why = [...rest[i]].sort((a, b) => b[1] - a[1])[0]?.[0]
        const data = top?.[1].line.data
        const active = Math.min(1, busy[i] / size)
        return { active, unsure: active === 0 && why === "unknown" && !!top, app: top?.[0], title: data?.title, remote: data?.remote && (data.remote.device_name ?? data.remote.device), rest: why }
      }),
    })
  }

  const mine = list.filter((l) => l.kind === "message" && l.data?.role === "user")
  const bySession = Map.groupBy(mine, (l) => `${l.device} ${l.source} ${l.data?.session}`)
  const projects = new Map<string, Project>()
  let quiet = 0
  for (const l of list.filter((l) => l.kind === "session")) {
    const said = (bySession.get(`${l.device} ${l.source} ${l.data?.id}`) ?? []).map((m) => ({ at: from(m), text: m.summary }))
    if (!said.length) {
      quiet++
      continue
    }
    const path = l.data?.cwd ?? null
    const name = path?.split(/[/\\]/).filter(Boolean).at(-1) ?? "未关联目录"
    const project = projects.get(name.toLowerCase()) ?? { name, path, talks: [], said: 0 }
    // An untitled session is best named by what it was asked first.
    project.talks.push({ id: `${l.device} ${l.source} ${l.data?.id}`, source: l.source, title: l.data?.title || said[0].text, start: said[0].at, end: said.at(-1)!.at, said })
    project.said += said.length
    projects.set(name.toLowerCase(), project)
  }
  for (const p of projects.values()) p.talks.sort((a, b) => a.start - b.start)

  return {
    start, end, lanes,
    unknownMs,
    quiet,
    apps: [...apps.values()].sort((a, b) => b.ms - a.ms || b.unsureMs - a.unsureMs),
    said: mine.map((l) => ({ at: from(l), source: l.source })),
    projects: [...projects.values()].sort((a, b) => b.said - a.said),
    rooms: list.filter((l) => l.kind === "room").map((l) => ({ start: from(l), end: to(l), name: l.data?.world_name ?? l.summary, players: l.data?.players ?? 0, device: l.device })),
    downloads: list.filter((l) => l.kind === "download").map((l) => ({ at: from(l), name: l.summary })),
  }
}
