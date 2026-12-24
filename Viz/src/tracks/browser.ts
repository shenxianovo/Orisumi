// What a browser keeps, and the pages it opened.
import { track, words } from "./track"

const [fetched, kept] = ["下载", "书签"]
export const browser = track({
  key: "browser", name: "浏览器", paint: "#16a3a0", unit: "条", shape: { model: (r) => (r.note === kept ? "mark" : "fetch") },
  tally: (records) => words(...[fetched, kept].map((what) => { const n = records.filter((r) => r.note === what).length; return n > 0 && `${what} ${n}` })),
})

// There are far too many for a lane. They are asked for one site at a time.
export const visits = track({ key: "visit", name: "访问", unit: "次", shape: { model: () => "mark" } })
