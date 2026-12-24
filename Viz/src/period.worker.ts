import { readPeriod } from "./range"

// The year view reads at most two months at once. Terminating the worker releases its requests.
type Request = { from: string; to: string; known?: Map<string, string> }

self.onmessage = async ({ data: { from, to, known } }: MessageEvent<Request>) => {
  try {
    const period = readPeriod(from, to, known)
    self.postMessage({ started: true })
    self.postMessage({ range: await period })
  } catch (error) {
    self.postMessage({ error: error instanceof Error ? error.message : String(error) })
  }
}
