// Everything that stands around the line of one day: keys on the roofs, lanes in front, the pulse, stress and blood oxygen behind, the night below,
// and what grows where no device was in use.
import {
  BackSide, BoxGeometry, CatmullRomCurve3, Color, Group, MathUtils, Matrix4, Mesh, MeshStandardMaterial, SphereGeometry, TubeGeometry, Vector3, type InstancedMesh, type IUniform,
} from "three"
import { bins, runs, type Day } from "../range"
import { lay, type TrackSound } from "../sound"
import { timed, trackOf } from "../tracks"
import type { Block, Rec } from "../tracks/track"
import { Blocks, type Place } from "./blocks"
import { crowd, type Models } from "./gantry"
import { burstsOf, D, lane0, pitch, slotsOf, topOf, type Row, type Slot } from "./layouts"
import { before, type Cell, type Curve, type Detail, type Lane, type Session } from "./model"
import { day as tone, you } from "./paint"
import type { Label } from "./text"

type Spot = { min: Vector3; max: Vector3; record?: Rec; session?: Session; lane: Lane }
export type Rest = { a: number; b: number; asleep: boolean } // no device in use, from one bin to another
type Token = { model: string; x: number; y: number; z: number; from?: number; when: number; size: number; turn: number; record?: Rec }
type Night = { a: number; b: number }
type About = { day: Day; detail: Detail; bin: (ms: number) => number; now: number; home: number; floor: Pile }

// Above the roofs, one over the other on the same poles; models/build.py has the same heights. `gap` is how many bins may be missing
// between two that belong together, `frame` how much is seen of what is around one, from where to where.
type Look = { z: number; y: (v: number) => number; marks: number[]; tint: string; gap: number; frame: [number, number]; unit?: string }
export const curves: Record<Curve, Look> = {
  pulse: { z: -6.4, y: (bpm) => 8.4 + (bpm - 40) * 0.1, marks: [60, 90, 120], tint: tone.heart, gap: 0, frame: [4, 17] },
  stress: { z: -7.2, y: (v) => 16.8 + v * 0.09, marks: [20, 40], tint: tone.stress, gap: 5, frame: [7, 21] },
  oxygen: { z: -7.2, y: (v) => 20.9 + (v - 90) * 0.2, marks: [95, 100], tint: tone.oxygen, gap: 5, frame: [9, 24], unit: "%" },
}
export const curveKinds = Object.keys(curves) as Curve[]
const depth: Record<string, number> = { deep: 3.6, light: 2.1, asleep: 2.1, rem: 1.1, awake: 0.12 }
const trench = 7
const top = 0.24 // of a lane's belt
const tall = 1.5 // a block on it
// The same day grows the same grass every time.
const dice = (n: number) => { const s = Math.sin(n * 127.1 + 311.7) * 43758.5453; return s - Math.floor(s) }

// Steps a minute, evened out over a few: a walk is one swell of a line, not a comb.
function even(steps: Float32Array) {
  const near = Array.from({ length: 17 }, (_, i) => Math.exp(-((i - 8) ** 2) / 14)), all = near.reduce((a, b) => a + b)
  const list = Array.from(steps, (_, m) => near.reduce((n, k, i) => n + k * (steps[m + i - 8] ?? 0), 0) / all)
  return (bin: number) => { const m = Math.floor(bin * 5 - 0.5), f = bin * 5 - 0.5 - m; return MathUtils.lerp(list[m] ?? 0, list[m + 1] ?? 0, f) }
}

// A line as if drawn with a brush: the faster one walks, the harder it is pressed. It grows up and down only, or it would lean over
// where it is steep, and from the side it is hardly any deeper.
const thin = 0.13
function stroke(line: Vector3[], pace?: (bin: number) => number) {
  const curve = new CatmullRomCurve3(line, false, "catmullrom", 0.2), long = line.length * (pace ? 8 : 4), round = pace ? 12 : 6
  const tube = new TubeGeometry(curve, long, thin, round), { position } = tube.attributes
  if (!pace) return tube
  const c = new Vector3(), t = new Vector3(), v = new Vector3()
  for (let i = 0; i <= long; i++) {
    curve.getPointAt(i / long, c); curve.getTangentAt(i / long, t)
    const more = Math.min(130, pace(c.x)) / 120
    for (let k = i * (round + 1); k <= i * (round + 1) + round; k++) {
      v.fromBufferAttribute(position, k).sub(c)
      const up = (v.y * t.x - v.x * t.y) / thin // from -1 under the line to 1 over it
      position.setXYZ(k, c.x + v.x, c.y + v.y + up * more * 0.95, c.z + v.z * (1 + more * 1.2))
    }
  }
  tube.computeVertexNormals()
  return tube
}

// Hidden past the clock, so that a day can be laid out from left to right.
const clipped = (material: MeshStandardMaterial, clock: IUniform) => {
  material.onBeforeCompile = (s) => {
    s.uniforms.uClock = clock
    s.vertexShader = s.vertexShader.replace("#include <common>", "#include <common>\nvarying float vX;").replace("#include <begin_vertex>", "#include <begin_vertex>\nvX = (modelMatrix * vec4(position, 1.0)).x;")
    s.fragmentShader = s.fragmentShader.replace("#include <common>", "#include <common>\nvarying float vX; uniform float uClock;").replace("#include <color_fragment>", "#include <color_fragment>\nif (vX > uClock) discard;")
  }
  return material
}

// Blocks collected with their colors before they are handed over at once. Each has a name, by which it is known again where it stands next.
class Pile {
  places: Place[] = []
  joints = new Map<number, "join" | "wheels">()
  tints: string[] = []
  records: (Rec | undefined)[] = []
  private names: string[] = []
  private from: (string | undefined)[] = [] // which one it comes out of if it has not been there before
  put(place: Place, tint: string, name: string, { record, from }: { record?: Rec; from?: string } = {}) { this.places.push(place); this.tints.push(tint); this.records.push(record); this.names.push(name); this.from.push(from) }
  // In lengths of one hour at most, so that the clock can lay them one after another.
  strip(x0: number, x1: number, y: number, z: number, h: number, d: number, tint: string, name: string, from?: string) {
    for (let a = x0; a < x1 - 0.01;) {
      const hour = Math.floor(a / 12), b = Math.min(x1, (hour + 1) * 12)
      const at = Math.max(0, Math.round(a))
      if (a === x0 || !this.joints.has(at)) this.joints.set(at, a === x0 ? "join" : "wheels")
      this.put({ x: (a + b) / 2, y, z, w: b - a, h, d, left: a > x0, right: b < x1, when: a }, tint, `${name} ${hour}`, { from: from && `${from} ${hour}` })
      a = b
    }
  }
  copy() { const one = new Pile(); one.places = [...this.places]; one.joints = new Map(this.joints); one.tints = [...this.tints]; one.records = [...this.records]; one.names = [...this.names]; one.from = [...this.from]; return one }
  after(last: Pile) { const known = new Map(last.names.map((n, i) => [n, i])); return (i: number) => known.get(this.names[i]) ?? known.get(this.from[i] ?? "") }
}

export class DayParts {
  group = new Group()
  private fins = new Blocks({ cut: 0.02, detail: 0, roughness: 0.45, metalness: 0.2 })
  private crates = new Blocks({ cut: 0.07, detail: 0 })
  private strata = new Blocks({ cut: 0.05, detail: 0, roughness: 0.3 })
  private slabs = new Blocks({ cut: 0.08, detail: 0, dim: 0.82 })
  private glass = new Blocks({ cut: 0.3, detail: 0, roughness: 0.12 })
  blocks = [this.fins, this.crates, this.strata, this.slabs, this.glass]
  // What the rest of the yard needs to know about the day.
  holes: [number, number, number, number][] = []
  spots: Spot[] = []
  rests: Rest[] = []
  curves: Record<Curve, { bin: number; y: number }[]> = { pulse: [], stress: [], oxygen: [] } // as high as they hang
  lanes: Lane[] = []
  slots: Slot[] = [] // where each of them lies
  open?: string // the one whose sessions lie side by side
  names: Label[] = [] // of the lanes
  labels: Label[] = []
  front = lane0
  first = 0 // where the day begins: with the sleep before it, if that is known
  start = 0 // and the ruler, on a full hour
  private tokens: { meshes: Group; list: Token[] }[] = []
  private about?: About
  private piles = { slabs: new Pile(), crates: new Pile(), glass: new Pile() }
  private fixed: Label[] = [] // wherever the lanes lie
  private slide = 1 // how far the lanes have come on their way
  private roofs: (TrackSound | undefined)[] = []
  private assembly: (TrackSound | undefined)[] = []
  private nextPiece = 0
  private extra = new Group()
  private made: { dispose(): void }[] = []
  private lines: MeshStandardMaterial[] = [] // of those
  private staffs?: Group // it is measured by
  private shown = NaN
  private found?: Set<string>

  // `room` says how much of it a label takes.
  constructor(private models: Models, private clock: IUniform, private room: (l: Label) => number) {
    for (const b of this.blocks) { b.uniforms.uClock = clock; b.uniforms.uLift.value = 0; this.group.add(b.mesh) }
    this.glass.mesh.material.transparent = true
    this.glass.mesh.material.opacity = 0.62
    this.group.add(this.extra)
  }

  clear() {
    this.assembly = []; this.roofs = []; this.fixed = []
    this.about = this.open = undefined
    for (const b of this.blocks) b.arrange([])
    for (const m of this.made) m.dispose()
    this.extra.clear()
    this.made = []; this.tokens = []; this.spots = []; this.rests = []; this.curves = { pulse: [], stress: [], oxygen: [] }; this.labels = []; this.holes = []; this.lanes = []; this.slots = []; this.names = []; this.lines = []
    this.first = this.start = 0
    this.staffs = undefined
    this.front = lane0
  }

  build(day: Day | undefined, cells: Cell[], detail: Detail | undefined, now: number, home: number, open?: string) {
    this.clear()
    for (const c of cells) this.roofs[c.bin] = c.left ? "tile" : "fit"
    if (day && detail) {
      const size = (day.end - day.start) / bins
      const bin = (ms: number) => (ms - day.start) / size
      const nights = this.sleep(detail, bin)
      const calls = detail.lanes.map((l) => l.calls.findIndex(Boolean) / 5).filter((b) => b >= 0)
      const starts = [...cells.slice(0, 1).map((c) => c.bin), ...nights.slice(0, 1).map((n) => n.a), ...day.records.filter(timed).map((r) => bin(r.at)), ...calls]
      this.first = Math.min(now, ...(starts.length ? starts : [Math.max(0, detail.measured.pulse.slice(before).findIndex(Boolean))]))
      this.start = Math.floor(Math.min(0, nights[0]?.a ?? 0) / 12) * 12
      const [floor, grass] = [new Pile(), [] as Token[]]
      if (day.states.some(Boolean)) {
        this.grass(day, nights, grass)
        this.bed(floor, nights, now)
      }
      this.keys(detail, cells)
      for (const kind of curveKinds) this.curve(kind, detail, now)
      this.measure()
      this.plant(grass)
      this.lanes = detail.lanes
      this.about = { day, detail, bin, now, home, floor }
    }
    this.fixed = this.labels
    this.lay(open)
    for (const b of this.blocks) b.settle()
    if (!this.about) this.hours(home)
  }

  // Everything that has its place among the lanes. When one is opened or shut the rest of them make way for it.
  lay(open: string | undefined, moving = false) {
    const { about } = this
    if (!about) return
    const [slabs, crates, glass, tokens] = [about.floor.copy(), new Pile(), new Pile(), [] as Token[]]
    this.spots = []; this.names = []; this.labels = [...this.fixed]; this.assembly = [...this.roofs]
    this.open = this.lanes.some((l) => l.key === open && l.sessions.length) ? open : undefined
    this.slots = slotsOf(this.lanes, this.open)
    this.front = (this.slots.at(-1)?.b ?? lane0 - pitch / 2) + 0.6
    this.lanes.forEach((lane, i) => this.row(about, lane, this.slots[i], slabs, crates, glass, tokens))
    // One sound per five minutes (~90 ms outside). A new piece stands out over a run of blocks.
    for (const { when } of crates.places) if (when !== undefined) this.assembly[Math.floor(when)] ??= "tile"
    for (const { record } of this.spots) if (record) this.assembly[Math.floor(about.bin(record.at))] = "piece"
    for (const [i, joint] of slabs.joints) this.assembly[i] = joint
    for (const [name, pile] of Object.entries({ slabs, crates, glass }) as [keyof typeof this.piles, Pile][]) {
      this[name].arrange(pile.places, moving ? pile.after(this.piles[name]) : undefined)
      this.piles[name] = pile
      if (name !== "crates") this[name].paint((i) => new Color(pile.tints[i]), undefined, true) // those are painted by what is looked for
    }
    this.plant(tokens, moving)
    this.slide = moving ? 0 : 1
    this.light(this.found)
    this.hours(about.home)
  }

  private hours(home: number) {
    for (let h = this.start; h <= bins; h += 12) {
      const clock = ((h / 12 + 6) % 24 + 24) % 24
      const major = clock % 3 === 0
      this.labels.push({ text: String(clock).padStart(2, "0"), x: h + 0.45, y: 0, z: this.front + (major ? 3.1 : 1.7), size: major ? 3.4 : 1.15, on: "floor", color: major ? tone.ink : tone.soft, face: "wide", alpha: h > home ? 0.35 : 1 })
    }
  }

  // The same ones only go to their new places.
  private plant(tokens: Token[], moving = false) {
    for (const [model, list] of Map.groupBy(tokens, (t) => t.model)) {
      const there = moving && this.tokens.find((t) => t.list[0].model === model)
      if (there) { list.forEach((t, i) => (t.from = there.list[i].z)); there.list = list; continue }
      const meshes = crowd(this.models.get(model)!, list.map(() => new Matrix4()))
      this.extra.add(meshes)
      this.made.push(...(meshes.children as InstancedMesh[]))
      this.tokens.push({ meshes, list })
    }
  }

  // Leave room for the joint to click shut. A row of identical pieces has a lighter sound after the first.
  hear(from: number, to: number) {
    const now = performance.now()
    for (let i = Math.ceil(from); i < to; i++) {
      const cue = this.assembly[i]
      if (!cue) continue
      const rail = cue === "join" || cue === "wheels"
      if (!rail && now < this.nextPiece) continue
      this.nextPiece = now + (rail ? 240 : 120)
      lay(!rail && cue === this.assembly[i - 1] ? "tile" : cue)
    }
  }

  // Cut into the floor: the deeper the sleep, the deeper the cut. Getting up for a while does not end a night.
  private sleep(detail: Detail, bin: (ms: number) => number) {
    const nights: Night[] = []
    const pile = new Pile()
    for (const s of detail.night) {
      const [a, b] = [Math.max(-before, bin(s.start)), bin(s.end)]
      if (b <= a) continue
      const last = nights.at(-1)
      if (last && a - last.b < 3) last.b = b
      else nights.push({ a, b })
      pile.put({ x: (a + b) / 2, y: -4.4, z: 0, w: b - a, h: 4.4 - (depth[s.stage] ?? 2.1), d: trench, when: a }, { deep: tone.deep, rem: tone.rem, light: tone.light, awake: tone.plate }[s.stage] ?? tone.plain, `sleep ${a}`)
    }
    this.strata.arrange(pile.places)
    this.strata.paint((i) => new Color(pile.tints[i]), undefined, true)
    this.holes = nights.map((n) => [n.a, n.b, -trench / 2, trench / 2])
    this.rests.push(...nights.map((n) => ({ ...n, asleep: true })))
    for (const n of nights) {
      const wall = new Mesh(new BoxGeometry(n.b - n.a, 4.5, trench), clipped(new MeshStandardMaterial({ color: tone.wall, side: BackSide, roughness: 0.85 }), this.clock))
      wall.position.set((n.a + n.b) / 2, -2.25, 0)
      wall.receiveShadow = true
      this.add(wall)
    }
    return nights
  }

  private add(mesh: Mesh) { this.extra.add(mesh); this.made.push(mesh.geometry, mesh.material as MeshStandardMaterial) }

  // Laid as far as the day has come; the rest is only marked out.
  private bed(slabs: Pile, nights: Night[], now: number) {
    let at = 0
    for (const n of [...nights, { a: Infinity, b: Infinity }]) {
      const to = Math.min(n.a, now)
      if (to > at) {
        slabs.strip(at, to, 0.2, 0, 0.4, 3.4, tone.dark, `bed ${at}`)
        for (const z of [-2.1, 2.1]) slabs.strip(at, to, 0, z, 0.2, 0.42, tone.rail, `bed ${at} ${z}`)
      }
      at = Math.max(at, n.b)
    }
    for (const z of [-D / 2, D / 2]) for (let a = Math.ceil(now) + 2; a < bins; a += 3) slabs.put({ x: a + 0.8, y: 0, z, w: 1.6, h: 0.05, d: 0.14 }, tone.rail, `ahead ${z} ${a}`)
  }

  // The longer no device was in use, the higher it grows; after an hour there are flowers.
  private grass(day: Day, nights: Night[], tokens: Token[]) {
    for (const r of runs(day.states.map((s, i) => s === "" && !nights.some((n) => i + 1 > n.a && i < n.b)))) {
      if (!r.value) continue
      this.rests.push({ a: r.a, b: r.b, asleep: false })
      const long = Math.min(1, (r.b - r.a) / 30)
      for (let i = r.a; i < r.b; i++) for (let k = 0; k < 6; k++) {
        const n = i * 6 + k
        const edge = Math.min(1, (Math.min(i - r.a, r.b - 1 - i) + 1) / 4)
        tokens.push({
          model: r.b - r.a >= 12 && dice(n + 0.3) < 0.16 ? "tall" : "grass", x: i + dice(n), y: 0.55, z: ((k + dice(n + 0.5)) / 6 - 0.5) * 3.3, when: i,
          size: (0.6 + long * 0.75) * (0.55 + edge * 0.45) * (0.8 + dice(n + 0.7) * 0.4), turn: dice(n + 0.9) * 6.3,
        })
      }
    }
  }

  // One plate per minute on the roof, as high as keys and buttons were pressed.
  private keys(detail: Detail, cells: Cell[]) {
    const roof = new Map(cells.map((c) => [c.bin, c])) // the uppermost deck comes last, so it wins
    const fins: Place[] = []
    detail.keys.forEach((k, m) => {
      const n = k + detail.clicks[m]
      const c = roof.get(Math.floor(m / 5))
      if (n && c) fins.push({ x: (m + 0.5) / 5, y: topOf(c) - 0.03, z: 0, w: 0.1, h: 0.14 + Math.sqrt(n) * 0.15, d: 3.6, when: m / 5 + 2 })
    })
    this.fins.arrange(fins)
    this.fins.paint(() => new Color("#eef1f3"), undefined, true)
  }

  // A belt for each track, edged in its paint: what an agent did as plates, what the person said to it as yellow cubes, and
  // everything else in the shape its track gives it. An open one has a belt for every session instead.
  private row({ day, bin, now, home }: About, lane: Lane, { a, b, rows }: Slot, slabs: Pile, crates: Pile, glass: Pile, tokens: Token[]) {
    const { key } = lane, { paint = tone.lane, shape } = trackOf(key), z = (a + b) / 2
    const first = Math.min(...lane.records.map((r) => bin(r.at)), ...lane.sessions.map((s) => s.bins[0]))
    const last = Math.max(...lane.records.map((r) => bin(Math.min(r.end ?? r.at, day.end))), ...lane.sessions.map((s) => s.bins.at(-1)! + 0.5))
    const from = Math.floor(first) - 0.5, to = Math.max(Math.ceil(last) + 0.6, from + 2)
    const heaps = new Map<string, number>()
    const stand = (r: Rec, z: number, front: number, row = "") => {
      const b = Math.floor(bin(r.at))
      if (b < 0 || b >= bins) return
      const spot = (x: number, y: number, at: number, w: number, h: number, d = 1) => this.spots.push({ min: new Vector3(x - w / 2, y, at - d / 2), max: new Vector3(x + w / 2, y + h, at + d / 2), record: r, lane })
      if (typeof shape === "object" && "block" in shape) {
        const from = bin(r.at), w = Math.max(0.6, Math.min(bins, bin(r.end ?? r.at)) - from)
        const look = shape.block(r)
        this.block(look, from, w, z, bin, look.glass ? glass : crates, r)
        return spot(from + w / 2, top, z, w, tall)
      }
      const k = heaps.get(`${row} ${b}`) ?? 0
      heaps.set(`${row} ${b}`, k + 1)
      const [column, up] = [Math.floor(k / 5), k % 5]
      if (shape === "cube") {
        const [y, at] = [top + up * 0.72, front - column * 0.72]
        crates.put({ x: b + 0.5, y, z: at, w: 0.7, h: 0.68, d: 0.68, when: b }, you, r.id, { record: r })
        return spot(b + 0.5, y, at, 0.7, 0.68, 0.68)
      }
      // One on top of another would hide its shape: they step back instead.
      const at = z + 0.45 - column * 0.8 - up * 0.42
      tokens.push({ model: shape.model(r), x: b + 0.5, y: top, z: at, when: b, size: 1, turn: 0, record: r })
      spot(b + 0.5, top, at, 1, 1.2)
    }
    // Names stand in one column beside the gantry, or on a lane that runs far past it.
    const through = to > home + 24
    const label = (text: string, z: number, more: Partial<Label> = {}): Label => ({ text, x: (through ? home + 3.4 : Math.max(to, home + 3.4)) + 0.7, y: through ? top + tall + 0.02 : 0, z: z + 0.1, size: 1.45, on: "floor", color: tone.ink, max: 20, shrink: true, when: Math.min(to, now - 3), ...more })
    const plate = (n: number) => 0.32 + Math.sqrt(n) * 0.42

    if (!rows) {
      slabs.strip(from, to, 0, z, top, 2.3, tone.lane, `belt ${key}`)
      crates.strip(from, to, 0, z + 1.28, top + 0.02, 0.26, paint, `edge ${key}`)
      this.spots.push({ min: new Vector3(from, 0, z - 1.3), max: new Vector3(to, top, z + 1.41), lane })
      // What several sessions did in a minute is one plate, in as many parts.
      const risen = new Map<number, number>()
      for (const s of lane.sessions) for (const [m, n] of s.calls) {
        const y = risen.get(m) ?? top - 0.02, h = (plate(lane.calls[m]) * n) / lane.calls[m]
        crates.put({ x: (m + 0.5) / 5, y, z: z - 0.45, w: 0.11, h, d: 1.15, when: m / 5 }, tone.crate, `${s.id} ${m}`)
        risen.set(m, y + h)
      }
      for (const r of lane.records) stand(r, z, z + 0.72)
      this.names.push(label(lane.name, z))
      return
    }
    this.spots.push({ min: new Vector3(from, 0, a + 0.3), max: new Vector3(to, 0.02, b - 0.3), lane })
    rows.forEach(({ z, sent, sessions }, i) => {
      const deep = sent ? 1.1 : 1.9
      for (const s of sessions) {
        const bursts = burstsOf(s)
        bursts.forEach(({ a, b }, k) => {
          const [x0, x1] = [a - 0.14, b + 0.14], next = bursts[k + 1]
          slabs.strip(x0, x1, 0, z, top, deep, sent ? tone.belt : tone.lane, `${s.id} ${k}`, `belt ${key}`)
          crates.strip(x0, x1, 0, z + deep / 2 + 0.09, top + 0.02, 0.18, paint, `edge ${s.id} ${k}`, `edge ${key}`)
          if (next) slabs.put({ x: (x1 + next.a - 0.14) / 2, y: 0.04, z, w: next.a - 0.14 - x1, h: 0.08, d: 0.2, when: x1 }, tone.rail, `rail ${s.id} ${k}`)
        })
        this.spots.push({ min: new Vector3(bursts[0].a - 0.14, 0, z - deep / 2), max: new Vector3(bursts.at(-1)!.b + 0.14, top, z + deep / 2 + 0.18), session: s, lane })
        for (const [m, n] of s.calls) crates.put({ x: (m + 0.5) / 5, y: top - 0.02, z: sent ? z : z - 0.44, w: 0.11, h: plate(n), d: 0.86, when: m / 5 }, tone.crate, `${s.id} ${m}`)
        for (const r of s.records) stand(r, z, z + 0.54, String(i))
      }
    })
    const [own, sent] = [false, true].map((sent) => rows.filter((r) => r.sent === sent)), middle = (list: Row[]) => (list[0].z + list.at(-1)!.z) / 2
    this.names.push(label(lane.name, own.length ? middle(own) : middle(sent) - 0.8))
    if (sent.length) this.labels.push(label(`派来的 ${sent.reduce((n, r) => n + r.sessions.length, 0)} 个`, own.length ? middle(sent) : middle(sent) + 0.8, { size: 1, color: tone.soft }))
  }

  // As long as it took, in the pieces it came in, and with the longest of its names that has room on it.
  private block({ tint, names, cuts = [] }: Block, from: number, w: number, z: number, bin: (ms: number) => number, pile: Pile, record: Rec) {
    const ends = [...cuts.map(bin).filter((x) => x > from && x < from + w), from + w]
    ends.forEach((b, i) => { const a = i ? ends[i - 1] : from; pile.put({ x: (a + b) / 2, y: top, z, w: Math.max(0.05, b - a - (i < ends.length - 1 ? 0.03 : 0.08)), h: tall, d: 1.9, when: Math.floor(a) }, tint, `${record.id} ${i}`, { record }) })
    const label = (text: string): Label => ({ text, x: from + 0.3, y: top + tall + 0.02, z: z + 0.36, size: 0.72, on: "top", color: tone.ink, max: w - 0.5, when: Math.floor(from) + 2 })
    const fits = names.map(label).find((l) => this.room({ ...l, max: undefined }) * 0.8 <= w - 0.5)
    if (fits) this.labels.push(fits)
  }

  // They hang behind the line. Where nothing was measured they are cut, and what was measured only once is a bead.
  private curve(kind: Curve, detail: Detail, now: number) {
    const { z, y, tint, gap } = curves[kind]
    const pace = kind === "pulse" ? even(detail.steps) : undefined
    const known = detail.measured[kind].flatMap((v, i) => (v && i - before < now ? [{ bin: i - before, y: y(v) }] : []))
    let line: Vector3[] = []
    const flush = () => {
      if (!line.length) return
      const paint = clipped(new MeshStandardMaterial({ color: tint, roughness: 0.45, emissive: tint, emissiveIntensity: 0.3, transparent: true }), this.clock)
      const mesh = new Mesh(line.length > 1 ? stroke(line, pace) : new SphereGeometry(0.24, 10, 8).translate(...line[0].toArray()), paint)
      mesh.castShadow = true
      this.lines.push(paint)
      this.add(mesh)
      line = []
    }
    known.forEach((k, i) => {
      if (i && k.bin - known[i - 1].bin > gap + 1) flush()
      line.push(new Vector3(k.bin + 0.5, k.y, z))
    })
    flush()
    this.curves[kind] = known
  }

  // Every three hours there is a pole to read them against.
  private measure() {
    const known = this.curves.pulse, places: Matrix4[] = []
    if (!known.length) return
    for (let x = Math.ceil(known[0].bin / 36) * 36; x <= known.at(-1)!.bin; x += 36) {
      places.push(new Matrix4().makeTranslation(x, 0, curves.pulse.z))
      for (const kind of curveKinds) if (this.curves[kind].length) for (const v of curves[kind].marks)
        this.labels.push({ text: `${v}${curves[kind].unit ?? ""}`, x: x + 0.75, y: curves[kind].y(v), z: curves.pulse.z, size: 0.52, on: "front", color: kind === "pulse" ? tone.soft : curves[kind].tint, when: x, far: true })
    }
    if (!places.length) return
    this.staffs = crowd(this.models.get("staff")!, places)
    if (this.curves.stress.length || this.curves.oxygen.length) this.staffs.add(...crowd(this.models.get("mast")!, places).children)
    this.extra.add(this.staffs)
    this.made.push(...(this.staffs.children as InstancedMesh[]))
  }

  // What a search did not find loses its yellow, or shrinks where it is a shape of its own.
  light(found: Set<string> | undefined) {
    this.found = found
    const { records, tints } = this.piles.crates
    this.crates.paint((i) => { const r = records[i]; return new Color(found && r && !found.has(r.id) ? tone.crate : tints[i]) })
    this.shown = NaN
    this.follow()
  }

  // Out of focus they would glow like lamps, and without them and their numbers the staffs are only poles: a close-up has none of them.
  close(k: number) {
    for (const m of this.lines) { m.opacity = 1 - k; m.visible = k < 1 }
    if (this.staffs) { this.staffs.scale.y = Math.max(0.001, 1 - k); this.staffs.visible = k < 1 }
  }

  step(dt: number) {
    const busy = this.blocks.map((b) => b.step(dt, 1)).some(Boolean)
    if (this.slide === 1) return busy
    this.slide = Math.min(1, this.slide + dt)
    this.shown = NaN
    this.follow()
    return true
  }

  // Models have no moment of their own in the shader, so they are placed as the clock passes them.
  follow() {
    const t = this.clock.value as number
    if (t === this.shown) return
    this.shown = t
    const m = new Matrix4(), size = new Vector3(), gone = this.blocks[0].way(this.slide)
    for (const { meshes, list } of this.tokens) {
      const each = meshes.children as InstancedMesh[]
      list.forEach((k, i) => {
        const on = Math.min(1, Math.max(0, (t - k.when) / 3))
        const s = Math.max(0.0001, k.size * (1 - (1 - on) ** 3) * (this.found && k.record && !this.found.has(k.record.id) ? 0.45 : 1))
        m.makeRotationY(k.turn).scale(size.set(s, s, s)).setPosition(k.x, k.y, k.from === undefined ? k.z : k.from + (k.z - k.from) * gone)
        for (const mesh of each) mesh.setMatrixAt(i, m)
      })
      for (const mesh of each) mesh.instanceMatrix.needsUpdate = true
    }
  }
}
