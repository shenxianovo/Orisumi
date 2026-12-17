import { Link, type LinkProps } from "@tanstack/react-router"
import type { ReactNode } from "react"

// Two layers of the same store: what it means, and what was written down.
const layers = [
  { key: "read", link: { to: "/", search: { range: "recent", metric: "active" } }, label: "概览", hint: "按规则解读后的时长、会话和次数" },
  { key: "raw", link: { to: "/raw", search: { view: "fields", where: [] } }, label: "原始数据", hint: "每张表、每个字段、每一行写下的原样" },
] satisfies { key: string; link: LinkProps; label: string; hint: string }[]

export function Header({ current, children, controls, onRefresh }: {
  current: "read" | "raw"; children?: ReactNode; controls?: ReactNode; onRefresh: () => void
}) {
  return (
    <header className="flex flex-wrap items-center gap-3">
      <h1 className="text-xl font-semibold">Orisumi</h1>
      <nav aria-label="层" className="flex gap-3 text-sm">
        {layers.map((l) => (
          <Link key={l.key} {...l.link} title={l.hint} aria-current={l.key === current ? "page" : undefined}
            className={l.key === current ? "border-b-2 border-stone-900 font-medium" : "border-b-2 border-transparent text-stone-500 hover:text-stone-900"}>{l.label}</Link>
        ))}
      </nav>
      <span className="mr-auto text-sm text-stone-500">{children}</span>
      {controls}
      <button type="button" onClick={onRefresh} className="rounded-md border border-stone-200 px-2.5 py-1 text-sm hover:border-stone-400">刷新</button>
    </header>
  )
}
