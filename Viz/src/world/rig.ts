// The camera as something with weight: it is told where to look from and gets there on a damped spring.
import { PerspectiveCamera, Vector3 } from "three"

export type Shot = { x: number; y: number; z: number; turn: number; tilt: number; far: number; lens: number } // degrees
const keys = ["x", "y", "z", "turn", "tilt", "far", "lens"] as const

export class Rig {
  camera = new PerspectiveCamera(20, 1, 1, 4000)
  now: Shot = { x: 0, y: 0, z: 0, turn: 0, tilt: 40, far: 200, lens: 20 }
  goal: Shot = { ...this.now }
  private speed: Shot = { x: 0, y: 0, z: 0, turn: 0, tilt: 0, far: 0, lens: 0 }
  sway = { x: 0, y: 0 }
  private eased = { x: 0, y: 0 }
  stiffness = 26
  target = new Vector3()

  jump(shot: Shot) { this.now = { ...shot }; this.goal = { ...shot }; for (const k of keys) this.speed[k] = 0 }

  step(dt: number) {
    let moving = 0
    const w = Math.sqrt(this.stiffness)
    const e = Math.exp(-w * dt)
    for (const k of keys) {
      // Critically damped, solved exactly so that a dropped frame does not overshoot.
      const d = this.now[k] - this.goal[k]
      const t = (this.speed[k] + w * d) * dt
      this.speed[k] = (this.speed[k] - w * t) * e
      this.now[k] = this.goal[k] + (d + t) * e
      moving = Math.max(moving, Math.abs(d) / (k === "far" ? this.goal.far : 100))
    }
    this.eased.x += (this.sway.x - this.eased.x) * Math.min(1, dt * 3)
    this.eased.y += (this.sway.y - this.eased.y) * Math.min(1, dt * 3)
    this.place()
    return moving > 1e-4 || Math.abs(this.sway.x - this.eased.x) + Math.abs(this.sway.y - this.eased.y) > 1e-3
  }

  place() {
    const s = this.now
    const [turn, tilt] = [((s.turn + this.eased.x * 2.4) * Math.PI) / 180, (Math.min(89.9, s.tilt + this.eased.y * 1.4) * Math.PI) / 180]
    this.target.set(s.x, s.y, s.z)
    this.camera.position.set(s.x + Math.sin(turn) * Math.cos(tilt) * s.far, s.y + Math.sin(tilt) * s.far, s.z + Math.cos(turn) * Math.cos(tilt) * s.far)
    this.camera.up.set(0, 1, 0)
    this.camera.lookAt(this.target)
    // Deep enough for what stands behind the middle of the picture, however far away it is seen from.
    const deep = Math.max(4000, s.far * 1.5 + 1000)
    if (this.camera.fov !== s.lens || this.camera.far !== deep) { this.camera.fov = s.lens; this.camera.far = deep; this.camera.updateProjectionMatrix() }
    this.camera.updateMatrixWorld()
  }
}
