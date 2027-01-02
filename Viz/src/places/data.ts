// Where one was, as the server worked it out of the fixes, and the same cut into the blocks the map is built of.
import { keepPreviousData, useQuery, useQueryClient } from "@tanstack/react-query"
import { get } from "../api"
import { thisDay } from "../data"
import { bins, type Day } from "../range"

export type LatLon = { lat: number; lon: number }
export type Place = LatLon & { id: number; name: string; given: boolean }
export type Stay = { place: number; a: number; b: number }
export type Way = (LatLon & { at: number })[] // without a gap in it, and with the stays it joins at its ends
export type Places = { writable: boolean; places: Place[]; stays: Stay[]; ways: Way[] }
export type MapSheet = { key: string; kind: "wide" | "city" | "street"; e: number; n: number; w: number; d: number; version: number }
export type Maps = { sheets: MapSheet[]; progress: number | null; error: string | null }

const minute = 60_000
export function usePlaces(from: string | undefined, to: string | undefined) {
  const live = !!to && to >= thisDay()
  return useQuery({
    queryKey: ["places", from, to], enabled: !!from && !!to, queryFn: ({ signal }) => get<Places>("places", { from: from!, to: to! }, signal),
    staleTime: (live ? 1 : 10) * minute, refetchInterval: live && 2 * minute, placeholderData: keepPreviousData,
  })
}
// A map that is missing, or that failed to come, is fetched by being asked for.
export const useMaps = () => useQuery({ queryKey: ["map"], queryFn: ({ signal }) => get<Maps>("map", {}, signal), staleTime: minute, refetchInterval: (q) => (q.state.data?.progress != null ? 1500 : 2 * minute) })

export function useRename() {
  const client = useQueryClient()
  return async ({ lat, lon }: LatLon, text: string) => {
    await get("places", {}, undefined, { text, lat, lon })
    // The days carry the names as well, but nobody waits for them here.
    for (const key of ["range", "today"]) void client.invalidateQueries({ queryKey: [key] })
    await client.invalidateQueries({ queryKey: ["places"] })
  }
}

const earth = 6_378_137, rad = Math.PI / 180, level = 30.4 // the latitude at which a metre on the plane is one on the ground
export const metres = (a: LatLon, b: LatLon) => {
  const s = Math.sin(((b.lat - a.lat) * rad) / 2) ** 2 + Math.cos(a.lat * rad) * Math.cos(b.lat * rad) * Math.sin(((b.lon - a.lon) * rad) / 2) ** 2
  return 12_742_000 * Math.asin(Math.sqrt(s))
}
// Every sheet lies on one plane: that of the tiles it was made from, measured in metres.
const k = earth * Math.cos(level * rad)
export const en = ({ lat, lon }: LatLon) => ({ e: k * lon * rad, n: k * Math.asinh(Math.tan(lat * rad)) })
// How long a metre of the plane is on the ground there.
export const ground = (n: number) => 1 / Math.cosh(n / k) / Math.cos(level * rad)

export const km = (d: number) => (d >= 995 ? `${d < 9950 ? (d / 1000).toFixed(1).replace(/\.0$/, "") : Math.round(d / 1000).toLocaleString("en")} km` : `${Math.round(d / 10) * 10} m`)

// A few minutes: where they were spent and what on. Where nothing tells, it is still where one was last.
export type Cell = LatLon & { at: number; bin: number; day: Day; known: boolean; place?: number; app: string; asleep: boolean }
export type Sum = Place & { area: string; ms: number; cells: number[]; used: Map<string, number>; asleep: number; idle: number }
export type Source = {
  key: string // another one is another time
  daily: boolean
  places: (Place & { area: string })[]; stays: Stay[]; ways: Way[]
  cells: Cell[]; size: number // in bins
  from: number; to: number
  sums: Sum[]; away: number; unknown: number // milliseconds on the way, and of which nothing tells
}

// The part of a way that was gone between two times.
export function clip(way: Way, a: number, b: number): Way {
  const at = (t: number) => {
    const j = Math.max(1, way.findIndex((p) => p.at >= t)), [p, q] = [way[j - 1], way[j]], k = q.at > p.at ? (t - p.at) / (q.at - p.at) : 0
    return { at: t, lat: p.lat + (q.lat - p.lat) * k, lon: p.lon + (q.lon - p.lon) * k }
  }
  const [from, to] = [Math.max(a, way[0].at), Math.min(b, way.at(-1)!.at)]
  return from < to ? [at(from), ...way.filter((p) => p.at > from && p.at < to), at(to)] : []
}

export function sourceOf(key: string, days: Day[], all: Places, area: (p: LatLon) => string, daily: boolean): Source | undefined {
  const [from, to] = [days[0].start, days.at(-1)!.end], { places } = all
  const stays = all.stays.filter((s) => s.a < to && s.b > from), ways = all.ways.map((w) => clip(w, from, to)).filter((w) => w.length)
  const size = daily ? 1 : 12, cells: Cell[] = [], sums = new Map<number, Sum>(places.map((p) => [p.id, { ...p, area: area(p), ms: 0, cells: [], used: new Map(), asleep: 0, idle: 0 }]))
  const where = new Map(places.map((p) => [p.id, p])), known = [...stays.map((s) => s.b), ...ways.map((w) => w.at(-1)!.at)], longest = new Map<number, [cell: number, ms: number]>()
  const end = Math.max(...known), start = Math.min(...stays.map((s) => s.a), ...ways.map((w) => w[0].at))
  let s = 0, w = 0, last: LatLon | undefined, away = 0, unknown = 0
  for (const d of days) {
    const step = (d.end - d.start) / bins, now = Math.min(d.end, d.start + d.last * step)
    for (const v of ways) away += Math.max(0, Math.min(v.at(-1)!.at, now) - Math.max(v[0].at, d.start))
    for (let i = 0; i < d.last; i += size) {
      const a = d.start + i * step, b = a + size * step
      while (s < stays.length && stays[s].b <= a) s++
      while (w < ways.length && ways[w].at(-1)!.at <= a) w++
      // From the first that is known to the last.
      if (b <= start || a >= end) continue
      // A block is where most of it was spent, but what was done there is counted by the minute.
      let place: number | undefined, way: LatLon | undefined, most = 0
      for (let n = s; n < stays.length && stays[n].a < b; n++) {
        const v = stays[n], sum = sums.get(v.place)!, ms = Math.min(v.b, b, now) - Math.max(v.a, a)
        if (ms <= 0) continue
        sum.ms += ms
        if (ms > most) [place, most] = [v.place, ms]
        if (ms > (longest.get(v.place)?.[1] ?? 0)) longest.set(v.place, [cells.length, ms])
        for (let m = i; m < Math.min(d.last, i + size); m++) {
          const from = d.start + m * step, part = Math.min(v.b, from + step) - Math.max(v.a, from), used = [...(d.used[m] ?? [])]
          if (part <= 0) continue
          if (used.some(([, n]) => n > step * 0.15)) for (const [app, n] of used) sum.used.set(app, (sum.used.get(app) ?? 0) + (n * part) / step)
          else if (d.states[m] === "sleep") sum.asleep += part
          else sum.idle += part
        }
      }
      for (let n = w; n < ways.length && ways[n][0].at < b; n++) {
        const v = clip(ways[n], a, b), ms = v.length ? v.at(-1)!.at - v[0].at : 0
        if (ms > most) [place, way, most] = [undefined, clip(v, v[0].at + ms / 2, v.at(-1)!.at)[0], ms]
      }
      const spot = way ?? (place === undefined ? last : where.get(place)) ?? ways[w]?.[0] ?? where.get(stays[s]?.place)
      if (!spot) continue
      last = spot
      const used = new Map<string, number>()
      for (let n = i; n < Math.min(d.last, i + size); n++) for (const [app, ms] of d.used[n] ?? []) used.set(app, (used.get(app) ?? 0) + ms)
      const top = [...used].sort((x, y) => y[1] - x[1])[0], states = d.states.slice(i, i + size)
      if (place !== undefined) sums.get(place)!.cells.push(cells.length)
      cells.push({ at: a + (size * step) / 2, bin: i, day: d, lat: spot.lat, lon: spot.lon, place, known: most > 0, app: top && top[1] > step * size * 0.15 ? top[0] : "", asleep: states.filter((v) => v === "sleep").length > states.length / 2 })
    }
    unknown += now - d.start
  }
  if (!cells.length) return
  const own = [...sums.values()].filter((p) => p.ms > 0).sort((a, b) => b.ms - a.ms), half = (size * (days[0].end - days[0].start)) / bins / 2
  // Where one was too short to have most of any block, it gets the one it had most of, if that can be spared.
  for (const p of own) if (!p.cells.length) {
    const i = longest.get(p.id)![0], c = cells[i], was = c.place === undefined ? undefined : sums.get(c.place)
    if (was && was.cells.length < 2) continue
    if (was) was.cells = was.cells.filter((n) => n !== i)
    Object.assign(c, { place: p.id, lat: p.lat, lon: p.lon }); p.cells = [i]
  }
  return { key, daily, places: [...sums.values()], stays, ways, cells, size, from: cells[0].at - half, to: cells.at(-1)!.at + half, sums: own, away, unknown: Math.max(0, unknown - away - own.reduce((n, p) => n + p.ms, 0)) }
}

// Columns that would stand in each other become one.
export type Pile = { key: string; ids: number[]; name: string; more: string; x: number; z: number; ms: number; cells: number[] }
export function gather(list: (Sum & { x: number; z: number })[], all: Sum[], daily: boolean): Pile[] {
  const wide = daily ? 11.5 : 16.5, deep = daily ? 16.2 : 18.9
  const groups = list.map((p) => ({ x: p.x, z: p.z, ms: p.ms, of: [p] }))
  for (;;) {
    let best: [number, number] | undefined, near = 1
    for (let i = 0; i < groups.length; i++) for (let j = i + 1; j < groups.length; j++) {
      const d = Math.max(Math.abs(groups[i].x - groups[j].x) / wide, Math.abs(groups[i].z - groups[j].z) / deep)
      if (d < near) [near, best] = [d, [i, j]]
    }
    if (!best) break
    const [a, b] = best.map((i) => groups[i]), ms = a.ms + b.ms || 1
    groups.splice(best[1], 1)
    groups[best[0]] = { x: (a.x * a.ms + b.x * b.ms) / ms, z: (a.z * a.ms + b.z * b.ms) / ms, ms, of: [...a.of, ...b.of] }
  }
  return groups.map((g) => {
    const of = g.of.sort((a, b) => b.ms - a.ms), areas = [...new Set(of.map((p) => p.area))]
    const name = of.length === 1 ? of[0].name : areas.length > 1 ? `${areas.slice(0, 2).join("、")}${areas.length > 2 ? "…" : ""}`
      : areas[0] && of.length === all.filter((p) => p.area === areas[0]).length ? areas[0] : `${of[0].name}一带`
    return { key: of.map((p) => p.id).sort((a, b) => a - b).join("+"), ids: of.map((p) => p.id), name, more: of.length > 1 ? `${of.length} 处` : "", x: g.x, z: g.z, ms: g.ms, cells: of.flatMap((p) => p.cells).sort((a, b) => a - b) }
  })
}
