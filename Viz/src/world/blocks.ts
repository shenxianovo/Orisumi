// Thousands of boxes that travel from one arrangement to the next. Every block keeps where it was and where it goes;
// the vertex shader does the moving, so an arrangement costs one upload.
import {
  Color, DynamicDrawUsage, InstancedBufferAttribute, type InstancedBufferGeometry, Mesh, MeshDepthMaterial, MeshStandardMaterial, RGBADepthPacking, type IUniform,
} from "three"
import { cutBox } from "./box"
import { clearing, words } from "./haze"

export type Place = { x: number; y: number; z: number; w: number; h: number; d: number; left?: boolean; right?: boolean; delay?: number; run?: number; hide?: boolean; when?: number; solid?: number }

const vertexHead = /* glsl */ `
attribute vec3 inset;
attribute vec3 fromPos, fromSize, toPos, toSize, fromTint, toTint;
attribute vec4 joints; // left and right joint before, left and right joint after
attribute vec3 extra;  // delay, distance along the run, glow
attribute vec2 when;   // the moment it came to be, in bins of the day shown; how solid it gets
uniform float uMove, uPaint, uLift, uCut, uSpread, uClock, uPace;
varying vec3 vTint, vAt, vSize, vFace;
varying float vRun, vGlow, vAlong, vSolid, vBack;
varying float vLeft;
${clearing}
float eased(float t) { return t < 0.5 ? 8.0 * t * t * t * t : 1.0 - pow(-2.0 * t + 2.0, 4.0) / 2.0; }
vec3 placeBlock() {
  float t = clamp((uMove * (1.0 + uSpread) - extra.x * uSpread), 0.0, 1.0);
  float k = eased(t);
  vec3 size = max(mix(fromSize, toSize, k), vec3(0.0001));
  vec3 center = mix(fromPos, toPos, k);
  float far = min(length(toPos.xz - fromPos.xz) * 0.12, 1.0);
  center.y += sin(t * 3.14159265) * uLift * far;
  // Nothing is there before its moment. Then it is a cloud of dots that close up into a surface while it rises.
  float on = clamp((uClock - when.x) / uPace, 0.0, 1.0);
  vSolid = min(on, when.y);
  float up = 1.0 - pow(1.0 - on, 3.0);
  center.y -= size.y * (1.0 - up) * 0.5;
  size.y *= up;
#ifdef SHADOW_ONLY
  size *= step(0.5, vSolid);
#else
  size *= step(0.0001, on);
#endif
  float joint = position.x < 0.0 ? mix(joints.x, joints.z, step(0.5, k)) : mix(joints.y, joints.w, step(0.5, k));
  vec3 cut = min(vec3(uCut), size * 0.3) * inset;
  cut.x *= 1.0 - joint;
  vec3 local = position * (size * 0.5 - cut);
  vAt = local + size * 0.5;
  vSize = size;
  vFace = normal;
  vRun = extra.y + vAt.x;
  vGlow = extra.z;
  vAlong = center.x + local.x;
  vBack = center.z;
  vTint = mix(fromTint, toTint, uPaint);
  // Where the page has words a block goes as a whole. The middle of one longer than an hour may be far from what is seen of it.
  vec4 mid = projectionMatrix * modelViewMatrix * vec4(center, 1.0);
  vLeft = size.x > 12.0 ? 1.0 : clearAt((mid.xy / mid.w * vec2(0.5, -0.5) + 0.5) * uSize);
  return center + local;
}
`

const fragmentHead = /* glsl */ `
varying vec3 vTint, vAt, vSize, vFace;
varying float vRun, vGlow, vAlong, vSolid, vBack;
uniform float uDetail, uNight, uLamps, uDim;
uniform vec3 uBack;
varying float vLeft;
// Dots on every face, never closer than a few pixels; what is not certain, or not there yet, is only dots.
void dissolve() {
  if (vSolid >= 1.0) return;
  vec2 p = abs(vFace.y) > 0.5 ? vec2(vAlong, vAt.z) : abs(vFace.z) > 0.5 ? vec2(vAlong, vAt.y) : vAt.zy;
  float px = max(fwidth(p.x), fwidth(p.y));
  float g = 0.3 * exp2(ceil(max(0.0, log2(px * 5.0 / 0.3))));
  if (length(fract(p / g) - 0.5) > mix(0.2, 0.76, vSolid)) discard;
}
`

const sizes = { fromPos: 3, fromSize: 3, toPos: 3, toSize: 3, fromTint: 3, toTint: 3, extra: 3, joints: 4, when: 2 }

export class Blocks {
  mesh: Mesh<InstancedBufferGeometry, MeshStandardMaterial>
  uniforms: Record<string, IUniform>
  count = 0
  private attrs = {} as Record<keyof typeof sizes, InstancedBufferAttribute>
  private room = 0
  places: Place[] = []

  constructor({ cut = 0.18, roughness = 0.62, metalness = 0, detail = 1, surface = "", dim = 0 }: { dim?: number; cut?: number; roughness?: number; metalness?: number; detail?: number; surface?: string } = {}) {
    const geometry = cutBox()
    this.uniforms = {
      uMove: { value: 1 }, uPaint: { value: 1 }, uLift: { value: 14 }, uCut: { value: cut }, uSpread: { value: 0.9 }, uDetail: { value: detail }, uNight: { value: 0 }, uLamps: { value: 0 }, uDim: { value: dim },
      uClock: { value: 1e6 }, uPace: { value: 5 }, ...words,
    }
    const material = new MeshStandardMaterial({ roughness, metalness })
    const place = (shader: { uniforms: Record<string, IUniform>; vertexShader: string }) => {
      Object.assign(shader.uniforms, this.uniforms)
      shader.vertexShader = shader.vertexShader.replace("#include <common>", `#include <common>\n${vertexHead}`)
        .replace("#include <begin_vertex>", "vec3 transformed = placeBlock();")
    }
    material.onBeforeCompile = (shader) => {
      place(shader)
      shader.fragmentShader = shader.fragmentShader.replace("#include <common>", `#include <common>\n${fragmentHead}`)
        .replace("#include <color_fragment>", `dissolve();\n// Black paint would be lost on a black floor.
diffuseColor.rgb = max(vTint, vec3(0.07) * uNight) * (1.0 - uNight * uDim);\n${surface}`)
        .replace("#include <opaque_fragment>", "#include <opaque_fragment>\ngl_FragColor.rgb = mix(uBack, gl_FragColor.rgb, vLeft);")
        .replace("#include <emissivemap_fragment>", `totalEmissiveRadiance += vTint * vGlow;
// What the lamps between the hours throw on the side that faces them.
float lamp = (abs(fract(vAlong / 12.0) - 0.5)) * 12.0;
totalEmissiveRadiance += vTint * vec3(1.0, 0.8, 0.56) * uNight * uLamps * step(-4.0, vBack) * exp(-lamp * lamp / 40.0) * (0.06 + step(0.5, vFace.z) * 0.42 * exp(-vAt.y * 0.24));`)
    }
    const depth = new MeshDepthMaterial({ depthPacking: RGBADepthPacking })
    depth.defines = { SHADOW_ONLY: "" }
    depth.onBeforeCompile = place
    this.mesh = new Mesh(geometry, material)
    this.mesh.customDepthMaterial = depth
    this.mesh.castShadow = this.mesh.receiveShadow = true
    this.mesh.frustumCulled = false
    geometry.instanceCount = 0
    this.grow(64)
  }

  // Makes room for more than there have been at once so far.
  private grow(room: number) {
    const { geometry } = this.mesh
    geometry.dispose() // or the buffers about to be replaced would stay on the graphics card
    for (const name of Object.keys(sizes) as (keyof typeof sizes)[]) {
      const a = new InstancedBufferAttribute(new Float32Array(room * sizes[name]), sizes[name]).setUsage(DynamicDrawUsage)
      if (this.room) a.array.set(this.attrs[name].array)
      geometry.setAttribute(name, a)
      this.attrs[name] = a
    }
    this.room = room
  }

  // Where each block is right now, and in what colour, becomes what it starts from. When they are not the same ones any more
  // `was` tells which one it was; a new one rises where it belongs.
  arrange(places: Place[], was: (i: number) => number | undefined = (i) => i) {
    const n = places.length
    if (n > this.room) this.grow(Math.ceil(n * 1.3))
    const { fromPos, fromSize, toPos, toSize, fromTint, toTint, joints, extra, when } = this.attrs
    const [t, spread, painted] = [this.uniforms.uMove.value as number, this.uniforms.uSpread.value as number, this.uniforms.uPaint.value as number]
    for (let i = 0; i < this.count; i++) {
      const k = eased(Math.min(1, Math.max(0, t * (1 + spread) - extra.getX(i) * spread)))
      for (let a = 0; a < 3; a++) {
        fromPos.setComponent(i, a, fromPos.getComponent(i, a) * (1 - k) + toPos.getComponent(i, a) * k)
        fromSize.setComponent(i, a, fromSize.getComponent(i, a) * (1 - k) + toSize.getComponent(i, a) * k)
        fromTint.setComponent(i, a, fromTint.getComponent(i, a) * (1 - painted) + toTint.getComponent(i, a) * painted)
      }
    }
    const [pos, dims, tint, sides] = [fromPos, fromSize, fromTint, joints].map((a) => a.array.slice())
    for (let i = 0; i < n; i++) {
      const p = places[i]
      const size = p.hide ? [0, 0, 0] : [p.w, p.h, p.d]
      const j = was(i)
      if (j !== undefined && j < this.count) {
        fromPos.set(pos.subarray(j * 3, j * 3 + 3), i * 3)
        fromSize.set(dims.subarray(j * 3, j * 3 + 3), i * 3)
        fromTint.set(tint.subarray(j * 3, j * 3 + 3), i * 3)
        toTint.set(tint.subarray(j * 3, j * 3 + 3), i * 3)
        joints.setXY(i, sides[j * 4 + 2], sides[j * 4 + 3])
      } else {
        fromPos.setXYZ(i, p.x, p.y, p.z)
        fromSize.setXYZ(i, size[0], 0, size[2])
        toTint.setX(i, unpainted)
        joints.setXY(i, 0, 0)
      }
      toPos.setXYZ(i, p.x, p.y + size[1] / 2, p.z)
      toSize.setXYZ(i, size[0], size[1], size[2])
      joints.setZ(i, p.left ? 1 : 0); joints.setW(i, p.right ? 1 : 0)
      extra.setX(i, p.delay ?? 0); extra.setY(i, p.run ?? 0)
      when.setXY(i, p.when ?? -1e6, p.solid ?? 1)
    }
    this.count = n
    this.places = places
    this.mesh.geometry.instanceCount = n
    this.uniforms.uMove.value = 0
    for (const a of [fromPos, fromSize, toPos, toSize, joints, extra, when]) a.needsUpdate = true
  }

  // How far a block without a delay has come after a part of the move.
  way(t: number) { return eased(Math.min(1, t * (1 + (this.uniforms.uSpread.value as number)))) }
  // Straight to the end of the current move.
  settle() { this.uniforms.uMove.value = 1 }

  step(dt: number, seconds: number) {
    const { uMove, uPaint } = this.uniforms
    const busy = uMove.value < 1 || uPaint.value < 1
    uMove.value = Math.min(1, uMove.value + dt / seconds)
    uPaint.value = Math.min(1, uPaint.value + dt / 0.7)
    return busy
  }

  paint(tint: (i: number) => Color, glow?: (i: number) => number, now = false) {
    const { fromTint, toTint, extra } = this.attrs
    const k = this.uniforms.uPaint.value as number
    for (let i = 0; i < this.count; i++) {
      const c = tint(i)
      const own = now || toTint.getX(i) === unpainted
      for (let a = 0; a < 3; a++) fromTint.setComponent(i, a, own ? [c.r, c.g, c.b][a] : fromTint.getComponent(i, a) * (1 - k) + toTint.getComponent(i, a) * k)
      toTint.setXYZ(i, c.r, c.g, c.b)
      if (glow) extra.setZ(i, glow(i))
    }
    this.uniforms.uPaint.value = now ? 1 : 0
    fromTint.needsUpdate = toTint.needsUpdate = extra.needsUpdate = true
  }
}

const unpainted = -1 // a new block has its colour from the start
const eased = (t: number) => (t < 0.5 ? 8 * t ** 4 : 1 - (-2 * t + 2) ** 4 / 2)
