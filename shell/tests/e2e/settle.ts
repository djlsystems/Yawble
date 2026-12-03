// Waits for the page to come to rest, for the specs that measure or screenshot what a click, a navigation or a resize
// left on screen. They waited a fixed time before (page.waitForTimeout); these wait for the condition that time stood for:
//
// - settled(page): the web fonts are loaded (document.fonts.ready), no finite CSS animation or transition is still
//   running (a sheet sliding in, a drawer, a fade; endless ones such as a spinner or a pulse are left alone), and the
//   layout held still for two frames in a row (the page's size, its scroll size and how many elements it has; a list
//   that is still filling in from the fake core changes these).
// - resized(page, w, h): setViewportSize, then the page has settled at the new size.
// - warmedUp(page): before a frame-rate measurement, the page draws at the frame rate (its window.__perf recorder).
//
// It is not under phone/ on purpose: a spec that imports from phone/ joins the phone project (playwright.config.ts).
import { expect, type Page } from '@playwright/test';

/** The fonts are loaded, no finite animation or transition is running, and the layout held still for two frames. */
export async function settled(page: Page, timeout = 10_000): Promise<void> {
  await page.evaluate(async () => { await document.fonts.ready; });
  await expect.poll(() => page.evaluate(async () => {
    const running = document.getAnimations().filter((a) => {
      if (a.playState !== 'running') return false;
      const end = a.effect?.getComputedTiming().endTime;
      return typeof end === 'number' && Number.isFinite(end);
    }).length;
    if (running) return `${running} animation(s) running`;
    const frame = () => new Promise<void>((r) => requestAnimationFrame(() => r()));
    const shape = () => {
      const d = document.documentElement;
      return [innerWidth, innerHeight, d.scrollWidth, d.scrollHeight, document.body?.scrollHeight ?? 0, document.getElementsByTagName('*').length].join(',');
    };
    const a = shape(); await frame(); const b = shape(); await frame(); const c = shape();
    return a === b && b === c ? 'still' : `layout moving: ${a} / ${b} / ${c}`;
  }), { message: 'the page comes to rest', timeout, intervals: [50, 100, 200] }).toBe('still');
}

/**
 * The warm-up before a frame-rate measurement, for a page whose recorder pushes one { t } sample per animation-frame
 * callback into window.__perf while it is an array (t = the frame's timestamp). It waits until `frames` frames have been
 * drawn and the last `run` of them came at the frame rate (a mean interval under `ms`): the first paint, the first
 * layout and the compile of the draw code are behind it. Leaves window.__perf = [] for the timed window.
 */
export async function warmedUp(page: Page, { frames = 120, run = 30, ms = 20, timeout = 30_000 } = {}): Promise<void> {
  await page.evaluate(() => { (window as any).__perf = []; });
  await expect.poll(() => page.evaluate(({ frames, run, ms }) => {
    const ts = [...new Set(((window as any).__perf as { t: number }[]).map((p) => p.t))].sort((a, b) => a - b);
    if (ts.length < frames) return `${ts.length} of ${frames} frames drawn`;
    const last = ts.slice(-(run + 1));
    const mean = (last.at(-1)! - last[0]!) / run;
    return mean < ms ? 'warm' : `the last ${run} frames came every ${mean.toFixed(1)} ms`;
  }, { frames, run, ms }), { message: 'the page draws at the frame rate', timeout, intervals: [250] }).toBe('warm');
  await page.evaluate(() => { (window as any).__perf = []; });
}

/** Sets the viewport (Playwright applies it before returning), then waits until the page has settled at that size. */
export async function resized(page: Page, width: number, height: number): Promise<void> {
  await page.setViewportSize({ width, height });
  await settled(page);
}
