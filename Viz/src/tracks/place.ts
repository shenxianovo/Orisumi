import { duration } from "../data"
import { track, type Rec } from "./track"

// Where the phone was. What lies between two of them was spent on the way, or nothing tells.
const told = (r: Rec): Rec => ({ ...r, note: duration(r.end! - r.at) })
export const place = track({
  key: "place", name: "地点", paint: "#b07d4f", unit: "处",
  shape: { block: (r) => ({ tint: "#efe3d3", glass: true, names: [r.text] }) },
  part: told,
})

export type Stay = { id: string; at: number; end: number; text: string }
export const stayOf = (stay: Stay) => told({ ...stay, key: place.key, label: place.name, note: "" })
