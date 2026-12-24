import { get } from "./api"
import type { Day } from "./range"

export type Activity = {
  presence: { device: string; phone: boolean; a: number; b: number; state: string }[]
  attention: { device: string; name: string; phone: boolean; a: number; b: number; app: string; title: string; remote?: string }[]
}

export type ActivityDay = Pick<Day, "date" | "share" | "activeMs" | "estimatedMs" | "apps" | "unsureApps" | "longest" | "used" | "fronts" | "held" | "others"> & { unsure: boolean[] }

type Totals = Record<string, number>
type DayData = Omit<ActivityDay, "apps" | "unsureApps" | "longest" | "used" | "fronts"> & {
  apps: Totals
  unsureApps: Totals
  longest: Record<string, { at: number; ms: number }>
  used: (Totals | null)[]
  fronts: (string | null)[]
}

const map = <T>(values: Record<string, T>) => new Map(Object.entries(values))

export async function readActivity(from: string, to: string, known: Map<string, string> | undefined, detail: boolean, signal?: AbortSignal):
  Promise<{ days: ActivityDay[]; names: Map<string, string>; activity?: Activity }> {
  const { days, names, activity } = await get<{ days: DayData[]; names: Record<string, string>; activity?: Activity }>(
    "activity", { from, to, ...(detail && { detail: "1" }) }, signal, Object.fromEntries(known ?? []),
  )
  return {
    names: map(names), activity,
    days: days.map((d): ActivityDay => ({
      ...d, apps: map(d.apps), unsureApps: map(d.unsureApps), longest: map(d.longest),
      used: d.used.map((v) => v ? map(v) : undefined), fronts: d.fronts.map((v) => v ?? undefined),
    })),
  }
}

export const readWindows = (date: string, signal?: AbortSignal) => get<Activity>("windows", { from: date, to: date }, signal)
