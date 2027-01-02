// The page: one canvas with the days on it, and around it the few numbers, names and buttons that go with them.
import { Link, useNavigate } from "@tanstack/react-router"
import { useCallback, useDeferredValue, useEffect, useMemo, useState } from "react"
import { addDays, dayOf, monthDay, thisDay } from "./data"
import { turn, useDays, useInventory, useVisits, useYear } from "./days"
import { longestWalk } from "./hud/body"
import { Callout } from "./hud/callout"
import { useFrame, useWorld } from "./hud/frame"
import { IconButton } from "./hud/icons"
import { Nav, views } from "./hud/nav"
import { Found, Opened, Unread, type Open, type Ways } from "./hud/opened"
import { rowsOf, Side } from "./hud/panel"
import type { Row } from "./hud/records"
import { useRoom, useWidths } from "./hud/room"
import { Caption, Strip } from "./hud/strip"
import { Apps, DayFigures, Doings, RangeFigures, Title, Today } from "./hud/summary"
import { useTalk } from "./hud/talk"
import { isNight, light } from "./light"
import { placeOf, type Place } from "./place"
import { appsOf } from "./range"
import { sound } from "./sound"
import { matches, type Rec } from "./tracks/track"
import { button } from "./world/keys"
import { isBlank } from "./world/model"
import type { Hit, View } from "./world/world"

// While something else is looked at it is `away`: hidden, still, and where it was.
export function App({ view, day: asked, away: hidden, audible, onSound }: { view: View; day?: string; away: boolean; audible: boolean; onSound: () => void }) {
  const navigate = useNavigate()
  const go = useCallback((to: Partial<Place>) => void navigate({ to: "/", search: (now: Record<string, unknown>) => placeOf({ ...now, ...to }) }), [navigate])
  const date = asked ?? thisDay()
  const { canvas, world, error } = useWorld()
  useEffect(() => world?.rest(hidden), [world, hidden])

  const { days, day, detail, apps, colors, known, recent, loading, ready, error: failed } = useDays(date, view === "day")
  const { devices, first } = useInventory(ready)
  const year = useYear(date.slice(0, 4), view === "year", days, known)
  const scope = useMemo(() => (view === "year" ? year.days.flatMap((d) => d.day ?? []) : days), [view, year.days, days])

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
  const { narrow, tight, small, low } = useWidths()
  const away = indoors || (small || low) && passing || (narrow || tight && view !== "day") && covered || !rows && open?.kind === "hit" // the numbers, for lack of room or because this is about one thing only
  const { numbers, setSize } = useRoom(world, { view, small, covered, away })
  useEffect(() => {
    if (!world || hidden) return
    world.show({ view, date, days, apps, colors, detail: detail.data, year: view === "year" ? year.days : undefined })
    if (world.due) return
    // The same thing on this day. It may also have grown since that was read, or be gone.
    const { selected, topic } = world, record = selected?.kind === "record" ? selected.record : undefined
    setOpen((o) => (o?.kind !== "hit" ? o : topic && { kind: "hit", date, hit: selected }))
    if (view === "day" && !rows && (open?.kind === "said" || open?.kind === "liked")) setPicked((r) => (r && dayOf(r.at) === date ? r : record))
  }, [world, view, date, days, apps, colors, detail.data, view === "year" && year.days, hidden])
  useEffect(() => { world?.emphasize({ app, found, more: site && !q ? visits.data : undefined }) }, [world, app, found, site, q, visits.data])
  // Another day keeps what is open, another view does not.
  useEffect(() => { if (open && ["hit", "liked", "pressed", "desk", "walked", "days", "app"].includes(open.kind)) setOpen(undefined) }, [view])
  useEffect(() => {
    if (hidden) return
    // The light may have been changed on the map.
    if (world && light.hour !== undefined && world.hour !== light.hour) { world.hour = light.hour; world.wake() }
    document.documentElement.toggleAttribute("data-dark", dark)
    return () => document.documentElement.removeAttribute("data-dark")
  }, [world, dark, hidden])

  // ---- the page follows the world ----

  // Going to another day or view, and leaving the control room, are heard from the world.
  const cue = (day: string, name: "pick" | "release" = "pick") => { if (view === "day" && day === date && !world?.seated) sound(name) }
  const clear = () => { setOpen(undefined); setPicked(undefined); setSearching(false); setQuery(""); world?.select(undefined); world?.reset() }
  const close = () => { sound("release"); clear() }
  const whole = () => { if (world?.seated || world?.at !== undefined) { world.sit(false); world.whole() } else if (open?.kind === "hit" || open?.kind === "app") close(); else world?.reset() }
  const pick = (hit: Hit | undefined) => {
    if (!hit || hit.kind === "bin") { if (open && !rows) close() }
    else if (hit.kind === "day" && hit.record) choose({ day: scope.find((d) => d.date === hit.date)!, record: hit.record })
    else if (hit.kind === "day") { if (view === "day") flip(hit.date); else go({ view: view === "year" ? "month" : "day", day: hit.date }) }
    else if (hit.kind === "month") go({ view: "month", day: hit.date })
    else if (hit.kind === "pile") chooseApp(hit.pile.app)
    else if (hit.kind === "keys") openPressed(hit.click)
    else if (hit.kind === "room") world?.sit(true)
    else if (hit.kind === "key") openPressed(hit.key >= button, hit.key === pinned ? undefined : hit.key)
    else if (hit.kind === "record" && q && found?.has(hit.record.id)) choose({ day: day!, record: hit.record })
    else { cue(date); openHit(hit); world?.look(hit); world?.select(hit) }
  }
  const openHit = (hit: Hit) => { setSearching(false); setQuery(""); setPicked(undefined); setOpen({ kind: "hit", date, hit }) }
  const pinned = open?.kind === "pressed" ? open.key : undefined
  useEffect(() => { world?.pin(pinned) }, [world, pinned])
  const openPressed = (click: boolean, key?: number) => {
    if (open?.kind !== "pressed" || open.click !== click || open.key !== key) sound("key")
    setSearching(false); setQuery("")
    setOpen({ kind: "pressed", click, key })
    if (open?.kind !== "pressed") { world?.select(undefined); world?.look({ kind: "key", key: 0 }) }
  }
  const choose = ({ day: d, record }: Row) => {
    cue(d.date)
    if (view !== "day" || d.date !== date) go({ view: "day", day: d.date })
    const there = world?.visit(record)
    if (open?.kind === "hit" && !rows) { if (there) setOpen({ kind: "hit", date, hit: world!.selected! }) }
    else setPicked(record)
  }
  // The whole conversation, and back to where it was opened from.
  const openTalk = (record: Rec) => { sound("pick"); setPicked(record); setOpen({ kind: "talk", record, from: open }) }
  const talking = open?.kind === "talk" && (open.from || q) ? open : undefined // and may be left
  const leaveTalk = ({ record, from }: Extract<Open, { kind: "talk" }>) => {
    if (from?.kind !== "hit" || q) { sound("release"); return setOpen(from) }
    cue(dayOf(record.at), "release")
    const away = view !== "day" || dayOf(record.at) !== date // the lane is on the day of the sentence
    if (away) go({ view: "day", day: dayOf(record.at) })
    setOpen(world?.visit(record) ? { kind: "hit", date, hit: world.selected! } : away ? { kind: "hit", date: "" } : undefined)
  }
  const show = (next: Open) => {
    const changed = next.kind === "days" ? open?.kind !== "days" || open.by !== next.by
      : next.kind === "group" || next.kind === "site" || open?.kind !== next.kind
    if (changed && next.kind !== "app") sound("pick")
    setSearching(false); setQuery(""); setPicked(undefined); world?.select(undefined); world?.leave(); setOpen(next)
  }
  const search = () => { if (!searching) sound("pick"); setSearching(true) }
  // Other words find other things: what was chosen among those before is no longer in the list.
  const ask = (text: string) => {
    setQuery(text)
    if (open?.kind === "talk") setOpen(open.from)
    if (picked) { setPicked(undefined); world?.select(undefined); world?.leave() }
  }
  const goTo = (bin: number, to?: number) => { cue(date); world?.select(undefined); world?.look({ kind: "bin", bin, to }) }
  const stroll = (bin: number) => { cue(date); world?.select(undefined); world?.stroll(bin) }
  const openWalks = () => { const bin = detail.data && longestWalk(detail.data); show({ kind: "walked" }); if (bin !== undefined) world?.stroll(bin) }
  useEffect(() => { if (world) Object.assign(world, { onPick: pick, onDark: setDark }) })

  // ---- going through time ----

  // A list of many days is gone through by its lines, so a day turned to beside it is seen as a whole.
  const flip = (day: string | undefined) => {
    if (rows || open?.kind === "talk") { setPicked(undefined); world?.select(undefined); world?.leave() }
    go({ day })
  }
  const today = thisDay()
  const step = (by: 1 | -1) => {
    if (view === "day") return date === today && by > 0 ? undefined : addDays(date, by)
    if (view === "year") { const y = Number(date.slice(0, 4)) + by; return y > Number(today.slice(0, 4)) ? undefined : y === Number(today.slice(0, 4)) ? today : `${y}-12-31` }
    return turn(date, by)
  }
  const move = (by: 1 | -1) => { const to = step(by); return to && to >= `${first ?? today.slice(0, 4)}-01-01` ? () => flip(to) : undefined }

  useEffect(() => {
    const key = (e: KeyboardEvent) => {
      if (hidden || e.metaKey || e.ctrlKey || e.altKey) return
      if (e.key === "Escape") { if (talking) { e.preventDefault(); leaveTalk(talking) } /* or the browser empties the search */ else if (covered || searching) close(); else if (world?.gaze) world.gazeAt(undefined); else if (world?.seated) world.sit(false); else if (world?.at !== undefined) world.whole(); else if (app) { close(); setApp(undefined) } else clear(); return }
      if (e.target instanceof HTMLInputElement) return
      if (e.key === "ArrowLeft") move(-1)?.()
      else if (e.key === "ArrowRight") move(1)?.()
      else if (e.key.toLowerCase() === "c") world?.sit()
      else if (e.key === "/") { e.preventDefault(); search() }
      else if (e.key === " " && view === "day" && !(e.target instanceof HTMLButtonElement)) { e.preventDefault(); world?.togglePlayback() }
      else if (views[Number(e.key) - 1]) go({ view: views[Number(e.key) - 1][0], span: view === "day" ? "day" : undefined })
    }
    addEventListener("keydown", key)
    return () => removeEventListener("keydown", key)
  })

  // One thing at a time stands out: an app, or what was said or done in one place.
  // Among the piles there is room to say more of it.
  const chooseApp = (name: string | undefined) => {
    if (name !== app || name && view === "apps" && open?.kind !== "app") sound(name ? "pick" : "release")
    setApp(name)
    if (view === "apps" && name) {
      show({ kind: "app" })
      const pile = world?.pileOf(name) // those used least have none
      if (pile) { world!.look(pile); world!.select(pile) }
    } else if (open?.kind === "group" || open?.kind === "site" || open?.kind === "app") clear()
  }
  const chooseSite = (host: string) => { if (site === host) close(); else show({ kind: "site", host }) }
  const chooseGroup = (key: string | undefined, name: string) => { setApp(undefined); if (key) show({ kind: "group", key, name }); else close() }
  const group = !q && open?.kind === "group" ? open.key : undefined
  const relight = () => {
    if (!world) return
    const hour = dark ? 13 : 22
    if (world.at === undefined && world.hour !== hour) sound(dark ? "day" : "night")
    world.hour = light.hour = hour
    world.wake()
  }
  const wrong = error ?? failed ?? detail.error ?? year.error ?? visits.error
  // Until the days it is of have been read, or it has been looked for in them, what is open stays as it was.
  const unread = rows ? loading : open?.kind === "talk" ? false : view !== "day" ? loading
    : !day || open?.kind === "hit" && open.date !== date || (open?.kind === "walked" || open?.kind === "pressed") && !detail.data

  const to: Ways = {
    open: setOpen, close, pick, press: openPressed, choose, mark: (record) => { sound(record ? "pick" : "release"); setPicked(record) }, talk: openTalk, back: talking && (() => leaveTalk(talking)),
    turn: (record) => { cue(dayOf(record.at)); setPicked(record); setOpen({ kind: "talk", record, from: open?.kind === "talk" ? open.from : undefined }); if (view !== "day" || dayOf(record.at) !== date) go({ view: "day", day: dayOf(record.at) }); world?.visit(record) },
    time: goTo, stroll, watch: (ms, device) => { clear(); world?.watch(ms, device) },
    app: chooseApp, site: chooseSite, day: (day) => go({ view: "day", day }), month: () => go({ view: "month" }),
  }

  const shown = world && { world, view, date, day, days, scope, apps, app, colors, detail: detail.data, devices }

  return (
    <div inert={hidden} className={`fixed inset-0 overflow-hidden select-none ${hidden ? "invisible" : ""}`}>
      <canvas ref={canvas} className="absolute inset-0 size-full touch-none outline-none" aria-label="这些天的记录" />
      {world && <Callout world={world} detail={detail.data} days={scope} devices={devices} chosen={app} pinned={pinned} />}

      <section ref={numbers} className={`pointer-events-none absolute top-0 left-0 w-96 space-y-6 overflow-y-auto pt-8 pb-4 pl-8 [scrollbar-width:none] *:pointer-events-auto *:w-fit *:min-w-64 small:top-11 small:bottom-auto small:max-h-[46%] small:w-full small:space-y-3 small:px-4 small:pt-3 small:pb-4 small:*:w-auto small:[mask-image:linear-gradient(#000_calc(100%-1rem),transparent)] ${view === "day" ? "bottom-24" : "bottom-0"}`}>
        {view === "day" ? (
          <Title big={monthDay(date)} up="一个月" onUp={() => go({ view: "month" })} onBack={move(-1)} onNext={move(1)}><Today date={date} onToday={() => flip(undefined)} /></Title>
        ) : (
          <Title big={view === "year" ? date.slice(0, 4) : recent ? "30 天" : `${Number(date.slice(5, 7))} 月`} up="一年" onUp={view === "year" ? undefined : () => go({ view: "year" })} onBack={move(-1)} onNext={move(1)}>
            {view === "year" ? null : recent ? `${monthDay(addDays(today, -29))}–${monthDay(today)}` : date.slice(0, 4)}
          </Title>
        )}
        <div key={view} inert={away} className="numbers entering space-y-6 small:space-y-3">
          {view === "day" ? day && <DayFigures day={day} detail={detail.data} onDesk={() => show({ kind: "desk" })} onSleep={() => pick(world?.night)} onSaid={() => show({ kind: "said" })} onPulse={() => pick(world?.peak("pulse"))} onPressed={openPressed} onWalked={openWalks} onLiked={() => show({ kind: "liked" })} />
            : !scope.every((d) => isBlank(d)) ? <RangeFigures days={scope} onSaid={() => show({ kind: "said" })} onDays={(by) => show({ kind: "days", by })} />
            : !loading && !year.loading && <p className="text-muted">没有记录</p>}
          {view === "day" ? day && <Apps apps={appsOf([day])} days={[day]} colors={colors} chosen={app} site={site} onChoose={chooseApp} onSite={chooseSite} />
            : <Apps apps={view === "year" ? year.apps : apps} days={scope} colors={colors} most={view === "apps" ? 12 : 8} chosen={app} site={site} onChoose={chooseApp} onSite={chooseSite} />}
          {(view === "month" || view === "year") && <Doings days={scope} chosen={group} onChoose={chooseGroup} />}
        </div>
      </section>

      <Nav on={view} onView={(v) => go({ view: v, span: view === "day" ? "day" : undefined })} tight={searching}
        raw={(look) => <Link to="/raw" search={{ view: "fields", where: [], day: view === "day" ? asked : undefined }} className={look}>原始数据</Link>}>
        {moved && <button type="button" onClick={whole} className="mark mr-1 px-2.5 py-1.5 font-semibold small:fixed small:top-15 small:right-2 small:mr-0 small:px-2">看全部</button>}
        {searching ? (
          <input autoFocus type="search" value={query} placeholder="搜索" aria-label="搜索" onChange={(e) => ask(e.target.value)} onBlur={() => { if (!query) setSearching(false) }}
            className="mr-2 w-60 border-b-2 border-ink bg-transparent px-1 py-1 outline-none placeholder:text-muted narrow:w-36 [&::-webkit-search-cancel-button]:hidden" />
        ) : <IconButton icon="search" label="搜索" className="p-2 small:p-1.5" onClick={search} />}
        <IconButton icon={audible ? "sound" : "mute"} label={audible ? "关闭音效" : "开启音效"} className={`p-2 small:p-1.5 ${searching ? "narrow:hidden" : ""}`} onClick={onSound} />
        <IconButton icon={dark ? "sun" : "moon"} label={dark ? "换成白天" : "换成夜里"} className={`mr-3 p-2 small:mr-0 small:p-1.5 ${searching ? "narrow:hidden" : ""}`} onClick={relight} />
      </Nav>

      {world && shown && (
        <Side world={world} tied={!rows && (open?.kind === "hit" || open?.kind === "app") || !!picked} waiting={unread && !wrong} onSize={setSize}>
          {unread && wrong && open && !rows ? <Unread open={open} shown={shown} onClose={close} />
            : rows ? <Found rows={rows} query={q && query.trim()} open={open} app={app} state={!site || q || visits.data ? undefined : visits.error ? "—" : "…"} picked={picked} to={to} />
            : open && <Opened open={open} picked={picked} shown={shown} to={to} />}
        </Side>
      )}

      {world && view === "day" && !(small && covered) && (!day || !isBlank(day, detail.data)) && <><Caption world={world} detail={detail.data} high={indoors} onOpen={(record) => { cue(date); world.sit(false); world.whole(); if (world.visit(record)) openHit(world.selected!) }} /><Strip world={world} day={day} detail={detail.data} colors={colors} /></>}

      {wrong ? <p className="absolute bottom-28 left-8 max-w-md bg-red-600 px-3 py-2 text-[13px] text-white">{error ? "三维画面打不开" : "读取失败"}：{wrong.message}</p>
        : (loading || year.loading || detail.isFetching && !detail.data) && <p className="absolute top-3 left-8 text-xs text-muted small:top-12 small:right-4 small:left-auto">读取中…</p>}
    </div>
  )
}
