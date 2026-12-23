// The keyboard and the mouse, and what is done with them. On the floor every press of the day lies on its key, in the colour
// of the app it went into; in the control room they are as large as life and only move.
import { Box3, Color, Group, Matrix4, Quaternion, Vector3 } from "three"
import { Blocks, type Place } from "./blocks"
import type { Models } from "./gantry"
import { board, button, keys, mouse } from "./keys"
import type { Press } from "./model"
import { day as tone, you, type Colors } from "./paint"
import { Labels } from "./text"

// A time of the day, and how much around it is told at once, in bins: the day runs past, or goes by at its own pace, or
// stands still.
// `exact` is this very second, and not what was around it.
export type Moment = { exact?: boolean; at: number; ms: number; span: number; mode: "run" | "live" | "still" }

// How many of a sorted list are not after a time.
export const upTo = (list: ArrayLike<number>, t: number) => { let [a, b] = [0, list.length]; while (a < b) { const m = (a + b) >> 1; if (list[m] <= t) a = m + 1; else b = m } return a }

// When each key went down, and for how many milliseconds.
export class Played {
  private down: number[][] = keys.map(() => [])
  private held: number[][] = keys.map(() => [])
  constructor(presses: Press[]) {
    for (const p of presses) if (p.key !== undefined) { this.down[p.key].push(p.at); this.held[p.key].push(p.held) }
  }
  // How far down each key is, 0 to 1: how often it was pressed in that time next to the others, or really.
  levels({ at, span, mode }: Moment) {
    if (mode !== "live") {
      const n = this.down.map((list) => upTo(list, at) - upTo(list, at - span))
      const [board, buttons] = [n.slice(0, button), n.slice(button)].map((l) => Math.max(2, ...l))
      return n.map((v, i) => v / (i < button ? board : buttons))
    }
    return this.down.map((list, i) => {
      const n = upTo(list, at)
      if (!n) return 0
      const since = (at - list[n - 1]) * 300_000, held = Math.max(70, this.held[i][n - 1])
      return since < held ? 1 : Math.max(0, 1 - (since - held) / 140)
    })
  }
}

const rest = keys.map((_, i) => (i < button ? 0.5 : 0.3)) // the height a cap has below it
const [cap, white, yellow] = [0.36, new Color(tone.crate), new Color(you)]

export class Hands {
  group = new Group()
  private caps = new Blocks({ cut: 0.1, detail: 0, roughness: 0.5 })
  private deck = new Blocks({ cut: 0.14, detail: 0, dim: 0.3 })
  private marks = new Labels(button, 2048, 1024)
  blocks = [this.caps, this.deck]

  open(models: Models, deck = "#2b2f35") {
    const back = models.get("mouse")!.clone()
    back.position.set(mouse, 0.22, -0.14)
    this.group.add(this.caps.mesh, this.deck.mesh, this.marks.mesh, back)
    this.marks.mesh.receiveShadow = false
    this.deck.arrange([{ x: 0, y: 0, z: 0, w: board.w + 0.7, h: rest[0], d: board.d + 0.7 }, { x: mouse, y: 0, z: 0, w: 3.1, h: 0.25, d: board.d + 0.1 }])
    this.deck.settle()
    this.deck.paint(() => new Color(deck), undefined, true)
    this.marks.set(keys.slice(0, button).map((k) => ({ text: k.label, x: k.x - k.w / 2 + 0.2, y: 0, z: k.y + (k.d > 0.9 ? 0.02 : 0.06), size: k.label.length > 1 ? Math.min(0.25, (0.7 * k.w) / k.label.length) : 0.42, on: "top", color: tone.ink })))
  }

  // Every cap on what lies below it, as far down and as yellow as it is pressed. `light` is what they have of their own by night.
  press(levels: number[], { deep, light, below }: { deep: number; light: number; below?: number[] }) {
    const y = levels.map((l, i) => rest[i] + (below?.[i] ?? 0) + 0.03 - l * deep)
    this.caps.arrange(keys.map((k, i) => ({ x: k.x, y: y[i], z: k.y, w: k.w - 0.08, h: cap, d: k.d - 0.08 })))
    this.caps.settle()
    this.caps.paint((i) => white.clone().lerp(yellow, Math.min(1, 1.3 * levels[i] ** 1.5)), (i) => light + levels[i] * 0.7, true)
    for (let i = 0; i < button; i++) this.marks.raise(i, y[i] + cap)
  }
}

// A press is as high as this on every key, and none lie under a wide one farther out than under a letter.
const per = 0.001
const layer = (per * 500).toFixed(4)
const foot = (w: number) => Math.min(1, w) - 0.14

// The keyboard on the floor, with the day piled up on it.
export class Stacks {
  hands = new Hands()
  group = this.hands.group
  // A line after every five hundred, counted from the bottom of the key.
  private piles = new Blocks({ cut: 0.05, detail: 0, surface: /* glsl */ `
float up = vRun - vAt.x + vAt.y;
float line = abs(fract(up / ${layer} + 0.5) - 0.5) * ${layer};
float fine = fwidth(up);
diffuseColor.rgb *= 1.0 - step(abs(vFace.y), 0.5) * (1.0 - smoothstep(0.02, 0.02 + fine, line)) * 0.5 * min(1.0, 0.1 / fine);` })
  blocks = [this.piles, ...this.hands.blocks]
  private played = new Played([])
  private date = ""
  private colors: Colors = new Map()
  private app?: string // the only one that is shown
  private apps: string[] = [] // in lower case: those with a colour of their own, the one that is shown, and all others together
  private down: number[][][] = [] // of each key and app, when it went down
  private grown: number[][] = [] // and how many of them have come so far
  private height: number[] = keys.map(() => 0)
  names = new Labels(2, 512, 256)
  top = 0 // of the highest key when the day is over

  open(models: Models) {
    this.hands.open(models, tone.soft)
    this.names.set([["键盘", -board.w / 2], ["鼠标", mouse - 1.3]].map(([text, x]) => ({ text: String(text), x: Number(x), y: 0, z: board.d / 2 + 1.5, size: 1, on: "floor", color: tone.ink })))
    this.group.add(this.piles.mesh, this.names.mesh)
  }

  build(date: string, presses: Press[], colors: Colors, app?: string) {
    const before = this.date === date ? this.grown.map((l) => new Map(l.map((n, a) => [this.apps[a], n]))) : []
    Object.assign(this, { date, colors, app })
    this.apps = [...new Set([...colors.keys(), ...(app === undefined ? [] : [app])]), ""]
    const place = new Map(this.apps.map((a, i) => [a, i])), other = this.apps.length - 1
    this.down = keys.map(() => this.apps.map(() => []))
    this.played = new Played(app === undefined ? presses : presses.filter((p) => p.app.toLowerCase() === app))
    for (const p of presses) if (p.key !== undefined) this.down[p.key][place.get(p.app.toLowerCase()) ?? other].push(p.at)
    this.top = Math.max(...this.down.map((l, i) => rest[i] + cap + l.reduce((n, a) => n + a.length, 0) * per))
    this.grown = keys.map((_, i) => this.apps.map((a) => before[i]?.get(a) ?? 0))
    this.group.visible = presses.length > 0
  }

  // As high as the day has got, and the keys as they are at a moment. Whether anything is still on its way.
  follow(m: Moment, until: number, { pale, night }: { pale: boolean; night: number }, dt: number): boolean {
    const ease = 1 - Math.exp(-dt * 9)
    const places: Place[] = []
    let moving = false
    keys.forEach((k, i) => {
      let y = rest[i]
      this.apps.forEach((app, a) => {
        const goal = this.app === undefined || this.app === app ? upTo(this.down[i][a], until) : 0, was = this.grown[i][a]
        const now = (this.grown[i][a] = Math.abs(goal - was) < 1 ? goal : was + (goal - was) * ease)
        moving ||= now !== goal
        const h = now * per
        places.push({ x: k.x, y, z: k.y, w: foot(k.w), h, d: foot(k.d), run: y - rest[i], hide: !h })
        y += h
      })
      this.height[i] = y - rest[i]
    })
    this.piles.arrange(places)
    this.piles.settle()
    const tints = this.apps.map((a) => new Color(pale ? tone.plate : this.colors.get(a) ?? tone.other))
    this.piles.paint((i) => tints[i % tints.length], () => night * 0.16, true)
    this.hands.press(this.played.levels(m), { deep: 0.16, light: night * 0.1, below: this.height })
    return moving
  }

  // What the keys lie on, with its name: of the keyboard, or of the mouse.
  bed(click: boolean) {
    const { position, scale } = this.group, [x, w] = click ? [mouse, 3.1] : [0, board.w + 0.7]
    return new Box3(new Vector3(x - w / 2, 0, -board.d / 2 - 0.35), new Vector3(x + w / 2, rest[0], board.d / 2 + 1.7)).applyMatrix4(new Matrix4().compose(position, new Quaternion(), scale))
  }
  // A key with all that lies on it, where it stands now.
  box(i: number) {
    const { x, y, w, d } = keys[i], { position, scale } = this.group
    const corner = (a: number, h: number) => new Vector3(x + (a * w) / 2, h, y + (a * d) / 2).multiply(scale).add(position)
    return new Box3(corner(-1, 0), corner(1, rest[i] + this.height[i] + cap))
  }
}
