import { defineConfig, normalizePath } from 'vite';
import vue from '@vitejs/plugin-vue';
import { resolve } from 'node:path';

// The build's version (scripts/build-version.mjs, the same rule as the core's), for the About section to fall back on
// when the core does not say. A build from shell/ and code-browser/ alone (no scripts/ folder) has no script:
// YAWBLE_BUILD_VERSION, else 0.0.0+dev.unknown. Never fails the build.
type BuildVersion = { version: string; commit: string; dirty: boolean; released: boolean };
const unknownBuild: BuildVersion = { version: '0.0.0+dev.unknown', commit: 'unknown', dirty: false, released: false };
let buildVersion: BuildVersion = unknownBuild;
try {
  // @ts-ignore: a plain .mjs next to the repository's scripts, without types
  const script = (await import('../scripts/build-version.mjs')) as { readBuildVersion: () => BuildVersion };
  buildVersion = script.readBuildVersion();
} catch {
  const v = process.env.YAWBLE_BUILD_VERSION?.trim();
  const shaped = !!v && v.length <= 40 && /^((\d{4}\.\d{2}\.\d{2}\.\d+)|(\d{4}\.\d{2}\.\d{2}\.\d+|0\.0\.0)\+dev\.([0-9a-f]{7}|unknown)(\.dirty)?)$/.test(v);
  if (v && !shaped) console.error(`vite.config: ignoring YAWBLE_BUILD_VERSION=${JSON.stringify(v.slice(0, 60))}: not a release or dev version`);
  if (v && shaped) buildVersion = { version: v, commit: process.env.YAWBLE_BUILD_COMMIT?.trim() || 'unknown', dirty: v.endsWith('.dirty'), released: /^\d{4}\.\d{2}\.\d{2}\.\d+$/.test(v) };
}

/**
 * The modules the remote view's page (remote.html, whose script is remote.ts) imports, directly or through another:
 * they run before the screens load. The page and its script themselves are left out.
 */
let viewer: Set<string> | null = null;
function viewerModules(info: (id: string) => { importedIds: readonly string[] } | null): Set<string> {
  if (viewer) return viewer;
  const seen = new Set<string>();
  const walk = (id: string) => {
    if (seen.has(id)) return;
    seen.add(id);
    for (const dep of info(id)?.importedIds ?? []) walk(dep);
  };
  const entries = ['src/renderer/remote.html', 'src/renderer/src/remote.ts'].map((f) => normalizePath(resolve(__dirname, f)));
  for (const e of entries) walk(e);
  for (const e of entries) seen.delete(e);
  return (viewer = seen);
}

export default defineConfig({
  root: 'src/renderer',
  base: './',
  plugins: [vue()],
  // The Code browser is its own package at the repository's root, used from its source. Its imports of
  // vue and highlight.js resolve here, from shell/node_modules (dedupe), never from a code-browser/node_modules its own
  // tests may have installed: one Vue in the page.
  resolve: {
    alias: { '@yawble/code-browser': resolve(__dirname, '../code-browser/src/index.ts') },
    dedupe: ['vue', 'highlight.js'],
  },
  define: { __YAWBLE_BUILD__: JSON.stringify(buildVersion) },
  // Two pages, one set of screens: index.html (the desktop window, Electron's preload bridge) and remote.html (a
  // remote view in a browser, the same API over a WebSocket; see src/remoteApi.ts).
  build: {
    outDir: '../../out/renderer',
    emptyOutDir: true,
    rollupOptions: {
      input: { index: resolve(__dirname, 'src/renderer/index.html'), remote: resolve(__dirname, 'src/renderer/remote.html') },
      // What the first screen needs is three files: Vue, what the remote view's entry runs before the screens
      // (`viewer`), and the screens' own first script (`app`). Left to itself the bundler gives every module that a
      // page fetched on first use shares with the first screen a file of its own: dozens of requests for the first
      // screen, many of a few hundred bytes. The pages and dialogs fetched on first use (lazy.ts) are split as the
      // bundler sees fit.
      output: { codeSplitting: { groups: [
        { name: 'vue', test: /node_modules[\\/](@vue|vue)[\\/]/, priority: 3 },
        // remote.ts sets the window's API and only then loads the screens: nothing of `app` may run before it, so
        // what it imports stays out of `app` (a file runs whole when anything in it is imported).
        { name: (id, ctx) => (viewerModules((m) => ctx.getModuleInfo(m)).has(id) ? 'viewer' : null), priority: 2 },
        // The two entries (main.ts, remote.ts) and their pages keep files of their own: each runs only on its page.
        { name: 'app', tags: ['$initial'], test: (id) => !/[\\/]renderer[\\/]([^\\/]+\.html|src[\\/](main|remote)\.ts)$/.test(id), priority: 1 },
      ] } },
    },
  },
  test: {
    root: '.',
    include: ['tests/unit/**/*.test.ts'],
    environment: 'node',
    // Every test file still gets a fresh, isolated worker, but as a thread in one Node process rather than a new
    // process per file. On Windows each process started inside a sandboxed run leaves kernel file-name cache entries
    // behind until reboot, so a full suite of separate processes costs far more memory than the same run in threads.
    pool: 'threads',
  },
});
