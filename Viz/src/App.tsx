import { createAgent, registerTools } from "@ui-sdk/react/agent"
import { useEffect, useMemo, useState } from "react"
import { ActivityCalendar } from "./calendar"
import { Choice, Flag, Pressable } from "./components/ui/controls"
import { addDays, cells, dateRange, devicesOf, formatValue, metrics, today, type Metric, type OverviewRow } from "./data"
import { CoverageBand, DayDetail, Stats, Trend } from "./panels"

// Agents read the page's controls and calendar through the bridge; the browser's own agent gets tools when it offers WebMCP.
const agent = createAgent()
if ("modelContext" in document) registerTools(agent, { allow: () => true })

type Inventory = { devices: { sources: { kinds: { times: { field: string; min: string }[] }[] }[] }[] }

async function lines<T>(url: string): Promise<T[]> {
  const res = await fetch(url)
  const text = await res.text()
  if (!res.ok) throw new Error(JSON.parse(text).error)
  return text.split("\n").filter(Boolean).map((l) => JSON.parse(l) as T)
}

function rangeOf(key: string): [string, string] {
  const end = today()
  return key === "recent" ? [addDays(end, -29), end] : [`${key}-01-01`, key === end.slice(0, 4) ? end : `${key}-12-31`]
}

export function App() {
  const [years, setYears] = useState<string[]>([])
  // The view is kept in the URL so it can be bookmarked or opened directly.
  const initial = new URLSearchParams(location.search)
  const [range, setRange] = useState(initial.get("range") ?? "recent")
  const [rows, setRows] = useState<OverviewRow[] | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [metric, setMetric] = useState<Metric>((initial.get("metric") as Metric | null) ?? "prompts")
  const [hidden, setHidden] = useState<Set<string>>(new Set())
  const [selected, setSelected] = useState<string | null>(initial.get("day"))
  const [folded, setFolded] = useState(true)
  const [reload, setReload] = useState(0)

  useEffect(() => {
    fetch("/api/overview").then((r) => r.json() as Promise<Inventory>).then((inv) => {
      const first = inv.devices.flatMap((d) => d.sources.flatMap((s) => s.kinds.flatMap((k) => k.times.map((t) => t.min))))
        .filter((t) => t >= "2000").sort()[0]
      const from = Number((first ?? today()).slice(0, 4))
      const to = Number(today().slice(0, 4))
      setYears(Array.from({ length: to - from + 1 }, (_, i) => String(to - i)))
    }, (e: Error) => setError(e.message))
  }, [reload])

  useEffect(() => {
    const params = new URLSearchParams({ range, metric, ...(selected ? { day: selected } : {}) })
    history.replaceState(null, "", `?${params}`)
  }, [range, metric, selected])

  useEffect(() => {
    const [from, to] = rangeOf(range)
    setRows(null)
    lines<OverviewRow>(`/api/overview?from=${from}&to=${to}`).then(setRows, (e: Error) => setError(e.message))
  }, [range, reload])

  const [from, to] = rangeOf(range)
  const all = useMemo(() => (rows ? devicesOf(rows) : []), [rows])
  const shown = useMemo(() => new Set(all.filter((d) => !hidden.has(d.key)).map((d) => d.key)), [all, hidden])
  const values = useMemo(() => (rows ? cells(rows, metric, shown, dateRange(from, to)) : new Map()), [rows, metric, shown, from, to])
  const spec = metrics[metric]
  const describe = (c: { date: string; state: string; value: number }) =>
    c.state === "observed" ? `${c.date} ${spec.label} ${formatValue(c.value, spec.unit)}`
      : c.state === "clue" ? `${c.date} 还没采集${spec.label}，有其他记录` : `${c.date} 没有记录`

  async function refresh() {
    await fetch("/api/refresh", { method: "POST" })
    setReload((n) => n + 1)
  }

  return (
    <main className="mx-auto max-w-5xl space-y-6 p-6 text-stone-900">
      <header className="flex flex-wrap items-center gap-3">
        <h1 className="mr-auto text-xl font-semibold">Orisumi</h1>
        <Choice label="时间范围" value={range} onChange={(v) => { setRange(v); setSelected(null) }}
          options={[{ value: "recent", label: "近 30 天" }, ...years.map((y) => ({ value: y, label: y }))]} />
        <button type="button" onClick={refresh} className="rounded-md border border-stone-200 px-2.5 py-1 text-sm">刷新</button>
      </header>
      {error && <p className="rounded bg-red-50 p-3 text-sm text-red-700">读取失败：{error}</p>}
      {!rows ? <p className="text-sm text-stone-500">正在读取 {from} 到 {to}…</p> : (
        <>
          <section className="flex flex-wrap items-center gap-2">
            <span className="text-sm text-stone-500">设备</span>
            {all.map((d) => (
              <Pressable key={d.key} label={d.name} pressed={!hidden.has(d.key)}
                onChange={(on) => setHidden((h) => { const n = new Set(h); if (on) n.delete(d.key); else n.add(d.key); return n })} />
            ))}
          </section>
          <section className="space-y-3">
            <Choice label="年历指标" value={metric} onChange={setMetric}
              options={(Object.keys(metrics) as Metric[]).map((m) => ({ value: m, label: metrics[m].label }))} />
            <CoverageBand rows={rows} from={from} to={to} devices={shown} />
            <ActivityCalendar label={`${spec.label}年历`} from={from} to={to} values={values} describe={describe}
              selected={selected} onSelectedChange={setSelected} />
            <p className="text-xs text-stone-500">斜线：还没采集这一项；带点：这项还没采集，但那天有别的记录；灰：采了，为 0。</p>
          </section>
          {selected && <DayDetail date={selected} rows={rows} />}
          <section className="space-y-2">
            <div className="flex items-center gap-4">
              <h2 className="font-medium">每天的活跃与 idle</h2>
              <Flag label="长 idle 折叠" checked={folded} onChange={setFolded} />
            </div>
            <Trend rows={rows} devices={shown} folded={folded} selected={selected} onSelect={setSelected} />
          </section>
          <section className="space-y-2">
            <h2 className="font-medium">统计</h2>
            <Stats rows={rows} devices={shown} onSelect={setSelected} />
          </section>
        </>
      )}
    </main>
  )
}
