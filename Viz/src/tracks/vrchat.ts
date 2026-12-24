import { duration } from "../data"
import { recordOf, track, words, type EventLine, type Rec } from "./track"

type Line = EventLine<{ world_name?: string | null; players?: number; instance?: string; player_name?: string }>
// Who else was in a room, and when. Some come and go.
type Guest = { name: string; a: number; b: number }
type Visit = { guests: Guest[]; players?: number } // how many there were, where nobody's name is known

const self = { key: "vrchat", name: "VRChat" }
const together = (guests: Guest[]) => (guests.length ? `和 ${[...new Set(guests.map((g) => g.name))].join("、")}` : "")
const told = (r: Rec<Visit>): Rec<Visit> => ({ ...r, note: words(duration(r.end! - r.at), together(r.more!.guests) || (r.more!.players ? `同场 ${r.more!.players} 人` : "")) })

export const vrchat = track<Visit>({
  ...self, paint: "#1d3f73", unit: "条",
  shape: { block: (r) => ({ tint: "#cfe0ff", glass: true, names: [r.text] }) },
  reads: { vrchat: ["room", "player"] },
  records: (lines: Line[]) => {
    const met = lines.filter((l) => l.kind === "player" && l.data?.player_name)
    return lines.filter((l) => l.kind === "room").map((l) => {
      const at = Date.parse(l.at), end = Date.parse(l.end ?? l.at)
      const guests = met.filter((p) => p.device === l.device && p.data?.instance === l.data?.instance).map((p) => ({ name: p.data!.player_name!, a: Date.parse(p.at), b: Date.parse(p.end ?? p.at) }))
      return told({ ...recordOf<Visit>(self, l, l.data?.world_name ?? l.summary), end, more: { guests: guests.filter((g) => g.a < end && g.b > at), players: l.data?.players } })
    })
  },
  // Who was there then. How many there were is told of the whole visit only.
  part: (r) => told({ ...r, more: { guests: r.more!.guests.filter((g) => g.a < r.end! && g.b > r.at) } }),
  app: { name: /^vrchat$/i, says: (r, ms) => words(r.text, together(r.more!.guests.filter((g) => g.a <= ms && g.b > ms))) },
})
