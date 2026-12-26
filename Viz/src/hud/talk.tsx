// A conversation: what was said to an agent and what it answered, from the first word to the last.
import { useQuery } from "@tanstack/react-query"
import { useLayoutEffect, useRef, useState } from "react"
import { get } from "../api"
import { agent, clock, dayOf, monthDay } from "../data"
import { messageOf, type Message } from "../tracks/agents"
import type { Rec } from "../tracks/track"
import { you } from "../world/paint"
import { Panel } from "./panel"
import { reveal } from "./records"

export type Turn = { mine: boolean; record: Rec; by: string }

// All of it at once: the longest takes about a third of a second. A sentence that is not in it yet was said since.
export const useTalk = (record: Rec | undefined) => useQuery<Turn[]>({
  queryKey: ["talk", record?.talk], enabled: !!record?.talk, staleTime: ({ state }) => state.data?.some((t) => t.record.id === record!.id) ? 60_000 : 0,
  queryFn: async ({ signal }) => (await get<Message[]>("conversation", { ref: record!.id }, signal))
    .map((m): Turn => ({ mine: m.mine, record: messageOf(m), by: agent(m.key) })),
})

// Headings, links, emphasis, code marks and the lines of a table are for a page that sets them.
const plain = (text: string) => text.replace(/^[ \t]*\|[-:| \t]+\|[ \t]*\n?/gm, "").replace(/^[ \t]*\|[ \t]*(.*?)[ \t]*\|[ \t]*$/gm, (_, row: string) => row.replace(/[ \t]*\|[ \t]*/g, "　")).replace(/^#{1,6}[ \t]+/gm, "").replace(/\[([^\]\n]+)\]\([^)\s]+\)/g, "$1").replace(/\*\*|`/g, "")

// An answer that is read in full. A heading stands nearer to what it heads than to what came before, and what wraps in a list stays behind its mark.
function Answer({ text }: { text: string }) {
  let code = false, before: "" | "head" | "item" | "text" = "", blank = false
  return text.split("\n").map((line, i) => {
    if (/^\s*```/.test(line)) { code = !code; return null }
    if (!line.trim() || (!code && /^\s*-{3,}\s*$/.test(line))) { blank = true; return null }
    const head = !code && /^\s*(#{1,6}\s|\*\*[^*]+\*\*[：:]?\s*$)/.test(line)
    const [, mark, rest] = (!code && !head && /^\s*([-*+]|\d+\.)\s+(.*)$/.exec(line)) || [undefined, undefined, line]
    const said = code ? line : plain(rest)
    if (!said.trim()) return null
    const gap = !before ? "" : head ? "mt-5" : before === "head" ? "mt-1" : mark && before === "item" ? "mt-1" : blank ? "mt-2.5" : ""
    before = head ? "head" : mark ? "item" : "text"; blank = false
    return <span key={i} className={`${mark ? "flex gap-2" : "block"} ${gap} ${head ? "font-semibold" : ""} ${code ? "font-mono text-xs leading-[21px] whitespace-pre-wrap" : ""}`}>{mark ? <><span className="shrink-0 text-muted">{mark.length > 1 ? mark : "–"}</span><span className="min-w-0">{said}</span></> : said}</span>
  })
}

// What came back, below the sentence that is open. It leads to all of the conversation.
export function Reply({ record, onTalk }: { record: Rec; onTalk: (record: Rec) => void }) {
  const { data, error, isPending } = useTalk(record)
  const at = data?.findIndex((t) => t.record.id === record.id) ?? -1
  const next = at < 0 ? undefined : data![at + 1]
  // Between two sentences there may be many answers; the last one is the result.
  const stop = data?.findIndex((t, i) => i > at && t.mine) ?? -1
  const answer = next && !next.mine ? data!.slice(at + 1, stop < 0 ? undefined : stop).at(-1) : undefined
  return (
    <button type="button" onClick={() => onTalk(record)} className="mark mt-1.5 block w-full border-l-2 border-line py-0.5 pr-1 pl-2 text-left text-muted">
      {isPending ? "…" : error && "读取失败"}
      {answer && <span lang="" className="line-clamp-4 wrap-anywhere">{plain(answer.record.text)}</span>}
      <span className="block text-xs leading-[21px] text-ink">对话 ›</span>
    </button>
  )
}

export function Talk({ record, onChoose, onBack, onClose }: { record: Rec; onChoose: (record: Rec) => void; onBack?: () => void; onClose: () => void }) {
  const { data = [], error, isPending } = useTalk(record)
  const [open, setOpen] = useState<string>() // an answer that is read in full
  const here = useRef<HTMLButtonElement>(null)
  useLayoutEffect(() => { here.current?.scrollIntoView({ block: "center" }) }, [data.length > 0])
  const said = data.filter((t) => t.mine).length
  const by = data[0]?.by
  return (
    <Panel title={record.title ?? record.label} color={you} big={isPending ? "…" : said} unit="句" note={data.length ? `${by} 回了 ${data.length - said} 条` : undefined} below={record.label} onBack={onBack} onClose={onClose}>
      {error && <p className="text-pulse">读取失败：{error.message}</p>}
      {data.map((t, i) => {
        const day = dayOf(t.record.at), on = t.record.id === record.id
        return (
          <div key={t.record.id} {...reveal(i + 1)}>
            {(i === 0 || dayOf(data[i - 1].record.at) !== day) && <p className={`wide text-[13px] leading-6 ${i ? "mt-3" : ""}`}>{monthDay(day)}</p>}
            <button ref={on ? here : undefined} type="button" aria-current={on || undefined} aria-expanded={t.mine ? undefined : open === t.record.id}
              onClick={() => { if (String(getSelection())) return; if (t.mine) onChoose(t.record); else setOpen(open === t.record.id ? undefined : t.record.id) }}
              className={`grid w-full cursor-pointer grid-cols-[2.9rem_minmax(0,1fr)] gap-x-2 py-1 pr-1 pl-2 text-left select-text hover:bg-well ${t.mine ? "mt-2" : "text-muted"}`}>
              <time className="text-xs leading-[21px] text-muted">{i && clock(data[i - 1].record.at) === clock(t.record.at) ? "" : clock(t.record.at)}</time>
              <span lang="" className={`border-l-3 pl-2 wrap-anywhere whitespace-pre-line ${t.mine ? "border-you" : `border-line ${open === t.record.id ? "text-sm leading-[23px] text-pretty text-ink" : "line-clamp-3"}`}`}>{t.mine ? t.record.text : open === t.record.id ? <Answer text={t.record.text} /> : plain(t.record.text)}</span>
            </button>
          </div>
        )
      })}
    </Panel>
  )
}
