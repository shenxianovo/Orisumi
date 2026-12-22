import { execFile } from "node:child_process"
import type { IncomingMessage, ServerResponse } from "node:http"
import type { Plugin } from "vite"

// The page reads only what the CLI prints. Each command and option is listed here; anything else is refused.
const commands: Record<string, readonly string[]> = {
  overview: ["from", "to", "time-zone"],
  day: ["date", "time-zone"],
  events: ["from", "to", "time-zone", "source", "kind", "match"],
  said: ["from", "to", "time-zone", "replies", "around", "context"],
  show: ["ref"],
  "raw/tables": [],
  "raw/values": ["table", "device", "where", "from", "to", "time-zone"],
  "raw/rows": ["table", "device", "where", "from", "to", "time-zone", "limit", "after"],
  "raw/state": ["table", "device", "key", "from", "to", "time-zone"],
}

const flags = new Set(["replies"])
// Matched in full: an argument that starts with "-" or "@" would reach the CLI as an option or a response file.
const positional: Record<string, RegExp> = { ref: /^[a-z0-9_-]+\/[0-9a-f]{32}\/\d+$/, table: /^[a-z0-9][a-z0-9_-]*\.\w+$/ }

// `orisumi-dev dev viz` sets both: the CLI built from this checkout and the production store. A .dll runs through dotnet.
function program(): [string, string[]] {
  const bin = process.env.ORISUMI_BIN || "orisumi"
  const store = process.env.ORISUMI_STORE ? ["--store", process.env.ORISUMI_STORE] : []
  return bin.endsWith(".dll") ? ["dotnet", [bin, ...store]] : [bin, store]
}

const cache = new Map<string, Promise<string>>()

// What reaches past now is still growing; anything else changes when another device hands in late what it recorded.
function lasting(args: string[]) {
  const to = args.find((a) => a.startsWith("--to="))?.slice(5)
  return to && Date.parse(to) > Date.now() ? 60_000 : 600_000
}

function run(args: string[]): Promise<string> {
  const key = JSON.stringify(args)
  let result = cache.get(key)
  if (!result) {
    const [file, prefix] = program()
    result = new Promise((resolve, reject) =>
      execFile(file, [...prefix, ...args], { maxBuffer: 512 * 1024 * 1024 }, (error, stdout, stderr) =>
        error ? reject(new Error(stderr.trim() || error.message)) : resolve(stdout)))
    const forget = () => { if (cache.get(key) === result) cache.delete(key) }
    result.then(() => setTimeout(forget, lasting(args)).unref(), forget)
    cache.set(key, result)
  }
  return result
}

// Only this machine's own page may read: another site in the browser, or a DNS-rebound name, is refused.
function local(req: IncomingMessage) {
  const host = req.headers.host ?? ""
  const origin = req.headers.origin
  const site = req.headers["sec-fetch-site"]
  return /^(127\.0\.0\.1|localhost)(:\d+)?$/.test(host) &&
    (origin === undefined || origin === `http://${host}`) &&
    (site === undefined || site === "same-origin" || site === "none")
}

async function handle(req: IncomingMessage, res: ServerResponse) {
  const url = new URL(req.url ?? "/", "http://local")
  const name = url.pathname.replace(/^\/api\//, "")
  const send = (status: number, body: string, type = "application/json") => {
    res.writeHead(status, { "content-type": `${type}; charset=utf-8`, "cache-control": "no-store" })
    res.end(body)
  }
  if (!local(req)) return send(403, JSON.stringify({ error: "只接受本机页面的请求" }))
  if (name === "refresh" && req.method === "POST") {
    cache.clear()
    return send(200, "{}")
  }
  if (name === "about" && req.method === "GET") {
    const version = await run(["--version"]).catch((error: Error) => `无法运行：${error.message}`)
    return send(200, JSON.stringify({ version: version.trim(), store: process.env.ORISUMI_STORE || null }))
  }
  const allowed = Object.hasOwn(commands, name) ? commands[name] : undefined
  if (!allowed || req.method !== "GET") return send(404, JSON.stringify({ error: "没有这个读取命令" }))
  const args = name.split("/")
  for (const [key, value] of url.searchParams) {
    if (!allowed.includes(key)) return send(400, JSON.stringify({ error: `不支持的参数 ${key}` }))
    const pattern = Object.hasOwn(positional, key) ? positional[key] : undefined
    if (pattern && !pattern.test(value)) return send(400, JSON.stringify({ error: `${key} 的写法不对` }))
    if (pattern) args.push(value)
    else if (flags.has(key)) args.push(`--${key}`)
    // One token, so a value that starts with "-" stays a value. The parser takes an empty one only as its own token.
    else if (value) args.push(`--${key}=${value}`)
    else args.push(`--${key}`, "")
  }
  try {
    send(200, await run(args), name === "overview" && !url.searchParams.has("from") ? "application/json" : "application/x-ndjson")
  } catch (error) {
    send(502, JSON.stringify({ error: (error as Error).message }))
  }
}

export function orisumiApi(): Plugin {
  return {
    name: "orisumi-api",
    configureServer(server) {
      server.middlewares.use((req, res, next) => (req.url?.startsWith("/api/") ? void handle(req, res) : next()))
    },
  }
}
