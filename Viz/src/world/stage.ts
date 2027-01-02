// The canvas itself: camera, light, shadows and the passes a picture goes through. What stands on it is world.ts.
import {
  AmbientLight, Box3, Color, DirectionalLight, HalfFloatType, NoToneMapping, PCFShadowMap, PMREMGenerator, Ray, Scene, SRGBColorSpace, Vector3, Vector4, WebGLRenderer, type Object3D,
} from "three"
import { RoomEnvironment } from "three/addons/environments/RoomEnvironment.js"
import { DepthOfFieldEffect, Effect, EffectComposer, EffectPass, RenderPass, SMAAEffect, ToneMappingEffect, ToneMappingMode, VignetteEffect } from "postprocessing"
import { N8AOPostPass } from "n8ao"
import { Ground } from "./ground"
import { drift, Haze, words, type Room } from "./haze"
import { moodAt } from "./mood"
import { Rig, type Shot } from "./rig"

export const rad = Math.PI / 180
export const towards = (turn: number, tilt: number) => new Vector3(Math.sin(turn * rad) * Math.cos(tilt * rad), Math.sin(tilt * rad), Math.cos(turn * rad) * Math.cos(tilt * rad))
const cornersOf = ({ min, max }: Box3) => Array.from({ length: 8 }, (_, i) => new Vector3(i & 1 ? max.x : min.x, i & 2 ? max.y : min.y, i & 4 ? max.z : min.z))

// How far the page's own panels reach in from each side, in pixels, and where the words are.
export type Pad = { left: number; right: number; top: number; bottom: number; rooms: Room[] }

export class Stage {
  scene = new Scene()
  rig = new Rig()
  ground = new Ground()
  size = { w: 1, h: 1 }
  pad: Pad = { left: 0, right: 0, top: 0, bottom: 0, rooms: [] }
  // How far shadows are needed, whatever the camera sees beyond.
  yard = new Box3(new Vector3(-150, -5, -240), new Vector3(330, 18, 70))
  private renderer: WebGLRenderer
  private composer: EffectComposer
  private sun = new DirectionalLight()
  private fill = new AmbientLight()
  private haze = new Haze()
  private ao = new N8AOPostPass(this.scene, this.rig.camera, 100, 100)
  inside = 0 // how far the camera is in the control room, where things are small and the floor is far below
  // What the picture is about when only that is sharp, and the two ways to finish a picture.
  sharp = new Vector3()
  private depth = new DepthOfFieldEffect(this.rig.camera, { focusDistance: 100, focusRange: 60, bokehScale: 0, resolutionScale: 0.5 })
  private ends!: { deep: EffectPass; shallow: EffectPass }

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
    const { ao } = this
    Object.assign(ao.configuration, { aoRadius: 3.4, distanceFalloff: 1, intensity: 2.4, color: new Color("#1b2030"), gammaCorrection: false })
    ao.setQualityMode("Medium")
    this.composer.addPass(ao)
    const end = (...first: Effect[]) => {
      const pass = new EffectPass(this.rig.camera, new SMAAEffect(), ...first, this.haze, new ToneMappingEffect({ mode: ToneMappingMode.NEUTRAL }), new VignetteEffect({ darkness: 0.2, offset: 0.3 }))
      this.composer.addPass(pass)
      return pass
    }
    this.ends = { shallow: end(this.depth), deep: end() }
    // Only one of them draws.
    this.ends.shallow.renderToScreen = true
  }

  // The first scene pass draws into the composer's buffer. Compile those variants before the opening move,
  // or before something joins what is already there.
  prepare(what: Object3D = this.scene) {
    if (this.renderer.getContext().isContextLost()) return
    const target = this.renderer.getRenderTarget()
    try {
      this.renderer.setRenderTarget(this.composer.inputBuffer)
      return this.renderer.compileAsync(what, this.rig.camera, this.scene)
    } finally {
      this.renderer.setRenderTarget(target)
    }
  }

  resize(w: number, h: number, ratio: number) {
    this.size = { w, h }
    words.uSize.value.set(w, h)
    this.renderer.setPixelRatio(ratio)
    // The dearest part of a picture, and on a fine screen half as fine is still fine enough.
    this.ao.configuration.halfRes = ratio > 1.5
    this.renderer.setSize(w, h, false)
    this.composer.setSize(w, h, false)
    this.rig.camera.aspect = w / h
    this.rig.camera.updateProjectionMatrix()
  }

  drift(dt: number) { return drift(this.pad.rooms, 1 - Math.exp(-dt * 7)) }

  draw(hour: number, lamps: number) {
    const m = moodAt(hour, lamps)
    this.sun.color.copy(m.sun)
    this.sun.intensity = m.power
    this.fill.color.copy(m.sky)
    this.fill.intensity = m.fill
    this.scene.environmentIntensity = m.room
    const { uSky, uNight, uFar } = this.ground.uniforms
    for (const c of [this.scene.background as Color, uSky.value as Color, words.uBack.value]) c.copy(m.back)
    uNight.value = lamps
    this.haze.rest.value = 0.06 - 0.03 * lamps // on black, little light goes a long way
    // However low the sun stands, the open floor is as bright as the horizon it runs into. A room throws 5.2 of its light on it.
    const lit = (k: "r" | "g" | "b") => (m.back[k] * Math.PI) / (m.sun[k] * m.power * Math.sin(m.lift * rad) + m.sky[k] * m.fill + 5.2 * m.room)
    this.ground.mesh.material.color.setRGB(lit("r"), lit("g"), lit("b"))
    const { position } = this.rig.camera
    const { reach } = this.rig, sight = reach + (70 - reach) * this.inside
    ;(uFar.value as Vector4).set(position.x, position.z, sight * 1.6, sight * 4.5)
    this.ao.configuration.aoRadius = 3.4 - 2.7 * this.inside
    this.shade(m.turn, m.lift)
    const { blur } = this.rig.now
    const shallow = blur > 0.02
    this.ends.shallow.enabled = shallow
    this.ends.deep.enabled = !shallow
    if (shallow) {
      const coc = this.depth.cocMaterial
      coc.adoptCameraSettings(this.rig.camera)
      coc.focusDistance = position.distanceTo(this.sharp)
      coc.focusRange = reach * 0.7
      this.depth.bokehScale = blur * 0.005 * this.renderer.getPixelRatio() * this.size.h
    }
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
  fit(boxes: Box3 | Box3[], { turn, tilt, lens, lean = 0, blur = 0 }: { turn: number; tilt: number; lens: number; lean?: number; blur?: number }): Shot {
    const back = towards(turn, tilt)
    const right = new Vector3().crossVectors(new Vector3(0, 1, 0), back).normalize()
    const up = new Vector3().crossVectors(back, right)
    for (const v of [right, up]) v.applyAxisAngle(back, lean * rad)
    const [tv, th] = [Math.tan((lens * rad) / 2), Math.tan((lens * rad) / 2) * this.rig.camera.aspect]
    const { pad, size } = this
    // In a narrow window the panels lie over part of the picture, or little of it would be left.
    const [kx, ky] = [Math.min(1, (size.w * 0.55) / (pad.left + pad.right)), Math.min(1, (size.h * 0.7) / (pad.top + pad.bottom))]
    // Each side of what is left is a plane through the camera, and every corner has to be inside of it: that says how far away it is at least.
    const corners = [boxes].flat().flatMap(cornersOf)
    const between = (axis: Vector3, from: number, to: number) => {
      const low = Math.min(...corners.map((c) => c.dot(axis) + from * c.dot(back))), high = Math.max(...corners.map((c) => c.dot(axis) + to * c.dot(back)))
      return { far: (high - low) / (to - from), at: (far: number) => (low - from * far + high - to * far) / 2 }
    }
    const across = between(right, (-1 + (2 * pad.left * kx) / size.w) * th, (1 - (2 * pad.right * kx) / size.w) * th)
    const upward = between(up, (-1 + (2 * pad.bottom * ky) / size.h) * tv, (1 - (2 * pad.top * ky) / size.h) * tv)
    const away = Math.max(across.far, upward.far)
    const eye = back.clone().multiplyScalar(away).addScaledVector(right, across.at(away)).addScaledVector(up, upward.at(away))
    // In a window with hardly any height left it would sink into the ground. It stays above, and the box lower in the picture.
    if (eye.y < 1.5) eye.addScaledVector(up, (1.5 - eye.y) / up.y)
    // The camera turns about a point on the floor.
    const far = eye.y / back.y
    const depths = corners.map((c) => c.dot(back)), thing = eye.dot(back) - (Math.min(...depths) + Math.max(...depths)) / 2
    return { x: eye.x - back.x * far, y: 0, z: eye.z - back.z * far, turn, tilt, lean, far, lens, blur, thing }
  }

  // What a pixel is worth at a point of a shot, or where it looks.
  unit({ x, y, z, turn, tilt, far, lens }: Shot, at?: Vector3) {
    const away = far - (at ? at.clone().sub(new Vector3(x, y, z)).dot(towards(turn, tilt)) : 0)
    return (2 * away * Math.tan((lens * rad) / 2)) / this.size.h
  }

  ray(x: number, y: number) {
    const { camera } = this.rig
    return new Ray(camera.position.clone(), new Vector3((x / this.size.w) * 2 - 1, 1 - (y / this.size.h) * 2, 0.5).unproject(camera).sub(camera.position).normalize())
  }

  floor(x: number, y: number) {
    const { origin, direction } = this.ray(x, y)
    return direction.y < -0.02 ? origin.addScaledVector(direction, -origin.y / direction.y) : undefined
  }

  // Where a point is on the canvas, and the part of it a box covers, in pixels.
  seen(p: Vector3) {
    const { x, y } = p.clone().project(this.rig.camera)
    return { x: ((x + 1) / 2) * this.size.w, y: ((1 - y) / 2) * this.size.h }
  }
  covered(box: Box3) {
    const seen = cornersOf(box).map((c) => this.seen(c))
    const [xs, ys] = [seen.map((c) => c.x), seen.map((c) => c.y)]
    return { x0: Math.min(...xs), x1: Math.max(...xs), y0: Math.min(...ys), y1: Math.max(...ys) }
  }

  dispose() { this.composer.dispose(); this.renderer.dispose(); this.renderer.forceContextLoss() }
}
