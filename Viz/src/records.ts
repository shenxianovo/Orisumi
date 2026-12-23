// Everything the person said, posted, watched or fetched, in one shape: a moment, the thing it belongs to, and its words.
// The CLI decides what each line means (Docs/content/docs/query/events.mdx); here it only gets a place on the page.
import { agent, duration } from "./data"

type Who = { handle?: string | null; name?: string | null; text?: string | null } | null

export type EventLine = {
  ref: string // the row it was read from
  at: string
  end?: string
  device: string
  device_name?: string
  source: string
  kind: string
  summary: string
  guests?: Guest[]
  data?: {
    state?: string
    estimated?: boolean
    while?: string[]
    app?: string | null
    app_id?: string | null
    title?: string | null
    remote?: { device: string; device_name: string | null }
    url?: string | null
    browser?: string
    world_name?: string | null
    players?: number
    player_name?: string
    instance?: string
    value?: { bpm?: number; steps?: number }
    stages?: { at: string; end: string; stage: string }[]
    type?: string
    text?: string | null
    to?: Who & { author?: string | null }
    from?: Who | string
    post?: { text?: string | null } | string | null
    author?: Who | string
    client?: string
    business?: string
    duration_ms?: number | null
    progress_ms?: number | null
    finished?: boolean | null
    coins?: number | null
    after?: string
    folder?: string | null
  }
}

export type SaidLine = { ref: string; at: string; device: string; source: string; session: string; title: string | null; cwd: string | null; text: string; role?: string }

export type Rec = {
  id: string // stays the same when the day is read again
  at: number
  end?: number
  key: string // what it belongs to: "p:<project>" or a source
  label: string
  text: string
  note: string
  of?: string // the words it answers
  after?: number // it happened at some moment between this one and `at`
  talk?: string // one conversation
  title?: string | null
  url?: string | null
  guests?: Guest[]
  phone?: boolean // it was watched on
}

// The sources that get a row of their own, in the page's order.
export const things: Record<string, string> = { x: "X", bilibili: "B站", vrchat: "VRChat", download: "下载", bookmark: "书签", liked: "赞过" }

export const recordKinds = ["room", "player", "download", "bookmark_added", "post", "received", "like", "bookmark", "watch", "coin", "favorite", "comment"]

const name = (who: Who | string | undefined) => (typeof who === "string" ? who : who?.name ?? (who?.handle ? `@${who.handle}` : "")) ?? ""
const words = (...parts: (string | false | null | undefined)[]) => parts.filter(Boolean).join("　")

// Who else was in a room, and when. Some come and go.
type Guest = { name: string; a: number; b: number }
export const together = (guests: Guest[]) => (guests.length ? `和 ${[...new Set(guests.map((g) => g.name))].join("、")}` : "")

export function recordOf(l: EventLine): Rec | undefined {
  const d = l.data ?? {}
  const put = (key: string, note: string, text = l.summary, of?: string | null): Rec =>
    ({ id: `${l.kind} ${l.ref} ${l.at}`, at: Date.parse(l.at), end: l.end ? Date.parse(l.end) : undefined, key, label: things[key], text, note, of: of ?? undefined, after: d.after ? Date.parse(d.after) : undefined, url: d.url })
  const site = l.source === "x" || l.source === "bilibili" ? l.source : undefined
  const post = typeof d.post === "string" ? d.post : d.post?.text
  const body = d.text || l.summary
  switch (l.kind) {
    case "room": {
      const others = together(l.guests ?? []) || (d.players ? `同场 ${d.players} 人` : "")
      return { ...put("vrchat", words(duration(Date.parse(l.end ?? l.at) - Date.parse(l.at)), others), d.world_name ?? l.summary), guests: l.guests }
    }
    case "download": return put("download", "")
    case "bookmark_added": return put("bookmark", "")
    case "post": return put("x", { reply: "回复", quote: "引用", repost: "转帖" }[d.type ?? ""]?.concat(" ", name(d.to)) ?? "", body, d.type === "repost" ? null : d.to?.text)
    case "comment": return put("bilibili", words(d.to?.author ? `回复 ${d.to.author}` : "评论", d.title), body, d.to?.text)
    case "received": return site && put(site, `${{ reply: "收到回复", quote: "被引用" }[d.type ?? ""] ?? "被提到"} ${name(d.from)}`, body, post)
    case "watch": {
      const seen = d.finished ? "看完" : d.duration_ms && d.progress_ms ? `看到 ${Math.round((d.progress_ms / d.duration_ms) * 100)}%` : ""
      const phone = d.client === "phone"
      return { ...put("bilibili", words(name(d.author), d.business === "article" ? "专栏" : seen, phone && "手机"), d.title ?? l.summary), phone }
    }
    case "coin": return put("bilibili", words(`投币${d.coins ? ` ${d.coins}` : ""}`, name(d.author)), d.title ?? l.summary)
    case "favorite": return put("bilibili", words(`收藏${d.folder ? `到 ${d.folder}` : ""}`, name(d.author)), d.title ?? l.summary)
    // Most are only known to have happened between two refreshes, so they get a day and no place on the clock.
    case "like": case "bookmark": return site && put("liked", words(things[site], l.kind === "bookmark" && "书签", name(d.author)), d.title ?? body)
  }
}

// A page that was opened. It has no lane of its own.
export const visitOf = (l: EventLine, host: string): Rec => ({ id: `visit ${l.ref} ${l.at}`, at: Date.parse(l.at), key: "visit", label: host, text: l.data?.title || l.data?.url || l.summary, note: "", url: l.data?.url })

export const projectOf = (cwd: string | null | undefined) => cwd?.split(/[/\\]/).filter(Boolean).at(-1) ?? "未关联目录"

export function saidOf(l: SaidLine): Rec {
  const project = projectOf(l.cwd)
  const text = l.text.replace(/<\/?pasted_content[^>]*>\s*/g, "").trim()
  return {
    id: l.ref, at: Date.parse(l.at), key: `p:${project.toLowerCase()}`, label: project, text,
    talk: `${l.source} ${l.device} ${l.session}`, title: l.title, note: words(l.title, agent(l.source)),
  }
}

export const isProject = (key: string) => key.startsWith("p:")
// Likes belong to a day and not to a moment of it.
export const timed = (r: Rec) => r.key !== "liked"
export const matches = (r: Rec, q: string) => `${r.text}\n${r.note}\n${r.label}`.toLowerCase().includes(q)
