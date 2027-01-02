// Everything the page shows is one yard: each view is another arrangement of the same blocks, seen through a long lens.
import { Box3, Color, MathUtils, Mesh, Vector3, type Material, type Vector2, type Vector4 } from "three"
import { addDays, clock as clockOf, dayOf, hours, monthDay, startOfDay, thisDay, weekdayName } from "../data"
import { isNight } from "../light"
import { bins, type App, type Day } from "../range"
import { roll, sound } from "../sound"
import { timed } from "../tracks"
import { visits } from "../tracks/browser"
import type { Rec } from "../tracks/track"
import { Blocks, type Place } from "./blocks"
import { Cabin, place as room, type Seen } from "./cabin"
import { Gantry, lit, loadModels, release } from "./gantry"
import { Stacks, type Moment } from "./hands"
import { board, keys, mouse } from "./keys"
import { BED, D, dayPlaces, heightOf, lane0, monthPlaces, pilePlaces, pitch, rowBehind, rowOf, rowPitch, topOf, type Pile } from "./layouts"
import { cellsOf, type Cell, type Curve, type Detail, type Lane, type Session } from "./model"
import { day as tone, you } from "./paint"
import type { Shot } from "./rig"
import { curveKinds, curves, DayParts, type Rest } from "./scene-day"
import { rad, Stage, towards, type Pad } from "./stage"
import { base, dayDepth, Terrain } from "./terrain"
import { Labels, ready, type Label } from "./text"
import { nearest, topicOf, type Topic } from "./topic"

export type View = "day" | "month" | "apps" | "year"
type CurveHit = { [K in Curve]: { kind: K; bin: number } }[Curve]
export type Hit =
  | { kind: "record"; bin: number; record: Rec; lane: Lane }
  | { kind: "lane"; bin: number; lane: Lane }
  | { kind: "session"; bin: number; session: Session; lane: Lane }
  | { kind: "cell"; bin: number; cell: Cell }
  | { kind: "rest"; bin: number; rest: Rest }
  | CurveHit
  | { kind: "bin"; bin: number }
  | { kind: "day"; bin: number; date: string; record?: Rec } // one that was looked for
  | { kind: "pile"; pile: Pile }
  | { kind: "month"; date: string; ms: number } // of a year: its first day, and how long on any device
  | { kind: "key"; key: number }
  | { kind: "keys"; click: boolean } // all of them, or the mouse
  | { kind: "room" } // the one on the gantry
  | { kind: "seen"; seen: Seen } // something in there
// Records by their id, and those that stand in no lane.
type Focus = { app?: string; found?: Set<string>; more?: Rec[] }
// What the page asks for. Without days there is only the floor, the gantry and the time.
type Scene = { view: View; date: string; days: Day[]; apps: App[]; colors: Map<string, string>; detail?: Detail; year?: { date: string; day?: Day }[] }

const seams = /* glsl */ `
float side = step(0.5, abs(vFace.z));
float up = step(0.5, vFace.y);
float px = fwidth(vRun);
// A seam every five minutes, ribs every minute.
float seam = 1.0 - smoothstep(0.03, 0.03 + px, abs(fract(vRun + 0.5) - 0.5));
float rib = 0.5 + 0.5 * sin(vRun * 31.4159265);
float inside = smoothstep(0.16, 0.2, vAt.y / vSize.y) * (1.0 - smoothstep(0.8, 0.84, vAt.y / vSize.y));
float near = 1.0 - smoothstep(0.02, 0.09, px);
diffuseColor.rgb *= 1.0 - uDetail * side * (seam * 0.3 * min(1.0, 0.06 / px) + rib * inside * 0.16 * near);
diffuseColor.rgb *= 1.0 - uDetail * side * (1.0 - smoothstep(0.1, 0.12, vAt.y / vSize.y)) * 0.42;
diffuseColor.rgb *= 1.0 - uDetail * up * seam * 0.2 * min(1.0, 0.06 / px);
`

// What the camera can go to; of a time also a stretch.
type Near = Exclude<Extract<Hit, { bin: number } | { kind: "key" | "pile" }>, { kind: "bin" }> | { kind: "bin"; bin: number; to?: number }

const always = 1e6
const beyond = 1.5 // times as far away as something is still beside it, to a hand that moves the camera
const onCurve = (h: Hit | undefined): h is CurveHit => !!h && h.kind in curves
const answers = (h: Hit | undefined) => !!h && h.kind !== "bin" // to a click
const floats = (h: Hit | undefined) => h?.kind === "key" || h?.kind === "keys" || h?.kind === "room" // along with the present
const box = (x0: number, x1: number, y0: number, y1: number, z0: number, z1: number) => new Box3(new Vector3(x0, y0, z0), new Vector3(x1, y1, z1))
// The five minutes at a place, within a block of them.
const binOf = (x: number, from = 0, to = bins) => Math.min(to - 1, Math.max(from, Math.floor(x)))
// What a hit is on, wherever that is. All blocks of a deck share theirs.
const nameOf = (h: Hit) => `${h.kind} ${
  h.kind === "record" ? h.record.id : h.kind === "key" ? h.key : h.kind === "keys" ? h.click : h.kind === "seen" ? h.seen : h.kind === "month" ? h.date : onCurve(h) ? h.bin : h.kind === "lane" ? h.lane.key : h.kind === "session" ? h.session.id : h.kind === "day" ? `${h.date} ${h.record ? h.record.id : ""}` : h.kind === "pile" ? h.pile.app : h.kind === "cell" ? h.cell.deck : h.kind === "rest" ? h.rest.a : ""}`
const laneOf = (h: Hit | Near | undefined) => (h && "lane" in h ? h.lane.key : undefined)
const same = (a: Hit | undefined, b: Hit | undefined) => (a && b ? nameOf(a) === nameOf(b) && ("bin" in a ? a.bin : 0) === ("bin" in b ? b.bin : 0) : a === b)

export class World {
  private disposed = false
  stage: Stage
  parts!: DayParts
  private gantry!: Gantry
  private cabin = new Cabin()
  seated = false // in there
  real = false // and whether the day plays as fast there as it went by
  private head = { turn: 0, tilt: 0 } // which way one looks
  gaze?: Seen // and what one leans towards
  private stacks = new Stacks()
  private spot?: { x: number; z: number; size: number; base: number; beside: boolean } // where they stand, x from the base
  private cells = new Blocks({ cut: 0.16, surface: seams })
  private plates = new Blocks({ cut: 0.08, detail: 0, dim: 0.75 })
  private marks = new Blocks({ cut: 0.06, detail: 0 })
  private edges = new Blocks({ cut: 0, detail: 0, roughness: 0.5 })
  private land = new Terrain()
  private labels = new Labels(1800)
  // The moment the day has been built up to: one clock for the cells, one for all that stands around them.
  clocks = { cells: { value: always }, parts: { value: -always } }

  private scene: Scene = { view: "day", date: thisDay(), days: [], apps: [], colors: new Map() }
  private shown = false // whether the page has asked for anything yet
  private index = 0
  private day?: Day
  private focus: Focus = {}
  private model: Cell[] = []
  private spare: { app: string }[] = []
  private things: { box: Box3; hit: (at: Vector3) => Hit; near?: boolean }[] = []
  private still: { things: number; labels: Label[] } = { things: 0, labels: [] } // those that stand elsewhere than among the lanes
  private finds: { box: Box3; hit: Hit }[] = [] // what was looked for, in the wider views
  private words = 1 // how far the labels of a new view have come in
  hour?: number // of the light; the hour it is now when nothing else is asked for
  private sky?: number // the hour the light has got to on its way there
  private lamps?: number // how far they are on
  calm = false // nothing flies or grows for a person who asked their system for less motion

  // One sweep of a clock over the day, while it is being laid out.
  private sweeps: { clocks: { value: number }[]; from: number; to: number; t: number; seconds: number; lead?: number }[] = []
  // A day played back: how far it has got, and whether it is running.
  at?: number
  playing = false
  private exact?: number // where it stands at one very second

  pointer?: { x: number; y: number } // on the canvas
  private over?: Hit
  private overBox?: Box3
  private selectedBox?: Box3
  selected?: Hit // as it is now, also after the day has been read again
  free = false // the camera is not where the view puts it
  private aim?: Near // but at this, until it is moved by hand
  private awaited?: Rec // to go to as soon as it stands there, unless something else is done first
  // What is selected, or the keys, whichever day is shown. On another one it is looked for as soon as that has been read.
  topic?: Topic
  private sought = false
  private aimed = false // and whether the camera goes along, also past days that have none of it
  private again = false // so does a day that was being played
  private halted?: number // and the time one was stopped at, also past days that have not got as far
  private panels?: (w: number, h: number) => Pad
  private frame = 0
  private resting = false
  private nap = 0 // until something moves again
  private restless = false // since something has been asked for
  private last = 0
  private dark?: boolean

  // The page listens here.
  onHover = (_: Hit | undefined) => {}
  onPick = (_: Hit | undefined) => {}
  onDark = (_: boolean) => {}
  frames = new Set<() => void>() // whatever has to stay where the picture is

  constructor(private canvas: HTMLCanvasElement) {
    this.stage = new Stage(canvas)
    this.cells.uniforms.uClock = this.clocks.cells
    this.labels.clock = this.clocks.parts
    this.stage.ground.uniforms.uClock = this.clocks.parts
    this.edges.mesh.castShadow = false
    this.land.mesh.visible = false
    this.stage.scene.add(this.cells.mesh, this.plates.mesh, this.marks.mesh, this.edges.mesh, this.land.mesh, this.labels.mesh)
    this.listen()
  }

  async open() {
    const [models] = await Promise.all([loadModels(), ready()])
    if (this.disposed) return
    this.parts = new DayParts(models, this.clocks.parts, (l) => this.labels.room(l))
    this.gantry = new Gantry(models)
    this.stacks.open(models)
    this.cabin.open(models)
    this.gantry.group.add(this.cabin.group)
    this.stage.scene.add(this.parts.group, this.gantry.group, this.stacks.group)
    await this.stage.prepare()
  }

  resize(w: number, h: number, ratio: number) {
    this.stage.resize(w, h, ratio)
    if (this.panels) this.stage.pad = this.panels(w, h)
    const shot = this.framed
    if (shot) this.stage.rig.jump(shot)
    this.wake()
  }

  // The page's panels cover another part of the canvas, whatever its size.
  clear(panels: (w: number, h: number) => Pad) {
    this.panels = panels
    this.stage.pad = panels(this.stage.size.w, this.stage.size.h)
    const shot = this.framed
    if (shot) this.stage.rig.goal = shot // whatever way it is going there
    this.wake()
  }

  // ---- what is shown ----

  private get span(): [number, number] { return this.day ? [this.day.start, this.day.end] : [startOfDay(this.scene.date), startOfDay(addDays(this.scene.date, 1))] }
  timeAt(bin: number) { const [a, b] = this.span; return a + (bin / bins) * (b - a) }
  binAt(ms: number) { const [a, b] = this.span; return ((ms - a) / (b - a)) * bins }
  // How far the day has got.
  get now() { return Math.min(bins, Math.max(0, this.binAt(Date.now()))) }
  // Where the gantry waits: at the present, or where a finished day left off.
  private get home() {
    const { day } = this
    if (!day?.finished) return this.now
    const last = Math.max(day.states.findLastIndex((s) => s === "desk" || s === "some" || s === "vr"), ...day.records.filter(timed).map((r) => Math.floor(this.binAt(r.at))))
    const at = last < 0 ? day.states.lastIndexOf("unsure") : last
    return at < 0 ? bins / 2 : Math.min(bins, at + 4)
  }
  private get reading() { return this.shown && this.scene.view === "day" && !this.day }
  // Whether anything tells about the devices that day.
  private get known() { return !!this.day?.states.some(Boolean) }
  get begin() { return Math.min(Math.max(0, this.parts.first), this.now) }

  show(next: Scene) {
    const before = this.scene
    const first = !this.shown
    this.shown = true
    const turned = !first && (next.view !== before.view || next.date !== before.date), flipped = turned && next.view === before.view
    const arrived = next.view === "day" && !!next.detail && (turned || first || before.detail?.date !== next.date)
    const old = before.days === next.days ? undefined : new Map(this.model.map((c, i) => [`${before.days[c.day].date} ${c.deck} ${c.bin}`, i]))
    const began = !before.days.some((d) => d.date === next.date) && next.days.some((d) => d.date === next.date)
    this.scene = next
    this.index = next.days.findIndex((d) => d.date === next.date)
    this.day = next.days[this.index]
    if (old) this.model = cellsOf(next.days)
    if (turned) {
      sound(flipped ? "flip" : `view-${next.view}`)
      if (next.view !== "day") { this.seated = false; this.gaze = undefined }
      if (flipped) this.keep(); else { this.whole(); this.letGo(); this.topic = undefined; this.sought = this.again = false }
      this.hover(undefined); this.words = -0.5
      if (this.awaited && (next.view !== "day" || dayOf(this.awaited.at) !== next.date)) this.awaited = undefined
    }

    const { places, labels } = this.arrangement()
    // Cells already here travel from where they are; new ones rise where they belong.
    // A year comes in by the month; what is on its way already is not sent off again each time.
    if (first || turned || old || next.apps !== before.apps) this.cells.arrange(places, old && ((i) => { const c = this.model[i] as Cell | undefined; return c && old.get(`${next.days[c.day].date} ${c.deck} ${c.bin}`) }))
    this.paint()
    this.furnish(labels, turned || first)
    // A time of the day may have been gone to before all of it was read.
    const whole = this.at === undefined
    if (!whole) { this.at = Math.min(this.now, this.halted ?? this.at!); this.moment() }
    if (this.aim?.kind === "bin" && this.aim.bin >= this.now) this.letGo()
    if (turned) this.selected = undefined
    this.hold(this.selected)
    if (this.topic && this.complete && !this.awaited && (this.sought || (!this.selected && this.aim?.kind !== "key"))) this.resume(this.topic)
    // What the camera has gone to may stand elsewhere since.
    else if (this.aim?.kind === "key") this.stage.rig.goal = this.near(this.aim)
    else if (this.aim && this.selected && ("bin" in this.selected || this.selected.kind === "pile")) this.stage.rig.goal = this.near((this.aim = this.selected))
    if (began && next.view === "day" && whole) this.sweep([this.clocks.cells], 1.3, true)
    if (arrived && whole) this.sweep([this.clocks.parts], began ? 1.3 : 0.9, false)
    if (next.view !== "day") this.clocks.parts.value = always
    if (first) this.stage.rig.jump(this.opening())
    if (!this.reading && (first || !this.free)) this.cut(before, first || began)
    if (this.awaited && !this.visit(this.awaited) && this.complete) { this.topic = undefined; this.sought = false; this.reset() } // it stands nowhere
    if (arrived && whole && (this.again || (this.seated && this.day?.finished))) this.play()
    this.wake()
  }

  // Another day is looked at for the same: from where the camera is, at the same time of the day, or being played.
  private keep() {
    this.sought = !!this.topic
    if (this.aim && this.aim.kind !== "bin") { this.aim = undefined; this.stage.rig.ride(this.carrier) }
    if (this.playing) { this.again = true; this.playing = false; this.at = undefined; this.moment() } else this.halted ??= this.at
  }
  // Whether all there is to what is shown has been read.
  private get complete() { return this.scene.view === "day" ? !!this.day && (!!this.scene.detail || !this.day.last) : !!this.day }
  // And whether what is open waits for that.
  get due() { return !this.complete && (this.sought || !!this.awaited) }
  private resume({ name, title, bin }: Topic) {
    this.sought = false
    const hit = name === "keys" ? (this.stacks.group.visible ? { kind: "key", key: 0 } as const : undefined)
      : name === "sleep" ? this.night
      : name in curves && bin === undefined ? this.peak(name as Curve)
      : nearest({ name, title, bin }, this.things.map((t) => (bin) => t.hit(new Vector3(bin + 0.5, 0, 0))))
    if (hit?.kind !== "key") this.hold(hit)
    if (!this.aimed) return
    if (hit) return this.approach(hit as Near)
    this.letGo()
    this.aimed = true
  }

  emphasize(focus: Focus) { this.focus = focus; this.paint(); this.pile(); this.wake() }

  // The present moves on by itself.
  tick() { if (!this.shown) return; this.follow(); this.wake() }

  private tint(app: string) { return new Color(this.scene.colors.get(app.toLowerCase()) ?? tone.other) }

  private paint() {
    const { view, colors, year } = this.scene
    const [pale, grey] = [new Color(tone.plate), new Color(tone.other)]
    const app = this.focus.app?.toLowerCase()
    this.cells.paint((i) => {
      const c = this.model[i] as Cell | undefined
      const name = (c?.app ?? this.spare[i - this.model.length]?.app ?? "").toLowerCase()
      if (!colors.size) return pale // white until the ranking of the days around says which paint is whose
      if (app) return name === app ? this.tint(name) : pale
      if (this.focus.found || (view === "day" && c?.day !== this.index)) return pale
      // What was only seen to be in front keeps in the background.
      return this.cells.places[i]?.solid === 1 ? this.tint(name) : this.tint(name).lerp(grey, 0.5)
    })
    this.parts?.light(this.focus.found)
    if (view === "year" && year) {
      this.land.arrange(year.map((d) => d.day), app)
      this.land.dye(app ? this.tint(app) : undefined)
    }
    this.mark()
  }

  private pile() {
    const { scene: { view, date, detail, colors }, focus: { app } } = this
    if (view === "day") this.stacks.build(date, detail?.presses ?? [], colors, app?.toLowerCase())
  }

  // In the wider views what was looked for stands in yellow at its day and hour.
  private mark() {
    const { view, days, year } = this.scene
    const { found, more = [] } = this.focus
    const list = !found ? [] : view === "month" ? days : view === "year" ? (year ?? []).map((d) => d.day) : []
    const spots = list.flatMap((d, i) => [...(d?.records ?? []), ...more.filter((r) => d && r.at >= d.start && r.at < d.end)].flatMap((record) => {
      if (!timed(record) || !found!.has(record.id)) return []
      const x = ((record.at - d!.start) / (d!.end - d!.start)) * bins
      const place: Place = view === "month" ? { x, y: 0.3, z: rowOf(i, list.length) + 3.2, w: 1.5, h: 4.6, d: 1.5 } : { x, y: this.land.top(i, x), z: -(list.length - 1 - i) * dayDepth, w: 1.6, h: 1.6, d: 1.6 }
      return [{ place, hit: { kind: "day", bin: binOf(x), date: d!.date, record } as const }]
    }))
    // On the day itself the lanes light up. What has none stands on the roofs.
    const { day } = this
    if (view === "day" && day) for (const record of more) {
      const x = this.binAt(record.at), bin = Math.floor(x)
      if (x < 0 || x >= bins) continue
      const y = Math.max(0.6, ...this.model.filter((c) => c.day === this.index && c.bin === bin).map((c) => topOf(c) + 1.1))
      spots.push({ place: { x, y, z: 1.6, w: 0.5, h: 0.9, d: 0.5 }, hit: { kind: "day", bin, date: day.date, record } })
    }
    this.finds = spots.map(({ place: { x, y, z, w, h, d }, hit }) => ({ box: box(x - w / 2, x + w / 2, y, y + h, z - d / 2, z + d / 2), hit }))
    this.marks.arrange(spots.map((s) => s.place), () => undefined)
    this.marks.paint(() => new Color(you), () => 0.25, true)
  }

  private arrangement(): { places: Place[]; labels: Label[] } {
    const { view, days, apps, year, colors } = this.scene
    const { model, index } = this
    const labels: Label[] = []
    const put = (b: Box3, hit: (at: Vector3) => Hit, near = false) => this.things.push({ box: b, hit, near })
    const floor = (text: string, x: number, z: number, size: number, more: Partial<Label> = {}) => labels.push({ text, x, y: 0, z, size, on: "floor", color: tone.ink, face: "wide", ...more })
    const ruler = (z: number, size: number) => { for (let h = 0; h <= 24; h += 3) floor(String((h + 6) % 24).padStart(2, "0"), h * 12 + 0.6, z, size) }
    this.things = []
    const { places, piles, spare } = pilePlaces(model, apps)
    this.spare = spare
    const packed = spare.map((s) => s.place)
    const away = (list: Place[]) => list.map((p): Place => ({ ...p, hide: true }))

    if (view === "apps") {
      for (const p of piles) {
        floor(p.app, p.x - 5.1, 6.6, 1.9, { face: "plain", max: 11.8, shrink: true })
        floor(hours(p.ms), p.x - 5.2, 10.4, 2.5)
        put(box(p.x - 5.3, p.x + 5.3, 0, p.top, -4, 4), () => ({ kind: "pile", pile: p }))
        put(box(p.x - 5.3, p.x + 5.3, 0, 0.1, 4.4, 10.9), () => ({ kind: "pile", pile: p }))
      }
      return { places: [...places, ...packed], labels }
    }
    if (view === "year") {
      const list = year ?? []
      const z = (i: number) => -(list.length - 1 - i) * dayDepth
      for (const [month, days] of Map.groupBy(list, (d) => d.date.slice(5, 7))) {
        if (days.length < 8) continue
        const middle = z(list.indexOf(days[0]) + days.length / 2)
        const ms = days.reduce((n, d) => n + (d.day?.activeMs ?? 0), 0)
        floor(String(Number(month)), -5, middle + (ms ? 0 : 2), 6.5, { align: "right" })
        if (ms) floor(hours(ms), -5, middle + 6.4, 3, { align: "right", color: tone.soft })
        put(box(-17, -3.5, 0, 0.1, middle - 7, middle + 7), () => ({ kind: "month", date: days[0].date, ms }))
      }
      ruler(9, 5.4)
      put(box(0, bins, 0, base, z(0), 0), (p) => ({ kind: "day", bin: binOf(p.x), date: list[Math.min(list.length - 1, Math.max(0, Math.round(list.length - 1 + p.z / dayDepth)))].date }))
      return { places: [...away(places), ...away(packed)], labels }
    }
    if (view === "month") {
      days.forEach((d, i) => {
        const z = rowOf(i, days.length)
        const color = /[六日]/.test(weekdayName(d.date)) ? tone.ink : tone.soft
        floor(monthDay(d.date), -9, z + 0.1, 3.5, { color, align: "right" })
        floor(weekdayName(d.date).slice(1), -6.6, z + 0.1, 2.8, { color, face: "plain" })
        // Without idle detection the hours are worked out from keys and clicks.
        if (d.activeMs) floor(`${d.estimatedMs > d.activeMs / 2 ? "≈" : ""}${hours(d.activeMs)}`, bins + 3, z + 0.1, 3.5)
        put(box(-26, bins + 16, 0, 2.6, z - rowPitch / 2, z + rowPitch / 2), (p) => ({ kind: "day", bin: binOf(p.x), date: d.date }), true)
      })
      ruler(9.6, 4.8)
      return { places: [...monthPlaces(model, days.length), ...away(packed)], labels }
    }

    // Names on whatever is long enough to carry them.
    for (const c of model) {
      if (c.day !== index || c.left) continue
      const light = !colors.size || this.tint(c.app).getHSL({ h: 0, s: 0, l: 0 }).l > 0.6
      if (c.app && c.kind !== "unsure") labels.push({ text: c.app, x: c.bin + 0.4, y: topOf(c) - heightOf(c) * 0.55, z: D / 2, size: 1.35, on: "front", color: light ? tone.ink : "#ffffff", max: c.length - 0.8, when: c.bin + c.length })
      const run = model.slice(model.indexOf(c)).filter((o) => o.day === index && o.deck === c.deck && o.bin < c.bin + c.length)
      put(box(c.bin, c.bin + c.length, c.deck ? topOf(c) - heightOf(c) : BED, Math.max(...run.map((o) => topOf(o))), -D / 2, D / 2),
        (p) => { const bin = binOf(p.x, c.bin, c.bin + c.length); return { kind: "cell", bin, cell: run.find((o) => o.bin === bin) ?? c } })
    }
    days.forEach((d, i) => {
      const k = index - i
      if (k <= 0) return
      const z = rowBehind(k)
      floor(monthDay(d.date), -3, z + 0.6, 2, { color: tone.soft, align: "right" })
      put(box(-14, bins, 0, 3.4, z - 3, z + 3), (p) => ({ kind: "day", bin: binOf(p.x), date: d.date }), true)
    })
    return { places: [...dayPlaces(model, index), ...away(packed)], labels }
  }

  // Everything but the cells: floor plates, what stands around the day, the words.
  private furnish(labels: Label[], fresh: boolean) {
    const { view, days, year } = this.scene
    const { index, parts, gantry } = this
    const plates: Place[] = [], tints: string[] = []
    const put = (p: Place, tint: string) => { plates.push(p); tints.push(tint) }
    const month = view === "month"
    days.forEach((d, i) => {
      const k = index - i
      const until = d.finished ? bins : Math.max(1, d.last)
      put({ x: until / 2, y: 0, z: month ? rowOf(i, days.length) : k > 0 ? rowBehind(k) : 0, w: until, h: month ? 0.3 : 0.5, d: month ? 6.6 : 2.4, hide: !(month || (view === "day" && k > 0)) }, tone.belt)
    })
    if (month) for (const s of days.flatMap((d) => d.nights.flat())) days.forEach((d, i) => {
      const size = (d.end - d.start) / bins
      const [a, b] = [Math.max(0, (s.start - d.start) / size), Math.min(bins, (s.end - d.start) / size)]
      if (b - a < 0.1 || s.stage === "awake") return
      put({ x: (a + b) / 2, y: 0.3, z: rowOf(i, days.length), w: b - a, h: { deep: 0.9, light: 0.5, asleep: 0.5 }[s.stage] ?? 0.3, d: 5.8 }, { deep: tone.deep, rem: tone.rem, light: tone.light }[s.stage] ?? tone.plain)
    })
    this.plates.arrange(plates)
    this.plates.paint((i) => new Color(tints[i]), undefined, true)

    const onDay = view === "day"
    parts.group.visible = gantry.group.visible = onDay
    this.land.mesh.visible = view === "year"
    if (onDay) {
      this.pile()
      this.cabin.build(this.scene.detail)
    } else this.stacks.group.visible = false
    if (onDay) parts.build(this.day, this.model.filter((c) => c.day === index), this.scene.detail, this.now, this.home, fresh ? undefined : laneOf(this.selected))
    else parts.clear()
    const { ground } = this.stage
    ground.cut(onDay ? parts.holes : [])
    ground.uniforms.uLineAlpha.value = onDay || month ? 1 : 0
    this.still = { things: this.things.length, labels }
    if (onDay) this.line()
    else {
      const land = ((year?.length ?? 0) - 1) * dayDepth
      ;(ground.uniforms.uLines.value as Vector4).set(0, bins, rowOf(0, days.length) - 4, 5)
      ;(ground.uniforms.uKnown.value as Vector4).set(...((month ? [0, bins, rowOf(0, days.length) - 4, 4] : view === "year" ? [0, bins, -land, 0] : [0, 0, 1, 0]) as [number, number, number, number]))
      ;(ground.uniforms.uLanes.value as Vector4).set(lane0, pitch, 0, 0)
      return this.labels.set(labels)
    }
    if (fresh) { gantry.x = this.home; this.stand(undefined) } else this.follow()
  }

  // The lanes, and what lies on the floor in front of them.
  private line() {
    const { parts, gantry, stage: { ground: { uniforms } }, still } = this
    const open = parts.slots[parts.lanes.findIndex((l) => l.key === parts.open)]
    ;(uniforms.uLines.value as Vector4).set(parts.start, bins, -3, parts.front + 0.5)
    ;(uniforms.uKnown.value as Vector4).set(...((this.known ? [parts.start, this.now, -9, parts.front + 0.5] : [0, 0, 1, 0]) as [number, number, number, number]))
    ;(uniforms.uLanes.value as Vector4).set(lane0, pitch, parts.lanes.length, this.home + 3.2)
    ;(uniforms.uOpen.value as Vector2).set(open ? open.a : always, open ? open.b - open.a - pitch : 0)
    this.labels.set([...still.labels, ...parts.labels, ...parts.names,
      { text: monthDay(this.scene.date), x: Math.max(this.home, 60), y: 0, z: parts.front + 17, size: 11, on: "floor", color: tone.ink, alpha: 0.1, face: "wide", align: "right" }])
    gantry.reach(lane0 - pitch / 2, parts.slots.at(-1)?.b ?? lane0 - pitch / 2, pitch)
    this.things.length = still.things
    for (const { min, max, record, session, lane } of parts.spots) this.things.push({
      box: new Box3(min, max), near: !record,
      hit: (p) => record ? { kind: "record", bin: Math.floor((min.x + max.x) / 2), record, lane } : session ? { kind: "session", bin: binOf(p.x, session.bins[0], session.bins.at(-1)! + 1), session, lane } : { kind: "lane", bin: binOf(p.x), lane },
    })
    // The names of the lanes as well, though they lie beside them.
    parts.names.forEach((l, i) => { const { max } = this.belt(parts.lanes[i].key)!; this.things.push({ box: box(l.x - 0.5, l.x + this.labels.room(l) + 0.5, 0, 0.1, l.z - 1.3, l.z + 1.1), hit: () => ({ kind: "lane", bin: binOf(max.x - 1), lane: parts.lanes[i] }) }) })
    // Those that are not measured in every bin are to be had between their readings as well.
    for (const kind of curveKinds) for (const { bin, y } of parts.curves[kind]) {
      const { z, gap } = curves[kind], wide = gap ? 0.5 : 0
      this.things.push({ box: box(bin - wide, bin + 1 + wide, y - 1.2, y + 1.2, z - 0.6, z + 0.6), hit: () => ({ kind, bin }) })
    }
    for (const r of parts.rests) this.things.push({ box: box(r.a, r.b, r.asleep ? -4 : 0, r.asleep ? 0 : 1.9, -2.4, 2.4), hit: (p) => ({ kind: "rest", bin: binOf(p.x, Math.floor(r.a), Math.ceil(r.b)), rest: r }) })
  }
  private belt(lane: string) { return this.parts.spots.find((s) => !s.record && !s.session && s.lane.key === lane) }

  // Lays the sessions of an agent side by side for as long as something of it is open.
  private unfold(lane: string | undefined) {
    const { parts } = this
    if (this.scene.view !== "day" || lane === parts.open || (!parts.open && !parts.lanes.find((l) => l.key === lane)?.sessions.length)) return
    parts.lay(lane, true)
    this.line()
    this.words = -0.3 // or they would lie where a lane still has to leave
  }

  // ---- the clock ----

  private sweep(clocks: { value: number }[], seconds: number, lead: boolean) {
    this.sweeps = this.sweeps.filter((s) => !s.clocks.some((c) => clocks.includes(c)))
    const from = Math.min(this.parts.start, 0) - 6
    for (const c of clocks) c.value = from
    this.sweeps.push({ clocks, from, to: this.now + 8, t: 0, seconds, lead: lead ? this.gantry.x : undefined })
  }

  // Until the camera is out of there.
  get indoors() { return this.seated || this.stage.inside > 0.3 }
  get here() { return this.at ?? this.gantry.x }
  get living() { return this.seated && this.real && this.playing }
  // Goes through the day as it went by, or fast again.
  live(on = !this.real) { this.real = on; if (!this.playing) this.play(); this.wake() }

  // Only the play button and space bar make the sound of the switch.
  togglePlayback() {
    if (this.playing) { this.playing = false; this.wake(); sound("pause") }
    else if (this.day) { sound("play"); this.play() }
  }

  private play(delay = 0.04) {
    if (this.scene.view !== "day" || !this.day) return
    // From the control room there is nothing to see before somebody used a device.
    this.again = false
    this.halted = undefined
    if (this.at === undefined || this.at >= this.now) {
      this.at = Math.max(this.begin, this.seated ? this.day.states.findIndex((s) => s && s !== "sleep") : 0)
      roll(delay)
    }
    this.sweeps = []
    this.playing = true
    this.awaited = undefined
    if (this.aim?.kind === "key") this.look(this.aim); else if (this.aim || this.aimed) this.letGo()
    this.wake()
  }
  seek(bin: number) { this.awaited = this.halted = undefined; this.again = false; this.sweeps = []; this.at = Math.min(this.now, Math.max(this.begin, bin)); this.moment(); this.wake() }
  // What a computer showed at a moment, seen from the desk before it.
  watch(ms: number, device: string) {
    this.seek(this.binAt(ms))
    this.playing = false
    this.exact = this.at
    this.sit(true)
    const { computers = [] } = this.scene.detail ?? {}, i = computers.findIndex((c) => c.device === device)
    if (i >= 0) this.gaze = i ? "right" : "left"
    this.travel(this.seat(), 15)
  }
  // Back to the day as a whole.
  whole() {
    if (this.at === undefined) return
    this.at = this.halted = undefined
    this.playing = false
    this.moment()
    if (this.aim?.kind === "key") this.look(this.aim)
    else if (this.scene.view === "day") { this.letGo(); this.travel(this.shot(), 6) }
    this.wake()
  }

  private moment() {
    const { at } = this
    this.clocks.cells.value = this.clocks.parts.value = at ?? always
    this.parts.follow()
    if (at === undefined) return this.follow()
    this.gantry.x = this.gantry.goal = at
    this.hang(at)
  }

  // Quiet stretches pass quickly, the rest of a day takes about twenty seconds, and four times as long from the control room.
  private pace() {
    const b = Math.floor(this.at!)
    const busy = [0, 1, 2, 3].some((k) => this.day!.states[b + k] || false) && this.day!.states[b] !== "sleep"
    if (this.seated) return busy ? 2 : 24
    return busy ? 11 : 34
  }

  // ---- the gantry ----

  // It goes where the pointer is on the day, and back to its place when that leaves. What is seen from close by it would
  // hide, so it stands aside until that is closed.
  private follow() {
    if (this.scene.view !== "day" || this.at !== undefined || this.reading) return
    if (this.seated) return this.stand(undefined)
    const { selected, over } = this
    if (selected?.kind === "cell") { const from = selected.cell.bin - selected.cell.run; return this.stand(from - 10, this.timeAt(from)) }
    if (selected?.kind === "record") return this.stand(selected.bin - 8, selected.record.at)
    if (onCurve(selected)) return this.stand(selected.bin - 15, this.timeAt(selected.bin))
    if (selected?.kind === "rest") { const { a, b, asleep } = selected.rest; return asleep ? this.stand(b + 6, this.timeAt(b)) : this.stand(a - 10, this.timeAt(a)) }
    this.stand(over && "bin" in over && over.kind !== "day" && over.bin <= this.now ? over.bin + 0.5 : undefined)
  }

  private stand(x: number | undefined, time?: number) {
    this.gantry.goal = x ?? this.home
    this.hang(x, time)
  }

  // The hook comes down to whatever is below, and the sign tells the time.
  private hang(x: number | undefined, time = x === undefined ? this.timeAt(this.home) : this.timeAt(Math.floor(x))) {
    const below = this.model.filter((c) => c.day === this.index && c.bin === Math.floor(x ?? -1))
    this.gantry.hookGoal = below.length ? Math.max(...below.map((c) => topOf(c))) + 0.4 : 3.4
    this.gantry.write(clockOf(time))
  }

  // ---- the camera ----

  // Where it belongs: at the desk, beside a time of the day, or where all of a view is seen.
  shot(): Shot { return this.seated ? this.seat() : this.scene.view === "day" && this.at !== undefined ? this.beside(this.at) : this.overall() }

  private overall(): Shot {
    const { view, days, apps, year } = this.scene
    const { stage, parts } = this
    if (view === "month") return stage.fit(box(-26, bins + 16, 0, 3, rowOf(0, days.length) - 4, 11), { turn: 0, tilt: 54, lens: 18 })
    if (view === "year") return stage.fit(box(-18, bins + 24, 0, 22, -((year?.length ?? 365) - 1) * dayDepth, 12), { turn: -28, tilt: 36, lens: 22 })
    if (view === "apps") {
      const n = Math.max(3, Math.min(12, apps.filter((a) => a.ms >= 150_000).length))
      return stage.fit(box(-n * 6.5, n * 6.5, 0, Math.max(8, Math.ceil((apps[0]?.ms ?? 0) / 3_600_000) * 0.92) + 2, -5, 12), { turn: -24, tilt: 18, lens: 18 })
    }
    // Seen from the present, looking back along the day. A narrow window shows less of it, not all of it smaller.
    const to = Math.max(40, this.home)
    const from = Math.min(to - 60, Math.max(parts.first - 2, to - Math.min(170, Math.max(80, stage.size.w * 0.155))))
    // The keys with their names lie before it all. With few lanes they would be under the strip.
    const { x, z, size } = this.yard, keys = box(this.home + x - (board.w / 2 + 0.6) * size, this.home + x + (mouse + 1.8) * size, 0, 1, z, z + (board.d / 2 + 2.2) * size)
    // From high enough to look into the nights.
    return stage.fit([box(from, to + 12, 0, 14, -8, parts.front + 4), ...(this.stacks.group.visible ? [keys] : [])], { turn: 56, tilt: 20, lens: 38 })
  }

  // On the way through the day it swings from beside the gantry to behind it and back, up and down.
  private beside(at: number, ahead = 0): Shot {
    const way = (at / bins) * 4 * Math.PI, x = at + ahead
    // A narrow window shows less of the day, or all of it would be small.
    const narrow = this.stage.rig.camera.aspect < 1
    return this.stage.fit(box(x - (narrow ? 22 : 36), x + (narrow ? 17 : 25), 0, 19, -7, 18), { turn: 50 - 10 * Math.cos(way), tilt: 15.5 + 4.5 * Math.sin(way), lens: 38, lean: -2 * Math.sin(way) })
  }

  // From behind the desk, over keys and screens, out of the front window.
  private seat(): Shot {
    const { aspect } = this.stage.rig.camera
    // In a narrow window one leans back, and sees more above and below.
    const narrow = aspect < 1
    this.cabin.shape(narrow)
    if (this.gaze) return this.lean(this.gaze)
    const eye = new Vector3(narrow ? 2.3 : 1.85, narrow ? 2.95 : 2.4, 0).applyAxisAngle(new Vector3(0, 1, 0), room.turn).add(room.at)
    // The strip stands before the desk, and hides the more of it the lower the window is.
    const turn = 90 + room.turn / rad + this.head.turn, tilt = Math.max(2, (narrow ? 13.5 : 8) + 5000 / this.stage.size.h + this.head.tilt)
    // The eyes stay where they are while the head turns.
    const far = 4, { x, y, z } = eye.addScaledVector(towards(turn, tilt), -far)
    return { x, y, z, turn, tilt, far, lean: 0, lens: (2 * Math.atan(Math.max(Math.tan(25 * rad), 0.37 / aspect))) / rad, blur: 0 }
  }
  // As close to one thing in there as shows all of it, straight in front of it.
  private lean(seen: Seen): Shot {
    const { stage } = this, { aspect } = stage.rig.camera
    const thing = this.cabin.things.find((t) => t.name === seen)
    if (!thing) { this.gaze = undefined; return this.seat() }
    const at = thing.box.getCenter(new Vector3()), size = thing.box.getSize(new Vector3()), { x, y, z } = thing.facing
    const turn = Math.atan2(x, z) / rad, tilt = Math.max(2, Math.asin(y) / rad)
    // The strip lies over the foot of the picture, and what is said over its head.
    const wide = Math.max(Math.hypot(size.x, size.z), 0.3), tall = Math.max(0.3, size.y / Math.cos(tilt * rad)), free = 1 - 270 / stage.size.h
    // Never so far back that the roof comes between: a high window sees more at once instead.
    const half = Math.max(tall / free, wide / aspect / (aspect < 1 ? 0.94 : 0.82)) / 2, far = Math.min(2.6, half / Math.tan(20 * rad) + 0.05), lens = (2 * Math.atan(half / (far - 0.05))) / rad
    return { x: at.x, y: at.y - (tall * 0.02) / free, z: at.z, turn, tilt, far, lean: 0, lens, blur: 0 }
  }
  // Towards a thing in the room, or back again.
  gazeAt(seen: Seen | undefined) {
    this.gaze = seen === this.gaze ? undefined : seen
    sound(this.gaze ? "pick" : "release")
    this.head = { turn: 0, tilt: 0 }
    this.hover(undefined)
    this.travel(this.seat(), 24)
  }
  sit(on = !this.seated) {
    if (on === this.seated || this.scene.view !== "day") return
    sound(on ? "enter" : "exit")
    this.seated = on
    this.real = false
    this.gaze = undefined
    this.head = { turn: 0, tilt: 0 }
    this.hover(undefined)
    this.letGo()
    // Nothing more happens at the end of a day that is over, so it begins anew.
    if (on && this.at === undefined && this.day?.finished) this.play(0.42) // when the seat clicks into place
    if (on || !this.playing) this.travel(this.shot(), on ? 15 : 10)
    this.wake()
  }

  // What it goes along with: the gantry for whoever sits on it, and the keys for whoever watches them while the day plays.
  // Shots of those are told from there.
  private get carrier() { return this.seated ? this.gantry.x : this.aim?.kind === "key" ? this.stacks.group.position.x : 0 }

  // It leans into its turns on the way, unless a hand moves it.
  private travel(shot: Shot, stiffness: number, via?: Shot, seconds?: number) {
    this.pointed = false
    this.stage.rig.bank = 0.1
    this.stage.rig.go(shot, stiffness, via, seconds)
    this.wake()
  }
  // From wherever it was moved or had gone to.
  private letGo() {
    this.free = this.aimed = false
    this.aim = undefined
    this.stage.rig.ride(this.carrier)
  }
  reset() { this.letGo(); this.awaited = undefined; this.again = false; this.hover(undefined); this.travel(this.shot(), 28) }
  // The same when something else is shown, unless it was moved by hand.
  leave() { if (this.aim || this.aimed || this.awaited) this.reset() }
  // Where it belongs with the page's panels as they are, unless it was moved by hand.
  private get framed() { return !this.shown || this.reading ? undefined : !this.free ? this.shot() : this.aim && this.near(this.aim) }

  // Before anything is known there is the gantry, seen from its foot.
  private opening(ahead = 0): Shot {
    if (this.scene.view !== "day") { const s = this.shot(); return { ...s, far: s.far * 0.78, turn: s.turn + 12, tilt: s.tilt - 8 } }
    this.stage.sharp.set(this.gantry.x, 13, 5.5)
    const x = this.gantry.x + ahead
    return this.stage.fit(box(x - 6, x + 8, 0, 18, -4, 7), { turn: 38, tilt: 5, lens: 46, lean: -5, blur: 0.8 })
  }

  // From one view, or one day, to the next. The blocks are on their way as well, so it first goes where they can be seen flying.
  private cut(before: Scene, late: boolean) {
    const { view, date } = this.scene
    const shot = this.shot()
    if (late || before.view === view && before.date === date) return this.travel(shot, late ? 7 : 13)
    if (before.view !== view) {
      const via = { day: { tilt: 8, turn: 74, size: 0.6 }, month: { tilt: 70, turn: 14, size: 1.12 }, year: { tilt: 58, turn: 6, size: 1.05 }, apps: { tilt: 7, turn: 16, size: 0.62 } }[view]
      return this.travel(shot, 15, { ...shot, tilt: via.tilt, turn: via.turn, far: shot.far * via.size }, 0.3)
    }
    const back = date < before.date
    this.travel(shot, 15, { ...shot, turn: shot.turn + (back ? 7 : -7), tilt: shot.tilt + (back ? -5 : 5), far: shot.far * (back ? 0.8 : 1.16) }, 0.2)
  }

  // Closer to a time of the day, or to one thing on it.
  look(hit: Hit | Near) {
    if (!("bin" in hit) && hit.kind !== "key" && hit.kind !== "pile") return
    if (this.seated) this.sit(false)
    this.awaited = undefined
    this.again = false
    if (hit.kind === "key") { this.topic = topicOf(hit); this.sought = false }
    if (laneOf(hit)) this.unfold(laneOf(hit)) // first, for it moves what is looked at
    this.approach(hit)
    this.aimed = hit.kind !== "bin"
  }
  // The steps are in the line of the pulse.
  stroll(bin: number) { this.look(this.parts.curves.pulse.length ? { kind: "pulse", bin } : { kind: "bin", bin }) }
  private approach(hit: Near) {
    const close = this.free && (!!this.aim || this.aimed)
    this.free = true
    this.aim = hit
    this.stage.rig.ride(this.carrier)
    const shot = this.near(hit)
    // From the whole day it swoops down to a thing first; from one thing to the next it only slides along.
    if (shot.blur === 1 && !close) this.travel(shot, 32, { ...shot, turn: shot.turn + 16, tilt: 5, lean: 3, far: shot.far * 0.72 }, 0.22)
    else this.travel(shot, 26)
  }

  private near(hit: Near): Shot {
    const { stage, parts } = this
    // More from the front than the day as a whole, or a leg of the gantry would stand before what it stands over.
    const close = { turn: 38, lens: 44, lean: -4, blur: 1 }
    if (hit.kind === "key") {
      const { z, size } = this.ground, [a, b] = [-board.w / 2 - 0.6, mouse + 1.8].map((x) => x * size), d = (board.d / 2 + 0.6) * size
      return stage.fit(box(a, b, 0, this.stacks.top * size, z - d, z + d), { turn: 14, tilt: 58, lens: 30 })
    }
    // A pile is seen from its foot to its top, with what it is called.
    if (hit.kind === "pile") return stage.fit(box(hit.pile.x - 6.5, hit.pile.x + 6.5, 0, Math.max(9, hit.pile.top + 2), -4, 12), { turn: -31, tilt: 11, lens: 30 })
    const x = hit.bin + 0.5
    // What the band measured is read straight from the front, over a few hours.
    if (onCurve(hit)) {
      const own = parts.curves[hit.kind], { z, frame: [low, high] } = curves[hit.kind]
      const [first, last] = [own[0].bin, own.at(-1)!.bin], long = Math.min(last - first + 6, Math.max(40, stage.size.w / 22))
      const from = Math.min(last + 3 - long, Math.max(first - 3, x - long / 2))
      stage.sharp.set(x, (low + high) / 2, z)
      // From so low that the days behind stay below it.
      return stage.fit(box(from, from + long, low, high, z, z), { turn: 4, tilt: 2, lens: 24, blur: 0.3 })
    }
    // A night is looked down into, with the pulse over it. Grass is seen from as low as it grows.
    if (hit.kind === "rest") {
      const { a, b, asleep } = hit.rest
      if (asleep) { stage.sharp.set((a + b) / 2, -2, 0); return stage.fit(box(a - 3, b + 3, -3, 10, -7, 5), { turn: 22, tilt: 31, lens: 34, lean: -2, blur: 0.3 }) }
      stage.sharp.set(x, 1, 1)
      return stage.fit(box(Math.max(a, x - 11) - 3, Math.min(b, x + 11) + 3, 0, 7, -4, 5), { ...close, tilt: 9 })
    }
    if (hit.kind === "bin" && hit.to !== undefined) { stage.sharp.set((hit.bin + hit.to) / 2, 3, D / 2); return stage.fit(box(hit.bin - 5, hit.to + 5, 0, 11, -3, 6), { turn: 40, tilt: 16, lens: 34, lean: -1.5, blur: 0.35 }) }
    if (hit.kind === "cell") {
      const [a, b] = [Math.max(hit.cell.bin - hit.cell.run, x - 12), Math.min(hit.cell.bin - hit.cell.run + hit.cell.length, x + 12)]
      stage.sharp.set(x, Math.min(5, topOf(hit.cell)), D / 2)
      return stage.fit(box(a - 5, b + 5, 0, Math.max(8, topOf(hit.cell)) + 3, -4, 6), { ...close, tilt: 10 })
    }
    if (hit.kind === "record") {
      const { min, max } = parts.spots.find((s) => s.record?.id === hit.record.id)!, z = (min.z + max.z) / 2
      stage.sharp.set(x, 1, z)
      // Between the rows of an open lane one looks down from higher up, or the next would hide it.
      return stage.fit(box(x - 3, x + 3, 0, 6, z - 3, z + 3), { ...close, tilt: hit.lane.key === parts.open ? 38 : 17 })
    }
    if (hit.kind === "lane" || hit.kind === "session") {
      const at = parts.lanes.findIndex((l) => l.key === hit.lane.key), { a } = parts.slots[at]
      // A lane lies flat and is as long as the day, so it is read from above, over the hours: all of it, or as much as there is room for, but eight hours at least.
      const { min, max } = this.belt(hit.lane.key)!
      const { pad, size } = stage
      const long = Math.min(Math.max(96, size.w / 13), Math.max(36, max.x - min.x)), spare = Math.max(0, long - (max.x - min.x)) / 2
      const from = Math.min(max.x + spare - long, Math.max(min.x - spare, x - long / 2))
      // With the names, where they stand close behind its end.
      const end = from + long, to = parts.names[at].x - end < 24 && end >= max.x ? Math.max(...parts.names.map((l) => l.x + this.labels.room(l))) + 2 : end + 8
      // What is left of the height goes to what stands behind it, not to the empty floor before the hours.
      const tilt = 62, front = parts.front + 5
      const deep = (((to - from) / (size.w - pad.left - pad.right)) * (size.h - pad.top - pad.bottom)) / Math.sin(tilt * rad)
      return stage.fit(box(from - 2, to, 0, 1, Math.min(a - 3.2, Math.max(-8, front - deep)), front), { turn: 0, tilt, lens: 24 })
    }
    stage.sharp.set(x, 3, D / 2)
    return stage.fit(box(hit.bin - 30, hit.bin + 18, 0, 15, -3, 13), { turn: 44, tilt: 17, lens: 34, lean: -1.5, blur: 0.35 })
  }

  // Goes to a record, or waits for its day to be there. Whether it went.
  visit(r: Rec) {
    const spot = this.parts.spots.find((s) => s.record?.id === r.id)
    if (!spot) {
      // A page that was opened stands in no lane, so it is only gone to its time.
      if (r.key === visits.key && this.scene.detail && dayOf(r.at) === this.scene.date) { this.look({ kind: "bin", bin: Math.floor(this.binAt(r.at)) }); return true }
      this.awaited = r
      return false
    }
    const at = spot.min.clone().add(spot.max).multiplyScalar(0.5)
    if (this.at !== undefined && at.x > this.at) this.whole() // or it would not be there yet
    const hit = { kind: "record", bin: Math.floor(at.x), record: spot.record!, lane: spot.lane } as const
    this.look(hit)
    this.select(hit)
    return true
  }

  // What was slept until this day, the longest of it, the moment the pulse or stress was highest or blood oxygen lowest, and the pile of an app.
  get sleeps() { return this.parts.rests.filter((r) => r.asleep && this.day?.nights.flat().some((s) => s.start < this.timeAt(r.b) && s.end > this.timeAt(r.a))) }
  asleep(rest: Rest): Hit { return { kind: "rest", bin: Math.floor((rest.a + rest.b) / 2), rest } }
  get night() { const [longest] = this.sleeps.sort((x, y) => y.b - y.a - (x.b - x.a)); return longest && this.asleep(longest) }
  peak(kind: Curve): Hit | undefined {
    const top = this.parts.curves[kind].filter((b) => b.bin >= 0).sort((x, y) => (kind === "oxygen" ? x.y - y.y : y.y - x.y))[0]
    return top && { kind, bin: top.bin }
  }
  pileOf(app: string) { return this.things.map((t) => t.hit(t.box.min)).find((h) => h.kind === "pile" && h.pile.app.toLowerCase() === app.toLowerCase()) }

  private moved() { this.free = true; this.aimed = false; this.aim = this.awaited = undefined; this.stage.rig.ride(this.carrier) }
  // Neither at the whole of what is shown nor at the one thing that is open.
  get astray() { return this.seated || (this.at !== undefined ? !this.playing : this.free && !this.aimed) }

  // What fingers or a wheel do without resting is one movement. Once it has led out of the control room, it does nothing more.
  private movement = { last: 0, zoom: 1, out: false }
  private get spent() {
    const now = performance.now()
    if (now - this.movement.last > 250) this.movement = { last: now, zoom: 1, out: false }
    this.movement.last = now
    return this.movement.out
  }

  // Moves the camera over the floor by as much as the pointer moved on the screen, or turns the head by as much.
  private pan(dx: number, dy: number, stiffness: number) {
    if (this.spent) return
    if (this.seated) {
      this.gaze = undefined
      const { goal } = this.stage.rig, angle = this.stage.unit(goal) / goal.far / rad
      this.head = { turn: MathUtils.clamp(this.head.turn + dx * angle, -95, 95), tilt: MathUtils.clamp(this.head.tilt - dy * angle, -9, 38) }
      return this.travel(this.seat(), stiffness)
    }
    this.moved()
    const held = this.held(), unit = this.stage.unit(held)
    const [s, c] = [Math.sin(held.turn * rad), Math.cos(held.turn * rad)]
    const side = -dx * unit
    // Seen straight from the front there is no floor to hold on to, so it goes up and down.
    const upright = held.tilt < 8, away = upright ? 0 : (-dy * unit) / Math.sin(held.tilt * rad)
    this.steer({ ...held, x: held.x + side * c + away * s, y: held.y + (upright ? dy * unit : 0), z: held.z - side * s + away * c }, stiffness)
  }

  private zoom(by: number, x: number, y: number) {
    if (this.spent) return
    if (this.seated) {
      this.movement.zoom *= by
      this.movement.out = this.movement.zoom > 1.2
      if (this.movement.out) { if (this.gaze) this.gazeAt(undefined); else this.sit(false) }
      return
    }
    this.moved()
    const held = this.held(), all = this.overall(), half = (lens: number) => Math.tan((lens * rad) / 2)
    // Until about a dozen units fill the height, or half as much again as all there is, whatever the lens. What began beyond that stays.
    const least = Math.min(held.far, 6 / half(held.lens)), most = Math.max(held.far, (all.far * 1.5 * half(all.lens)) / half(held.lens))
    const far = Math.min(most, Math.max(least, held.far * by)), k = 1 - far / held.far
    const p = this.grip(x, y, held)
    this.steer({ ...held, far, x: held.x + (p.x - held.x) * k, y: held.y + (p.y - held.y) * k, z: held.z + (p.z - held.z) * k }, 90)
  }

  // Where the camera goes to, told by what a hand takes hold of: the floor it looks at, unless that lies far behind what it is
  // about. Seen from low down it does, and moving about a point back there would throw the camera around.
  private held(): Shot {
    const { thing, ...goal } = this.stage.rig.goal
    const floor = goal.far + goal.y / Math.sin(goal.tilt * rad), about = thing ?? goal.far
    const far = floor <= about * beyond ? floor : about
    const { x, y, z } = new Vector3(goal.x, goal.y, goal.z).addScaledVector(towards(goal.turn, goal.tilt), goal.far - far)
    return { ...goal, x, y: far === floor ? 0 : y, z, far }
  }
  // What lies under a point of the canvas and stays there while the camera comes closer, never far behind what is held.
  private grip(x: number, y: number, held: Shot) {
    const { origin, direction } = this.stage.ray(x, y), back = towards(held.turn, held.tilt), middle = new Vector3(held.x, held.y, held.z)
    const even = middle.clone().sub(origin).dot(back) / direction.dot(back)
    if (!(even > 0)) return middle
    const p = this.under(x, y)?.spot ?? this.stage.floor(x, y)
    return p && p.distanceTo(origin) <= even * beyond ? p : origin.addScaledVector(direction, even)
  }

  // By hand: straight there, upright and with everything sharp.
  private steer(shot: Shot, stiffness: number) {
    this.stage.rig.bank = 0
    this.stage.rig.steer(this.within({ ...shot, lean: 0, blur: 0 }), stiffness)
    this.wake()
  }

  // The camera never leaves the yard, nor goes under the floor. What it looks at may lie outside to begin with.
  private within(s: Shot): Shot {
    const all = this.things.reduce((b, o) => b.union(o.box), new Box3())
    if (all.isEmpty()) return s
    const { x, y, z } = this.held()
    all.expandByPoint(new Vector3(x, y, z)).expandByPoint(new Vector3(0, 0, 12))
    // Up to where everything would leave the picture at its foot.
    const low = 1.5 - s.far * Math.sin(s.tilt * rad), high = all.max.y + s.far * Math.tan((s.lens * rad) / 2)
    return { ...s, x: Math.min(all.max.x, Math.max(all.min.x, s.x)), y: Math.max(low, Math.min(high, s.y)), z: Math.min(all.max.z, Math.max(all.min.z, s.z)) }
  }

  // ---- the pointer ----

  private listen() {
    const { canvas } = this
    const down = new Map<number, { x: number; y: number }>() // where the mouse is held, or every finger is
    let moved = false
    canvas.addEventListener("pointerdown", (e) => {
      if (e.button) return
      canvas.setPointerCapture(e.pointerId)
      down.set(e.pointerId, { x: e.offsetX, y: e.offsetY })
      moved = down.size > 1
    })
    canvas.addEventListener("pointermove", (e) => {
      const at = { x: e.offsetX, y: e.offsetY }, was = down.get(e.pointerId)
      if (!was) {
        const { w, h } = this.stage.size
        if (e.pointerType === "mouse" && !this.calm) this.stage.rig.sway = { x: (at.x / w) * 2 - 1, y: (at.y / h) * 2 - 1 }
        return this.point(at)
      }
      const [dx, dy] = [at.x - was.x, at.y - was.y]
      if (!moved && Math.hypot(dx, dy) < 5) return
      moved = true
      down.set(e.pointerId, at)
      canvas.style.cursor = "grabbing"
      this.pan(dx / down.size, dy / down.size, 220)
      const other = [...down].find(([id]) => id !== e.pointerId)?.[1]
      if (!other) return
      const apart = (p: { x: number; y: number }) => Math.max(1, Math.hypot(p.x - other.x, p.y - other.y))
      this.zoom(apart(was) / apart(at), (at.x + other.x) / 2, (at.y + other.y) / 2)
    })
    const release = (e: PointerEvent) => {
      const held = down.delete(e.pointerId)
      if (down.size) return
      canvas.style.cursor = "grab"
      if (!held || moved || e.type !== "pointerup") return
      const hit = e.pointerType === "touch" ? this.touched(e.offsetX, e.offsetY) : this.under(e.offsetX, e.offsetY)?.hit
      if (this.seated) { if (this.gaze || hit) this.gazeAt(hit?.kind === "seen" ? hit.seen : undefined) } else this.onPick(hit)
    }
    canvas.addEventListener("pointerup", release)
    canvas.addEventListener("pointercancel", release)
    canvas.addEventListener("pointerleave", () => this.point(undefined))
    canvas.addEventListener("wheel", (e) => {
      e.preventDefault()
      // A mouse wheel moves in steps of a hundred or more; anything finer is two fingers on a trackpad.
      const wheel = e.deltaMode === 1 || (!e.deltaX && Math.abs(e.deltaY) >= 100)
      if (e.ctrlKey || wheel) this.zoom(Math.exp((e.ctrlKey && !wheel ? 0.01 : 0.0011) * e.deltaY * (e.deltaMode === 1 ? 30 : 1)), e.offsetX, e.offsetY)
      else this.pan(-e.deltaX, -e.deltaY, 160)
    }, { passive: false })
  }

  // A finger is wider than most things here: what lies next to it counts where it hit nothing but the floor.
  private touched(x: number, y: number): Hit | undefined {
    const straight = this.under(x, y)?.hit
    if (straight && straight.kind !== "bin") return straight
    for (let i = 0; i < 8; i++) {
      const hit = this.under(x + 10 * Math.cos((i * Math.PI) / 4), y + 10 * Math.sin((i * Math.PI) / 4))?.hit
      if (hit && hit.kind !== "bin") return hit
    }
    return straight
  }

  // The nearest thing under a point of the canvas; on the day's own floor, at least its time.
  private under(x: number, y: number): { hit: Hit; box?: Box3; spot?: Vector3 } | undefined {
    const ray = this.stage.ray(x, y)
    const spot = new Vector3()
    let best: { hit: Hit; box?: Box3; spot?: Vector3 } | undefined
    let near = Infinity
    if (this.seated) {
      for (const { hit, box: b } of this.inside) { const far = ray.intersectBox(b, spot)?.distanceToSquared(ray.origin) ?? Infinity; if (far < near) [near, best] = [far, { hit: hit(), box: b }] }
      return best
    }
    for (const { hit, box: b } of this.finds) {
      const far = ray.intersectBox(b, spot)?.distanceToSquared(ray.origin) ?? Infinity
      if (far < near) [near, best] = [far, { hit, box: b, spot: spot.clone() }]
    }
    if (this.scene.view === "year") {
      const land = this.land.meet(ray)
      // One behind a hill cannot be seen.
      if (!land && !best) for (const t of this.things) { const hit = ray.intersectBox(t.box, spot) && t.hit(spot); if (hit && hit.kind === "month") return { hit, box: t.box } }
      if (!land || (best && near < (land.far + 1) ** 2)) return best
      const z = (land.day - (this.land.rows - 1)) * dayDepth
      return { hit: { kind: "day", bin: land.bin, date: this.scene.year![land.day].date }, box: box(land.bin - 1.5, land.bin + 2.5, land.y - 1, land.y + 1.5, z - 1.5, z + 1.5) }
    }
    if (best) return best
    for (const t of [...this.things, ...this.afloat]) {
      if (!ray.intersectBox(t.box, spot)) continue
      const far = spot.distanceToSquared(ray.origin)
      if (far >= near) continue
      near = far
      // Of a whole row only the part around the pointer is marked.
      best = { hit: t.hit(spot), spot: spot.clone(), box: t.near ? t.box.clone().intersect(box(spot.x - 4, spot.x + 4, 0, 99, -999, 999)) : t.box }
    }
    if (best || this.scene.view !== "day" || !this.day) return best
    const p = this.stage.floor(x, y)
    if (p && p.z > -9 && p.z < this.parts.front + 6 && p.x >= this.parts.start && p.x < this.now) return { hit: { kind: "bin", bin: Math.floor(p.x) } }
  }

  private point(at: { x: number; y: number } | undefined) {
    this.pointer = at
    this.pointed = !!at
    const found = at && this.under(at.x, at.y)
    this.canvas.style.cursor = answers(found?.hit) ? "pointer" : "grab"
    if (this.pinned !== undefined && !answers(found?.hit)) this.hover()
    else this.hover(found?.hit, found?.box)
  }

  // The picture goes on giving way to the pointer for a while after it has stopped. What comes under it is marked, for a
  // click opens that. Once the camera goes somewhere by itself nobody points there until the pointer moves again.
  private pointed = false
  private repoint() {
    if (!this.pointed || !this.pointer || this.seated || floats(this.over)) return
    const hit = this.under(this.pointer.x, this.pointer.y)?.hit
    if (!floats(hit) && !same(hit, this.over)) this.point(this.pointer)
  }

  // Also from outside: the strip at the bottom points at a time as well.
  // The key that is open stays marked while nothing else is pointed at.
  private pinned?: number
  pin(key: number | undefined) { this.pinned = key; if (!this.pointer || this.over?.kind === "key") this.hover() }
  hover(hit: Hit | undefined = this.pinned === undefined ? undefined : { kind: "key", key: this.pinned }, box?: Box3) {
    const changed = !same(hit, this.over)
    this.over = hit
    this.overBox = box
    if (changed) { this.onHover(hit); this.follow() }
    this.wake()
  }

  // What goes along with the present, where it is now.
  private get afloat() {
    if (this.scene.view !== "day") return []
    const { x } = this.gantry, { at } = room
    const boxes: { box: Box3; hit: () => Hit; near?: boolean }[] = [{ box: box(x + at.x - 2.7, x + at.x + 2.7, at.y, at.y + 3.5, at.z - 2.3, at.z + 2.3), hit: () => ({ kind: "room" }) }]
    if (this.stacks.group.visible) {
      for (const click of [false, true]) boxes.push({ box: this.stacks.bed(click), hit: () => ({ kind: "keys", click }) })
      keys.forEach((_, key) => boxes.push({ box: this.stacks.box(key), hit: () => ({ kind: "key", key }) }))
    }
    return boxes
  }
  // And what is in the control room.
  private get inside() { return this.cabin.things.map(({ name, box }) => ({ box: box.translate(new Vector3(this.gantry.x, 0, 0)), hit: (): Hit => ({ kind: "seen", seen: name }) })) }
  get phone() { return this.gaze === "phone" ? this.cabin.watched(this.timeAt(this.here)) : undefined }
  nameOf(seen: Seen) { return this.cabin.computer(seen)?.name ?? "" }

  // What the callout belongs to, and the nearest edge of what is open, in pixels.
  get marked() {
    const { over } = this
    const b = floats(over) ? this.afloat.find((t) => same(t.hit(), over))?.box : over?.kind === "seen" ? this.inside.find((t) => same(t.hit(), over))?.box : this.overBox
    return b && this.stage.covered(b)
  }
  get chosen() {
    const b = this.selectedBox
    if (!b) return
    const { min, max } = b
    const { selected, stage, parts } = this
    if (selected?.kind === "rest" && selected.rest.asleep) { const at = stage.seen(new Vector3(max.x, 0, max.z)); return { side: at, foot: at } }
    if (selected?.kind !== "lane") return { side: stage.seen(new Vector3(max.x, (min.y + max.y) / 2, max.z)), foot: stage.seen(new Vector3(max.x, min.y, max.z)) }
    // A lane is seen from above: it starts at its end, or after its name, or on it at the time it was picked at.
    const name = parts.names[parts.lanes.indexOf(selected.lane)]
    const [end, after] = [max.x, name.x + this.labels.room(name) + 1].map((x) => stage.seen(new Vector3(x, 0, (min.z + max.z) / 2)))
    return { side: after.x < stage.size.w - stage.pad.right + 20 ? after : end, foot: stage.seen(new Vector3(selected.bin + 0.5, max.y, (min.z + max.z) / 2)) }
  }
  // Any five minutes of a block are the whole of it.
  isOpen(hit: Hit | undefined) {
    const { selected } = this
    if (hit?.kind === "seen") return hit.seen === this.gaze
    if (hit?.kind === "lane") return hit.lane.key === laneOf(selected)
    if (hit?.kind === "session" && selected?.kind === "session") return hit.session.id === selected.session.id
    if (hit?.kind === "cell" && selected?.kind === "cell") return hit.cell.deck === selected.cell.deck && hit.cell.bin - hit.cell.run === selected.cell.bin - selected.cell.run
    return !!hit && same(hit, selected)
  }

  select(hit: Hit | undefined) {
    this.topic = hit && topicOf(hit)
    if (onCurve(hit) && hit.bin === (this.peak(hit.kind) as CurveHit | undefined)?.bin) this.topic!.bin = undefined
    this.sought = false
    this.hold(hit)
  }
  private hold(hit: Hit | undefined) {
    const at = hit && "bin" in hit ? hit.bin : 0
    const middle = new Vector3(at + 0.5, 0, 0)
    this.unfold(laneOf(hit))
    // It may have grown since. A block is the one of its deck that reaches those five minutes.
    const thing = hit && this.things.find(({ box: b, hit: of }) => nameOf(of(middle)) === nameOf(hit) && (hit.kind !== "cell" || (b.min.x <= at && b.max.x > at)))
    this.selected = thing?.hit(middle)
    // Of a long block, the part that is looked at.
    this.selectedBox = hit?.kind === "lane" || hit?.kind === "session" || hit?.kind === "pile" ? thing?.box : thing?.box.clone().intersect(box(at - 12, at + 12, -99, 99, -999, 999))
    this.outline(thing?.box)
    this.follow()
    this.wake()
  }

  // The corners of what was picked, on the side it is seen from, as a viewfinder has them. They travel to the next one.
  private outline(b: Box3 | undefined) {
    if (!b) { if (this.edges.count) this.edges.arrange(this.edges.places.map((p) => ({ ...p, hide: true }))); return }
    const px = this.stage.unit(this.stage.rig.goal, this.selectedBox!.getCenter(new Vector3()))
    const flat = this.selected?.kind === "lane" || this.selected?.kind === "session" || (this.selected?.kind === "rest" && this.selected.rest.asleep)
    const t = Math.max(0.02, px * 2.2), gap = px * 2
    const [x0, x1] = [b.min.x - gap, b.max.x + gap]
    const [v0, v1] = flat ? [b.min.z - gap, b.max.z + gap] : [Math.max(t / 2, b.min.y - gap), b.max.y + gap]
    const n = Math.min(px * 34, 0.35 * Math.min(x1 - x0, v1 - v0)) + t
    const leg = (x: number, v: number, w: number, h: number): Place => flat ? { x, y: b.max.y, z: v, w, h: t, d: h } : { x, y: v - h / 2, z: b.max.z + t / 2, w, h, d: t }
    this.edges.arrange([[x0, 1], [x1, -1]].flatMap(([x, a]) => [[v0, 1], [v1, -1]].flatMap(([v, c]) => [leg(x + (a * (n - t)) / 2, v, n, t), leg(x, v + (c * (n - t)) / 2, t, n)])))
    this.ink()
  }
  // White by night, and on dark paint.
  private ink() {
    const { selected } = this
    const { r, g, b } = selected?.kind === "cell" ? this.tint(selected.cell.app) : new Color(1, 1, 1)
    const white = this.dark || 0.21 * r + 0.72 * g + 0.07 * b < 0.16
    this.edges.paint(() => new Color(white ? "#ffffff" : tone.ink), () => (white ? 0.8 : 0), true)
  }

  // ---- drawing ----

  // Seeking and opening another day never replay skipped presses.
  private advance(by: number) {
    const from = this.at!, now = this.now, to = Math.min(from + by, now)
    this.at = from + by
    if (this.seated) this.cabin.hear(from, to, this.real)
    else this.parts.hear(from, to)
    if (this.at < now) this.moment()
    else this.whole()
  }

  private step(dt: number) {
    let busy = this.cells.step(dt, 1.15)
    busy = this.plates.step(dt, 1.15) || busy
    busy = this.edges.step(dt, 0.25) || busy
    busy = this.marks.step(dt, 0.5) || busy
    busy = this.parts.step(dt) || busy
    if (this.words < 1) { this.words = Math.min(1, this.words + dt * 2); busy = true }
    this.labels.opacity.value = Math.max(0, this.words)
    if (this.land.mesh.visible) busy = this.land.step(dt) || busy
    if (this.playing && this.at !== undefined && !this.living) {
      this.advance(dt * this.pace())
      // A spring trails what it follows by twice the speed over its frequency, so it is sent that far ahead.
      if (this.at !== undefined && !this.free && !this.seated) this.travel(this.beside(this.at, (this.pace() * 2) / 3), 9)
      busy = true
    }
    for (const s of this.sweeps) {
      s.t = Math.min(1, s.t + dt / s.seconds)
      const at = s.from + (s.to - s.from) * (1 - (1 - s.t) ** 2.2)
      for (const c of s.clocks) c.value = s.t === 1 ? always : at
      if (s.lead !== undefined) { // the gantry goes to meet it and comes back along with it, never out of the picture
        const x = Math.min(this.home, Math.max(this.parts.start, at)), k = Math.min(1, s.t * 1.7)
        this.gantry.x = this.gantry.goal = x + (s.lead - x) * (1 - k * k * (3 - 2 * k))
        if (s.t === 1) this.follow(); else this.hang(this.gantry.x)
      }
      this.parts.follow()
      busy = true
    }
    this.sweeps = this.sweeps.filter((s) => s.t < 1)
    // While a day is being read, time runs back to where it begins.
    if (this.reading && !this.calm && this.gantry.goal > 0) {
      this.gantry.goal = Math.max(0, this.gantry.goal - (dt * this.now) / 1.6)
      this.hang(this.gantry.goal)
      busy = true
    }
    const was = this.gantry.x
    if (this.scene.view === "day") busy = this.gantry.step(dt) || busy
    // It would trail behind the gantry like any spring, so it is sent ahead of it.
    if (this.reading && !this.free && !this.seated) this.stage.rig.go(this.opening((((this.gantry.x - was) / (dt || 1)) * 2) / Math.sqrt(30)), 30)
    const { rig } = this.stage
    busy = this.gantry.fold(dt, rig.goal.blur === 1 && rig.now.blur > 0.75) || busy
    busy = this.pass(dt) || busy
    busy = this.handle(dt) || busy
    rig.base = this.carrier
    this.stage.inside += (Number(this.seated) - this.stage.inside) * (1 - Math.exp(-dt * 4))
    busy = this.stage.drift(dt) || busy
    return this.stage.rig.step(dt) || busy
  }

  private get light() { return this.at !== undefined ? (6 + this.at / 12) % 24 : this.hour ?? new Date().getHours() + new Date().getMinutes() / 60 }

  // The light goes through the hours in between, the shorter way round.
  private pass(dt: number) {
    const way = ((this.light - (this.sky ??= this.light) + 36) % 24) - 12
    this.sky = Math.abs(way) < 0.02 ? this.light : (this.sky + way * (1 - Math.exp(-dt * 4)) + 24) % 24
    const goal = Number(isNight(this.light))
    this.lamps ??= goal
    this.lamps = Math.abs(goal - this.lamps) < 0.004 ? goal : this.lamps + (goal - this.lamps) * (1 - Math.exp(-dt * 6))
    return Math.abs(way) >= 0.02 || this.lamps !== goal
  }

  // Where the keys belong: beside the gantry while the day plays, in front of everything while it is seen as a whole.
  private get ground() { return this.at !== undefined ? { x: 12.2, z: 6.8, size: 1 } : this.yard }
  private get yard() { return { x: 14, z: this.parts.front + 15, size: 1.25 } }

  // The keys and the control room as they are at the moment the gantry has come to.
  private handle(dt: number) {
    const { stacks, at, day } = this
    if (this.scene.view !== "day" || !this.scene.detail || !day) { this.spot = undefined; return false }
    const goal = this.ground, base = at ?? this.home, beside = at !== undefined
    const s = (this.spot ??= { ...goal, base, beside })
    // From one place to the other they slide along the day; beside the gantry they keep up with it.
    if (beside !== s.beside) s.x += s.base - base
    Object.assign(s, { base, beside })
    const k = 1 - Math.exp(-dt * 6)
    s.x += (goal.x - s.x) * k; s.z += (goal.z - s.z) * k; s.size += (goal.size - s.size) * k
    stacks.group.position.set(base + s.x, 0, s.z)
    stacks.group.scale.setScalar(s.size)

    // The last five minutes are seen together where the day stands still. In the control room everything stays as it was.
    const x = at ?? this.gantry.x, there = this.seated && beside, mode = there && this.real ? "live" : this.playing ? "run" : "still"
    const m: Moment = { at: x, ms: this.timeAt(x), mode, exact: this.at !== undefined && this.at === this.exact, span: mode === "live" ? 0.8 / 300 : mode === "run" ? this.pace() * 0.2 : there ? Math.min(1, this.pace() * 0.2) : 1 }
    const night = Number(!!this.dark)
    let busy = stacks.follow(m, at ?? bins, { pale: !!this.focus.found, night }, dt)
    busy = this.cabin.follow(m, day, { colors: this.scene.colors, night, going: this.playing }, dt) || busy
    return busy || Math.abs(goal.x - s.x) + Math.abs(goal.z - s.z) > 0.01
  }

  draw() {
    const night = (this.lamps ??= Number(isNight(this.light)))
    lit(night)
    this.gantry.lamp.intensity = night * 150
    for (const words of [this.labels, this.stacks.names]) { words.night.value = night; words.glow.value = night * 0.3 }
    this.land.uniforms.uNight.value = night
    const lamps = this.scene.view === "day" ? 1 : 0
    for (const b of [this.cells, this.plates, this.marks, ...this.parts.blocks, ...this.stacks.blocks, ...this.cabin.blocks]) { b.uniforms.uNight.value = night; b.uniforms.uLamps.value = lamps }
    this.stage.ground.uniforms.uPools.value = lamps
    if (night > 0.5 !== this.dark) { this.dark = night > 0.5; this.ink(); this.onDark(this.dark) }
    this.parts.close(this.labels.close.value = MathUtils.smoothstep(this.stage.rig.now.blur, 0.36, 0.85))
    this.stage.draw((this.sky ??= this.light), night)
    for (const f of this.frames) f()
  }

  // Nothing moves while something else is looked at, which makes way for the same words.
  rest(on: boolean) {
    if (on === this.resting) return
    this.resting = on
    if (on) { cancelAnimationFrame(this.frame); clearTimeout(this.nap); this.frame = 0 } else { this.last = performance.now(); this.wake() }
  }
  wake() {
    this.restless = true
    if (this.frame || !this.parts || this.resting) return
    clearTimeout(this.nap)
    if (!this.living) this.last = performance.now()
    const tick = (t: number) => {
      const past = Math.max(0, (t - this.last) / 1000), dt = Math.min(0.05, past)
      this.last = t
      if (this.living) this.advance(Math.min(1, past) / 300)
      if (this.calm && this.restless && (!this.playing || this.living)) this.settle()
      this.restless = false
      const busy = this.step(dt)
      this.draw()
      this.frame = busy ? requestAnimationFrame(tick) : 0
      this.repoint()
      // A moment goes on while nothing moves in it, and there is no need to draw that.
      if (!busy && this.living) this.nap = window.setTimeout(() => { this.frame = requestAnimationFrame(tick) }, this.cabin.wait({ at: this.at!, ms: this.timeAt(this.at!) }) * 1000)
    }
    this.frame = requestAnimationFrame(tick)
  }

  // Everything where it belongs at once, for whoever wants nothing to move.
  private settle() {
    const { playing } = this
    this.playing = false
    for (let i = 0; i < 200 && this.step(0.05); i++);
    this.playing = playing
  }

  dispose() {
    this.disposed = true
    cancelAnimationFrame(this.frame)
    clearTimeout(this.nap)
    this.frame = 0
    this.stage.scene.traverse((o) => {
      if (!(o instanceof Mesh)) return
      o.geometry.dispose()
      for (const m of [o.material].flat() as Material[]) m.dispose()
    })
    release()
    this.stage.dispose()
  }
}
