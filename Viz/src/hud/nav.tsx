// The way from one view to another, in the same place on every page.
import type { ReactNode } from "react"
import type { View } from "../world/world"

export type Look = View | "map"
export const views: [Look, string][] = [["day", "一天"], ["month", "一个月"], ["year", "一年"], ["apps", "应用"], ["map", "地点"]]

export function Nav({ on, raw, tight, children, onView }: { on: Look | "raw"; raw: (className: string) => ReactNode; tight?: boolean; children: ReactNode; onView: (view: Look) => void }) {
  const look = (chosen: boolean) => `mark border-y-3 border-t-transparent px-2.5 py-1 small:px-1.5 ${chosen ? "border-b-you font-semibold" : "border-b-transparent text-muted"}`
  return (
    <nav className="absolute top-7 right-5.5 z-20 flex items-center gap-1 text-sm small:top-2 small:right-auto small:left-2 small:gap-0.5 max-[359px]:text-xs max-[359px]:[&>.mark]:px-1">
      {children}
      {views.map(([v, name]) => <button key={v} type="button" aria-pressed={on === v} onClick={() => onView(v)} className={look(on === v)}>{name}</button>)}
      {raw(`${look(on === "raw")} ml-3 small:ml-1 ${tight ? "narrow:hidden" : ""}`)}
    </nav>
  )
}
