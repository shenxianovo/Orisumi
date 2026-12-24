import { nameOf, recordOf, textOf, track, words, type EventLine, type Who } from "./track"

type Post = { type?: string; text?: string | null; to?: Who; from?: Who; post?: Who }

const self = { key: "x", name: "X" }
export const x = track({
  ...self, paint: "#5cbcf2", unit: "条", shape: { model: () => "post" },
  reads: { x: ["post", "received"] },
  records: (lines: EventLine<Post>[]) => lines.map((l) => (l.kind === "post" ? posted(l) : received(self, l))),
})

function posted(l: EventLine<Post>) {
  const { type = "", to, text } = l.data ?? {}
  const what = { reply: "回复", quote: "引用", repost: "转帖" }[type]
  return recordOf(self, l, text || l.summary, what && `${what} ${nameOf(to)}`, { of: type === "repost" ? undefined : textOf(to) })
}

// Of B站 as well.
export function received(of: { key: string; name: string }, l: EventLine<Post>) {
  const { type = "", from, post, text } = l.data ?? {}
  return recordOf(of, l, text || l.summary, words(`${{ reply: "收到回复", quote: "被引用" }[type] ?? "被提到"} ${nameOf(from)}`), { of: textOf(post) })
}
