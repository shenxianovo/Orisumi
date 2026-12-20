import { useQuery } from "@tanstack/react-query"
import { Link, useSearch } from "@tanstack/react-router"
import type { ReactNode } from "react"
import { read } from "./api"

// Three questions about what the records mean, and what was written down.
const pages = [["/", "一天"], ["/projects", "项目"], ["/rhythm", "作息"]] as const
const tab = { className: "flex h-12 items-center border-b-2 border-transparent text-muted hover:text-ink" }
const here = { className: "flex h-12 items-center border-b-2 border-ink font-semibold" }

export function Header({ children, controls, onRefresh }: { children?: ReactNode; controls?: ReactNode; onRefresh: () => void }) {
  const { range, day } = useSearch({ strict: false }) as { range?: string; day?: string }
  return (
    <header className="mb-5 flex flex-wrap items-center gap-x-6 border-b border-line">
      <h1 className="text-base font-semibold">Orisumi</h1>
      <nav aria-label="主导航" className="flex gap-6">
        {pages.map(([to, label]) => (
          <Link key={to} to={to} search={{ range: range ?? "recent", day }} activeOptions={{ exact: true, includeSearch: false }} inactiveProps={tab} activeProps={here}>{label}</Link>
        ))}
        <Link to="/raw" search={{ view: "fields", where: [] }} activeOptions={{ includeSearch: false }} inactiveProps={tab} activeProps={here}>原始数据</Link>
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
  return <footer className="pt-10 text-xs text-muted">orisumi {about.data.version.replace(/(\+\w{8})\w+/, "$1")} · {about.data.store ?? "默认目录"}</footer>
}
