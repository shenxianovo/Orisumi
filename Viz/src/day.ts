// One day in detail: what was in front on each device, the pulse, the night, and every record.
import { each } from "./api"
import { startOfDay, addDays } from "./data"
import { add, appKey, appSpans, bins, collect, eventsUrl, hostOf, nightOf, readSaid, type Night } from "./range"
import { recordKinds, recordOf, type EventLine, type Rec } from "./records"

export type Bin = {
  active: number // share of the bin, 0 to 1
  unsure: boolean // something was in front, but nothing tells whether anyone was there
  app?: string
  title?: string | null
  remote?: string
  rest?: "agent_running" | "audio_playing" | "in_vr" | "idle" | "off" | "unknown"
}
export type Lane = { device: string; bins: Bin[] }
export type Pulse = { min: number; mean: number; max: number }
export type DayDetail = {
  start: number
  end: number
  lanes: Lane[]
  used: Map<string, number>[] // milliseconds per app and bin, each app counted once when several computers had it
  heart: (Pulse | undefined)[] // per bin; a gap may also be a band that has not synced yet
  stages: Night
  records: Rec[]
  visits: { at: number; host: string }[]
}

const kinds = ["presence", "attention", "visit", "heart_rate", "sleep", ...recordKinds]
const rests = ["in_vr", "agent_running", "audio_playing"] as const

export async function readDay(date: string, names: Map<string, string>, signal?: AbortSignal): Promise<DayDetail> {
  const all: EventLine[] = []
  const [said] = await Promise.all([readSaid(date, date, signal), each<EventLine>(eventsUrl(date, date, kinds), (l) => all.push(l), signal)])
  const start = startOfDay(date)
  const end = startOfDay(addDays(date, 1))
  const size = (end - start) / bins
  const from = (l: EventLine) => Date.parse(l.at)
  const to = (l: EventLine) => Date.parse(l.end ?? l.at)
  const spread = (a: number, b: number, put: (bin: number, ms: number) => void) => {
    for (let i = Math.max(0, Math.floor((a - start) / size)); i < bins && start + i * size < b; i++) {
      const ms = Math.min(b, start + (i + 1) * size) - Math.max(a, start + i * size)
      if (ms > 0) put(i, ms)
    }
  }

  const { uses, take, called } = collect(names)
  for (const l of all) if (l.kind === "presence" || l.kind === "attention") take(l)
  const used = Array.from({ length: bins }, () => new Map<string, number>())
  for (const [app, spans] of appSpans(uses, called)) for (const [a, b] of spans) spread(a, b, (i, ms) => add(used[i], app, ms))

  const lanes: Lane[] = []
  for (const [device, list] of Map.groupBy(all.filter((l) => l.kind === "presence" || l.kind === "attention"), (l) => l.device)) {
    const presence = list.filter((l) => l.kind === "presence")
    if (presence.every((l) => l.data?.state === "unobserved")) continue
    const counted = presence.filter((l) => l.data?.state === "active" || l.data?.state === "unknown").map((l) => ({ a: from(l), b: to(l) }))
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
    const front = Array.from({ length: bins }, () => new Map<string, { ms: number; line: EventLine }>())
    let first = 0
    for (const l of list.filter((l) => l.kind === "attention" && (l.data?.app ?? l.data?.app_id))) {
      const name = called(appKey(l))
      while (first < counted.length && counted[first].b <= from(l)) first++
      // A window stays in front while the person is away, so its idle part does not count.
      for (let k = first; k < counted.length && counted[k].a < to(l); k++) {
        spread(Math.max(counted[k].a, from(l)), Math.min(counted[k].b, to(l)), (i, ms) => {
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
        return {
          active, unsure: active === 0 && why === "unknown" && !!top, app: top?.[0], title: data?.title, rest: why,
          remote: data?.remote ? (data.remote.device_name ?? data.remote.device).replace(/\.local$/, "") : undefined,
        }
      }),
    })
  }

  const beats = Array.from({ length: bins }, () => [] as number[])
  for (const l of all) if (l.kind === "heart_rate" && l.data?.value?.bpm) beats[Math.min(bins - 1, Math.floor((from(l) - start) / size))]?.push(l.data.value.bpm)
  return {
    start, end, lanes, used,
    heart: beats.map((b) => (b.length ? { min: Math.min(...b), mean: b.reduce((s, v) => s + v, 0) / b.length, max: Math.max(...b) } : undefined)),
    stages: all.filter((l) => l.kind === "sleep").flatMap(nightOf).filter((s) => s.end > start && s.start < end)
      .map((s) => ({ ...s, start: Math.max(s.start, start), end: Math.min(s.end, end) })),
    records: [...said, ...all.flatMap((l) => recordOf(l) ?? [])].sort((a, b) => a.at - b.at),
    visits: all.flatMap((l) => {
      const host = l.kind === "visit" && l.data?.url ? hostOf(l.data.url) : undefined
      return host ? [{ at: from(l), host }] : []
    }),
  }
}
