// The map one has walked: real land, solid only where one has been. It unfolds anew on every scale it is looked at.
import { interpolateZoom } from "d3-interpolate"
import { Box3, BufferAttribute, BufferGeometry, Color, DoubleSide, DynamicDrawUsage, Group, Mesh, MeshBasicMaterial, Vector3 } from "three"
import { hours } from "../data"
import { isNight } from "../light"
import { Blocks, type Place as Block } from "../world/blocks"
import { moodAt } from "../world/mood"
import { day as tone, you, type Colors } from "../world/paint"
import { rad, Stage, type Pad } from "../world/stage"
import { ready } from "../world/text"
import { en, gather, ground, km, type Cell, type MapSheet, type Pile, type Source } from "./data"
import { dropSheets, loadSheet, Rays, world, type Sheet, type Step } from "./land"

const W = 150 // the lens is this wide on the picture
const [street, city] = [15_000, 190_000] // from how wide a lens on a finer sheet unfolds
const far = 170 // nothing is drawn beyond
type P3 = { x: number; y: number; z: number }
type EN = { e: number; n: number }
export type Lens = EN & { w: number } // the middle of what is looked at, and how many metres wide that is
type Column = Pile & P3
export type Tag = { key: string; name: string; more: string; hours: string; x: number; y: number; foot: number; aside: number; faint: boolean; pile: Pile }
export type Edge = { key: string; name: string; far: string; x: number; y: number; turn: number; ids: number[]; d: number; x0?: number; wide?: number }

export class Atlas {
  stage: Stage
  sheets: Sheet[] = [] // the widest first, then cities, then streets
  src?: Source
  lens: Lens = { e: 0, n: 0, w: 640_000 }
  tags: Tag[] = []
  edges: Edge[] = []
  hour = 22
  calm = false
  at?: number // the cell one is at, when only what came before is shown
  playing = false
  picked?: number[]
  own = false // moved by hand
  turn = 0 // where the camera stands around the middle, 0 is south of it, so that north is up
  rise = 0 // the columns come after the land
  frames = new Set<() => void>()
  onPick = (_: Pile | undefined) => {}
  onError = (_: Error | undefined) => {}
  private colors: Colors = new Map()
  private list: MapSheet[] = []
  private coming = new Set<string>()
  private turnstile: Promise<unknown> = Promise.resolve()
  private columns = new Blocks({ cut: 0.1, detail: 0 })
  private mark = new Blocks({ cut: 0.06, detail: 0 })
  private trail = new Mesh(new BufferGeometry(), new MeshBasicMaterial({ vertexColors: true, side: DoubleSide, polygonOffset: true, polygonOffsetFactor: -4, polygonOffsetUnits: -4 }))
  private rays = new Rays()
  private piles: Column[] = []
  private flight?: { of: (t: number) => [number, number, number]; t: number; seconds: number }
  private plan: { lens: Lens; wait: number; seconds?: number }[] = [] // where the opening goes next
  private ex = 0; private h0 = 0 // how much heights are stretched, and which one is the floor
  private tipped?: number
  private square = false // on the way back to north and the usual height
  private lamps = 1
  private sky = 22
  private frame = 0; private last = 0; private gone = false
  private steps: Step[] = []
  private ways: Step[][] = []
  private drawn = "" // what the columns and the way were last made for
  private opened = false
  private small = false

  constructor(private canvas: HTMLCanvasElement) {
    this.stage = new Stage(canvas)
    this.stage.ground.mesh.visible = false
    this.stage.yard.set(new Vector3(-far, -12, -far), new Vector3(far, 24, far))
    this.trail.frustumCulled = false
    this.stage.scene.add(this.columns.mesh, this.mark.mesh, this.trail, this.rays.mesh)
    this.listen()
  }
  async open() { await ready() }
  resize(w: number, h: number, ratio: number) { this.small = w < 821; this.stage.resize(w, h, ratio); this.stage.rig.jump(this.shot()); this.wake() }
  clear(pad: Pad) { this.stage.pad = pad; this.stage.rig.goal = this.shot(); this.wake() }

  // ---- the land ----

  have(list: MapSheet[]) {
    this.list = list
    const wide = list.find((s) => s.kind === "wide")
    if (wide) this.load(wide)
    for (const s of this.sheets) { const now = list.find((l) => l.key === s.of.key); if (now && now.version !== s.of.version) this.load(now) }
    this.wake()
  }
  private load(of: MapSheet) {
    const key = `${of.key} ${of.version}`
    if (this.coming.has(key) || this.sheets.some((s) => s.of.key === of.key && s.of.version === of.version)) return
    this.coming.add(key)
    // What draws it is made ready beforehand, and one sheet comes into the picture at a time.
    const wanted = () => !this.gone && this.list.some((s) => s.key === of.key && s.version === of.version)
    loadSheet(of, this.small).then(async (sheet) => {
      if (wanted()) await this.stage.prepare(new Group().add(...sheet.parts))
      await (this.turnstile = this.turnstile.then(() => new Promise((next) => requestAnimationFrame(next))))
      this.coming.delete(key)
      // A newer one may have come first.
      if (!wanted()) return sheet.dispose()
      // One of the same place takes over, and so does a wider base.
      const old = this.sheets.find((s) => s.of.key === of.key || of.kind === "wide" && s.base)
      if (old) { sheet.take(old); old.dispose() }
      const order = ["wide", "city", "street"]
      this.sheets = [...this.sheets.filter((s) => s !== old), sheet].sort((a, b) => order.indexOf(a.of.kind) - order.indexOf(b.of.kind))
      this.stage.scene.add(...sheet.parts)
      this.drawn = ""
      if (sheet.base && !this.opened) this.begin()
      this.onError(undefined)
      this.wake()
    }).catch((e: Error) => {
      if (this.gone) return
      this.onError(e)
      setTimeout(() => { this.coming.delete(key); if (!this.gone) this.have(this.list) }, 30_000)
    })
  }

  // ---- what is shown ----

  show(src: Source | undefined, colors: Colors) {
    const other = src?.key !== this.src?.key, was = this.src
    Object.assign(this, { src, colors })
    this.drawn = ""
    const t = (at: number) => (src ? Math.min(0.999, Math.max(0, (at - src.from) / (src.to - src.from))) : 0)
    const where = new Map(src?.places.map((p) => [p.id, en(p)])), stays = src?.stays.map((s): Step => ({ ...where.get(s.place)!, t: t(s.a), stay: true })) ?? []
    const ways = src?.ways.map((w) => w.map((p, i): Step => ({ ...en(p), t: t(p.at), on: i > 0 }))) ?? []
    // Over a longer time every stretch once, however often it was gone.
    this.ways = src?.daily ? ways : apart(ways)
    this.steps = [...stays, ...this.ways.flat()]
    for (const s of this.sheets) s.stale = true
    if (!other) { if (this.at !== undefined) this.at = Math.min(this.at, src!.cells.length - 1); if (!this.opened) this.begin(); return this.wake() }
    Object.assign(this, { at: undefined, playing: false, rise: this.calm ? 1 : 0 })
    if (this.picked && !src?.sums.some((p) => this.picked!.includes(p.id))) this.picked = undefined
    if (!this.opened) this.begin()
    else if (src) {
      for (const s of this.sheets) s.refill(this.lens.e, this.lens.n)
      // Another day is looked at from the same place, as long as there is something of it to see.
      const seen = src.sums.filter((p) => { const q = en(p); return Math.abs(q.e - this.lens.e) < this.lens.w * 0.4 && Math.abs(q.n - this.lens.n) < this.lens.w * 0.3 }).reduce((n, p) => n + p.ms, 0)
      if (this.picked) this.focus(this.picked)
      else if (!this.own || seen < src.sums.reduce((n, p) => n + p.ms, 0) * 0.3) { this.own = false; this.plan = []; if (!was || src.sums.length) this.fly(this.best()) }
    }
    this.wake()
  }
  // The first time: from far above down to where most of the time was spent.
  private begin() {
    const { src } = this, base = this.sheets[0]
    if (!base || !src) return
    this.opened = true
    const goal = this.best(), deep = goal.w < city && !src.daily
    const from: Lens = src.daily ? { ...goal, w: Math.max(goal.w * 1.2, 52_000) } : { ...this.best(undefined, true), w: Math.max(this.best(undefined, true).w, base.of.w * 0.7) }
    this.lens = this.calm ? goal : from
    base.begin(from.e, from.n)
    if (src.daily) base.step(9, 1, 1, true)
    this.plan = this.calm ? [] : deep ? [{ lens: { ...goal, w: Math.max(44_000, goal.w) }, wait: 2.3, seconds: 1.9 }, { lens: goal, wait: 2.7, seconds: 1.7 }] : [{ lens: goal, wait: src.daily ? 1.7 : 2.3, seconds: 1.8 }]
    this.need(goal)
    this.ex = 0; this.settle()
    const shot = this.shot()
    if (this.calm) this.stage.rig.jump(shot)
    else { this.stage.rig.jump({ ...shot, turn: shot.turn - 24, tilt: 62, far: shot.far * 1.12 }); this.stage.rig.go(shot, 1.7) }
  }

  // As wide as most of the time was spent within; one far journey stands at the edge.
  private best(ids?: number[], all = false): Lens {
    let own: (EN & { ms: number })[] = this.src!.sums.filter((p) => !ids || ids.includes(p.id)).map((p) => ({ ...en(p), ms: p.ms }))
    if (!ids && !own.length) own = this.steps.map(({ e, n }) => ({ e, n, ms: 1 })) // only on the way
    if (!own.length) return this.lens
    const mid = own[0], total = own.reduce((n, p) => n + p.ms, 0), by = own.map((p) => ({ p, d: Math.hypot(p.e - mid.e, p.n - mid.n) })).sort((a, b) => a.d - b.d)
    let sum = 0
    const most = by.find(({ p }) => (sum += p.ms) >= total * 0.7)!, last = by.at(-1)!.d
    const shown = ids || all || (last < most.d * 8 && most.d > 1) || (this.src!.daily && last > 1e5) ? own : by.filter(({ d }) => d <= Math.max(most.d, 1800)).map(({ p }) => p)
    const e = shown.map((p) => p.e), n = shown.map((p) => p.n), [e0, e1, n0, n1] = [Math.min(...e), Math.max(...e), Math.min(...n), Math.max(...n)]
    const w = Math.max(1700, ((e1 - e0) / 0.72) * (this.small ? 1.9 : 1), ((n1 - n0) / 0.36) * (this.small ? 0.8 : 1))
    return { e: (e0 + e1) / 2, n: (n0 + n1) / 2 + w * 0.01, w }
  }
  private fly(to: Lens, seconds?: number) {
    const { e, n, w } = this.lens
    this.need(to)
    if (Math.abs(to.e - e) + Math.abs(to.n - n) + Math.abs(to.w - w) < w * 1e-3) return
    if (this.calm) { this.flight = undefined; this.lens = to; return this.wake() }
    // A few metres beside a great change of width are too little for the curve to be worked out.
    const aside = Math.hypot(to.e - e, to.n - n) > Math.max(w, to.w) * 1e-3, of = interpolateZoom(aside ? [e, n, w] : [to.e, to.n, w], [to.e, to.n, to.w])
    this.flight = { of, t: 0, seconds: seconds ?? Math.min(2.8, 0.7 + Math.abs(of.duration) / 2200) }; this.wake()
  }
  private hand() { this.plan = []; this.flight = undefined; this.own = true; this.playing = false }
  focus(ids: number[] | undefined) { this.plan = []; this.picked = ids; this.own = !!ids; this.drawn = ""; if (this.src) this.fly(this.best(ids)); this.wake() }
  // What was picked is let go of, and it stays where it is looked at.
  leave() { this.picked = undefined; this.drawn = ""; this.wake() }
  reach(ids: number[]) { this.plan = []; this.picked = undefined; this.own = true; this.fly(this.best([...this.piles.filter((p) => this.inView(p)).flatMap((p) => p.ids), ...ids])) }
  whole() { this.plan = []; this.picked = undefined; this.at = undefined; this.playing = false; this.own = false; this.drawn = ""; if (this.src) this.fly(this.best()); this.wake() }
  // The three distances one can look from. The widest is all of the base.
  get scales() { const wide = this.sheets[0]?.of.w ?? 800_000; return [["街区", 4200], ["城市", 46_000], ["全图", wide * 0.8]] as const }
  scale(i: number) {
    if (!this.sheets.length || !this.src) return
    this.plan = []; this.playing = false; this.own = true
    const w = this.scales[i][1], base = this.sheets[0].of, own = this.src.sums.map(en)
    const near = own.toSorted((a, b) => Math.hypot(a.e - this.lens.e, a.n - this.lens.n) - Math.hypot(b.e - this.lens.e, b.n - this.lens.n))[0]
    const to = i === 2 ? { e: base.e, n: base.n } : (this.lens.w > city ? own[0] : near) ?? this.lens
    this.fly({ e: to.e, n: to.n, w: this.small && i === 2 ? w * 1.5 : w })
  }
  play(on = !this.playing) { if (!this.src) return; this.playing = on; this.plan = []; if (on && (this.at === undefined || this.at >= this.src.cells.length - 1)) this.at = 0; if (on) { this.own = false; this.flight = undefined; this.picked = undefined; this.rise = 1 } this.wake() }
  seek(at: number) { this.plan = []; this.at = at; this.playing = false; this.wake() }

  // ---- the camera ----

  get usual() { return this.stage.rig.camera.aspect < 1 ? 52 : 44 }
  get tilt() { return this.tipped ?? this.usual }
  // The land is turned about its middle under a camera that stays as far away, and as clear of the panels, as when north is up.
  private shot() {
    const a = this.stage.rig.camera.aspect, x = a < 1 ? 42 : 74, s = this.stage.fit(new Box3(new Vector3(-x, 0, a < 1 ? -52 : -40), new Vector3(x, 4, a < 1 ? 46 : 36)), { turn: 0, tilt: this.tilt, lens: 24 }), p = this.onLand(s.x, s.z)
    return { ...s, x: p.x, z: p.z, turn: this.turn }
  }
  // From the land to the picture's own right and down, and back.
  private onPage(x: number, z: number) { const c = Math.cos(this.turn * rad), s = Math.sin(this.turn * rad); return { x: x * c - z * s, z: x * s + z * c } }
  private onLand(x: number, z: number) { const c = Math.cos(this.turn * rad), s = Math.sin(this.turn * rad); return { x: x * c + z * s, z: z * c - x * s } }
  private look(turn: number, tilt: number) {
    this.turn = ((((turn + 180) % 360) + 360) % 360) - 180; this.tipped = Math.min(88, Math.max(20, tilt))
    this.stage.rig.jump(this.shot()); this.stage.rig.place()
  }
  // As on any map: turned and tipped by hand, about the middle or about what is held.
  steer(turn: number, tilt: number, at?: { x: number; y: number }) {
    this.square = false
    const held = at && !this.playing ? this.stage.floor(at.x, at.y) : undefined
    this.look(this.turn + turn, this.tilt + tilt)
    const now = held && this.stage.floor(at!.x, at!.y), u = this.lens.w / W
    if (held && now && now.length() < 200) { this.flight = undefined; this.lens = { ...this.lens, e: this.lens.e + (held.x - now.x) * u, n: this.lens.n - (held.z - now.z) * u } }
    this.wake()
  }
  // North is up again, and the land as steep as usual.
  north() { if (this.calm) { this.look(0, this.usual); this.tipped = undefined } else this.square = true; this.wake() }

  // ---- where things are ----

  private get s() { return W / this.lens.w }
  private finest({ e, n }: EN) { return this.sheets.findLast((t) => t.reach > 0 && t.covers(e, n, t.base ? -1e9 : 60) && Math.hypot(e - t.centre.e, n - t.centre.n) < t.reach) ?? this.sheets[0] }
  private put(e: number, n: number): P3 {
    const t = this.finest({ e, n }), solid = t.nearAt(e, n) >= 0.12 && Math.hypot(e - t.centre.e, n - t.centre.n) < t.fill * 0.8 ? 1 : 0
    return { x: (e - this.lens.e) * this.s, y: (t.highAt(e, n) - this.h0) * this.s * this.ex + world.uLift.value * solid, z: -(n - this.lens.n) * this.s }
  }
  // There is always as much relief in the picture, whatever the scale.
  private settle(dt = 9) {
    const { e, n, w } = this.lens, list: number[] = []
    for (let i = -3; i <= 3; i++) for (let j = -3; j <= 3; j++) { const p = { e: e + i * w * 0.15, n: n + j * w * 0.1 }; list.push(this.finest(p).highAt(p.e, p.n)) }
    list.sort((a, b) => a - b)
    const top = w < street ? 2.2 : w < 80_000 ? 2.2 + (w - street) / street : 16, ex = Math.min(top, Math.max(1, 15 / (((list[46] - list[2]) || 1) * this.s))), k = 1 - Math.exp(-dt * 5)
    const moving = !!this.ex && (Math.abs(Math.log(ex / this.ex)) > 0.004 || Math.abs(list[16] - this.h0) * this.s * this.ex > 0.02)
    // Once it is as good as there, it is there, and nothing has to be made again.
    if (moving) { this.ex = Math.exp(Math.log(this.ex) + Math.log(ex / this.ex) * k); this.h0 += (list[16] - this.h0) * k }
    else if (!this.ex) { this.ex = ex; this.h0 = list[16] }
    world.uS.value = this.s; world.uEx.value = this.ex; world.uH0.value = this.h0
    world.uBex.value = w < street ? 1.35 : 2; world.uGap.value = Math.max(2, (w > 2e5 ? 2 : 1.3) / (this.s * this.ex) / 5)
    return moving
  }
  private ahead({ x, y, z }: P3) { return new Vector3(x, y, z).applyMatrix4(this.stage.rig.camera.matrixWorldInverse).z < -1 }
  private inView(p: P3) { if (!this.ahead(p)) return false; const { pad, size } = this.stage, q = this.stage.seen(new Vector3(p.x, p.y, p.z)); return q.x > pad.left * 0.9 && q.x < size.w - 30 && q.y > 60 && q.y < size.h - 70 }

  private paintOf(c: Cell) { return c.app ? this.colors.get(c.app.toLowerCase()) ?? tone.other : c.asleep ? tone.plain : c.place === undefined ? tone.steel : tone.plate }
  // One thin column for a place, as high as one was there long, banded by what one did.
  private raise() {
    const src = this.src!, shown = this.at ?? Infinity, out: Block[] = [], tint: Color[] = [], up = 1 - (1 - this.rise) ** 3
    this.piles = gather(src.sums.map((p) => { const q = en(p); return { ...p, x: (q.e - this.lens.e) * this.s, z: -(q.n - this.lens.n) * this.s } }), src.sums, src.daily)
      .map((p) => ({ ...p, ...this.put(p.x / this.s + this.lens.e, -p.z / this.s + this.lens.n) }))
    // Houses make room for it.
    world.uStand.value.forEach((v, i) => { const p = this.piles[i]; if (p) v.set(p.x, p.z + 0.8, 0.9, 1.4); else v.set(0, 0, -1, -1) })
    for (const p of this.piles) {
      const own = p.cells.filter((c) => c <= shown)
      if (!own.length || Math.abs(p.x) > far || Math.abs(p.z) > far) continue
      const k = (this.tall(own.length) / own.length) * up, faint = this.picked && !p.ids.some((i) => this.picked!.includes(i))
      let y = p.y
      for (const [c, l] of [...Map.groupBy(own, (i) => this.paintOf(src.cells[i]))].sort((a, b) => b[1].length - a[1].length)) { out.push({ x: p.x, y, z: p.z, w: 1, h: l.length * k, d: 1 }); tint.push(new Color(faint ? tone.plate : c)); y += l.length * k }
    }
    this.columns.arrange(out, () => undefined); this.columns.settle(); this.columns.paint((i) => tint[i], () => 0.35 * this.lamps, true)
  }
  private tall(n: number) { return n ? Math.max(2.2, (n / (this.src!.daily ? 12 : 24)) * 1.15) : 0 }
  // The way, lying on the land.
  private road() {
    const at: number[] = [], index: number[] = [], tint: number[] = [], { cells } = this.src!, until = this.at === undefined ? 9 : this.at / cells.length, half = 0.26, ink = new Color()
    const inks = new Map<string, Color>()
    for (const way of this.ways) {
      let old = false, was = -1
      for (let i = 1; i < way.length; i++) {
        const [a, b] = [way[i - 1], way[i]]
        if (a.t > until) break
        const A = { x: (a.e - this.lens.e) * this.s, z: -(a.n - this.lens.n) * this.s }, B = { x: (b.e - this.lens.e) * this.s, z: -(b.n - this.lens.n) * this.s }
        if (Math.min(A.x, B.x) > far || Math.max(A.x, B.x) < -far || Math.min(A.z, B.z) > far || Math.max(A.z, B.z) < -far) { old = false; was = -1; continue }
        const l = Math.hypot(B.x - A.x, B.z - A.z), N = Math.min(400, Math.max(1, Math.ceil(l / 0.9))), nx = (-(B.z - A.z) / (l || 1)) * half, nz = ((B.x - A.x) / (l || 1)) * half
        for (let j = old ? 1 : 0; j <= N; j++) {
          const t = a.t + ((b.t - a.t) * j) / N; if (t > until) break
          const p = this.put(a.e + ((b.e - a.e) * j) / N, a.n + ((b.n - a.n) * j) / N), o = at.length / 3
          at.push(p.x + nx, p.y + 0.24, p.z + nz, p.x - nx, p.y + 0.24, p.z - nz)
          const c = cells[Math.min(cells.length - 1, Math.floor(t * cells.length))], paint = c.app ? this.paintOf(c) : "#23262b"
          if (!inks.has(paint)) inks.set(paint, ink.clone().set(paint))
          const { r, g, b: blue } = inks.get(paint)!; tint.push(r, g, blue, r, g, blue)
          if (was >= 0) index.push(was, o, was + 1, was + 1, o, o + 1)
          was = o; old = true
        }
      }
    }
    this.trail.visible = index.length > 0 && this.rise > 0.1
    // One buffer, made larger only when the way no longer fits.
    const g = this.trail.geometry, room = g.getAttribute("position")?.array.length ?? 0, much = index.length > (g.index?.array.length ?? 0) || at.length > room
    if (much) {
      const n = Math.ceil((at.length * 1.5) / 3) * 3, attribute = () => new BufferAttribute(new Float32Array(n), 3).setUsage(DynamicDrawUsage)
      g.dispose(); this.trail.geometry = new BufferGeometry().setAttribute("position", attribute()).setAttribute("color", attribute()).setIndex(new BufferAttribute(new Uint32Array(Math.ceil(index.length * 1.5)), 1).setUsage(DynamicDrawUsage))
    }
    const own = this.trail.geometry
    for (const [name, list] of [["position", at], ["color", tint]] as const) { const a = own.getAttribute(name) as BufferAttribute; if (!a) return; a.array.set(list); a.clearUpdateRanges(); a.addUpdateRange(0, list.length); a.needsUpdate = true }
    own.index!.array.set(index); own.index!.clearUpdateRanges(); own.index!.addUpdateRange(0, index.length); own.index!.needsUpdate = true
    own.setDrawRange(0, index.length)
  }
  private spot(): P3 | undefined {
    const src = this.src!, i = Math.min(src.cells.length - 1, Math.floor(this.at ?? src.cells.length - 1)), c = src.cells[i], pile = c.place === undefined ? undefined : this.piles.find((p) => p.ids.includes(c.place!))
    if (pile) return { x: pile.x, y: pile.y + this.tall(pile.cells.filter((v) => v <= i).length) + 0.1, z: pile.z }
    const { e, n } = en(c), p = this.put(e, n)
    return { ...p, y: p.y + 1.1 }
  }

  // Words stand level on the page, tied to what they name.
  private write() {
    const src = this.src!, { size, pad } = this.stage, shown = this.at ?? Infinity, seen = (x: number, y: number, z: number) => this.stage.seen(new Vector3(x, y, z))
    this.tags = []; this.edges = []
    const right = size.w - (pad.right > 100 ? pad.right + 62 : 24), top = this.small ? Math.max(110, pad.top + 20) : 84, bottom = size.h - (this.small ? Math.max(150, pad.bottom + 20) : 120), left = this.small ? 12 : pad.left + 36, mid = { x: (left + right) / 2, y: (top + bottom) / 2 }
    const own = new Map(src.sums.map((p) => [p.id, p]))
    for (const p of this.piles) {
      const n = this.at === undefined ? p.cells.length : p.cells.filter((c) => c <= shown).length, a = seen(p.x, p.y + this.tall(n) + 0.6, p.z), f = seen(p.x, p.y, p.z)
      const faint = !!this.picked && !p.ids.some((i) => this.picked!.includes(i))
      if (this.ahead(p) && f.x > left && f.x < right && f.y > top && f.y < bottom + 40 && Math.abs(p.x) < 160 && Math.abs(p.z) < 160) { this.tags.push({ key: p.key, name: p.name, more: p.more, hours: span(this.at === undefined ? p.ms : n * src.size * 300_000), x: a.x, y: a.y, foot: f.y, aside: 0, faint: faint || (!n && this.at !== undefined), pile: p }); continue }
      // By direction on the map, for what lies behind the camera has no place in the picture.
      const d = Math.hypot(p.x, p.z) || 1, q = this.onPage(p.x / d, p.z / d), [dx, dy] = [q.x, q.z], k = Math.min((dx > 0 ? right - mid.x : mid.x - left) / Math.abs(dx || 1e-9), (dy > 0 ? bottom - mid.y : mid.y - top) / Math.abs(dy || 1e-9)), x = mid.x + dx * k, y = mid.y + dy * k, way = (d / this.s) * ground(this.lens.n)
      const same = this.edges.find((e) => Math.hypot(e.x - x, e.y - y) < 90 && Math.max(e.d, d) < Math.min(e.d, d) * 3), name = (way > 60_000 && own.get(p.ids[0])!.area) || p.name
      if (same) { same.ids.push(...p.ids); if (!same.name.split("、").includes(name) && same.name.split("、").length < 2) same.name += `、${name}` } else this.edges.push({ key: p.key, name, far: km(way), x, y, turn: (Math.atan2(dy, dx) * 180) / Math.PI, ids: [...p.ids], d })
    }
    // No tag lies on another.
    const lie: { x0: number; x1: number; y: number }[] = []
    for (const t of this.tags.sort((a, b) => b.pile.ms - a.pile.ms)) {
      const wide = 60 + Math.min(160, long(t.name)) + t.more.length * 9, x0 = Math.min(t.x, right + 16 - wide), x1 = x0 + wide
      let y = t.y - 34
      for (let i = 0; i < 12 && lie.some((o) => x0 < o.x1 + 4 && x1 + 4 > o.x0 && Math.abs(o.y - y) < 32); i++) y -= 11
      lie.push({ x0, x1, y }); t.y = y; t.aside = x0 - t.x
    }
    // Nor does a sign at the edge, on a tag or on another sign.
    const put: Edge[] = []
    for (const e of this.edges) {
      const wide = 34 + Math.max(long(e.name), e.far.length * 9), off = Math.abs(e.turn) < 60 ? -wide : Math.abs(e.turn) > 120 ? 0 : -wide / 2, x0 = Math.max(left, Math.min(right - wide, e.x + off)), clear = (y: number) => !put.some((o) => Math.abs(o.y - y) < 46 && x0 < o.x0! + o.wide! + 6 && x0 + wide + 6 > o.x0!) && !this.tags.some((t) => x0 < t.x + t.aside + 60 + long(t.name) + t.more.length * 9 && x0 + wide > t.x + t.aside - 4 && Math.abs(t.y - 16 - y) < 36)
      e.x = x0 - off
      const y = Array.from({ length: 24 }, (_, k) => e.y + (k % 2 ? 1 : -1) * Math.ceil(k / 2) * 14).find((y) => y >= top && y <= bottom && clear(y))
      if (y !== undefined) put.push(Object.assign(e, { y, x0, wide }))
    }
    this.edges = put // where there is no room, the list still has it
  }

  // While it is played: what is just before and after, and no closer than a few streets.
  private ride(): Lens {
    const i = Math.floor(this.at!), around = this.src!.cells.slice(Math.max(0, i - 4), i + 9).map(en), e = around.map((p) => p.e), n = around.map((p) => p.n), [e0, e1, n0, n1] = [Math.min(...e), Math.max(...e), Math.min(...n), Math.max(...n)]
    return { e: (e0 + e1) / 2, n: (n0 + n1) / 2, w: Math.max(2600, (e1 - e0) / 0.4, (n1 - n0) / 0.26) * (this.small ? 1.5 : 1) }
  }

  // ---- by hand ----

  private under(x: number, y: number) {
    const ray = this.stage.ray(x, y), w = this.src?.daily ? 4 : 5.7, hit = new Vector3()
    return this.piles.flatMap((p) => { const at = ray.intersectBox(new Box3(new Vector3(p.x - w, p.y, p.z - 4), new Vector3(p.x + w, p.y + 1 + this.tall(p.cells.length), p.z + 4)), hit); return at ? [{ p, d: at.distanceTo(ray.origin) }] : [] }).sort((a, b) => a.d - b.d)[0]?.p
  }
  private zoomAt(x: number, y: number, k: number) {
    const p = (this.stage.floor(x, y) ?? new Vector3()).clampLength(0, 160), u = this.lens.w / W, w = Math.min((this.sheets[0]?.of.w ?? 800_000) * 1.12, Math.max(700, this.lens.w * k)), v = w / W
    this.hand(); this.lens = { e: this.lens.e + p.x * (u - v), n: this.lens.n - p.z * (u - v), w }; this.wake()
  }
  private drag(x0: number, y0: number, x1: number, y1: number) {
    const [a, b] = [this.stage.floor(x0, y0), this.stage.floor(x1, y1)]
    if (!a || !b || Math.max(a.length(), b.length()) > 260) return
    const u = this.lens.w / W; this.hand(); this.lens = { ...this.lens, e: this.lens.e - (b.x - a.x) * u, n: this.lens.n + (b.z - a.z) * u }; this.wake()
  }
  // What is written over the land is part of it: a hand that comes down there moves the land, and only a tap is for the words.
  adopt(words: HTMLElement) {
    const off = new AbortController(), { signal } = off, { canvas } = this
    words.addEventListener("wheel", (e) => { e.preventDefault(); canvas.dispatchEvent(new WheelEvent("wheel", e)) }, { signal, passive: false })
    words.addEventListener("contextmenu", (e) => e.preventDefault(), { signal })
    words.addEventListener("pointerdown", (e) => { const first = !this.tapped; canvas.dispatchEvent(new PointerEvent("pointerdown", e)); if (first) this.tapped = (e.target as HTMLElement).closest("button") ?? undefined }, { signal })
    return () => off.abort()
  }
  private tapped?: HTMLElement
  private listen() {
    const { canvas } = this, held = new Map<number, { x: number; y: number }>()
    type P = { x: number; y: number }
    let moved = 0, turning = false, pair: { a: P; b: P; how?: "tip" | "map"; free: number } | undefined // free: how far two fingers turned before the land follows
    const angle = (a: P, b: P) => Math.atan2(b.y - a.y, b.x - a.x) / rad, near = (d: number) => ((((d + 180) % 360) + 360) % 360) - 180
    canvas.addEventListener("contextmenu", (e) => e.preventDefault())
    const at = (e: PointerEvent | WheelEvent) => { const r = canvas.getBoundingClientRect(); return { x: e.clientX - r.x, y: e.clientY - r.y } }
    canvas.addEventListener("pointerdown", (e) => { canvas.setPointerCapture(e.pointerId); if (!held.size) { moved = 0; this.tapped = undefined; turning = e.button === 2 || (e.button === 0 && e.ctrlKey) } held.set(e.pointerId, at(e)); const [a, b] = [...held.values()]; pair = held.size === 2 ? { a, b, free: 0 } : undefined; if (turning) canvas.style.cursor = "grabbing" })
    canvas.addEventListener("pointermove", (e) => {
      const p = at(e), was = held.get(e.pointerId)
      if (!was) { canvas.style.cursor = this.under(p.x, p.y) ? "pointer" : "grab"; return }
      moved += Math.hypot(p.x - was.x, p.y - was.y)
      if (pair) {
        const ids = [...held.keys()], old = ids.map((i) => held.get(i)!); held.set(e.pointerId, p)
        const [a, b] = ids.map((i) => held.get(i)!), [da, db] = [{ x: a.x - pair.a.x, y: a.y - pair.a.y }, { x: b.x - pair.b.x, y: b.y - pair.b.y }], mid = { x: (a.x + b.x) / 2, y: (a.y + b.y) / 2 }, was2 = { x: (old[0].x + old[1].x) / 2, y: (old[0].y + old[1].y) / 2 }
        if (!pair.how) {
          // Both up or both down, side by side, tips the land. Anything else moves, sizes and turns it.
          const [la, lb] = [da, db].map((d) => Math.hypot(d.x, d.y)), level = Math.abs(pair.a.x - pair.b.x) > Math.abs(pair.a.y - pair.b.y), up = (d: P) => Math.abs(d.y) > Math.abs(d.x) * 1.5
          if (Math.min(la, lb) < 5 && Math.max(la, lb) < 18) return
          pair.how = level && Math.min(la, lb) >= 5 && up(da) && up(db) && da.y * db.y > 0 ? "tip" : "map"
        }
        if (pair.how === "tip") { this.steer(0, (mid.y - was2.y) * 0.3); return }
        const d = near(angle(a, b) - angle(old[0], old[1])), k = Math.hypot(old[0].x - old[1].x, old[0].y - old[1].y) / (Math.hypot(a.x - b.x, a.y - b.y) || 1)
        this.drag(was2.x, was2.y, mid.x, mid.y); this.zoomAt(mid.x, mid.y, k)
        if (Math.abs(pair.free) < 10) pair.free += d; else this.steer(d, 0, mid)
        return
      }
      if (turning) { if (moved > 3) this.steer((was.x - p.x) * 0.35, (p.y - was.y) * 0.3) } else if (moved > 5) this.drag(was.x, was.y, p.x, p.y)
      held.set(e.pointerId, p)
    })
    const up = (e: PointerEvent) => { const p = at(e); if (held.delete(e.pointerId) && moved <= 5 && !turning && e.type === "pointerup") { if (this.tapped) this.tapped.click(); else this.onPick(this.under(p.x, p.y)) } if (!held.size) this.tapped = undefined; pair = undefined; if (turning) canvas.style.cursor = "grab" }
    canvas.addEventListener("pointerup", up); canvas.addEventListener("pointercancel", up)
    canvas.addEventListener("wheel", (e) => { e.preventDefault(); const p = at(e); this.zoomAt(p.x, p.y, Math.exp(Math.max(-60, Math.min(60, e.deltaY)) * 0.0045)) }, { passive: false })
  }

  // ---- drawing ----

  // Sheets are read a little before they are needed, and let go when they are far from it.
  private near(s: MapSheet, { e, n, w }: Lens, more = 1) {
    const by = (s.kind === "street" ? w * 0.3 : 12_000) * more
    return s.kind === "wide" || w < (s.kind === "street" ? street : city) * 1.6 * more && Math.abs(e - s.e) < s.w / 2 + by && Math.abs(n - s.n) < s.d / 2 + by
  }
  private need(lens: Lens) {
    // Those around the middle first, for each is large.
    const off = (s: MapSheet) => Math.hypot(s.e - lens.e, s.n - lens.n), near = this.list.filter((s) => this.near(s, lens)).sort((a, b) => off(a) - off(b))
    for (const [kind, most] of [["city", 2], ["street", 4]] as const) for (const s of near.filter((s) => s.kind === kind).slice(0, most)) this.load(s)
    if (this.sheets.length > 6) { const far = this.sheets.find((s) => !s.reach && !this.near(s.of, lens, 3)); if (far) { far.dispose(); this.sheets = this.sheets.filter((s) => s !== far) } }
  }
  private layers(dt: number) {
    const { lens } = this, { e, n, w } = lens, [base, ...finer] = this.sheets, skip = this.calm
    this.need(lens)
    let busy = base.step(dt, w * 1.25, 1.55, skip)
    const from = this.steps.reduce<EN>((a, b) => (Math.hypot(a.e - e, a.n - n) <= Math.hypot(b.e - e, b.n - n) ? a : b), this.steps[0] ?? lens)
    for (const t of finer) {
      const wide = t.of.kind === "city", want = t.covers(e, n, wide ? -6000 : -w * 0.1) && w < (wide ? city : street)
      if (want && !t.on) { const c = t.covers(from.e, from.n) && Math.hypot(from.e - e, from.n - n) < w * 0.6 ? from : lens; t.begin(c.e, c.n) } else if (!want && t.on) t.end()
      busy = t.step(dt, Math.min(w * 1.3, Math.hypot(t.raw.w, t.raw.d)), this.playing ? 0.8 : 1.15, skip) || busy
    }
    for (const t of this.sheets) {
      if (t.stale && t.reach > 0) t.walk(this.steps, joined)
      const inner = t.base ? "city" : t.of.kind === "city" ? "street" : ""
      const hole = finer.filter((o) => o.of.kind === inner && o.reach > 0).sort((a, b) => Math.hypot(a.raw.e - e, a.raw.n - n) - Math.hypot(b.raw.e - e, b.raw.n - n))[0]
      busy = t.keep(!hole || hole.fill < 1e8, skip ? 9 : dt) || busy
      t.aim(lens, hole)
      if (t.houses) { t.houses.visible &&= w < 24_000; t.prints!.visible &&= w < 24_000 }
    }
    // Rays to the sheet that is unfolding.
    const now = this.sheets.findLast((t) => t.front !== undefined), t = now?.front ?? 1
    if (now && !this.playing) {
      const ends: [number, number, number][] = [], lim = W * 0.62
      for (let i = 0; i <= 90; i++) { const a = (i / 90) * Math.PI * 2, v = now.reach * (1 + 0.055 * Math.sin(3 * a + 1) + 0.04 * Math.sin(7 * a + 2)), x = now.centre.e + Math.cos(a) * v, y = now.centre.n + Math.sin(a) * v, p = { x: (x - e) * this.s, z: -(y - n) * this.s }, q = this.onPage(p.x, p.z); if (Math.abs(q.x) < lim && q.z > -70 && q.z < 46) ends.push([p.x, (now.highAt(x, y) - this.h0) * this.s * this.ex * (now.base ? 0.7 : 1) + 0.2, p.z]) }
      const from = this.onLand(64, -46); this.rays.set([from.x, 27, from.z], ends, Math.min(1, t * 6) * (1 - Math.max(0, (t - 0.55) / 0.35)), this.lamps)
    } else this.rays.set([0, 0, 0], [], 0, 0)
    return busy
  }
  private step(dt: number) {
    if (!this.opened) { this.sky = this.hour; this.lamps = Number(isNight(this.hour)); return false }
    let busy = false
    const { src } = this
    if (this.plan.length) { const p = this.plan[0]; if ((p.wait -= dt) <= 0) { this.plan.shift(); this.fly(p.lens, p.seconds) } busy = true }
    if (this.playing && src) {
      const c = src.cells[Math.floor(this.at!)]
      this.at = this.at! + dt * (!c?.known ? 60 : c.place === undefined ? 7 : 20)
      if (this.at >= src.cells.length) this.whole()
      else {
        const g = this.ride(), k = this.calm ? 1 : 1 - Math.exp(-dt * 2.4), l = this.lens, w = Math.exp(Math.log(l.w) + Math.log(g.w / l.w) * k), me = en(src.cells[Math.floor(this.at)]), [x, y] = [w * 0.3, w * 0.17]
        this.lens = { w, e: Math.min(me.e + x, Math.max(me.e - x, l.e + (g.e - l.e) * Math.min(1, k * 1.3))), n: Math.min(me.n + y, Math.max(me.n - y, l.n + (g.n - l.n) * Math.min(1, k * 1.3))) }
      }
      busy = true
    }
    if (this.flight) { const f = this.flight; f.t = Math.min(1, f.t + dt / f.seconds); const t = f.t < 0.5 ? 4 * f.t ** 3 : 1 - (-2 * f.t + 2) ** 3 / 2, [e, n, w] = f.of(t); this.lens = { e, n, w }; if (f.t === 1) this.flight = undefined; busy = true }
    if (this.square) {
      const k = 1 - Math.exp(-dt * 7), d = -this.turn, v = this.usual - this.tilt, end = Math.abs(d) < 0.05 && Math.abs(v) < 0.05
      this.look(end ? 0 : this.turn + d * k, this.tilt + (end ? v : v * k)); if (end) { this.tipped = undefined; this.square = false }
      busy = true
    }
    busy = this.settle(dt) || busy
    busy = this.layers(dt) || busy
    if (this.rise < 1 && this.sheets[0].fill > this.lens.w * 0.3) { this.rise = Math.min(1, this.rise + dt / 1.1); busy = true }
    world.uClock.value = this.at === undefined || !src ? 2 : this.at / src.cells.length
    world.uSpread.value = 0.7 / (src?.cells.length ?? 1)
    busy = this.stage.drift(dt) || busy
    busy = this.stage.rig.step(dt) || busy
    const clock = this.hour, way = ((clock - this.sky + 36) % 24) - 12, k = this.calm ? 1 : 1 - Math.exp(-dt * 5)
    this.sky = Math.abs(way) < 0.02 ? clock : (this.sky + way * k + 24) % 24
    const goal = Number(isNight(clock))
    this.lamps = this.calm || Math.abs(goal - this.lamps) < 0.004 ? goal : this.lamps + (goal - this.lamps) * (1 - Math.exp(-dt * 6))
    this.stand()
    return busy || Math.abs(way) >= 0.02 || this.lamps !== goal || this.rise < 1 && this.sheets[0].on && this.sheets[0].fill < 1e8
  }
  // Columns and the way are only made again when something of them has moved: not while the land is turned, for instance.
  private stand() {
    const { e, n, w } = this.lens, now = [e, n, w, this.ex, this.h0, this.at, this.rise, this.lamps, ...this.sheets.flatMap((s) => [s.reach, s.fill])].join()
    if (now === this.drawn) return
    this.drawn = now
    this.columns.mesh.visible = this.mark.mesh.visible = !!this.src
    if (!this.src) { this.piles = []; this.trail.visible = false; return }
    this.raise(); this.road()
    const s = this.spot()
    this.mark.arrange(s && this.rise > 0.9 ? [{ ...s, w: 1.3, h: 1.3, d: 1.3 }] : [], () => undefined); this.mark.settle(); this.mark.paint(() => new Color(you), () => 0.45, true)
  }
  get dark() { return this.lamps > 0.5 }
  private draw() {
    world.uNight.value = this.lamps
    world.uSky.value.copy(moodAt(this.sky, this.lamps).back)
    for (const b of [this.columns, this.mark]) b.uniforms.uNight.value = this.lamps
    this.stage.draw(this.sky, this.lamps)
    world.uFar.value.copy(this.stage.ground.uniforms.uFar.value)
    if (this.src && this.opened) this.write(); else this.tags = this.edges = []
    for (const f of this.frames) f()
  }
  wake() {
    if (this.frame || this.gone) return
    this.last = performance.now()
    const tick = (t: number) => { const dt = Math.min(0.05, Math.max(0, (t - this.last) / 1000)); this.last = t; const busy = this.step(dt); this.draw(); this.frame = busy ? requestAnimationFrame(tick) : 0 }
    this.frame = requestAnimationFrame(tick)
  }
  dispose() { this.gone = true; cancelAnimationFrame(this.frame); dropSheets(); for (const s of this.sheets) s.dispose(); this.stage.dispose() }
}

// Hours, as on all the blocks, or minutes when it is not even one.
const span = (ms: number) => (ms < 3_600_000 ? `${Math.round(ms / 60_000)} 分` : hours(ms))
// How long words are, about: as they are not on the page yet.
const long = (s: string) => [...s].reduce((n, c) => n + (c > "\u2e80" ? 13 : 8), 0)
// Of ways between the same ends only those that run elsewhere than a later one, whichever way they were gone.
function apart(ways: Step[][]) {
  const kept = new Map<string, Step[][]>()
  const off = (p: EN, way: EN[]) => Math.min(...way.slice(1).map((b, i) => {
    const a = way[i], [x, y] = [b.e - a.e, b.n - a.n], t = Math.min(1, Math.max(0, ((p.e - a.e) * x + (p.n - a.n) * y) / (x * x + y * y || 1)))
    return Math.hypot(p.e - a.e - x * t, p.n - a.n - y * t)
  }))
  for (const way of ways.toReversed()) {
    const [a, b] = [way[0], way.at(-1)!], key = [a, b].map((p) => `${Math.round(p.e / 50)} ${Math.round(p.n / 50)}`).sort().join(), same = kept.get(key) ?? []
    const close = Math.max(150, Math.hypot(a.e - b.e, a.n - b.n) * 0.03)
    if (!same.some((o) => way.every((p) => off(p, o) < close) && o.every((p) => off(p, way) < close))) kept.set(key, [...same, way])
  }
  return [...kept.values()].flat().reverse()
}
// A step that was not reached without a break stands by itself.
const joined = (_: Step, b: Step) => !!b.on
