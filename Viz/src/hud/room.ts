// Where the words are, so that the picture keeps clear of them.
import { useEffect, useRef, useState, useSyncExternalStore } from "react"
import type { View, World } from "../world/world"

// The widths of styles.css, and one too tight for the numbers, a whole map and a list side by side.
const within = (px: number, side = "width") => {
  const list = matchMedia(`(max-${side}: ${px}px)`)
  const watch = (f: () => void) => { list.addEventListener("change", f); return () => list.removeEventListener("change", f) }
  return () => useSyncExternalStore(watch, () => list.matches)
}
const [useNarrow, useSmall, useTight, useLow] = [within(1100), within(820), within(1500), within(500, "height")]
export const useWidths = () => ({ narrow: useNarrow(), tight: useTight(), small: useSmall(), low: useLow() })

// Those that are not there wait outside, each on its own side: the numbers when they are `away`, what is open unless it has `covered` a part.
export function useRoom(world: World | undefined, { view, small, covered, away }: { view: View; small: boolean; covered: boolean; away: boolean }) {
  const numbers = useRef<HTMLElement>(null)
  const [head, setHead] = useState(0) // where the numbers end, once they stand above the picture
  const [size, setSize] = useState({ w: 400, h: 400 }) // of what is open
  useEffect(() => {
    if (!small) return
    const watch = new ResizeObserver(() => setHead(numbers.current!.getBoundingClientRect().bottom))
    watch.observe(numbers.current!)
    return () => watch.disconnect()
  }, [small])
  useEffect(() => world?.clear((w, h) => {
    if (small) return {
      left: 16, right: 16, top: head + 10, bottom: covered ? size.h : view === "day" ? 110 : 24,
      rooms: [
        { at: [0, 0, w, 26], soft: 36 },
        { at: [0, 0, w, head - 20], soft: 50 },
        { at: [0, covered ? h - size.h + 24 : view === "day" ? h - 20 : h + 110, w, h + 120], soft: covered ? 60 : 110 },
      ],
    }
    // The far end of a day may run on behind the numbers.
    const [left, top, bottom, open] = { day: [250, 72, 150, 400], month: [305, 116, 40, 310], year: [330, 80, 40, 330], apps: [330, 90, 50, 330] }[view]
    const panel = 32 + size.w, flat = view === "month" // and lies wholly beside what is open
    return {
      left: away ? 40 : left, top, bottom, right: covered ? panel + (flat ? 40 : 58) : 30,
      rooms: [
        { at: [away ? -open : 0, 0, away ? 250 - open : 250, h], soft: open - 250 },
        { at: [0, 0, 320, 84], soft: 70 },
        { at: [w - 470, 0, w, 50], soft: 90 },
        { at: [covered ? w - panel + (flat ? 0 : 22) : w + 180, 0, w + 600, 96 + size.h], soft: flat ? 40 : 180 },
        { at: [0, view === "day" ? h - 20 : h + 130, w, h + 150], soft: 130 },
      ],
    }
  }), [world, view, covered, away, small, small && head, size])
  return { numbers, setSize }
}
