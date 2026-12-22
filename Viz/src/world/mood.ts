// Light by the hour. From six to six it is day: long shadows first, plain light, an orange evening.
// Then the lamps are on, and white models stand on a black floor.
import { Color } from "three"

type Key = { sun: string; power: number; turn: number; lift: number; sky: string; fill: number; room: number; back: string }

const light: (Key & { at: number })[] = [
  { at: 6, sun: "#ffc6a0", power: 3.1, turn: -64, lift: 20, sky: "#cdd6ee", fill: 0.5, room: 0.24, back: "#e2e0e2" },
  { at: 8, sun: "#ffe7cd", power: 2.7, turn: -58, lift: 30, sky: "#d8e2f4", fill: 0.55, room: 0.38, back: "#e3e4e6" },
  { at: 11, sun: "#fff8f0", power: 2.9, turn: -44, lift: 46, sky: "#dfe8f6", fill: 0.5, room: 0.42, back: "#e9ebed" },
  { at: 15, sun: "#fff4e6", power: 2.85, turn: -26, lift: 44, sky: "#dfe8f6", fill: 0.5, room: 0.42, back: "#e9eaec" },
  { at: 18, sun: "#ffa66c", power: 3.3, turn: 24, lift: 18, sky: "#cfcbe4", fill: 0.46, room: 0.2, back: "#e2dad6" },
]
const dark: Key = { sun: "#f1eff6", power: 1.55, turn: -40, lift: 44, sky: "#8f8c9c", fill: 0.13, room: 0.1, back: "#050305" }

export const isNight = (hour: number) => hour < 6 || hour >= 18
type Mood = { sun: Color; power: number; turn: number; lift: number; sky: Color; fill: number; room: number; back: Color }

const mix = (a: Mood, b: Mood, t: number): Mood => {
  const n = (k: "power" | "turn" | "lift" | "fill" | "room") => a[k] + (b[k] - a[k]) * t
  return { sun: a.sun.clone().lerp(b.sun, t), sky: a.sky.clone().lerp(b.sky, t), back: a.back.clone().lerp(b.back, t), power: n("power"), turn: n("turn"), lift: n("lift"), fill: n("fill"), room: n("room") }
}
const of = (k: Key): Mood => ({ ...k, sun: new Color(k.sun), sky: new Color(k.sky), back: new Color(k.back) })
const [day, night] = [light.map((k) => ({ at: k.at, mood: of(k) })), of(dark)]

// `lamps` says how far they are on; that takes a moment and not an hour, so no hour is spent in between.
export function moodAt(hour: number, lamps: number): Mood {
  const h = Math.min(18, Math.max(6, hour))
  const i = Math.max(1, day.findIndex((k) => h <= k.at))
  const [a, b] = [day[i - 1], day[i]]
  return mix(mix(a.mood, b.mood, (h - a.at) / (b.at - a.at)), night, lamps)
}
