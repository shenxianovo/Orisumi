// The control room that hangs on the gantry and looks back along the day. In it is what goes on at the moment the gantry has
// come to: what every computer shows, the hands, the agents at work, the pulse, the phone.
import {
  Box3, BoxGeometry, CanvasTexture, Color, DoubleSide, Group, LinearFilter, LinearMipmapLinearFilter, Mesh, MeshBasicMaterial, MeshStandardMaterial, type Object3D, PlaneGeometry, PointLight, SRGBColorSpace, Vector3,
} from "three"
import { clock } from "../data"
import { bins, type Day } from "../range"
import { strike } from "../sound"
import { trackOf } from "../tracks"
import { isProject } from "../tracks/projects"
import type { Models } from "./gantry"
import { Hands, Played, upTo, type Moment } from "./hands"
import { board, keys, mouse } from "./keys"
import { before, type Computer, type Detail, type Front, type Press } from "./model"
import { day as tone, you, type Colors } from "./paint"

// Where it hangs, from the foot of the gantry, and which way it is turned.
export const place = { at: new Vector3(-0.95, 8.75, 8.1), turn: (-15 * Math.PI) / 180 }

type Pen = CanvasRenderingContext2D
const font = (pen: Pen, size: number, wide = false) => { pen.font = `${wide ? 800 : 600} ${size}px "Archivo Variable", "PingFang SC", "Microsoft YaHei", sans-serif`; pen.fontStretch = wide ? "expanded" : "normal" }
const isLight = (c: string) => { const { r, g, b } = new Color(c).convertLinearToSRGB(); return 0.3 * r + 0.59 * g + 0.11 * b > 0.6 }
const black = "#0a0b0d"

// As many lines as there is room for, broken between words, or anywhere in a script without them.
function lines(pen: Pen, text: string, width: number, most: number) {
  const out: string[] = []
  let line = ""
  const cut = (s: string) => { while (s && pen.measureText(`${s}…`).width > width) s = s.slice(0, -1); return `${s.trimEnd()}…` }
  for (const part of text.match(/[\w.,:;'"()\-/\\@#&]+\s*|\s+|./gu) ?? []) {
    if (!line && pen.measureText(part.trimEnd()).width > width) return [...out, cut(part)]
    if (pen.measureText(line + part).width <= width || !line) { line += part; continue }
    if (out.length === most - 1) return [...out, cut(line)]
    out.push(line.trimEnd()); line = part.trimStart()
  }
  return [...out, line].filter(Boolean)
}

// A flat thing with a picture on it, which is only drawn again when `key` changes.
class Screen {
  mesh: Mesh<PlaneGeometry, MeshBasicMaterial>
  private pen: Pen
  private sheet: CanvasTexture
  private key = ""
  constructor(w: number, h: number, private W: number, private H = Math.round((W * h) / w)) {
    this.pen = Object.assign(document.createElement("canvas"), { width: W, height: this.H }).getContext("2d")!
    this.sheet = new CanvasTexture(this.pen.canvas)
    Object.assign(this.sheet, { minFilter: LinearMipmapLinearFilter, magFilter: LinearFilter, anisotropy: 16, colorSpace: SRGBColorSpace })
    this.mesh = new Mesh(new PlaneGeometry(w, h), new MeshBasicMaterial({ map: this.sheet }))
  }
  draw(key: string, f: (pen: Pen, w: number, h: number) => void) {
    if (key === this.key) return
    this.key = key
    f(this.pen, this.W, this.H)
    this.sheet.needsUpdate = true
  }
}

// What a computer shows: an app and a line about it, or another computer. Nothing while nobody is at it.
type Picture = { app: string; title: string; remote?: string; sure: boolean } | undefined
const keyOf = (p: Picture) => p && `${p.app}\n${p.title}\n${p.remote}\n${p.sure}`

export type Seen = "left" | "right" | "agents" | "phone" | "visor" | "hands"

export class Cabin {
  group = new Group()
  private desk = new Group() // x to the right, z towards whoever sits there
  private hands = new Hands()
  blocks = this.hands.blocks
  private screens = [0, 1].map(() => new Screen(1.28, 0.8, 1024))
  private panel = new Screen(0.54, 0.96, 512)
  private sill = new Screen(1.46, 0.5, 1024) // the same in front of the keys, for a narrow window that has no room beside them
  private call = new Screen(0.27, 0.58, 256)
  private eyes = new Mesh(new PlaneGeometry(0.5, 0.2), new MeshBasicMaterial())
  private tube = new Mesh(new BoxGeometry(1.4, 0.04, 0.3), new MeshBasicMaterial())
  private lamp = new PointLight("#ffe8c4", 0, 7, 1.6)
  private stands: Object3D[] = []
  private console!: Object3D
  private phone!: Object3D
  private playing = false // a video on it: it is dark otherwise, and nothing to lean towards
  private visor!: Object3D
  private narrow = false

  private detail?: Detail
  private played = new Played([])
  private times: number[] = [] // of all presses
  private nextTap = { keyboard: 0, mouse: 0 }
  private clicks: { at: number[]; list: Press[] }[] = [] // on each screen
  private shown: { picture: Picture; since: number }[] = []
  private bright = 0

  constructor() {
    const { group, desk, tube, lamp } = this
    group.position.copy(place.at)
    group.rotation.y = place.turn
    desk.position.set(-1.25, 1.04, 0)
    desk.rotation.y = Math.PI / 2
    tube.position.set(0.3, 3.43, 0)
    lamp.position.set(0.4, 3, 0)
    group.add(desk, tube, lamp)
    // Glass all around and over the desk, for the little of the sky it gives back.
    const glass = new MeshStandardMaterial({ color: "#dfe8ee", transparent: true, opacity: 0.09, roughness: 0.04, side: DoubleSide, depthWrite: false })
    const pane = (w: number, h: number, x: number, y: number, z: number) => { const m = new Mesh(new PlaneGeometry(w, h), glass); m.position.set(x, y, z); group.add(m); return m }
    for (const s of [-1, 1]) { pane(3.8, 2.6, 2.44 * s, 2.1, 0).rotation.y = Math.PI / 2; pane(4.8, 2.6, 0, 2.1, 1.94 * s) }
    pane(2.4, 3.8, -1.25, 3.55, 0).rotation.x = -Math.PI / 2
  }

  open(models: Models) {
    const put = (name: string, x: number, y: number, z: number, turn = 0) => { const m = models.get(name)!.clone(); m.position.set(x, y, z); m.rotation.y = turn; this.desk.add(m); return m }
    this.group.add(models.get("room")!.clone())
    this.hands.open(models)
    this.hands.group.rotation.x = 0.24
    this.desk.add(this.hands.group)
    this.stands = this.screens.map((s) => { const m = put("monitor", 0, 0, -0.62); s.mesh.position.set(0, 0.49, 0.002); return m.add(s.mesh) })
    this.console = put("console", -1.53, 0, -0.36, 0.62)
    this.panel.mesh.position.set(0, 0.54, 0.012)
    this.console.add(this.panel.mesh)
    this.phone = put("phone", 0, 0, 0)
    this.phone.rotation.order = "YXZ"
    this.call.mesh.position.y = 0.037
    this.call.mesh.rotation.x = -Math.PI / 2
    this.phone.add(this.call.mesh)
    this.visor = put("visor", 1.5, 0, -0.1, -0.5)
    this.eyes.position.set(0, 0.2, 0.193)
    this.visor.add(this.eyes)
    const back = new Mesh(new BoxGeometry(2.1, 0.62, 0.04), new MeshStandardMaterial({ color: "#1b1e22", roughness: 0.6 }))
    back.position.set(0.24, 0, -0.03)
    this.sill.mesh.add(back)
    this.sill.mesh.position.set(-0.24, -0.13, 1.3)
    this.sill.mesh.rotation.x = 0.6 - Math.PI / 2
    this.desk.add(this.sill.mesh)
    this.shape(false)
  }

  // What one can lean towards, each with the way it faces. Seen from the foot of the gantry.
  get things() {
    const named: [Seen, Object3D, boolean][] = [["left", this.screens[0].mesh, this.stands[0].visible], ["right", this.screens[1].mesh, this.stands[1].visible], ["agents", this.panel.mesh, this.console.visible], ["agents", this.sill.mesh, this.sill.mesh.visible], ["phone", this.call.mesh, this.phone.visible && this.playing], ["visor", this.visor, this.visor.visible], ["hands", this.hands.group, this.hands.group.visible && !this.narrow]] // which fill a narrow window as it is
    const foot = this.group.parent!.position
    return named.filter(([, , there]) => there).map(([name, o]) => {
      o.updateWorldMatrix(true, true)
      const keys = name === "hands" // which are drawn at once, and so have to be measured by hand
      const box = keys ? new Box3(new Vector3(-board.w / 2, 0, -board.d / 2), new Vector3(mouse + 1.6, 0.6, board.d / 2)).applyMatrix4(o.matrixWorld) : o instanceof Mesh ? (o.geometry.computeBoundingBox(), o.geometry.boundingBox!.clone().applyMatrix4(o.matrixWorld)) : new Box3().setFromObject(o)
      return { name, box: box.translate(foot.clone().negate()), facing: (keys ? new Vector3(0, 1, 0.75) : new Vector3(0, 0, 1)).transformDirection(keys ? this.desk.matrixWorld : o.matrixWorld) }
    })
  }
  // The app in use on the phone, and nothing where it was observed to lie there. Undefined where nobody knows.
  private using(ms: number) {
    const on = ([a, b]: [number, number]) => a <= ms && b > ms
    const phones = this.detail?.all.filter((c) => c.phone && c.seen.some(on)) ?? []
    return phones.length ? phones.find((c) => c.active.some(on))?.fronts.find((f) => on([f.a, f.b])) ?? null : undefined
  }
  // Which of the day's videos the phone shows, if any.
  watched(ms: number) {
    const use = this.using(ms)
    if (use !== undefined && !/哔哩哔哩|bilibili/i.test(use?.app ?? "")) return
    return this.detail?.lanes.flatMap((l) => l.records.filter((r) => r.phone && r.at <= ms && r.at > ms - 10 * 60_000)).sort((a, b) => a.at - b.at).at(-1)
  }
  // What is on the phone: the video of an app that tells which, or only the app.
  private held(ms: number) {
    const video = this.watched(ms), use = this.using(ms)
    if (video) return { id: video.id, label: video.label, text: video.text }
    return use ? { id: `${use.app} ${use.a}`, label: use.app, text: "" } : undefined
  }
  // The computer behind a screen.
  computer(name: Seen) { return this.detail?.computers[name === "right" ? 1 : 0] }

  // In a narrow window everything moves closer together.
  shape(narrow: boolean) {
    const { hands: { group }, phone } = this
    this.narrow = narrow
    group.scale.setScalar(narrow ? 0.108 : 0.128)
    group.position.set(narrow ? -0.2 : -0.16, 0.05, 0.5)
    this.sill.mesh.visible = narrow
    this.console.visible = !narrow
    if (narrow) phone.position.set(0.76, -0.1, 1.3); else phone.position.set(-1.46, 0.06, 0.5)
    phone.rotation.set(narrow ? 0.6 : 0.2, narrow ? 0 : 0.2, 0)
    phone.scale.setScalar(narrow ? 0.76 : 0.86)
  }

  build(detail: Detail | undefined) {
    this.detail = detail
    const computers = detail?.computers ?? []
    this.played = new Played(detail?.presses ?? [])
    this.times = detail?.presses.map((p) => p.at) ?? []
    this.clicks = computers.map((c) => { const list = detail!.presses.filter((p) => p.click && p.device === c.device && p.x !== undefined); return { list, at: list.map((p) => p.at) } })
    this.shown = computers.map(() => ({ picture: undefined, since: 9 }))
    this.hands.group.visible = !!detail?.presses.length // where none was written down, nothing can be said about them
    this.phone.visible = !!detail?.lanes.some((l) => l.records.some((r) => r.phone)) || !!detail?.all.some((c) => c.phone)
    this.stands.forEach((m, i) => {
      m.visible = i < computers.length
      // One alone stands in the middle.
      const alone = computers.length === 1
      m.position.x = alone ? 0.06 : i ? 0.8 : -0.64
      m.rotation.y = alone ? 0 : i ? -0.2 : 0.14
    })
  }

  // How long until a moment that is lived through has something new to show, in seconds: the next press, or the next second.
  wait({ at, ms }: Pick<Moment, "at" | "ms">) {
    const next = this.times[upTo(this.times, at)] ?? Infinity
    return Math.min(1 - ((ms / 1000) % 1), (next - at) * 300)
  }

  // At speed, minutes of typing pass in a fraction of a second. Sample each device separately.
  hear(from: number, to: number, live: boolean) {
    if (!this.detail) return
    const now = performance.now(), end = upTo(this.times, to)
    for (let i = upTo(this.times, from); i < end; i++) {
      const press: Press = this.detail.presses[i]
      if (!live) {
        const device = press.click ? "mouse" : "keyboard"
        if (now < this.nextTap[device]) continue
        this.nextTap[device] = now + (press.click ? 280 : 105) + Math.random() * 110
      }
      const cap = press.key === undefined ? undefined : keys[press.key]
      strike(press.click, cap?.x ?? 0, (cap?.w ?? 1) > 1.5)
    }
  }

  // What was in front of a computer at a moment, or longest around it.
  private seen({ fronts, active, unknown }: Computer, ms: number, wide = 0): Picture {
    const [from, to] = [ms - wide, ms + Math.max(1, wide)]
    const shared = (a: number, b: number) => Math.max(0, Math.min(to, b) - Math.max(from, a))
    const [sure, maybe] = [active, unknown].map((spans) => spans.reduce((n, [a, b]) => n + shared(a, b), 0) > (to - from) * 0.1)
    if (!sure && !maybe) return
    const sums = new Map<string, { front: Front; ms: number }>()
    for (const front of fronts) {
      const part = shared(front.a, front.b), key = `${front.app}\n${front.title}`
      if (part) sums.set(key, { front, ms: (sums.get(key)?.ms ?? 0) + part })
    }
    const longest = [...sums.values()].sort((a, b) => b.ms - a.ms)[0]?.front
    if (!longest) return sure ? { app: "", title: "", sure } : undefined
    const { app, title, remote } = longest
    // Some windows only say their name again. The track of what goes on in them says more.
    const lane = this.detail!.lanes.find((l) => trackOf(l.key).app?.name.test(app))
    const now = lane?.records.findLast((r) => r.at <= ms && (r.end ?? r.at) > ms)
    return { app, title: now ? trackOf(now.key).app!.says(now, ms) : title, remote, sure }
  }

  private paint(pen: Pen, [x, y, w, h]: [number, number, number, number], i: number, colors: Colors, m: Moment, inner = false) {
    const c = this.detail!.computers[i], { picture } = this.shown[i]
    const at = (dx: number, dy: number): [number, number] => [x + w * dx, y + h * dy]
    pen.save()
    pen.beginPath(); pen.rect(x, y, w, h); pen.clip()
    const paint = picture ? colors.get(picture.app.toLowerCase()) ?? tone.other : black
    pen.fillStyle = picture?.sure ? paint : black; pen.fillRect(x, y, w, h)
    // Only dots, as everywhere, where nothing tells whether anyone was there. The words stand clear of them.
    const vague = picture && !picture.sure
    if (vague) {
      const step = h / 26
      pen.beginPath()
      for (let a = step / 2; a < w; a += step) for (let b = step / 2; b < h; b += step) { pen.moveTo(x + a, y + b); pen.arc(x + a, y + b, step * 0.24, 0, 7) }
      pen.fillStyle = paint; pen.fill()
    }
    const say = (text: string, at: [number, number]) => {
      if (vague) { pen.lineWidth = h * 0.06; pen.lineJoin = "round"; pen.strokeStyle = black; pen.strokeText(text, ...at) }
      pen.fillText(text, ...at)
    }
    // Every click where it was. One goes out like a ring on water; many at once are dots.
    const { list, at: times } = this.clicks[i]
    for (const p of picture ? list.slice(upTo(times, m.at - m.span), upTo(times, m.at)) : []) {
      const age = (m.at - p.at) / m.span, spot = at(p.x! / c.w, p.y! / c.h)
      pen.globalAlpha = m.mode === "still" ? 1 : 1 - age ** 3
      pen.beginPath(); pen.arc(...spot, h * 0.017, 0, 7)
      pen.fillStyle = you; pen.fill()
      pen.lineWidth = h * 0.006; pen.strokeStyle = tone.ink; pen.stroke()
      if (m.mode === "still") continue
      pen.globalAlpha = 1 - age
      pen.beginPath(); pen.arc(...spot, h * (0.02 + 0.09 * (1 - (1 - age) ** 2)), 0, 7)
      pen.lineWidth = h * 0.012; pen.strokeStyle = you; pen.stroke()
    }
    pen.globalAlpha = 1
    const other = inner || !picture?.remote ? -1 : this.detail!.computers.findIndex((o) => o.device === picture.remote)
    if (other >= 0) {
      const part: [number, number, number, number] = [...at(0.05, 0.155), w * 0.9, h * 0.795]
      this.paint(pen, part, other, colors, m, true)
      pen.lineWidth = h * 0.008; pen.strokeStyle = "rgba(20,22,26,.35)"; pen.strokeRect(...part)
    }
    pen.fillStyle = !picture ? "#454a52" : picture.sure && isLight(paint) ? tone.ink : "#ffffff"
    font(pen, h * 0.052)
    say(other < 0 ? c.name : `${c.name}　${picture!.app}`, at(0.05, 0.105))
    if (picture && other < 0) {
      font(pen, h * 0.17, true)
      font(pen, h * 0.17 * Math.min(1, (w * 0.9) / pen.measureText(picture.app).width), true)
      say(picture.app, at(0.05, 0.42))
      font(pen, h * 0.078)
      lines(pen, picture.title, w * 0.88, 3).forEach((l, k) => say(l, at(0.05, 0.56 + k * 0.115)))
    }
    pen.restore()
  }

  // The room at a moment of the day. Whether anything in it is still moving.
  follow(m: Moment, day: Day, { colors, night, going }: { colors: Colors; night: number; going: boolean }, dt: number): boolean {
    const { detail } = this
    if (!detail) return false
    const levels = this.played.levels(m)
    const bin = Math.min(bins - 1, Math.max(0, Math.floor(m.at)))
    const state = day.states[bin]
    const goal = state === "desk" || state === "some" || state === "vr" ? 1 : state === "unsure" ? 0.5 : state === "sleep" ? 0 : 0.15
    this.bright += (goal - this.bright) * (1 - Math.exp(-dt * 5))
    this.lamp.intensity = this.bright * (2 + 7 * night)
    this.tube.material.color.set("#fff1d6").multiplyScalar(0.05 + 0.95 * this.bright)
    this.visor.visible = day.states.includes("vr")
    this.eyes.material.color.set(state === "vr" ? "#dfe8ff" : black)
    this.hands.press(levels, { deep: m.mode === "live" ? 0.26 : 0.2, light: night * (0.05 + 0.1 * this.bright) })

    // ---- the computers ----
    detail.computers.forEach((c, i) => {
      const now = this.shown[i], next = this.seen(c, m.ms, m.mode === "live" || m.exact ? 0 : 150_000)
      now.since += dt
      // While the day runs a picture stays long enough to be read.
      if (!!next !== !!now.picture || keyOf(next) !== keyOf(now.picture) && now.since > (m.mode === "run" ? 0.5 : 0)) this.shown[i] = { picture: next, since: 0 }
    })
    const clicked = this.clicks.map(({ at }) => upTo(at, m.at) > upTo(at, m.at - m.span))
    detail.computers.forEach((_, i) => {
      const key = (this.shown[i].picture?.remote ? [i, 1 - i] : [i]).map((k) => {
        const picture = this.shown[k]?.picture
        return [detail.computers[k]?.name, keyOf(picture), picture && colors.get(picture.app.toLowerCase()), clicked[k] && [m.at, m.mode]]
      })
      this.screens[i].draw(JSON.stringify(key), (pen, w, h) => this.paint(pen, [0, 0, w, h], i, colors, m))
    })

    // ---- the time, the pulse, the agents ----
    const minute = Math.floor(m.at * 5), seconds = m.mode === "live" ? Math.floor(m.ms / 1000) % 60 : 0
    const time = clock(m.mode === "run" ? Math.floor(m.ms / 300_000) * 300_000 : m.ms)
    const beat = detail.heart[bin + before]
    const lamps = detail.lanes.filter((l) => isProject(l.key)).slice(0, 8).map((l) => {
      const calls = l.calls.slice(Math.max(0, minute - 2), Math.max(0, minute + 1)).reduce((n, v) => n + v, 0)
      return { name: l.name, said: l.records.some((r) => r.at <= m.ms && r.at > m.ms - 3 * 60_000), on: Math.round(Math.min(1, calls / 10) * 10) / 10 }
    })
    ;(this.narrow ? this.sill : this.panel).draw(JSON.stringify([time, seconds, beat, lamps]), (pen, w, h) => {
      const edge = 36, wide = this.narrow ? 400 : w - edge * 2 // of the time
      pen.fillStyle = "#101215"; pen.fillRect(0, 0, w, h)
      font(pen, 100, true)
      const size = (100 * wide) / pen.measureText("00:00").width
      let y = (this.narrow ? 50 : 40) + size * 0.74
      font(pen, size, true); pen.fillStyle = you; pen.fillText(time, edge - 2, y)
      y += 34
      pen.fillStyle = "#30343a"; pen.fillRect(edge, y, wide, 5)
      pen.fillStyle = you; pen.fillRect(edge, y, (wide * seconds) / 60, 5)
      y += 84
      if (beat) {
        font(pen, 74, true); pen.fillStyle = tone.heart; pen.fillText(String(Math.round(beat)), 104, y)
        pen.save(); pen.translate(62, y - 26); pen.scale(2.6, 2.6)
        pen.beginPath(); pen.moveTo(0, 9); pen.bezierCurveTo(-16, -2, -8, -14, 0, -5); pen.bezierCurveTo(8, -14, 16, -2, 0, 9); pen.fill(); pen.restore()
      }
      lamps.forEach((l, k) => {
        const [x, at, room] = this.narrow ? [wide + 86 + (k >> 2) * 270, 78 + (k % 4) * 74, 222] : [54, y + 78 + k * 62, w - 130]
        pen.beginPath(); pen.arc(x, at - 13, 17, 0, 7)
        pen.fillStyle = l.said ? you : `rgb(${[48, 52, 58].map((v) => Math.round(v + (250 - v) * l.on)).join()})`; pen.fill()
        font(pen, this.narrow ? 33 : 38); pen.fillStyle = l.said || l.on ? "#f4f6f7" : "#7b8188"
        pen.fillText(lines(pen, l.name, room, 1)[0] ?? "", x + 38, at)
      })
    })

    // ---- the phone ----
    const watched = this.held(m.ms)
    this.playing = !!watched
    this.call.draw(watched?.id ?? "off", (pen, w, h) => {
      pen.fillStyle = watched ? "#f4f6f7" : black; pen.fillRect(0, 0, w, h)
      if (!watched) return
      pen.fillStyle = tone.ink
      font(pen, 46, true); lines(pen, watched.label, w - 32, 2).forEach((l, k) => pen.fillText(l, 18, 68 + k * 54))
      font(pen, 38); lines(pen, watched.text, w - 32, 9).forEach((l, k) => pen.fillText(l, 18, 132 + k * 47))
    })
    return Math.abs(goal - this.bright) > 0.005 || (going && m.mode === "live" && (levels.some(Boolean) || clicked.some(Boolean)))
  }
}
