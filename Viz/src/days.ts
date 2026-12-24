// What each view reads: today by itself, so that it is there first and stays fresh, the days around it, and a year by the month.
import { keepPreviousData, queryOptions, useQueries, useQuery, useQueryClient } from "@tanstack/react-query"
import { useMemo, useRef, useState } from "react"
import { eventStream, lines, read, zone } from "./api"
import { addDays, dateRange, devicesOf, firstYear, hostOf, thisDay, type Inventory } from "./data"
import { appsOf, eventsUrl, rangeOf, readPeriod, type Day, type Range } from "./range"
import { visitOf, type Visit } from "./tracks/browser"
import type { EventLine } from "./tracks/track"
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

async function readMonth(from: string, to: string, signal: AbortSignal, known?: Map<string, string>, started?: () => void) {
  signal.throwIfAborted()
  const worker = new Worker(new URL("./period.worker.ts", import.meta.url), { type: "module" })
  const { promise, resolve, reject } = Promise.withResolvers<Range>()
  const abort = () => reject(signal.reason)
  signal.addEventListener("abort", abort)
  try {
    worker.onmessage = ({ data }) => {
      if (data.started) started?.()
      else if ("error" in data) reject(new Error(data.error))
      else resolve(data.range)
    }
    worker.onerror = (event) => reject(new Error(event.message || "无法加载月份数据，请刷新页面重新登录。"))
    worker.onmessageerror = () => reject(new Error("无法读取月份数据。"))
    worker.postMessage({ from, to, known })
    // Start the slowest query before the other reads fill the browser's connection pool.
    eventStream(eventsUrl(from, to, ["attention", "presence"]), signal, "timeline")
      .then((stream) => worker.postMessage(stream, [stream])).catch(reject)
    return await promise
  } finally {
    signal.removeEventListener("abort", abort)
    worker.terminate()
  }
}

// Finished days change as well, when another computer or the band hands in late what it recorded.
const past = (from: string, to: string, known?: Map<string, string>, started?: () => void) => queryOptions({
  queryKey: ["range", from, to, !!known],
  queryFn: ({ signal }) => inTurn(() => readMonth(from, to, signal, known, started)),
  staleTime: 10 * minute, gcTime: 60 * minute,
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

// A key belongs to the window open at the time. Poll both together, even after switching views.
async function readToday(today: string, detail: boolean, signal: AbortSignal) {
  const [measures, period] = await Promise.all([
    detail ? readMeasures(today, true, signal).catch((error: Error) => error) : undefined,
    readPeriod(today, today, signal),
  ])
  return { period, measures }
}

// The last thirty days, or the month that an earlier date belongs to.
export function useDays(date: string, daily: boolean) {
  const today = thisDay()
  const recent = isRecent(date)
  const [given] = useState(givenPaints)
  // Until we have a palette, give the ranking requests first place in the queue. Don't wait for their results.
  const [started, setStarted] = useState(!!given.size)
  const lately = useQuery({ ...past(recentFrom(), addDays(today, -1), undefined, () => setStarted(true)), refetchInterval: 10 * minute, placeholderData: keepPreviousData })
  const ready = started || !!lately.data || !!lately.error
  const known = lately.data?.names
  const month = useQuery({ ...past(...monthOf(date), known), enabled: !recent && !!known })
  const updated = (recent ? lately : month).dataUpdatedAt
  const live = date === today
  const withDetail = live && daily
  const client = useQueryClient()
  const current = useQuery({
    queryKey: ["today", today, withDetail],
    queryFn: async ({ signal }) => {
      const result = await readToday(today, withDetail, signal)
      // A fresh day already contains the summary. Reading it again would restart the move into the month.
      if (withDetail && !signal.aborted) client.setQueryData(["today", today, false], { period: result.period })
      return result
    },
    enabled: ready, refetchInterval: 2 * minute, staleTime: minute, placeholderData: keepPreviousData, structuralSharing: false,
  })
  const period = current.data?.period
  const now = useMemo(() => period && rangeOf(period, known), [period, known])
  // Until the ranking of the thirty days is there, the paints of the last visit stand in.
  const paints = useMemo(() => {
    if (!lately.data || !now) return given
    const next = paintsOf(appsOf([...lately.data.days, ...now.days]), given)
    keepPaints(next)
    return next
  }, [given, lately.data, now])
  const range = useMemo(() => {
    const parts = recent ? [lately.data, now] : [month.data]
    const days = parts.flatMap((p) => p?.days ?? [])
    const apps = appsOf(days)
    return {
      recent, apps, days,
      colors: recent ? paints : paintsOf(apps, paints),
      names: new Map([...(lately.data?.names ?? []), ...(month.data?.names ?? []), ...(now?.names ?? [])]),
      read: !!lately.data, // and with it what apps are called
      loading: recent ? !lately.data || !now : !month.data,
      error: current.error ?? lately.error ?? month.error,
    }
  }, [recent, lately.data, now, month.data, paints, current.error, lately.error, month.error])
  const day = range.days.find((d) => d.date === date)
  const history = useQuery({
    queryKey: ["detail", date, updated], queryFn: ({ signal }) => readMeasures(date, false, signal),
    enabled: daily && !live && !!day?.last, staleTime: Infinity, structuralSharing: false,
  })
  const measures = live ? current.data?.measures : history.data
  const windows = live ? period?.activity : history.data?.activity
  // The current day changes every two minutes. Reuse historical detail if the names haven't changed.
  const previous = useRef(range.names)
  const names = useMemo(() => {
    const before = previous.current
    if (before.size !== range.names.size || ![...range.names].every(([id, name]) => before.get(id) === name))
      previous.current = range.names
    return previous.current
  }, [range.names])
  const last = useRef<Detail>(undefined)
  const detail = useMemo(() => daily && day?.last && windows && measures && !(measures instanceof Error)
    ? detailOf(day, range.days, names, measures, windows) : undefined, [daily, day, range.days, names, measures, windows])
  if (detail) last.current = detail
  return {
    ...range, day,
    detail: {
      data: daily && last.current?.date === date ? last.current : undefined,
      error: daily && (live ? measures instanceof Error && measures : history.error),
      isFetching: daily && (live ? current.isFetching : history.isFetching),
    },
  }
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
  const covered = new Set(around.map((day) => day.date))
  const months = Array.from({ length: 12 }, (_, i) => monthOf(`${year}-${String(12 - i).padStart(2, "0")}-01`)).filter(([from]) => from <= yesterday)
  const read = useQueries({
    queries: months.flatMap(([from, to]) => {
      const end = to < yesterday ? to : yesterday
      // A complete month already wins over these same dates below.
      return covered.has(from) && dateRange(from, end).every((day) => covered.has(day))
        ? [] : [{ ...past(from, end, names), enabled: on }]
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
