// One bar for each column, as long as all the rows: what they hold stands on it, and where they hold nothing it says how.
import { useEffect, useMemo, useState, type ReactNode } from "react"
import { byMonth, count, describe, makeupOf, makeupOfValues, measure, ownOf, percent, rowsOf, short, span, textOf, type Field, type Filter, type Table, type Values } from "./data"
import { DayBars, inkOn, labelOf, makeupText, Profile, Slot, Spread, textures, thinned, tipFor, vars, whereOf } from "./marks"

type Props = { table: Table; values: Map<string, Values> | null; months: string[]; filter: Filter; color: string; aimed?: string; onWhere: (condition: string) => void }

export function FieldList({ aimed, ...rest }: Props) {
  const { table } = rest
  const own = ownOf(table)
  const envelope = table.fields.filter((f) => !own.includes(f))
  const [open, setOpen] = useState(() => new Set(aimed ? [aimed] : []))
  const [all, setAll] = useState(!!aimed && envelope.some((f) => f.name === aimed))
  // Two columns that each go down on their own: opening one does not move the other.
  const half = Math.ceil(own.length / 2)
  const list = (fields: Field[]) => (
    <div className="min-w-0 space-y-3.5">
      {fields.map((f, i) => <FieldBar key={f.name} field={f} after={Math.min(i, 16) * 14} open={open.has(f.name)} aimed={f.name === aimed} {...rest}
        onOpen={() => setOpen((now) => { const next = new Set(now); if (!next.delete(f.name)) next.add(f.name); return next })} />)}
    </div>
  )
  return (
    <div>
      <div className="grid gap-x-11 gap-y-3.5 xl:grid-cols-2">{list(own.slice(0, half))}{list(own.slice(half))}</div>
      {envelope.length > 0 && (
        <div className="mt-8">
          <button type="button" aria-expanded={all} onClick={() => setAll(!all)} className="mark -ml-1.5 px-1.5 py-1 text-left text-[13px]"><b className="font-semibold">公共字段</b> <span className="text-muted">{envelope.map((f) => f.name).join("　")}</span></button>
          {all && <div className="mt-3 grid gap-x-11 gap-y-3.5 xl:grid-cols-2">{list(envelope.slice(0, Math.ceil(envelope.length / 2)))}{list(envelope.slice(Math.ceil(envelope.length / 2)))}</div>}
        </div>
      )}
    </div>
  )
}

const kinds = (v: Values | undefined) => (v?.distinct && !v.sizes ? `${short(v.distinct)} 种` : "")

function FieldBar({ field, table, values, months, filter, color, open, aimed, after, onOpen, onWhere }: Omit<Props, "values" | "aimed"> & { field: Field; after: number; values: Map<string, Values> | null; open: boolean; aimed: boolean; onOpen: () => void }) {
  const v = values?.get(field.name)
  const narrowed = filter.where.length > 0 || !!filter.day
  // The catalog already knows the unfiltered makeup; only a filtered one waits for the values.
  const makeup = v ? makeupOfValues(field, v) : narrowed ? null : makeupOf(field, table.parts)
  const [box, setBox] = useState<HTMLElement | null>(null)
  useEffect(() => { if (aimed) box?.scrollIntoView({ block: "center" }) }, [aimed, box])
  return (
    <section ref={setBox} className="appear" style={vars({ "--after": `${after}ms` })}>
      <button type="button" aria-expanded={open} onClick={onOpen} className="mark -mx-1.5 flex w-[calc(100%+0.75rem)] items-baseline gap-3 px-1.5 py-0.5 text-left">
        <b className={`shrink-0 text-[13px] font-semibold ${aimed ? "bg-you px-1 text-[#17191c]" : ""}`}>{field.name}</b>
        <span className="min-w-0 grow truncate text-xs text-muted">{describe(field)}</span>
        <span className="shrink-0 text-xs text-muted">{kinds(v)}</span>
        <span className="w-11 shrink-0 text-right text-xs">{makeup?.base ? percent(makeup.value, makeup.base) : ""}</span>
      </button>
      <div className="mt-2 flex h-6 bg-well text-[11.5px] font-semibold" style={vars({ "--fill": "var(--ink)" })}>
        {!makeup || makeup.base === 0 ? <p className={`px-2 leading-6 font-normal text-muted ${values ? "" : "animate-pulse"}`}>{values ? (v ? "没有数据" : "这些行里还没有这个字段") : ""}</p> : <>
          {makeup.value > 0 && <div key={v ? "held" : "wait"} className={`flex h-full ${v ? "run" : ""}`} style={{ width: `max(${(makeup.value / makeup.base) * 100}%, 2px)` }}>
            {v ? <Held field={field} v={v} held={makeup.value} base={makeup.base} color={color} onWhere={onWhere} /> : <i className="solid grow animate-pulse" style={vars({ "--b": "var(--pale)" })} />}
          </div>}
          {textures.slice(1).filter((t) => makeup[t.key] > 0).map((t) => {
            const share = makeup[t.key] / makeup.base
            return <button key={t.key} type="button" onClick={() => onWhere(whereOf(field.name, t.key))} aria-label={labelOf(t, table.shape)} {...tipFor(labelOf(t, table.shape), `${percent(makeup[t.key], makeup.base)}　${count(makeup[t.key])} 行`)}
              className={`pressable min-w-0 overflow-hidden text-left ${t.key === "silent" ? "" : `flex-none ${t.className}`}`} style={{ width: `max(${share * 100}%, 2px)` }}>
              {share > 0.14 && t.key !== "silent" && <span className="ml-1 bg-ground px-1 font-normal">{t.label}</span>}
            </button>
          })}
        </>}
      </div>
      {open && makeup && <Detail field={field} table={table} v={v} makeup={makeup} months={narrowed ? [] : months} color={color} onWhere={onWhere} />}
    </section>
  )
}

const spread = (v: Values) => v.percentiles && (v.distinct ?? 0) > 20
// The commonest values together are a sliver of the rows, so a ranking would say nothing: show what one looks like.
const scattered = (v: Values) => (v.distinct ?? 0) > 20 && (v.top ?? []).slice(0, 6).reduce((s, t) => s + t.count, 0) < v.filled * 0.05

// What the rows with a value hold: the values one after another, or their course from the smallest to the largest.
function Held({ field, v, held, base, color, onWhere }: { field: Field; v: Values; held: number; base: number; color: string; onWhere: (condition: string) => void }) {
  if (spread(v)) return <div className="grow" style={vars({ "--b": color })} {...tipFor(`中位 ${measure(v.percentiles![50], field.unit)}`, `${measure(v.percentiles![0], field.unit)} – ${measure(v.percentiles![100], field.unit)}`)}><Profile values={v.percentiles!} className="h-full w-full" /></div>
  const top = (v.top ?? []).filter((t) => t.value !== "")
  const flat = !!v.sizes || scattered(v)
  const listed = flat ? [] : top.filter((t) => t.count / base > 0.008)
  const rest = held - listed.reduce((n, t) => n + t.count, 0)
  const example = v.sizes ? `中位 ${measure(v.sizes[50], "bytes")}` : flat && top[0] ? textOf(top[0].value, field.unit) : ""
  return (
    <>
      {listed.map((t, i) => {
        const white = Math.min(0.6, i * 0.13), text = textOf(t.value, field.unit)
        return (
          <button key={JSON.stringify(t.value)} type="button" disabled={!!t.length} onClick={() => onWhere(`${field.name}=${textOf(t.value)}`)} aria-label={text} {...tipFor(text.slice(0, 300), `${percent(t.count, base)}　${count(t.count)} 行`)}
            className="solid pressable mr-px min-w-0 flex-none text-left" style={vars({ "--b": white ? thinned(color, white) : color }, { width: `calc(${(t.count / held) * 100}% - 1px)`, color: inkOn(color, white) })}>
            {t.count / base > 0.07 && <span className="block truncate px-1.5">{text}</span>}
          </button>
        )
      })}
      {rest > 0 && <div className="solid min-w-0 grow font-normal text-muted" style={vars({ "--b": "var(--pale)" })} {...(listed.length ? tipFor("其余的值", `${percent(rest, base)}　${count(rest)} 行`) : tipFor(example.slice(0, 300) || "有值", `${percent(rest, base)}　${count(rest)} 行`))}>
        {example && rest / base > 0.1 && <span className="block truncate px-2 leading-6">{example}</span>}
      </div>}
    </>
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

// All that is known of the column, hanging on a rail below its bar.
function Detail({ field, table, v, makeup, months, color, onWhere }: { field: Field; table: Table; v?: Values; makeup: ReturnType<typeof makeupOf>; months: string[]; color: string; onWhere: (condition: string) => void }) {
  const monthly = useMemo(() => byMonth(table.parts), [table])
  const together = field.together ? table.fields.filter((f) => f.together === field.together && f !== field).map((f) => f.name) : []
  const notes = [
    ["类型", [field.type.toLowerCase(), field.unit].filter(Boolean).join(" · ")], ["说明", describe(field)], ["空值表示", field.empty_meaning], ["采集通道", field.channel], ["同步变更", together.join("、")],
  ].filter(([, text]) => text)
  const top = v?.top ?? []
  return (
    <div className="mt-3 mb-6 space-y-4 border-l-2 border-ink pl-4 text-xs" style={vars({ "--b": color, "--fill": "var(--ink)" })}>
      <dl className="grid grid-cols-[4rem_minmax(0,1fr)] gap-x-3 gap-y-0.5">{notes.map(([name, text]) => <div key={name} className="contents"><dt className="text-muted">{name}</dt><dd className="wrap-anywhere">{text}</dd></div>)}</dl>
      {makeup.base > 0 && (
        <div className="flex flex-wrap items-end gap-x-8 gap-y-3">
          <ul className="w-56">
            {textures.filter((t) => makeup[t.key] > 0).map((t) => (
              <li key={t.key}><button type="button" onClick={() => onWhere(whereOf(field.name, t.key))} className="mark -mx-1.5 flex w-[calc(100%+0.75rem)] items-center gap-2 px-1.5 py-0.5 text-left">
                <i className={`size-2.5 shrink-0 ${t.className}`} /><span className="grow">{labelOf(t, table.shape)}</span><span>{count(makeup[t.key])}</span><span className="w-11 text-right text-muted">{percent(makeup[t.key], makeup.base)}</span>
              </button></li>
            ))}
          </ul>
          {months.length > 1 && (
            <div className="flex items-end gap-0.5" aria-label="逐月填写情况">
              {months.map((m, i) => {
                const parts = monthly.get(m) ?? []
                const has = rowsOf(parts) > 0 && parts.some((p) => p.fields[field.name])
                const of = makeupOf(field, parts)
                return <span key={m} className="w-4 text-center text-[10px] leading-4 text-muted" {...tipFor(m, has ? makeupText(of, table.shape) : "没有数据")}>{has ? <Slot makeup={of} className="h-9 bg-well" /> : <i className="block h-9 border-b border-line" />}{i === 0 || i === months.length - 1 || m.endsWith("-01") ? Number(m.slice(5)) : ""}&#8203;</span>
              })}
            </div>
          )}
        </div>
      )}
      {!v ? null : v.filled === 0 ? <p className="text-muted">从未写入值</p> : <>
        {v.sizes && <Note text="压缩后体积"><Spread values={v.sizes} unit="bytes" /></Note>}
        {v.days && <Note text="每天"><DayBars days={v.days} color={color} tall={40} /></Note>}
        {v.lag_ms && <p>{lagText(v.lag_ms)}</p>}
        {!v.days && spread(v) && <Note text="从小到大"><Spread values={v.percentiles!} unit={field.unit} /></Note>}
        {v.keys && v.objects! > v.filled / 2 ? (
          <Note text={`JSON 对象，${count(v.distinct!)} 种。各键出现比例`}>
            <ul className="grid grid-cols-[repeat(auto-fill,minmax(11rem,1fr))] gap-x-4 gap-y-1">
              {Object.entries(v.keys).map(([key, n]) => <li key={key} {...tipFor(key, `${count(n)} 行`)}><p className="flex justify-between gap-2"><span className="truncate">{key}</span><span className="text-muted">{percent(n, v.objects!)}</span></p><i className="block h-0.5 bg-line"><i className="block h-full bg-ink" style={{ width: `${(n / v.objects!) * 100}%` }} /></i></li>)}
            </ul>
          </Note>
        ) : !v.sizes && !v.days && top.length > 0 && (scattered(v) ? !spread(v) && (
          <Note text={v.distinct === v.filled ? "每行都不同，例如" : "例如"}><p className="line-clamp-4 text-[13px] wrap-anywhere">{textOf((top.find((t) => t.value !== "") ?? top[0]).value, field.unit)}</p></Note>
        ) : (
          <Note text={v.distinct! > top.length ? `最多的 ${top.length} 种` : "所有的值"}>
            <ul>
              {top.map((t) => (
                <li key={JSON.stringify(t.value)}><button type="button" disabled={!!t.length} onClick={() => onWhere(`${field.name}=${textOf(t.value)}`)} title={t.length ? `共 ${count(t.length)} 字符` : textOf(t.value, field.unit)} className="mark -mx-1.5 flex w-[calc(100%+0.75rem)] items-center gap-2.5 px-1.5 py-0.5 text-left">
                  <span className="h-2 w-16 shrink-0 bg-well"><i className="block h-full bg-(--b) ring-1 ring-edge" style={{ width: `${(t.count / top[0].count) * 100}%` }} /></span>
                  <span className="min-w-0 grow truncate">{t.value === "" ? "（空）" : textOf(t.value, field.unit)}</span><span className="shrink-0">{count(t.count)}</span><span className="w-11 shrink-0 text-right text-muted">{percent(t.count, v.filled)}</span>
                </button></li>
              ))}
            </ul>
          </Note>
        ))}
        {v.lengths && v.lengths[100] > 80 && <Note text="长度（字符）"><Spread values={v.lengths} unit="" /></Note>}
      </>}
    </div>
  )
}

const Note = ({ text, children }: { text: string; children: ReactNode }) => <div><p className="mb-1.5 text-muted">{text}</p>{children}</div>
