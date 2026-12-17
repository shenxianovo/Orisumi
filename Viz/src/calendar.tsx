import { byCell, createChange, createGridFocus, definePrimitive, selects, type GridCell } from "@ui-sdk/core"
import { createParts, usePart, type PartProps } from "@ui-sdk/react/primitive"
import { scaleQuantile } from "d3-scale"
import { addDays, dateRange, formatValue, weekday, type Cell } from "./data"
import { gutter } from "./panels"

type CalendarOptions = {
  first: string
  weeks: number
  days: number
  selected?: string | null
  onSelectedChange?: (date: string | null) => void
}

type CalendarState = { active: GridCell | null; selected: string | null }

// Rows are weekdays (Monday first), columns are weeks starting on the Monday on or before `first`.
const cellOf = (first: string, date: string): GridCell => {
  const offset = Math.round((Date.parse(date) - Date.parse(first)) / 86_400_000) + weekday(first)
  return { row: offset % 7, col: Math.floor(offset / 7) }
}

const dateOf = (first: string, { row, col }: GridCell) => addDays(first, col * 7 + row - weekday(first))

const calendar = definePrimitive({
  name: "activity-calendar",
  options: { first: "string", weeks: "number", days: "number", selected: "string", onSelectedChange: "callback" },
  controlled: ["selected"],
  state: (options: CalendarOptions): CalendarState => ({ active: null, selected: options.selected ?? null }),
  sync: (options) => (options.selected === undefined ? {} : { selected: options.selected }),
  api: (context) => {
    const change = createChange(context)
    const inRange = (cell: GridCell) => {
      const { first, days } = context.options()
      const offset = cell.col * 7 + cell.row - weekday(first)
      return offset >= 0 && offset < days
    }
    const grid = createGridFocus<CalendarState>(context, {
      key: "active",
      rows: () => 7,
      cols: () => context.options().weeks,
      disabled: (cell) => !inRange(cell),
    })
    return {
      grid,
      dateAt: (cell: GridCell) => dateOf(context.options().first, cell),
      // Selects a day (YYYY-MM-DD) in the shown range; null clears the selection.
      select: (date: string | null, event?: Event) => {
        if (date !== null && !inRange(cellOf(context.options().first, date))) return false
        return change("selected", date, { reason: "item-press", event })
      },
      // A second press on the selected day clears it.
      toggle: (date: string, event?: Event) =>
        change("selected", context.store.get().selected === date ? null : date, { reason: "item-press", event }),
    }
  },
  slots: (slot) => ({
    root: slot({ attrs: () => ({ role: "grid" }) }),
    row: slot<{ id: string }>({ props: { id: "string" }, attrs: () => ({ role: "row" }) }),
    day: slot<{ id: string; row: number; col: number }>({
      props: { row: "number", col: "number" },
      selects: selects({ active: byCell }),
      attrs: (state, { props, api }) => {
        const date = api.dateAt(props)
        return {
          role: "gridcell",
          tabindex: api.grid.tabIndex(state, props),
          "aria-selected": String(state.selected === date),
          "data-selected": state.selected === date ? "" : undefined,
        }
      },
      on: {
        keydown: (event, { api, store }) => {
          if (api.grid.keydown(event)) return true
          if (event.key !== "Enter" && event.key !== " ") return false
          const active = store.get().active
          if (active) api.toggle(api.dateAt(active), event)
          return true
        },
        pointerdown: (event, { api, props }) => api.grid.focus(props, { reason: "item-press", event }),
        click: (event, { api, props }) => api.toggle(api.dateAt(props), event),
      },
      bind: (el, { api, props }) => api.grid.bind(el, props),
    }),
  }),
  agent: { actions: ["select"] },
})

const parts = createParts(calendar, { root: "div", row: "div" })

function CalendarDay({ row, col, ...props }: { row: number; col: number } & PartProps<"div">) {
  return usePart(calendar, "day", { id: `${row}:${col}`, row, col }, props, "div")
}

const levels = ["bg-level-1", "bg-level-2", "bg-level-3", "bg-level-4"]
const weekdays = ["一", "二", "三", "四", "五", "六", "日"]

export function ActivityCalendar({
  label,
  unit,
  from,
  to,
  values,
  describe,
  selected,
  onSelectedChange,
  size = 12,
}: {
  label: string
  unit: "ms" | "count"
  from: string
  to: string
  values: Map<string, Cell>
  describe: (cell: Cell) => string
  selected: string | null
  onSelectedChange: (date: string | null) => void
  size?: number // a cell's side in pixels; large cells show the day of the month
}) {
  const pitch = size + 2
  const large = size >= 24
  const days = dateRange(from, to)
  const weeks = Math.ceil((weekday(from) + days.length) / 7)
  const positive = [...values.values()].filter((c) => c.state === "observed" && c.value > 0).map((c) => c.value)
  const level = scaleQuantile<string>().domain(positive.length ? positive : [1]).range(levels)
  // The first partial month is named only when it has room before the next month's label.
  const months = days.filter((d) => d.endsWith("-01") || (d === from && cellOf(from, addDays(from.slice(0, 8) + "01", 40).slice(0, 8) + "01").col >= 3))
  const swatch = "inline-block size-3 rounded-cell align-[-2px]"
  return (
    <div>
      <div className="relative h-4 text-[10px] text-muted" style={{ width: weeks * pitch, marginLeft: gutter }}>
        {months.map((d) => (
          <span key={d} className="absolute" style={{ left: cellOf(from, d).col * pitch }}>
            {Number(d.slice(5, 7))}月
          </span>
        ))}
      </div>
      <div className="flex">
        <div className="grid flex-none grid-rows-7 gap-[2px] pr-2 text-right text-[10px] text-muted" style={{ width: gutter, lineHeight: `${size}px` }}>
          {weekdays.map((w, i) => <span key={w} className={large || i % 2 ? "" : "invisible"}>周{w}</span>)}
        </div>
        <parts.Root
          aria-label={label}
          first={from}
          weeks={weeks}
          days={days.length}
          selected={selected}
          onSelectedChange={onSelectedChange}
          className="grid grid-rows-7 gap-[2px]"
        >
          {weekdays.map((_, row) => (
            <parts.Row key={row} id={String(row)} className="flex gap-[2px]">
              {Array.from({ length: weeks }, (_, col) => {
                const date = dateOf(from, { row, col })
                const cell = values.get(date)
                if (!cell) return <span key={col} style={{ width: size, height: size }} aria-hidden="true" />
                const fill = cell.state === "unobserved"
                  ? "bg-hatch"
                  : cell.state === "clue"
                    ? "bg-hatch clue"
                    : cell.state === "unsure"
                      ? "bg-unsure text-muted"
                    : cell.value > 0 ? level(cell.value) : "bg-level-0"
                return (
                  <CalendarDay
                    key={col}
                    row={row}
                    col={col}
                    title={describe(cell)}
                    aria-label={describe(cell)}
                    style={{ width: size, height: size }}
                    className={`flex cursor-pointer items-center justify-center rounded-cell text-[11px] outline-offset-1 hover:outline hover:outline-muted focus-visible:outline-2 focus-visible:outline-ink data-selected:outline-2 data-selected:outline-mark ${fill} ${fill === levels[2] || fill === levels[3] ? "text-on-accent" : ""}`}
                  >{large && Number(date.slice(8))}</CalendarDay>
                )
              })}
            </parts.Row>
          ))}
        </parts.Root>
      </div>
      <div className="mt-2 flex flex-wrap items-center gap-x-4 gap-y-1 text-xs text-muted" style={{ marginLeft: large ? 0 : gutter }}>
        <span><i className={`${swatch} bg-hatch`} /> 未采集</span>
        <span><i className={`${swatch} bg-hatch clue`} /> 此项未采集，有其他记录</span>
        {[...values.values()].some((c) => c.state === "unsure") && <span><i className={`${swatch} bg-unsure`} /> 有记录，无法判断</span>}
        <span><i className={`${swatch} bg-level-0`} /> 已采集，为 0</span>
        {positive.length > 0 && (
          <span>
            少 {levels.map((l) => <i key={l} className={`${swatch} mr-0.5 ${l}`} />)} 多
            （{formatValue(Math.min(...positive), unit)}–{formatValue(Math.max(...positive), unit)}）
          </span>
        )}
      </div>
    </div>
  )
}

export { cellOf }
