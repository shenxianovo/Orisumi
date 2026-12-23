// What the URL keeps, so a view can be bookmarked or opened directly. Anything malformed falls back to today.
import { dayOf, isDate, thisDay } from "./data"
import { views } from "./hud/nav"
import type { View } from "./world/world"

export type Place = { view: View; day?: string }
export function placeOf({ view, day }: Record<string, unknown>): Place {
  // Spelled out even when absent: the router lays this over the raw query, so an omitted key would keep its raw value.
  return { view: views.find(([v]) => v === view)?.[0] ?? "day", day: typeof day === "string" && isDate(day) && day < thisDay() ? day : undefined }
}
export const placeAt = (ms: number): Place => placeOf({ view: "day", day: dayOf(ms) })
