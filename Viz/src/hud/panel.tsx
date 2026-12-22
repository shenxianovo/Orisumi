// What a click opens: the records of a lane, the windows of an app, or everything that was found.
import type { ReactNode } from "react"
import { clock, duration } from "../data"
import type { Day } from "../range"
import { isProject, type Rec } from "../records"
import { nameOf, type Detail } from "../world/model"
import { you, day as tone, type Colors } from "../world/paint"
import type { Hit, World } from "../world/world"
import { IconButton } from "./icons"
import { Records, type Row } from "./records"

export function Panel({ title, color, note, children, onClose }: { title: ReactNode; color?: string; note?: ReactNode; children: ReactNode; onClose: () => void }) {
  return (
    <aside className="absolute top-20 right-8 bottom-32 flex w-96 flex-col bg-panel text-[13px] small:inset-x-0 small:top-1/2 small:bottom-0 small:w-auto">
      <header className="flex items-center gap-2 border-b border-line py-2 pr-2 pl-4">
        {color && <i className="size-2.5 shrink-0 ring-1 ring-edge" style={{ background: color }} />}
        <h2 className="min-w-0 truncate text-[15px] font-semibold">{title}</h2>
        {note && <span className="shrink-0 text-xs text-muted">{note}</span>}
        <IconButton icon="close" label="关闭" className="ml-auto p-1.5" onClick={onClose} />
      </header>
      <div className="min-h-0 grow overflow-y-auto px-2.5 pb-4">{children}</div>
    </aside>
  )
}

type Props = { world: World; day: Day; detail: Detail | undefined; colors: Colors; onChoose: (row: Row) => void; onClose: () => void }

export function HitPanel({ hit, world, day, detail, colors, onChoose, onClose }: Props & { hit: Hit }) {
  if (hit.kind === "record" || hit.kind === "lane") {
    const { lane } = hit
    const mine = isProject(lane.key) || lane.key === "rest"
    return (
      <Panel title={lane.name} color={mine ? you : undefined} note={`${lane.records.length} ${mine ? "句" : "条"}`} onClose={onClose}>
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
  const rows = [...titles].filter(([, ms]) => ms >= 5000).sort((x, y) => y[1] - x[1])
  const said = day.records.filter((r) => isProject(r.key) && r.at >= a && r.at < b)
  return (
    <Panel title={nameOf(cell)} color={colors.get(cell.app.toLowerCase()) ?? tone.other} note={`${clock(a)}–${clock(b)}`} onClose={onClose}>
      <ul className="pt-1.5">
        {rows.slice(0, 60).map(([title, ms]) => (
          <li key={title} className="flex items-baseline gap-3 px-1.5 py-1">
            <span className="line-clamp-2 min-w-0 grow wrap-anywhere">{title}</span>
            <span className="shrink-0 text-xs text-muted">{duration(ms)}</span>
          </li>
        ))}
      </ul>
      {said.length > 0 && <div className="mt-2 border-t border-line"><Records key={a} rows={said.map((record) => ({ day, record }))} named onChoose={onChoose} /></div>}
    </Panel>
  )
}

export const rowsOf = (days: Day[], keep: (r: Rec) => boolean): Row[] => days.flatMap((day) => day.records.filter(keep).map((record) => ({ day, record })))
