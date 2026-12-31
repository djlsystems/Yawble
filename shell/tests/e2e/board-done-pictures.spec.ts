// The pictures of the Kanban board's Done with more finished cards than it lists, in a real browser (headless Chrome, never a
// window on the desktop) on remote.html against the FAKE core (tests/e2e/phone/fake-core.ts), whose board.list and
// board.clearDone this spec answers itself: 1,745 finished cards, 200 of them listed. At 1280 and 390 px, light and dark,
// three pictures each: header (Done's number, the "Showing" line and the top right total), question (what Clear asks) and
// empty (Done after the yes).
// Each test also checks the numbers and texts and that nothing scrolls sideways.
// Pictures go to $BOARD_DONE_OUT (scripts/board-done-pictures.mjs sets it); without it the test only checks and saves nothing.
//
//   node scripts/board-done-pictures.mjs --out <folder>      (E2E_SKIP_BUILD=1 reuses out/e2e/renderer)
import { expect, test, type Page } from './phone/fixtures';
import { mkdirSync } from 'node:fs';
import path from 'node:path';
import { buildRenderer, builtDir, fakeRemote } from './phone/server';

test.use({ channel: 'chrome', headless: true, actionTimeout: 8_000 });
test.setTimeout(90_000);
test.beforeAll(async () => { test.setTimeout(600_000); await buildRenderer(); });

const OUT = process.env.BOARD_DONE_OUT ? path.resolve(process.env.BOARD_DONE_OUT) : null;
if (OUT) mkdirSync(OUT, { recursive: true });

const TOTAL = 1745;
const LANES = [{ id: 'todo', label: 'To Do' }, { id: 'in-progress', label: 'In Progress' }, { id: 'blocked', label: 'Needs You' }, { id: 'done', label: 'Done' }];
const at = (minsAgo: number) => new Date(Date.now() - minsAgo * 60_000).toISOString();
const card = (id: number, lane: string, status: string, title: string) => ({
  id, team: 'payments', teamId: 'tm1', member: id % 2 ? 'DeveloperAda' : 'TesterBen', item: null, title, body: title, status, lane,
  placed: false, awaitingManager: false, deliverable: null, createdAt: at(600), updatedAt: at(TOTAL + 10 - id), trailCount: 2, clearedAt: null,
});
const TITLES = ['Add partial refunds', 'Test the refund webhook', 'Write the docs for refunds', 'Fix the rounding of a split payment'];

/** The fake core with a long Done: its own board.list and board.clearDone, everything else as it was. */
function longDone() {
  const s = fakeRemote(builtDir);
  s.core.setAccess('full');
  s.core.setAsks(false);
  s.core.setNeedsYou(false);
  const open = [card(TOTAL + 1, 'in-progress', 'running', 'Add the export of a month'), card(TOTAL + 2, 'todo', 'queued', 'Pick the refund limit')];
  const done = Array.from({ length: 200 }, (_, i) => card(TOTAL - i, 'done', 'done', TITLES[i % TITLES.length]!));
  let cleared = 0;
  const real = s.core.answer.bind(s.core);
  s.core.answer = (raw: string) => {
    const msg = JSON.parse(raw) as { id: unknown; method: string; params?: { cleared?: boolean } };
    const result = (r: unknown) => JSON.stringify({ id: msg.id, result: r });
    if (msg.method === 'board.list' && !msg.params?.cleared) {
      return result({
        lanes: LANES, teams: [{ id: 'tm1', name: 'payments' }], cards: cleared ? open : [...open, ...done], clearedCount: cleared,
        doneTotal: cleared ? 0 : TOTAL, doneMore: !cleared, doneMark: 'mark', doneFilter: { member: null, q: null },
      });
    }
    if (msg.method === 'board.clearDone') {
      cleared = TOTAL;
      return result({ cleared });
    }
    return real(raw);
  };
  return s;
}

/** Nothing is past the right edge of the window, and the page does not scroll sideways. */
async function noSideways(page: Page, selector: string) {
  const m = await page.evaluate((sel) => {
    const vw = innerWidth;
    const past = [...document.querySelectorAll(sel)].filter((e) => { const r = e.getBoundingClientRect(); return r.width > 0 && r.height > 0 && r.right > vw + 0.5; })
      .map((e) => `${e.tagName}[${e.getAttribute('data-test') ?? ''}]`).slice(0, 8);
    return { doc: document.documentElement.scrollWidth, vw, past };
  }, selector);
  expect(m.doc, 'page scroll width').toBeLessThanOrEqual(m.vw);
  expect(m.past, `${selector} past the right edge`).toEqual([]);
}

for (const [w, h, theme] of [[1280, 900, 'light'], [1280, 900, 'dark'], [390, 844, 'light'], [390, 844, 'dark']] as const) {
  test(`Done with more than it lists at ${w}px (${theme}): number, question, empty`, async ({ browser }) => {
    const s = longDone();
    const phone = w < 760;
    const ctx = await browser.newContext({ viewport: { width: w, height: h }, isMobile: phone, hasTouch: phone, deviceScaleFactor: phone ? 2 : 1, colorScheme: theme, reducedMotion: 'reduce' });
    await s.attach(ctx);
    const page = await ctx.newPage();
    const errors: string[] = [];
    page.on('pageerror', (e) => errors.push(e.message));
    const shot = async (name: string) => { if (OUT) await page.screenshot({ path: path.join(OUT, `${name}-${w}-${theme}.png`) }); };

    await page.goto(s.url);
    if (phone) await page.locator('[data-test=drawer-toggle]').click();
    await page.locator('[data-test=sidebar] [data-test=nav-board]').first().click();
    const lane = page.locator('[data-test=lane-done]');
    if (phone) {
      await expect(page.locator('[data-test=lane-tab-done] [data-test=lane-tab-count]')).toHaveText('1,745', { timeout: 30_000 });
      await page.locator('[data-test=lane-tab-done]').click();
    } else {
      await expect(lane.locator('header .count')).toHaveText('1,745', { timeout: 30_000 });
    }
    await expect(page.locator('[data-test=board-done-note]')).toHaveText('Showing the newest 200 of 1,745');
    await expect(page.locator('[data-test=board-done-note]')).toBeInViewport();
    await expect(page.locator('[data-test=board-count]')).toHaveText('1,747 cards');
    await noSideways(page, '.filters *, [data-test=lane-done] header *, [data-test=board-done-note]');
    await shot('header');

    await page.locator('[data-test=board-clear-done]').click();
    await expect(page.locator('[data-test=confirm-message]')).toHaveText('Clear 1,745 finished cards from the board? Nothing is deleted; Show cleared lists them.');
    await expect(page.locator('[data-test=confirm-ok]')).toBeFocused();
    await noSideways(page, '[data-test=confirm-dialog], [data-test=confirm-dialog] *');
    await shot('question');

    await page.locator('[data-test=confirm-ok]').click();
    // The fake core pushes no board.changed: the next poll brings the empty Done.
    await expect(page.locator('[data-test=confirm-dialog]')).toHaveCount(0);
    await expect(lane).toContainText('No cards.', { timeout: 15_000 });
    await expect(page.locator('[data-test=board-done-note]')).toHaveCount(0);
    await expect(page.locator('[data-test=board-count]')).toHaveText('2 cards');
    await noSideways(page, '[data-test=lane-done] *');
    await shot('empty');
    expect(errors, 'page errors').toEqual([]);
    await ctx.close();
  });
}
