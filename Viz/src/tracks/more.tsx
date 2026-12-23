// Track components are only needed in the page, never in the worker reading a month.
import { clock } from "../data"
import type { Rec } from "./track"
import { valorant, type Match } from "./valorant"

export const moreOf = (key: string) => key === valorant.key ? Rounds : undefined

// How long each round took.
function Rounds({ record }: { record: Rec }) {
  const { at, more } = record as Rec<Match>
  const list = more!.rounds.map(({ n, end }, i) => ({ n, end, ms: end - (more!.rounds[i - 1]?.end ?? at) }))
  if (!list.length) return null
  const most = Math.max(...list.map((r) => r.ms))
  return (
    <div className="mt-1.5">
      <ul className="flex h-12 items-end gap-px border-b border-ink">
        {list.map(({ n, end, ms }) => <li key={n} title={`第 ${n} 回合　${Math.floor(ms / 60_000)}:${String(Math.floor(ms / 1000) % 60).padStart(2, "0")}　${clock(end)} 结束`} className="grow bg-ink hover:bg-you" style={{ height: `${(ms / most) * 100}%` }} />)}
      </ul>
      <p className="flex justify-between text-[11px] leading-5 text-muted"><span>{list[0].n}</span><span>{list.at(-1)!.n} 回合</span></p>
    </div>
  )
}
