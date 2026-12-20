import { keepPreviousData, useQuery, useQueryClient } from "@tanstack/react-query"
import { Outlet, useNavigate, useSearch } from "@tanstack/react-router"
import { useMemo } from "react"
import { read, zone } from "./api"
import { Choice } from "./components/ui/controls"
import { addDays, dayOf, devicesOf, isDate, thisDay, yearsOf, type Inventory } from "./data"
import { About, Header } from "./header"
import { Failed } from "./list"
import { readRange } from "./range"

// What the URL keeps, so a view can be bookmarked or opened directly. Anything malformed falls back to the default.
export type View = { range: string; day?: string }

export function viewOf(search: Record<string, unknown>): View {
  // The router reads "?range=2026" as the number 2026.
  const asked = typeof search.range === "number" ? String(search.range) : search.range
  const range = typeof asked === "string" && /^\d{4}$/.test(asked) && asked >= "2000" && asked <= thisDay().slice(0, 4) ? asked : "recent"
  const [from, to] = boundsOf(range)
  const { day } = search
  // Spelled out even when absent: the router lays this over the raw query, so an omitted key would keep its raw value.
  return { range, day: typeof day === "string" && isDate(day) && day >= from && day <= to ? day : undefined }
}

// The view that shows a moment: a year takes longer to read, so recent days open among the recent ones.
export function viewAt(ms: number): View {
  const day = dayOf(ms)
  return { range: day >= boundsOf("recent")[0] ? "recent" : day.slice(0, 4), day }
}

function boundsOf(range: string): [string, string] {
  const end = thisDay()
  return range === "recent" ? [addDays(end, -29), end] : [`${range}-01-01`, range === end.slice(0, 4) ? end : `${range}-12-31`]
}

export function useView() {
  const view = useSearch({ from: "/read" })
  const navigate = useNavigate()
  return { ...view, set: (change: Partial<View>) => navigate({ to: ".", search: (prev: Record<string, unknown>) => viewOf({ ...prev, ...change }), replace: true }) }
}

export function useRange() {
  const { range } = useView()
  const [from, to] = boundsOf(range)
  return useQuery({ queryKey: ["range", from, to], queryFn: ({ signal }) => readRange(from, to, signal), placeholderData: keepPreviousData })
}

const useInventory = () => useQuery({ queryKey: ["overview"], queryFn: async () => JSON.parse(await read(`/api/overview?time-zone=${zone}`)) as Inventory })

export function useDevices() {
  const { data } = useInventory()
  return useMemo(() => (data ? devicesOf(data) : new Map()), [data])
}

export function App() {
  const { range, set } = useView()
  const query = useRange()
  const inventory = useInventory()
  const years = useMemo(() => (inventory.data ? yearsOf(inventory.data) : [thisDay().slice(0, 4)]), [inventory.data])
  const client = useQueryClient()

  // Reads still under way would otherwise be reused as the refreshed result.
  async function refresh() {
    await client.cancelQueries()
    await fetch("/api/refresh", { method: "POST" })
    await client.invalidateQueries()
  }

  return (
    <div className="mx-auto max-w-[80rem] px-8 pb-10">
      <Header onRefresh={refresh} controls={
        <Choice label="时间范围" value={range} onChange={(range) => set({ range, day: undefined })}
          options={[{ value: "recent", label: "近 30 天" }, ...years.map((y) => ({ value: y, label: y }))]} />
      }>
        {query.isFetching && "读取中…"}
      </Header>
      {(query.error ?? inventory.error) && <Failed error={(query.error ?? inventory.error)!} />}
      {/* While another range loads, the previous one stays, dimmed, and can't be clicked into the new one. */}
      <main className={query.isPlaceholderData ? "opacity-50" : ""} inert={query.isPlaceholderData}>
        {query.data ? <Outlet /> : !query.error && <p className="py-10 text-sm text-muted">读取中…</p>}
      </main>
      <About />
    </div>
  )
}
