// What was liked, and on X also what was bookmarked.
import { nameOf, recordOf, track, words, type EventLine, type Who } from "./track"

const sites: Record<string, string> = { x: "X", bilibili: "B站" }
const self = { key: "liked", name: "赞过" }
// Most are only known to have happened between two refreshes, so they get a day and no place on the clock.
export const liked = track({
  ...self, unit: "条", shape: { model: () => "mark" }, untimed: true,
  reads: { x: ["like", "bookmark"], bilibili: ["like", "bookmark"] },
  records: (lines: EventLine<{ title?: string | null; text?: string | null; author?: Who }>[]) =>
    lines.map((l) => recordOf(self, l, l.data?.title ?? (l.data?.text || l.summary), words(sites[l.source], l.kind === "bookmark" && "书签", nameOf(l.data?.author)))),
})
