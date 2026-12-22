// What a click opens: the records of a lane, the windows of an app, or everything that was found. It has no box of its own.
// The picture fades out behind it, and it hangs on a rail that a line ties to the thing it is about.
import { useEffect, useLayoutEffect, useRef, useState, type ReactNode } from "react"
import { clock, duration } from "../data"
import type { Day } from "../range"
import { isProject, type Rec } from "../records"
import { nameOf, type Detail } from "../world/model"
import { you, day as tone, type Colors } from "../world/paint"
import type { Hit, World } from "../world/world"
import { useFrame } from "./frame"
import { IconButton } from "./icons"
import { Records, reveal, type Row } from "./records"
import { Count } from "./summary"

// Holds what is open, and what was closed for as long as it takes to leave. `tied` when it is about one thing in the picture.
export function Side({ world, tied, onSize, children }: { world: World; tied: boolean; onSize: (size: { w: number; h: number }) => void; children: ReactNode }) {
  const last = useRef<ReactNode>(null)
  const [state, setState] = useState<"opening" | "open" | "gone">("gone")
  const open = !!children
  if (open) last.current = children
  useEffect(() => {
    if (open) setState("opening")
    const wait = setTimeout(() => {
      setState(open ? "open" : "gone")
      if (!open) last.current = null
    }, open ? 1100 : 130)
    return () => clearTimeout(wait)
  }, [open])
  const shown = open || state !== "gone"
  const box = useRef<HTMLElement>(null)
  const line = useRef<SVGPathElement>(null)
  const knot = useRef<SVGPathElement>(null)
  const mark = useRef<HTMLElement>(null)
  // Let go of in the same step as it leaves the page, or it would be measured once more.
  useLayoutEffect(() => {
    if (!shown) return
    const watch = new ResizeObserver(() => onSize({ w: box.current!.offsetWidth, h: box.current!.offsetHeight }))
    watch.observe(box.current!)
    return () => watch.disconnect()
  }, [shown])
  const place = () => {
    if (!box.current || !line.current || !knot.current || !mark.current) return
    const spot = tied ? world.chosen : undefined
    const { left, top, right, bottom } = box.current.getBoundingClientRect()
    const below = getComputedStyle(mark.current).display === "none" // a rail above the words, on a phone
    // The line it is about, or as much of it as the list shows.
    const [row, list] = ["[aria-current]", ".list"].map((s) => box.current!.querySelector(s)?.getBoundingClientRect())
    const [from, to] = row && list ? [row.top, row.bottom].map((y) => Math.min(list.bottom - 12, Math.max(list.top + 4, y))) : [top, bottom]
    mark.current.style.cssText = `top:${from - top}px;height:${row && spot ? Math.max(8, to - from) : 0}px`
    for (const e of [line.current, knot.current]) e.style.display = spot ? "" : "none"
    if (!spot) return
    // From its edge to a rail beside it, or from its foot to one below it: straight, unless the rail does not reach as far.
    const [x, y] = below ? [spot.foot.x, Math.min(spot.foot.y, top)] : [Math.min(spot.side.x, left), spot.side.y]
    const at = below ? Math.min(right - 12, Math.max(left + 12, x)) : row ? (from + to) / 2 : Math.min(bottom - 0.75, Math.max(top + 0.75, y))
    const turn = below ? Math.min(top, y + Math.abs(at - x)) : Math.min(left, x + Math.abs(at - y))
    knot.current.setAttribute("d", `M${x - 3} ${y - 3}h6v6h-6z`)
    line.current.setAttribute("d", `M${x} ${y}${below ? `L${at} ${turn}V${top}` : `L${turn} ${at}H${left}`}`)
  }
  useFrame(world, place)
  if (!shown) return null
  return (
    <div data-state={!open ? "leaving" : state === "open" ? "open" : "opening"} inert={!open} className="side pointer-events-none absolute inset-0">
      <svg className="absolute inset-0 size-full fill-none">
        <defs><path ref={line} id="tie" pathLength={1} /></defs>
        <use href="#tie" className="tie stroke-ground/60" strokeWidth={5} />
        <path ref={knot} className="fill-ink stroke-ground/60" strokeWidth={3.5} paintOrder="stroke" />
        <use href="#tie" className="tie stroke-ink" strokeWidth={1.5} />
      </svg>
      <aside ref={box} onScrollCapture={place} className="pointer-events-auto absolute top-24 right-8 flex max-h-[calc(100%-14rem)] flex-col pl-5 text-[13px] small:inset-x-4 small:top-auto small:bottom-0 small:max-h-[calc(50%-0.5rem)] small:pt-3 small:pb-4 small:pl-0">
        <i className="rail absolute inset-y-0 left-0 w-0.5 bg-ink small:inset-x-0 small:top-0 small:h-0.5 small:w-auto"><i ref={mark} className="absolute -left-px w-1 bg-you small:hidden" /></i>
        {open ? children : last.current}
      </aside>
    </div>
  )
}

export function Panel({ title, color, big, unit, note, dated, children, onClose }: { title: ReactNode; color?: string; big: number | string; unit?: string; note?: ReactNode; dated?: boolean; children: ReactNode; onClose: () => void }) {
  return (
    <section className={`flex min-h-0 flex-col small:w-auto ${dated ? "w-110" : "w-95"}`}>
      <header {...reveal(0, "relative pr-10 pb-4")}>
        <h2 className="flex items-center gap-2 text-[15px] leading-6 font-semibold">
          {color && <i className="size-2.5 shrink-0 ring-1 ring-edge" style={{ background: color }} />}
          <span className="min-w-0 truncate">{title}</span>
        </h2>
        <p className="mt-1 whitespace-nowrap"><Count n={big} unit={unit} />{note && <span className="ml-3 text-xs text-muted">{note}</span>}</p>
        <IconButton icon="close" label="关闭" className="absolute -top-1 -right-2 p-2" onClick={onClose} />
      </header>
      <div className="list -mr-3 min-h-0 overflow-y-auto">{children}</div>
    </section>
  )
}

type Props = { world: World; day: Day; detail: Detail | undefined; colors: Colors; onChoose: (row: Row) => void; onClose: () => void }

export function HitPanel({ hit, world, day, detail, colors, onChoose, onClose }: Props & { hit: Hit }) {
  if (hit.kind === "record" || hit.kind === "lane") {
    const { lane } = hit
    const mine = isProject(lane.key) || lane.key === "rest"
    return (
      <Panel title={lane.name} color={mine ? you : undefined} big={lane.records.length} unit={mine ? "句" : "条"} onClose={onClose}>
        <Records key={`${day.date} ${lane.key}`} rows={lane.records.map((record) => ({ day, record }))} named={lane.key === "rest"} chosen={hit.kind === "record" ? hit.record : undefined} onChoose={onChoose} />
      </Panel>
    )
  }
  if (hit.kind !== "cell") return null
  const { cell } = hit
  const [a, b] = [cell.bin - cell.run, cell.bin - cell.run + cell.length].map((n) => world.timeAt(n))
  const titles = new Map<string, number>()
  for (const w of detail?.windows ?? []) {
    const ms = Math.min(b, w.b) - Math.max(a, w.a)
    if (ms > 0 && w.app.toLowerCase() === cell.app.toLowerCase()) titles.set(w.title, (titles.get(w.title) ?? 0) + ms)
  }
  const all = [...titles].filter(([, ms]) => ms >= 5000).sort((x, y) => y[1] - x[1])
  const rows = all.length === 1 && all[0][0].toLowerCase() === nameOf(cell).toLowerCase() ? [] : all // a single window by the name of its app
  const said = day.records.filter((r) => isProject(r.key) && r.at >= a && r.at < b)
  return (
    <Panel title={nameOf(cell)} color={colors.get(cell.app.toLowerCase()) ?? tone.other} big={`${clock(a)}–${clock(b)}`} note={duration(b - a)} onClose={onClose}>
      <ul className="space-y-2.5">
        {rows.slice(0, 60).map(([title, ms], i) => (
          <li key={title} {...reveal(i + 1)}>
            <p className="flex items-baseline gap-4">
              <span className="line-clamp-2 min-w-0 grow wrap-anywhere">{title}</span>
              <span className="shrink-0 text-xs text-muted">{duration(ms)}</span>
            </p>
            {rows.length > 1 && <i className="mt-1 block h-0.5 bg-line"><i className="block h-full bg-ink" style={{ width: `${Math.min(100, (ms / (b - a)) * 100)}%` }} /></i>}
          </li>
        ))}
      </ul>
      {said.length > 0 && <div className={rows.length ? "mt-5" : ""}><Records key={a} rows={said.map((record) => ({ day, record }))} named after={rows.length} onChoose={onChoose} /></div>}
    </Panel>
  )
}

export const rowsOf = (days: Day[], keep: (r: Rec) => boolean): Row[] => days.flatMap((day) => day.records.filter(keep).map((record) => ({ day, record })))
