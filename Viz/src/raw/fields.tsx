import { useState } from "react"
import {
  byMonth, count, describe, makeupOf, makeupOfValues, percent, rowsOf, span, textOf, type Field, type Filter, type Table, type Values,
} from "./data"
import { Days, MakeupBar, makeupText, Rug, silence, textures } from "./marks"

export function FieldList({ table, values, months, filter, onWhere, onDay }: {
  table: Table; values: Map<string, Values> | null; months: string[]; filter: Filter
  onWhere: (condition: string) => void; onDay: (day: string) => void
}) {
  // The observation time leads: its days are what the page can be narrowed to.
  const time = table.fields.filter((f) => f.name === timeOf(table))
  const own = [...time, ...table.fields.filter((f) => f.declared)]
  const envelope = table.fields.filter((f) => !f.declared && !time.includes(f))
  const narrowed = filter.where.length > 0 || !!filter.day
  const row = (f: Field) => (
    <FieldRow key={f.name} field={f} table={table} values={values?.get(f.name)} asked={!!values} months={months} narrowed={narrowed}
      day={f.name === timeOf(table) ? filter.day : undefined} onWhere={onWhere} onDay={f.name === timeOf(table) ? onDay : undefined} />
  )
  return (
    <div className="space-y-6">
      <div>{own.map(row)}</div>
      {envelope.length > 0 && (table.shape === "shared" ? <div>{envelope.map(row)}</div> : (
        <details>
          <summary className="cursor-pointer text-sm text-stone-600">公共字段：{envelope.map((f) => f.name).join("、")}</summary>
          <div className="mt-2">{envelope.map(row)}</div>
        </details>
      ))}
    </div>
  )
}

// The column the CLI's --from and --to cut by.
export const timeOf = (table: Table) =>
  ({ _coverage: "start_at", _runs: "started_at", _progress: "" })[table.table.split(".")[1]] ?? "at"

function FieldRow({ field, table, values, asked, months, narrowed, day, onWhere, onDay }: {
  field: Field; table: Table; values?: Values; asked: boolean; months: string[]; narrowed: boolean; day?: string
  onWhere: (condition: string) => void; onDay?: (day: string) => void
}) {
  // The catalog already knows the unfiltered makeup; only a filtered one waits for the values.
  const makeup = values ? makeupOfValues(field, values) : narrowed ? null : makeupOf(field, table.parts)
  const monthly = byMonth(table.parts)
  return (
    <section className="grid gap-x-6 gap-y-2 border-t border-stone-200 py-3 md:grid-cols-[15rem_13rem_minmax(0,1fr)]">
      <div className="min-w-0">
        <h3 className="font-mono text-[13px] font-medium break-all">{field.name}
          <span className="ml-2 font-sans text-[11px] font-normal text-stone-500">{[field.type.toLowerCase(), field.unit].filter(Boolean).join(" · ")}</span>
        </h3>
        <p className="text-xs text-stone-600">{describe(field)}</p>
        {field.empty_meaning && <p className="text-xs text-stone-500">空值表示 {field.empty_meaning}</p>}
        {field.channel && <p className="text-xs text-stone-500">采集通道 <span className="font-mono">{field.channel}</span></p>}
        {field.together && <p className="text-xs text-stone-500">与 <span className="font-mono">{table.fields.filter((f) => f.together === field.together && f !== field).map((f) => f.name).join("、")}</span> 同步变更</p>}
      </div>
      <div className="space-y-1.5">
        {makeup && makeup.base > 0 ? (
          <>
            <MakeupBar makeup={makeup} shape={table.shape} />
            <ul className="text-xs text-stone-600">
              {textures.filter((t) => makeup[t.key] > 0).map((t) => (
                <li key={t.key} className="flex justify-between">
                  <button type="button" className="hover:text-stone-950 hover:underline"
                    onClick={() => onWhere(t.key === "empty" ? `${field.name}=` : `${field.name}:${t.key === "silent" ? "null" : t.key}`)}>
                    {t.key === "silent" ? silence(table.shape) : t.label}
                  </button>
                  <span className="tabular-nums" title={count(makeup[t.key])}>{percent(makeup[t.key], makeup.base)}</span>
                </li>
              ))}
            </ul>
          </>
        ) : <p className="text-xs text-stone-400">{makeup || asked ? "无数据" : "统计中…"}</p>}
        {!narrowed && months.length > 1 && (
          <div className="flex items-end gap-px pt-0.5" aria-label="逐月填写情况">
            <span className="mr-1 text-[11px] text-stone-500">{Number(months[0].slice(5))} 月</span>
            {months.map((m) => {
              const parts = monthly.get(m) ?? []
              const has = rowsOf(parts) > 0 && parts.some((p) => p.fields[field.name])
              const monthMakeup = makeupOf(field, parts)
              return (
                <span key={m} title={has ? `${m}：${makeupText(monthMakeup, table.shape)}` : `${m}：无数据`}>
                  {has ? <MakeupBar makeup={monthMakeup} shape={table.shape} vertical /> : <span className="block h-6 w-2 border-b border-stone-300" />}
                </span>
              )
            })}
            <span className="ml-1 text-[11px] text-stone-500">{Number(months.at(-1)!.slice(5))} 月</span>
          </div>
        )}
      </div>
      <div className="min-w-0">{asked && !values ? <p className="text-xs text-stone-400">当前筛选的行中尚无此字段</p> : values ? <Content field={field} values={values} day={day} onWhere={onWhere} onDay={onDay} />
        : <div className="h-8 animate-pulse bg-stone-100" />}</div>
    </section>
  )
}

// A source's own time against the moment it was observed: live capture, or a history read back later.
function lagText(lag: number[]) {
  const before = lag.filter((v) => v < 0).length
  const live = Math.min(100, lag.filter((v) => v < 60_000).length - before)
  const early = lag[0] < 0 ? `；部分记录时间晚于观测时间（最多晚 ${-lag[0] < 1000 ? "不到 1 秒" : span(-lag[0])}）` : ""
  if (before <= 1 && lag[100] < 60_000) return `均在发生后 1 分钟内观测到${early}`
  return `${live < 1 ? "几乎均为事后补采" : `${live}% 在发生后 1 分钟内观测到`}；中位延迟 ${lag[50] >= 0 && lag[50] < 60_000 ? "1 分钟内" : span(lag[50])}，最大 ${span(lag[100])}${early}`
}

const isFlag = (v: Values) => !!v.top?.length && v.distinct! <= 2 && v.top.every((t) => t.value === 0 || t.value === 1)

// The drawing follows the data, not the field's name: repeated values are ranked, continuous ones get a distribution.
function Content({ field, values, day, onWhere, onDay }: {
  field: Field; values: Values; day?: string; onWhere: (condition: string) => void; onDay?: (day: string) => void
}) {
  const [all, setAll] = useState(false)
  if (values.filled === 0) return <p className="text-xs text-stone-400">从未写入值</p>
  if (values.sizes) return <Note text="压缩后体积（展开原始行可查看解压内容）"><Rug values={values.sizes} unit="bytes" /></Note>
  if (values.days) return (
    <div className="space-y-1">
      <Days days={values.days} selected={day} onPick={onDay} />
      {values.lag_ms && <p className="text-xs text-stone-500">{lagText(values.lag_ms)}</p>}
    </div>
  )
  if (values.keys && values.objects! > values.filled / 2) return (
    <Note text={`JSON 对象（${count(values.distinct!)} 种），各键出现比例：`}>
      <ul className="flex flex-wrap gap-1">
        {Object.entries(values.keys).map(([key, n]) => (
          <li key={key} title={`${count(n)} 行`} className="relative overflow-hidden rounded-sm bg-stone-100 px-1.5 py-0.5 font-mono text-[11px] text-stone-800">
            <i className="absolute inset-y-0 left-0 bg-sky-200" style={{ width: `${(n / values.objects!) * 100}%` }} />
            <span className="relative">{key} <span className="text-stone-500">{percent(n, values.objects!)}</span></span>
          </li>
        ))}
      </ul>
    </Note>
  )
  const top = values.top ?? []
  const distinct = values.distinct ?? 0
  const pick = (t: (typeof top)[number]) => (t.length ? undefined : () => onWhere(`${field.name}=${textOf(t.value)}`))

  if (isFlag(values)) {
    const on = top.find((t) => t.value === 1)?.count ?? 0
    return (
      <div className="w-70 text-xs">
        <span className="flex h-2.5 bg-stone-300"><i className="bg-sky-700" style={{ width: `${(on / values.filled) * 100}%` }} /></span>
        <p className="mt-1 flex justify-between text-stone-600">
          <button type="button" className="hover:underline" onClick={() => onWhere(`${field.name}=1`)}>1 · {count(on)}</button>
          <button type="button" className="hover:underline" onClick={() => onWhere(`${field.name}=0`)}>0 · {count(values.filled - on)}</button>
        </p>
      </div>
    )
  }
  const head = `${count(distinct)} 种值`
  // The commonest values together are a sliver of the rows, so a ranking would say nothing: show what one looks like.
  if (distinct > 20 && top.slice(0, 6).reduce((s, t) => s + t.count, 0) < values.filled * 0.05) {
    if (values.percentiles) return <Rug values={values.percentiles} unit={field.unit} />
    return (
      <Note text={`${distinct === values.filled ? "每行唯一" : head}，示例：`}>
        <p className="line-clamp-2 font-mono text-xs break-all text-stone-700">{textOf((top.find((t) => t.value !== "") ?? top[0]).value)}</p>
        {values.lengths && values.lengths[100] > 80 && <Note text="长度（字符）"><Rug values={values.lengths} unit="" /></Note>}
      </Note>
    )
  }
  const numeric = values.percentiles && distinct > 20
  const listed = top.slice(0, all ? top.length : numeric ? 3 : 6)
  return (
    <div className="space-y-2">
      {numeric && <Rug values={values.percentiles!} unit={field.unit} />}
      <ul className="text-xs">
        {listed.map((t) => (
          <li key={JSON.stringify(t.value)} className="flex items-center gap-2">
            <span className="w-14 flex-none text-right tabular-nums text-stone-500" title={count(t.count)}>{percent(t.count, values.filled)}</span>
            <span className="h-2 w-20 flex-none bg-stone-100"><i className="block h-full bg-sky-700" style={{ width: `${(t.count / top[0].count) * 100}%` }} /></span>
            <button type="button" disabled={!pick(t)} onClick={pick(t)} title={t.length ? `共 ${count(t.length)} 字符（仅显示开头）` : textOf(t.value, field.unit)}
              className="min-w-0 truncate text-left font-mono text-stone-800 enabled:hover:text-sky-800 enabled:hover:underline">
              {t.value === "" ? <em className="font-sans text-stone-500 not-italic">（空）</em> : textOf(t.value, field.unit)}
            </button>
          </li>
        ))}
      </ul>
      <p className="text-xs text-stone-500">{head}
        {top.length > listed.length && <button type="button" onClick={() => setAll(true)} className="ml-2 text-sky-800 hover:underline">展开前 {top.length} 种</button>}
      </p>
    </div>
  )
}

function Note({ text, children }: { text: string; children: React.ReactNode }) {
  return <div className="space-y-1"><p className="text-xs text-stone-500">{text}</p>{children}</div>
}
