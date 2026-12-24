// The machine that stands at the present, or wherever the pointer is on the day.
import { DoubleSide, Group, InstancedMesh, Matrix4, Mesh, MeshStandardMaterial, SpotLight, type BufferGeometry, type Material, type Object3D } from "three"
import { GLTFLoader } from "three/addons/loaders/GLTFLoader.js"
import { day as tone, you } from "./paint"
import { Labels, ready } from "./text"
import url from "./world.glb?url"

const paint: Record<string, MeshStandardMaterial> = {
  yellow: new MeshStandardMaterial({ color: you, roughness: 0.55 }),
  white: new MeshStandardMaterial({ color: "#eef0f2", roughness: 0.6 }),
  dark: new MeshStandardMaterial({ color: tone.dark, roughness: 0.65 }),
  steel: new MeshStandardMaterial({ color: "#a7adb3", roughness: 0.4, metalness: 0.5 }),
  glass: new MeshStandardMaterial({ color: "#26323d", roughness: 0.12, metalness: 0.2 }),
  lamp: new MeshStandardMaterial({ color: "#fff3d0", roughness: 0.5, emissive: "#ffe9b0", emissiveIntensity: 0.2 }),
  screen: new MeshStandardMaterial({ color: "#101215", roughness: 0.35 }),
  leaf: new MeshStandardMaterial({ color: "#4a6b2c", roughness: 0.8, side: DoubleSide }),
  petal: new MeshStandardMaterial({ color: "#ffffff", roughness: 0.7, side: DoubleSide, emissive: "#ffffff", emissiveIntensity: 0.12 }),
  sprout: new MeshStandardMaterial({ color: "#86a548", roughness: 0.8, side: DoubleSide }),
}

// The paints outlive any one canvas and would keep hold of its renderer.
export const release = () => { for (const p of Object.values(paint)) p.dispose() }

export type Models = Map<string, Object3D>
export async function loadModels(): Promise<Models> {
  const { scene } = await new GLTFLoader().loadAsync(url)
  scene.traverse((o) => {
    if (!(o instanceof Mesh)) return
    o.material = paint[(o.material as Material).name] ?? paint.steel
    o.castShadow = o.receiveShadow = true
  })
  return new Map(scene.children.map((c) => [c.name, c]))
}

// Copies of one model that differ only in where they stand; one mesh per material.
export function crowd(model: Object3D, places: Matrix4[]) {
  const out = new Group()
  model.updateMatrixWorld(true)
  model.traverse((o) => {
    if (!(o instanceof Mesh)) return
    const many = new InstancedMesh(o.geometry as BufferGeometry, o.material as Material, places.length)
    places.forEach((m, i) => many.setMatrixAt(i, m))
    many.castShadow = many.receiveShadow = true
    many.frustumCulled = false
    out.add(many)
  })
  return out
}

export const lit = (power: number) => { paint.lamp.emissiveIntensity = 0.2 + power * 3; paint.yellow.emissive.set(you); paint.yellow.emissiveIntensity = power * 0.12 }

export class Gantry {
  group = new Group()
  lamp = new SpotLight("#ffe2b0", 0, 60, 0.75, 0.7, 1.2)
  private arm = new Group()
  private lift = new Group()
  private rope: Object3D
  private board = new Group() // the sign with the time on it
  private folded = 0
  private digits = new Labels(8, 2048, 512)
  private shown = ""
  x = 0
  goal = 0
  private speed = 0
  hook = 4
  hookGoal = 4

  constructor(private models: Models) {
    const take = (name: string) => models.get(name)!.clone()
    this.board.position.set(0, 13.9, 5.5)
    this.board.add(take("sign"), this.digits.mesh)
    this.rope = take("rope")
    this.lift.add(take("spreader"))
    this.digits.glow.value = 1.1
    this.digits.mesh.position.z = 0.36
    this.lamp.position.set(0, 11, 3)
    this.lamp.target.position.set(0, 0, 4)
    this.group.add(take("tower"), take("bracket"), this.board, take("trolley"), this.rope, this.lift, this.arm, this.lamp, this.lamp.target)
  }

  // The arm reaches over every lane, with a lamp above the middle of each while none is open.
  reach(start: number, end: number, pitch: number) {
    this.arm.clear()
    const parts = Math.ceil((end - start) / pitch - 0.01)
    if (!parts) return
    const put = (name: string, z: number) => { const m = this.models.get(name)!.clone(); m.position.set(0, 7.4, z); this.arm.add(m) }
    put("root", start)
    for (let i = 0; i < parts; i++) put("arm", start + i * pitch)
    put("tip", start + parts * pitch)
  }

  write(text: string) {
    if (text === this.shown) return
    this.shown = text
    void ready().then(() => this.digits.set([{ text, x: 0, y: 1.86, z: 0, size: 2, on: "front", color: you, face: "wide", align: "center" }]))
  }

  step(dt: number, stiffness = 60) {
    const w = Math.sqrt(stiffness), e = Math.exp(-w * dt), d = this.x - this.goal, t = (this.speed + w * d) * dt
    this.speed = (this.speed - w * t) * e
    this.x = this.goal + (d + t) * e
    this.hook += (this.hookGoal - this.hook) * Math.min(1, dt * 7)
    this.place()
    return Math.abs(this.x - this.goal) > 0.005 || Math.abs(this.hook - this.hookGoal) > 0.005
  }

  // The sign lies down where only a piece of it would be left in the picture.
  fold(dt: number, down: boolean) {
    const goal = Number(down)
    this.folded += (goal - this.folded) * (1 - Math.exp(-dt * 10))
    if (Math.abs(goal - this.folded) < 0.01) this.folded = goal
    this.board.scale.y = Math.max(0.001, 1 - this.folded)
    this.board.visible = this.folded < 1
    return this.folded !== goal
  }

  place() {
    this.group.position.x = this.x
    this.lift.position.y = this.hook
    this.rope.position.y = this.hook + 0.6
    this.rope.scale.y = Math.max(0.01, 11.7 - this.hook - 0.6)
  }
}
