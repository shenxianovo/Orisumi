import tailwindcss from "@tailwindcss/vite"
import react from "@vitejs/plugin-react"
import { defineConfig } from "vite"
import { orisumiApi } from "./server/api"

export default defineConfig({
  plugins: [react(), tailwindcss(), orisumiApi()],
  server: { host: "127.0.0.1", allowedHosts: ["127.0.0.1", "localhost"] },
})
