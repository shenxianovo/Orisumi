// A year as a piece of land: the hours of the day run across it, the days run towards the viewer, and it is as high as
// the computer was in use. Days that are not read yet, or not here yet, are a flat grid of dots.
import {
  BufferAttribute, BufferGeometry, Color, DynamicDrawUsage, Mesh, MeshDepthMaterial, MeshStandardMaterial, RGBADepthPacking, Vector3, type IUniform, type Ray,
} from "three"
import { bins, type Day } from "../range"

const cols = 145 // every ten minutes
export const dayDepth = 0.8
const high = 20
export const base = 8 // it lies on the floor as a slab this thick
const every = bins / (cols - 1)

// Days and hours next to each other are evened out, or a year would be a brush of needles.
const bell = (reach: number, wide: number) => Array.from({ length: reach * 2 + 1 }, (_, i) => Math.exp(-((i - reach) ** 2) / (2 * wide * wide)))
const overDays = bell(5, 1.9), overHours = bell(4, 1.5)

const head = /* glsl */ `
attribute float fromY, toY; attribute vec3 fromN, toN; attribute vec2 fromHow, toHow; // how: known, asleep
attribute float foot; // the lower edge of the sides stays down
uniform float uMove;
varying vec3 vPlace; varying vec2 vHow;
float eased(float t) { return t < 0.5 ? 4.0 * t * t * t : 1.0 - pow(-2.0 * t + 2.0, 3.0) / 2.0; }
`

const attributes = (n: number) => {
  const of = (size: number) => new BufferAttribute(new Float32Array(n * size), size).setUsage(DynamicDrawUsage) as BufferAttribute & { array: Float32Array }
  return { fromY: of(1), toY: of(1), fromN: of(3), toN: of(3), fromHow: of(2), toHow: of(2) }
}

export class Terrain {
  mesh: Mesh<BufferGeometry, MeshStandardMaterial>
  uniforms: Record<string, IUniform> = { uMove: { value: 1 }, uNight: { value: 0 }, uTint: { value: new Color() }, uDyed: { value: 0 } }
  rows = 0
  private a = attributes(0)

  constructor() {
    const material = new MeshStandardMaterial({ color: "#eef0f1", roughness: 0.82 })
    const place = (s: { uniforms: Record<string, IUniform>; vertexShader: string }) => {
      Object.assign(s.uniforms, this.uniforms)
      s.vertexShader = s.vertexShader.replace("#include <common>", `#include <common>\n${head}`)
        .replace("#include <beginnormal_vertex>", "vec3 objectNormal = normalize(mix(fromN, toN, eased(uMove)));")
        .replace("#include <begin_vertex>", "vec3 transformed = vec3(position.x, foot > 0.5 ? 0.0 : mix(fromY, toY, eased(uMove)), position.z);\nvPlace = transformed; vHow = mix(fromHow, toHow, eased(uMove));")
    }
    material.onBeforeCompile = (s) => {
      place(s)
      s.fragmentShader = s.fragmentShader.replace("#include <common>", /* glsl */ `#include <common>
varying vec3 vPlace; varying vec2 vHow; uniform float uNight, uDyed; uniform vec3 uTint;
float line(float at, float wide) { float d = abs(fract(at - 0.5) - 0.5); float px = fwidth(at); return (1.0 - smoothstep(px * wide, px * (wide + 1.0), d)) * (1.0 - smoothstep(0.25, 0.6, px)); }`)
        .replace("#include <color_fragment>", /* glsl */ `#include <color_fragment>
if (vHow.x < 0.99) {
  float px = max(fwidth(vPlace.x), fwidth(vPlace.z));
  float g = 1.5 * exp2(ceil(max(0.0, log2(px * 5.0 / 1.5))));
  if (length(fract(vPlace.xz / g) - 0.5) > mix(0.13, 0.76, vHow.x)) discard;
}
// The higher, the lighter: slopes that face the light would drown otherwise.
diffuseColor.rgb *= mix(0.44, 0.84, smoothstep(6.0, 25.0, vPlace.y));
diffuseColor.rgb = mix(diffuseColor.rgb, uTint, uDyed * smoothstep(8.2, 10.5, vPlace.y));
diffuseColor.rgb = mix(diffuseColor.rgb, vec3(0.16, 0.28, 0.62), vHow.y * 0.8 * (1.0 - uDyed));
// Contours, never on the level that unused hours lie on.
float ring = max(line(vPlace.y / 2.0 + 0.5, 0.3) * 0.55, line(vPlace.y / 10.0 + 0.5, 0.6));
diffuseColor.rgb = mix(diffuseColor.rgb, mix(vec3(0.2, 0.21, 0.23), vec3(0.6, 0.56, 0.2), uNight), ring * 0.55);`)
    }
    const depth = new MeshDepthMaterial({ depthPacking: RGBADepthPacking })
    depth.onBeforeCompile = place
    this.mesh = new Mesh(new BufferGeometry(), material)
    this.mesh.customDepthMaterial = depth
    this.mesh.castShadow = this.mesh.receiveShadow = true
    this.mesh.frustumCulled = false
  }

  // One row per day of the year, the last one in front, and a skirt around them.
  private size(rows: number) {
    if (rows === this.rows) return
    this.rows = rows
    const top = rows * cols
    const rim: number[] = []
    for (let c = 0; c < cols; c++) rim.push((rows - 1) * cols + c)
    for (let r = rows - 2; r >= 0; r--) rim.push(r * cols + cols - 1)
    for (let c = cols - 2; c >= 0; c--) rim.push(c)
    for (let r = 1; r < rows; r++) rim.push(r * cols)
    const n = top + rim.length * 2
    const position = new Float32Array(n * 3), foot = new Float32Array(n)
    const index: number[] = []
    for (let r = 0; r < rows; r++) for (let c = 0; c < cols; c++) {
      position.set([c * every, 0, -(rows - 1 - r) * dayDepth], (r * cols + c) * 3)
      if (r && c) { const i = r * cols + c; index.push(i, i - cols, i - 1, i - 1, i - cols, i - cols - 1) }
    }
    rim.forEach((from, k) => {
      const [x, , z] = position.subarray(from * 3, from * 3 + 3)
      position.set([x, 0, z, x, 0, z], (top + k * 2) * 3)
      foot[top + k * 2 + 1] = 1
      if (k) { const i = top + k * 2; index.push(i, i - 2, i - 1, i, i - 1, i + 1) }
    })
    const g = new BufferGeometry()
    g.setAttribute("position", new BufferAttribute(position, 3))
    g.setAttribute("normal", new BufferAttribute(new Float32Array(n * 3), 3))
    g.setAttribute("foot", new BufferAttribute(foot, 1))
    this.a = attributes(n)
    for (const [name, a] of Object.entries(this.a)) g.setAttribute(name, a)
    g.setIndex(index)
    this.mesh.geometry.dispose()
    this.mesh.geometry = g
    this.rim = rim
  }
  private rim: number[] = []

  // `app` keeps only the time that one was in front. New days are added at the back, so rows are matched from the front.
  arrange(days: (Day | undefined)[], app?: string) {
    const k = ease(this.uniforms.uMove.value as number)
    const old = { rows: this.rows, ...this.a }
    this.size(days.length)
    const { rows } = this
    const top = rows * cols
    const { fromY, toY, fromN, toN, fromHow, toHow } = this.a
    for (const [from, to, a, b, size, flat] of [[fromY, toY, old.fromY, old.toY, 1, [0.1]], [fromN, toN, old.fromN, old.toN, 3, [0, 1, 0]], [fromHow, toHow, old.fromHow, old.toHow, 2, [0, 0]]] as const) {
      const shift = (rows - old.rows) * cols * size
      const now = new Float32Array(top * size)
      for (let i = 0; i < now.length; i++) now[i] = i < shift ? flat[i % size] : a.array[i - shift] * (1 - k) + b.array[i - shift] * k
      from.array.set(now)
      to.needsUpdate = from.needsUpdate = true
    }

    const raw = new Float32Array(top), asleep = new Float32Array(top), open = new Float32Array(top), known = new Float32Array(rows)
    days.forEach((d, r) => {
      if (!d) return
      // Where only the app in front is known, nothing tells whether anyone was there: that stays dots.
      const sure = d.states.some((s) => s && s !== "unsure")
      known[r] = sure ? 1 : d.states.includes("unsure") ? 0.4 : 0
      const size = (d.end - d.start) / bins
      for (let i = 0; i < d.last; i++) {
        const c = Math.min(cols - 1, Math.round((i + 0.5) / every))
        const v = !sure && d.states[i] === "unsure" ? (!app || d.fronts[i]?.toLowerCase() === app ? 0.6 : 0)
          : app ? [...(d.used[i] ?? [])].reduce((n, [name, ms]) => n + (name.toLowerCase() === app ? ms : 0), 0) / size : d.share[i]
        raw[r * cols + c] += Math.min(1, v) / every
        if (d.states[i] === "sleep") asleep[r * cols + c] += 1 / every
        else if (d.states[i] === "unsure") open[r * cols + c] += 1 / every
      }
    })
    const [use, rest, vague] = [raw, asleep, open].map((list) => blur(list, known))
    const height = (r: number, c: number) => { const i = Math.min(rows - 1, Math.max(0, r)) * cols + Math.min(cols - 1, Math.max(0, c)); return use[i] * high - rest[i] * 3 }
    for (let r = 0; r < rows; r++) for (let c = 0; c < cols; c++) {
      const i = r * cols + c
      const [dx, dz] = [(height(r, c + 1) - height(r, c - 1)) / (2 * every), (height(r + 1, c) - height(r - 1, c)) / (2 * dayDepth)]
      const len = Math.hypot(dx, 1, dz)
      toY.array[i] = known[r] ? base + height(r, c) : 0.1
      toN.array.set([-dx / len, 1 / len, -dz / len], i * 3)
      toHow.array.set([Math.min(known[r], 1 - vague[i] * 0.6), Math.min(1, rest[i])], i * 2)
    }
    // The sides go along with the edge above them.
    this.rim.forEach((from, q) => {
      const [r, c] = [Math.floor(from / cols), from % cols]
      const side = r === rows - 1 ? [0, 0, 1] : c === cols - 1 ? [1, 0, 0] : r === 0 ? [0, 0, -1] : [-1, 0, 0]
      for (const i of [top + q * 2, top + q * 2 + 1]) {
        for (const a of [fromY, toY]) a.array[i] = a.array[from]
        for (const a of [fromHow, toHow]) a.array.set(a.array.subarray(from * 2, from * 2 + 2), i * 2)
        for (const a of [fromN, toN]) a.array.set(side, i * 3)
      }
    })
    this.uniforms.uMove.value = 0
  }

  // How high the land is on a day at an hour, both between the grid's points too.
  top(day: number, bin: number) {
    const c = Math.min(cols - 1, Math.max(0, bin / every)), i = Math.floor(c), k = c - i
    const row = Math.min(this.rows - 1, Math.max(0, Math.round(day))) * cols
    const { array } = this.a.toY
    return array[row + i] * (1 - k) + array[row + Math.min(cols - 1, i + 1)] * k
  }

  // Where a line of sight meets it: the day, the bin and the height there.
  meet({ origin, direction }: Ray) {
    if (direction.y > -0.01) return
    const p = new Vector3()
    const under = (t: number) => {
      p.copy(direction).multiplyScalar(t).add(origin)
      const day = this.rows - 1 + p.z / dayDepth
      if (p.x < 0 || p.x > bins || day < -0.5 || day > this.rows - 0.5) return undefined
      const y = this.top(day, p.x)
      return p.y <= y ? { day: Math.round(day), bin: Math.min(bins - 1, Math.floor(p.x)), y, far: t } : undefined
    }
    const step = 0.6, floor = origin.y / -direction.y
    for (let t = (origin.y - base - high) / -direction.y; t < floor + step; t += step) {
      let spot = under(t)
      if (!spot) continue
      // Back to where it went in: a step is wider than a day.
      for (let [a, b, n] = [t - step, t, 0]; n < 6; n++) {
        const m = (a + b) / 2, s = under(m)
        if (s) [spot, b] = [s, m]
        else a = m
      }
      return spot
    }
  }

  step(dt: number) {
    const { uMove } = this.uniforms
    const busy = uMove.value < 1
    uMove.value = Math.min(1, uMove.value + dt / 1.2)
    return busy
  }

  // The hills take the paint of the one app they show.
  dye(color: Color | undefined) {
    this.uniforms.uDyed.value = color ? 1 : 0
    if (color) this.uniforms.uTint.value = color
  }
}

// Over days and hours next to each other, but never across days that nothing is known about.
function blur(list: Float32Array, known: Float32Array) {
  const mid = new Float32Array(list.length), out = new Float32Array(list.length)
  known.forEach((k, r) => {
    if (k) for (let c = 0; c < cols; c++) {
      let [sum, all] = [0, 0]
      overHours.forEach((w, n) => { const q = c + n - 4; if (q >= 0 && q < cols) { sum += list[r * cols + q] * w; all += w } })
      mid[r * cols + c] = sum / all
    }
  })
  known.forEach((k, r) => {
    if (k) for (let c = 0; c < cols; c++) {
      let [sum, all] = [0, 0]
      overDays.forEach((w, n) => { const q = r + n - 5; if (known[q] === k) { sum += mid[q * cols + c] * w; all += w } })
      out[r * cols + c] = sum / all
    }
  })
  return out
}

const ease = (t: number) => (t < 0.5 ? 4 * t ** 3 : 1 - (-2 * t + 2) ** 3 / 2)
