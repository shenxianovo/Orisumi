// What a click opens: the records of a lane, the windows of an app, or everything that was found. It has no box of its own.
// The picture fades out behind it, and it hangs on a rail that a line ties to the thing it is about.
import { useEffect, useLayoutEffect, useRef, useState, type ReactNode } from "react"
import { clock, duration } from "../data"
import type { Day } from "../range"
import { trackOf } from "../tracks"
import { isProject } from "../tracks/projects"
import type { Rec } from "../tracks/track"
import { keys } from "../world/keys"
import { nameOf, pressesIn, unnamed, type Detail } from "../world/model"
import { you, day as tone, type Colors } from "../world/paint"
import type { Hit, World } from "../world/world"
import { useFrame } from "./frame"
import { IconButton } from "./icons"
import { Records, reveal, type Row } from "./records"
import { Count } from "./summary"

// Holds what is open, and what was closed for as long as it takes to leave. `tied` when it is about one thing in the picture.
// Another day has to be read first: for as long as it is `waiting`, what was there stays in its place.
export function Side({ world, tied, waiting, onSize, children }: { world: World; tied: boolean; waiting: boolean; onSize: (size: { w: number; h: number }) => void; children: ReactNode }) {
  const last = useRef<ReactNode>(null)
  const [state, setState] = useState<"opening" | "open" | "gone">("gone")
  const open = !!children
  const held = open && waiting && !!last.current
  if (open && !held) last.current = children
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
    <div data-state={!open ? "leaving" : state === "open" ? "open" : "opening"} data-waiting={held || undefined} inert={!open} className="side pointer-events-none absolute inset-0">
      <svg className="absolute inset-0 size-full fill-none">
        <defs><path ref={line} id="tie" pathLength={1} /></defs>
        <use href="#tie" className="tie stroke-ground/60" strokeWidth={5} />
        <path ref={knot} className="fill-ink stroke-ground/60" strokeWidth={3.5} paintOrder="stroke" />
        <use href="#tie" className="tie stroke-ink" strokeWidth={1.5} />
      </svg>
      <aside ref={box} onScrollCapture={place} className="pointer-events-auto absolute top-24 right-8 flex max-h-[calc(100%-14rem)] flex-col pl-5 text-[13px] small:inset-x-4 small:top-auto small:bottom-0 small:max-h-[calc(50%-0.5rem)] small:pt-3 small:pb-4 small:pl-0">
        <i className="rail absolute inset-y-0 left-0 w-0.5 bg-ink small:inset-x-0 small:top-0 small:h-0.5 small:w-auto"><i ref={mark} className="absolute -left-px w-1 bg-you small:hidden" /></i>
        {last.current}
      </aside>
    </div>
  )
}

export function Panel({ title, color, big, unit, note, below, dated, children, onBack, onClose }: { title: ReactNode; color?: string; big?: number | string; unit?: string; note?: ReactNode; below?: ReactNode; dated?: boolean; children: ReactNode; onBack?: () => void; onClose: () => void }) {
  return (
    <section className={`flex min-h-0 flex-col small:w-auto ${dated ? "w-110" : "w-95"}`}>
      <header {...reveal(0, "relative pr-10 pb-4")}>
        <h2 className="flex items-center gap-2 text-[15px] leading-6 font-semibold">
          {onBack && <IconButton icon="back" label="返回" className="-my-1 -mr-1 -ml-2 p-2" onClick={onBack} />}
          {color && <i className="size-2.5 shrink-0 ring-1 ring-edge" style={{ background: color }} />}
          <span className="min-w-0 truncate">{title}</span>
        </h2>
        {big !== undefined && <p className="mt-1 whitespace-nowrap"><Count n={big} unit={unit} />{note && <span className="ml-3 text-xs text-muted">{note}</span>}</p>}
        {below && <p className="mt-1.5 text-xs text-muted">{below}</p>}
        <IconButton icon="close" label="关闭" className="absolute -top-1 -right-2 p-2" onClick={onClose} />
      </header>
      <div className="list -mr-3 min-h-0 overflow-y-auto">{children}</div>
    </section>
  )
}

type Props = {
  world: World; day: Day; detail: Detail | undefined; colors: Colors
  onChoose: (row: Row) => void; onTalk: (record: Rec) => void; onTime: (bin: number) => void
  onWatch: (ms: number, device: string) => void // what a computer showed then
  onClose: () => void
}

// When agents were at work: what they called within ten minutes of each other is one piece of it.
function worksOf(calls: Float32Array) {
  const out: { a: number; b: number; n: number }[] = []
  calls.forEach((n, m) => {
    if (!n) return
    const last = out.at(-1)
    if (last && m - last.b <= 10) { last.b = m + 1; last.n += n } else out.push({ a: m, b: m + 1, n })
  })
  return out
}

export function HitPanel({ hit, world, day, detail, colors, onChoose, onTalk, onTime, onWatch, onClose }: Props & { hit: Hit }) {
  if (hit.kind === "record" || hit.kind === "lane") {
    const { lane } = hit
    const { shape, unit, tally } = trackOf(lane.key)
    const calls = lane.calls.reduce((n, v) => n + v, 0)
    // Agents that others had sent there: nobody said anything, but there is what they did.
    if (!lane.records.length) {
      const works = worksOf(lane.calls), most = Math.max(...works.map((w) => w.n))
      return (
        <Panel title={lane.name} big={calls} unit="次工具调用" onClose={onClose}>
          <ul>
            {works.map((w, i) => (
              <li key={w.a} {...reveal(i + 1)}>
                <button type="button" onClick={() => onTime(Math.floor((w.a + w.b) / 10))} className="mark block w-full px-1.5 py-1 text-left">
                  <span className="flex items-baseline"><time className="grow">{clock(world.timeAt(w.a / 5))}–{clock(world.timeAt(w.b / 5))}</time><span className="wide text-[15px]">{w.n.toLocaleString("en")}</span></span>
                  <i className="mt-1 block h-0.5 bg-line"><i className="block h-full bg-current" style={{ width: `${(w.n / most) * 100}%` }} /></i>
                </button>
              </li>
            ))}
          </ul>
        </Panel>
      )
    }
    return (
      <Panel title={lane.name} color={shape === "cube" ? you : undefined} big={lane.records.length} unit={unit} note={calls > 0 ? `工具调用 ${calls.toLocaleString("en")} 次` : tally?.(lane.records)} onClose={onClose}>
        <Records key={`${day.date} ${lane.key}`} rows={lane.records.map((record) => ({ day, record }))} named={!isProject(lane.key) && shape === "cube"} chosen={hit.kind === "record" ? hit.record : undefined} onChoose={onChoose} onTalk={onTalk} />
      </Panel>
    )
  }
  if (hit.kind !== "cell") return null
  const { cell } = hit
  const [a, b] = [cell.bin - cell.run, cell.bin - cell.run + cell.length].map((n) => world.timeAt(n))
  const titles = new Map<string, { ms: number; most: number; at: number; device: string }>() // and when it was longest in use
  // A window stays in front while nobody is there, and its screen is dark then.
  const there = new Map(detail?.all.filter((c) => c.phone === cell.phone).map((c) => [c.device, cell.kind === "unsure" ? c.unknown : c.active]))
  for (const w of detail?.fronts ?? []) if (w.app.toLowerCase() === cell.app.toLowerCase()) for (const [from, to] of there.get(w.device) ?? []) {
    const [x, y] = [Math.max(a, w.a, from), Math.min(b, w.b, to)], ms = y - x, title = w.title || nameOf(cell)
    if (ms <= 0) continue
    const was = titles.get(title)
    titles.set(title, { ...(was && was.most >= ms ? was : { most: ms, at: (x + y) / 2, device: w.device }), ms: (was?.ms ?? 0) + ms })
  }
  const all = [...titles].filter(([, t]) => t.ms >= 5000).sort((x, y) => y[1].ms - x[1].ms)
  const rows = all.length === 1 && all[0][0] === nameOf(cell) ? [] : all // a single window that has nothing to say
  // What was said meanwhile, and what went on in the app itself.
  const said = day.records.filter((r) => (isProject(r.key) && r.at >= a || trackOf(r.key).app?.name.test(cell.app) && (r.end ?? r.at) > a) && r.at < b)
  const pressed = cell.phone ? [] : detail?.presses.filter((p) => p.ms >= a && p.ms < b && p.app.toLowerCase() === (cell.app || unnamed).toLowerCase()) ?? []
  const [clicks, typed] = [true, false].map((click) => pressed.filter((p) => p.click === click).length)
  return (
    <Panel title={nameOf(cell)} color={colors.get(cell.app.toLowerCase()) ?? tone.other} big={`${clock(a)}–${clock(b)}`} note={duration(b - a)} onClose={onClose}
      below={[cell.phone && "手机", typed && `键盘 ${typed.toLocaleString("en")} 次`, clicks && `鼠标 ${clicks.toLocaleString("en")} 次`].filter(Boolean).join("　")}>
      <ul className="-ml-1.5 space-y-0.5">
        {rows.slice(0, 60).map(([title, { ms, at, device }], i) => (
          <li key={title} {...reveal(i + 1)}>
            <button type="button" onClick={() => onWatch(at, device)} className="mark block w-full px-1.5 py-1 text-left">
              <span className="flex items-baseline gap-4">
                <span className="line-clamp-2 min-w-0 grow wrap-anywhere">{title}</span>
                <span className="shrink-0 text-xs text-muted">{duration(ms)}</span>
              </span>
              {rows.length > 1 && <i className="mt-1 block h-0.5 bg-line"><i className="block h-full bg-current" style={{ width: `${Math.min(100, (ms / (b - a)) * 100)}%` }} /></i>}
            </button>
          </li>
        ))}
      </ul>
      {said.length > 0 && <div className={rows.length ? "mt-5" : ""}><Records key={a} rows={said.map((record) => ({ day, record }))} named after={rows.length} onChoose={onChoose} /></div>}
    </Panel>
  )
}

// What went into each app through the keyboard, or the mouse. One of them can be shown alone.
export function Pressed({ click, pinned, detail, colors, chosen, onTurn, onChoose, onClose }: { click: boolean; pinned?: number; detail: Detail; colors: Colors; chosen?: string; onTurn: (click: boolean) => void; onChoose: (app: string | undefined) => void; onClose: () => void }) {
  const apps = pressesIn(detail.presses.filter((p) => p.click === click && (pinned === undefined || p.key === pinned)))
  const all = apps.reduce((n, a) => n + a.n, 0)
  const title = (
    <>
      {[false, true].map((c) => <button key={String(c)} type="button" aria-pressed={c === click} onClick={() => onTurn(c)} className={`mark -my-1 mr-1.5 border-b-3 py-0.5 ${c === click ? "border-you" : "border-transparent font-normal text-muted"}`}>{c ? "鼠标" : "键盘"}</button>)}
      {pinned !== undefined && <button type="button" title="看所有键" onClick={() => onTurn(click)} className="mark -my-1 bg-ink px-2 py-0.5 text-[13px] text-ground">{keys[pinned].name}<span aria-hidden className="ml-2">×</span></button>}
    </>
  )
  return (
    <Panel title={title} big={chosen ? apps.find((a) => a.app.toLowerCase() === chosen.toLowerCase())?.n ?? 0 : all} unit="次" note={chosen && `共 ${all.toLocaleString("en")}`} onClose={onClose}>
      <ul>
        {apps.map(({ app, n }, i) => {
          const on = chosen?.toLowerCase() === app.toLowerCase()
          return (
            <li key={app} {...reveal(i + 1)}>
              <button type="button" aria-pressed={on} onClick={() => onChoose(on ? undefined : app)} className={`mark block w-full px-1.5 py-1 text-left ${chosen && !on ? "opacity-45" : ""}`}>
                <span className="flex items-center gap-2">
                  <i className="size-2.5 shrink-0 ring-1 ring-edge" style={{ background: colors.get(app.toLowerCase()) ?? tone.other }} />
                  <span className="min-w-0 grow truncate">{app}</span>
                  <span className="wide shrink-0 text-[15px]">{n.toLocaleString("en")}</span>
                </span>
                <i className="mt-1 block h-0.5 bg-line"><i className="block h-full bg-current" style={{ width: `${(n / all) * 100}%` }} /></i>
              </button>
            </li>
          )
        })}
      </ul>
    </Panel>
  )
}

export const rowsOf = (days: Day[], keep: (r: Rec) => boolean): Row[] => days.flatMap((day) => day.records.filter(keep).map((record) => ({ day, record })))
