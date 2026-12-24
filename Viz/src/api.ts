// Dates and hours mean the same on both sides: the server is asked in the page's own time zone.
export const zone = Intl.DateTimeFormat().resolvedOptions().timeZone

export async function read(url: string, signal?: AbortSignal): Promise<string> {
  const res = await fetch(url, { signal })
  const text = await res.text()
  if (!res.ok) throw new Error(JSON.parse(text).error)
  return text
}

// Windows FILETIME and the like do not fit a JavaScript number: keep their digits as text.
const exact = (_: string, value: unknown, context?: { source?: string }) =>
  typeof value === "number" && !Number.isSafeInteger(value) && /^-?\d+$/.test(context?.source ?? "") ? context!.source : value

export const lines = <T>(text: string) => text.split("\n").filter(Boolean).map((l) => JSON.parse(l, exact) as T)

export type EventStream = NonNullable<Response["body"]>

export async function eventStream(url: string, signal?: AbortSignal, view?: "timeline"): Promise<EventStream> {
  const res = await fetch(url, { signal, headers: view && { "X-Orisumi-View": view } })
  if (!res.ok) throw new Error((await res.json()).error)
  return res.body!
}

export async function each<T>(url: string, take: (line: T) => void, signal?: AbortSignal, view?: "timeline") {
  return consume(await eventStream(url, signal, view), take)
}

// Hand over JSON Lines as they arrive so a whole month never has to fit in one string.
export async function consume<T>(body: EventStream, take: (line: T) => void) {
  const reader = body.pipeThrough(new TextDecoderStream()).getReader()
  let rest = ""
  for (;;) {
    const { done, value } = await reader.read()
    if (done) break
    const parts = (rest + value).split("\n")
    rest = parts.pop()!
    for (const part of parts) if (part) take(JSON.parse(part))
  }
  if (rest) take(JSON.parse(rest))
}
