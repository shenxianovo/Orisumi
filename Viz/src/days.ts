// What each view reads: today by itself, so that it is there first and stays fresh, the days around it, and a year by the month.
import { keepPreviousData, queryOptions, useQueries, useQuery } from "@tanstack/react-query"
import { useMemo, useRef, useState } from "react"
import { lines, read, zone } from "./api"
import { addDays, dateRange, devicesOf, firstYear, hostOf, thisDay, type Inventory } from "./data"
import { appsOf, eventsUrl, readRange, type Day } from "./range"
import { visitOf, type Visit } from "./tracks/browser"
import type { EventLine } from "./tracks/track"
import { isBlank, readDetail, type Detail } from "./world/model"
import { givenPaints, keepPaints, paintsOf } from "./world/paint"

const minute = 60_000

// Two at a time: a year is twelve reads of six commands each.
let free = 2
const line: (() => void)[] = []
async function inTurn<T>(run: () => Promise<T>): Promise<T> {
  if (free) free--
  else await new Promise<void>((go) => line.push(go))
  try { return await run() } finally { const next = line.shift(); if (next) next(); else free++ }
}

// Finished days change as well, when another computer or the band hands in late what it recorded.
const past = (from: string, to: string, known?: Map<string, string>) => queryOptions({
  queryKey: ["range", from, to, !!known], queryFn: ({ signal }) => inTurn(() => readRange(from, to, signal, known)), staleTime: 10 * minute, gcTime: 60 * minute,
})

function monthOf(date: string): [string, string] {
  const first = `${date.slice(0, 7)}-01`
  return [first, addDays(`${addDays(first, 32).slice(0, 7)}-01`, -1)]
}

// What the computers are called, and how far back anything goes.
export function useInventory() {
  const { data } = useQuery({ queryKey: ["overview"], queryFn: async () => JSON.parse(await read(`/api/overview?time-zone=${zone}`)) as Inventory })
  return useMemo(() => ({ devices: data ? devicesOf(data) : new Map(), first: data && firstYear(data) }), [data])
}

const recentFrom = () => addDays(thisDay(), -29)
const isRecent = (date: string) => date >= recentFrom()

// Where the month before or after is. A date among the last thirty days stands for those, not for its month.
export function turn(date: string, by: 1 | -1): string | undefined {
  const [first, last] = monthOf(date)
  if (by < 0) return addDays(isRecent(date) ? recentFrom() : first, -1)
  if (isRecent(date)) return undefined
  const [start, end] = monthOf(addDays(last, 1))
  return isRecent(start) ? thisDay() : isRecent(end) ? addDays(recentFrom(), -1) : end
}

// The last thirty days, or the month that an earlier date belongs to.
export function useDays(date: string) {
  const today = thisDay()
  const recent = isRecent(date)
  const [given] = useState(givenPaints)
  const lately = useQuery({ ...past(recentFrom(), addDays(today, -1)), refetchInterval: 10 * minute, placeholderData: keepPreviousData })
  const known = lately.data?.names
  const now = useQuery({
    queryKey: ["range", today, today, !!known], queryFn: ({ signal }) => readRange(today, today, signal, known), refetchInterval: 2 * minute, staleTime: minute, placeholderData: keepPreviousData,
  })
  const month = useQuery({ ...past(...monthOf(date), known), enabled: !recent && !!known })
  // Until the ranking of the thirty days is there, the paints of the last visit stand in.
  const paints = useMemo(() => {
    if (!lately.data || !now.data) return given
    const next = paintsOf(appsOf([...lately.data.days, ...now.data.days]), given)
    keepPaints(next)
    return next
  }, [given, lately.data, now.data])
  return useMemo(() => {
    const parts = recent ? [lately.data, now.data] : [month.data]
    const days = parts.flatMap((p) => p?.days ?? [])
    const apps = appsOf(days)
    return {
      recent, apps, days,
      colors: recent ? paints : paintsOf(apps, paints),
      names: new Map([...(lately.data?.names ?? []), ...(month.data?.names ?? []), ...(now.data?.names ?? [])]),
      read: !!lately.data, // and with it what apps are called
      updated: (date === today ? now : recent ? lately : month).dataUpdatedAt,
      loading: recent ? !lately.data || !now.data : !month.data,
      error: now.error ?? lately.error ?? month.error,
    }
  }, [recent, date === today, lately.data, now.data, month.data, paints, now.dataUpdatedAt, lately.dataUpdatedAt, month.dataUpdatedAt, now.error, lately.error, month.error])
}

// Read again whenever the day itself has been. If that fails, what was read before still holds.
export function useDetail(day: Day | undefined, names: Map<string, string>, updated: number) {
  const last = useRef<Detail>(undefined)
  const read = useQuery({
    queryKey: ["detail", day?.date, updated, names.size], queryFn: ({ signal }) => readDetail(day!, names, signal), enabled: !!day?.last, staleTime: Infinity,
    placeholderData: (before) => (before?.date === day?.date ? before : undefined),
  })
  if (read.data) last.current = read.data
  return { ...read, data: last.current?.date === day?.date ? last.current : undefined }
}

// Every page of one site that a browser opened in these days. Counted with the days they are, but not kept there.
export function useVisits(days: Day[], browser: string | undefined, host: string | undefined) {
  const [from, to] = [days[0]?.date, days.at(-1)?.date]
  return useQuery({
    queryKey: ["visits", from, to, browser, host], enabled: !!host && !!browser && !!from, staleTime: minute,
    queryFn: async ({ signal }) => lines<EventLine<Visit>>(await read(`${eventsUrl(from!, to!, ["visit"])}&match=${encodeURIComponent(host!)}`, signal))
      .filter((l) => l.data?.url && hostOf(l.data.url) === host && browser!.toLowerCase().includes(l.data.browser ?? "?")).map(visitOf),
  })
}

// The latest month first, so that the land rises from the front while the rest is still being read.
export function useYear(year: string, on: boolean, around: Day[], names: Map<string, string>) {
  const yesterday = addDays(thisDay(), -1)
  const months = Array.from({ length: 12 }, (_, i) => monthOf(`${year}-${String(12 - i).padStart(2, "0")}-01`)).filter(([from]) => from <= yesterday)
  const read = useQueries({
    queries: months.map(([from, to]) => ({ ...past(from, to < yesterday ? to : yesterday, names), enabled: on })),
    combine: (all) => ({ ranges: all.map((q) => q.data), error: all.find((q) => q.error)?.error ?? null }),
  })
  return useMemo(() => {
    const byDate = new Map([...read.ranges.flatMap((r) => r?.days ?? []), ...around].map((d) => [d.date, d]))
    const [last, today] = [`${year}-12-31`, thisDay()]
    // From the first day of which anything is known.
    const from = [...byDate.values()].filter((d) => d.date.startsWith(year) && !isBlank(d)).map((d) => d.date).sort()[0] ?? `${year}-01-01`
    const days = dateRange(from, last < today ? last : today).map((date) => ({ date, day: byDate.get(date) }))
    return { days, apps: appsOf(days.flatMap((d) => d.day ?? [])), loading: on && !read.ranges.every(Boolean), error: read.error }
  }, [year, on, read, around])
}
