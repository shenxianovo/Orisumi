// Real land, in sheets from a few streets to a country. Where nobody has been it is dots and contours; where one has, it is solid.
import { BufferAttribute, BufferGeometry, Color, DataTexture, DoubleSide, FloatType, HalfFloatType, LinearFilter, LinearMipmapLinearFilter, LineBasicMaterial, LineSegments, Mesh, MeshDepthMaterial, MeshStandardMaterial, NearestFilter, RGBADepthPacking, RGFormat, ShaderMaterial, Texture, Vector2, Vector4, DataUtils, type IUniform, type Material } from "three"

import type { MapSheet } from "./data"

export type Grid = { e: number; n: number; w: number; d: number; nx: number; ny: number }
type Houses = Record<"at" | "foot" | "mid" | "lineAt" | "lineMid", Float32Array<ArrayBuffer>> & { index: Uint32Array<ArrayBuffer> }
// What the worker makes of a sheet.
export type Ready = { raw: Grid & { names: [string, number, number, number][] }; high: Float32Array<ArrayBuffer>; both: Float32Array<ArrayBuffer>; ink: ImageBitmap; houses?: Houses }
export type Step = { e: number; n: number; t: number; stay?: boolean; on?: boolean } // where one was, and when as a part of all that is shown; `on` from the one before

// What every sheet goes by.
export const world = {
  uS: { value: 1 }, uEx: { value: 1 }, uH0: { value: 0 }, uLift: { value: 2.2 }, uClock: { value: 2 }, uSpread: { value: 0.01 }, uBex: { value: 1.6 }, uGap: { value: 10 },
  uNight: { value: 1 }, uSky: { value: new Color() }, uFar: { value: new Vector4(0, 0, 400, 900) }, uTime: { value: 0 }, uStand: { value: Array.from({ length: 16 }, () => new Vector4(0, 0, -1, -1)) }, // where the blocks stand, houses make room
} satisfies Record<string, IUniform>

const shared = /* glsl */ `
uniform float uS, uEx, uH0, uLift, uClock, uSpread, uTime; uniform vec2 uOff, uSize; uniform vec4 uScan; uniform float uBase, uKeep;
uniform sampler2D uMask;
float rim(vec2 v, float r) { float a = atan(v.y, v.x); return r * (1.0 + 0.055 * sin(3.0 * a + 1.0) + 0.04 * sin(7.0 * a + 2.0) + 0.022 * sin(17.0 * a + uScan.x)); }
float hash(vec2 p) { return fract(sin(dot(p, vec2(127.1, 311.7))) * 43758.5453); }
// How solid a point is: near to where one was, by the time one was there, and behind the front that runs out from the middle.
float solidAt(vec2 at) { // metres from the middle of the sheet, north up
  vec2 k = texture2D(uMask, vec2(at.x / uSize.x + 0.5, 0.5 - at.y / uSize.y)).rg;
  float edge = step(0.12, k.r), came = smoothstep(0.0, 1.0, (uClock - k.g) / uSpread - (1.0 - k.r) * 2.0);
  vec2 v = at + uOff - uScan.xy; float d = length(v), f = rim(v, uScan.w);
  return edge * came * smoothstep(f, f * 0.78, d) * uKeep;
}
`
const vertex = /* glsl */ `
${shared}
uniform sampler2D uH; uniform vec2 uN;
#ifndef SOLID
#define SOLID 0.0
#endif
varying vec2 vAt; varying float vHigh, vUp;
float highAt(vec2 ij) {
  ij = clamp(ij, vec2(0.0), uN - 1.0);
  vec2 h = texelFetch(uH, ivec2(ij), 0).rg, at = vec2(ij.x / (uN.x - 1.0) - 0.5, 0.5 - ij.y / (uN.y - 1.0)) * uSize;
  float in1 = 1.0;
  if (uBase > 0.5) { vec2 v = at + uOff - uScan.xy; float r = rim(v, uScan.z); in1 = mix(0.25, 1.0, smoothstep(r * 1.02, r * 0.86, length(v))); }
  float up = 0.0;
  if (SOLID > 0.5) { up = uLift; if (uScan.w < 1e8) { float m = solidAt(at); up = uLift * m + sin(m * 3.14159) * hash(ij) * 2.4; } }
  return ((h.x + h.y * SOLID) - uH0) * uS * uEx * in1 + up;
}
vec3 spot(vec2 ij) { vec2 at = vec2(ij.x / (uN.x - 1.0) - 0.5, 0.5 - ij.y / (uN.y - 1.0)) * uSize + uOff; return vec3(at.x * uS, highAt(ij), -at.y * uS); }
`
const lines = /* glsl */ `
float line(float v, float wide) { float px = fwidth(v); return (1.0 - smoothstep(px * wide, px * (wide + 1.0), abs(fract(v - 0.5) - 0.5))) * (1.0 - smoothstep(0.3, 0.7, px)); }
`
const fragment = /* glsl */ `
${shared}
${lines}
varying vec2 vAt; varying float vHigh, vUp;
uniform sampler2D uInk; uniform vec3 uSky; uniform float uNight, uGap; uniform vec4 uFar, uHole, uHoleScan;
vec3 gPale; float gSolid;
float dots(vec2 p, float every, float px) { float r = every * 0.075; return (1.0 - smoothstep(r - px * 0.5, r + px * 0.5, length((fract(p / every) - 0.5) * every))) * min(1.0, r * 2.0 / px); }
vec3 ground() {
  vec2 p = vAt + uOff, v = p - uScan.xy; float d = length(v), r = rim(v, uScan.z);
  // A finer sheet lies here.
  vec2 h = abs(p - uHole.xy); vec2 hv = p - uHoleScan.xy;
  if (h.x < uHole.z && h.y < uHole.w && length(hv) < rim(hv, uHoleScan.z)) discard;
  if (uBase < 0.5 && d > r) discard;
  float px = max(length(dFdx(vAt)), length(dFdy(vAt)));
  float m = solidAt(vAt);
  float g = exp2(ceil(log2(px * 3.4)));
#ifdef SOLID
  if (m < 0.985 && length(fract(vAt / g) - 0.5) > m * 0.74) discard;
  gSolid = 1.0;
#else
  gSolid = 0.0;
#endif
  vec4 ink = texture2D(uInk, vec2(vAt.x / uSize.x + 0.5, vAt.y / uSize.y + 0.5));
  float level = log2(px * 8.5), dry = 1.0 - ink.r;
  float grid = mix(dots(p + 0.0, exp2(floor(level)), px), 0.0, 1.0);
  grid = mix(dots(vAt, exp2(floor(level) + 1.0), px), dots(vAt, exp2(floor(level) + 2.0), px), fract(level));
  float seen = smoothstep(r, r * 0.97, d), shore = smoothstep(0.25, 0.5, ink.r) * (1.0 - smoothstep(0.5, 0.75, ink.r));
  // Contours on round heights, the next finer ones fading in.
  float l = log2(uGap), lo = exp2(floor(l)) * 5.0, f = fract(l);
  float rings = max(line(vHigh / (lo * 2.0), 0.3), line(vHigh / lo, 0.25) * (1.0 - f)), thick = line(vHigh / (lo * 10.0), 0.7);
  vec3 dot1 = mix(uSky * 0.72, vec3(0.085, 0.083, 0.092), uNight), ring1 = mix(vec3(0.34, 0.35, 0.36), vec3(0.34, 0.325, 0.15), uNight), way1 = mix(vec3(0.5, 0.52, 0.54), vec3(0.13, 0.13, 0.15), uNight);
  vec3 c = mix(uSky, vec3(0.0045, 0.0042, 0.0052), uNight);
  c = mix(c, c * mix(0.94, 0.35, uNight), ink.r * seen);
  c = mix(c, dot1, grid * mix(0.75, 1.0, dry * seen) * mix(1.0, dry, seen));
  c = mix(c, way1, max(ink.g * 0.55, ink.b * 0.9) * seen * dry);
  c = mix(c, ring1, (max(rings * 0.5, thick * 0.95)) * seen * dry);
  c = mix(c, way1 * 1.5, shore * seen * 0.8);
  // The front of the scan itself.
  float front = exp(-abs(d - r) / (px * 2.0)) * step(r, 1e7);
  c += mix(vec3(-0.6), vec3(1.0, 0.95, 0.62), uNight) * front;
  gPale = c;
  float way = max(ink.g * 0.28, ink.b * 0.5);
  vec3 clay = mix(vec3(0.83, 0.835, 0.845), vec3(0.60, 0.59, 0.605), uNight);
  clay = mix(clay, clay * mix(0.66, 0.5, uNight), way * dry);
  clay = mix(clay, mix(vec3(0.42, 0.47, 0.53), vec3(0.055, 0.06, 0.075), uNight), ink.r);
  clay *= 1.0 - max(rings * 0.10, thick * 0.2) * dry;
  return clay;
}
`

const near = (v: number, a: number, b: number) => Math.min(b, Math.max(a, v))
// How high the land is, x metres east and y north of the middle of a sheet.
export function heightIn({ nx, ny, w, d }: Grid, h: Float32Array, x0: number, y0: number) {
  const x = near((x0 / w + 0.5) * (nx - 1), 0, nx - 1.001), y = near((0.5 - y0 / d) * (ny - 1), 0, ny - 1.001), i = Math.floor(x), j = Math.floor(y), a = x - i, b = y - j, k = j * nx + i
  return (h[k] * (1 - a) + h[k + 1] * a) * (1 - b) + (h[k + nx] * (1 - a) + h[k + nx + 1] * a) * b
}

export class Sheet {
  ground: Mesh<BufferGeometry, MeshStandardMaterial>
  solid: Mesh<BufferGeometry, MeshStandardMaterial>
  walls: Mesh<BufferGeometry, ShaderMaterial>
  houses?: Mesh<BufferGeometry, MeshStandardMaterial>
  prints?: LineSegments<BufferGeometry, ShaderMaterial>
  own: Record<string, IUniform>
  raw: Ready["raw"]
  high: Ready["high"]
  mask: { n: [number, number]; near: Float32Array; when: Float32Array }
  reach = 0; fill = 0 // how far out the contours have come, and what is solid
  centre = { e: 0, n: 0 }
  on = false
  stale = true // what is solid is that of other ways
  private t = 0; private f = 0 // how far it has unfolded, and how far it is solid after that

  constructor(public of: MapSheet, { raw, high, both, ink, houses }: Ready, public radius: number, small: boolean) {
    this.raw = raw; this.high = high
    const base = this.base, { nx, ny, w, d } = raw
    const H = new DataTexture(both, nx, ny, RGFormat, FloatType)
    Object.assign(H, { minFilter: NearestFilter, magFilter: NearestFilter, needsUpdate: true })
    const mx = 512, my = Math.round((mx * d) / w)
    this.mask = { n: [mx, my], near: new Float32Array(mx * my), when: new Float32Array(mx * my) }
    this.own = { uOff: { value: new Vector2() }, uSize: { value: new Vector2(w, d) }, uN: { value: new Vector2(nx, ny) }, uH: { value: H }, uMask: { value: null }, uInk: { value: Object.assign(new Texture(ink), { flipY: false, minFilter: LinearMipmapLinearFilter, magFilter: LinearFilter, anisotropy: 8, needsUpdate: true }) }, uScan: { value: new Vector4(0, 0, 0, 0) }, uBase: { value: Number(base) }, uKeep: { value: 1 }, uHole: { value: new Vector4() }, uHoleScan: { value: new Vector4() } }
    const g = new BufferGeometry(), step = small ? 2 : 1, cx = Math.floor((nx - 1) / step) + 1, cy = Math.floor((ny - 1) / step) + 1, ij = new Float32Array(cx * cy * 3), index = new Uint32Array((cx - 1) * (cy - 1) * 6)
    let k = 0
    for (let j = 0; j < cy; j++) for (let i = 0; i < cx; i++) { ij[(j * cx + i) * 3] = i * step; ij[(j * cx + i) * 3 + 1] = j * step; if (i && j) { const q = j * cx + i; index.set([q, q - cx, q - 1, q - 1, q - cx, q - cx - 1], k); k += 6 } }
    g.setAttribute("position", new BufferAttribute(ij, 3)); g.setIndex(new BufferAttribute(index, 1))
    const place = (s: { uniforms: Record<string, IUniform>; vertexShader: string }, step2 = step) => {
      Object.assign(s.uniforms, world, this.own)
      s.vertexShader = s.vertexShader.replace("#include <common>", `#include <common>\n${vertex}`)
        .replace("#include <beginnormal_vertex>", `float st = ${step2}.0; vec3 a1 = spot(position.xy + vec2(st, 0.0)) - spot(position.xy - vec2(st, 0.0)), a2 = spot(position.xy + vec2(0.0, st)) - spot(position.xy - vec2(0.0, st)); vec3 objectNormal = normalize(cross(a2, a1));`)
        .replace("#include <begin_vertex>", `vec3 transformed = spot(position.xy); vec2 ij0 = position.xy; vAt = vec2(ij0.x / (uN.x - 1.0) - 0.5, 0.5 - ij0.y / (uN.y - 1.0)) * uSize; vHigh = texelFetch(uH, ivec2(ij0), 0).r; vUp = transformed.y;`)
    }
    const layer = (solid: boolean) => {
      const material = new MeshStandardMaterial({ roughness: 0.88 })
      if (solid) material.defines = { ...material.defines, SOLID: "1.0" }
      material.onBeforeCompile = (s) => {
        place(s)
        s.fragmentShader = s.fragmentShader.replace("#include <common>", `#include <common>\n${fragment}`).replace("#include <color_fragment>", "diffuseColor.rgb = ground();")
          .replace("#include <opaque_fragment>", `#include <opaque_fragment>
gl_FragColor.rgb = mix(gPale, gl_FragColor.rgb, gSolid);
gl_FragColor.rgb = mix(gl_FragColor.rgb, uSky, smoothstep(uFar.z, uFar.w, distance((vAt + uOff) * vec2(uS, -uS), uFar.xy)));`)
      }
      material.customProgramCacheKey = () => `land${solid}${step}`
      const mesh = new Mesh(g, material)
      mesh.receiveShadow = true; mesh.frustumCulled = false
      return mesh
    }
    this.ground = layer(false); this.solid = layer(true)
    this.walls = new Mesh(new BufferGeometry(), new ShaderMaterial({
      side: DoubleSide, uniforms: { ...world, ...this.own },
      vertexShader: `${shared}\nattribute vec3 foot; varying vec2 vP; varying float vT, vM, vL; void main() { vec2 p = position.xy + uOff; vP = p; vT = position.z; vM = solidAt(foot.yz); vL = dot(normalize(foot.yz - position.xy), vec2(0.5, 0.86)); float y = (foot.x - uH0) * uS * uEx + uLift * position.z * vM; gl_Position = projectionMatrix * modelViewMatrix * vec4(p.x * uS, y, -p.y * uS, 1.0); }`,
      fragmentShader: `uniform float uNight, uLift, uS; uniform vec3 uSky; uniform vec4 uFar, uHole, uHoleScan; uniform vec4 uScan; varying vec2 vP; varying float vT, vM, vL;
float rim(vec2 v, float r) { float a = atan(v.y, v.x); return r * (1.0 + 0.055 * sin(3.0 * a + 1.0) + 0.04 * sin(7.0 * a + 2.0) + 0.022 * sin(17.0 * a + uScan.x)); }
void main() { vec2 h = abs(vP - uHole.xy), hv = vP - uHoleScan.xy; if (vM < 0.5 || (h.x < uHole.z && h.y < uHole.w && length(hv) < rim(hv, uHoleScan.z))) discard;
  float y = vT * uLift / 0.5, w = fwidth(y), l = (1.0 - smoothstep(w * 0.5, w * 1.5, abs(fract(y - 0.5) - 0.5))) * (1.0 - smoothstep(0.3, 0.8, w));
  vec3 c = mix(vec3(0.5, 0.51, 0.53), vec3(0.17, 0.165, 0.175), uNight) * (0.75 + 0.45 * vL); c = mix(mix(uSky * 0.8, vec3(0.03), uNight), c, smoothstep(-0.1, 0.9, vT));
  c = mix(c, mix(vec3(0.24), vec3(0.42, 0.4, 0.2), uNight), l * 0.75); c = mix(c, mix(vec3(0.95), vec3(0.8, 0.78, 0.6), uNight), smoothstep(0.93, 0.97, vT));
  gl_FragColor = vec4(mix(c, uSky, smoothstep(uFar.z, uFar.w, distance(vP * vec2(uS, -uS), uFar.xy))), 1.0); }`,
    }))
    this.walls.frustumCulled = false
    const depth = new MeshDepthMaterial({ depthPacking: RGBADepthPacking })
    depth.defines = { ...depth.defines, SOLID: "1.0" }
    depth.onBeforeCompile = (s) => { place(s as never); s.fragmentShader = s.fragmentShader.replace("#include <common>", `#include <common>\n${shared}\nvarying vec2 vAt;`).replace("void main() {", "void main() { if (solidAt(vAt) < 0.5) discard;") }
    this.solid.customDepthMaterial = depth
    this.solid.castShadow = true
    if (houses) this.build(houses)
  }

  get base() { return this.of.kind === "wide" }

  highAt(e: number, n: number) { return heightIn(this.raw, this.high, e - this.raw.e, n - this.raw.n) }
  covers(e: number, n: number, by = 0) { return Math.abs(e - this.raw.e) < this.raw.w / 2 - by && Math.abs(n - this.raw.n) < this.raw.d / 2 - by }

  // How near every point is to the way one went, and when that was.
  walk(steps: Step[], joined: (a: Step, b: Step) => boolean) {
    const { n: [mx, my], near: close, when } = this.mask, { raw, radius: R } = this, c = raw.w / mx
    this.stale = false
    close.fill(0); when.fill(9)
    steps.forEach((b, i) => {
      for (const a of i && joined(steps[i - 1], b) ? [steps[i - 1], ...(b.stay ? [b] : [])] : [b]) {
      const x = (e: number) => (e - raw.e + raw.w / 2) / c, y = (n: number) => (raw.d / 2 - (n - raw.n)) / c, r = R / c
      const x0 = Math.max(0, Math.floor(Math.min(x(a.e), x(b.e)) - r)), x1 = Math.min(mx - 1, Math.ceil(Math.max(x(a.e), x(b.e)) + r)), y0 = Math.max(0, Math.floor(Math.min(y(a.n), y(b.n)) - r)), y1 = Math.min(my - 1, Math.ceil(Math.max(y(a.n), y(b.n)) + r))
      const dx = x(b.e) - x(a.e), dy = y(b.n) - y(a.n), l = dx * dx + dy * dy
      for (let j = y0; j <= y1; j++) for (let q = x0; q <= x1; q++) {
        const stay = a === b || l < 1e-9, t = l ? near(((q + 0.5 - x(a.e)) * dx + (j + 0.5 - y(a.n)) * dy) / l, 0, 1) : 0, k = 1 - Math.hypot(q + 0.5 - x(a.e) - dx * t, j + 0.5 - y(a.n) - dy * t) / (stay ? r : r * 0.55)
        if (k <= 0) continue
        const o = j * mx + q, at = a.t + (b.t - a.t) * t
        if (k > close[o]) close[o] = k
        if (k > 0.02 && at < when[o]) when[o] = at
      }
      }
    })
    const hash = (x: number, y: number) => { const v = Math.sin(x * 127.1 + y * 311.7) * 43758.5453; return v - Math.floor(v) }, every = (R / c) * 0.7
    for (let j = 0; j < my; j++) for (let i = 0; i < mx; i++) { const o = j * mx + i; if (!close[o]) continue; const x = i / every, y = j / every, [a, b] = [Math.floor(x), Math.floor(y)], [u, v] = [x - a, y - b].map((t) => t * t * (3 - 2 * t)); close[o] = Math.max(0, close[o] - ((hash(a, b) * (1 - u) + hash(a + 1, b) * u) * (1 - v) + (hash(a, b + 1) * (1 - u) + hash(a + 1, b + 1) * u) * v) * 0.16) }
    this.wall()
    const half = new Uint16Array(mx * my * 2)
    for (let i = 0; i < mx * my; i++) { half[i * 2] = DataUtils.toHalfFloat(close[i]); half[i * 2 + 1] = DataUtils.toHalfFloat(when[i]) }
    const t = new DataTexture(half, mx, my, RGFormat, HalfFloatType)
    Object.assign(t, { minFilter: LinearFilter, magFilter: LinearFilter, needsUpdate: true })
    this.own.uMask.value?.dispose(); this.own.uMask.value = t
  }
  // The sides of what is solid, all along its edge.
  private wall() {
    const { mask: { n: [mx, my], near: k }, raw } = this, L = 0.12, c = raw.w / mx, at: number[] = [], foot: number[] = [], index: number[] = []
    const X = (i: number) => (i + 0.5) * c - raw.w / 2, Y = (j: number) => raw.d / 2 - (j + 0.5) * c
    for (let j = 0; j < my - 1; j++) for (let i = 0; i < mx - 1; i++) {
      const v = [k[j * mx + i], k[j * mx + i + 1], k[(j + 1) * mx + i + 1], k[(j + 1) * mx + i]], n = v.filter((x) => x >= L).length
      if (!n || n === 4) continue
      const corner = [[X(i), Y(j)], [X(i + 1), Y(j)], [X(i + 1), Y(j + 1)], [X(i), Y(j + 1)]], cuts: number[][] = []
      for (let q = 0; q < 4; q++) { const [a, b] = [v[q], v[(q + 1) % 4]]; if (a >= L !== b >= L) { const t = (L - a) / (b - a), [p, o] = [corner[q], corner[(q + 1) % 4]]; cuts.push([p[0] + (o[0] - p[0]) * t, p[1] + (o[1] - p[1]) * t]) } }
      const gx = (v[1] + v[2] - v[0] - v[3]), gy = (v[0] + v[1] - v[2] - v[3]), gl = Math.hypot(gx, gy) || 1
      for (let q = 0; q + 1 < cuts.length; q += 2) { const o = at.length / 3; for (const [x, y] of [cuts[q], cuts[q + 1]]) for (const top of [0, 1]) { at.push(x, y, top); foot.push(this.highAt(x + raw.e, y + raw.n), x + (gx / gl) * c * 1.6, y + (gy / gl) * c * 1.6) } index.push(o, o + 1, o + 2, o + 2, o + 1, o + 3) }
    }
    const g = new BufferGeometry()
    g.setAttribute("position", new BufferAttribute(new Float32Array(at), 3)); g.setAttribute("foot", new BufferAttribute(new Float32Array(foot), 3)); g.setIndex(index)
    this.walls.geometry.dispose(); this.walls.geometry = g
  }
  nearAt(e: number, n: number) { const [mx, my] = this.mask.n, i = Math.floor(((e - this.raw.e) / this.raw.w + 0.5) * mx), j = Math.floor((0.5 - (n - this.raw.n) / this.raw.d) * my); return i < 0 || j < 0 || i >= mx || j >= my ? 0 : this.mask.near[j * mx + i] }

  private build({ at, foot, mid, index, lineAt, lineMid }: Houses) {
    const g = new BufferGeometry()
    g.setAttribute("position", new BufferAttribute(at, 3)); g.setAttribute("foot", new BufferAttribute(foot, 2)); g.setAttribute("mid", new BufferAttribute(mid, 2)); g.setIndex(new BufferAttribute(index, 1))
    const put = `float m = smoothstep(0.55, 0.95, solidAt(mid)), up = 1.0 - pow(1.0 - m, 2.0); { vec2 c = vec2(mid.x + uOff.x, -mid.y - uOff.y) * uS; for (int i = 0; i < 16; i++) { vec2 d = abs(c - uStand[i].xy) - uStand[i].zw; if (uStand[i].z > 0.0) up *= mix(0.06, 1.0, smoothstep(0.0, 2.0, max(d.x, d.y))); } }
vec3 transformed = vec3((position.x + uOff.x) * uS, (foot.x - uH0) * uS * uEx + uLift + (position.z > 0.5 ? max(foot.y * uS * uBex, 0.03) * up : -0.35), -(position.y + uOff.y) * uS);
if (m < 0.01) transformed = vec3(0.0, -99.0, 0.0);
vAt2 = position.xy + uOff; vTop = position.z;`
    const place = (s: { uniforms: Record<string, IUniform>; vertexShader: string }) => {
      Object.assign(s.uniforms, world, this.own)
      s.vertexShader = s.vertexShader.replace("#include <common>", `#include <common>\n${shared}\nattribute vec2 foot, mid; uniform float uBex; uniform vec4 uStand[16]; varying vec2 vAt2; varying float vTop;`).replace("#include <begin_vertex>", put)
    }
    const material = new MeshStandardMaterial({ roughness: 0.8, flatShading: true, side: DoubleSide })
    material.onBeforeCompile = (s) => {
      place(s)
      s.fragmentShader = s.fragmentShader.replace("#include <common>", "#include <common>\nvarying vec2 vAt2; varying float vTop; uniform float uNight, uS; uniform vec3 uSky; uniform vec4 uFar;")
        .replace("#include <color_fragment>", "diffuseColor.rgb = mix(vec3(0.9, 0.905, 0.91), vec3(0.72, 0.71, 0.73), uNight) * mix(0.72, 1.0, vTop);")
        .replace("#include <opaque_fragment>", "#include <opaque_fragment>\ngl_FragColor.rgb = mix(gl_FragColor.rgb, uSky, smoothstep(uFar.z, uFar.w, distance(vAt2 * vec2(uS, -uS), uFar.xy)));")
    }
    const depth = new MeshDepthMaterial({ depthPacking: RGBADepthPacking, side: DoubleSide })
    depth.onBeforeCompile = (s) => place(s as never)
    this.houses = new Mesh(g, material)
    this.houses.customDepthMaterial = depth
    this.houses.castShadow = this.houses.receiveShadow = true
    this.houses.frustumCulled = false
    const l = new BufferGeometry()
    l.setAttribute("position", new BufferAttribute(lineAt, 3)); l.setAttribute("mid", new BufferAttribute(lineMid, 2))
    this.prints = new LineSegments(l, new ShaderMaterial({
      transparent: true, depthWrite: false, uniforms: { ...world, ...this.own },
      vertexShader: `${shared}\nattribute vec2 mid; uniform vec4 uFar; varying float vA; void main() { vec2 p = position.xy + uOff; vec2 v = p - uScan.xy; vA = (1.0 - smoothstep(0.1, 0.5, solidAt(mid))) * smoothstep(rim(v, uScan.z), rim(v, uScan.z) * 0.9, length(v)) * (1.0 - smoothstep(uFar.z, uFar.w, distance(p * vec2(uS, -uS), uFar.xy))); gl_Position = projectionMatrix * modelViewMatrix * vec4(p.x * uS, (position.z - uH0) * uS * uEx + 0.06, -p.y * uS, 1.0); }`,
      fragmentShader: "uniform float uNight; varying float vA; void main() { if (vA < 0.02) discard; gl_FragColor = vec4(mix(vec3(0.42, 0.44, 0.46), vec3(0.3, 0.3, 0.34), uNight), vA * 0.5); }",
    }))
    this.prints.frustumCulled = false
  }

  // ---- unfolding ----
  begin(e: number, n: number) { this.centre = { e, n }; this.t = 0; this.f = 0; this.on = true }
  // Other ways on the same land: only what is solid starts again.
  refill(e: number, n: number) { if (this.t >= 1) { this.centre = { e, n }; this.f = 0; this.fill = 0 } }
  // A better sheet of the same land goes on where this one is.
  take(old: Sheet) { Object.assign(this, { reach: old.reach, fill: old.fill, centre: old.centre, on: old.on, t: old.t, f: old.f }); this.own.uKeep.value = old.own.uKeep.value }
  dispose() {
    for (const m of this.parts) { m.geometry.dispose(); (m.material as Material).dispose(); m.customDepthMaterial?.dispose(); m.removeFromParent() }
    (this.own.uInk.value as Texture<ImageBitmap>).image.close()
    for (const u of [this.own.uH, this.own.uInk, this.own.uMask]) u.value?.dispose()
  }
  end() { this.on = false }
  get parts() { return [this.ground, this.solid, this.walls, this.houses, this.prints].filter((m) => !!m) }
  get front() { return this.on && this.t < 1 ? this.t : undefined }
  // `wide` is how far the contours have to come to be out of the picture.
  step(dt: number, wide: number, seconds: number, skip = false) {
    const was = this.reach
    if (this.on) {
      if (skip) this.t = this.f = 1
      this.t = Math.min(1, this.t + dt / seconds)
      if (this.t > 0.55) this.f = Math.min(1, this.f + dt / seconds / 0.95)
      const ease = (t: number) => (t < 0.5 ? 2 * t * t : 1 - (-2 * t + 2) ** 2 / 2)
      this.reach = this.t >= 1 ? 1e9 : Math.max(1, wide * ease(this.t) ** 1.25)
      this.fill = this.f >= 1 ? 1e9 : Math.max(0.001, wide * ease(this.f) ** 1.4)
      return this.t < 1 || this.f < 1
    }
    if (!this.reach) return false
    this.reach = Math.min(this.reach, wide) - (wide * dt) / 0.45
    this.fill = Math.min(this.fill, this.reach)
    if (this.reach <= 0) this.reach = this.fill = 0
    return was > 0
  }
  // Once a finer sheet lies there, what is solid here would only be a coarse copy around it.
  keep(on: boolean, dt: number) { const u = this.own.uKeep, was = u.value as number; u.value = near(was + (on ? dt : -dt) / 0.5, 0, 1); return u.value !== was }
  aim(lens: { e: number; n: number }, hole?: Sheet) {
    const { raw, own, centre } = this
    ;(own.uOff.value as Vector2).set(raw.e - lens.e, raw.n - lens.n)
    ;(own.uScan.value as Vector4).set(centre.e - lens.e, centre.n - lens.n, this.reach, this.fill)
    if (hole?.reach) { (own.uHole.value as Vector4).set(hole.raw.e - lens.e, hole.raw.n - lens.n, hole.raw.w / 2, hole.raw.d / 2); (own.uHoleScan.value as Vector4).set(hole.centre.e - lens.e, hole.centre.n - lens.n, hole.reach, 0) } else (own.uHole.value as Vector4).set(0, 0, -1, -1)
    for (const p of this.parts) p.visible = this.base || this.reach > 0
  }
}
// How near to where one was the land is solid, for each kind of sheet.
const radius = { wide: 17_000, city: 1250, street: 380 }
let worker: Worker | undefined, asked = 0
const waiting = new Map<number, PromiseWithResolvers<Ready>>()
// The browser keeps the files, so coming back reads nothing again.
export async function loadSheet(of: MapSheet, small: boolean) {
  if (!worker) {
    worker = new Worker(new URL("./land.worker.ts", import.meta.url), { type: "module" })
    worker.onmessage = ({ data: { id, ready, error } }) => { const p = waiting.get(id); waiting.delete(id); if (ready) p?.resolve(ready); else p?.reject(new Error(error)) }
    worker.onerror = (e) => { for (const p of waiting.values()) p.reject(new Error(e.message || "地图读不出来")); dropSheets() }
  }
  const p = Promise.withResolvers<Ready>(), id = asked++
  waiting.set(id, p)
  worker.postMessage({ id, small, url: ["json", "bin"].map((ext) => new URL(`/api/map/${of.key}.${ext}?v=${of.version}`, location.href).href) })
  return new Sheet(of, await p.promise, of.kind === "wide" ? (radius.wide * of.w) / 800_000 : radius[of.kind], small)
}

// Nobody waits for them any more.
export function dropSheets() {
  if (waiting.size) { worker?.terminate(); worker = undefined }
  waiting.clear()
}

// Rays from a point up in the air to where the contours are being drawn, and the ring they will reach.
export class Rays {
  mesh = new LineSegments(new BufferGeometry(), new LineBasicMaterial({ transparent: true, depthWrite: false, vertexColors: true }))
  constructor() { this.mesh.frustumCulled = false; this.mesh.visible = false }
  set(from: [number, number, number], ends: [number, number, number][], alpha: number, night: number) {
    this.mesh.visible = alpha > 0.01 && ends.length > 0
    if (!this.mesh.visible) return
    const at: number[] = [], tint: number[] = [], c = night > 0.5 ? [0.95, 0.9, 0.58] : [0.16, 0.17, 0.19]
    for (const e of ends) { at.push(...from, ...e); tint.push(...c, 0.9 * alpha, ...c, 0.4 * alpha) }
    ends.forEach((e, i) => { const q = ends[i + 1]; if (q && Math.hypot(q[0] - e[0], q[2] - e[2]) < 14) { at.push(...e, ...q); tint.push(...c, alpha, ...c, alpha) } })
    const g = this.mesh.geometry
    g.dispose(); this.mesh.geometry = new BufferGeometry()
    this.mesh.geometry.setAttribute("position", new BufferAttribute(new Float32Array(at), 3)); this.mesh.geometry.setAttribute("color", new BufferAttribute(new Float32Array(tint), 4))
  }
}
