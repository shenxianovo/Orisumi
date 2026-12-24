import { track } from "./track"

// Most are only known to have happened between two refreshes, so they get a day and no place on the clock.
export const liked = track({ key: "liked", name: "赞过", unit: "条", shape: { model: () => "mark" }, untimed: true })
