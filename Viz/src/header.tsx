import { useQuery } from "@tanstack/react-query"
import { Link, type LinkProps } from "@tanstack/react-router"
import type { ReactNode } from "react"
import { read } from "./api"

// Two layers of the same store: what it means, and what was written down.
const layers = [
  { key: "read", link: { to: "/", search: { range: "recent", metric: "active" } }, label: "概览", hint: "每日活动与时段统计" },
  { key: "raw", link: { to: "/raw", search: { view: "fields", where: [] } }, label: "原始数据", hint: "数据库原始表、字段与行" },
] satisfies { key: string; link: LinkProps; label: string; hint: string }[]

export function Header({ current, children, controls, onRefresh }: {
  current: "read" | "raw"; children?: ReactNode; controls?: ReactNode; onRefresh: () => void
}) {
  return (
    <header className="flex flex-wrap items-center gap-3">
      <h1 className="text-xl font-semibold">Orisumi</h1>
      <nav aria-label="主导航" className="flex gap-3 text-sm">
        {layers.map((l) => (
          <Link key={l.key} {...l.link} title={l.hint} aria-current={l.key === current ? "page" : undefined}
            className={l.key === current ? "border-b-2 border-accent font-medium" : "border-b-2 border-transparent text-muted hover:text-ink"}>{l.label}</Link>
        ))}
      </nav>
      <span className="mr-auto text-sm text-muted">{children}</span>
      {controls}
      <button type="button" onClick={onRefresh} title="重新从本地数据库读取" className="press rounded-control bg-well px-3 py-1 text-sm">刷新</button>
    </header>
  )
}

// Which program and which store the numbers came from; they differ between a checkout and an installed release.
export function About() {
  const about = useQuery({ queryKey: ["about"], queryFn: async () => JSON.parse(await read("/api/about")) as { version: string; store: string | null } })
  if (!about.data) return null
  return <footer className="pt-4 text-xs text-muted">orisumi {about.data.version.replace(/(\+\w{8})\w+/, "$1")} · {about.data.store ?? "默认目录"}</footer>
}
