// Build of the web application (slice S1.12a). Output goes to dist/ (served by the API host with Web:Root). Nothing is
// fetched from another host at run time (spec 13 FR-UX-PRF-02): fonts and icons are bundled. The component catalogue
// is built only when VITE_ERP_CATALOGUE=true (test and development builds, ruling Q19).
import { writeFileSync } from 'node:fs';
import { gzipSync } from 'node:zlib';
import { defineConfig, type Plugin } from 'vite';
import react from '@vitejs/plugin-react';

// S1.78d: what each source file contributes to the compressed scripts, for the per-feature budgets (scripts/budget.mjs). A chunk's compressed size is
// shared among its modules by their rendered length. Written beside the build, never into the served folder.
function sizeStats(file: URL): Plugin {
  return {
    name: 'erp-size-stats',
    generateBundle(_options, bundle) {
      const sources: Record<string, number> = {};
      for (const chunk of Object.values(bundle)) {
        if (chunk.type !== 'chunk') continue;
        const modules = Object.entries(chunk.modules);
        const total = modules.reduce((sum, [, m]) => sum + m.renderedLength, 0);
        if (total === 0) continue;
        const gz = gzipSync(chunk.code, { level: 9 }).length;
        for (const [id, m] of modules) sources[id] = (sources[id] ?? 0) + (gz * m.renderedLength) / total;
      }
      const root = new URL('../../', import.meta.url).pathname;
      writeFileSync(file, JSON.stringify(Object.fromEntries(Object.entries(sources).map(([id, n]) => [id.replace(root, ''), n]).sort())));
    },
  };
}

export default defineConfig(({ mode }) => ({
  plugins: [react(), ...(mode === 'e2e' ? [] : [sizeStats(new URL('./size-stats.json', import.meta.url))])],
  build: {
    target: 'es2022',
    outDir: mode === 'e2e' ? 'dist-e2e' : 'dist',
    emptyOutDir: true,
    sourcemap: false,
    assetsInlineLimit: 0,
    chunkSizeWarningLimit: 600,
    // Pages (slice S1.17a): the customer application and the vendor platform console, each with its own entry; the API host
    // answers platform.html only on the platform host names.
    // Slice S1.72e: the public anonymous-report page is a third page, so that opening it never starts the application (which would restore a signed-in session).
    rollupOptions: { input: { main: 'index.html', platform: 'platform.html', report: 'report.html' } },
  },
  server: {
    // Development: the API host runs on 5080; the dev server forwards /api with the browser's host name.
    proxy: { '/api': { target: 'http://127.0.0.1:5080', changeOrigin: false } },
  },
}));
