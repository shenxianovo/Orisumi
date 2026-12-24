// Where every cell stands in each arrangement. One unit along x is five minutes.
import { bins, type App } from "../range"
import type { Place } from "./blocks"
import type { Cell, Lane, Session } from "./model"

export const D = 5, H = 4.4, BED = 0.62
export const lane0 = 7.8, pitch = 3.6

// An open lane has a row for every session, unless one was over before the next began: then they share it.
const rows = { own: 2.5, sent: 1.7, edge: 0.7 }
export type Row = { z: number; sent: boolean; sessions: Session[] }
export type Slot = { a: number; b: number; rows?: Row[] } // from one edge to the other
export function slotsOf(lanes: Lane[], open: string | undefined): Slot[] {
  let z = lane0 - pitch / 2
  return lanes.map((lane) => {
    const a = z
    if (lane.key !== open || !lane.sessions.length) return { a, b: (z += pitch) }
    z += rows.edge
    const own = [false, true].flatMap((sent) => pack(lane.sessions.filter((s) => s.sent === sent)).map((sessions): Row => {
      const deep = sent ? rows.sent : rows.own
      return { z: (z += deep) - deep / 2, sent, sessions }
    }))
    return { a, b: (z += rows.edge), rows: own }
  })
}
function pack(sessions: Session[]) {
  const out: Session[][] = []
  for (const s of sessions) { const row = out.find((r) => r.at(-1)!.bins.at(-1)! + 1 < s.bins[0]); if (row) row.push(s); else out.push([s]) }
  return out
}
// The stretches one was at work or spoken to, with no more than twenty minutes in between.
export function burstsOf({ bins }: Session) {
  const out: { a: number; b: number }[] = []
  for (const bin of bins) { const last = out.at(-1); if (last && bin - last.b < 5) last.b = bin + 1; else out.push({ a: bin, b: bin + 1 }) }
  return out
}
const gap = 0.06

// A phone is a container of half the height. Low and only dots where nothing tells whether anyone was there.
const faint = 0.26
export const heightOf = (c: Cell, h = H) => (c.phone ? 0.5 : 1) * (c.kind === "unsure" ? h * 0.4 : h * (0.4 + 0.6 * Math.round(c.share * 4) / 4))
export const topOf = (c: Cell, h = H, bed = BED): number => (c.under ? topOf(c.under, h, bed) + 0.08 : bed) + heightOf(c, h)

const inRow = (c: Cell, h: number, bed: number) => ({
  x: c.bin + 0.5 + (c.left ? 0 : gap / 2) - (c.right ? 0 : gap / 2), w: 1 - (c.left ? 0 : gap) - (c.right ? 0 : gap),
  y: topOf(c, h, bed) - heightOf(c, h), h: heightOf(c, h), left: c.left, right: c.right, run: c.run, solid: c.kind === "unsure" ? faint : 1,
})

// Days gone by stand behind the one shown; later ones leave towards the viewer.
export const rowBehind = (k: number) => (k === 0 ? 0 : -19 - (k - 1) * 7.6)

export const dayPlaces = (cells: Cell[], index: number): Place[] => cells.map((c) => {
  const k = index - c.day
  return { ...inRow(c, H, BED), z: k < 0 ? 36 : rowBehind(k), d: k ? 4 : D, delay: c.bin / bins, hide: k < 0, when: k ? undefined : c.bin }
})

export const rowPitch = 9
export const rowOf = (day: number, days: number) => -(days - 1 - day) * rowPitch
export const monthPlaces = (cells: Cell[], days: number): Place[] => cells.map((c) => ({ ...inRow(c, 2.6, 0.3), z: rowOf(c.day, days), d: 5.8, delay: c.bin / bins }))

// Containers sorted by app: a layer of twelve is one hour, so a pile is as high as the app was used.
export type Pile = { app: string; ms: number; sure: boolean; count: number; x: number; top: number }
const pileStep = 13
const box = { w: 2.5, h: 0.92, d: 2.5 }

export function pilePlaces(cells: Cell[], apps: App[], show = 12): { places: Place[]; piles: Pile[]; spare: { app: string; place: Place }[] } {
  const shown = apps.filter((a) => a.ms >= 150_000).slice(0, show)
  const piles = shown.map((a, i): Pile => {
    const count = Math.round(a.ms / 300_000)
    return { app: a.name, ms: a.ms, sure: a.sure, count, x: (i - (shown.length - 1) / 2) * pileStep, top: Math.ceil(count / 12) * box.h }
  })
  const by = new Map(piles.map((p) => [p.app.toLowerCase(), { pile: p, used: 0 }]))
  const slot = (p: Pile, i: number): Place => {
    const [q, layer] = [i % 12, Math.floor(i / 12)]
    return { x: p.x + (q % 4 - 1.5) * (box.w + 0.1), z: (Math.floor(q / 4) - 1) * (box.d + 0.1), y: layer * box.h, ...box, h: box.h - 0.05, solid: p.sure ? 1 : faint, delay: Math.min(1, layer / 60) }
  }
  const places = cells.map((c): Place => {
    const spot = by.get(c.app.toLowerCase())
    // Cells whose app was in front longest hold minutes of others too, so a pile takes as many as its hours need.
    if (!spot || spot.pile.sure === (c.kind === "unsure") || spot.used >= spot.pile.count) return { x: c.bin, y: 0, z: 0, w: 1, h: 0, d: 1, hide: true }
    return slot(spot.pile, spot.used++)
  })
  const spare = [...by.values()].flatMap(({ pile, used }) => Array.from({ length: Math.max(0, pile.count - used) }, (_, i) => ({ app: pile.app, place: slot(pile, used + i) })))
  return { places, piles, spare }
}
