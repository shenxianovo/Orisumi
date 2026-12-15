// Sums over `orisumi events` lines (see Docs/content/docs/query/events.mdx). The CLI fixes what each line means;
// here they are only grouped and added, per device so the device filter needs no new read.

type EventLine = {
  at: string
  end?: string
  device: string
  kind: string
  data?: {
    state?: string
    active_ms?: number
    app?: string | null
    app_id?: string | null
    remote?: { device: string; device_name: string | null }
    url?: string | null
  }
}

export type AppUse = { name: string; ms: number; remoteMs: number }

export type DeviceTally = {
  // Active spans as epoch milliseconds.
  active: [number, number][]
  states: Record<string, number>
  apps: Map<string, AppUse>
  sites: Map<string, number>
}

export type Tally = Map<string, DeviceTally>

// Spread [from, to) over the local weekday-hours it covers: index weekday (Monday first) * 24 + hour. Local is the
// page's time zone, which the page also asks the CLI to use; stepping by local hours follows DST changes.
function spread(hours: Float64Array, from: number, to: number) {
  while (from < to) {
    const d = new Date(from)
    const next = Math.min(to, new Date(d.getFullYear(), d.getMonth(), d.getDate(), d.getHours() + 1).getTime())
    hours[((d.getDay() + 6) % 7) * 24 + d.getHours()] += next - from
    from = next
  }
}

function hostOf(url: string) {
  try {
    return new URL(url).hostname.replace(/^www\./, "")
  } catch {
    return undefined
  }
}

function add(tally: Tally, line: EventLine) {
  let t = tally.get(line.device)
  if (!t) tally.set(line.device, (t = { active: [], states: {}, apps: new Map(), sites: new Map() }))
  const data = line.data ?? {}
  if (line.kind === "presence" && line.end && data.state) {
    t.states[data.state] = (t.states[data.state] ?? 0) + Date.parse(line.end) - Date.parse(line.at)
    if (data.state === "active") t.active.push([Date.parse(line.at), Date.parse(line.end)])
  } else if (line.kind === "attention" && data.active_ms) {
    const key = data.app_id ?? data.app ?? "?"
    const use = t.apps.get(key) ?? { name: (data.app ?? data.app_id ?? "?").replace(/\.exe$/i, ""), ms: 0, remoteMs: 0 }
    if (data.remote) use.remoteMs += data.active_ms
    else use.ms += data.active_ms
    t.apps.set(key, use)
  } else if (line.kind === "visit" && data.url) {
    const host = hostOf(data.url)
    if (host) t.sites.set(host, (t.sites.get(host) ?? 0) + 1)
  }
}

// Read the JSON Lines as they arrive; a year of them is over 100 MB, so lines are summed and dropped.
export async function tallyEvents(from: string, to: string, zone: string, signal?: AbortSignal): Promise<Tally> {
  const params = new URLSearchParams({ from, to, "time-zone": zone })
  for (const kind of ["presence", "attention", "visit"]) params.append("kind", kind)
  const res = await fetch(`/api/events?${params}`, { signal })
  if (!res.ok) throw new Error((await res.json()).error)
  const tally: Tally = new Map()
  const reader = res.body!.pipeThrough(new TextDecoderStream()).getReader()
  let rest = ""
  for (;;) {
    const { done, value } = await reader.read()
    if (done) break
    const lines = (rest + value).split("\n")
    rest = lines.pop()!
    for (const line of lines) if (line) add(tally, JSON.parse(line))
  }
  if (rest) add(tally, JSON.parse(rest))
  return tally
}

// Merge the selected devices. Active hours count once when devices overlap (remote control, two screens at once);
// states are summed per device. The same app on two systems (QQ on macOS and qq.exe) merges by its shown name.
export function pick(tally: Tally, devices: Set<string>) {
  const hours = new Float64Array(7 * 24)
  const spans: [number, number][] = []
  const states: Record<string, number> = {}
  const apps = new Map<string, AppUse>()
  const sites = new Map<string, number>()
  for (const [device, t] of tally) {
    if (!devices.has(device)) continue
    for (const span of t.active) spans.push(span)
    for (const [k, v] of Object.entries(t.states)) states[k] = (states[k] ?? 0) + v
    for (const v of t.apps.values()) {
      const k = v.name.toLowerCase()
      const use = apps.get(k) ?? { name: v.name, ms: 0, remoteMs: 0 }
      use.ms += v.ms
      use.remoteMs += v.remoteMs
      apps.set(k, use)
    }
    for (const [k, v] of t.sites) sites.set(k, (sites.get(k) ?? 0) + v)
  }
  spans.sort((a, b) => a[0] - b[0])
  let [from, to] = spans[0] ?? [0, 0]
  for (const [start, end] of spans.slice(1)) {
    if (start > to) {
      spread(hours, from, to)
      from = start
    }
    to = Math.max(to, end)
  }
  spread(hours, from, to)
  return { hours, states, apps: [...apps.values()], sites: [...sites] }
}
