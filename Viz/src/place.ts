// What the URL keeps, so a view can be bookmarked or opened directly. Anything malformed falls back to today.
import { dayOf, isDate, thisDay } from "./data"
import { views, type Look } from "./hud/nav"

export type Place = { view: Look; day?: string; span?: "day" } // `span`: the map shows that day alone
export function placeOf({ view, day, span }: Record<string, unknown>): Place {
  // Spelled out even when absent: the router lays this over the raw query, so an omitted key would keep its raw value.
  const on = views.find(([v]) => v === view)?.[0] ?? "day"
  return { view: on, day: typeof day === "string" && isDate(day) && day < thisDay() ? day : undefined, span: on === "map" && span === "day" ? span : undefined }
}
export const placeAt = (ms: number): Place => placeOf({ view: "day", day: dayOf(ms) })
