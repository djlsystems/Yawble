// The app's pages and dialogs are fetched when first shown (src/renderer/src/lazy.ts). A test that mounts the App and
// looks for a page right after flushPromises calls this first: every such file is then loaded, so the page is there
// at once and the test does not depend on how long a file takes to read.

type Lazy = { __asyncLoader?: () => Promise<unknown> };

/** Loads every lazily fetched page and dialog. After vi.resetModules it is called again: the modules are new ones. */
export async function screensLoaded(): Promise<void> {
  const lazy = await import('../../src/renderer/src/lazy');
  await Promise.all(Object.values(lazy as Record<string, Lazy>).map((c) => c.__asyncLoader?.()));
}
