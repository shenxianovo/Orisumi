// Dates and hours mean the same on both sides: the CLI is asked in the page's own time zone.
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

// Hands over JSON Lines as they arrive: a year of them is over 300 MB, so the caller keeps only what it needs.
export async function each<T>(url: string, take: (line: T) => void, signal?: AbortSignal) {
  const res = await fetch(url, { signal })
  if (!res.ok) throw new Error((await res.json()).error)
  const reader = res.body!.pipeThrough(new TextDecoderStream()).getReader()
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
