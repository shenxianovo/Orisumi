// What is open on the right, and the panel that belongs to it.
import type { Device } from "../data"
import { bins, type App, type Day } from "../range"
import { trackOf } from "../tracks"
import { isProject } from "../tracks/projects"
import type { Rec } from "../tracks/track"
import { you, type Colors } from "../world/paint"
import type { Detail } from "../world/model"
import type { Hit, View, World } from "../world/world"
import { PulsePanel, RestPanel, stepsIn, WalkPanel } from "./body"
import { AppPanel, DaysPanel, DeskPanel, type By } from "./desk"
import { HitPanel, Panel, Pressed, rowsOf } from "./panel"
import { Records, type Row } from "./records"
import { Talk } from "./talk"

export type Open =
  | { kind: "hit"; date: string; hit?: Hit } // one of its day; there may be none
  | { kind: "said" } | { kind: "liked" } | { kind: "walked" }
  | { kind: "pressed"; click: boolean; key?: number }
  | { kind: "desk"; at?: { date: string; bin: number } }
  | { kind: "days"; by: By } | { kind: "app" }
  | { kind: "group"; key: string; name: string } // a project, or what one track has
  | { kind: "site"; host: string }
  | { kind: "talk"; record: Rec; from?: Open }

export type Shown = { world: World; view: View; date: string; day?: Day; days: Day[]; scope: Day[]; apps: App[]; app?: string; colors: Colors; detail?: Detail; devices: Map<string, Device> }
// What can be done from a panel.
export type Ways = {
  open: (what: Open) => void; close: () => void
  pick: (hit: Hit) => void; press: (click: boolean) => void
  choose: (row: Row) => void; mark: (record: Rec | undefined) => void // a line of a list, in the picture as well or only there
  talk: (record: Rec) => void; turn: (record: Rec) => void; back?: () => void // to a conversation, to another sentence of it, and out of it
  time: (bin: number, to?: number) => void; watch: (ms: number, device: string) => void
  app: (name: string | undefined) => void; site: (host: string) => void; day: (date: string) => void; month: () => void
}

// Another lane, or another block, opens anew; another record of the same lane does not.
const keyOf = (hit: Hit) => (hit.kind === "record" || hit.kind === "lane" ? hit.lane.key : hit.kind === "cell" ? `${hit.cell.deck} ${hit.cell.bin - hit.cell.run}` : hit.kind === "rest" ? `rest ${hit.rest.a}` : hit.kind)

const titleOf = (open: Open, { world, app }: Shown) => {
  switch (open.kind) {
    case "hit": return world.topic?.title
    case "said": return "说的话"
    case "liked": return "赞过"
    case "walked": return "走路"
    case "pressed": return open.click ? "鼠标" : "键盘"
    case "days": return { desk: "在电脑前", sleep: "睡眠", span: "几点到几点" }[open.by]
    case "desk": return "在电脑前"
    case "app": return app
  }
}
type Bare = { open: Open; shown: Shown; onClose: () => void }
const None = ({ open, shown, onClose }: Bare) => <Panel title={titleOf(open, shown)} onClose={onClose}><p className="text-muted">没有记录</p></Panel>
export const Unread = ({ open, shown, onClose }: Bare) => <Panel title={titleOf(open, shown)} onClose={onClose}><p className="text-muted">读取失败</p></Panel>

export function Opened({ open, picked, shown, to }: { open: Open; picked?: Rec; shown: Shown; to: Ways }) {
  const { world, view, date, day, days, scope, apps, app, colors, detail, devices } = shown
  const none = <None open={open} shown={shown} onClose={to.close} />
  if (open.kind === "talk") return <Talk key={open.record.talk} record={open.record} onBack={to.back} onClose={to.close} onChoose={to.turn} />
  if (open.kind === "days") return <DaysPanel key="days" days={scope} by={open.by} onBy={(by) => to.open({ kind: "days", by })} onDay={to.day} onClose={to.close} />
  if (open.kind === "app") {
    const one = apps.find((a) => a.name.toLowerCase() === app?.toLowerCase())
    return one ? <AppPanel key={one.name} app={one} days={days} colors={colors} onDay={to.day} onMonth={to.month} onSite={to.site} onClose={to.close} /> : none
  }
  if (open.kind === "said") {
    const rows = rowsOf(view !== "day" ? scope.toReversed() : day ? [day] : [], (r) => isProject(r.key))
    return <Panel key="said" title="说的话" color={you} big={rows.length} unit="句" dated={view !== "day"} onClose={to.close}><Records key={`${view} ${date}`} rows={rows} named dated={view !== "day"} chosen={picked} onChoose={to.choose} onTalk={to.talk} /></Panel>
  }
  if (!day) return null
  if (open.kind === "liked") {
    const rows = rowsOf([day], (r) => r.key === "liked")
    return <Panel key="liked" title="赞过" big={rows.length} unit="条" onClose={to.close}><Records key={date} rows={rows} chosen={picked} onChoose={({ record }) => to.mark(picked?.id === record.id ? undefined : record)} /></Panel>
  }
  if (open.kind === "desk") return !day.activeMs ? none
    : <DeskPanel key="desk" world={world} day={day} detail={detail} devices={devices} colors={colors} picked={open.at?.date === date ? open.at.bin : undefined} onPick={(a, b) => { to.open({ kind: "desk", at: { date, bin: a } }); to.time(a, b) }} onClose={to.close} />
  if (!detail) return null
  if (open.kind === "walked") return !stepsIn(detail, 0, bins) ? none
    : <WalkPanel key="walked" world={world} detail={detail} onPick={(bin) => { const rest = world.restAt(bin); if (rest) to.pick(rest); else to.time(bin) }} onClose={to.close} />
  if (open.kind === "pressed") return !detail.presses.length ? none
    : <Pressed key={String(open.click)} click={open.click} pinned={open.key} detail={detail} colors={colors} chosen={app} onTurn={to.press} onChoose={to.app} onClose={to.close} />
  if (open.kind !== "hit") return null
  const { hit } = open
  if (!hit) return none
  if (hit.kind === "rest") return <RestPanel key={keyOf(hit)} hit={hit} world={world} days={days} day={day} detail={detail} onPick={to.pick} onChoose={to.choose} onClose={to.close} />
  if (hit.kind === "pulse") return <PulsePanel key="pulse" hit={hit} world={world} day={day} detail={detail} colors={colors} onPick={to.pick} onClose={to.close} />
  return <HitPanel key={keyOf(hit)} hit={hit} world={world} day={day} detail={detail} colors={colors} onChoose={to.choose} onTalk={to.talk} onTime={to.time} onWatch={to.watch} onClose={to.close} />
}

// What was found in all days that are shown: for some words, of one project or track, or on one site.
export function Found({ rows, query, open, app, state, picked, to }: { rows: Row[]; query: string; open?: Open; app?: string; state?: string; picked?: Rec; to: Ways }) {
  const q = query.toLowerCase(), group = !q && open?.kind === "group" ? open : undefined, site = !q && open?.kind === "site" ? open.host : undefined
  const { unit, tally } = trackOf(group?.key ?? "")
  return (
    <Panel key={site} title={q ? `“${query}”` : site ?? group?.name} color={group && you} big={state ?? rows.length} unit={site ? "次" : group ? unit : "条"} note={site ? app : tally?.(rows.map((r) => r.record))} dated onClose={to.close}>
      {!state && <Records key={group?.key} rows={rows.toReversed()} query={q} named={!group && !site} dated chosen={picked} onChoose={to.choose} onTalk={to.talk} />}
    </Panel>
  )
}
