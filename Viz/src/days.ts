// What each view reads: today by itself, so that it is there first and stays fresh, the days around it, and a year by the month.
import { keepPreviousData, queryOptions, useQueries, useQuery, useQueryClient } from "@tanstack/react-query"
import { useEffect, useMemo, useRef, useState } from "react"
import { get } from "./api"
import { addDays, dateRange, devicesOf, thisDay, type Inventory } from "./data"
import { appsOf, readPeriod, type Day, type Range } from "./range"
import { readVisits } from "./tracks"
import { detailOf, isBlank, readMeasures, type Detail } from "./world/model"
import { givenPaints, keepPaints, paintsOf } from "./world/paint"

const minute = 60_000

// At most two months at once, including those requested by the year view.
let free = 2
const line: (() => void)[] = []
async function inTurn<T>(run: () => Promise<T>): Promise<T> {
  if (free) free--
  else await new Promise<void>((go) => line.push(go))
  try { return await run() } finally { const next = line.shift(); if (next) next(); else free++ }
}

async function readMonth(from: string, to: string, signal: AbortSignal, known?: Map<string, string>) {
  signal.throwIfAborted()
  const worker = new Worker(new URL("./period.worker.ts", import.meta.url), { type: "module" })
  const { promise, resolve, reject } = Promise.withResolvers<Range>()
  const abort = () => reject(signal.reason)
  signal.addEventListener("abort", abort)
  try {
    worker.onmessage = ({ data }) => {
      if ("error" in data) reject(new Error(data.error))
      else resolve(data.range)
    }
    worker.onerror = (event) => reject(new Error(event.message || "无法加载月份数据，请刷新页面重新登录。"))
    worker.onmessageerror = () => reject(new Error("无法读取月份数据。"))
    worker.postMessage({ from, to, known })
    return await promise
  } finally {
    signal.removeEventListener("abort", abort)
    worker.terminate()
  }
}

// Finished days change as well, when another computer or the band hands in late what it recorded.
const past = (from: string, to: string, known?: Map<string, string>) => queryOptions({
  queryKey: ["range", from, to, !!known],
  queryFn: ({ signal }) => inTurn(() => readMonth(from, to, signal, known)),
  staleTime: 10 * minute, gcTime: 60 * minute,
})

function monthOf(date: string): [string, string] {
  const first = `${date.slice(0, 7)}-01`
  return [first, addDays(`${addDays(first, 32).slice(0, 7)}-01`, -1)]
}

// What the computers are called, and how far back anything goes.
export function useInventory(on: boolean) {
  const { data } = useQuery({ queryKey: ["inventory"], queryFn: ({ signal }) => get<Inventory>("inventory", {}, signal), enabled: on })
  return useMemo(() => ({ devices: data ? devicesOf(data) : new Map(), first: data?.first ?? undefined }), [data])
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
export function useDays(date: string, daily: boolean) {
  const today = thisDay()
  const recent = isRecent(date)
  const [given] = useState(givenPaints)
  const live = date === today
  const withDetail = live && daily
  const client = useQueryClient()
  const history = past(recentFrom(), addDays(today, -1))
  const current = useQuery({
    queryKey: ["today", today, withDetail],
    queryFn: async ({ signal }) => {
      const known = client.getQueryData(history.queryKey)?.names
      const period = await readPeriod(today, today, known, signal, withDetail)
      // A fresh day already contains the summary. Reading it again would restart the move into the month.
      if (withDetail && !signal.aborted) client.setQueryData(["today", today, false], { period, known })
      return { period, known }
    },
    refetchInterval: 2 * minute, staleTime: minute, placeholderData: keepPreviousData, structuralSharing: false,
  })
  const now = current.data?.period
  // Let today go first. An error must not block navigation to earlier days.
  const ready = !withDetail || !current.isPending
  const lately = useQuery({ ...history, enabled: ready, refetchInterval: 10 * minute, placeholderData: keepPreviousData })
  const known = lately.data?.names
  const month = useQuery({ ...past(...monthOf(date), known), enabled: !recent && !!known })
  const updated = (recent ? lately : month).dataUpdatedAt
  // Only a conflicting name in the later ranking warrants reading today again.
  const { data, isFetching, isSuccess, refetch } = current
  useEffect(() => {
    if (!isSuccess || isFetching || lately.isPlaceholderData || !known || data.known === known) return
    for (const [id, name] of data.period.names) {
      const alias = known.get(id)
      if (alias && alias !== name && alias !== data.known?.get(id)) {
        void refetch()
        break
      }
    }
  }, [data, known, isFetching, isSuccess, lately.isPlaceholderData, refetch])
  // When a day ends, both may have it for a moment.
  const thirty = useMemo(() => [...new Map([...(lately.data?.days ?? []), ...(now?.days ?? [])].map((d) => [d.date, d])).values()], [lately.data, now])
  // Until the ranking of the thirty days is there, the paints of the last visit stand in, or on a first visit those of today.
  const paints = useMemo(() => {
    if (!lately.data && given.size) return given
    const next = paintsOf(appsOf(thirty), given)
    if (lately.data && now) keepPaints(next)
    return next
  }, [given, lately.data, now, thirty])
  const range = useMemo(() => {
    const days = recent ? thirty : month.data?.days ?? []
    const apps = appsOf(days)
    return {
      recent, apps, days,
      colors: recent ? paints : paintsOf(apps, paints),
      names: new Map([...(lately.data?.names ?? []), ...(month.data?.names ?? []), ...(now?.names ?? [])]),
      known: lately.data?.names,
      loading: recent ? !lately.data || !now : !month.data,
      error: (recent ? current.error : null) ?? lately.error ?? month.error,
    }
  }, [recent, thirty, lately.data, now, month.data, paints, current.error, lately.error, month.error])
  const day = range.days.find((d) => d.date === date)
  // Keep each poll's key presses paired with its windows. Older days fetch both together.
  const more = useQuery({
    queryKey: ["detail", date, live, live ? current.dataUpdatedAt : updated], queryFn: ({ signal }) => readMeasures(date, live, signal),
    enabled: daily && !!day?.last && (!live || !!now?.activity && !current.isFetching), staleTime: Infinity, structuralSharing: false,
  })
  const measures = more.data
  const windows = live ? now?.activity : measures?.activity
  // The current day changes every two minutes. Reuse historical detail if the names haven't changed.
  const previous = useRef(range.names)
  const names = useMemo(() => {
    const before = previous.current
    if (before.size !== range.names.size || ![...range.names].every(([id, name]) => before.get(id) === name))
      previous.current = range.names
    return previous.current
  }, [range.names])
  const last = useRef<Detail>(undefined)
  const detail = useMemo(() => daily && day?.last && windows && measures
    ? detailOf(day, range.days, names, measures, windows) : undefined, [daily, day, range.days, names, measures, windows])
  if (detail) last.current = detail
  return {
    ...range, day, ready,
    detail: {
      data: daily && last.current?.date === date ? last.current : undefined,
      error: daily ? more.error : null,
      isFetching: daily && (more.isFetching || live && current.isFetching),
    },
  }
}

// Every page of one site that a browser opened in these days. Counted with the days they are, but not kept there.
export function useVisits(days: Day[], browser: string | undefined, host: string | undefined) {
  const [from, to] = [days[0]?.date, days.at(-1)?.date]
  return useQuery({
    queryKey: ["visits", from, to, browser, host], enabled: !!host && !!browser && !!from, staleTime: minute,
    queryFn: ({ signal }) => readVisits(from!, to!, browser!, host!, signal),
  })
}

// The latest month first, so that the land rises from the front while the rest is still being read.
export function useYear(year: string, on: boolean, around: Day[], known?: Map<string, string>) {
  const yesterday = addDays(thisDay(), -1)
  const covered = new Set(around.map((day) => day.date))
  const months = Array.from({ length: 12 }, (_, i) => monthOf(`${year}-${String(12 - i).padStart(2, "0")}-01`)).filter(([from]) => from <= yesterday)
  const read = useQueries({
    queries: months.flatMap(([from, to]) => {
      const end = to < yesterday ? to : yesterday
      // A complete month already wins over these same dates below.
      return covered.has(from) && dateRange(from, end).every((day) => covered.has(day))
        ? [] : [{ ...past(from, end, known), enabled: on && !!known }]
    }),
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
