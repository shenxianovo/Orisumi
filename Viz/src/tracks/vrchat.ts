import { duration } from "../data"
import { track, words, type Rec } from "./track"

// Who else was in a room, and when. Some come and go.
type Guest = { name: string; a: number; b: number }
type Visit = { guests: Guest[]; players?: number } // how many there were, where nobody's name is known

export type Room = Visit & { id: string; at: number; end: number; text: string }
const together = (guests: Guest[]) => (guests.length ? `和 ${[...new Set(guests.map((g) => g.name))].join("、")}` : "")
const told = (r: Rec<Visit>): Rec<Visit> => ({ ...r, note: words(duration(r.end! - r.at), together(r.more!.guests) || (r.more!.players ? `同场 ${r.more!.players} 人` : "")) })

export const vrchat = track<Visit>({
  key: "vrchat", name: "VRChat", paint: "#1d3f73", unit: "条",
  shape: { block: (r) => ({ tint: "#cfe0ff", glass: true, names: [r.text] }) },
  // Who was there then. How many there were is told of the whole visit only.
  part: (r) => told({ ...r, more: { guests: r.more!.guests.filter((g) => g.a < r.end! && g.b > r.at) } }),
  app: { name: /^vrchat$/i, says: (r, ms) => words(r.text, together(r.more!.guests.filter((g) => g.a <= ms && g.b > ms))) },
})

export const roomOf = ({ guests, players, ...room }: Room) =>
  told({ ...room, key: vrchat.key, label: vrchat.name, note: "", more: { guests, players } })
