// Records as a list: the time, whose it is, and the words.
import { Fragment, useEffect, useLayoutEffect, useRef, useState, type CSSProperties, type ReactNode } from "react"
import { clock, monthDay, weekdayName } from "../data"
import type { Day } from "../range"
import { moreOf } from "../tracks/more"
import type { Rec } from "../tracks/track"
import { Reply } from "./talk"

const page = 200

export type Row = { day: Day; record: Rec }

// Lines come out of the rail one after the other, those that are far down all at once.
export const reveal = (i: number, more = "") => (i < 40 ? { className: `reveal ${more}`, style: { "--i": Math.min(i, 14) } as CSSProperties } : { className: more })

export function Records({ rows, query = "", named, untitled, dated, chosen, after = 0, onChoose, onTalk }: {
  rows: Row[]; query?: string
  named?: boolean // the rows belong to different agents and sites
  untitled?: boolean // what they belong to is said above them
  dated?: boolean // and to different days
  after?: number // so many lines have come before these
  chosen?: Rec; onChoose: (row: Row) => void
  onTalk?: (record: Rec) => void
}) {
  const at = chosen ? rows.findIndex(({ record: r }) => r.id === chosen.id) : -1
  const [more, setMore] = useState({ query, n: page })
  const limit = more.query === query ? more.n : page
  const top = useRef<HTMLDivElement>(null)
  const here = useRef<HTMLButtonElement>(null)
  // Another list, or one for other words, starts at its first line.
  useLayoutEffect(() => { top.current?.closest(".list")?.scrollTo(0, 0) }, [query])
  useEffect(() => { here.current?.scrollIntoView({ block: "nearest" }) }, [at])
  // Lines are only drawn out of the rail when the list opens, not when it is cut down to other words.
  const fresh = useRef(true)
  useEffect(() => { const wait = setTimeout(() => (fresh.current = false), 1200); return () => clearTimeout(wait) }, [])
  if (!rows.length) return <p className="py-3 text-muted">没有记录</p>
  const shown = rows.slice(0, Math.max(limit, at + 20))
  const come = (i: number, more: string) => (fresh.current ? reveal(i + after + 1, more) : { className: more })
  const line = ({ day, record: r }: Row, i: number) => {
    const prior = shown[i - 1]
    const More = moreOf(r.key)
    const same = !!r.talk && prior?.day === day && prior.record.talk === r.talk && prior.record.note === r.note
    return (
      <Fragment key={i}>
      <button type="button" ref={i === at ? here : undefined} aria-current={i === at || undefined} onClick={() => { if (!String(getSelection())) onChoose({ day, record: r }) }}
        {...come(i, `grid w-full scroll-my-10 cursor-pointer grid-cols-[2.9rem_minmax(0,1fr)] gap-x-2 border-l-3 border-transparent py-1 pr-1 pl-2 text-left select-text hover:bg-well ${i === at ? "small:border-you" : ""} ${same ? "" : "not-first:mt-4"}`)}>
        <time className="text-xs leading-[21px] text-muted" title={r.after ? `${clock(r.after)} 之后，${clock(r.at)} 之前` : undefined}>{clock(r.at)}{r.after && "前"}</time>
        <span className="block min-w-0">
          {!untitled && !same && (named || r.note) && <span className="block truncate text-xs leading-[21px] text-muted">{named && <b className="mr-2 font-semibold text-ink">{r.label}</b>}<span lang=""><Marked text={r.note} query={query} /></span></span>}
          {r.of && <span lang="" className="block truncate border-l-2 border-line pl-2 text-xs leading-[21px] text-muted" title={r.of}>{r.of}</span>}
          <span lang="" className={`wrap-anywhere ${i === at ? "text-pretty whitespace-pre-line" : "line-clamp-2"}`}><Marked text={i === at ? r.text : around(r.text, query)} query={query} /></span>
        </span>
      </button>
      {i === at && (More || r.url || r.talk && onTalk) && (
        <div className="mb-2 pr-1 pl-[4.05rem]">
          {More && <More record={r} />}
          {r.url && <a href={r.url} target="_blank" rel="noreferrer" className="mark -ml-1.5 block w-fit px-1.5 py-1 text-xs underline underline-offset-2">打开</a>}
          {r.talk && onTalk && <Reply record={r} onTalk={onTalk} />}
        </div>
      )}
      </Fragment>
    )
  }
  // Every day by itself, so that its date stays beside its own lines and no others.
  const starts = dated ? shown.flatMap(({ day }, i) => (shown[i - 1]?.day === day ? [] : [i])) : [0]
  return (
    <div ref={top}>
      {starts.map((a, n) => (
        <section key={n} className={dated ? "dated" : undefined}>
          {dated && <h3 {...come(a, "date")}><span className="wide block text-[15px] leading-5">{monthDay(shown[a].day.date)}</span><span className="block text-xs text-muted">{weekdayName(shown[a].day.date)}</span></h3>}
          <div>{shown.slice(a, starts[n + 1]).map((row, i) => line(row, a + i))}</div>
        </section>
      ))}
      {rows.length > limit && <button type="button" className="mt-3 text-muted hover:text-ink" onClick={() => setMore({ query, n: limit + page })}>再显示 {Math.min(page, rows.length - limit)} 条，共 {rows.length} 条</button>}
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
