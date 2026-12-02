import { defineConfig } from 'vite';
import vue from '@vitejs/plugin-vue';
import { resolve } from 'node:path';

// The <yawble-work-chart> custom element (src/renderer/src/charts/widget.ts) as one standalone ES module, Vue
// included, at out/renderer/widgets/work-chart.js: the cloud's pages load it from the screens build it already serves
// (remote-ui.lock.json). Run by `npm run build:renderer` after the screens' build (which empties out/renderer).
// The contract (path, properties, event) is docs/work-chart-widget.md: keep them as written there.
export default defineConfig({
  plugins: [vue()],
  resolve: { dedupe: ['vue'] },
  // Vue's ESM build reads process.env.NODE_ENV; a library build leaves it for a bundler that is not there.
  define: { 'process.env.NODE_ENV': JSON.stringify('production') },
  build: {
    outDir: resolve(import.meta.dirname, 'out/renderer/widgets'),
    emptyOutDir: true,
    copyPublicDir: false,
    lib: { entry: resolve(import.meta.dirname, 'src/renderer/src/charts/widget.ts'), formats: ['es'], fileName: () => 'work-chart.js' },
  },
});
