import { createAgent, registerTools } from "@ui-sdk/react/agent"
import { useEffect, useMemo, useRef, useState } from "react"
import { ActivityCalendar } from "./calendar"
import { Choice, Flag, Pressable } from "./components/ui/controls"
import {
  addDays, cells, dateRange, devicesOf, formatValue, held, metrics, startOf, today,
  type Inventory, type Metric, type OverviewRow,
} from "./data"
import { CoverageBand, DayDetail, Stats, Trend } from "./panels"

// Agents read the page's controls and calendar through the bridge; the browser's own agent gets tools when it offers WebMCP.
const agent = createAgent()
if ("modelContext" in document) registerTools(agent, { allow: () => true })

async function read(url: string): Promise<string> {
  const res = await fetch(url)
  const text = await res.text()
  if (!res.ok) throw new Error(JSON.parse(text).error)
  return text
}

function rangeOf(key: string): [string, string] {
  const end = today()
  return key === "recent" ? [addDays(end, -29), end] : [`${key}-01-01`, key === end.slice(0, 4) ? end : `${key}-12-31`]
}

export function App() {
  // The view is kept in the URL so it can be bookmarked or opened directly.
  const initial = new URLSearchParams(location.search)
  const [inventory, setInventory] = useState<Inventory | null>(null)
  const asked = initial.get("range") ?? ""
  const [range, setRange] = useState(/^\d{4}$/.test(asked) ? asked : "recent")
  const [rows, setRows] = useState<OverviewRow[] | null>(null)
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState<string | null>(null)
  const [metric, setMetric] = useState<Metric>(() => {
    const m = initial.get("metric")
    return m !== null && m in metrics ? (m as Metric) : "active"
  })
  const [hidden, setHidden] = useState<Set<string>>(new Set())
  const [selected, setSelected] = useState<string | null>(() => {
    const d = initial.get("day")
    return d && /^\d{4}-\d{2}-\d{2}$/.test(d) && !Number.isNaN(Date.parse(d)) ? d : null
  })
  const [folded, setFolded] = useState(true)
  const [reload, setReload] = useState(0)
  const detail = useRef<HTMLElement>(null)

  useEffect(() => {
    const params = new URLSearchParams({ range, metric, ...(selected ? { day: selected } : {}) })
    history.replaceState(null, "", `?${params}`)
  }, [range, metric, selected])

  useEffect(() => {
    read("/api/overview").then((t) => setInventory(JSON.parse(t)), (e: Error) => setError(e.message))
  }, [reload])

  useEffect(() => {
    const [from, to] = rangeOf(range)
    setLoading(true)
    read(`/api/overview?from=${from}&to=${to}`)
      .then((t) => setRows(t.split("\n").filter(Boolean).map((l) => JSON.parse(l) as OverviewRow)), (e: Error) => setError(e.message))
      .finally(() => setLoading(false))
  }, [range, reload])

  useEffect(() => {
    if (selected) detail.current?.scrollIntoView({ behavior: "smooth", block: "nearest" })
  }, [selected])

  const [from, to] = rangeOf(range)
  const devices = useMemo(() => (inventory ? devicesOf(inventory) : []), [inventory])
  const names = useMemo(() => new Map(devices.map((d) => [d.key, d])), [devices])
  const shown = useMemo(() => new Set(devices.filter((d) => !hidden.has(d.key)).map((d) => d.key)), [devices, hidden])
  const start = useMemo(() => (inventory ? startOf(inventory, metric, shown) : undefined), [inventory, metric, shown])
  const values = useMemo(() => (rows ? cells(rows, metric, shown, dateRange(from, to), start) : new Map()), [rows, metric, shown, from, to, start])
  const years = useMemo(() => {
    const first = inventory ? startOf(inventory, "saved", new Set(devices.map((d) => d.key))) : undefined
    const last = Number(today().slice(0, 4))
    return Array.from({ length: last - Number((first ?? today()).slice(0, 4)) + 1 }, (_, i) => String(last - i))
  }, [inventory, devices])
  const spec = metrics[metric]
  const describe = (c: { date: string; state: string; value: number }) =>
    c.state === "observed" ? `${c.date} · ${spec.label}：${formatValue(c.value, spec.unit)}`
      : c.state === "clue" ? `${c.date} · ${spec.label}未采集（当天有：${rows ? held(rows, c.date, shown) : ""}）`
        : `${c.date} · 没有任何记录`
  const hasDesktop = !!rows?.some((r) => r.desktop && shown.has(r.device))

  async function refresh() {
    await fetch("/api/refresh", { method: "POST" })
    setReload((n) => n + 1)
  }

  return (
    <main className="mx-auto max-w-5xl space-y-6 p-6 text-stone-900">
      <header className="flex flex-wrap items-center gap-3">
        <h1 className="text-xl font-semibold">Orisumi</h1>
        <span className="mr-auto text-sm text-stone-500">
          {from} 至 {to}（{dateRange(from, to).length} 天）{loading && " · 读取中…"}
        </span>
        <Choice label="时间范围" value={range} onChange={(v) => { setRange(v); setSelected(null) }}
          options={[{ value: "recent", label: "近 30 天" }, ...years.map((y) => ({ value: y, label: y }))]} />
        <button type="button" onClick={refresh} className="rounded-md border border-stone-200 px-2.5 py-1 text-sm hover:border-stone-400">刷新</button>
      </header>
      {error && <p className="rounded bg-red-50 p-3 text-sm text-red-700">读取失败：{error}</p>}
      {rows && inventory && (
        <div className={loading ? "opacity-50 transition-opacity" : "transition-opacity"}>
          <div className="space-y-6">
            <section className="flex flex-wrap items-center gap-2">
              <span className="text-sm text-stone-500">设备</span>
              {devices.map((d) => (
                <Pressable key={d.key} label={d.thisHost ? `${d.short} · 本机` : d.short} title={d.name} pressed={!hidden.has(d.key)}
                  onChange={(on) => setHidden((h) => { const n = new Set(h); if (on) n.delete(d.key); else n.add(d.key); return n })} />
              ))}
              {hidden.size > 0 && (
                <button type="button" onClick={() => setHidden(new Set())} className="text-sm text-sky-700 hover:underline">全部</button>
              )}
            </section>
            <section className="space-y-3">
              <Choice label="年历指标" value={metric} onChange={setMetric}
                options={(Object.keys(metrics) as Metric[]).map((m) => ({ value: m, label: metrics[m].label }))} />
              <div className="space-y-3 overflow-x-auto pb-1">
                <CoverageBand rows={rows} from={from} to={to} devices={shown} metric={metric} onMetric={setMetric} />
                <ActivityCalendar label={`${spec.label}年历`} unit={spec.unit} from={from} to={to} values={values} describe={describe}
                  selected={selected} onSelectedChange={setSelected} />
              </div>
            </section>
            {selected && (
              <section ref={detail}>
                <DayDetail date={selected} rows={rows} devices={shown} names={names} from={from} to={to} onSelect={setSelected} />
              </section>
            )}
            <section className="space-y-2">
              <h2 className="font-medium">统计</h2>
              <Stats rows={rows} devices={shown} from={from} to={to} onSelect={setSelected} />
            </section>
            <section className="space-y-2">
              <div className="flex items-center gap-4">
                <h2 className="font-medium">每天的桌面时长</h2>
                {hasDesktop && <Flag label="折叠超过 2 小时的纯空闲" checked={folded} onChange={setFolded} />}
              </div>
              {hasDesktop
                ? <Trend rows={rows} devices={shown} names={names} folded={folded} selected={selected} onSelect={setSelected} />
                : <p className="text-sm text-stone-500">所选设备在这段时间没有桌面采集。</p>}
            </section>
          </div>
        </div>
      )}
      {!rows && !error && <p className="text-sm text-stone-500">正在读取…</p>}
    </main>
  )
}
