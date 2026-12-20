// Where the time and the words went: things down, days across. A search recounts every cell.
import { useMemo, useState } from "react"
import { useRange, useView } from "./App"
import { Choice } from "./components/ui/controls"
import { clock, duration, monthDay, weekday, weekdayName } from "./data"
import { Records, Search } from "./list"
import { bins, runs, type Day } from "./range"
import { isProject, matches, talksOf, things, type Rec } from "./records"

type Row = { key: string; name: string; values: number[]; sum: number; latest: number; pale?: boolean[] }
type Sort = "most" | "latest"
type Choose = { key: string | null; column: number | null }
const few = 14

// Days of a month, weeks of a year.
function columnsOf(days: Day[]) {
  if (days.length <= 31) return days.map((d) => [d])
  const out: Day[][] = []
  for (const d of days) {
    if (!out.length || weekday(d.date) === 0) out.push([])
    out.at(-1)!.push(d)
  }
  return out
}

const isTime = (key: string) => key.startsWith("a:") || key === "sleep"
const hours = (ms: number) => (ms < 1_800_000 ? "" : (ms / 3_600_000).toFixed(ms < 34_200_000 ? 1 : 0).replace(/\.0$/, ""))
const amount = (key: string, n: number) => (isTime(key) ? duration(n) : key.startsWith("s:") ? `${n} 次` : isProject(key) ? `${n} 句` : `${n} 条`)
const ramp = (f: number) => `rgb(${[232, 241, 252].map((v, i) => Math.round(v + ([28, 100, 190][i] - v) * f)).join()})`
const dayName = (d: Day) => `${monthDay(d.date)} ${weekdayName(d.date)}`

export function ProjectsPage() {
  const { days, apps } = useRange().data!
  const { set } = useView()
  const [sort, setSort] = useState<Sort>("most")
  const [search, setSearch] = useState("")
  const [all, setAll] = useState(false)
  const [last, setPicked] = useState<(Choose & { days: Day[] }) | null>(null)
  const picked = last?.days === days ? last : null // a column of one range means nothing in another
  const query = search.trim().toLowerCase()
  const columns = useMemo(() => columnsOf(days), [days])
  const found = useMemo(() => columns.map((c) => c.flatMap((d) => (query ? d.records.filter((r) => matches(r, query)) : d.records))), [columns, query])

  const { projects, groups } = useMemo(() => {
    const make = (key: string, name: string, value: (column: number) => number): Row => {
      const values = columns.map((_, i) => value(i))
      return { key, name, values, sum: values.reduce((a, b) => a + b, 0), latest: values.findLastIndex((v) => v > 0) }
    }
    const counts = found.map((list) => Map.groupBy(list, (r) => r.key))
    const names = new Map(found.flat().map((r) => [r.key, r.label]))
    const of = (key: string) => make(key, names.get(key)!, (i) => counts[i].get(key)?.length ?? 0)
    const total = (pick: (d: Day) => number | undefined) => (i: number) => columns[i].reduce((n, d) => n + (pick(d) ?? 0), 0)
    const projects = [...names.keys()].filter(isProject).map(of)
      .sort((a, b) => (sort === "most" ? b.sum - a.sum : b.latest - a.latest || b.values[b.latest] - a.values[a.latest]))
    // Time in VRChat is already among the apps; a search looks for the worlds instead.
    const other = Object.keys(things).filter((k) => names.has(k) && (query || k !== "vrchat")).map(of)
    if (query) return { projects, groups: [{ title: "其他", rows: other }] }
    const visits = new Map<string, number>()
    for (const d of days) for (const [host, n] of d.sites) visits.set(host, (visits.get(host) ?? 0) + n)
    const sites = [...visits].sort((a, b) => b[1] - a[1]).slice(0, 8).map(([host]) => make(`s:${host}`, host, total((d) => d.sites.get(host))))
    const sleep = make("sleep", "睡眠", total((d) => d.asleepMs))
    return {
      projects,
      groups: [
        { title: "应用（小时）", rows: apps.slice(0, 8).map((a) => ({ ...make(`a:${a.name}`, a.name, total((d) => d.apps.get(a.name))), pale: columns.map((c) => c.some((d) => (d.unsureApps.get(a.name) ?? 0) > 1_800_000)) })) },
        { title: "网站（次）", rows: sites },
        { title: "其他", rows: sleep.sum ? [...other, sleep] : other },
      ],
    }
  }, [found, columns, days, apps, sort, query])

  const rows = [...projects, ...groups.flatMap((g) => g.rows)]
  const chosen: Choose = picked ?? { key: query ? null : rows[0]?.key ?? null, column: null }
  const pick = (key: string | null, column: number | null) => {
    setPicked({ key, column, days })
    if (column !== null && columns[column].length === 1) set({ day: columns[column][0].date })
  }
  const cells = { columns, chosen, pick }
  return (
    <>
      <div className="mb-4 flex flex-wrap items-center gap-3">
        <Choice label="项目排序" value={sort} onChange={setSort} options={[{ value: "most", label: "最多" }, { value: "latest", label: "最近" }]} />
        <span className="ml-auto"><Search value={search} onChange={(v) => { setSearch(v); setPicked(null) }} placeholder="搜索说过、看过的" /></span>
      </div>
      <div className="grid items-start gap-10 xl:grid-cols-[auto_minmax(0,1fr)]">
        <div className="overflow-x-auto pb-1">
          <table className="border-separate border-spacing-px text-[13px]">
            <thead><tr><th />{columns.map((c, i) => <Head key={i} column={c} prior={columns[i - 1]} />)}<th /></tr></thead>
            <Group title="Agent 对话（句）" rows={all ? projects : projects.slice(0, few)} {...cells} />
            {projects.length > few && !all && <tbody><tr><th className="pr-2.5 text-left font-normal"><button type="button" className="text-muted hover:underline" onClick={() => setAll(true)}>其余 {projects.length - few} 个</button></th></tr></tbody>}
            {groups.map((g) => <Group key={g.title} {...g} {...cells} />)}
          </table>
          {!rows.length && <p className="text-sm text-muted">{query ? "没有找到" : "没有记录"}</p>}
        </div>
        {rows.length > 0 && <Panel key={`${chosen.key} ${chosen.column} ${query}`} row={rows.find((r) => r.key === chosen.key)} query={query} found={found} {...cells} />}
      </div>
    </>
  )
}

function Head({ column, prior }: { column: Day[]; prior?: Day[] }) {
  const [first] = column
  const single = column.length === 1
  const month = (d?: Day) => d?.date.slice(0, 7)
  const text = single && !prior?.[6] ? Number(first.date.slice(8)) : month(first) !== month(prior?.[0]) ? `${Number(first.date.slice(5, 7))}月` : ""
  return <td title={single ? dayName(first) : `${monthDay(first.date)}–${monthDay(column.at(-1)!.date)}`}
    className={`h-[18px] max-w-5 text-center text-[10px] whitespace-nowrap ${single && weekday(first.date) > 4 ? "font-semibold" : "text-muted"}`}>{text}</td>
}

function Group({ title, rows, columns, chosen, pick }: { title: string; rows: Row[]; columns: Day[][]; chosen: Choose; pick: (key: string, column: number | null) => void }) {
  if (!rows.length) return null
  const top = Math.max(...rows.flatMap((r) => r.values))
  const narrow = columns.length > 31
  return (
    <tbody>
      <tr><th colSpan={columns.length + 2} className="pt-3 text-left text-xs font-normal text-muted">{title}</th></tr>
      {rows.map((r) => {
        // Unlike things share no scale.
        const peak = title === "其他" ? Math.max(...r.values) : top
        const on = chosen.key === r.key
        return (
          <tr key={r.key}>
            <th className={`max-w-36 min-w-28 truncate pr-2.5 text-left ${on ? "font-semibold" : "font-normal"}`}><button type="button" title={r.name} className="max-w-full truncate hover:underline" onClick={() => pick(r.key, null)}>{r.name}</button></th>
            {r.values.map((v, i) => {
              const f = Math.sqrt(v / peak)
              const size = narrow ? "w-3" : "w-5"
              return (
                <td key={i} className="h-[22px] bg-[#f7f7f7] p-0" title={!v && r.pale?.[i] ? "无法判断是否活跃" : undefined} style={v ? { background: ramp(f), color: f > 0.55 ? "#fff" : "#1c3f6e" } : r.pale?.[i] ? { background: "var(--unsure)" } : undefined}>
                  {v > 0
                    ? <button type="button" aria-label={`${r.name} ${monthDay(columns[i][0].date)} ${amount(r.key, v)}`} title={narrow ? `${monthDay(columns[i][0].date)}–${monthDay(columns[i].at(-1)!.date)}　${amount(r.key, v)}` : undefined} onClick={() => pick(r.key, i)}
                        className={`block h-[22px] ${size} text-center text-[10px] leading-[22px] hover:outline-[1.5px] hover:outline-ink ${on && chosen.column === i ? "outline-2 outline-ink" : ""}`}>{!narrow && (isTime(r.key) ? hours(v) : v > 999 ? "1k+" : v)}</button>
                    : <span className={`block ${size}`} />}
                </td>
              )
            })}
            <td className="min-w-11 pl-1 text-right text-xs whitespace-nowrap text-muted">{isTime(r.key) ? `${Math.round(r.sum / 3_600_000)} 时` : r.sum}</td>
          </tr>
        )
      })}
    </tbody>
  )
}

const page = 160

function Panel({ row, query, found, columns, chosen, pick }: { row?: Row; query: string; found: Rec[][]; columns: Day[][]; chosen: Choose; pick: (key: string | null, column: number | null) => void }) {
  const [limit, setLimit] = useState(page)
  const { key, column } = chosen
  const values = row?.values ?? found.map((l) => l.length)
  const sum = column === null ? values.reduce((a, b) => a + b, 0) : values[column]
  const show = (n: number) => amount(key ?? "", n)
  const name = (c: Day[]) => (c.length === 1 ? dayName(c[0]) : `${monthDay(c[0].date)}–${monthDay(c.at(-1)!.date)}`)
  const peak = Math.max(...values, 1)
  const inside = column === null ? columns.flat().toReversed() : columns[column]
  const hits = new Set(found.flat())
  const recordsOf = (d: Day) => d.records.filter((r) => hits.has(r) && (!key || r.key === key))
  const value = (d: Day) => !key || !(isTime(key) || key.startsWith("s:")) ? recordsOf(d).length : key === "sleep" ? d.asleepMs : (key.startsWith("a:") ? d.apps : d.sites).get(key.slice(2)) ?? 0
  const present = inside.map((d) => ({ day: d, n: value(d) })).filter((d) => d.n > 0)
  const counted = !!key && (isTime(key) || key.startsWith("s:"))
  // Without a search or a day, a project is a list of conversations; their words are one click away.
  const topics = column === null && !query && !!key && isProject(key)
  let left = limit
  return (
    <section className="min-w-0 xl:sticky xl:top-4 xl:max-h-[calc(100vh-2rem)] xl:overflow-auto">
      <h2 className="text-[17px] font-semibold">{row?.name ?? `「${query}」`}{column !== null && `　${name(columns[column])}`}</h2>
      <p className="mb-3 text-[13px] text-muted">{show(sum)}{column === null ? `，${present.length} 天` : <button type="button" className="ml-3 text-accent hover:underline" onClick={() => pick(key, null)}>看全部日子</button>}</p>
      <div className="mb-3.5 flex h-9 items-end gap-px">
        {values.map((v, i) => <button key={i} type="button" disabled={!v} title={`${name(columns[i])}　${show(v)}`} aria-label={name(columns[i])} onClick={() => pick(key, i)} className="flex h-full flex-1 items-end"><i className={`block w-full ${i === column ? "bg-accent" : "bg-[#b5d0f0] hover:bg-accent"}`} style={{ height: `${(v / peak) * 100}%` }} /></button>)}
      </div>
      {present.map(({ day, n }) => {
        if (left <= 0) return null
        const at = columns.findIndex((c) => c.includes(day))
        const heading = <h3 className="mt-4 mb-1 flex justify-between border-t border-line pt-2 text-[13px] font-semibold">{dayName(day)}<small className="font-normal text-muted">{show(n)}</small></h3>
        if (counted) {
          left--
          return (
            <div key={day.date} className="py-0.5 text-[13px]">
              <p className="grid grid-cols-[6.5rem_1fr]"><b className="font-semibold">{dayName(day)}</b><span>{show(n)}{key === "sleep" && `　${day.nights.map((n) => `${clock(n[0].start)}–${clock(n.at(-1)!.end)}`).join("　")}`}</span></p>
              {column !== null && key!.startsWith("a:") && <Fronts day={day} app={key!.slice(2)} />}
              {column !== null && /^a:vrchat$/i.test(key!) && <div className="mt-2"><Records records={day.records.filter((r) => r.key === "vrchat")} label="none" /></div>}
            </div>
          )
        }
        const records = recordsOf(day)
        if (topics) {
          const talks = talksOf(records)
          left -= talks.length
          return <div key={day.date}>{heading}{talks.map((t) => <button key={t.talk} type="button" onClick={() => pick(key, at)} className="flex w-full justify-between gap-3 py-0.5 text-left text-[13px] hover:underline"><span className="truncate">{t.name}</span><span className="text-muted">{t.count}</span></button>)}</div>
        }
        left -= records.length
        return <div key={day.date}>{(column === null || inside.length > 1) && heading}<Records records={records} query={query} label={key ? "none" : "inline"} /></div>
      })}
      {left <= 0 && <button type="button" className="mt-4 text-sm text-accent hover:underline" onClick={() => setLimit(limit + page * 2)}>显示更早的</button>}
    </section>
  )
}

// When this app was the one mostly in front.
function Fronts({ day, app }: { day: Day; app: string }) {
  const at = (bin: number) => clock(day.start + (bin * (day.end - day.start)) / bins)
  const list = runs(day.fronts.map((f) => f?.toLowerCase() === app.toLowerCase())).filter((r) => r.value)
  return <p className="ml-[6.5rem] text-muted">{list.map((r) => `${at(r.a)}–${at(r.b)}`).join("　")}</p>
}
