// What the person said to an agent. Every project has a lane of its own, which also shows the work of its agents.
import { agent } from "../data"
import { track, words, type Rec } from "./track"

export type SaidLine = { ref: string; at: string; device: string; source: string; session: string; title: string | null; cwd: string | null; text: string; role?: string }

// The key is that of the lane which those share that found no room. A project's is "p:<project>".
export const projects = track({ key: "rest", name: "其他项目", unit: "句", shape: "cube" })
export const isProject = (key: string) => key.startsWith("p:")
export const keyOf = (project: string) => `p:${project.toLowerCase()}`
export const projectOf = (cwd: string | null | undefined) => cwd?.split(/[/\\]/).filter(Boolean).at(-1) ?? "未关联目录"

export function saidOf(l: SaidLine): Rec {
  const project = projectOf(l.cwd)
  const text = l.text.replace(/<\/?pasted_content[^>]*>\s*/g, "").trim()
  return {
    id: l.ref, at: Date.parse(l.at), key: keyOf(project), label: project, text,
    talk: `${l.source} ${l.device} ${l.session}`, title: l.title, note: words(l.title, agent(l.source)),
  }
}
