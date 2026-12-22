// The page's numbers and words stand on the picture, which makes way for them: a block goes as a whole, a haze takes the rest.
import { Color, Uniform, Vector2, Vector4 } from "three"
import { Effect } from "postprocessing"

// A part of the page with words on it, from corner to corner, and how far around it the picture takes to come back.
export type Room = { at: [x0: number, y0: number, x1: number, y1: number]; soft: number }
const most = 5 // rooms
const nowhere = new Vector4(-9, -9, -9, -9) // for one that is not there

// For everything that makes way.
export const words = {
  uBack: new Uniform(new Color()), // what is left there: the open floor
  uSize: new Uniform(new Vector2(1, 1)), // of the page
  uRooms: new Uniform(Array.from({ length: most }, () => nowhere.clone())),
  uSoft: new Uniform(Array.from({ length: most }, () => 1)),
}
// How much of the picture there is to be seen at a point of the page, in pixels.
export const clearing = /* glsl */ `
uniform vec3 uBack; uniform vec2 uSize; uniform vec4 uRooms[${most}]; uniform float uSoft[${most}];
float clearAt(vec2 p) {
  float clear = 1.0;
  for (int i = 0; i < ${most}; i++) clear *= smoothstep(0.0, uSoft[i], length(max(max(uRooms[i].xy - p, p - uRooms[i].zw), 0.0)));
  return clear;
}
`

export class Haze extends Effect {
  rest: Uniform<number> // how much of the picture is still to be seen there
  constructor() {
    const rest = new Uniform(0)
    super("Haze", /* glsl */ `${clearing}
uniform float uRest;
void mainImage(const in vec4 inputColor, const in vec2 uv, out vec4 outputColor) {
  float clear = clearAt(vec2(uv.x, 1.0 - uv.y) * uSize);
  outputColor = vec4(mix(uBack, inputColor.rgb, mix(uRest, 1.0, clear)), inputColor.a);
}`, { uniforms: new Map<string, Uniform>([...Object.entries(words), ["uRest", rest]]) })
    this.rest = rest
  }
}

// Brings the rooms to where they are wanted, and tells whether they are still on their way. One only travels between two places, it does not come from nowhere.
export function drift(rooms: Room[], k: number) {
  let busy = false
  words.uRooms.value.forEach((now, i) => {
    const room = rooms[i], goal = room ? new Vector4(...room.at) : nowhere
    const there = !room || now.equals(nowhere) || goal.clone().sub(now).length() < 1
    if (there) now.copy(goal); else now.lerp(goal, k)
    words.uSoft.value[i] += ((room?.soft ?? 1) - words.uSoft.value[i]) * (there ? 1 : k)
    busy ||= !there
  })
  return busy
}
