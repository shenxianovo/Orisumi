// The day in one line: how much was typed and clicked each minute, over the app in front. It plays, and it is a way to any hour.
import { useMemo, useRef, useState, type PointerEvent } from "react"
import { clock } from "../data"
import { bins, runs, type Day } from "../range"
import { sound } from "../sound"
import { isProject } from "../tracks/projects"
import type { Rec } from "../tracks/track"
import type { Detail } from "../world/model"
import { day as tone, dotted, type Colors } from "../world/paint"
import type { World } from "../world/world"
import { useFrame } from "./frame"
import { IconButton } from "./icons"

const Switch = ({ on, children, onClick }: { on: boolean; children: string; onClick: () => void }) => <button type="button" aria-pressed={on} onClick={onClick} className={`mark px-2.5 text-[13px] font-semibold small:px-1.5 ${on ? "bg-you text-[#23262b]" : ""}`}>{children}</button>

const tall = 44
// An app was in front, but nothing tells whether anyone was there.
const dots = dotted("var(--muted)", 6)

// What every five minutes of a day are painted in.
export function paintsIn(day: Day, colors: Colors) {
  const of = (app: string | undefined) => colors.get(app?.toLowerCase() ?? "") ?? tone.other
  return day.states.map((s, i) => (s === "sleep" ? tone.rem : s === "vr" ? of("vrchat") : day.share[i] > 0.04 ? of(day.fronts[i]) : s === "unsure" ? dots : ""))
}
const calledIn = (day: Day, i: number) => ({ sleep: "睡眠", vr: "VRChat" } as Record<string, string>)[day.states[i]] ?? (day.share[i] > 0.04 || day.states[i] === "unsure" ? day.fronts[i] : undefined)

export function Strip({ world, day, detail, colors }: { world: World; day: Day | undefined; detail: Detail | undefined; colors: Colors }) {
  const rail = useRef<HTMLDivElement>(null)
  const head = useRef<HTMLDivElement>(null)
  const sign = useRef<HTMLSpanElement>(null)
  const [over, setOver] = useState<number>()
  const [playing, setPlaying] = useState(false)
  const [seated, setSeated] = useState(false)
  const [real, setReal] = useState<boolean>() // unless there is nothing to play
  const [now, setNow] = useState(0) // how far the day has got, in minutes

  // Keys above the line, clicks below it.
  const wave = useMemo(() => [detail?.keys, detail?.clicks].flatMap((list, below) => [...(list ?? [])].map((n, m) => {
    const h = Math.min(tall / 2 - 3, Math.sqrt(n) * 1.7)
    return n ? `M${m + 0.5} ${tall / 2}v${below ? h : -h}` : ""
  })).join(""), [detail])
  const band = useMemo(() => runs(day ? paintsIn(day, colors) : []).filter((r) => r.value), [day, colors])

  useFrame(world, () => {
    setPlaying(world.playing)
    setSeated(world.seated)
    setReal(world.seated && world.at !== undefined ? world.real : undefined)
    setNow(Math.round(world.now * 5))
    const at = world.at ?? over ?? (world.seated ? world.here : undefined)
    head.current!.style.opacity = at === undefined ? "0" : "1"
    if (at === undefined) return
    head.current!.style.left = `${(Math.max(0, at) / bins) * 100}%`
    // Pointed at, it also says what the paint below it stands for. While the day plays that would only flicker.
    const app = over !== undefined && !world.playing && day ? calledIn(day, Math.floor(at)) : undefined
    sign.current!.textContent = clock(world.timeAt(world.seated && (world.living || !world.playing) ? at : Math.floor(at))) + (app ? `　${app}` : "")
  })

  const binOf = (e: PointerEvent) => {
    const { left, width } = rail.current!.getBoundingClientRect()
    return Math.min(world.now, Math.max(0, ((e.clientX - left) / width) * bins))
  }
  const point = (bin: number | undefined) => { setOver(bin); world.hover(bin === undefined ? undefined : { kind: "bin", bin: Math.floor(bin) }) }
  const reach = (bin: number) => (world.at === undefined && !world.seated ? world.look({ kind: "bin", bin }) : world.seek(bin))

  return (
    <div className="absolute inset-x-8 bottom-6 flex items-start gap-5 small:inset-x-4 small:bottom-3 small:gap-3">
      <IconButton icon={playing ? "pause" : "play"} label={playing ? "暂停" : "回放这一天"} className="mt-1 grid size-9 shrink-0 place-items-center bg-ink text-ground" onClick={() => world.togglePlayback()} />
      <div className="-ml-4 mt-1 flex h-9 shrink-0 gap-1 small:-ml-2">
        <Switch on={seated} onClick={() => world.sit()}>控制室</Switch>
        {real !== undefined && <Switch on={real} onClick={() => { sound("tick"); world.live() }}>原速</Switch>}
      </div>
      <div ref={rail} className="relative grow cursor-pointer touch-none pb-5" onPointerLeave={() => point(undefined)}
        onPointerDown={(e) => { e.currentTarget.setPointerCapture(e.pointerId); sound("tick"); reach(binOf(e)) }}
        onPointerMove={(e) => { point(binOf(e)); if (e.buttons) reach(binOf(e)) }}>
        <svg viewBox={`0 0 ${bins * 5} ${tall}`} preserveAspectRatio="none" className="block h-11 w-full">
          <path d={`M0 ${tall / 2}H${now}`} className="stroke-ink" strokeWidth={1} vectorEffect="non-scaling-stroke" />
          <path d={`M${now} ${tall / 2}H${bins * 5}`} className="stroke-muted" strokeWidth={1} strokeDasharray="1 5" vectorEffect="non-scaling-stroke" />
          <path d={wave} className="stroke-ink" strokeWidth={1} vectorEffect="non-scaling-stroke" />
        </svg>
        {!!detail?.presses.length && ["M1 2h12v7H1zM3 4.5h1M5.5 4.5h1M8 4.5h1M10.5 4.5h.5M4 7h6", "M4 2.5a3 3 0 0 1 6 0v5a3 3 0 0 1-6 0zM7 0v3"].map((d, i) => (
          <svg key={i} viewBox="0 0 14 11" className={`absolute -left-0.5 h-3 w-4 fill-ground stroke-ink ${i ? "top-[26px]" : "top-[7px]"}`} strokeWidth={1}><path d={d} /></svg>
        ))}
        <div className="relative h-1.5">
          {band.map((r) => <i key={r.a} className="absolute inset-y-0" style={{ left: `${(r.a / bins) * 100}%`, width: `${((r.b - r.a) / bins) * 100}%`, background: r.value }} />)}
        </div>
        {Array.from({ length: 8 }, (_, i) => <span key={i} className="wide absolute bottom-0 text-[11px] text-muted" style={{ left: `${(i / 8) * 100}%` }}>{String((i * 3 + 6) % 24).padStart(2, "0")}</span>)}
        <div ref={head} className="pointer-events-none absolute -top-1 bottom-4 w-0.5 -translate-x-1/2 bg-you opacity-0">
          <span ref={sign} className="wide absolute bottom-full left-1/2 -translate-x-1/2 bg-ink px-1.5 text-[12px] leading-5 whitespace-nowrap text-ground" />
        </div>
      </div>
    </div>
  )
}

// What was being said, while the day plays.
export function Caption({ world, detail, high, onOpen }: { world: World; detail: Detail | undefined; high: boolean; onOpen: (record: Rec) => void }) {
  const [now, setNow] = useState<Rec>()
  const [phone, setPhone] = useState<Rec>() // what one looks at on the phone
  const said = useMemo(() => (detail?.lanes ?? []).flatMap((l) => l.records.filter((r) => isProject(r.key))).sort((a, b) => a.at - b.at), [detail])
  useFrame(world, () => {
    const at = world.at === undefined ? 0 : world.timeAt(world.at)
    // It stays for as long as it takes to read, unless something else is said.
    setNow(at ? said.findLast((r) => r.at <= at && r.at > at - 25 * 60_000) : undefined)
    setPhone(world.phone)
  })
  const look = `absolute ${high ? "top-24 small:top-28" : "bottom-32"} left-1/2 w-max max-w-[min(42rem,calc(100%-2rem))] -translate-x-1/2 bg-ink px-3 py-1.5 text-center text-[15px] leading-6 text-ground hover:ring-2 hover:ring-you focus-visible:ring-2 focus-visible:ring-you focus-visible:outline-none`
  const words = (r: Rec) => <span className="line-clamp-2 text-balance"><i className="mr-1.5 inline-block size-2.5 bg-you" /><b className="mr-3 font-semibold">{r.label}</b>{r.text}</span>
  if (phone?.url) return <a href={phone.url} target="_blank" rel="noreferrer" className={look}>{words(phone)}</a>
  return now && <button type="button" onClick={() => onOpen(now)} className={`${look} cursor-pointer`}>{words(now)}</button>
}
