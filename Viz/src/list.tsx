// Pieces more than one page draws: the table of records, ranked bars, the tooltip.
import { Fragment, useLayoutEffect, useRef, useState, type ReactNode } from "react"
import { clock } from "./data"
import { isProject, type Rec } from "./records"

const page = 400

// A name or a conversation is written once, where it begins.
// In a narrow panel the name shares the line with the note.
export function Records({ records, query = "", label = "column" }: { records: Rec[]; query?: string; label?: "column" | "inline" | "none" }) {
  const [limit, setLimit] = useState(page)
  if (!records.length) return <p className="py-3 text-sm text-muted">没有记录</p>
  return (
    <div>
      {records.slice(0, limit).map((r, i) => {
        const prior = records[i - 1]
        const same = !!r.talk && prior?.talk === r.talk && prior.note === r.note
        return (
          <div key={i} className={`grid gap-x-3 ${label === "column" ? "grid-cols-[2.75rem_7.25rem_minmax(0,1fr)]" : "grid-cols-[2.75rem_minmax(0,1fr)]"} ${same ? "pt-0.5" : i ? "mt-2 border-t border-line pt-2" : ""}`}>
            <time className="text-xs leading-[21px] text-muted" title={r.after ? `${clock(r.after)} 之后，${clock(r.at)} 之前` : undefined}>{clock(r.at)}{r.after && "前"}</time>
            {label === "column" && <b className="truncate text-[13px] leading-[21px] font-semibold" title={r.label}>{prior?.key === r.key ? "" : r.label}</b>}
            <div className="min-w-0">
              {!same && (r.note || label === "inline") && <p className="truncate text-xs leading-[21px] text-muted">{label === "inline" && <b className="mr-2 font-semibold text-ink">{r.label}</b>}<Marked text={r.note} query={query} /></p>}
              {r.of && <p className="truncate border-l-2 border-line pl-2 text-xs leading-[21px] text-muted" title={r.of}>{r.of}</p>}
              <Text text={r.text} query={query} url={isProject(r.key) ? null : r.url} />
            </div>
          </div>
        )
      })}
      {records.length > limit && <button type="button" className="mt-3 text-sm text-accent hover:underline" onClick={() => setLimit(limit + page)}>再显示 {Math.min(page, records.length - limit)} 条，共 {records.length} 条</button>}
    </div>
  )
}

function Text({ text, query, url }: { text: string; query: string; url?: string | null }) {
  const [open, setOpen] = useState(false)
  if (!text) return null
  // A search hit past the first two lines would otherwise stay hidden.
  const at = query ? text.toLowerCase().indexOf(query) : -1
  const cut = !open && at > 80 ? `…${text.slice(at - 30)}` : text
  return (
    <p onClick={() => { if (!String(getSelection())) setOpen(!open) }} className={`cursor-pointer wrap-anywhere ${open ? "whitespace-pre-line" : "line-clamp-2"}`}>
      <Marked text={cut} query={query} />
      {open && url && <a href={url} target="_blank" rel="noreferrer" onClick={(e) => e.stopPropagation()} className="ml-2 text-accent hover:underline">打开</a>}
    </p>
  )
}

function Marked({ text, query }: { text: string; query: string }) {
  if (!query) return text
  const out: ReactNode[] = []
  const low = text.toLowerCase()
  let from = 0
  for (let at = low.indexOf(query); at >= 0; at = low.indexOf(query, from)) {
    out.push(<Fragment key={at}>{text.slice(from, at)}<mark className="bg-[#ffe58a] text-inherit">{text.slice(at, at + query.length)}</mark></Fragment>)
    from = at + query.length
  }
  return <>{out}{text.slice(from)}</>
}

export function Bars({ title, rows }: { title: string; rows: { name: string; value: number; shown: string; color?: string }[] }) {
  const top = Math.max(...rows.map((r) => r.value))
  if (!rows.length) return null
  return (
    <section className="space-y-2">
      <h3 className="text-[13px] font-semibold">{title}</h3>
      <ul className="grid grid-cols-[minmax(0,auto)_minmax(2.5rem,1fr)_auto] items-center gap-x-2.5 gap-y-1 text-[13px]">
        {rows.map((r) => (
          <li key={r.name} className="contents">
            <span className="max-w-32 truncate" title={r.name}>{r.name}</span>
            <i className="h-2.5 rounded-r-[3px]" style={{ width: `${(r.value / top) * 100}%`, background: r.color ?? "var(--app-other)" }} />
            <span className="text-right text-xs text-muted">{r.shown}</span>
          </li>
        ))}
      </ul>
    </section>
  )
}

// Follows the pointer, and turns away from the window's right and lower edge.
export function Tip({ at, children }: { at: { x: number; y: number } | null; children: ReactNode }) {
  const ref = useRef<HTMLDivElement>(null)
  useLayoutEffect(() => {
    if (!at || !ref.current) return
    const { offsetWidth: w, offsetHeight: h } = ref.current
    ref.current.style.left = `${Math.min(innerWidth - w - 10, at.x + 14)}px`
    ref.current.style.top = `${at.y + 18 + h > innerHeight - 10 ? at.y - h - 12 : at.y + 18}px`
  })
  return at && <div ref={ref} className="pointer-events-none fixed z-20 max-w-xs space-y-0.5 rounded-md bg-ink px-2.5 py-1.5 text-xs leading-relaxed text-ground">{children}</div>
}

export function Search({ value, onChange, placeholder }: { value: string; onChange: (value: string) => void; placeholder: string }) {
  return <input type="search" value={value} placeholder={placeholder} aria-label={placeholder} onChange={(e) => onChange(e.target.value)}
    className="w-60 rounded-control border border-line bg-ground px-2.5 py-1 text-sm" />
}

export const Failed = ({ error }: { error: Error }) => <p className="rounded-control bg-red-50 p-3 text-sm text-red-700">读取失败：{error.message}</p>

export function useWidth<T extends HTMLElement>() {
  const ref = useRef<T>(null)
  const [width, setWidth] = useState(0)
  useLayoutEffect(() => {
    const watch = new ResizeObserver(([e]) => setWidth(e.contentRect.width))
    watch.observe(ref.current!)
    return () => watch.disconnect()
  }, [])
  return [ref, width] as const
}
