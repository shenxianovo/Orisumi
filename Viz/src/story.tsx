import { keepPreviousData, useQuery } from "@tanstack/react-query"
import { Link } from "@tanstack/react-router"
import { useMemo, useState, type PointerEvent } from "react"
import { addDays, assistant, duration, promptsOf, told, typed, weekdayName, type Device, type OverviewRow } from "./data"
import { bins, readDay, storyOf, type Bin, type DayStory, type Project } from "./day"

const clock = new Intl.DateTimeFormat("zh-CN", { hour: "2-digit", minute: "2-digit", hourCycle: "h23" })
const time = (ms: number) => clock.format(ms)

const restNames: Record<NonNullable<Bin["rest"]>, string> = {
  agent_running: "空闲 · Agent 运行中", audio_playing: "空闲 · 播放音频", in_vr: "在 VR 中", idle: "空闲", off: "锁屏或休眠", unknown: "无法判断是否活跃",
}
const restColors: Partial<Record<NonNullable<Bin["rest"]>, string>> = {
  agent_running: "var(--agent)", audio_playing: "var(--audio)", in_vr: "var(--vr)", idle: "var(--idle)", unknown: "var(--idle)",
}

// `palette` fixes each app's color for the whole range, so a color means the same app on every day.
export function Story({ date, first, last, rows, devices, names, palette, onSelect }: {
  date: string; first: string; last: string; rows: OverviewRow[]; devices: Set<string>; names: Map<string, Device>; palette: Map<string, string>
  onSelect: (date: string) => void
}) {
  const query = useQuery({ queryKey: ["day", date], queryFn: ({ signal }) => readDay(date, signal), placeholderData: keepPreviousData })
  const story = useMemo(() => (query.data && !query.isPlaceholderData ? storyOf(query.data, date, devices) : null), [query.data, query.isPlaceholderData, date, devices])
  // While the next day loads, the previous one stays in place, dimmed.
  const [held, setHeld] = useState<{ story: DayStory; date: string } | null>(null)
  if (story && held?.story !== story) setHeld({ story, date })
  const shown = story ?? (query.error ? undefined : held?.story)

  const list = rows.filter((r) => r.date === date && devices.has(r.device))
  const total = (f: (r: OverviewRow) => number) => list.reduce((s, r) => s + f(r), 0)
  const remoteMs = total((r) => r.desktop?.remote_ms ?? 0)
  const desktops = list.flatMap((r) => r.desktop ?? [])
  const known = desktops.some(told)
  const facts = [
    { label: "活跃", value: known ? duration(total((r) => r.desktop?.active_ms ?? 0)) : "无法判断", on: desktops.length > 0 },
    { label: "桌面记录", value: duration(total((r) => r.desktop?.unknown_ms ?? 0)), on: desktops.length > 0 && !known },
    { label: "对助手说", value: `${total(promptsOf).toLocaleString()} 句`, on: total(promptsOf) > 0 },
    { label: "按键", value: `${total((r) => r.desktop?.key_presses ?? 0).toLocaleString()} 次`, on: desktops.some(typed) },
    { label: "网页访问", value: `${total((r) => r.browser?.visits ?? 0).toLocaleString()} 次`, on: total((r) => r.browser?.visits ?? 0) > 0 },
    { label: "VRChat", value: duration(total((r) => r.vrchat?.game_ms ?? 0)), on: total((r) => r.vrchat?.game_ms ?? 0) > 0 },
  ].filter((f) => f.on)
  const step = "press rounded-control bg-well px-3 py-1 text-sm disabled:opacity-40"
  return (
    <div className="space-y-4">
      <section className="space-y-5 rounded-card bg-hero p-6">
        <div className="flex flex-wrap items-start gap-2">
          <h2 className="mr-auto text-3xl font-semibold tracking-tight">
            {Number(date.slice(5, 7))} 月 {Number(date.slice(8))} 日 <span className="text-lg font-normal text-muted">{weekdayName(date)} · {date.slice(0, 4)}</span>
          </h2>
          <button type="button" className={step} disabled={date <= first} onClick={() => onSelect(addDays(date, -1))}>前一天</button>
          <button type="button" className={step} disabled={date >= last} onClick={() => onSelect(addDays(date, 1))}>后一天</button>
          <Link to="/raw" search={{ view: "fields", where: [], day: date }} className={step}>当天原始数据</Link>
        </div>
        {facts.length > 0 ? (
          <dl className="flex flex-wrap gap-x-8 gap-y-3">
            {facts.map((f) => (
              <div key={f.label}>
                <dt className="text-xs text-muted">{f.label}</dt>
                <dd className="text-xl font-medium">{f.value}</dd>
              </div>
            ))}
          </dl>
        ) : !list.length && <p className="text-sm text-muted">所选设备当天无记录。</p>}
        {query.error && <p className="rounded-control bg-red-50 p-3 text-sm text-red-700">读取失败：{query.error.message}</p>}
        {shown
          ? <div className={story ? "" : "opacity-50"} inert={!story}><Clock story={shown} remoteMs={remoteMs} names={names} palette={palette} /></div>
          : !query.error && <p className="h-40 text-sm text-muted">读取中…</p>}
      </section>
      {shown && <div className={story ? "space-y-4" : "space-y-4 opacity-50"} inert={!story}><Talks key={held?.date} story={shown} /><Elsewhere story={shown} /></div>}
    </div>
  )
}

const laneHeight = 36

// Five minutes per column: height is how much of them was active, color is the app in front longest.
function Clock({ story, remoteMs, names, palette }: { story: DayStory; remoteMs: number; names: Map<string, Device>; palette: Map<string, string> }) {
  const [hover, setHover] = useState<number | null>(null)
  const move = (e: PointerEvent<HTMLDivElement>) => {
    const box = e.currentTarget.getBoundingClientRect()
    setHover(Math.max(0, Math.min(bins - 1, Math.floor(((e.clientX - box.left) / box.width) * bins))))
  }
  const span = story.end - story.start
  const at = (ms: number) => `${((ms - story.start) / span) * 100}%`
  const colorOf = (bin: Bin) => (bin.remote ? "var(--level-2)" : palette.get(bin.app?.toLowerCase() ?? "") ?? "var(--app-other)")
  const tick = (i: number) => story.start + (span * i) / bins
  const spoken = hover === null ? [] : story.said.filter((s) => s.at >= tick(hover) && s.at < tick(hover + 1))
  const room = hover === null ? undefined : story.rooms.find((r) => r.start < tick(hover + 1) && r.end > tick(hover))
  const kept = new Set(story.lanes.flatMap((l) => l.bins.filter((b) => b.active === 0).map((b) => b.rest)))
  // Where nothing tells who was there, apps are listed by time in front instead.
  const sure = story.apps.some((a) => a.ms >= 60_000)
  const listed = story.apps.map((a) => ({ name: a.name, ms: sure ? a.ms : a.unsureMs })).filter((a) => a.ms >= 60_000).slice(0, 9)
  const label = "truncate pr-3 text-right text-xs text-muted"
  const swatch = "mr-1.5 inline-block size-2.5 rounded-cell align-[-1px]"
  const app = (a: { name: string; ms: number }) => (
    <li key={a.name}><i className={swatch} style={{ background: palette.get(a.name.toLowerCase()) ?? "var(--app-other)" }} /><span className="text-ink">{a.name}</span> {sure ? "" : "在前台 "}{duration(a.ms)}</li>
  )
  const others = [
    sure && story.unknownMs >= 5 * 60_000 && <li key="unknown"><i className={`${swatch} opacity-45`} style={{ background: "var(--app-other)" }} /><span className="text-ink">无法判断是否活跃</span> {duration(story.unknownMs)}</li>,
    remoteMs >= 60_000 && <li key="remote"><i className={`${swatch} bg-level-2`} /><span className="text-ink">远控其他设备</span> {duration(remoteMs)}</li>,
    ...(["idle", "agent_running", "audio_playing", "in_vr"] as const).filter((r) => kept.has(r)).map((r) => (
      <li key={r}><i className="mr-1.5 inline-block h-[3px] w-3 align-middle" style={{ background: restColors[r] }} />{restNames[r]}</li>
    )),
  ].filter(Boolean)
  if (!story.lanes.length && !story.said.length && !story.rooms.length) return null
  return (
    <div className="space-y-3">
      <div className="grid grid-cols-[6.5rem_1fr]">
        <div>
          {story.lanes.map((l) => <div key={l.device} className={label} style={{ height: laneHeight + 8, lineHeight: `${laneHeight + 20}px` }} title={names.get(l.device)?.name}>{names.get(l.device)?.short ?? l.device}</div>)}
          {story.said.length > 0 && <div className={`${label} h-5 leading-5`}>对助手说</div>}
          {story.rooms.length > 0 && <div className={`${label} h-5 leading-5`}>VRChat</div>}
        </div>
        <div className="relative touch-pan-y" onPointerMove={move} onPointerLeave={() => setHover(null)}>
          {/* A line every three hours, under the marks. */}
          {Array.from({ length: 9 }, (_, i) => <i key={i} className="absolute inset-y-0 w-px bg-ink/10" style={{ left: `${i * 12.5}%` }} />)}
          {story.lanes.map((l) => (
            <svg key={l.device} viewBox={`0 0 ${bins} ${laneHeight}`} preserveAspectRatio="none" shapeRendering="crispEdges" className="relative mb-2 block w-full" style={{ height: laneHeight }} aria-hidden="true">
              {l.bins.map((b, i) => {
                if (b.active > 0) {
                  const h = Math.max(4, b.active * laneHeight)
                  return <rect key={i} x={i} y={laneHeight - h} width={1.02} height={h} fill={colorOf(b)} />
                }
                // Low and faint: the window is known, the person is not.
                if (b.unsure) return <rect key={i} x={i} y={laneHeight * 0.6} width={1.02} height={laneHeight * 0.4} fill={colorOf(b)} opacity={0.45} />
                const fill = b.rest && restColors[b.rest]
                return fill ? <rect key={i} x={i} y={laneHeight - 3} width={1.02} height={3} fill={fill} /> : null
              })}
            </svg>
          ))}
          {story.said.length > 0 && (
            <div className="relative h-5">{story.said.map((s, i) => <i key={i} className="absolute top-1 h-3 w-[2px] rounded-full bg-ink/70" style={{ left: at(s.at) }} />)}</div>
          )}
          {story.rooms.length > 0 && (
            <div className="relative h-5">{story.rooms.map((r, i) => <i key={i} className="absolute top-1.5 h-2 rounded-cell bg-mark" style={{ left: at(r.start), width: `max(2px, calc(${((r.end - r.start) / span) * 100}% - 1px))` }} />)}</div>
          )}
          {hover !== null && (
            <>
              <i className="pointer-events-none absolute inset-y-0 w-px bg-ink/60" style={{ left: `${((hover + 0.5) / bins) * 100}%` }} />
              <div className={`pointer-events-none absolute top-full z-10 mt-5 w-72 space-y-1.5 rounded-control bg-ink p-3 text-xs text-surface ${hover > bins / 2 ? "-translate-x-full" : ""}`}
                style={{ left: `${((hover + 0.5) / bins) * 100}%` }}>
                <p className="opacity-70">{time(tick(hover))}–{time(tick(hover + 1))}</p>
                {story.lanes.map((l) => {
                  const b = l.bins[hover]
                  if (!b.active && !b.rest) return null
                  return (
                    <div key={l.device}>
                      <p>
                        {(b.active > 0 || b.unsure) && <i className="mr-1.5 inline-block h-[3px] w-3 align-middle" style={{ background: colorOf(b) }} />}
                        <span className="font-medium">{b.active > 0 ? (b.remote ? `远控 ${b.remote.replace(/\.local$/, "")}` : b.app ?? "无前台应用") : b.unsure ? `${b.app}（${restNames.unknown}）` : restNames[b.rest!]}</span>
                        <span className="opacity-60"> {names.get(l.device)?.short}</span>
                      </p>
                      {(b.active > 0 || b.unsure) && !b.remote && b.title && <p className="line-clamp-2 opacity-75">{b.title}</p>}
                    </div>
                  )
                })}
                {spoken.length > 0 && <p>对助手说 {spoken.length} 句</p>}
                {room && <p>VRChat · {room.name}</p>}
              </div>
            </>
          )}
        </div>
        <span />
        <div className="relative mt-1 h-4 text-[11px] text-muted">
          {Array.from({ length: 9 }, (_, i) => <span key={i} className={`absolute ${i === 0 ? "" : i === 8 ? "-translate-x-full" : "-translate-x-1/2"}`} style={{ left: `${i * 12.5}%` }}>{i === 8 ? "24" : time(story.start + (span * i) / 8).slice(0, 2)}</span>)}
        </div>
      </div>
      {/* Two rows, named in the device column: what counts as active, and what does not. */}
      <div className="grid grid-cols-[6.5rem_1fr] gap-y-1.5 text-xs text-muted">
        {sure && <>
          <span className={label}>活跃</span>
          <ul className="flex flex-wrap gap-x-4 gap-y-1">{listed.map(app)}</ul>
        </>}
        {(others.length > 0 || !sure) && <>
          <span className={label}>{sure ? "不计入活跃" : "无法判断"}</span>
          <ul className="flex flex-wrap gap-x-4 gap-y-1">
            {!sure && listed.map(app)}
            {others}
          </ul>
        </>}
      </div>
    </div>
  )
}

function Talks({ story }: { story: DayStory }) {
  if (!story.projects.length) return null
  return (
    <section className="space-y-5 rounded-card bg-surface p-6">
      <h3 className="text-lg font-medium">助手对话</h3>
      {story.projects.map((p) => <ProjectTalks key={p.name} project={p} />)}
      {story.quiet > 0 && <p className="text-xs text-muted">另有 {story.quiet} 个无本人发言的会话（如程序派发的任务）。</p>}
    </section>
  )
}

const few = 5

function ProjectTalks({ project }: { project: Project }) {
  const [all, setAll] = useState(false)
  // The longest talks stay when the list is cut; order is always by time.
  const top = new Set([...project.talks].sort((a, b) => b.said.length - a.said.length).slice(0, all ? undefined : few))
  return (
    <div className="space-y-1">
      <h4 className="flex items-baseline gap-2 font-medium" title={project.path ?? undefined}>{project.name}<span className="text-xs font-normal text-muted">{project.said} 句</span></h4>
      <ul>
        {project.talks.filter((t) => top.has(t)).map((t) => (
          <li key={t.id}>
            <details className="group">
              <summary className="press -mx-3 grid cursor-pointer list-none grid-cols-[5.5rem_1fr_auto] items-baseline gap-3 rounded-control px-3 py-1.5 text-sm hover:bg-well">
                <span className="text-xs text-muted">{time(t.start)}{t.end - t.start >= 60_000 && `–${time(t.end)}`}</span>
                <span className="truncate group-open:whitespace-normal">{t.title}</span>
                <span className="text-xs text-muted">{assistant(t.source)} · {t.said.length} 句</span>
              </summary>
              <ol className="my-2 ml-[6.25rem] space-y-2 border-l-2 border-level-1 pl-4 text-sm">
                {t.said.map((s, i) => <li key={i}><span className="mr-2 text-xs text-muted">{time(s.at)}</span><span className="whitespace-pre-wrap">{s.text}</span></li>)}
              </ol>
            </details>
          </li>
        ))}
      </ul>
      {project.talks.length > few && (
        <button type="button" onClick={() => setAll(!all)} className="text-xs text-accent hover:underline">{all ? "收起" : `展开其余 ${project.talks.length - few} 个会话`}</button>
      )}
    </div>
  )
}

function Elsewhere({ story }: { story: DayStory }) {
  // Rooms of a few seconds are passed through on the way to another.
  const rooms = story.rooms.filter((r) => r.end - r.start >= 60_000)
  if (!rooms.length && !story.downloads.length) return null
  return (
    <section className="grid gap-6 rounded-card bg-surface p-6 text-sm md:grid-cols-2">
      {rooms.length > 0 && (
        <div className="space-y-2">
          <h3 className="text-lg font-medium">VRChat 世界</h3>
          <ul className="space-y-1">
            {rooms.map((r, i) => (
              <li key={i} className="grid grid-cols-[3rem_1fr_auto] items-baseline gap-2"><span className="text-xs text-muted">{time(r.start)}</span><span className="truncate" title={r.name}>{r.name}</span><span className="text-xs text-muted">{duration(r.end - r.start)}{r.players > 0 && ` · 同场 ${r.players} 人`}</span></li>
            ))}
          </ul>
        </div>
      )}
      {story.downloads.length > 0 && (
        <div className="space-y-2">
          <h3 className="text-lg font-medium">下载</h3>
          <ul className="space-y-1">{story.downloads.map((d, i) => <li key={i} className="grid grid-cols-[3rem_1fr] items-baseline gap-2"><span className="text-xs text-muted">{time(d.at)}</span><span className="truncate" title={d.name}>{d.name}</span></li>)}</ul>
        </div>
      )}
    </section>
  )
}
