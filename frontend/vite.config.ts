import { defineConfig } from 'vite'
import react from '@vitejs/plugin-react'
import tailwind from '@tailwindcss/vite'

const target = process.env.HOOKRELAY_API_URL ?? 'http://127.0.0.1:5100'
const serverProxy = Object.fromEntries(
  ['/api', '/hubs', '/health', '/swagger', '/openapi'].map((path) => [path, {
    target,
    changeOrigin: true,
    ws: path === '/hubs',
  }]),
)

export default defineConfig({
  plugins: [react(), tailwind()],
  server: { proxy: serverProxy },
  preview: { proxy: serverProxy },
})
