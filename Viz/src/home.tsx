// The scene and the map, each with a canvas of its own. Who looks at the map finds the scene as it was left.
import { useSearch } from "@tanstack/react-router"
import { lazy, Suspense, useRef } from "react"
import { useSound } from "./sound"

const App = lazy(() => import("./App").then((m) => ({ default: m.App })))
const Map = lazy(() => import("./places/page").then((m) => ({ default: m.Map })))

export function Home() {
  const { view, day } = useSearch({ from: "/" }), map = view === "map"
  const [audible, onSound] = useSound(), sounds = { audible, onSound }
  const last = useRef<{ view: Exclude<typeof view, "map">; day?: string }>(undefined)
  if (!map) last.current = { view, day }
  return (
    <>
      {last.current && <Suspense><App {...last.current} {...sounds} away={map} /></Suspense>}
      {map && <Suspense><Map {...sounds} /></Suspense>}
    </>
  )
}
