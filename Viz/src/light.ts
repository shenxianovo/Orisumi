// The hour of the light, once it has been chosen by hand. Every page keeps to it.
export const light: { hour?: number } = {}
export const isNight = (hour: number) => hour < 6 || hour >= 18
