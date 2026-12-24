// The floor everything stands on, with the hours painted on it. Nights are cut out of it, so the floor has holes.
import { Color, Mesh, MeshStandardMaterial, PlaneGeometry, type IUniform, Vector2, Vector4 } from "three"

export class Ground {
  mesh: Mesh<PlaneGeometry, MeshStandardMaterial>
  // Up to 40 nights: from and to along the hours, front and back edge.
  holes = Array.from({ length: 40 }, () => new Vector4(0, 0, 0, 0))
  uniforms: Record<string, IUniform> = {
    uHoles: { value: this.holes }, uHoleCount: { value: 0 },
    uLines: { value: new Vector4(0, 288, -4, 30) }, uLineAlpha: { value: 1 }, uClock: { value: 1e6 }, uSky: { value: new Color("#e9ebed") }, uFar: { value: new Vector4(0, 0, 260, 620) }, uNight: { value: 0 }, uPools: { value: 0 }, uKnown: { value: new Vector4() }, uLanes: { value: new Vector4() }, uOpen: { value: new Vector2(1e6, 0) },
  }

  constructor() {
    const material = new MeshStandardMaterial({ roughness: 0.93, metalness: 0 })
    material.onBeforeCompile = (s) => {
      Object.assign(s.uniforms, this.uniforms)
      s.vertexShader = s.vertexShader.replace("#include <common>", "#include <common>\nvarying vec3 vWorld;").replace("#include <begin_vertex>", "#include <begin_vertex>\nvWorld = (modelMatrix * vec4(position, 1.0)).xyz;")
      s.fragmentShader = s.fragmentShader.replace("#include <common>", /* glsl */ `#include <common>
varying vec3 vWorld;
uniform vec4 uHoles[40]; uniform int uHoleCount; uniform vec4 uLines; uniform vec4 uKnown, uLanes; // the first lane, how far apart, how many, how far they go
uniform vec2 uOpen; // where one of them is open, and how much more room it takes than another
uniform float uLineAlpha, uClock, uNight, uPools; uniform vec3 uSky; uniform vec4 uFar;
float dotted(vec2 p, float every, float px) {
  float r = every * 0.055;
  return (1.0 - smoothstep(r - px * 0.5, r + px * 0.5, length((fract(p / every) - 0.5) * every))) * min(1.0, r * 2.2 / px);
}
float ruled(float at, float every, float width) {
  float d = abs(fract(at / every - 0.5) - 0.5) * every;
  float px = fwidth(at);
  return (1.0 - smoothstep(width * 0.5, width * 0.5 + px, d)) * min(1.0, width / px);
}`).replace("#include <color_fragment>", /* glsl */ `#include <color_fragment>
for (int i = 0; i < uHoleCount; i++) {
  vec4 h = uHoles[i];
  if (vWorld.x > h.x && vWorld.x < min(h.y, uClock) && vWorld.z > h.z && vWorld.z < h.w) discard;
}
float inside = step(uLines.x - 0.06, vWorld.x) * step(vWorld.x, uLines.y + 0.06) * smoothstep(uLines.z, uLines.z + 0.1, vWorld.z) * (1.0 - smoothstep(uLines.w - 0.1, uLines.w, vWorld.z));
float hour = ruled(vWorld.x, 12.0, 0.1);
float third = ruled(vWorld.x, 36.0, 0.26);
// Ground that nothing is known about, or that the day has not reached, is only a grid of dots.
float px = max(fwidth(vWorld.x), fwidth(vWorld.z));
float level = max(0.0, log2(px * 8.0 / 2.0));
float grid = mix(dotted(vWorld.xz, 2.0 * exp2(floor(level)), px), dotted(vWorld.xz, 2.0 * exp2(floor(level) + 1.0), px), fract(level));
float known = step(uKnown.x, vWorld.x) * step(vWorld.x, min(uKnown.y, uClock)) * step(uKnown.z, vWorld.z) * step(vWorld.z, uKnown.w);
diffuseColor.rgb = mix(diffuseColor.rgb, vec3(0.0055, 0.005, 0.006), uNight);
diffuseColor.rgb = mix(diffuseColor.rgb, mix(diffuseColor.rgb * 0.72, vec3(0.2, 0.195, 0.21), uNight), grid * (1.0 - known));
diffuseColor.rgb += known * uNight * 0.018;
float lane = vWorld.z - uLanes.x, open = vWorld.z - uOpen.x;
lane -= step(uLanes.y + uOpen.y, open) * uOpen.y;
float lanes = (1.0 - step(0.0, open) * step(open, uLanes.y + uOpen.y)) * ruled(lane, uLanes.y, 0.1) * step(-uLanes.y * 0.5, lane) * step(lane, uLanes.y * (uLanes.z - 0.5)) * step(uKnown.x, vWorld.x) * step(vWorld.x, min(uLanes.w, uClock));
float marks = max(inside * uLineAlpha * max(hour * 0.32, third * 0.5), lanes * 0.4);
// At night there is a lamp between every two hours, as far as the day has come.
vec2 off = vec2((abs(fract(vWorld.x / 12.0) - 0.5)) * 12.0, vWorld.z - 5.5);
float pool = exp(-dot(off, off) / 34.0) * uPools * uNight * smoothstep(uLines.x - 6.0, uLines.x + 4.0, vWorld.x) * (1.0 - smoothstep(min(uKnown.y, uClock) - 2.0, min(uKnown.y, uClock) + 1.0, vWorld.x));
diffuseColor.rgb = mix(diffuseColor.rgb, mix(vec3(0.30, 0.32, 0.34), vec3(0.42, 0.41, 0.44), uNight), marks);`)
        .replace("#include <opaque_fragment>", "#include <opaque_fragment>\ngl_FragColor.rgb += pool * vec3(0.26, 0.2, 0.13);\ngl_FragColor.rgb = mix(gl_FragColor.rgb, uSky, smoothstep(uFar.z, uFar.w, distance(vWorld.xz, uFar.xy)));")
    }
    this.mesh = new Mesh(new PlaneGeometry(6000, 6000), material)
    this.mesh.rotation.x = -Math.PI / 2
    this.mesh.receiveShadow = true
  }

  cut(list: [number, number, number, number][]) {
    list.slice(0, 40).forEach((h, i) => this.holes[i].set(...h))
    this.uniforms.uHoleCount.value = Math.min(40, list.length)
  }
}
