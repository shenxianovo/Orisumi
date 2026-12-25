// Nine tenths of the world is white, grey and graphite. Yellow means the person: now, what they said, what they point at.

export const you = "#f7d800"
export const day = {
  ink: "#23262b", soft: "#7b8188", belt: "#c6cacd", lane: "#aab0b6", ghost: "#23262b", plate: "#eef0f1", dark: "#34383e", rail: "#a3a8ae", other: "#b9bfc5",
  heart: "#ff4a26", stress: "#2f9e57", oxygen: "#9a5fe0", crate: "#f4f6f7", steel: "#aeb4b8",
  deep: "#1e3f9e", rem: "#5f8df0", light: "#a9c2f2", plain: "#8ea9e8", wall: "#c9ced6",
}
// What nothing is known of, or not for certain.
export const dotted = (color: string, step: number) => `radial-gradient(circle, ${color} ${step * 0.18}px, transparent ${step * 0.18 + 0.4}px) 0 0 / ${step}px ${step}px`
// Industrial paints, in the order apps are used most.
const paints = ["#ff5a2b", "#2f3338", "#16a3a0", "#f6f8fa", "#2f5fe8", "#8d72e8", "#8a9aa8", "#d3457e"]

export type Colors = Map<string, string> // by the app's name in lower case

// Each keeps its paint for as long as it is among the first ones; whoever moves up gets one that has become free.
export function paintsOf(apps: { name: string }[], given: Colors, order = paints): Colors {
  const names = apps.slice(0, order.length).map((a) => a.name.toLowerCase())
  const kept = names.flatMap((n) => given.get(n) ?? [])
  const free = order.filter((p) => !kept.includes(p))
  return new Map(names.map((n) => [n, given.get(n) ?? free.shift()!]))
}

// Kept between visits, or the ranking would hand them out anew every morning.
const place = "orisumi.paints"
export function givenPaints(key = place, order = paints): Colors {
  try { return new Map(Object.entries(JSON.parse(localStorage.getItem(key) ?? "{}") as Record<string, string>).filter(([, p]) => order.includes(p))) } catch { return new Map() }
}
export const keepPaints = (colors: Colors, key = place) => localStorage.setItem(key, JSON.stringify(Object.fromEntries(colors)))
