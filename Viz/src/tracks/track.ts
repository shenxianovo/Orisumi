// What a track is: one source of things a person did, from the lines it is read from to how they stand on the day.
// Everything the page has to know about a source is in its own file here. The rest of the page asks its track.

// A line of `orisumi events`. What else `data` holds is up to its source and kind.
export type EventLine<D = object> = {
  ref: string // the row it was read from
  at: string
  end?: string
  device: string
  device_name?: string
  source: string
  kind: string
  summary: string
  data?: D & { after?: string; url?: string | null }
}

// Anything the person said, posted, watched or played, in one shape: a moment, the thing it belongs to, and its words.
export type Rec<M = unknown> = {
  id: string // stays the same when the day is read again
  at: number
  end?: number
  key: string // the lane it belongs to
  label: string
  text: string
  note: string
  of?: string // the words it answers
  after?: number // it happened at some moment between this one and `at`
  talk?: string // one conversation
  title?: string | null
  url?: string | null
  phone?: boolean // it was watched on
  more?: M // what only its own track knows to tell
}

// How one of them stands on its lane: a yellow cube, a small model, or a block as long as it took.
export type Shape<M> = "cube" | { model: (r: Rec<M>) => string } | { block: (r: Rec<M>) => Block }
export type Block = {
  tint: string
  glass?: boolean // it is a place one was in, and not a thing
  names: string[] // the longest that fits is written on it
  cuts?: number[] // moments at which it is cut into pieces
}

// `M` is what its records carry in `more`.
export type Track<M = unknown> = {
  key: string // of one with a lane: the source it is read from
  name: string
  paint?: string // that source has the same one wherever it is shown
  unit: string // what one of them is counted as
  // The kinds it is made from, by source.
  reads?: Record<string, string[]>
  records?: (lines: EventLine<never>[]) => Rec<M>[]
  // What is told of one that goes on past six, in each of the two days. Without this it belongs to the day it began on.
  part?: (r: Rec<M>) => Rec<M>
  shape: Shape<M> // of one on its lane
  untimed?: boolean // only the day is known, so it has no lane
  tally?: (records: Rec<M>[]) => string // what stands beside their number
  // The app it goes on in, whose window does not say what.
  app?: { name: RegExp; says: (r: Rec<M>, ms: number) => string }
}
// They are kept in one list, where nothing is known of `M`. Each gets only records it made itself.
export const track = <M,>(t: Track<M>) => t as unknown as Track

export const words = (...parts: (string | false | null | undefined)[]) => parts.filter(Boolean).join("　")

export const recordOf = <M,>({ key, name }: Pick<Track, "key" | "name">, l: EventLine, text: string, note = "", more: Partial<Rec<M>> = {}): Rec<M> => ({
  id: `${l.kind} ${l.ref} ${l.at}`, at: Date.parse(l.at), key, label: name, text, note, after: l.data?.after ? Date.parse(l.data.after) : undefined, url: l.data?.url, ...more,
})

// The other one of a post, a reply or a video.
export type Who = { handle?: string | null; name?: string | null; text?: string | null; author?: string | null } | string | null
export const nameOf = (who: Who | undefined) => (typeof who === "string" ? who : who?.name ?? (who?.handle ? `@${who.handle}` : "")) ?? ""
export const textOf = (post: Who | undefined) => (typeof post === "string" ? post : post?.text) ?? undefined

export const matches = (r: Rec, q: string) => `${r.text}\n${r.note}\n${r.label}`.toLowerCase().includes(q)
