import { readFile, writeFile } from "node:fs/promises"
import { join } from "node:path"
import { promisify } from "node:util"
import { brotliCompress } from "node:zlib"
import tailwindcss from "@tailwindcss/vite"
import react from "@vitejs/plugin-react"
import { defineConfig, type Plugin } from "vite"

// Compress the exact bytes Vite wrote, once per build. The original stays available for other clients.
function precompress(): Plugin {
  const compress = promisify(brotliCompress)
  return {
    name: "orisumi-brotli",
    apply: "build",
    // Vite still rewrites import preloads and CSS during generateBundle.
    async writeBundle({ dir }, bundle) {
      if (!dir) return
      await Promise.all(Object.keys(bundle).map(async (name) => {
        if (!/^assets\/.+\.(js|css|glb|wav)$/.test(name)) return
        const path = join(dir, name)
        await writeFile(path + ".br", await compress(await readFile(path)))
      }))
    },
  }
}

export default defineConfig({
  plugins: [react(), tailwindcss(), precompress()],
  server: {
    host: "127.0.0.1",
    allowedHosts: ["127.0.0.1", "localhost"],
    proxy: process.env.ORISUMI_VIZ_API ? { "/api/": { target: process.env.ORISUMI_VIZ_API, changeOrigin: false } } : undefined,
  },
})
