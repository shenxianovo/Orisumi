// What a thing is about, whichever day it is seen on: when another day is turned to, the same is looked for there.
import { nameOf } from "./model"
import type { Hit } from "./world"

// The one nearest to that time is meant. Without a time it is the longest sleep, or the highest pulse.
export type Topic = { name: string; title: string; bin?: number }

export function topicOf(hit: Hit): Topic | undefined {
  switch (hit.kind) {
    // One project has a lane of its own on some days, and shares one on others.
    case "record": return { name: `record ${hit.record.key}`, title: hit.lane.key === hit.record.key ? hit.lane.name : hit.record.label, bin: hit.bin }
    case "lane": return { name: `lane ${hit.lane.key}`, title: hit.lane.name, bin: hit.bin }
    case "cell": return { name: `app ${nameOf(hit.cell).toLowerCase()}`, title: nameOf(hit.cell), bin: hit.bin }
    case "rest": return hit.rest.asleep ? { name: "sleep", title: "睡眠" } : { name: "away", title: "离开电脑", bin: hit.bin }
    case "pulse": return { name: "pulse", title: "心率", bin: hit.bin }
    case "pile": return { name: `pile ${hit.pile.app.toLowerCase()}`, title: hit.pile.app }
    case "key": return { name: "keys", title: "键盘" }
  }
}

// Every thing is asked for the part of it that is nearest to the time.
export function nearest({ name, bin = 0 }: Topic, things: ((bin: number) => Hit)[]): Hit | undefined {
  const all = things.map((of) => of(bin)), far = (h: Hit) => ("bin" in h ? Math.abs(h.bin - bin) : 0)
  const find = (name: string) => all.filter((h) => topicOf(h)?.name === name).sort((a, b) => far(a) - far(b))[0]
  const [kind, key] = [name.slice(0, name.indexOf(" ")), name.slice(name.indexOf(" ") + 1)]
  return find(name) ?? (kind === "record" ? find(`lane ${key}`) : kind === "lane" ? find(`record ${key}`) : undefined)
}
