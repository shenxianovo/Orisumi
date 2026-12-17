import { keepPreviousData, useQuery, useQueryClient } from "@tanstack/react-query"
import { getRouteApi } from "@tanstack/react-router"
import { createAgent, registerTools } from "@ui-sdk/react/agent"
import { useMemo, useState } from "react"
import { lines, read, zone } from "./api"
import { ActivityCalendar } from "./calendar"
import { Choice, Flag, Pressable } from "./components/ui/controls"
import {
  addDays, cells, dateRange, devicesOf, formatValue, held, isDate, metrics, startOf, today,
  type Inventory, type Metric, type OverviewRow,
} from "./data"
import { pick, tallyEvents, type AppUse } from "./events"
import { AppRanking, HourGrid, SiteRanking, StateShare } from "./habits"
import { About, Header } from "./header"
import { CoverageBand, Stats, Trend } from "./panels"
import { Story } from "./story"

// Agents read the page's controls and calendar through the bridge; the browser's own agent gets tools when it offers WebMCP.
const agent = createAgent()
if ("modelContext" in document) registerTools(agent, { allow: () => true })

// What the URL keeps, so a view can be bookmarked or opened directly. Anything malformed falls back to the default.
export type View = { range: string; metric: Metric; day?: string }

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
  const [hidden, setHidden] = useState<Set<string>>(new Set())
  const [folded, setFolded] = useState(true)
  const client = useQueryClient()
  const [from, to] = rangeOf(range)

  const inventoryQuery = useQuery({ queryKey: ["overview"], queryFn: async () => JSON.parse(await read(`/api/overview?time-zone=${zone}`)) as Inventory })
  const rowsQuery = useQuery({
    queryKey: ["overview", from, to],
    queryFn: async () => lines<OverviewRow>(await read(`/api/overview?from=${from}&to=${to}&time-zone=${zone}`)),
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

  const devices = useMemo(() => (inventory ? devicesOf(inventory) : []), [inventory])
  const names = useMemo(() => new Map(devices.map((d) => [d.key, d])), [devices])
  // Devices without a record in this range have nothing to switch on or off.
  const present = useMemo(() => devices.filter((d) => rows?.some((r) => r.device === d.key)), [devices, rows])
  const shown = useMemo(() => new Set(present.filter((d) => !hidden.has(d.key)).map((d) => d.key)), [present, hidden])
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
        : c.state === "unsure" ? `${c.date} · 有桌面记录，无法判断${spec.label}`
        : `${c.date} · 未采集`
  const hasDesktop = !!rows?.some((r) => r.desktop && shown.has(r.device))

  // A day is always open: the chosen one, or the last with a record.
  const selected = day ?? rows?.filter((r) => shown.has(r.device)).map((r) => r.date).sort().at(-1) ?? to
  const remoteMs = useMemo(() => (rows ?? []).filter((r) => shown.has(r.device)).reduce((s, r) => s + (r.desktop?.remote_ms ?? 0), 0), [rows, shown])
  const habits = useMemo(() => (tallyQuery.data ? pick(tallyQuery.data, shown) : null), [tallyQuery.data, shown])
  // Colored once the range is read: the day's own ranking would give an app another color every day.
  const palette = useMemo(() => colorApps([...(habits?.apps ?? [])]), [habits])

  // Reads still under way would otherwise be reused as the refreshed result.
  async function refresh() {
    await client.cancelQueries()
    await fetch("/api/refresh", { method: "POST" })
    await client.invalidateQueries()
  }

  const card = "rounded-card bg-surface p-6"
  const recent = range === "recent"
  const calendar = rows && (
    <section className={`${card} space-y-4`}>
      <Choice label="日历指标" value={metric} onChange={setMetric}
        options={(Object.keys(metrics) as Metric[]).map((m) => ({ value: m, label: metrics[m].label }))} />
      <div className="space-y-3 overflow-x-auto p-1">
        {!recent && <CoverageBand rows={rows} from={from} to={to} devices={shown} metric={metric} onMetric={setMetric} />}
        <ActivityCalendar label={`${spec.label}日历`} unit={spec.unit} from={from} to={to} values={values} describe={describe}
          selected={selected} onSelectedChange={setSelected} size={recent ? 36 : 12} />
      </div>
    </section>
  )
  return (
    <main className="mx-auto max-w-7xl space-y-6 p-6 text-ink">
      <Header current="read" onRefresh={refresh} controls={
        <Choice label="时间范围" value={range} onChange={setRange}
          options={[{ value: "recent", label: "近 30 天" }, ...years.map((y) => ({ value: y, label: y }))]} />
      }>
        {loading && "读取中…"}
      </Header>
      {error && <p className="rounded-control bg-red-50 p-3 text-sm text-red-700">读取失败：{error}</p>}
      {rows && inventory && (
        <div className={stale ? "pointer-events-none opacity-50 transition-opacity" : loading ? "opacity-50 transition-opacity" : "transition-opacity"} inert={stale}>
          <div className="space-y-6">
            <section className="flex flex-wrap items-center gap-2">
              <span className="mr-1 text-sm text-muted">设备</span>
              {present.map((d) => (
                <Pressable key={d.key} label={d.thisHost ? `${d.short} · 本机` : d.short} title={d.name} pressed={!hidden.has(d.key)}
                  onChange={(on) => setHidden((h) => { const n = new Set(h); if (on) n.delete(d.key); else n.add(d.key); return n })} />
              ))}
              {hidden.size > 0 && (
                <button type="button" onClick={() => setHidden(new Set())} className="text-sm text-accent hover:underline">显示全部</button>
              )}
            </section>
            <div className={recent ? "grid items-start gap-6 lg:grid-cols-[21rem_minmax(0,1fr)]" : "space-y-6"}>
              {recent ? <div className="lg:sticky lg:top-6">{calendar}</div> : calendar}
              <Story date={selected} first={from} last={to} rows={rows} devices={shown} names={names} palette={palette} onSelect={setSelected} />
            </div>
            <h2 className="pt-6 text-2xl font-semibold tracking-tight">{recent ? "近 30 天" : `${range} 年`}<span className="ml-3 text-sm font-normal text-muted">{from} 至 {to}</span></h2>
            <section className={card}>
              <Stats rows={rows} devices={shown} to={to} onSelect={setSelected} />
            </section>
            {tallyQuery.isFetching && <p className="text-sm text-muted">统计读取中…</p>}
            {tallyQuery.error && <p className="rounded-control bg-red-50 p-3 text-sm text-red-700">读取失败：{tallyQuery.error.message}</p>}
            {habits && (
              <div className={tallyQuery.isFetching ? "space-y-6 opacity-50" : "space-y-6"} inert={staleHabits}>
                <section className={`${card} space-y-3 overflow-x-auto`}>
                  <h3 className="text-lg font-medium">每周活跃时段</h3>
                  <HourGrid hours={habits.hours} />
                </section>
                <section className={`${card} space-y-3`}>
                  <h3 className="text-lg font-medium">桌面状态分布<span className="ml-3 text-sm font-normal text-muted">各设备累加，不含未采集</span></h3>
                  <StateShare states={habits.states} remoteMs={remoteMs} />
                </section>
                <div className="grid items-start gap-6 lg:grid-cols-2">
                  <section className={`${card} space-y-3`}>
                    <h3 className="text-lg font-medium">常用应用<span className="ml-3 text-sm font-normal text-muted">前台活跃时长</span></h3>
                    <AppRanking apps={habits.apps} />
                  </section>
                  <section className={`${card} space-y-3`}>
                    <h3 className="text-lg font-medium">常访网站<span className="ml-3 text-sm font-normal text-muted">访问次数</span></h3>
                    <SiteRanking sites={habits.sites} />
                  </section>
                </div>
              </div>
            )}
            <section className={`${card} space-y-3`}>
              <div className="flex flex-wrap items-center gap-4">
                <h3 className="text-lg font-medium">每日桌面时长</h3>
                {hasDesktop && <Flag label="折叠超过 2 小时的纯空闲" checked={folded} onChange={setFolded} />}
              </div>
              {hasDesktop
                ? <Trend rows={rows} devices={shown} names={names} folded={folded} selected={selected} onSelect={setSelected} />
                : <p className="text-sm text-muted">所选设备此时段无桌面记录。</p>}
            </section>
          </div>
        </div>
      )}
      {!rows && !error && <p className="text-sm text-muted">读取中…</p>}
      <About />
    </main>
  )
}

// The range's most used apps take the fixed colors in order; the rest share one neutral.
const colorApps = (apps: AppUse[]) => new Map(apps.filter((a) => a.ms > 0).sort((a, b) => b.ms - a.ms).slice(0, 6).map((a, i) => [a.name.toLowerCase(), `var(--app-${i + 1})`]))
