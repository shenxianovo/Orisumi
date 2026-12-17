import { useState } from "react"
import { Flag } from "./components/ui/controls"
import { duration } from "./data"
import type { pick } from "./events"

type Picked = ReturnType<typeof pick>

const weekdays = ["周一", "周二", "周三", "周四", "周五", "周六", "周日"]
const levels = ["var(--level-0)", "var(--level-1)", "var(--level-2)", "var(--level-3)", "var(--level-4)"]

// Active time by weekday and hour; time on several devices at once counts once.
export function HourGrid({ hours }: { hours: Float64Array }) {
  const max = Math.max(...hours)
  const byHour = Array.from({ length: 24 }, (_, h) => weekdays.reduce((s, _, d) => s + hours[d * 24 + h], 0))
  const peak = byHour.indexOf(Math.max(...byHour))
  if (max <= 0) return <p className="text-sm text-muted">所选设备此时段无活跃记录。</p>
  return (
    <div className="space-y-2">
      <p className="text-sm text-muted">高峰时段 {peak}:00–{peak + 1}:00（合计 {duration(byHour[peak])}），多设备重叠时段不重复计算。</p>
      <div className="inline-grid gap-[2px] text-[10px] text-muted" style={{ gridTemplateColumns: `2.5rem repeat(24, 1.25rem)` }}>
        <span />
        {Array.from({ length: 24 }, (_, h) => <span key={h} className="text-center">{h % 3 === 0 ? h : ""}</span>)}
        {weekdays.map((w, d) => (
          <div key={w} className="contents">
            <span className="pr-1 text-right leading-5">{w}</span>
            {Array.from({ length: 24 }, (_, h) => {
              const v = hours[d * 24 + h]
              const level = v <= 0 ? 0 : Math.min(4, 1 + Math.floor((v / max) * 4))
              return (
                <span key={h} title={`${w} ${h}:00–${h + 1}:00 · 活跃 ${duration(v)}`}
                  className="h-5 rounded-cell" style={{ background: levels[level] }} />
              )
            })}
          </div>
        ))}
      </div>
    </div>
  )
}

function Bars({ items, unit }: { items: { name: string; value: number; extra?: number }[]; unit: "ms" | "count" }) {
  const max = Math.max(...items.map((i) => i.value + (i.extra ?? 0)), 1)
  const format = (v: number) => (unit === "ms" ? duration(v) : `${v.toLocaleString()} 次`)
  return (
    <ol className="space-y-1 text-sm">
      {items.map((i, n) => (
        <li key={i.name} className="grid grid-cols-[1.5rem_11rem_1fr_6.5rem] items-center gap-2">
          <span className="text-right text-xs text-muted">{n + 1}</span>
          <span className="truncate" title={i.name}>{i.name}</span>
          <span className="flex h-2.5">
            <span className="bg-accent" style={{ width: `${(i.value / max) * 100}%` }} />
            {!!i.extra && <span className="bg-level-2" style={{ width: `${(i.extra / max) * 100}%` }} />}
          </span>
          <span className="text-right text-xs tabular-nums text-muted">{format(i.value + (i.extra ?? 0))}</span>
        </li>
      ))}
    </ol>
  )
}

// Time in a remote-control client is left out by default: the person was working on the other device.
export function AppRanking({ apps }: { apps: Picked["apps"] }) {
  const [remote, setRemote] = useState(false)
  const items = apps
    .map((a) => ({ name: a.name, value: a.ms, extra: remote ? a.remoteMs : 0 }))
    .filter((a) => a.value + a.extra > 0)
    .sort((a, b) => b.value + b.extra - (a.value + a.extra))
    .slice(0, 15)
  const remoteTotal = apps.reduce((s, a) => s + a.remoteMs, 0)
  return (
    <div className="space-y-2">
      {remoteTotal > 0 && (
        <Flag label={`计入远控客户端时长（${duration(remoteTotal)}）`} checked={remote} onChange={setRemote} />
      )}
      {items.length ? <Bars items={items} unit="ms" /> : <p className="text-sm text-muted">所选设备此时段无活跃记录。</p>}
    </div>
  )
}

export function SiteRanking({ sites }: { sites: Picked["sites"] }) {
  const items = sites.sort((a, b) => b[1] - a[1]).slice(0, 15).map(([name, value]) => ({ name, value }))
  return items.length ? <Bars items={items} unit="count" /> : <p className="text-sm text-muted">此时段无网页访问记录。</p>
}

const stateColors: Record<string, string> = {
  active: "var(--accent)", remote: "var(--level-2)", idle: "var(--idle)", locked: "#78716c", asleep: "#44403c", session_inactive: "#a8a29e", unknown: "var(--level-0)",
}

const stateNames: Record<string, string> = {
  active: "活跃", remote: "远控其他设备", idle: "空闲", locked: "锁屏", asleep: "休眠", session_inactive: "会话切出", unknown: "无法判断是否活跃",
}

// Where the observed time went, unobserved left out. Remote control is counted on the controlled device, so it is
// taken out of "active" here as `overview` does.
export function StateShare({ states, remoteMs }: { states: Record<string, number>; remoteMs: number }) {
  const entries = Object.entries({ ...states, active: Math.max(0, (states.active ?? 0) - remoteMs), remote: remoteMs }).filter(([k, v]) => k !== "unobserved" && v > 0).sort((a, b) => b[1] - a[1])
  const total = entries.reduce((s, [, v]) => s + v, 0)
  if (!total) return null
  return (
    <div className="space-y-1 text-sm">
      <div className="flex h-3 overflow-hidden rounded-sm">
        {entries.map(([k, v]) => (
          <span key={k} title={`${stateNames[k] ?? k} ${duration(v)}`} style={{ width: `${(v / total) * 100}%`, background: stateColors[k] ?? "var(--level-0)" }} />
        ))}
      </div>
      <p className="text-xs text-muted">
        {entries.map(([k, v]) => (
          <span key={k} className="mr-3 whitespace-nowrap">
            <i className="mr-1 inline-block size-2.5 align-[-1px]" style={{ background: stateColors[k] ?? "var(--level-0)" }} />
            {stateNames[k] ?? k} {duration(v)}（{Math.round((v / total) * 100)}%）
          </span>
        ))}
      </p>
    </div>
  )
}
