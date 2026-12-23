import type { EventStream } from "./api"
import { rangeOf, readPeriod } from "./range"

// One month per worker. Terminating it also cancels the reads and releases the individual spans.
type Request = { from: string; to: string; known?: Map<string, string> }

self.onmessage = async ({ data: { from, to, known } }: MessageEvent<Request>) => {
  try {
    // The page sends the stream in a second message, once its HTTP response arrives.
    const stream = new Promise<EventStream>((resolve, reject) => {
      self.onmessage = (e: MessageEvent<EventStream>) => resolve(e.data)
      self.onmessageerror = () => reject(new Error("无法读取窗口记录。"))
    })
    const period = readPeriod(from, to, undefined, stream)
    self.postMessage({ started: true })
    self.postMessage({ range: rangeOf(await period, known) })
  } catch (error) {
    self.postMessage({ error: error instanceof Error ? error.message : String(error) })
  }
}
