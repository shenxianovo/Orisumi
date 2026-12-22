import { useQuery } from "@tanstack/react-query"
import { Link } from "@tanstack/react-router"
import type { ReactNode } from "react"
import { read } from "../api"

export function Header({ children, onRefresh }: { children?: ReactNode; onRefresh: () => void }) {
  return (
    <header className="mb-5 flex h-12 items-center gap-x-5 border-b border-line">
      <Link to="/" search={{ view: "day", day: undefined }} className="text-muted hover:text-ink">← 今天</Link>
      <h1 className="text-base font-semibold">原始数据</h1>
      <span className="mr-auto text-sm text-muted">{children}</span>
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
