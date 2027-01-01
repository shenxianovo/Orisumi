// The camera as something with weight: it is told where to look from and gets there on damped springs. How near comes
// first, then the direction, and the lean settles last, so a move has a beginning and an end and can be broken off anywhere.
import { MathUtils, PerspectiveCamera, Vector3 } from "three"

export type Shot = {
  x: number; y: number; z: number // what it looks at
  turn: number; tilt: number; lean: number; lens: number // degrees
  far: number
  blur: number // of what is nearer or farther than what it is about, 0 to 1
  thing?: number // how far away what it is about stands, where that is not the point it looks at
}
// How large the picture is where it looks says how near it seems, whatever the lens. It is moved by factors, not by steps.
type State = Omit<Shot, "far" | "thing"> & { size: number }
const keys = ["x", "y", "z", "turn", "tilt", "lean", "lens", "blur", "size"] as const
const pace: Record<(typeof keys)[number], number> = { x: 1, y: 1, z: 1, size: 1.12, turn: 0.86, tilt: 0.94, lean: 0.62, lens: 0.9, blur: 0.8 }

const tan = (lens: number) => Math.tan((lens * Math.PI) / 360)
const stateOf = ({ far, thing: _, ...s }: Shot): State => ({ ...s, size: Math.log(far * tan(s.lens)) })
const shotOf = ({ size, ...s }: State): Shot => ({ ...s, far: Math.exp(size) / tan(s.lens) })

export class Rig {
  camera = new PerspectiveCamera(20, 1, 1, 4000)
  goal: Shot = { x: 0, y: 0, z: 0, turn: 0, tilt: 40, lean: 0, far: 200, lens: 20, blur: 0 }
  now: Shot = { ...this.goal }
  private state = stateOf(this.goal)
  private speed: State = { x: 0, y: 0, z: 0, turn: 0, tilt: 0, lean: 0, lens: 0, blur: 0, size: 0 }
  private via?: { state: State; left: number }
  // It leans into its own turns, unless it is moved by hand.
  bank = 0
  private banked = 0
  // Where the pointer is on the picture, from the middle, -1 to 1.
  sway = { x: 0, y: 0 }
  private eased = { x: 0, y: 0 }
  stiffness = 26
  base = 0 // of what carries it along x; everything else is told relative to that
  target = new Vector3()

  jump(shot: Shot) { this.goal = { ...shot }; this.state = stateOf(shot); this.via = undefined; this.banked = 0; for (const k of keys) this.speed[k] = 0 }

  // On its way it can head for somewhere else first.
  go(shot: Shot, stiffness: number, via?: Shot, seconds = 0) {
    // The same picture, told by the point it shows at the height that is looked at next. Between a floor far below and a
    // desk close by it would otherwise sink before it comes near.
    if (Math.abs(shot.y - this.state.y) > 0.01) {
      const s = shotOf(this.state), [turn, tilt] = this.bearing(s)
      const far = s.far + (s.y - shot.y) / Math.sin(tilt)
      if (far > 0.5) {
        const d = (s.far - far) * Math.cos(tilt)
        this.state = stateOf({ ...s, x: s.x + Math.sin(turn) * d, y: shot.y, z: s.z + Math.cos(turn) * d, far })
        this.speed.y = this.speed.size = 0
      }
    }
    this.goal = shot
    this.stiffness = stiffness
    this.via = via && { state: stateOf(via), left: seconds }
  }

  // By hand, which also takes it up and down. The same picture is told by the point it shows as far away as what is looked
  // at next, for seen from low down a little height is a long way over the floor.
  steer(shot: Shot, stiffness: number) {
    if (shot.y || this.state.y) {
      const s = shotOf(this.state), [turn, tilt] = [s.turn, s.tilt].map(MathUtils.degToRad)
      const back = new Vector3(Math.sin(turn) * Math.cos(tilt), Math.sin(tilt), Math.cos(turn) * Math.cos(tilt))
      const nearer = new Vector3(shot.x - s.x, shot.y - s.y, shot.z - s.z).dot(back), far = s.far - nearer
      if (far > 0.5) {
        this.state = stateOf({ ...s, x: s.x + back.x * nearer, y: s.y + back.y * nearer, z: s.z + back.z * nearer, far })
        this.speed.size *= s.far / far
      }
    }
    this.goal = shot
    this.stiffness = stiffness
    this.via = undefined
  }

  // How far away the floor is where it looks.
  get reach() { return this.now.far + this.now.y / Math.sin(MathUtils.degToRad(this.now.tilt)) }

  // Onto something that moves, or off it again, without a jump.
  ride(x: number) {
    const d = this.base - x
    this.state.x += d
    if (this.via) this.via.state.x += d
    this.goal = { ...this.goal, x: this.goal.x + d }
    this.base = x
  }

  step(dt: number) {
    const goal = this.via ? this.via.state : stateOf(this.goal)
    let moving = this.via ? 1 : 0
    if (this.via && (this.via.left -= dt) <= 0) this.via = undefined
    for (const k of keys) {
      // Critically damped, solved exactly so that a dropped frame does not overshoot.
      const w = Math.sqrt(this.stiffness) * pace[k], e = Math.exp(-w * dt)
      const d = this.state[k] - goal[k]
      const t = (this.speed[k] + w * d) * dt
      this.speed[k] = (this.speed[k] - w * t) * e
      this.state[k] = goal[k] + (d + t) * e
      moving = Math.max(moving, Math.abs(d) / (k === "size" || k === "blur" ? 1 : k === "x" || k === "y" || k === "z" ? this.goal.far : 100))
    }
    const { x, z, turn } = this.speed
    const s = shotOf(this.state), a = MathUtils.degToRad(s.turn)
    const across = MathUtils.radToDeg((x * Math.cos(a) - z * Math.sin(a)) / s.far)
    const lean = MathUtils.clamp((turn + across * 0.4) * this.bank, -9, 9)
    this.banked += (lean - this.banked) * Math.min(1, dt * 7)
    this.eased.x += (this.sway.x - this.eased.x) * Math.min(1, dt * 3.2)
    this.eased.y += (this.sway.y - this.eased.y) * Math.min(1, dt * 3.2)
    this.place()
    return moving > 1e-4 || Math.abs(this.banked) > 0.01 || Math.abs(this.sway.x - this.eased.x) + Math.abs(this.sway.y - this.eased.y) > 2e-3
  }

  // Which way it looks, with what the pointer adds.
  private bearing(s: Shot) { return [s.turn + this.eased.x * 1.5, Math.min(89.9, Math.max(2, s.tilt + this.eased.y * 0.9))].map(MathUtils.degToRad) }

  place() {
    const s = (this.now = shotOf(this.state)), [turn, tilt] = this.bearing(s)
    const x = s.x + this.base
    this.target.set(x, s.y, s.z)
    this.camera.position.set(x + Math.sin(turn) * Math.cos(tilt) * s.far, s.y + Math.sin(tilt) * s.far, s.z + Math.cos(turn) * Math.cos(tilt) * s.far)
    this.camera.up.set(0, 1, 0)
    this.camera.lookAt(this.target)
    this.camera.rotateZ(MathUtils.degToRad(s.lean + this.banked))
    // Deep enough for what stands behind the middle of the picture, however far away it is seen from. The nearer it began,
    // the less it could tell a thin thing from what it lies on.
    Object.assign(this.camera, { fov: s.lens, near: Math.max(s.far < 30 ? 0.3 : 1, s.far * 0.03), far: Math.max(4000, s.far * 1.5 + 1000) })
    this.camera.updateProjectionMatrix()
    this.camera.updateMatrixWorld()
  }
}
