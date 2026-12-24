// What a browser keeps, and the pages it opened.
import { hostOf } from "../data"
import { recordOf, track, words, type EventLine, type Rec } from "./track"

const self = { key: "browser", name: "浏览器" }
const [fetched, kept] = ["下载", "书签"]
export const browser = track({
  ...self, paint: "#16a3a0", unit: "条", shape: { model: (r) => (r.note === kept ? "mark" : "fetch") },
  reads: { browser: ["download", "bookmark_added"] },
  records: (lines: EventLine[]) => lines.map((l) => recordOf(self, l, l.summary, l.kind === "download" ? fetched : kept)),
  tally: (records) => words(...[fetched, kept].map((what) => { const n = records.filter((r) => r.note === what).length; return n > 0 && `${what} ${n}` })),
})

export type Visit = { url?: string | null; browser?: string; title?: string | null }
// There are far too many for a lane. They are asked for one site at a time.
export const visits = track({ key: "visit", name: "访问", unit: "次", shape: { model: () => "mark" } })
export const visitOf = (l: EventLine<Visit>): Rec => recordOf({ key: visits.key, name: hostOf(l.data?.url ?? "") ?? "" }, l, l.data?.title || l.data?.url || l.summary)
