import { useEffect, useState } from "react"
import pick from "./sounds/block-pick.wav"
import release from "./sounds/block-release.wav"
import enter from "./sounds/cabin-enter.wav"
import exit from "./sounds/cabin-exit.wav"
import flip from "./sounds/date-flip.wav"
import down from "./sounds/key-down.wav"
import key from "./sounds/key-press.wav"
import soft from "./sounds/key-soft.wav"
import wide from "./sounds/key-wide.wav"
import piece from "./sounds/lane-piece.wav"
import day from "./sounds/light-day.wav"
import night from "./sounds/light-night.wav"
import mouse from "./sounds/mouse-click.wav"
import pause from "./sounds/pause.wav"
import play from "./sounds/play.wav"
import join from "./sounds/rail-join.wav"
import wheels from "./sounds/rail-roll.wav"
import reel from "./sounds/reel-start.wav"
import fit from "./sounds/tile-fit.wav"
import tile from "./sounds/tile-soft.wav"
import tick from "./sounds/time-tick.wav"
import apps from "./sounds/view-apps.wav"
import daily from "./sounds/view-day.wav"
import month from "./sounds/view-month.wav"
import year from "./sounds/view-year.wav"

const actions = { pick, release, enter, exit, flip, key, day, night, pause, play, tick,
  "view-day": daily, "view-month": month, "view-year": year, "view-apps": apps }
const tracks = { join, wheels, fit, tile, piece }
export type TrackSound = keyof typeof tracks
const clips = { ...actions, ...tracks, down, soft, wide, mouse, reel }
type Clip = keyof typeof clips
const preference = "orisumi.muted"
function initial() {
  try { return localStorage.getItem(preference) !== "true" } catch { return true }
}

let enabled = initial()
let context: AudioContext | undefined
let running: Promise<void> = Promise.resolve()
const buffers = new Map<Clip, Promise<AudioBuffer | undefined>>()
let current: GainNode | undefined
let requested = 0

// Read and decoded before the first gesture, which is then heard at once. No output is needed for that.
function load() {
  if (buffers.size || !window.OfflineAudioContext) return
  const decoder = new OfflineAudioContext(1, 1, 48000)
  for (const cue of Object.keys(clips) as Clip[]) {
    buffers.set(cue, fetch(clips[cue], { priority: "low" }).then((r) => r.arrayBuffer()).then((bytes) => decoder.decodeAudioData(bytes)).catch(() => undefined))
  }
}

// The first gesture may lead to a view change only after the router has finished.
function unlock() {
  if (!enabled || document.hidden || !window.AudioContext) return
  load()
  try { context ??= new AudioContext() } catch { return } // The scene also works without an output device.
  if (context.state !== "running") running = context.resume().catch(() => {})
}

// A new gesture replaces even a sound still loading. Fade the old one out over a few milliseconds.
function silence() {
  requested++
  if (current) {
    current.gain.setTargetAtTime(0, current.context.currentTime, 0.003)
    current = undefined
  }
}

// Replay sounds can overlap the gesture that started them. One that comes late no longer belongs to what is seen,
// and those asked for while the system holds the output would all be heard at once when it is given back.
function layer(cue: Clip, volume: number, rate = 1, pan = 0, delay = 0) {
  if (!enabled || document.hidden) return
  const id = requested, asked = performance.now()
  void Promise.all([buffers.get(cue), running]).then(([buffer]) => {
    if (!buffer || context?.state !== "running" || id !== requested || performance.now() - asked > 300) return
    if (!current) {
      current = context.createGain()
      current.connect(context.destination)
    }
    const source = context.createBufferSource()
    source.buffer = buffer
    source.playbackRate.value = rate
    const gain = context.createGain()
    gain.gain.value = volume
    source.connect(gain)
    if (pan) {
      const position = context.createStereoPanner()
      position.pan.value = pan
      gain.connect(position).connect(current)
    } else gain.connect(current)
    source.start(context.currentTime + delay)
  })
}

export function sound(cue: keyof typeof actions) {
  unlock()
  silence()
  layer(cue, 0.75)
}

export function roll(delay: number) {
  layer("reel", 0.72, 1, 0, delay)
}

const levels = { join: 0.46, wheels: 0.54, fit: 0.31, tile: 0.28, piece: 0.24 }
export function lay(cue: TrackSound) {
  layer(cue, levels[cue], 0.78 + Math.random() * 0.28, cue === "piece" ? 0.2 : -0.08)
}

export function strike(click: boolean, x: number, wide: boolean) {
  const cue = click ? "mouse" : wide ? "wide" : Math.random() < 0.5 ? "down" : "soft"
  layer(cue, click ? 0.48 : 0.34, 0.94 + Math.random() * 0.12, click ? 0.38 : x / 24 - 0.08)
}

export function useSound() {
  const [audible, setAudible] = useState(enabled)
  useEffect(() => {
    if (enabled) load()
    addEventListener("pointerdown", unlock, true)
    addEventListener("keydown", unlock, true)
    document.addEventListener("visibilitychange", silence)
    return () => {
      removeEventListener("pointerdown", unlock, true)
      removeEventListener("keydown", unlock, true)
      document.removeEventListener("visibilitychange", silence)
      silence()
      void context?.close()
      context = undefined
    }
  }, [])
  return [audible, () => {
    enabled = !enabled
    setAudible(enabled)
    try { localStorage.setItem(preference, String(!enabled)) } catch { /* This visit only. */ }
    if (enabled) sound("tick")
    else silence()
  }] as const
}
