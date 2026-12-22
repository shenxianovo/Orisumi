// A box with 45° edges whose size is given per instance while the cut stays the same width: each vertex says which corner
// it belongs to and along which axes it is pulled in by the cut.
import { BufferAttribute, InstancedBufferGeometry } from "three"

type V = [number, number, number]

export function cutBox() {
  const corner: number[] = [], inset: number[] = [], normal: number[] = [], index: number[] = []
  const face = (points: { s: V; i: V }[], n: V) => {
    const at = corner.length / 3
    const length = Math.hypot(...n)
    for (const p of points) { corner.push(...p.s); inset.push(...p.i); normal.push(n[0] / length, n[1] / length, n[2] / length) }
    // Wind so that the face looks along its normal.
    const [a, b, c] = points.map((p) => p.s.map((v, k) => v * (1 - p.i[k] * 0.2)) as V)
    const u = b.map((v, k) => v - a[k]), w = c.map((v, k) => v - a[k])
    const cross = [u[1] * w[2] - u[2] * w[1], u[2] * w[0] - u[0] * w[2], u[0] * w[1] - u[1] * w[0]]
    const out = cross[0] * n[0] + cross[1] * n[1] + cross[2] * n[2] > 0
    for (let k = 1; k < points.length - 1; k++) index.push(at, at + (out ? k : k + 1), at + (out ? k + 1 : k))
  }
  const sides = [-1, 1]
  for (let axis = 0; axis < 3; axis++) {
    const [b, c] = [(axis + 1) % 3, (axis + 2) % 3]
    for (const s of sides) {
      const n: V = [0, 0, 0]; n[axis] = s
      face([[-1, -1], [1, -1], [1, 1], [-1, 1]].map(([p, q]) => {
        const v: V = [0, 0, 0]; v[axis] = s; v[b] = p; v[c] = q
        const i: V = [1, 1, 1]; i[axis] = 0
        return { s: v, i }
      }), n)
    }
    // The four edges that run along this axis.
    for (const p of sides) for (const q of sides) {
      const n: V = [0, 0, 0]; n[b] = p; n[c] = q
      const at = (end: number, flat: number) => {
        const v: V = [0, 0, 0]; v[axis] = end; v[b] = p; v[c] = q
        const i: V = [1, 1, 1]; i[flat] = 0
        return { s: v, i }
      }
      face([at(-1, b), at(1, b), at(1, c), at(-1, c)], n)
    }
  }
  for (const x of sides) for (const y of sides) for (const z of sides)
    face([0, 1, 2].map((flat) => { const i: V = [1, 1, 1]; i[flat] = 0; return { s: [x, y, z] as V, i } }), [x, y, z])

  const geometry = new InstancedBufferGeometry()
  geometry.setAttribute("position", new BufferAttribute(new Float32Array(corner), 3))
  geometry.setAttribute("inset", new BufferAttribute(new Float32Array(inset), 3))
  geometry.setAttribute("normal", new BufferAttribute(new Float32Array(normal), 3))
  geometry.setIndex(index)
  return geometry
}
