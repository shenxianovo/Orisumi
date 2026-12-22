// Records as a list: the time, whose it is, and the words.
import { Fragment, useEffect, useRef, useState, type ReactNode } from "react"
import { clock, monthDay, weekdayName } from "../data"
import type { Day } from "../range"
import type { Rec } from "../records"

const page = 200

export type Row = { day: Day; record: Rec }

export function Records({ rows, query = "", named, dated, chosen, onChoose }: {
  rows: Row[]; query?: string
  named?: boolean // the rows belong to different projects and sites
  dated?: boolean // and to different days
  chosen?: Rec; onChoose: (row: Row) => void
}) {
  const at = chosen ? rows.findIndex(({ record: r }) => r.key === chosen.key && r.at === chosen.at && r.text === chosen.text) : -1
  const [limit, setLimit] = useState(page)
  const here = useRef<HTMLButtonElement>(null)
  useEffect(() => { here.current?.scrollIntoView({ block: "nearest" }) }, [at])
  if (!rows.length) return <p className="py-3 text-muted">没有记录</p>
  return (
    <div>
      {rows.slice(0, Math.max(limit, at + 20)).map(({ day, record: r }, i) => {
        const prior = rows[i - 1]
        const fresh = dated && prior?.day !== day
        const same = !fresh && !!r.talk && prior?.record.talk === r.talk && prior.record.note === r.note
        return (
          <Fragment key={i}>
            {fresh && <h3 className="wide sticky top-0 z-1 bg-panel pt-3 pb-1 text-[15px]">{monthDay(day.date)}<span className="ml-2 font-sans text-xs font-normal text-muted">{weekdayName(day.date)}</span></h3>}
            <button type="button" ref={i === at ? here : undefined} onClick={() => { if (!String(getSelection())) onChoose({ day, record: r }) }}
              className={`grid w-full scroll-my-10 cursor-pointer grid-cols-[2.9rem_minmax(0,1fr)] gap-x-2 border-l-3 py-1 pl-2 text-left select-text ${i === at ? "border-you bg-well" : "border-transparent hover:bg-well"} ${same ? "" : "mt-1"}`}>
              <time className="text-xs leading-[21px] text-muted" title={r.after ? `${clock(r.after)} 之后，${clock(r.at)} 之前` : undefined}>{clock(r.at)}{r.after && "前"}</time>
              <span className="block min-w-0">
                {!same && (named || r.note) && <span className="block truncate text-xs leading-[21px] text-muted">{named && <b className="mr-2 font-semibold text-ink">{r.label}</b>}<Marked text={r.note} query={query} /></span>}
                {r.of && <span className="block truncate border-l-2 border-line pl-2 text-xs leading-[21px] text-muted" title={r.of}>{r.of}</span>}
                <span className={`wrap-anywhere ${i === at ? "whitespace-pre-line" : "line-clamp-2"}`}><Marked text={i === at ? r.text : around(r.text, query)} query={query} /></span>
                {i === at && r.url && <a href={r.url} target="_blank" rel="noreferrer" onClick={(e) => e.stopPropagation()} className="mt-0.5 inline-block text-xs underline underline-offset-2">打开</a>}
              </span>
            </button>
          </Fragment>
        )
      })}
      {rows.length > limit && <button type="button" className="mt-3 text-muted hover:text-ink" onClick={() => setLimit(limit + page)}>再显示 {Math.min(page, rows.length - limit)} 条，共 {rows.length} 条</button>}
    </div>
  )
}

// A hit past the first two lines would otherwise stay hidden.
function around(text: string, query: string) {
  const at = query ? text.toLowerCase().indexOf(query) : -1
  return at > 70 ? `…${text.slice(at - 25)}` : text
}

function Marked({ text, query }: { text: string; query: string }) {
  if (!query) return text
  const out: ReactNode[] = []
  const low = text.toLowerCase()
  let from = 0
  for (let at = low.indexOf(query); at >= 0; at = low.indexOf(query, from)) {
    out.push(<Fragment key={at}>{text.slice(from, at)}<mark className="bg-you text-black">{text.slice(at, at + query.length)}</mark></Fragment>)
    from = at + query.length
  }
  return <>{out}{text.slice(from)}</>
}
