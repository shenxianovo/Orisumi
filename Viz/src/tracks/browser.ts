// What a browser keeps, and the pages it opened.
import { hostOf } from "../data"
import { recordOf, track, type EventLine, type Rec } from "./track"

const plain = (of: { key: string; name: string }) => (lines: EventLine[]) => lines.map((l) => recordOf(of, l, l.summary))
const [fetched, kept] = [{ key: "download", name: "下载" }, { key: "bookmark", name: "书签" }]
export const downloads = track({ ...fetched, unit: "条", shape: { model: "fetch" }, reads: { browser: ["download"] }, records: plain(fetched) })
export const bookmarks = track({ ...kept, unit: "条", shape: { model: "mark" }, reads: { browser: ["bookmark_added"] }, records: plain(kept) })

export type Visit = { url?: string | null; browser?: string; title?: string | null }
// There are far too many for a lane. They are asked for one site at a time.
export const visits = track({ key: "visit", name: "访问", unit: "次", shape: { model: "mark" } })
export const visitOf = (l: EventLine<Visit>): Rec => recordOf({ key: visits.key, name: hostOf(l.data?.url ?? "") ?? "" }, l, l.data?.title || l.data?.url || l.summary)
