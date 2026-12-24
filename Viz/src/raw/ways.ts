// Where the parts of a table lead, wherever on its pages they stand.
import { createContext, useContext } from "react"
import type { Table } from "./data"

export type Ways = {
  tables: Table[]
  field: (name: string) => void // the column itself
  wheres: string[]
  where: (condition: string) => void // only the rows that meet it, or no longer
  span: (day: string | undefined) => void // only a day, or a month
  object: (key: string, device: string, day: string | undefined, of?: Table) => void
  rows: (table: string, where: string[], device?: string) => void // of another table
}
const context = createContext<Ways | null>(null)
export const WaysProvider = context.Provider
export const useWays = () => useContext(context)!
