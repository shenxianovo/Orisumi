// Where one was, on real land: one day of it, or the thirty days or the month around that day.
import { Link, useNavigate, useSearch } from "@tanstack/react-router"
import { useCallback, useEffect, useLayoutEffect, useMemo, useReducer, useRef, useState } from "react"
import { addDays, clock, dayOf, duration, monthDay, thisDay } from "../data"
import { turn, useDays } from "../days"
import { IconButton } from "../hud/icons"
import { Nav, views } from "../hud/nav"
import { Panel } from "../hud/panel"
import { useWidths } from "../hud/room"
import { reveal } from "../hud/records"
import { Amount, Count, Figure, Title, Today } from "../hud/summary"
import { isNight, light } from "../light"
import { placeOf, type Place as Url } from "../place"
import { runs, type Day } from "../range"
import { sound } from "../sound"
import { day as tone, dotted, you, type Colors } from "../world/paint"
import { Atlas, type Edge, type Tag } from "./atlas"
import { en, ground, km, metres, sourceOf, useMaps, usePlaces, useRename, type LatLon, type Pile, type Source, type Sum } from "./data"

const spoken = (area: string) => area.replace(/(?<=..)(市|地区)$/, "") // as one says it

function useAtlas() {
  const canvas = useRef<HTMLCanvasElement>(null), [atlas, setAtlas] = useState<Atlas>(), [error, setError] = useState<Error>(), [torn, setTorn] = useState<Error>() // the picture, and a sheet of the land
  useLayoutEffect(() => {
    let made: Atlas
    try { made = new Atlas(canvas.current!) } catch (e) { return setError(e as Error) }
    made.hour = light.hour ?? new Date().getHours()
    made.calm = matchMedia("(prefers-reduced-motion: reduce)").matches
    made.onError = setTorn
    const watch = new ResizeObserver(([e]) => made.resize(e.contentRect.width, e.contentRect.height, Math.min(2, devicePixelRatio)))
    watch.observe(canvas.current!)
    let gone = false
    made.open().then(() => { if (!gone) setAtlas(made) }, (e: Error) => { if (!gone) setError(e) })
    return () => { gone = true; watch.disconnect(); made.dispose() }
  }, [])
  return { canvas, atlas, error, torn }
}
// Runs with every picture that is drawn.
function useFrames(atlas: Atlas | undefined, run: (atlas: Atlas) => void) {
  const latest = useRef(run)
  latest.current = run
  useLayoutEffect(() => {
    if (!atlas) return
    const f = () => latest.current(atlas)
    atlas.frames.add(f); f()
    return () => void atlas.frames.delete(f)
  }, [atlas])
}
const useRedraw = (atlas: Atlas) => { const [, again] = useReducer((n: number) => n + 1, 0); useFrames(atlas, again) }

export function Map({ audible, onSound }: { audible: boolean; onSound: () => void }) {
  const { day: asked, span } = useSearch({ from: "/" }), navigate = useNavigate()
  const go = useCallback((to: Partial<Url>) => void navigate({ to: "/", search: (now: Record<string, unknown>) => placeOf({ ...now, ...to }) }), [navigate])
  const date = asked ?? thisDay(), daily = span === "day", today = thisDay()
  const { canvas, atlas, error, torn } = useAtlas()
  const { days, day, colors, recent, loading, error: failed } = useDays(date, false)
  const [from, to] = recent ? [addDays(today, -29), today] : [`${date.slice(0, 7)}-01`, addDays(`${addDays(`${date.slice(0, 7)}-01`, 32).slice(0, 7)}-01`, -1)]
  const places = usePlaces(from, to), maps = useMaps(), rename = useRename()
  const [open, setOpen] = useState<number[]>(), [moved, setMoved] = useState(false), [dark, setDark] = useState(() => isNight(light.hour ?? new Date().getHours()))
  const [land, setLand] = useState<Atlas["sheets"][number]["raw"]>() // the widest sheet, which knows the cities
  useFrames(atlas, (a) => { setMoved(a.own || a.at !== undefined); setDark(a.dark); setLand(a.sheets[0]?.raw) })

  useEffect(() => { if (atlas && maps.data) atlas.have(maps.data.sheets) }, [atlas, maps.data])
  const area = useCallback((p: LatLon) => {
    const q = en(p)
    let best = "", near = Infinity
    // A large city reaches further than a district of it, or a small town beside it.
    for (const [name, e, n, rank] of land?.names ?? []) { const d = Math.hypot(land!.e + e - q.e, land!.n + n - q.n), k = d * 0.75 ** rank; if (d < 60_000 && k < near) [near, best] = [k, name] }
    return spoken(best)
  }, [land])
  const ready = !places.isPlaceholderData && (daily ? !!day : !loading)
  const made = useMemo(() => {
    const of = daily ? (day ? [day] : []) : days
    if (!ready || !places.data || !of.length) return
    const source = sourceOf(daily ? date : `${from} ${to}`, of, places.data, area, daily)
    return { source, of }
  }, [ready, places.data, days, day, daily, date, from, to, area])
  const src = made?.source
  useEffect(() => { if (atlas && made) atlas.show(made.source, colors) }, [atlas, made, colors])

  const there = useMemo(() => src?.sums.filter((p) => open?.includes(p.id)) ?? [], [src, open])
  useEffect(() => { if (src && open && !there.length) setOpen(undefined) }, [src, open, there])
  const { small } = useWidths(), numbers = useRef<HTMLElement>(null), [head, setHead] = useState(150)
  useEffect(() => {
    const watch = new ResizeObserver(() => setHead(numbers.current!.getBoundingClientRect().bottom))
    watch.observe(numbers.current!)
    return () => watch.disconnect()
  }, [])
  const covered = there.length > 0
  useEffect(() => {
    const [w, h] = [innerWidth, innerHeight], room = (x0: number, y0: number, x1: number, y1: number, soft: number) => ({ at: [x0, y0, x1, y1] as [number, number, number, number], soft })
    atlas?.clear(small ? { left: 10, right: 10, top: head + 10, bottom: covered ? h * 0.5 : 130, rooms: [room(0, 0, w, head - 20, 60), covered ? room(0, h * 0.5 + 24, w, h + 120, 60) : room(0, h - (daily ? 120 : 64), w, h + 120, 40)] }
      : { left: 250, right: covered ? 400 : 40, top: 60, bottom: 90, rooms: [room(0, 0, 232, h - 90, 120), room(0, 0, w, 30, 70), room(w - 400, h - 90, w, h + 120, 60), ...(daily ? [room(0, h - 70, Math.min(w * 0.52, 760) + 30, h + 120, 50)] : []), ...(covered ? [room(w - 400, 0, w + 400, 560, 140)] : [])] })
  }, [atlas, small, covered, head, daily])

  const pick = (ids: number[] | undefined) => { if (ids || open) sound(ids ? "pick" : "release"); setOpen(ids); atlas?.focus(ids) }
  const whole = () => { sound("release"); setOpen(undefined); atlas?.whole() }
  useEffect(() => { if (atlas) atlas.onPick = (p) => pick(p?.ids) })
  useEffect(() => { document.documentElement.toggleAttribute("data-dark", dark); return () => document.documentElement.removeAttribute("data-dark") }, [dark])
  const relight = () => { if (!atlas) return; sound(dark ? "day" : "night"); atlas.hour = light.hour = dark ? 13 : 22; atlas.wake() }

  const step = (by: 1 | -1) => (daily ? (date === today && by > 0 ? undefined : addDays(date, by)) : turn(date, by))
  const move = (by: 1 | -1) => { const to = step(by); return to ? () => { sound("pick"); go({ day: to }) } : undefined }
  useEffect(() => {
    const key = (e: KeyboardEvent) => {
      if (e.metaKey || e.ctrlKey || e.altKey || e.target instanceof HTMLInputElement) return
      if (e.key === "Escape") { if (covered) { sound("release"); setOpen(undefined); atlas?.leave() } else whole() }
      else if (e.key === "ArrowLeft") move(-1)?.()
      else if (e.key === "ArrowRight") move(1)?.()
      else if (e.key === " " && daily && !(e.target instanceof HTMLButtonElement)) { e.preventDefault(); atlas?.play() }
      else if (views[Number(e.key) - 1]) go({ view: views[Number(e.key) - 1][0] })
    }
    addEventListener("keydown", key)
    return () => removeEventListener("keydown", key)
  })

  const centre = src?.sums[0], farthest = centre && src.sums.reduce((a, b) => (metres(centre, b) > metres(centre, a) ? b : a)), distance = farthest ? metres(centre!, farthest) : 0
  const areas = src && [...globalThis.Map.groupBy(src.sums, (p) => p.area)]
  const wrong = error ?? failed ?? places.error ?? maps.error ?? torn, fetching = maps.data?.progress
  const month = recent ? "30 天" : `${Number(date.slice(5, 7))} 月`

  return (
    <div className="fixed inset-0 overflow-hidden select-none">
      <canvas ref={canvas} className="absolute inset-0 size-full touch-none outline-none" aria-label="去过的地方" />
      {atlas && <Words atlas={atlas} over={open} onPick={(p) => pick(p.ids)} />}

      <section ref={numbers} className={`pointer-events-none absolute top-0 left-0 max-h-[calc(100%-6rem)] w-96 space-y-6 overflow-x-hidden overflow-y-auto pt-8 pb-4 pl-8 [scrollbar-width:none] *:pointer-events-auto *:w-fit small:top-11 small:w-full small:space-y-3 small:px-4 small:pt-3 small:pb-0`}>
        {daily ? <Title big={monthDay(date)} up={month} onUp={() => go({ span: undefined })} onBack={move(-1)} onNext={move(1)}><Today date={date} onToday={() => go({ day: undefined })} /></Title>
          : <Title big={month} onBack={move(-1)} onNext={move(1)}>{recent ? `${monthDay(from)}–${monthDay(to)}` : date.slice(0, 4)}</Title>}
        {made && (
          <div key={src?.key ?? "none"} className="entering space-y-6 small:space-y-3">
            {!src ? <p className="text-muted">没有记录</p> : (
              <>
                <div className="grid grid-cols-[auto_auto] justify-start gap-x-8 gap-y-4 small:grid-cols-4 small:gap-x-3">
                  {src.sums.length > 0 && <Figure label="去过"><Count n={src.sums.length} unit="处" /></Figure>}
                  {distance > 200 && <Figure label="最远" onClick={() => pick([farthest!.id])}><Count n={km(distance).split(" ")[0]} unit={km(distance).split(" ")[1]} /></Figure>}
                  {src.away >= 60_000 && <Figure label="路上"><Amount ms={src.away} /></Figure>}
                  {src.unknown > 600_000 && <Figure label="没有定位"><Amount ms={src.unknown} /></Figure>}
                </div>
                <ul className="w-56 text-[13px] small:hidden">
                  {areas!.map(([area, list]) => (
                    <li key={area} className="mb-2">
                      {areas!.length > 1 && area && <button type="button" onClick={() => pick(list.map((p) => p.id))} className="mark -mx-1.5 w-[calc(100%+0.75rem)] px-1.5 text-left text-xs text-muted">{area} ›</button>}
                      {list.map((p) => (
                        <button key={p.id} type="button" aria-pressed={open?.includes(p.id) ?? false} onClick={() => pick(open?.length === 1 && open[0] === p.id ? undefined : [p.id])} className={`mark -mx-1.5 flex w-[calc(100%+0.75rem)] items-baseline gap-2 px-1.5 py-0.5 text-left ${covered && !open!.includes(p.id) ? "opacity-45" : ""}`}>
                          <span className="min-w-0 grow truncate">{p.name}</span><Amount ms={p.ms} small />
                        </button>
                      ))}
                    </li>
                  ))}
                </ul>
              </>
            )}
          </div>
        )}
      </section>

      <Nav on="map" onView={(view) => go({ view })} raw={(look) => <Link to="/raw" search={{ view: "fields", where: [], day: daily ? asked : undefined }} className={look}>原始数据</Link>}>
        {(moved || covered) && <button type="button" onClick={whole} className="mark mr-1 px-2.5 py-1.5 font-semibold small:fixed small:top-15 small:right-2 small:mr-0 small:px-2">看全部</button>}
        <IconButton icon={audible ? "sound" : "mute"} label={audible ? "关闭音效" : "开启音效"} className="p-2 small:p-1.5" onClick={onSound} />
        <IconButton icon={dark ? "sun" : "moon"} label={dark ? "换成白天" : "换成夜里"} className="mr-3 p-2 small:mr-0 small:p-1.5" onClick={relight} />
      </Nav>

      {covered && src && (
        <div data-state="opening" className="side pointer-events-none absolute inset-0 z-10">
          <aside className="pointer-events-auto absolute top-24 right-8 flex max-h-[calc(100%-14rem)] flex-col pl-5 text-[13px] leading-[21px] small:inset-x-4 small:top-auto small:bottom-0 small:max-h-[calc(50%-0.5rem)] small:pt-3 small:pb-4 small:pl-0">
            <i className="rail absolute inset-y-0 left-0 w-0.5 bg-ink small:inset-x-0 small:top-0 small:h-0.5 small:w-auto" />
            <There key={there.map((p) => p.id).join()} src={src} there={there} colors={colors} writable={places.data!.writable} onClose={() => pick(undefined)} onPick={(p) => pick([p.id])}
              onRename={(p, text) => rename(p, text)}
              onVisit={(a) => { sound("pick"); if (daily) atlas?.seek(Math.max(0, src.cells.findIndex((c) => c.at >= a))); else go({ span: "day", day: dayOf(a) }) }} />
          </aside>
        </div>
      )}

      {atlas && src && daily && day && !(small && covered) && <Line atlas={atlas} src={src} day={day} />}
      {atlas && land && !(small && covered) && <Ruler atlas={atlas} high={daily} go={(i) => { sound("pick"); setOpen(undefined); atlas.picked = undefined; atlas.scale(i) }} />}
      {!(small && covered) && (
        <div className="absolute right-6 bottom-6 z-10 flex border border-line bg-glass text-[13px] small:inset-x-3 small:bottom-2 small:text-xs">
          {[["day", "单日"], [undefined, month]].map(([s, name]) => <button key={name} type="button" aria-pressed={span === s} onClick={() => { sound("pick"); go({ span: s as Url["span"] }) }} className={`grow cursor-pointer border-b-2 px-4 py-1.5 whitespace-nowrap ${span === s ? "border-ink font-semibold" : "border-transparent text-muted"}`}>{name}</button>)}
        </div>
      )}
      {wrong ? <p className="absolute bottom-28 left-8 z-20 max-w-md bg-red-600 px-3 py-2 text-[13px] text-white">{error ? "三维画面打不开" : "读取失败"}：{wrong.message}</p>
        : maps.data?.error ? <p className="absolute bottom-28 left-8 z-20 max-w-md bg-red-600 px-3 py-2 text-[13px] text-white">{maps.data.error}</p>
        : <p className="absolute top-3 left-8 text-xs text-muted small:top-12 small:right-4 small:left-auto">{loading || places.isFetching && !ready ? "读取中…" : fetching != null ? `下载地图 ${Math.round(fetching * 100)}%` : ""}</p>}
    </div>
  )
}

// One place, or those that stand too close together to be told apart from here.
const nightsIn = ({ a, b }: { a: number; b: number }) => Math.round((new Date(b).setHours(0, 0, 0, 0) - new Date(a).setHours(0, 0, 0, 0)) / 86_400_000)
function There({ src, there, colors, writable, onClose, onPick, onRename, onVisit }: { src: Source; there: Sum[]; colors: Colors; writable: boolean; onClose: () => void; onPick: (p: Sum) => void; onRename: (p: Sum, text: string) => Promise<void>; onVisit: (at: number) => void }) {
  const one = there.length === 1 ? there[0] : undefined, ids = new Set(there.map((p) => p.id)), ms = there.reduce((n, p) => n + p.ms, 0), [big, unit] = ms < 3_600_000 ? [Math.floor(ms / 60_000), "分"] : [(ms / 3_600_000).toFixed(1), "小时"]
  const apps = new globalThis.Map<string, number>()
  for (const p of there) for (const [app, v] of p.used) apps.set(app, (apps.get(app) ?? 0) + v)
  const rest = ([["睡眠", tone.plain, "asleep"], ["没用设备", tone.plate, "idle"]] as const).map(([name, paint, of]) => ({ name, paint, ms: there.reduce((n, p) => n + p[of], 0) })).filter((v) => v.ms >= 60_000)
  const most = [...apps].filter(([, v]) => v >= 60_000).sort((a, b) => b[1] - a[1]).slice(0, 6), own = src.stays.filter((s) => ids.has(s.place))
  // Of a day only what belongs to it, in the order of the day. Of a longer time the latest first.
  const stays = src.daily ? own.map((s) => ({ ...s, a: Math.max(s.a, src.from), b: Math.min(s.b, src.to) })) : own.toReversed()
  const titles = [...new Set(there.map((p) => p.area))].filter(Boolean)
  return (
    <Panel title={one ? writable ? <Called place={one} onRename={(text) => onRename(one, text)} /> : one.name : titles.length === 1 && src.sums.every((p) => p.area !== titles[0] || ids.has(p.id)) ? titles[0] : `${there[0].name}一带`} big={big} unit={unit} note={one ? `${stays.length} 次` : `${there.length} 处`} onClose={onClose}>
      {!one && <ul className="mb-5 -ml-1.5">{there.map((p, i) => <li key={p.id} {...reveal(i + 1)}><button type="button" onClick={() => onPick(p)} className="mark flex w-full items-baseline gap-2 px-1.5 py-0.5 text-left"><span className="min-w-0 grow truncate">{p.name}</span><Amount ms={p.ms} small /></button></li>)}</ul>}
      <ul className="mb-5">{[...most.map(([name, ms]) => ({ name, ms, paint: colors.get(name.toLowerCase()) ?? tone.other })), ...rest].map(({ name, ms, paint }, i) => <li key={name} {...reveal(i + 1, "flex items-center gap-2 py-0.5 pr-1.5")}><i className="size-2.5 shrink-0 ring-1 ring-edge" style={{ background: paint }} /><span className="min-w-0 grow truncate">{name}</span><Amount ms={ms} small /></li>)}</ul>
      <h3 {...reveal(8, "mb-1 text-xs text-muted")}>停留</h3>
      <ul className="-ml-1.5">{stays.slice(0, 200).map((s, i) => <li key={s.a} {...reveal(i + 9)}><button type="button" onClick={() => onVisit(s.a)} className="mark flex w-full gap-2 px-1.5 py-0.5 text-left">{!src.daily && <span className="wide w-11">{monthDay(dayOf(s.a))}</span>}<span className="grow">{clock(s.a)}–{!src.daily && nightsIn(s) > 0 && `${nightsIn(s) > 1 ? monthDay(dayOf(s.b)) : "次日"} `}{clock(s.b)}</span><span className="text-muted">{duration(s.b - s.a)}</span></button></li>)}</ul>
    </Panel>
  )
}

// A name is written over where it stands. Left empty, the place goes by its network again.
function Called({ place, onRename }: { place: Sum; onRename: (text: string) => Promise<void> }) {
  const [text, setText] = useState<string>(), [wrong, setWrong] = useState(""), left = useRef(false)
  const save = async () => {
    if (left.current) return
    left.current = true
    const name = text!.trim()
    if (name !== (place.given ? place.name : "") && name !== place.name) try { await onRename(name) } catch (e) { left.current = false; return setWrong((e as Error).message) }
    setText(undefined)
  }
  if (text === undefined) return <button type="button" title="改名" onClick={() => { left.current = false; setWrong(""); setText(place.given ? place.name : "") }} className="mark -mx-1.5 flex max-w-76 items-center gap-2 px-1.5"><span className="truncate">{place.name}</span><svg viewBox="0 0 16 16" className="size-3.5 shrink-0 fill-current opacity-60" aria-hidden><path d="M11.2 1.6 14.4 4.8 5.2 14H2v-3.2zM11.2 3.9 3.6 11.5v.9h.9l7.6-7.6z" /></svg></button>
  return (
    <>
      <input autoFocus value={text} maxLength={40} placeholder={place.given ? "" : place.name} aria-label="地点名字" onChange={(e) => setText(e.target.value)} onBlur={save}
        onKeyDown={(e) => { if (e.key === "Enter") e.currentTarget.blur(); else if (e.key === "Escape") { e.preventDefault(); left.current = true; setText(undefined) } }}
        className="w-52 border-b-2 border-ink bg-transparent py-0 outline-none placeholder:text-muted" />
      {wrong && <span className="ml-2 text-xs font-normal text-lost">{wrong}</span>}
    </>
  )
}

// The day from left to right: where one was, and when. What nothing tells is dots, what was spent on the way is a line.
function Line({ atlas, src, day }: { atlas: Atlas; src: Source; day: Day }) {
  const line = useRef<HTMLDivElement>(null), [index, setIndex] = useState(src.cells.length - 1), [playing, setPlaying] = useState(false)
  useFrames(atlas, (a) => { setIndex(Math.floor(a.at ?? Infinity)); setPlaying(a.playing) })
  const parts = useMemo(() => {
    const at: (number | undefined)[] = Array(288).fill(undefined)
    for (const c of src.cells) if (c.known) at[c.bin] = c.place ?? -1
    return runs(at)
  }, [src])
  const names = useMemo(() => new globalThis.Map(src.sums.map((p) => [p.id, p.name])), [src])
  const head = src.cells[Math.min(src.cells.length - 1, index)], { small } = useWidths()
  const go = (x: number) => { const r = line.current!.getBoundingClientRect(), bin = ((x - r.x) / r.width) * 288, i = src.cells.findIndex((c) => c.bin >= bin); atlas.seek(i < 0 ? src.cells.length - 1 : i) }
  return (
    <div className="absolute bottom-6 left-8 z-10 flex w-[min(52vw,760px)] items-center gap-3 small:inset-x-3 small:bottom-12 small:w-auto">
      <IconButton icon={playing ? "pause" : "play"} label={playing ? "暂停" : "回放这一天"} className="mb-4 grid size-9 shrink-0 place-items-center bg-ink text-ground" onClick={() => atlas.play()} />
      <div className="min-w-0 grow">
        <div ref={line} className="relative h-7 cursor-pointer touch-none" onPointerDown={(e) => { e.currentTarget.setPointerCapture(e.pointerId); go(e.clientX) }} onPointerMove={(e) => { if (e.buttons) go(e.clientX) }}>
          {parts.map(({ value, a, b }) => (
            <span key={a} className="absolute inset-y-0 truncate px-1 text-[11px] leading-7" style={{ left: `${a / 2.88}%`, width: `calc(${(b - a) / 2.88}% - 1px)`, background: value === undefined ? (a < day.last ? dotted("var(--muted)", 5) : undefined) : value < 0 ? "linear-gradient(var(--muted), var(--muted)) center / calc(100% - 6px) 2px no-repeat" : "var(--well)" }}>
              {value !== undefined && value >= 0 && b - a > (small ? 36 : 14) ? names.get(value) : ""}
            </span>
          ))}
          <i className="pointer-events-none absolute -inset-y-1 w-[3px]" style={{ left: `${((head?.bin ?? 0) + 1) / 2.88}%`, background: you }} />
        </div>
        <div className="relative h-4 text-[11px] text-muted">{[6, 9, 12, 15, 18, 21, 24, 27].map((h) => <span key={h} className="absolute" style={{ left: `${((h - 6) / 24) * 100}%` }}>{String(h % 24).padStart(2, "0")}</span>)}</div>
      </div>
      <span className="w-22 self-start small:w-16"><span className="wide block text-[15px] leading-5">{head && clock(head.at)}</span><span className="block truncate text-[11px] text-muted">{head && (!head.known ? "没有定位" : head.place === undefined ? "路上" : names.get(head.place))}</span></span>
    </div>
  )
}

// Names and hours at the top of what they name, and at the edge those that lie beyond it.
function Words({ atlas, onPick, over }: { atlas: Atlas; onPick: (p: Pile) => void; over?: number[] }) {
  const words = useRef<HTMLDivElement>(null)
  useRedraw(atlas)
  useEffect(() => atlas.adopt(words.current!), [atlas])
  const on = Math.min(1, Math.max(0, (atlas.rise - 0.7) / 0.3))
  const tag = (t: Tag) => (
    <div key={t.key} className="absolute top-0 left-0" style={{ transform: `translate(${t.x}px, ${t.y}px)`, opacity: on * (t.faint ? 0.3 : 1), zIndex: Math.round(t.foot) }}>
      <i className="absolute bottom-0 left-0 w-px bg-ink/60" style={{ height: 6 }} />
      <button type="button" onClick={() => onPick(t.pile)} style={{ left: t.aside }} className="pointer-events-auto absolute bottom-1.5 flex cursor-pointer items-stretch whitespace-nowrap shadow-[0_1px_6px_rgb(0_0_0/0.25)]">
        <span className={`flex items-baseline gap-1 px-1.5 py-0.5 text-[13px] font-semibold ${over && t.pile.ids.some((i) => over.includes(i)) ? "bg-you text-black" : "bg-ink text-ground"}`}><span className="max-w-40 truncate">{t.name}</span>{t.more && <span className="text-[10px] font-normal opacity-65">{t.more}</span>}</span>
        <span className="wide bg-ground/80 px-1.5 py-0.5 text-[13px] text-ink">{t.hours}</span>
      </button>
    </div>
  )
  const edge = (e: Edge) => (
    <button key={e.key} type="button" onClick={() => atlas.reach(e.ids)} className="pointer-events-auto absolute top-0 left-0 flex cursor-pointer items-center gap-2 bg-ground/75 px-1.5 py-1 whitespace-nowrap" style={{ opacity: on, transform: `translate(${e.x}px, ${e.y}px) translate(${Math.abs(e.turn) < 60 ? "-100%" : Math.abs(e.turn) > 120 ? "0" : "-50%"}, -50%)`, flexDirection: Math.abs(e.turn) < 90 ? "row" : "row-reverse" }}>
      <span className={Math.abs(e.turn) < 90 ? "text-right" : "text-left"}><b className="block text-[13px] leading-4 font-semibold">{e.name}</b><span className="wide text-[13px] opacity-70">{e.far}</span></span>
      <svg viewBox="-8 -8 16 16" className="size-4 fill-ink" aria-hidden style={{ transform: `rotate(${e.turn}deg)` }}><path d="M7 0-6 5-3 0-6-5z" /></svg>
    </button>
  )
  return <div ref={words} className="pointer-events-none absolute inset-0 z-10 overflow-hidden **:touch-none">{atlas.tags.map(tag)}{atlas.edges.map(edge)}</div>
}

// Always a round length, and the three distances one can look from.
function Ruler({ atlas, high, go }: { atlas: Atlas; high: boolean; go: (i: number) => void }) {
  useRedraw(atlas)
  const { lens, scales } = atlas, px = 1 / atlas.stage.unit(atlas.stage.rig.now), each = ((lens.w / 150) * ground(lens.n)) / px, raw = 110 * each, ten = 10 ** Math.floor(Math.log10(raw)), d = [5, 2, 1].map((k) => k * ten).find((v) => v <= raw)!
  const now = lens.w < 13_000 ? 0 : lens.w < 120_000 ? 1 : 2
  return (
    <div className={`absolute right-6 bottom-19 z-10 flex items-center gap-5 text-[13px] small:right-3 small:gap-3 small:text-xs ${high ? "small:bottom-28" : "small:bottom-12"}`}>
      <button type="button" title="回正北" aria-label="回正北" onClick={() => atlas.north()} className="mark -my-2 p-1" style={{ perspective: 120 }}>
        <svg viewBox="-20 -20 40 40" className="size-9 overflow-visible" aria-hidden style={{ transform: `rotateX(${(90 - atlas.tilt) * 0.75}deg) rotate(${atlas.turn}deg)` }}>
          <circle r="17" className="fill-ground/70 stroke-muted" strokeWidth="1.5" />
          <path d="M0 -13 5 1H-5z" className="fill-ink" /><path d="M0 15 5 1H-5z" className="fill-muted" opacity="0.5" />
          <path d="M-2.6 -16v-7l5.2 7v-7" className="fill-none stroke-ink" strokeWidth="1.8" />
        </svg>
      </button>
      <span className="flex items-center gap-2"><i className="block h-1.5 border-x border-b border-ink" style={{ width: d / each }} /><span className="wide w-16">{km(d)}</span></span>
      <span className="flex">{scales.map(([name], i) => <button key={name} type="button" onClick={() => go(i)} className={`cursor-pointer border-b-2 px-2 py-1 ${i === now ? "border-ink font-semibold" : "border-line text-muted"}`}>{name}</button>)}</span>
    </div>
  )
}
