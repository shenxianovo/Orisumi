// Reads a sheet and makes of it all that is heavy, so that the land can be moved meanwhile.
import { ShapeUtils, Vector2 } from "three"
import { heightIn, type Grid, type Ready } from "./land"

// Metres from the middle of the sheet, as the server writes them (Viz/Server/Maps). Houses are in tenths.
type Raw = Grid & { water: number[][][]; roads: [number, number[]][]; build: number[][]; names: [string, number, number, number][] }

// Water, roads and rails, drawn once into a picture that lies on the land, its first row in the south.
function ink(raw: Raw, W: number) {
  const Hh = Math.round((W * raw.d) / raw.w), c = new OffscreenCanvas(W, Hh), p = c.getContext("2d")!, k = W / raw.w
  p.fillStyle = "#000"; p.fillRect(0, 0, W, Hh)
  p.translate(W / 2, Hh / 2); p.scale(k, k); p.globalCompositeOperation = "lighten"; p.lineJoin = p.lineCap = "round"
  p.fillStyle = "#f00"
  for (const rings of raw.water) { p.beginPath(); for (const r of rings) { for (let i = 0; i < r.length; i += 2) p[i ? "lineTo" : "moveTo"](r[i], r[i + 1]); p.closePath() } p.fill("evenodd") }
  const px = 1 / k, width = [4, 7, 12, 15, 24, 9, 8], close = raw.w < 20e3, mid = raw.w < 100e3
  const color = ["#003000", "#007800", "#009000", "#00c800", "#00ff00", "#0000ff", "#800000"]
  for (const g of [0, 1, 2, 3, 4, 5, 6]) {
    if (!mid && g === 6) continue
    p.strokeStyle = !close && !mid ? (g === 4 ? "#00a000" : "#005000") : color[g]; p.lineWidth = Math.max(width[g] * (mid && !close ? 1.6 : 1), px * (close ? 1.4 : mid ? 1.1 : 0.9)); p.beginPath()
    for (const [q, l] of raw.roads) if (q === g) for (let i = 0; i < l.length; i += 2) p[i ? "lineTo" : "moveTo"](l[i], l[i + 1])
    p.stroke()
  }
  return c.transferToImageBitmap()
}

function houses(raw: Raw, high: Float32Array) {
  const at: number[] = [], foot: number[] = [], mid: number[] = [], index: number[] = [], lineAt: number[] = [], lineMid: number[] = []
  for (const [h, ...q] of raw.build) {
    const p = Array.from({ length: q.length / 2 }, (_, i) => new Vector2(q[i * 2] / 10, q[i * 2 + 1] / 10))
    if (ShapeUtils.area(p) < 0) p.reverse()
    const e = p.reduce((s, v) => s + v.x, 0) / p.length, n = p.reduce((s, v) => s + v.y, 0) / p.length
    const all = p.map((v) => heightIn(raw, high, v.x, v.y)), low = Math.min(...all), top1 = Math.max(...all), o = at.length / 3, N = p.length
    for (const top of [0, 1]) for (const v of p) { at.push(v.x, v.y, top); foot.push(top ? top1 : low, h / 10); mid.push(e, n) }
    for (let i = 0; i < N; i++) { const j = (i + 1) % N; index.push(o + i, o + j, o + i + N, o + i + N, o + j, o + j + N); lineAt.push(p[i].x, p[i].y, all[i], p[j].x, p[j].y, all[j]); lineMid.push(e, n, e, n) }
    for (const [a, b, c] of ShapeUtils.triangulateShape(p, [])) index.push(o + N + a, o + N + b, o + N + c)
  }
  return { at: new Float32Array(at), foot: new Float32Array(foot), mid: new Float32Array(mid), index: new Uint32Array(index), lineAt: new Float32Array(lineAt), lineMid: new Float32Array(lineMid) }
}

self.onmessage = async ({ data: { id, url, small } }: MessageEvent<{ id: number; url: [string, string]; small: boolean }>) => {
  try {
    const [json, bin] = await Promise.all(url.map(async (u) => { const res = await fetch(u); if (!res.ok) throw new Error(`地图读不出来（${res.status}）`); return res }))
    const [raw, grid] = await Promise.all([json.json() as Promise<Raw>, bin.arrayBuffer()]), { e, n, w, d, nx, ny, names } = raw, all = nx * ny
    const high = new Float32Array(grid, 0, all), relief = new Float32Array(grid, all * 4, all), both = new Float32Array(all * 2)
    for (let i = 0; i < all; i++) { both[i * 2] = high[i]; both[i * 2 + 1] = relief[i] }
    const ready: Ready = { raw: { e, n, w, d, nx, ny, names }, high: high.slice(), both, ink: ink(raw, small ? 2048 : 4096), houses: raw.build.length ? houses(raw, high) : undefined }
    self.postMessage({ id, ready }, { transfer: [ready.high.buffer, both.buffer, ready.ink, ...Object.values(ready.houses ?? {}).map((a) => a.buffer)] as Transferable[] })
  } catch (error) { self.postMessage({ id, error: error instanceof Error ? error.message : String(error) }) }
}
