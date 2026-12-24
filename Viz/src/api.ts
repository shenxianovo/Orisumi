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

// Main views receive only the fields they render. Large app name maps travel in the request body.
export async function get<T>(name: string, params: Record<string, string>, signal?: AbortSignal, body?: unknown): Promise<T> {
  const query = new URLSearchParams({ ...params, "time-zone": zone })
  const res = await fetch(`/api/${name}?${query}`, body === undefined ? { signal } : {
    method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body), signal,
  })
  const data = await res.json()
  if (!res.ok) throw new Error(data.error)
  return data as T
}
