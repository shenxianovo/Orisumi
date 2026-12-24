import { nameOf, recordOf, textOf, track, words, type EventLine, type Who } from "./track"
import { received } from "./x"

type Thing = {
  title?: string | null; author?: Who; text?: string | null; to?: Who; client?: string; business?: string; folder?: string | null; coins?: number | null
  finished?: boolean | null; duration_ms?: number | null; progress_ms?: number | null
}

const self = { key: "bilibili", name: "B站" }
export const bilibili = track({
  ...self, paint: "#ff9fbd", unit: "条", shape: { model: () => "video" },
  reads: { bilibili: ["watch", "coin", "favorite", "comment", "received"] },
  records: (lines: EventLine<Thing>[]) => lines.map((l) => {
    const d = l.data ?? {}, title = d.title ?? l.summary
    switch (l.kind) {
      case "watch": {
        const phone = d.client === "phone"
        const seen = d.finished ? "看完" : d.duration_ms && d.progress_ms ? `看到 ${Math.round((d.progress_ms / d.duration_ms) * 100)}%` : ""
        return recordOf(self, l, title, words(nameOf(d.author), d.business === "article" ? "专栏" : seen, phone && "手机"), { phone })
      }
      case "coin": return recordOf(self, l, title, words(`投币${d.coins ? ` ${d.coins}` : ""}`, nameOf(d.author)))
      case "favorite": return recordOf(self, l, title, words(`收藏${d.folder ? `到 ${d.folder}` : ""}`, nameOf(d.author)))
      case "comment": {
        const to = typeof d.to === "object" ? d.to?.author : undefined
        return recordOf(self, l, d.text || l.summary, words(to ? `回复 ${to}` : "评论", d.title), { of: textOf(d.to) })
      }
      default: return received(self, l)
    }
  }),
})
