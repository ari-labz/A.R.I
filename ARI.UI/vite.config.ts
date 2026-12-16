import { defineConfig, type Plugin } from "vite"
import react from "@vitejs/plugin-react"
import { createHash } from "node:crypto"
import { readFileSync } from "node:fs"
import { resolve } from "node:path"

// index.html loads a few scripts from public/ by fixed names (e2ee.js, js/theme.js, js/tour.js), which the server lets
// browsers keep for a long time. Their ?v= is the file's own content hash, so any change gives a new address and no
// device can keep running an old copy against a newer page.
function stampPublicScripts(): Plugin {
  return {
    name: "ari-stamp-public-scripts",
    transformIndexHtml(html) {
      return html.replace(/src="\/((?:e2ee\.js|js\/[\w.-]+\.js))\?v=[^"]*"/g, (whole, file: string) => {
        try {
          const hash = createHash("sha256").update(readFileSync(resolve(__dirname, "public", file))).digest("hex").slice(0, 10)
          return `src="/${file}?v=${hash}"`
        } catch {
          return whole
        }
      })
    },
  }
}

// The server's version this build belongs to: an open page compares it with the running server and reloads after an update.
const ariVersion = (JSON.parse(readFileSync(resolve(__dirname, "../manifest.json"), "utf8")) as { version: string }).version

export default defineConfig({
  plugins: [react(), stampPublicScripts()],
  define: {
    __ARI_VERSION__: JSON.stringify(ariVersion),
  },
  build: {
    outDir: "dist",
  },
  server: {
    proxy: {
      // ws:true so the Listener audio WebSocket (/api/v1/listener/stream) proxies to the backend in dev
      "/api": { target: "http://localhost:5074", ws: true },
    },
  },
})
