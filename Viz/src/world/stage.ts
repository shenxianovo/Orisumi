// The canvas itself: camera, light, shadows and the passes a picture goes through. What stands on it is world.ts.
import {
  AmbientLight, Box3, Color, DirectionalLight, HalfFloatType, NoToneMapping, PCFShadowMap, PMREMGenerator, Ray, Scene, SRGBColorSpace, Uniform, Vector2, Vector3, Vector4, WebGLRenderer,
} from "three"
import { RoomEnvironment } from "three/addons/environments/RoomEnvironment.js"
import { Effect, EffectComposer, EffectPass, RenderPass, SMAAEffect, ToneMappingEffect, ToneMappingMode, VignetteEffect } from "postprocessing"
import { N8AOPostPass } from "n8ao"
import { Ground } from "./ground"
import { moodAt } from "./mood"
import { Rig, type Shot } from "./rig"

export const rad = Math.PI / 180
const towards = (turn: number, tilt: number) => new Vector3(Math.sin(turn * rad) * Math.cos(tilt * rad), Math.sin(tilt * rad), Math.cos(turn * rad) * Math.cos(tilt * rad))
const cornersOf = ({ min, max }: Box3) => Array.from({ length: 8 }, (_, i) => new Vector3(i & 1 ? max.x : min.x, i & 2 ? max.y : min.y, i & 4 ? max.z : min.z))

// The page's numbers and buttons stand on the picture, which fades out behind them.
class Haze extends Effect {
  back = new Color()
  size = new Vector2(1, 1)
  reach = new Vector4() // the haze of the pad
  constructor() {
    super("Haze", /* glsl */ `
uniform vec3 uBack; uniform vec2 uSize; uniform vec4 uReach;
void mainImage(const in vec4 inputColor, const in vec2 uv, out vec4 outputColor) {
  vec2 p = vec2(uv.x, 1.0 - uv.y) * uSize;
  float clear = smoothstep(uReach.x, uReach.y, p.x) * smoothstep(uReach.z, uReach.w, p.y);
  outputColor = vec4(mix(uBack, inputColor.rgb, 0.12 + 0.88 * clear), inputColor.a);
}`)
    this.uniforms.set("uBack", new Uniform(this.back)).set("uSize", new Uniform(this.size)).set("uReach", new Uniform(this.reach))
  }
}

export class Stage {
  scene = new Scene()
  rig = new Rig()
  ground = new Ground()
  size = { w: 1, h: 1 }
  // What the page's own panels cover, in pixels from each side. The haze behind them clears from here to there from the left, and from the top.
  pad: { left: number; right: number; top: number; bottom: number; haze: [number, number, number, number] } = { left: 0, right: 0, top: 0, bottom: 0, haze: [210, 400, 30, 120] }
  // How far shadows are needed, whatever the camera sees beyond.
  yard = new Box3(new Vector3(-150, -5, -240), new Vector3(330, 18, 70))
  private renderer: WebGLRenderer
  private composer: EffectComposer
  private sun = new DirectionalLight()
  private fill = new AmbientLight()
  private haze = new Haze()

  constructor(canvas: HTMLCanvasElement) {
    this.renderer = new WebGLRenderer({ canvas, antialias: false, powerPreference: "high-performance" })
    this.renderer.outputColorSpace = SRGBColorSpace
    this.renderer.toneMapping = NoToneMapping
    this.renderer.shadowMap.enabled = true
    this.renderer.shadowMap.type = PCFShadowMap
    this.scene.background = new Color()
    this.scene.environment = new PMREMGenerator(this.renderer).fromScene(new RoomEnvironment(), 0.05).texture
    this.sun.castShadow = true
    this.sun.shadow.mapSize.set(4096, 4096)
    this.sun.shadow.radius = 3
    this.sun.shadow.bias = -0.0003
    this.sun.shadow.normalBias = 0.05
    this.scene.add(this.sun, this.sun.target, this.fill, this.ground.mesh)
    this.composer = new EffectComposer(this.renderer, { frameBufferType: HalfFloatType, multisampling: 0 })
    this.composer.addPass(new RenderPass(this.scene, this.rig.camera))
    const ao = new N8AOPostPass(this.scene, this.rig.camera, 100, 100)
    Object.assign(ao.configuration, { aoRadius: 3.4, distanceFalloff: 1, intensity: 2.4, color: new Color("#1b2030"), gammaCorrection: false })
    ao.setQualityMode("Medium")
    this.composer.addPass(ao)
    this.composer.addPass(new EffectPass(this.rig.camera, new SMAAEffect(), this.haze, new ToneMappingEffect({ mode: ToneMappingMode.NEUTRAL }), new VignetteEffect({ darkness: 0.2, offset: 0.3 })))
  }

  resize(w: number, h: number, ratio: number) {
    this.size = { w, h }
    this.haze.size.set(w, h)
    this.renderer.setPixelRatio(ratio)
    this.renderer.setSize(w, h, false)
    this.composer.setSize(w, h, false)
    this.rig.camera.aspect = w / h
    this.rig.camera.updateProjectionMatrix()
  }

  draw(hour: number, lamps: number) {
    const m = moodAt(hour, lamps)
    this.sun.color.copy(m.sun)
    this.sun.intensity = m.power
    this.fill.color.copy(m.sky)
    this.fill.intensity = m.fill
    this.scene.environmentIntensity = m.room
    const { uSky, uNight, uFar } = this.ground.uniforms
    this.haze.reach.set(...this.pad.haze)
    for (const c of [this.scene.background as Color, uSky.value as Color, this.haze.back]) c.copy(m.back)
    uNight.value = lamps
    // However low the sun stands, the open floor is as bright as the horizon it runs into. A room throws 5.2 of its light on it.
    const lit = (k: "r" | "g" | "b") => (m.back[k] * Math.PI) / (m.sun[k] * m.power * Math.sin(m.lift * rad) + m.sky[k] * m.fill + 5.2 * m.room)
    this.ground.mesh.material.color.setRGB(lit("r"), lit("g"), lit("b"))
    const { position } = this.rig.camera
    ;(uFar.value as Vector4).set(position.x, position.z, this.rig.now.far * 1.6, this.rig.now.far * 4.5)
    this.shade(m.turn, m.lift)
    this.composer.render()
  }

  // Shadows are only needed where the camera looks, so that is all the shadow map covers.
  private shade(turn: number, lift: number) {
    const dir = towards(turn, lift)
    const right = new Vector3().crossVectors(new Vector3(0, 1, 0), dir).normalize()
    const up = new Vector3().crossVectors(dir, right)
    const { yard } = this
    const [xs, ys, zs]: number[][] = [[], [], []]
    for (const [x, y] of [[0, this.size.h], [this.size.w, this.size.h], [this.size.w, 0], [0, 0]]) {
      const { origin, direction } = this.ray(x, y)
      const t = direction.y < -0.01 ? Math.min(2000, -origin.y / direction.y) : 2000
      const p = origin.addScaledVector(direction, t).clamp(yard.min, yard.max)
      for (const h of [yard.min.y, yard.max.y]) { p.y = h; xs.push(p.dot(right)); ys.push(p.dot(up)); zs.push(p.dot(dir)) }
    }
    // In steps, so that shadow edges do not crawl while the camera moves.
    const low = (v: number[]) => Math.floor((Math.min(...v) - 6) / 8) * 8
    const high = (v: number[]) => Math.ceil((Math.max(...v) + 6) / 8) * 8
    const far = Math.max(...zs) + 60
    this.sun.position.copy(dir).multiplyScalar(far)
    Object.assign(this.sun.shadow.camera, { left: low(xs), right: high(xs), bottom: low(ys), top: high(ys), near: 1, far: far - Math.min(...zs) + 40 })
    this.sun.shadow.camera.updateProjectionMatrix()
  }

  // The shot from one side that has all of a box in view, clear of the page's own panels.
  fit(box: Box3, { turn, tilt, lens }: { turn: number; tilt: number; lens: number }): Shot {
    const back = towards(turn, tilt)
    const right = new Vector3().crossVectors(new Vector3(0, 1, 0), back).normalize()
    const up = new Vector3().crossVectors(back, right)
    const [tv, th] = [Math.tan((lens * rad) / 2), Math.tan((lens * rad) / 2) * this.rig.camera.aspect]
    const corners = cornersOf(box)
    const { pad, size } = this
    // In a narrow window the panels lie over part of the picture, or little of it would be left.
    const [kx, ky] = [Math.min(1, (size.w * 0.55) / (pad.left + pad.right)), Math.min(1, (size.h * 0.7) / (pad.top + pad.bottom))]
    const [x0, x1, y0, y1] = [-1 + (2 * pad.left * kx) / size.w, 1 - (2 * pad.right * kx) / size.w, -1 + (2 * pad.bottom * ky) / size.h, 1 - (2 * pad.top * ky) / size.h]
    const t = box.getCenter(new Vector3())
    let far = 400
    for (let n = 0; n < 40; n++) {
      const seen = corners.map((c) => { const v = c.clone().sub(t), z = Math.max(1, far - v.dot(back)); return [v.dot(right) / (z * th), v.dot(up) / (z * tv)] })
      const [xs, ys] = [seen.map((s) => s[0]), seen.map((s) => s[1])]
      const [a, b, c, d] = [Math.min(...xs), Math.max(...xs), Math.min(...ys), Math.max(...ys)]
      t.addScaledVector(right, ((a + b) / 2 - (x0 + x1) / 2) * far * th).addScaledVector(up, ((c + d) / 2 - (y0 + y1) / 2) * far * tv)
      far *= 1 + (Math.max((b - a) / (x1 - x0), (d - c) / (y1 - y0)) - 1) * 0.8
    }
    // The camera turns about a point on the floor.
    const s = -t.y / back.y
    t.addScaledVector(back, s)
    return { x: t.x, y: 0, z: t.z, turn, tilt, far: far - s, lens }
  }

  ray(x: number, y: number) {
    const { camera } = this.rig
    return new Ray(camera.position.clone(), new Vector3((x / this.size.w) * 2 - 1, 1 - (y / this.size.h) * 2, 0.5).unproject(camera).sub(camera.position).normalize())
  }

  floor(x: number, y: number) {
    const { origin, direction } = this.ray(x, y)
    return direction.y < -0.02 ? origin.addScaledVector(direction, -origin.y / direction.y) : undefined
  }

  // The part of the canvas a box covers, in pixels.
  covered(box: Box3) {
    const seen = cornersOf(box).map((c) => c.project(this.rig.camera))
    const [xs, ys] = [seen.map((c) => ((c.x + 1) / 2) * this.size.w), seen.map((c) => ((1 - c.y) / 2) * this.size.h)]
    return { x0: Math.min(...xs), x1: Math.max(...xs), y0: Math.min(...ys), y1: Math.max(...ys) }
  }

  dispose() { this.composer.dispose(); this.renderer.dispose(); this.renderer.forceContextLoss() }
}
