// The page: one canvas with the days on it, and around it the few numbers, names and buttons that go with them.
import { Link, useNavigate, useSearch } from "@tanstack/react-router"
import { useCallback, useDeferredValue, useEffect, useLayoutEffect, useMemo, useRef, useState, useSyncExternalStore } from "react"
import { addDays, dayOf, isDate, monthDay, thisDay } from "./data"
import { turn, useDays, useDetail, useInventory, useVisits, useYear } from "./days"
import { PulsePanel, RestPanel, WalkPanel } from "./hud/body"
import { Callout } from "./hud/callout"
import { AppPanel, DaysPanel, DeskPanel, type By } from "./hud/desk"
import { useFrame } from "./hud/frame"
import { IconButton } from "./hud/icons"
import { Nav, views } from "./hud/nav"
import { HitPanel, Panel, Pressed, rowsOf, Side } from "./hud/panel"
import { Records, type Row } from "./hud/records"
import { Caption, Strip } from "./hud/strip"
import { Apps, DayFigures, Doings, RangeFigures, Title, Today } from "./hud/summary"
import { Talk, useTalk } from "./hud/talk"
import { light } from "./light"
import { appsOf } from "./range"
import { isProject, matches, type Rec } from "./records"
import { isBlank } from "./world/model"
import { button } from "./world/keys"
import { isNight } from "./world/mood"
import { you } from "./world/paint"
import { World, type Hit, type View } from "./world/world"

// What the URL keeps, so a view can be bookmarked or opened directly. Anything malformed falls back to today.
type Place = { view: View; day?: string }
export function placeOf({ view, day }: Record<string, unknown>): Place {
  // Spelled out even when absent: the router lays this over the raw query, so an omitted key would keep its raw value.
  return { view: views.find(([v]) => v === view)?.[0] ?? "day", day: typeof day === "string" && isDate(day) && day < thisDay() ? day : undefined }
}
export const placeAt = (ms: number): Place => placeOf({ view: "day", day: dayOf(ms) })

type Open = { kind: "hit"; hit: Hit } | { kind: "said" } | { kind: "liked" } | { kind: "pressed"; click: boolean; key?: number } | { kind: "group"; key: string } // a project, or a site
  | { kind: "desk"; at?: number } | { kind: "walked" } | { kind: "days"; by: By } | { kind: "app" } | { kind: "site"; host: string } | { kind: "talk"; record: Rec; from?: Open }

// Another lane, or another block, opens anew; another record of the same lane does not.
const keyOf = (hit: Hit) => (hit.kind === "record" || hit.kind === "lane" ? hit.lane.key : hit.kind === "cell" ? `${hit.cell.deck} ${hit.cell.bin - hit.cell.run}` : hit.kind === "rest" ? `rest ${hit.rest.a}` : hit.kind)

// The widths of styles.css, and one too tight for the numbers, a whole map and a list side by side.
const within = (px: number, side = "width") => {
  const list = matchMedia(`(max-${side}: ${px}px)`)
  const watch = (f: () => void) => { list.addEventListener("change", f); return () => list.removeEventListener("change", f) }
  return () => useSyncExternalStore(watch, () => list.matches)
}
const [useNarrow, useSmall, useTight, useLow] = [within(1100), within(820), within(1500), within(500, "height")]

function useWorld() {
  const canvas = useRef<HTMLCanvasElement>(null)
  const [world, setWorld] = useState<World>()
  const [error, setError] = useState<Error>()
  useLayoutEffect(() => {
    let made: World
    try { made = new World(canvas.current!) } catch (e) { return setError(e as Error) }
    made.hour = light.hour
    made.calm = matchMedia("(prefers-reduced-motion: reduce)").matches
    const watch = new ResizeObserver(([e]) => made.resize(e.contentRect.width, e.contentRect.height, Math.min(2, devicePixelRatio)))
    watch.observe(canvas.current!)
    let gone = false
    made.open().then(() => { if (!gone) setWorld(made) }, (e: Error) => { if (!gone) setError(e) })
    const clock = setInterval(() => made.tick(), 20_000)
    return () => { gone = true; clearInterval(clock); watch.disconnect(); made.dispose() }
  }, [])
  return { canvas, world, error }
}

export function App() {
  const { view, day: asked } = useSearch({ from: "/" })
  const navigate = useNavigate()
  const go = useCallback((to: Partial<Place>) => void navigate({ to: "/", search: (now: Record<string, unknown>) => placeOf({ ...now, ...to }) }), [navigate])
  const date = asked ?? thisDay()
  const { canvas, world, error } = useWorld()

  const { devices, first } = useInventory()
  const { days, apps, colors, names, recent, read, updated, loading, error: failed } = useDays(date)
  const day = days.find((d) => d.date === date)
  const detail = useDetail(view === "day" ? day : undefined, names, updated)
  const year = useYear(date.slice(0, 4), view === "year" && read, days, names)
  const scope = useMemo(() => (view === "year" ? year.days.flatMap((d) => d.day ?? []) : days), [view, year.days, days])

  const [over, setOver] = useState<Hit>()
  const [open, setOpen] = useState<Open>()
  const [picked, setPicked] = useState<Rec>() // in a list that is open
  const [app, setApp] = useState<string>()
  const [searching, setSearching] = useState(false)
  const [query, setQuery] = useState("")
  const [dark, setDark] = useState(() => isNight(new Date().getHours()))
  const [moved, setMoved] = useState(false)
  const [indoors, setIndoors] = useState(false)
  const [passing, setPassing] = useState(false) // one time of the day is seen, and not all of it
  useFrame(world, (w) => {
    setMoved(w.astray)
    setIndoors(w.indoors)
    setPassing(w.at !== undefined)
  })

  const q = useDeferredValue(query.trim().toLowerCase())
  const site = open?.kind === "site" ? open.host : undefined
  const counted = useMemo(() => (view === "day" ? scope.filter((d) => d.date === date) : scope), [view, scope, date]) // in the numbers on the left
  const visits = useVisits(counted, app, site)
  const rows = useMemo(() => {
    if (searching && q && open?.kind !== "talk") return rowsOf(scope, (r) => matches(r, q))
    if (open?.kind === "group") return rowsOf(scope, (r) => r.key === open.key)
    if (open?.kind === "site") return visits.data?.flatMap((record) => { const day = counted.find((d) => record.at >= d.start && record.at < d.end); return day ? [{ day, record }] : [] }) ?? []
  }, [searching, q, open, scope, counted, visits.data])
  const talk = useTalk(open?.kind === "talk" ? open.record : undefined)
  const found = useMemo(() => (rows ? new Set(rows.map((r) => r.record.id)) : open?.kind === "talk" && talk.data ? new Set(talk.data.flatMap((t) => (t.mine ? [t.record.id] : []))) : undefined), [rows, open?.kind, talk.data])

  // ---- the world follows the page ----

  const covered = !!open || !!rows // by what is open on the right
  const [narrow, tight, small, low] = [useNarrow(), useTight(), useSmall(), useLow()]
  const away = indoors || (small || low) && passing || (narrow || tight && view !== "day") && covered || !rows && open?.kind === "hit" // the numbers, for lack of room or because this is about one thing only
  const numbers = useRef<HTMLElement>(null)
  const [head, setHead] = useState(0) // where the numbers end, once they stand above the picture
  const [size, setSize] = useState({ w: 400, h: 400 }) // of what is open
  useEffect(() => {
    if (!small) return
    const watch = new ResizeObserver(() => setHead(numbers.current!.getBoundingClientRect().bottom))
    watch.observe(numbers.current!)
    return () => watch.disconnect()
  }, [small])
  // Where the words are. Those that are not there wait outside, each on its own side.
  useEffect(() => world?.clear((w, h) => {
    if (small) return {
      left: 16, right: 16, top: head + 10, bottom: covered ? size.h : view === "day" ? 110 : 24,
      rooms: [
        { at: [0, 0, w, 26], soft: 36 },
        { at: [0, 0, w, head - 20], soft: 50 },
        { at: [0, covered ? h - size.h + 24 : view === "day" ? h - 20 : h + 110, w, h + 120], soft: covered ? 60 : 110 },
      ],
    }
    // The far end of a day may run on behind the numbers.
    const [left, top, bottom, open] = { day: [250, 72, 150, 400], month: [305, 116, 40, 310], year: [330, 80, 40, 330], apps: [330, 90, 50, 330] }[view]
    const panel = 32 + size.w, flat = view === "month" // and lies wholly beside what is open
    return {
      left: away ? 40 : left, top, bottom, right: covered ? panel + (flat ? 40 : 58) : 30,
      rooms: [
        { at: [away ? -open : 0, 0, away ? 250 - open : 250, h], soft: open - 250 },
        { at: [0, 0, 320, 84], soft: 70 },
        { at: [w - 470, 0, w, 50], soft: 90 },
        { at: [covered ? w - panel + (flat ? 0 : 22) : w + 180, 0, w + 600, 96 + size.h], soft: flat ? 40 : 180 },
        { at: [0, view === "day" ? h - 20 : h + 130, w, h + 150], soft: 130 },
      ],
    }
  }), [world, view, covered, away, small, small && head, size])
  useEffect(() => { world?.show({ view, date, days, apps, colors, detail: detail.data, year: view === "year" ? year.days : undefined }) }, [world, view, date, days, apps, colors, detail.data, view === "year" && year.days])
  useEffect(() => { world?.emphasize({ app, found, more: site && !q ? visits.data : undefined }) }, [world, app, found, site, q, visits.data])
  // What is open is opened anew when the day has been read again: it may have grown, or gone.
  useEffect(() => { if (open?.kind === "hit") setOpen(world?.selected && { kind: "hit", hit: world.selected }) }, [detail.data])
  // Another day or view starts with nothing opened.
  useEffect(() => { if (open && ["hit", "liked", "pressed", "desk", "walked", "days", "app"].includes(open.kind)) setOpen(undefined) }, [view, date])
  useEffect(() => {
    document.documentElement.toggleAttribute("data-dark", dark)
    return () => document.documentElement.removeAttribute("data-dark")
  }, [dark])

  // ---- the page follows the world ----

  const close = () => { setOpen(undefined); setPicked(undefined); setSearching(false); setQuery(""); world?.select(undefined); world?.reset() }
  const whole = () => { if (world?.seated || world?.at !== undefined) { world.sit(false); world.whole() } else if (open?.kind === "hit" || open?.kind === "app") close(); else world?.reset() }
  const pick = (hit: Hit | undefined) => {
    if (!hit || hit.kind === "bin") { if (open && !rows) close() }
    else if (hit.kind === "day" && hit.record) choose({ day: scope.find((d) => d.date === hit.date)!, record: hit.record })
    else if (hit.kind === "day") go({ view: view === "year" ? "month" : "day", day: hit.date })
    else if (hit.kind === "month") go({ view: "month", day: hit.date })
    else if (hit.kind === "pile") chooseApp(hit.pile.app)
    else if (hit.kind === "keys") openPressed(hit.click)
    else if (hit.kind === "room") world?.sit(true)
    else if (hit.kind === "key") openPressed(hit.key >= button, hit.key === pinned ? undefined : hit.key)
    else if (hit.kind === "record" && q && found?.has(hit.record.id)) choose({ day: day!, record: hit.record })
    else { openHit(hit); world?.look(hit); world?.select(hit) }
  }
  const openHit = (hit: Hit) => { setSearching(false); setQuery(""); setPicked(undefined); setOpen({ kind: "hit", hit }) }
  const pinned = open?.kind === "pressed" ? open.key : undefined
  useEffect(() => { world?.pin(pinned) }, [world, pinned])
  const openPressed = (click: boolean, key?: number) => {
    setSearching(false); setQuery("")
    setOpen({ kind: "pressed", click, key })
    if (open?.kind !== "pressed") { world?.select(undefined); world?.look({ kind: "key", key: 0 }) }
  }
  const choose = ({ day: d, record }: Row) => {
    if (view !== "day" || d.date !== date) go({ view: "day", day: d.date })
    const there = world?.visit(record)
    if (open?.kind === "hit" && !rows) { if (there) setOpen({ kind: "hit", hit: world!.selected! }) }
    else setPicked(record)
  }
  // The whole conversation, and back to where it was opened from.
  const openTalk = (record: Rec) => { setPicked(record); setOpen({ kind: "talk", record, from: open }) }
  const talking = open?.kind === "talk" && (open.from || q) ? open : undefined // and may be left
  const leaveTalk = ({ record, from }: Extract<Open, { kind: "talk" }>) => {
    if (from?.kind === "hit" && !q) setOpen(world?.visit(record) ? { kind: "hit", hit: world.selected! } : undefined)
    else setOpen(from)
  }
  const show = (next: Open) => { setSearching(false); setQuery(""); setPicked(undefined); world?.select(undefined); world?.leave(); setOpen(next) }
  // Other words find other things: what was chosen among those before is no longer in the list.
  const ask = (text: string) => {
    setQuery(text)
    if (open?.kind === "talk") setOpen(open.from)
    if (picked) { setPicked(undefined); world?.select(undefined); world?.leave() }
  }
  const goTo = (bin: number, to?: number) => { world?.select(undefined); world?.look({ kind: "bin", bin, to }) }
  useEffect(() => { if (world) Object.assign(world, { onHover: setOver, onPick: pick, onDark: setDark }) })

  // ---- going through time ----

  const today = thisDay()
  const step = (by: 1 | -1) => {
    if (view === "day") return date === today && by > 0 ? undefined : addDays(date, by)
    if (view === "year") { const y = Number(date.slice(0, 4)) + by; return y > Number(today.slice(0, 4)) ? undefined : y === Number(today.slice(0, 4)) ? today : `${y}-12-31` }
    return turn(date, by)
  }
  const move = (by: 1 | -1) => { const to = step(by); return to && to >= `${first ?? today.slice(0, 4)}-01-01` ? () => go({ day: to }) : undefined }

  useEffect(() => {
    const key = (e: KeyboardEvent) => {
      if (e.metaKey || e.ctrlKey || e.altKey) return
      if (e.key === "Escape") { if (talking) { e.preventDefault(); leaveTalk(talking) } /* or the browser empties the search */ else if (covered || searching) close(); else if (world?.gaze) world.gazeAt(undefined); else if (world?.seated) world.sit(false); else if (world?.at !== undefined) world.whole(); else { close(); setApp(undefined) } return }
      if (e.target instanceof HTMLInputElement) return
      if (e.key === "ArrowLeft") move(-1)?.()
      else if (e.key === "ArrowRight") move(1)?.()
      else if (e.key.toLowerCase() === "c") world?.sit()
      else if (e.key === "/") { e.preventDefault(); setSearching(true) }
      else if (e.key === " " && view === "day" && !(e.target instanceof HTMLButtonElement)) { e.preventDefault(); if (world?.playing) world.pause(); else world?.play() }
      else if (views[Number(e.key) - 1]) go({ view: views[Number(e.key) - 1][0] })
    }
    addEventListener("keydown", key)
    return () => removeEventListener("keydown", key)
  })

  // One thing at a time stands out: an app, or what was said or done in one place.
  // Among the piles there is room to say more of it.
  const chooseApp = (name: string | undefined) => {
    setApp(name)
    if (view === "apps" && name) {
      show({ kind: "app" })
      const pile = world?.pileOf(name) // those used least have none
      if (pile) { world!.look(pile); world!.select(pile) }
    } else if (open?.kind === "group" || open?.kind === "site" || open?.kind === "app") close()
  }
  const chooseSite = (host: string) => { if (site === host) close(); else show({ kind: "site", host }) }
  const chooseGroup = (key: string | undefined) => { setApp(undefined); if (key) show({ kind: "group", key }); else close() }
  const group = !q && open?.kind === "group" ? open.key : undefined
  const said = open?.kind === "said" ? rowsOf(view !== "day" ? scope.toReversed() : day ? [day] : [], (r) => isProject(r.key)) : []
  const liked = open?.kind === "liked" && day ? rowsOf([day], (r) => r.key === "liked") : []
  const relight = () => { if (world) { world.hour = light.hour = dark ? 13 : 22; world.wake() } }
  const wrong = error ?? failed ?? detail.error ?? year.error ?? visits.error
  const unread = !site || q || visits.data ? undefined : visits.error ? "—" : "…"

  return (
    <div className="fixed inset-0 overflow-hidden select-none">
      <canvas ref={canvas} className="absolute inset-0 size-full touch-none outline-none" aria-label="这些天的记录" />
      {world && <Callout world={world} hit={over} detail={detail.data} days={scope} devices={devices} chosen={app} pinned={pinned} />}

      <section ref={numbers} className={`pointer-events-none absolute top-0 left-0 w-96 space-y-6 overflow-y-auto pt-8 pb-4 pl-8 [scrollbar-width:none] *:pointer-events-auto *:w-fit *:min-w-64 small:top-11 small:bottom-auto small:max-h-[46%] small:w-full small:space-y-3 small:px-4 small:pt-3 small:pb-4 small:*:w-auto small:[mask-image:linear-gradient(#000_calc(100%-1rem),transparent)] ${view === "day" ? "bottom-24" : "bottom-0"}`}>
        {view === "day" ? (
          <Title big={monthDay(date)} up="一个月" onUp={() => go({ view: "month" })} onBack={move(-1)} onNext={move(1)}><Today date={date} onToday={() => go({ day: undefined })} /></Title>
        ) : (
          <Title big={view === "year" ? date.slice(0, 4) : recent ? "30 天" : `${Number(date.slice(5, 7))} 月`} up="一年" onUp={view === "year" ? undefined : () => go({ view: "year" })} onBack={move(-1)} onNext={move(1)}>
            {view === "year" ? null : recent ? `${monthDay(addDays(today, -29))}–${monthDay(today)}` : date.slice(0, 4)}
          </Title>
        )}
        <div key={view} inert={away} className="numbers entering space-y-6 small:space-y-3">
          {view === "day" ? day && <DayFigures day={day} detail={detail.data} onDesk={() => show({ kind: "desk" })} onSleep={() => { const longest = world?.sleeps.sort((x, y) => y.b - y.a - (x.b - x.a))[0]; if (longest) pick(world!.asleep(longest)) }} onSaid={() => show({ kind: "said" })} onPulse={() => pick(world?.peak)} onPressed={openPressed} onWalked={() => show({ kind: "walked" })} onLiked={() => show({ kind: "liked" })} />
            : !scope.every((d) => isBlank(d)) ? <RangeFigures days={scope} onSaid={() => show({ kind: "said" })} onDays={(by) => show({ kind: "days", by })} />
            : !loading && !year.loading && <p className="text-muted">没有记录</p>}
          {view === "day" ? day && <Apps apps={appsOf([day])} days={[day]} colors={colors} chosen={app} site={site} onChoose={chooseApp} onSite={chooseSite} />
            : <Apps apps={view === "year" ? year.apps : apps} days={scope} colors={colors} most={view === "apps" ? 12 : 8} chosen={app} site={site} onChoose={chooseApp} onSite={chooseSite} />}
          {(view === "month" || view === "year") && <Doings days={scope} chosen={group} onChoose={chooseGroup} />}
        </div>
      </section>

      <Nav on={view} onView={(v) => go({ view: v })} tight={searching}
        raw={(look) => <Link to="/raw" search={{ view: "fields", where: [], day: view === "day" ? asked : undefined }} className={look}>原始数据</Link>}>
        {moved && <button type="button" onClick={whole} className="mark mr-1 px-2.5 py-1.5 font-semibold small:fixed small:top-15 small:right-2 small:mr-0 small:px-2">看全部</button>}
        {searching ? (
          <input autoFocus type="search" value={query} placeholder="搜索" aria-label="搜索" onChange={(e) => ask(e.target.value)} onBlur={() => { if (!query) setSearching(false) }}
            className="mr-2 w-60 border-b-2 border-ink bg-transparent px-1 py-1 outline-none placeholder:text-muted narrow:w-36 [&::-webkit-search-cancel-button]:hidden" />
        ) : <IconButton icon="search" label="搜索" onClick={() => setSearching(true)} />}
        <IconButton icon={dark ? "sun" : "moon"} label={dark ? "换成白天" : "换成夜里"} className={`mr-3 p-2 small:mr-1 ${searching ? "narrow:hidden" : ""}`} onClick={relight} />
      </Nav>

      {world && <Side world={world} tied={!rows && (open?.kind === "hit" || open?.kind === "app") || !!picked} onSize={setSize}>{rows ? (
        <Panel key={`found ${site && !q ? site : ""}`} title={q ? `“${query.trim()}”` : site ?? rows[0]?.record.label} color={group && you} big={unread ?? rows.length} unit={site && !q ? "次" : group && isProject(group) ? "句" : "条"} note={site && !q && app} dated onClose={close}>
          {!unread && <Records key={group} rows={rows.toReversed()} query={q} named={!group && !(site && !q)} dated chosen={picked} onChoose={choose} onTalk={openTalk} />}
        </Panel>
      ) : open?.kind === "talk" ? (
        <Talk key={open.record.talk} record={open.record} onBack={talking && (() => leaveTalk(talking))} onClose={close}
          onChoose={(record) => { setPicked(record); setOpen({ ...open, record }); if (view !== "day" || dayOf(record.at) !== date) go({ view: "day", day: dayOf(record.at) }); world?.visit(record) }} />
      ) : open?.kind === "days" ? (
        <DaysPanel key="days" days={scope} by={open.by} onBy={(by) => setOpen({ kind: "days", by })} onDay={(day) => go({ view: "day", day })} onClose={close} />
      ) : open?.kind === "app" ? (
        apps.flatMap((a) => (a.name.toLowerCase() === app?.toLowerCase() ? [<AppPanel key={a.name} app={a} days={days} colors={colors} onDay={(day) => go({ view: "day", day })} onMonth={() => go({ view: "month" })} onSite={chooseSite} onClose={close} />] : []))[0]
      ) : open?.kind === "said" ? (
        <Panel key="said" title="说的话" color={you} big={said.length} unit="句" dated={view !== "day"} onClose={close}><Records key={`${view} ${date}`} rows={said} named dated={view !== "day"} chosen={picked} onChoose={choose} onTalk={openTalk} /></Panel>
      ) : !day ? null : open?.kind === "liked" ? (
        <Panel key="liked" title="赞过" big={liked.length} unit="条" onClose={close}><Records rows={liked} chosen={picked} onChoose={({ record }) => setPicked(picked?.id === record.id ? undefined : record)} /></Panel>
      ) : open?.kind === "desk" ? (
        <DeskPanel key="desk" world={world} day={day} detail={detail.data} devices={devices} colors={colors} picked={open.at} onPick={(a, b) => { setOpen({ kind: "desk", at: a }); goTo(a, b) }} onClose={close} />
      ) : open?.kind === "walked" ? (
        detail.data && <WalkPanel key="walked" world={world} detail={detail.data} onPick={(bin) => { const rest = world.restAt(bin); if (rest) pick(rest); else goTo(bin) }} onClose={close} />
      ) : open?.kind === "hit" && open.hit.kind === "rest" ? (
        detail.data && <RestPanel key={keyOf(open.hit)} hit={open.hit} world={world} days={days} day={day} detail={detail.data} onPick={pick} onChoose={choose} onClose={close} />
      ) : open?.kind === "hit" && open.hit.kind === "pulse" ? (
        detail.data && <PulsePanel key="pulse" hit={open.hit} world={world} day={day} detail={detail.data} colors={colors} onPick={pick} onClose={close} />
      ) : open?.kind === "pressed" ? (
        detail.data && <Pressed key={String(open.click)} click={open.click} pinned={pinned} detail={detail.data} colors={colors} chosen={app} onTurn={openPressed} onChoose={chooseApp} onClose={close} />
      ) : open?.kind === "hit" && <HitPanel key={keyOf(open.hit)} hit={open.hit} world={world} day={day} detail={detail.data} colors={colors} onChoose={choose} onTalk={openTalk} onTime={goTo} onWatch={(ms, device) => { close(); world.watch(ms, device) }} onClose={close} />}</Side>}

      {world && view === "day" && !(small && covered) && (!day || !isBlank(day, detail.data)) && <><Caption world={world} detail={detail.data} high={indoors} onOpen={(record) => { world.sit(false); world.whole(); if (world.visit(record)) openHit(world.selected!) }} /><Strip world={world} day={day} detail={detail.data} colors={colors} /></>}

      {wrong ? <p className="absolute bottom-28 left-8 max-w-md bg-red-600 px-3 py-2 text-[13px] text-white">{error ? "三维画面打不开" : "读取失败"}：{wrong.message}</p>
        : (loading || year.loading || detail.isFetching && !detail.data) && <p className="absolute top-3 left-8 text-xs text-muted small:top-12 small:right-4 small:left-auto">读取中…</p>}
    </div>
  )
}
