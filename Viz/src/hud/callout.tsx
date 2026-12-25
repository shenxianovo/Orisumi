// Brackets around what the pointer is on, and a line to what it is called.
import { useEffect, useRef, useState } from "react"
import { clock, duration, hours, monthDay, weekdayName, type Device } from "../data"
import { bins, type Day } from "../range"
import { trackOf } from "../tracks"
import { keys } from "../world/keys"
import { before, curveNames, nameOf, pressesIn, type Detail } from "../world/model"
import { curves } from "../world/scene-day"
import type { Hit, World } from "../world/world"
import { walkAt } from "./body"
import { useFrame } from "./frame"
import { did } from "./sessions"

const vague = "无法判断是否在用"
type Words = { title: string; time?: string; text?: string; apps?: { app: string; n: number }[]; pulse?: number; value?: string; where?: string }

// The span between two bins of the day shown.
const between = (world: World, a: number, b: number) => `${clock(world.timeAt(a))}–${clock(world.timeAt(b))}`

function wordsOf(hit: Hit, world: World, detail: Detail | undefined, days: Day[], devices: Map<string, Device>, chosen: string | undefined, pinned: number | undefined, until: number | undefined): Words | undefined {
  const pulse = "bin" in hit ? detail?.measured.pulse[hit.bin + before] : undefined
  switch (hit.kind) {
    case "record": return { title: hit.lane.name, time: clock(hit.record.at), text: hit.record.text, pulse }
    case "lane": return { title: hit.lane.name, time: hit.lane.records.length ? `${hit.lane.records.length} ${trackOf(hit.lane.key).unit}` : undefined }
    case "session": return { title: hit.session.title, time: between(world, hit.session.bins[0], hit.session.bins.at(-1)! + 1), text: did(hit.session) }
    case "rest": {
      const { asleep, a, b } = hit.rest
      const steps = asleep ? 0 : (detail?.steps.slice(a * 5, b * 5).reduce((n, v) => n + v, 0) ?? 0)
      return { title: asleep ? "睡眠" : "没用设备", time: between(world, a, b), text: `${duration(world.timeAt(b) - world.timeAt(a))}${steps ? `　走了 ${steps.toLocaleString("en")} 步` : ""}`, pulse }
    }
    case "pulse": {
      const walk = detail && walkAt(detail, hit.bin)
      return { title: "心率", time: clock(world.timeAt(hit.bin)), text: walk && `${between(world, walk.a / 5, walk.b / 5)}　走了 ${Math.round(walk.n).toLocaleString("en")} 步`, pulse }
    }
    case "stress": case "oxygen": { const v = detail?.measured[hit.kind][hit.bin + before]; return { title: curveNames[hit.kind], time: clock(world.timeAt(hit.bin)), value: v === undefined ? v : `${Math.round(v)}${curves[hit.kind].unit ?? ""}` } }
    case "room": return { title: "进入控制室" }
    case "keys": return { title: hit.click ? "鼠标" : "键盘" }
    case "month": return { title: `${Number(hit.date.slice(5, 7))} 月`, time: hit.ms ? `${hours(hit.ms)} 小时` : undefined }
    case "seen": return { title: { agents: "Agent", phone: "手机", visor: "头显", hands: "键盘和鼠标", left: "", right: "" }[hit.seen] || world.nameOf(hit.seen) }
    // As many as lie there. While the day plays their number changes from picture to picture.
    case "key": {
      const { name } = keys[hit.key]
      if (until === undefined || !detail) return { title: name }
      const apps = pressesIn(detail.presses.filter((p) => p.key === hit.key && p.at <= until && (!chosen || p.app.toLowerCase() === chosen.toLowerCase())))
      return { title: name, time: `${apps.reduce((n, a) => n + a.n, 0).toLocaleString("en")} 次`, apps: hit.key === pinned ? [] : apps.slice(0, 3) } // those of an open one are listed beside the picture
    }
    case "cell": {
      const { cell } = hit
      const at = world.timeAt(hit.bin + 0.5)
      const window = detail?.fronts.findLast((w) => w.a <= at && w.b > at && w.phone === cell.phone && w.app.toLowerCase() === cell.app.toLowerCase())
      return { title: nameOf(cell), time: between(world, cell.bin - cell.run, cell.bin - cell.run + cell.length), text: cell.kind !== "unsure" ? window?.title : cell.app && vague, where: window && devices.get(window.device)?.short, pulse }
    }
    case "day": {
      if (hit.record) return { title: hit.record.label, time: `${monthDay(hit.date)} ${clock(hit.record.at)}`, text: hit.record.text }
      const day = days.find((d) => d.date === hit.date)
      const unsure = day?.states[hit.bin] === "unsure"
      const app = day && (unsure || day.active[hit.bin]) && day.fronts[hit.bin]
      return {
        title: `${monthDay(hit.date)} ${weekdayName(hit.date)}`, time: day?.activeMs ? duration(day.activeMs) : undefined,
        text: app ? [clock(day.start + ((hit.bin + 0.5) / bins) * (day.end - day.start)), app, unsure && vague].filter(Boolean).join("　") : undefined,
      }
    }
    case "pile": return { title: hit.pile.app, time: duration(hit.pile.ms), text: hit.pile.sure ? undefined : vague }
  }
}

export function Callout({ world, detail, days, devices, chosen, pinned }: { world: World; detail: Detail | undefined; days: Day[]; devices: Map<string, Device>; chosen: string | undefined; pinned: number | undefined }) {
  const frame = useRef<HTMLDivElement>(null)
  const label = useRef<HTMLDivElement>(null)
  const leader = useRef<SVGPathElement>(null)
  const [hit, setHit] = useState<Hit>() // here, so that nothing else is drawn anew wherever the pointer goes
  useEffect(() => { world.onHover = setHit }, [world])
  const [until, setUntil] = useState<number>() // how far the day has got, unless it is on its way
  const words = hit && !world.isOpen(hit) ? wordsOf(hit, world, detail, days, devices, chosen, pinned, until) : undefined
  useFrame(world, () => {
    setUntil(world.playing ? undefined : world.at ?? bins)
    const spot = world.marked
    if (!spot || !frame.current || !label.current) return
    const { w, h } = world.stage.size
    // A long run can reach out of the picture; the brackets stay in it.
    const [x0, x1] = [Math.max(6, spot.x0 - 6), Math.min(w - 6, spot.x1 + 6)]
    const [y0, y1] = [Math.max(6, spot.y0 - 6), Math.min(h - 6, spot.y1 + 6)]
    frame.current.style.cssText = `transform:translate(${x0}px,${y0}px);width:${x1 - x0}px;height:${y1 - y0}px`
    const { offsetWidth: lw, offsetHeight: lh } = label.current
    // The line leaves the edge near the pointer, or the name of a long run would be far from it.
    const x = world.pointer && world.pointer.x > x0 && world.pointer.x < x1 ? world.pointer.x : (x0 + x1) / 2
    const right = Math.min(x1, x + 50) + 30 + lw < w - 12
    // All of it stands above what it is about, if there is room.
    const up = y0 - lh > 93
    const [fx, fy] = [right ? Math.min(x1, x + 50) : Math.max(x0, x - 50), up ? y0 : y1]
    const [tx, ty] = [fx + (right ? 22 : -22), fy + (up ? 4 - lh : 22)]
    label.current.style.transform = `translate(${Math.max(8, right ? tx + 8 : tx - 8 - lw)}px,${ty - 13}px)`
    leader.current?.setAttribute("d", `M${fx} ${fy}L${tx} ${ty}h${right ? 8 : -8}`)
  })
  if (!words) return null
  return (
    <div className="pointer-events-none absolute inset-0 overflow-hidden" aria-hidden>
      <div ref={frame} className="brackets absolute top-0 left-0" />
      <svg className="absolute inset-0 size-full"><path ref={leader} className="fill-none stroke-ink" strokeWidth={1.5} /></svg>
      <div ref={label} className="absolute top-0 left-0 max-w-80">
        <p className="flex w-fit items-center gap-3 bg-ink px-2 py-[3px] text-[13px] leading-5 text-ground">
          <b className="truncate font-semibold">{words.title}</b>
          {words.time && <span className="shrink-0 opacity-75">{words.time}</span>}
          {words.pulse && <span className="text-pulse">♥ {Math.round(words.pulse)}</span>}
          {words.value && <span>{words.value}</span>}
        </p>
        {!!words.apps?.length && <ul className="w-fit bg-glass px-2 py-1 text-[13px] leading-5 text-ink">{words.apps.map((a, _, all) => <li key={a.app} className="flex justify-between gap-4">{a.app}{all.length > 1 && <span className="tabular-nums">{a.n.toLocaleString("en")}</span>}</li>)}</ul>}
        {(words.text || words.where) && <p className="line-clamp-3 w-fit bg-glass px-2 py-1 text-[13px] leading-5 wrap-anywhere text-ink">{words.text}{words.where && <span className={`text-muted ${words.text ? "ml-2" : ""}`}>{words.where}</span>}</p>}
      </div>
    </div>
  )
}
