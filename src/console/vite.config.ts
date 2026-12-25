import { defineConfig } from 'vite'
import react from '@vitejs/plugin-react'

export default defineConfig({
  plugins: [react()],
  // Embedded into the server executable by OpenSite.Server.csproj
  build: { outDir: '../OpenSite.Server/wwwroot', emptyOutDir: true, assetsInlineLimit: 0 },
  server: { proxy: { '/api': { target: 'https://localhost:8643', secure: false } } },
})
