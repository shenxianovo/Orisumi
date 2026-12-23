import { useLayoutEffect, useRef, useState } from "react"
import { light } from "../light"
import { World } from "../world/world"

// The world on its canvas, as large as that is.
export function useWorld() {
  const canvas = useRef<HTMLCanvasElement>(null)
  const [world, setWorld] = useState<World>()
  const [error, setError] = useState<Error>()
  useLayoutEffect(() => {
    let made: World
    try { made = new World(canvas.current!) } catch (e) { return setError(e as Error) }
    made.hour = light.hour
    made.calm = matchMedia("(prefers-reduced-motion: reduce)").matches
    const watch = new ResizeObserver(([e]) => made.resize(e.contentRect.width, e.contentRect.height, Math.min(2, devicePixelRatio)))
    watch.observe(canvas.current!)
    let gone = false
    made.open().then(() => { if (!gone) setWorld(made) }, (e: Error) => { if (!gone) setError(e) })
    const clock = setInterval(() => made.tick(), 20_000)
    return () => { gone = true; clearInterval(clock); watch.disconnect(); made.dispose() }
  }, [])
  return { canvas, world, error }
}

// Runs with every picture the world draws, and once when it is set up.
export function useFrame(world: World | undefined, run: (world: World) => void) {
  const latest = useRef(run)
  latest.current = run
  useLayoutEffect(() => {
    if (!world) return
    const f = () => latest.current(world)
    world.frames.add(f)
    f()
    return () => void world.frames.delete(f)
  }, [world])
  useLayoutEffect(() => { if (world) run(world) })
}
