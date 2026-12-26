// What the person said to an agent. Every agent has a lane, which also shows the work of its sessions.
import { get } from "../api"
import { agent } from "../data"
import { track, words, type Rec } from "./track"

const one = (key: string, paint: string) => track({ key, name: agent(key), paint, unit: "句", shape: "cube" })
export const agents = [one("claude", "#ff5a2b"), one("codex", "#f6f8fa"), one("chatgpt", "#10a37f"), one("antigravity", "#d3457e")]
const keys = new Set(agents.map((a) => a.key))
export const isAgent = (key: string) => keys.has(key)

export type Message = { id: string; at: number; key: string; talk: string; title: string | null; folder: string; text: string; mine: boolean }

export const messageOf = ({ id, at, key, text, talk, title, folder }: Message): Rec => ({
  id, at, key, label: agent(key), text, talk, title, note: words(title, folder),
})

export async function readMessages(from: string, to: string, signal?: AbortSignal): Promise<Rec[]> {
  return (await get<Message[]>("messages", { from, to }, signal)).map(messageOf)
}
