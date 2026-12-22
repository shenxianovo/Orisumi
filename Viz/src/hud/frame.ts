import { useLayoutEffect, useRef } from "react"
import type { World } from "../world/world"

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
