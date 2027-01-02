// All tracks, in the order their lanes lie in.
import { get } from "../api"
import { agents } from "./agents"
import { bilibili } from "./bilibili"
import { browser, visits } from "./browser"
import { liked } from "./liked"
import { place, stayOf, type Stay } from "./place"
import type { Rec, Track } from "./track"
import { matchOf, valorant, type Game } from "./valorant"
import { roomOf, vrchat, type Room } from "./vrchat"
import { x } from "./x"

export const tracks: Track[] = [place, ...agents, x, bilibili, vrchat, valorant, browser, liked]

const known = new Map([...tracks, visits].map((t) => [t.key, t]))
export const trackOf = (key: string): Track => known.get(key)!
export const trackPaints = new Map(tracks.flatMap(({ key, paint }) => (paint ? [[key, paint]] : [])))
export const timed = (r: Rec) => !trackOf(r.key).untimed

type Point = Pick<Rec, "id" | "at" | "text" | "note" | "url" | "of" | "after" | "phone">
type Lanes = { places: Stay[]; x: Point[]; bilibili: Point[]; rooms: Room[]; matches: Game[]; browser: Point[]; liked: Point[] }

export async function readTracks(from: string, to: string, signal?: AbortSignal): Promise<Rec[]> {
  const lanes = await get<Lanes>("tracks", { from, to }, signal)
  const on = ({ key, name }: Track, points: Point[]) => points.map((p) => ({ ...p, key, label: name }))
  return [
    ...lanes.places.map(stayOf), ...on(x, lanes.x), ...on(bilibili, lanes.bilibili), ...lanes.rooms.map(roomOf), ...lanes.matches.map(matchOf),
    ...on(browser, lanes.browser), ...on(liked, lanes.liked),
  ]
}

type Sites = Record<string, Record<string, Record<string, number>>>

export async function readSites(from: string, to: string, signal?: AbortSignal): Promise<Map<string, Map<string, Map<string, number>>>> {
  const sites = await get<Sites>("sites", { from, to }, signal)
  return new Map(Object.entries(sites).map(([date, day]) => [date,
    new Map(Object.entries(day).map(([browser, counts]) => [browser, new Map(Object.entries(counts))])),
  ]))
}

export const readVisits = (from: string, to: string, browser: string, host: string, signal?: AbortSignal) =>
  get<Rec[]>("visits", { from, to, browser, host }, signal)

// What a day that lasts from `start` to `end` has of one.
export function within(r: Rec, start: number, end: number): Rec | undefined {
  const { part } = trackOf(r.key), until = r.end ?? r.at
  const [a, b] = [Math.max(r.at, start), Math.min(until, end)], begun = r.at >= start && r.at < end
  if (!begun && (!part || a >= b)) return
  return !part || (a === r.at && b === until) ? r : part({ ...r, id: `${r.id} ${a}`, at: a, end: b })
}
