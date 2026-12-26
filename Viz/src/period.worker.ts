import { readPeriod } from "./range"

// The year view reads at most two months at once. Terminating the worker releases its requests.
type Request = { from: string; to: string; known?: Map<string, string> }

self.onmessage = async ({ data: { from, to, known } }: MessageEvent<Request>) => {
  try {
    self.postMessage({ range: await readPeriod(from, to, known) })
  } catch (error) {
    self.postMessage({ error: error instanceof Error ? error.message : String(error) })
  }
}
