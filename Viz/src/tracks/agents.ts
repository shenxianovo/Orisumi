// What the person said to an agent. Every agent has a lane, which also shows the work of its sessions.
import { agent } from "../data"
import { track, words, type Rec } from "./track"

export type SaidLine = { ref: string; at: string; device: string; source: string; session: string; title: string | null; cwd: string | null; text: string; role?: string }

const one = (key: string, paint: string) => track({ key, name: agent(key), paint, unit: "句", shape: "cube" })
export const agents = [one("claude", "#ff5a2b"), one("codex", "#f6f8fa"), one("antigravity", "#d3457e")]
const keys = new Set(agents.map((a) => a.key))
export const isAgent = (key: string) => keys.has(key)

// A session is the same one wherever it is told of. The folder it began in only stands beside its title.
export const sessionOf = (source: string, id: string) => `${source} ${id}`
export const folderOf = (cwd: string | null | undefined) => cwd?.split(/[/\\]/).filter(Boolean).at(-1) ?? ""

export const saidOf = (l: SaidLine): Rec => ({
  id: l.ref, at: Date.parse(l.at), key: l.source, label: agent(l.source), text: l.text.replace(/<\/?pasted_content[^>]*>\s*/g, "").trim(),
  talk: sessionOf(l.source, l.session), title: l.title, note: words(l.title, folderOf(l.cwd)),
})
