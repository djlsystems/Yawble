// What the remote view fetches for its first screen (the Concierge), in headless Chrome against the FAKE core: the
// built remote.html (out/e2e/renderer) is loaded as a browser loads it, and every script and stylesheet it asks for
// until the Concierge is on screen is added up from the built files.
//
// - The scripts of the first screen stay under a budget, raw and gzipped. A screen or a library added to the first
//   screen by a plain import (instead of through src/renderer/src/lazy.ts) grows it past the budget and fails here.
// - A page opened afterwards fetches its own script: it is not part of the first screen.
// - A page or a dialog whose file cannot be fetched (the cloud served a new build while this page stayed open) says
//   so with a Reload button; neither leaves an empty screen.
//
//   npx playwright test first-screen-size      (E2E_SKIP_BUILD=1 reuses out/e2e/renderer)
import { expect, test, type Browser, type Page } from './phone/fixtures';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import { gzipSync } from 'node:zlib';
import { ORIGIN, buildRenderer, builtDir, fakeRemote } from './phone/server';

test.use({ channel: 'chrome', headless: true, actionTimeout: 8_000 });
test.setTimeout(60_000);

test.beforeAll(async () => { test.setTimeout(600_000); await buildRenderer(); });

/**
 * The first screen's scripts, all together: about 399 KB (150 KB gzipped) when this was set, up from 362 KB (136 KB).
 * The growth is needed on the first screen: the device key and call signing run before the first call (about 10 KB
 * of the viewer's start), and the bars and the sidebar shown at once grew with the app (the update banner, keyboard
 * shortcuts, navigation, the cloud's allowances). The Enrol banner and the window's device approval dialog are
 * fetched only when shown. Set again at about 438 KB (161 KB gzipped), the window-only team key notice and clash
 * dialog now fetched when the window mounts them: the rest of the growth is on the first screen itself (the bars and
 * the sidebar, the Needs you banners and ask cards polled at once, the host runs and background operations
 * indicators, the Concierge's agent picker, and markdown-it with its parts for the first chat message shown).
 */
const SCRIPT_BUDGET = 445_000;
const SCRIPT_GZIP_BUDGET = 166_000;

/** Opens the remote view and returns its page with the built files it has asked for so far (paths under the build). */
async function openRemote(browser: Browser, fail?: (rel: string) => boolean) {
  const ctx = await browser.newContext({ viewport: { width: 1280, height: 800 }, reducedMotion: 'reduce' });
  const s = fakeRemote(builtDir);
  s.core.setAsks(false);
  await s.attach(ctx);
  const page = await ctx.newPage();
  const asked: string[] = [];
  // Registered after attach: Playwright asks the newest route first, so a file chosen to fail never reaches the build.
  await ctx.route(`${ORIGIN}/assets/**`, async (route) => {
    const rel = decodeURIComponent(new URL(route.request().url()).pathname).replace(/^\/+/, '');
    asked.push(rel);
    if (fail?.(rel)) return route.fulfill({ status: 404, body: 'not found' });
    return route.fallback();
  });
  await page.goto(s.url);
  await expect(page.locator('[data-test=concierge]')).toBeVisible();
  await expect(page.locator('[data-test=composer]')).toBeVisible();
  // The first reads have been answered and drawn: nothing more is asked for on the first screen.
  await page.waitForLoadState('networkidle');
  return { ctx, page, asked };
}

const sizes = (files: string[]) => {
  const bodies = [...new Set(files)].map((f) => readFileSync(path.join(builtDir, f)));
  return { raw: bodies.reduce((n, b) => n + b.length, 0), gzip: bodies.reduce((n, b) => n + gzipSync(b).length, 0) };
};
const scripts = (files: string[]) => [...new Set(files)].filter((f) => f.endsWith('.js'));

async function openMonitor(page: Page) {
  await page.locator('[data-test=nav-monitor]').click();
}

test('the first screen of the remote view fetches less script than its budget', async ({ browser }) => {
  const { ctx, page, asked } = await openRemote(browser);
  const first = scripts(asked);
  const size = sizes(first);
  console.log(`[first screen] ${first.length} scripts, ${size.raw} bytes (${size.gzip} gzipped): ${first.map((f) => path.basename(f)).join(', ')}`);
  expect(first.length).toBeGreaterThan(0);
  expect(size.raw, `the first screen's scripts: ${first.join(', ')}`).toBeLessThanOrEqual(SCRIPT_BUDGET);
  expect(size.gzip, `the first screen's scripts, gzipped: ${first.join(', ')}`).toBeLessThanOrEqual(SCRIPT_GZIP_BUDGET);

  // A page opened afterwards brings its own script.
  const before = new Set(first);
  await openMonitor(page);
  await expect(page.locator('[data-test=monitor]')).toBeVisible();
  expect(scripts(asked).filter((f) => !before.has(f)).length).toBeGreaterThan(0);
  await ctx.close();
});

test('a page whose file cannot be fetched says so with a Reload button', async ({ browser }) => {
  let firstScreen = true;
  const { ctx, page } = await openRemote(browser, (rel) => !firstScreen && rel.endsWith('.js'));
  firstScreen = false;
  await openMonitor(page);
  const failed = page.locator('#app-place [data-test=page-load-failed]');
  await expect(failed).toBeVisible();
  await expect(failed).toContainText('This page could not be loaded.');
  await expect(failed.locator('[data-test=page-load-reload]')).toBeVisible();
  // The rest of the window is still there: another place opens.
  await page.locator('[data-test=nav-concierge]').click();
  await expect(page.locator('[data-test=concierge]')).toBeVisible();
  await ctx.close();
});

test('a dialog whose file cannot be fetched says so in a dialog, which closes', async ({ browser }) => {
  let firstScreen = true;
  const { ctx, page } = await openRemote(browser, (rel) => !firstScreen && rel.endsWith('.js'));
  firstScreen = false;
  await page.locator('[data-test=new-team]').click();
  const dialog = page.locator('[role=dialog]');
  await expect(dialog.locator('[data-test=page-load-failed]')).toBeVisible();
  await expect(dialog.locator('[data-test=page-load-reload]')).toBeVisible();
  await dialog.locator('[data-test=modal-close]').click();
  await expect(dialog).toHaveCount(0);
  await expect(page.locator('[data-test=concierge]')).toBeVisible();
  await ctx.close();
});
