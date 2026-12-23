// Every table as a box: a slot for each of its columns, and the more rows it has the further back it goes.
import { useMemo } from "react"
import type { Colors } from "../world/paint"
import { count, describe, makeupsOf, nameOf, rowsOf, shapes, sharedTables, short, type Source, type Table } from "./data"
import { inkOn, makeupText, paintOf, Slot, tipFor, useTurn, useTurns, vars } from "./marks"

export const about = (table: Table) => table.description || sharedTables[nameOf(table)] || ""

type Open = (table: string, field?: string) => void

export function Yard({ sources, colors, wanted, onOpen }: { sources: Source[]; colors: Colors; wanted: string; onOpen: Open }) {
  const place = new Map(sources.flatMap((s) => s.tables).map((t, i) => [t.table, i]))
  const turn = useTurns(place.size)
  return (
    <div className="flex flex-wrap gap-x-9 gap-y-2">
      {sources.map((s) => (
        <section key={s.name}>
          <h2 className="appear wide flex items-center gap-1.5 text-[15px] leading-5"><i className="size-2.5 ring-1 ring-edge" style={{ background: paintOf(colors, s.name) }} />{s.name}</h2>
          <div className="flex flex-wrap gap-x-4 gap-y-1">{s.tables.map((t) => <Crate key={t.table} table={t} color={paintOf(colors, s.name)} wanted={wanted} onOpen={onOpen} after={turn(place.get(t.table)!)} />)}</div>
        </section>
      ))}
    </div>
  )
}

// A slot is too narrow for a finger: there the whole box is one thing.
function Crate({ table, color, wanted, onOpen, after }: { table: Table; color: string; wanted: string; onOpen: Open; after: number }) {
  const turn = useTurn(after)
  const columns = useMemo(() => makeupsOf(table), [table])
  const rows = rowsOf(table.parts)
  const deep = rows ? 5 + Math.log10(rows) * 4.6 : 0
  const dark = inkOn(color) === "#ffffff"
  const name = nameOf(table)
  return (
    <div className="flex flex-col pt-3.5" style={vars({ "--after": turn })}>
      <div className={`box flex h-10.5 w-fit gap-0.5 p-1 ${rows ? "solid pressable" : "pressable outline-1 -outline-offset-1 outline-muted outline-dotted"}`} onClick={() => onOpen(table.table)}
        style={vars({ "--b": color, "--d": `${deep}px`, "--fill": dark ? "#ffffff" : "#2f3338", "--lost": dark ? "#ff4a26" : "#e8380f", "--under": "#ffffff", "--slot": dark ? "rgb(0 0 0 / 0.26)" : "rgb(20 25 30 / 0.12)" })}>
        {columns.map(({ field, makeup }) => (
          <span key={field.name} {...tipFor(field.name, makeupText(makeup, table.shape), describe(field))} onClick={(e) => { if ((e.nativeEvent as PointerEvent).pointerType === "touch") return; e.stopPropagation(); onOpen(table.table, field.name) }}
            className={`relative z-1 -mx-px flex px-px ${wanted && field.name.includes(wanted) ? "outline-2 outline-you" : ""}`}>
            {rows > 0 ? <Slot makeup={makeup} className="w-1.5 bg-(--slot)" /> : <i className="w-0.5" />}
          </span>
        ))}
      </div>
      <button type="button" onClick={() => onOpen(table.table)} className="mark appear -mx-1 mt-1 px-1 text-left text-[11px] leading-[13px]" {...tipFor(table.table, `${shapes[table.shape].label}　${rows ? `${count(rows)} 行` : "没有数据"}`, about(table))}>
        <span className={`block font-medium ${rows ? "" : "text-muted"}`}>{name}</span>
        {rows > 0 && <span className="block text-muted">{short(rows)}</span>}
      </button>
    </div>
  )
}
