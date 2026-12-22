// Brackets around what the pointer is on, and a line to what it is called.
import { useRef } from "react"
import { clock, duration, monthDay, weekdayName, type Device } from "../data"
import { bins, type Day } from "../range"
import { isProject } from "../records"
import { before, nameOf, type Detail } from "../world/model"
import type { Hit, World } from "../world/world"
import { useFrame } from "./frame"

const vague = "无法判断是否在用"
type Words = { title: string; time?: string; text?: string; pulse?: number; where?: string }

// The span between two bins of the day shown.
const between = (world: World, a: number, b: number) => `${clock(world.timeAt(a))}–${clock(world.timeAt(b))}`

function wordsOf(hit: Hit, world: World, detail: Detail | undefined, days: Day[], devices: Map<string, Device>): Words | undefined {
  const pulse = "bin" in hit ? detail?.heart[hit.bin + before] : undefined
  switch (hit.kind) {
    case "record": return { title: hit.lane.name, time: clock(hit.record.at), text: hit.record.text, pulse }
    case "lane": return { title: hit.lane.name, time: hit.lane.records.length ? `${hit.lane.records.length} ${isProject(hit.lane.key) || hit.lane.key === "rest" ? "句" : "条"}` : undefined }
    case "rest": return { title: hit.rest.asleep ? "睡眠" : "离开", time: between(world, hit.rest.a, hit.rest.b), text: duration(world.timeAt(hit.rest.b) - world.timeAt(hit.rest.a)), pulse }
    case "cell": {
      const { cell } = hit
      const at = world.timeAt(hit.bin + 0.5)
      const window = detail?.windows.findLast((w) => w.a <= at && w.b > at && w.app.toLowerCase() === cell.app.toLowerCase())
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

export function Callout({ world, hit, detail, days, devices }: { world: World; hit: Hit | undefined; detail: Detail | undefined; days: Day[]; devices: Map<string, Device> }) {
  const frame = useRef<HTMLDivElement>(null)
  const label = useRef<HTMLDivElement>(null)
  const leader = useRef<SVGPathElement>(null)
  const words = hit && !world.isOpen(hit) ? wordsOf(hit, world, detail, days, devices) : undefined
  useFrame(world, () => {
    const [spot, at] = [world.marked, world.pointer]
    if (!spot || !at || !frame.current || !label.current) return
    const { w, h } = world.stage.size
    // A long run can reach out of the picture; the brackets stay in it.
    const [x0, x1] = [Math.max(6, spot.x0 - 6), Math.min(w - 6, spot.x1 + 6)]
    const [y0, y1] = [Math.max(6, spot.y0 - 6), Math.min(h - 6, spot.y1 + 6)]
    frame.current.style.cssText = `transform:translate(${x0}px,${y0}px);width:${x1 - x0}px;height:${y1 - y0}px`
    const { offsetWidth: lw, offsetHeight: lh } = label.current
    // The line leaves the edge near the pointer, or the name of a long run would be far from it.
    const right = Math.min(x1, at.x + 50) + 30 + lw < w - 12
    const up = y0 - 26 - lh / 2 > 80
    const [fx, fy] = [right ? Math.min(x1, at.x + 50) : Math.max(x0, at.x - 50), up ? y0 : y1]
    const [tx, ty] = [fx + (right ? 22 : -22), fy + (up ? -22 : 22)]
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
          <b className="font-semibold">{words.title}</b>
          {words.time && <span className="opacity-75">{words.time}</span>}
          {words.pulse && <span className="text-pulse">♥ {Math.round(words.pulse)}</span>}
        </p>
        {(words.text || words.where) && <p className="line-clamp-3 w-fit bg-glass px-2 py-1 text-[13px] leading-5 wrap-anywhere text-ink">{words.text}{words.where && <span className="ml-2 text-muted">{words.where}</span>}</p>}
      </div>
    </div>
  )
}
