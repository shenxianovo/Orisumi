// What the band knows of a day: the nights, the pulse, stress, blood oxygen, and the steps while no device was in use.
import { clock, duration } from "../data"
import { bins, type Day } from "../range"
import { timed } from "../tracks"
import { before, curveNames, type Curve, type Detail, type Vitals } from "../world/model"
import { day as tone, type Colors } from "../world/paint"
import { curveKinds, curves } from "../world/scene-day"
import type { Hit, World } from "../world/world"
import { Panel, rowsOf } from "./panel"
import { Records, reveal, type Row } from "./records"
import { mean, span } from "./summary"

const beatsIn = (detail: Detail, a: number, b: number) => detail.measured.pulse.slice(Math.max(0, Math.floor(a) + before), Math.max(0, Math.ceil(b) + before)).flatMap((h) => h ?? [])
export const stepsIn = (detail: Detail, a: number, b: number) => detail.steps.slice(Math.max(0, Math.round(a * 5)), Math.max(0, Math.round(b * 5))).reduce((n, v) => n + v, 0)

const Head = ({ children }: { children: string }) => <h3 className="mt-5 mb-1 text-xs text-muted first:mt-0">{children}</h3>

// ---- asleep, or away ----

const stages: [string, string, number, string][] = [["deep", "深睡", 1, tone.deep], ["light", "浅睡", 0.68, tone.light], ["rem", "快速眼动", 0.38, tone.rem], ["asleep", "睡着", 0.68, tone.plain], ["awake", "醒着", 0.06, tone.other]]

// One rest can hold two reports, if somebody got up for a moment: the longer one counts for more.
function vitalsOf(reports: Vitals[]) {
  const over = (of: (v: Vitals) => number | null) => {
    const own = reports.flatMap((r) => { const v = of(r); return v === null ? [] : [{ v, ms: r.end - r.start }] })
    return own.length ? Math.round(own.reduce((n, o) => n + o.v * o.ms, 0) / own.reduce((n, o) => n + o.ms, 0)) : undefined
  }
  const lowest = reports.flatMap((r) => r.lowest ?? [])
  return [
    { name: "血氧", value: over((r) => r.spo2), unit: "%", note: lowest.length ? `最低 ${Math.min(...lowest)}%` : undefined },
    { name: "心率变异性", value: over((r) => r.hrv), unit: "毫秒", note: undefined },
    { name: "呼吸", value: over((r) => r.breaths), unit: "次/分", note: undefined },
  ].filter((v) => v.value !== undefined)
}

export function RestPanel({ hit, world, days, day, detail, onPick, onChoose, onClose }: { hit: Extract<Hit, { kind: "rest" }>; world: World; days: Day[]; day: Day; detail: Detail; onPick: (hit: Hit) => void; onChoose: (row: Row) => void; onClose: () => void }) {
  const { a, b, asleep } = hit.rest
  const [from, to] = [world.timeAt(a), world.timeAt(b)]
  const beats = beatsIn(detail, a, b), steps = Math.round(stepsIn(detail, a, b))
  const pulse = beats.length > 0 && `心率 ${span(beats)}`
  const big = `${clock(from)}–${clock(to)}`
  if (!asleep) {
    const rows = rowsOf([day], (r) => timed(r) && r.at >= from && r.at < to)
    return (
      <Panel title="没用设备" big={big} note={duration(to - from)} below={[steps > 0 && `走了 ${steps.toLocaleString("en")} 步`, pulse].filter(Boolean).join("　")} onClose={onClose}>
        {rows.length > 0 && <Records key={a} rows={rows} named onChoose={onChoose} />}
      </Panel>
    )
  }
  const night = detail.night.filter((s) => s.end > from && s.start < to)
  const x = (ms: number) => ((ms - from) / (to - from)) * 1000
  const sums = stages.map(([key, name, , color]) => ({ name, color, ms: night.filter((s) => s.stage === key).reduce((n, s) => n + s.end - s.start, 0) })).filter((s) => s.ms > 0)
  const vitals = vitalsOf(detail.vitals.filter((v) => v.end > from && v.start < to))
  const slept = night.filter((s) => s.stage !== "awake").reduce((n, s) => n + s.end - s.start, 0)
  // The last things before it and the first ones after, whichever day they belong to.
  const all = rowsOf(days, timed), hour = 3_600_000
  const [last, first] = [all.filter((r) => r.record.at < from && r.record.at > from - 3 * hour).slice(-2), all.filter((r) => r.record.at >= to && r.record.at < to + 3 * hour).slice(0, 2)]
  const [low, high] = [Math.min(...beats) - 3, Math.max(...beats) + 3]
  // Somebody may have got up in between, or lain down again by day. The night after this day is the next day's.
  const sleeps = world.sleeps, among = sleeps.length > 1 && sleeps.some((r) => r.a === a)
  const line = detail.measured.pulse.flatMap((h, i) => (h && i - before >= a - 1 && i - before < b ? [`${x(world.timeAt(i - before + 0.5))} ${40 - ((h - low) / (high - low)) * 36}`] : []))
  return (
    <Panel title="睡眠" color={tone.rem} big={big} note={duration(slept)} below={[among && `一共 ${duration(day.asleepMs)}`, pulse].filter(Boolean).join("　")} onClose={onClose}>
      {among && (
        <ul className="mb-3 -ml-1.5 flex flex-wrap gap-1">
          {sleeps.map((r) => <li key={r.a}><button type="button" aria-pressed={r.a === a} onClick={() => onPick(world.asleep(r))} className={`mark px-1.5 py-0.5 ${r.a === a ? "font-semibold" : "text-muted"}`}>{clock(world.timeAt(r.a))}–{clock(world.timeAt(r.b))}</button></li>)}
        </ul>
      )}
      <div {...reveal(1)}>
        <svg viewBox="0 0 1000 120" preserveAspectRatio="none" className="block h-30 w-full" aria-hidden>
          {line.length > 1 && <path d={`M${line.join("L")}`} className="fill-none" stroke={tone.heart} strokeWidth={2} vectorEffect="non-scaling-stroke" />}
          {night.map((s) => { const [, , deep, color] = stages.find(([key]) => key === s.stage) ?? stages[3]; return <rect key={s.start} x={x(s.start)} y={50} width={Math.max(0, x(s.end) - x(s.start))} height={70 * deep} fill={color} /> })}
          <path d="M0 50H1000" className="stroke-ink" strokeWidth={1.5} vectorEffect="non-scaling-stroke" />
        </svg>
      </div>
      <ul className="mt-3 space-y-1">
        {sums.map((s, i) => (
          <li key={s.name} {...reveal(i + 2, "flex items-center gap-2")}>
            <i className="size-2.5 shrink-0" style={{ background: s.color }} /><span className="grow">{s.name}</span>
            <span>{duration(s.ms)}</span><span className="w-10 text-right text-xs text-muted">{Math.round((s.ms / (to - from)) * 100)}%</span>
          </li>
        ))}
      </ul>
      {vitals.length > 0 && (
        <dl {...reveal(sums.length + 2, "mt-4 flex flex-wrap gap-x-6 gap-y-2")}>
          {vitals.map(({ name, value, unit, note }) => <div key={name}><dt className="text-xs text-muted">{name}</dt><dd className="whitespace-nowrap"><span className="wide text-[15px]">{value}</span><span className="ml-0.5 text-xs text-muted">{unit}{note && <span className="ml-2">{note}</span>}</span></dd></div>)}
        </dl>
      )}
      {last.length > 0 && <><Head>睡前</Head><Records key={`${a} last`} rows={last} named after={6} onChoose={onChoose} /></>}
      {first.length > 0 && <><Head>醒来之后</Head><Records key={`${a} first`} rows={first} named after={8} onChoose={onChoose} /></>}
    </Panel>
  )
}

// ---- the pulse, stress, and blood oxygen ----

// What was going on in five minutes, in few words.
function doing(bin: number, world: World, day: Day, detail: Detail): { title: string; text?: string } {
  const [a, b] = [world.timeAt(bin), world.timeAt(bin + 1)]
  if (detail.night.some((s) => s.stage !== "awake" && s.start < b && s.end > a)) return { title: "睡眠" }
  if (bin < 0) return { title: "" }
  const steps = Math.round(stepsIn(detail, bin, bin + 1))
  if (steps >= 100) return { title: "走路", text: `${steps} 步` }
  const app = day.states[bin] === "vr" ? "VRChat" : day.share[bin] > 0.04 ? day.fronts[bin] : undefined
  if (!app) return { title: day.states[bin] === "unsure" ? "无法判断" : "没用设备" }
  const inside = detail.fronts.filter((f) => f.a < b && f.b > a && f.title && f.app.toLowerCase() === app.toLowerCase()).map((f) => ({ title: f.title, ms: Math.min(b, f.b) - Math.max(a, f.a) }))
  return { title: app, text: inside.sort((x, y) => y.ms - x.ms)[0]?.title }
}

// The highest or the lowest, no two of them within half an hour.
function peaks(list: { bin: number; v: number }[], n: number) {
  const out: typeof list = []
  for (const p of list) if (out.length < n && out.every((o) => Math.abs(o.bin - p.bin) >= 6)) out.push(p)
  return out
}

// Only the pulse has one in every five minutes, so the readings of the others are counted. Blood oxygen is of interest where it
// is low, and lies so close together that a decimal is needed to tell two means apart.
export function CurvePanel({ hit, world, day, detail, colors, onPick, onClose }: { hit: Extract<Hit, { kind: Curve }>; world: World; day: Day; detail: Detail; colors: Colors; onPick: (hit: Hit) => void; onClose: () => void }) {
  const { kind, bin: at } = hit, { tint, unit } = curves[kind], oxygen = kind === "oxygen"
  const known = detail.measured[kind].flatMap((v, i) => (v ? [{ bin: i - before, v }] : []))
  const own = known.some((k) => k.bin >= 0) ? known.filter((k) => k.bin >= 0) : known
  const sorted = own.toSorted((x, y) => y.v - x.v)
  if (!sorted.length) return null // of the day that has just been turned to
  const [high, low] = [sorted[0].v, sorted.at(-1)!.v], average = (list: number[]) => (oxygen ? mean(list).toFixed(1) : Math.round(mean(list)))
  const groups = [...Map.groupBy(own, (k) => doing(k.bin, world, day, detail).title)].filter(([, l]) => l.length >= 3).map(([name, l]) => ({ name, n: l.length, v: mean(l.map((k) => k.v)), shown: average(l.map((k) => k.v)) })).sort((x, y) => (oxygen ? x.v - y.v : y.v - x.v)).slice(0, 9)
  const row = ({ bin, v }: { bin: number; v: number }, i: number) => {
    const { title, text } = doing(bin, world, day, detail), on = bin === at
    return (
      <li key={bin} {...reveal(i)}>
        <button type="button" aria-current={on || undefined} onClick={() => onPick({ kind, bin })} className={`grid w-full cursor-pointer grid-cols-[2.9rem_2.4rem_minmax(0,1fr)] items-baseline gap-x-2 border-l-3 border-transparent py-1 pr-1 pl-2 text-left hover:bg-well ${on ? "small:border-you" : ""}`}>
          <time className="text-xs text-muted">{clock(world.timeAt(bin))}</time><span className="wide text-[15px]">{Math.round(v)}</span>
          <span className="truncate">{title}{text && <span className="ml-2 text-muted">{text}</span>}</span>
        </button>
      </li>
    )
  }
  const [tops, lows] = [oxygen ? [] : peaks(sorted, 5), peaks(own.toSorted((x, y) => x.v - y.v), oxygen ? 6 : 3)]
  const picked = [...tops, ...lows].some((p) => p.bin === at) ? undefined : known.find((k) => k.bin === at)
  // Another one is looked at for the same time.
  const turn = (kind: Curve) => {
    const [next] = world.parts.curves[kind].toSorted((x, y) => Math.abs(x.bin - at) - Math.abs(y.bin - at))
    onPick({ kind, bin: next.bin })
  }
  const title = curveKinds.filter((k) => world.parts.curves[k].length).map((k) => (
    <button key={k} type="button" aria-pressed={k === kind} onClick={() => turn(k)} className={`mark -my-1 mr-4 flex items-center gap-1.5 border-b-3 py-0.5 ${k === kind ? "border-you" : "border-transparent font-normal text-muted"}`}>
      <i className="size-2.5 ring-1 ring-edge" style={{ background: curves[k].tint }} />{curveNames[k]}
    </button>
  ))
  return (
    <Panel title={<span className="flex">{title}</span>} big={span(own.map((k) => k.v))} unit={unit} note={`平均 ${average(own.map((k) => k.v))}`} onClose={onClose}>
      {picked && <ul>{row(picked, 1)}</ul>}
      {tops.length > 0 && <><Head>最高</Head><ul>{tops.map((p, i) => row(p, i + 2))}</ul></>}
      <Head>最低</Head><ul>{lows.map((p, i) => row(p, i + 7))}</ul>
      {groups.length > 1 && <>
        <Head>平均</Head>
        <ul>
          {groups.map((g, i) => (
            <li key={g.name} {...reveal(i + 10, "py-1 pl-2.5")}>
              <p className="flex items-center gap-2">
                <i className="size-2.5 shrink-0 ring-1 ring-edge" style={{ background: g.name === "睡眠" ? tone.rem : colors.get(g.name.toLowerCase()) ?? tone.other }} />
                <span className="min-w-0 grow truncate">{g.name}</span><span className="text-xs text-muted">{kind === "pulse" ? duration(g.n * 300_000) : `${g.n} 次`}</span><span className={`wide text-right text-[15px] ${oxygen ? "w-10" : "w-8"}`}>{g.shown}</span>
              </p>
              {/* Where it lies between the lowest and the highest of the day: a bar from zero would be the same for all. */}
              <i className="relative mt-1.5 mb-1 block h-0.5 bg-line"><i className="absolute -top-[3px] h-2 w-1" style={{ left: `calc(${((g.v - low) / (high - low || 1)) * 100}% - 2px)`, background: tint }} /></i>
            </li>
          ))}
        </ul>
      </>}
    </Panel>
  )
}

// ---- the steps ----

// Minutes with steps; standing still for a while does not end a walk.
function walksOf(detail: Detail) {
  const out: { a: number; b: number; n: number }[] = []
  detail.steps.forEach((n, m) => {
    if (n <= 4) return
    const last = out.at(-1)
    if (last && m - last.b <= 5) last.b = m + 1; else out.push({ a: m, b: m + 1, n: 0 })
  })
  for (const w of out) w.n = stepsIn(detail, w.a / 5, w.b / 5)
  return out.filter((w) => w.n >= 20)
}
const middle = (w: { a: number; b: number }) => Math.floor((w.a + w.b) / 10)
export const longestWalk = (detail: Detail) => { const [most] = walksOf(detail).sort((x, y) => y.n - x.n); return most && middle(most) }
// The walk a bin of the line is part of; of two, the longer one.
export const walkAt = (detail: Detail, bin: number) => walksOf(detail).filter((w) => w.a < bin * 5 + 5 && w.b > bin * 5).sort((x, y) => y.n - x.n)[0]

export function WalkPanel({ world, detail, picked, onPick, onClose }: { world: World; detail: Detail; picked?: number; onPick: (bin: number) => void; onClose: () => void }) {
  const walks = walksOf(detail), most = Math.max(...walks.map((w) => w.n))
  const all = Math.round(stepsIn(detail, 0, bins)), other = all - Math.round(walks.reduce((n, w) => n + w.n, 0))
  return (
    <Panel title="步数" big={all} unit="步" onClose={onClose}>
      <ul>
        {walks.map((w, i) => (
          <li key={w.a} {...reveal(i + 1)}>
            <button type="button" aria-pressed={picked === middle(w)} onClick={() => onPick(middle(w))} className={`mark block w-full px-1.5 py-1 text-left ${picked !== undefined && picked !== middle(w) ? "opacity-45" : ""}`}>
              <span className="flex items-baseline gap-3"><time className="grow">{clock(world.timeAt(w.a / 5))}–{clock(world.timeAt(w.b / 5))}</time><span className="text-xs text-muted">{w.b - w.a} 分</span><span className="wide w-14 text-right text-[15px]">{Math.round(w.n).toLocaleString("en")}</span></span>
              <i className="mt-1 block h-0.5 bg-line"><i className="block h-full bg-current" style={{ width: `${(w.n / most) * 100}%` }} /></i>
            </button>
          </li>
        ))}
      </ul>
      {other > 0 && <p className="mt-2 flex justify-between text-muted"><span>零散</span><span className="pr-1.5">{other.toLocaleString("en")}</span></p>}
    </Panel>
  )
}
