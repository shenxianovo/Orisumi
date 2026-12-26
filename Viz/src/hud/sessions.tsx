// The sessions of one agent on a day: what was said in each, and below them those that others had sent out.
import { useEffect, useRef } from "react"
import { clock } from "../data"
import type { Day } from "../range"
import type { Rec } from "../tracks/track"
import { callsIn, type Lane, type Session } from "../world/model"
import type { World } from "../world/world"
import { Records, reveal, type Row } from "./records"

export const did = (s: Session) => [s.records.length && `${s.records.length} 句`, s.calls.size && `工具调用 ${callsIn(s).toLocaleString("en")} 次`, s.folder !== s.title && s.folder].filter(Boolean).join("　")

export function Sessions({ world, day, lane, chosen, record, onSession, onChoose, onTalk }: { world: World; day: Day; lane: Lane; chosen?: string; record?: Rec; onSession: (s: Session) => void; onChoose: (row: Row) => void; onTalk: (record: Rec) => void }) {
  const here = useRef<HTMLButtonElement>(null)
  useEffect(() => { here.current?.scrollIntoView({ block: "nearest" }) }, [chosen])
  const [own, sent] = [false, true].map((sent) => lane.sessions.filter((s) => s.sent === sent))
  const line = (s: Session, i: number) => (
    <button key={s.id} type="button" ref={s.id === chosen ? here : undefined} aria-current={s.id === chosen || undefined} onClick={() => onSession(s)} {...reveal(i + 1, `mark block w-full scroll-my-10 px-1.5 py-1 text-left ${s.id === chosen ? "resting" : ""}`)}>
      <span className="flex items-baseline gap-4">
        <b lang="" className="min-w-0 grow truncate font-semibold">{s.title}</b>
        <span className="shrink-0 text-xs text-muted">{clock(world.timeAt(s.bins[0]))}–{clock(world.timeAt(s.bins.at(-1)! + 1))}</span>
      </span>
      <span className="block truncate text-xs leading-[21px] text-muted">{did(s)}</span>
    </button>
  )
  return (
    <div className="-ml-1.5">
      {own.map((s, i) => (
        <section key={s.id} className="mb-3">
          {line(s, i)}
          {s.records.length > 0 && <Records rows={s.records.map((record) => ({ day, record }))} untitled after={i + 1} chosen={record} onChoose={onChoose} onTalk={onTalk} />}
        </section>
      ))}
      {sent.length > 0 && <h3 {...reveal(own.length + 1, `px-1.5 pb-1 text-xs text-muted ${own.length ? "pt-3" : ""}`)}>派来的 {sent.length} 个</h3>}
      {sent.map((s, i) => line(s, own.length + i))}
    </div>
  )
}
