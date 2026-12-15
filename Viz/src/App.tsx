import { keepPreviousData, useQuery, useQueryClient } from "@tanstack/react-query"
import { getRouteApi } from "@tanstack/react-router"
import { createAgent, registerTools } from "@ui-sdk/react/agent"
import { useEffect, useMemo, useRef, useState } from "react"
import { ActivityCalendar } from "./calendar"
import { Choice, Flag, Pressable } from "./components/ui/controls"
import {
  addDays, cells, dateRange, devicesOf, formatValue, held, metrics, startOf, today,
  type Inventory, type Metric, type OverviewRow,
} from "./data"
import { pick, tallyEvents } from "./events"
import { AppRanking, HourGrid, SiteRanking, StateShare } from "./habits"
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

// What the URL keeps, so a view can be bookmarked or opened directly. Anything malformed falls back to the default.
export type View = { range: string; metric: Metric; day?: string }

// A real calendar date: Date.parse rolls "2026-02-30" over to March 2.
function isDate(value: string) {
  const time = Date.parse(`${value}T00:00:00Z`)
  return /^\d{4}-\d{2}-\d{2}$/.test(value) && !Number.isNaN(time) && new Date(time).toISOString().startsWith(value)
}

export function viewOf(search: Record<string, unknown>): View {
  const { metric, day } = search
  // The router reads "?range=2026" as the number 2026.
  const asked = typeof search.range === "number" ? String(search.range) : search.range
  const range = typeof asked === "string" && /^\d{4}$/.test(asked) && asked >= "2000" && asked <= today().slice(0, 4) ? asked : "recent"
  const [from, to] = rangeOf(range)
  return {
    range,
    metric: typeof metric === "string" && Object.hasOwn(metrics, metric) ? (metric as Metric) : "active",
    // Spelled out even when absent: the router lays this over the raw query, so an omitted key would keep its raw value.
    day: typeof day === "string" && isDate(day) && day >= from && day <= to ? day : undefined,
  }
}

// Ask the CLI in the page's own time zone, so dates and hours mean the same on both sides.
const zone = Intl.DateTimeFormat().resolvedOptions().timeZone

const route = getRouteApi("/")

function rangeOf(key: string): [string, string] {
  const end = today()
  return key === "recent" ? [addDays(end, -29), end] : [`${key}-01-01`, key === end.slice(0, 4) ? end : `${key}-12-31`]
}

export function App() {
  const { range, metric, day } = route.useSearch()
  const navigate = route.useNavigate()
  const view = (change: Partial<View>) =>
    navigate({ search: (prev) => viewOf({ ...prev, ...change }), replace: true })
  const setRange = (range: string) => view({ range, day: undefined })
  const setMetric = (metric: Metric) => view({ metric })
  const setSelected = (day: string | null) => view({ day: day ?? undefined })
  const selected = day ?? null
  const [hidden, setHidden] = useState<Set<string>>(new Set())
  const [folded, setFolded] = useState(true)
  const detail = useRef<HTMLElement>(null)
  const client = useQueryClient()
  const [from, to] = rangeOf(range)

  const inventoryQuery = useQuery({ queryKey: ["overview"], queryFn: async () => JSON.parse(await read(`/api/overview?time-zone=${zone}`)) as Inventory })
  const rowsQuery = useQuery({
    queryKey: ["overview", from, to],
    queryFn: async () => (await read(`/api/overview?from=${from}&to=${to}&time-zone=${zone}`)).split("\n").filter(Boolean).map((l) => JSON.parse(l) as OverviewRow),
    placeholderData: keepPreviousData,
  })
  const tallyQuery = useQuery({
    queryKey: ["events", from, to],
    queryFn: ({ signal }) => tallyEvents(from, to, zone, signal),
    placeholderData: keepPreviousData,
  })
  const inventory = inventoryQuery.data ?? null
  const rows = rowsQuery.data ?? null
  const loading = rowsQuery.isFetching
  // While another range loads, the previous one stays on screen dimmed and can't be clicked into the new range.
  const stale = rowsQuery.isPlaceholderData
  const staleHabits = tallyQuery.isPlaceholderData
  const error = (inventoryQuery.error ?? rowsQuery.error)?.message ?? null

  useEffect(() => {
    if (selected) detail.current?.scrollIntoView({ behavior: "smooth", block: "nearest" })
  }, [selected])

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

  const habits = useMemo(() => (tallyQuery.data ? pick(tallyQuery.data, shown) : null), [tallyQuery.data, shown])

  // Reads still under way would otherwise be reused as the refreshed result.
  async function refresh() {
    await client.cancelQueries()
    await fetch("/api/refresh", { method: "POST" })
    await client.invalidateQueries()
  }

  return (
    <main className="mx-auto max-w-5xl space-y-6 p-6 text-stone-900">
      <header className="flex flex-wrap items-center gap-3">
        <h1 className="text-xl font-semibold">Orisumi</h1>
        <span className="mr-auto text-sm text-stone-500">
          {from} 至 {to}（{dateRange(from, to).length} 天）{loading && " · 读取中…"}
        </span>
        <Choice label="时间范围" value={range} onChange={setRange}
          options={[{ value: "recent", label: "近 30 天" }, ...years.map((y) => ({ value: y, label: y }))]} />
        <button type="button" onClick={refresh} className="rounded-md border border-stone-200 px-2.5 py-1 text-sm hover:border-stone-400">刷新</button>
      </header>
      {error && <p className="rounded bg-red-50 p-3 text-sm text-red-700">读取失败：{error}</p>}
      {rows && inventory && (
        <div className={stale ? "pointer-events-none opacity-50 transition-opacity" : loading ? "opacity-50 transition-opacity" : "transition-opacity"} inert={stale}>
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
            <section className="space-y-6">
              <h2 className="font-medium">习惯{tallyQuery.isFetching && <span className="ml-2 text-sm font-normal text-stone-500">读取中…</span>}</h2>
              {tallyQuery.error && <p className="rounded bg-red-50 p-3 text-sm text-red-700">读取失败：{tallyQuery.error.message}</p>}
              {habits && (
                <div className={tallyQuery.isFetching ? "space-y-6 opacity-50" : "space-y-6"} inert={staleHabits}>
                  <div className="space-y-2">
                    <h3 className="text-sm font-medium text-stone-700">一周里的哪几个小时在电脑前</h3>
                    <HourGrid hours={habits.hours} />
                  </div>
                  <div className="space-y-2">
                    <h3 className="text-sm font-medium text-stone-700">采集到的时间都在什么状态（各设备相加，不含没采集）</h3>
                    <StateShare states={habits.states} />
                  </div>
                  <div className="grid gap-6 md:grid-cols-2">
                    <div className="space-y-2">
                      <h3 className="text-sm font-medium text-stone-700">最常用的应用（前台活跃时长）</h3>
                      <AppRanking apps={habits.apps} />
                    </div>
                    <div className="space-y-2">
                      <h3 className="text-sm font-medium text-stone-700">最常去的网站（访问次数）</h3>
                      <SiteRanking sites={habits.sites} />
                    </div>
                  </div>
                </div>
              )}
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
