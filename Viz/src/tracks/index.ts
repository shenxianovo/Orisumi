// All tracks, in the order their lanes lie in. A new source is a file beside this one and a place in this list.
import { agents } from "./agents"
import { bilibili } from "./bilibili"
import { browser, visits } from "./browser"
import { liked } from "./liked"
import type { EventLine, Rec, Track } from "./track"
import { valorant } from "./valorant"
import { vrchat } from "./vrchat"
import { x } from "./x"

export const tracks: Track[] = [...agents, x, bilibili, vrchat, valorant, browser, liked]

const known = new Map([...tracks, visits].map((t) => [t.key, t]))
export const trackOf = (key: string): Track => known.get(key)!
export const trackPaints = new Map(tracks.flatMap(({ key, paint }) => (paint ? [[key, paint]] : [])))
export const timed = (r: Rec) => !trackOf(r.key).untimed

const reads = tracks.flatMap((t) => Object.entries(t.reads ?? {}))
export const asked = { sources: [...new Set(reads.map(([source]) => source))], kinds: [...new Set(reads.flatMap(([, kinds]) => kinds))] }

// Hands every line to the tracks that read it. Sources may have kinds of the same name.
export function gather() {
  const lists = new Map(tracks.map((t) => [t, [] as EventLine<never>[]]))
  return {
    take(l: EventLine) { for (const [t, list] of lists) if (t.reads?.[l.source]?.includes(l.kind)) list.push(l as EventLine<never>) },
    records: () => [...lists].flatMap(([t, list]) => t.records?.(list) ?? []),
  }
}

// What a day that lasts from `start` to `end` has of one.
export function within(r: Rec, start: number, end: number): Rec | undefined {
  const { part } = trackOf(r.key), until = r.end ?? r.at
  const [a, b] = [Math.max(r.at, start), Math.min(until, end)], begun = r.at >= start && r.at < end
  if (!begun && (!part || a >= b)) return
  return !part || (a === r.at && b === until) ? r : part({ ...r, id: `${r.id} ${a}`, at: a, end: b })
}
