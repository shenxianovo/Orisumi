// Words painted on things: every distinct text is drawn once into a shared sheet, every use is one instanced quad.
import {
  CanvasTexture, Color, InstancedBufferAttribute, InstancedMesh, LinearFilter, LinearMipmapLinearFilter, MeshStandardMaterial, Object3D, PlaneGeometry, SRGBColorSpace,
} from "three"

export type Label = {
  text: string
  x: number; y: number; z: number
  size: number // height of a capital, in world units
  on: "floor" | "front" | "top" | "back"
  color: string
  align?: "left" | "center" | "right"
  max?: number // squeezed, then dropped, when wider than this
  shrink?: boolean // or smaller instead
  face?: "wide" | "plain"
  alpha?: number
  when?: number // the moment it appears, in bins of the day shown
  far?: boolean // not to be read, and so not there, while the camera is close to something else
}

const line = 128, cap = 74
const family = '"Archivo Variable", "PingFang SC", "Microsoft YaHei", sans-serif'
const faces = { wide: { font: `800 ${cap / 0.7}px ${family}`, stretch: "expanded" }, plain: { font: `600 ${cap / 0.7}px ${family}`, stretch: "normal" } } as const

export class Labels {
  mesh: InstancedMesh<PlaneGeometry, MeshStandardMaterial>
  private pen: CanvasRenderingContext2D
  private sheet: CanvasTexture
  private known = new Map<string, { u: number; v: number }>()
  private widths = new Map<string, number>()
  private at = { x: 0, y: 0 }
  private rect: InstancedBufferAttribute
  private fade: InstancedBufferAttribute
  opacity = { value: 1 }
  glow = { value: 0 }
  clock = { value: 1e6 }
  night = { value: 0 } // dark words on the floor turn pale as the light goes
  close = { value: 0 }

  constructor(private capacity: number, private W = 4096, private H = 4096) {
    this.pen = Object.assign(document.createElement("canvas"), { width: W, height: H }).getContext("2d")!
    this.sheet = new CanvasTexture(this.pen.canvas)
    Object.assign(this.sheet, { minFilter: LinearMipmapLinearFilter, magFilter: LinearFilter, anisotropy: 16, colorSpace: SRGBColorSpace, generateMipmaps: true })
    const geometry = new PlaneGeometry(1, 1)
    this.rect = new InstancedBufferAttribute(new Float32Array(capacity * 4), 4)
    this.fade = new InstancedBufferAttribute(new Float32Array(capacity * 3), 3)
    geometry.setAttribute("rect", this.rect)
    geometry.setAttribute("fade", this.fade)
    // Letters have a depth, their quads have none: before the empty sky they would be as far out of focus as it is.
    const material = new MeshStandardMaterial({ transparent: true, roughness: 0.8, polygonOffset: true, polygonOffsetFactor: -2, polygonOffsetUnits: -2 })
    material.onBeforeCompile = (s) => {
      s.uniforms.sheet = { value: this.sheet }
      s.uniforms.uOpacity = this.opacity
      s.uniforms.uGlow = this.glow
      s.uniforms.uClock = this.clock
      s.uniforms.uNight = this.night
      s.uniforms.uClose = this.close
      s.vertexShader = s.vertexShader.replace("#include <common>", "#include <common>\nattribute vec4 rect; attribute vec3 fade; uniform float uClock, uClose; varying vec2 vSheet; varying float vFade, vFlat;")
        .replace("#include <begin_vertex>", "#include <begin_vertex>\nvSheet = rect.xy + uv * rect.zw; vFlat = max(fade.z, 0.0); vFade = fade.x * clamp((uClock - fade.y) * 0.4, 0.0, 1.0) * (1.0 - uClose * max(-fade.z, 0.0));")
      s.fragmentShader = s.fragmentShader.replace("#include <common>", "#include <common>\nuniform sampler2D sheet; uniform float uOpacity, uGlow, uNight; varying vec2 vSheet; varying float vFade, vFlat;")
        .replace("#include <alphamap_fragment>", "diffuseColor.a *= texture2D(sheet, vSheet).a * uOpacity * vFade;\ndiffuseColor.rgb = mix(diffuseColor.rgb, 1.0 - diffuseColor.rgb * 0.6, uNight * vFlat);\ndiffuseColor.a *= 1.0 - 0.45 * uNight * vFlat * step(vFade, 0.2);\nif (diffuseColor.a < 0.02) discard;")
        .replace("#include <emissivemap_fragment>", "totalEmissiveRadiance += diffuseColor.rgb * uGlow;")
    }
    this.mesh = new InstancedMesh(geometry, material, capacity)
    this.mesh.setColorAt(0, new Color())
    this.mesh.frustumCulled = false
    this.mesh.receiveShadow = true
    this.mesh.renderOrder = 2
    this.mesh.count = 0
  }

  private hold(face: "wide" | "plain") {
    this.pen.font = faces[face].font
    this.pen.fontStretch = faces[face].stretch
  }

  private width(text: string, face: "wide" | "plain") {
    let w = this.widths.get(face + text)
    if (w === undefined) {
      this.hold(face)
      this.widths.set(face + text, (w = Math.min(this.W - 8, Math.ceil(this.pen.measureText(text).width) + 8)))
    }
    return w
  }

  // How much room it takes, in world units.
  room(l: Label) { return Math.min(l.max ?? Infinity, (this.width(l.text, l.face ?? "plain") * l.size) / cap) }

  // Where on the sheet it stands. Undefined when the sheet is full.
  private find(text: string, face: "wide" | "plain", w: number) {
    const known = this.known.get(face + text)
    if (known) return known
    if (this.at.x + w > this.W) this.at = { x: 0, y: this.at.y + line }
    if (this.at.y + line > this.H) return undefined
    this.hold(face)
    this.pen.fillStyle = "#fff"
    this.pen.textBaseline = "alphabetic"
    this.pen.fillText(text, this.at.x + 4, this.at.y + (line + cap) / 2 - 1, this.W - 8)
    const spot = { u: this.at.x / this.W, v: 1 - (this.at.y + line) / this.H }
    this.known.set(face + text, spot)
    this.at.x += w + 8
    this.sheet.needsUpdate = true
    return spot
  }

  // One of them goes up or down with what it is painted on.
  raise(i: number, y: number) { this.mesh.instanceMatrix.array[i * 16 + 13] = y + 0.02; this.mesh.instanceMatrix.needsUpdate = true }

  set(list: Label[], anew = false): void {
    if (anew) { this.pen.clearRect(0, 0, this.W, this.H); this.known.clear(); this.widths.clear(); this.at = { x: 0, y: 0 } }
    const o = new Object3D()
    const c = new Color()
    let n = 0
    for (const l of list) {
      if (n >= this.capacity) break
      const wide = this.width(l.text, l.face ?? "plain")
      const scale = Math.min(l.size / cap, l.shrink && l.max ? l.max / wide : Infinity)
      let w = wide * scale
      if (l.max && w > l.max) { if (w * 0.72 > l.max) continue; w = l.max }
      const spot = this.find(l.text, l.face ?? "plain", wide)
      if (!spot) {
        if (!anew) return this.set(list, true) // what earlier days have left on the sheet makes way
        continue
      }
      const shift = l.align === "center" ? 0 : l.align === "right" ? -w / 2 : w / 2
      o.scale.set(w, line * scale, 1)
      o.rotation.set(l.on === "front" ? 0 : -Math.PI / 2, 0, 0)
      if (l.on === "front") o.position.set(l.x + shift, l.y, l.z + 0.02)
      else o.position.set(l.x + shift, l.y + 0.02, l.z)
      o.updateMatrix()
      this.mesh.setMatrixAt(n, o.matrix)
      this.mesh.setColorAt(n, c.set(l.color))
      this.rect.setXYZW(n, spot.u, spot.v, wide / this.W, line / this.H)
      this.fade.setXYZ(n, l.alpha ?? 1, l.when ?? -1e6, l.on === "floor" ? 1 : l.far ? -1 : 0)
      n++
    }
    this.mesh.count = n
    this.mesh.instanceMatrix.needsUpdate = this.mesh.instanceColor!.needsUpdate = this.rect.needsUpdate = this.fade.needsUpdate = true
  }
}

// The sheet is drawn on a canvas, which does not wait for web fonts by itself.
export const ready = () => Promise.all(Object.values(faces).map((f) => document.fonts.load(f.font, "09 Aa")))
