// The Needs You card of a deliverable blocked on the person, in a real browser (headless Chrome), on remote.html against the
// FAKE core of phone-remote.spec.ts (app.needsYou lists four blocked entries). At 1280 and 390 px, light and dark:
//  - the Board's lane shows four cards: a sentence only; a sentence with two deliverables to close (their titles, Close and
//    Keep open); one with Show more open and formatted text; one without a sentence ("<member> needs an answer from you");
//  - the bell shows a 160-character sentence whole, with no button in the row but Discuss, and its row opens the Board lane;
//  - the page never scrolls sideways, and a card's deliverable title is one line with an ellipsis.
// Screenshots go to $YAWBLE_TEAM_DOCS/card3377/.
//
//   npx playwright test tests/e2e/needs-you-sentence.spec.ts --project=phone      (E2E_SKIP_BUILD=1 reuses out/e2e/renderer)
import { TEAM1_UID, expect, test, type Browser } from './phone/fixtures';
import { mkdirSync } from 'node:fs';
import path from 'node:path';
import { buildRenderer, builtDir, fakeRemote } from './phone/server';

test.use({ channel: 'chrome', headless: true, actionTimeout: 8_000 });
test.setTimeout(60_000);

test.beforeAll(async () => { test.setTimeout(600_000); await buildRenderer(); });
test.afterEach(() => { const { core } = fakeRemote(builtDir); core.setAlerts(null); core.setNeedsYouEntries([]); core.setNeedsYou(true); });

const shots = process.env.YAWBLE_TEAM_DOCS ? path.join(process.env.YAWBLE_TEAM_DOCS, 'card3377') : null;
if (shots) mkdirSync(shots, { recursive: true });

const ago = (min: number) => new Date(Date.now() - min * 60_000).toISOString();
const base = { kind: 'blocked', team: 'payments', teamId: TEAM1_UID, member: 'Manager', links: [] as string[], path: null as string | null, actions: ['reply', 'open'] };
const ENTRIES = [
  { ...base, deliverable: 'ENG-D31', deliverableTitle: 'Refund limits for the payments site, including the weekend batch and the retry rules', at: ago(12),
    sentence: 'Tell me which refund limit to use: 500 or 1,000 per day.', closes: [], ask: 'The two limits are in the **spec**.' },
  { ...base, deliverable: 'ENG-D32', deliverableTitle: 'Export the ledger', at: ago(95),
    sentence: 'Plans B and C are finished. Close them?', ask: 'Both were handed back and checked.',
    closes: [{ deliverable: 'ENG-D21', title: 'Plan B: the printer driver' }, { deliverable: 'ENG-D22', title: 'Plan C: the scanner driver' }] },
  { ...base, deliverable: 'ENG-D33', deliverableTitle: 'Release notes', at: ago(300), links: ['https://example.com/release-notes'], path: 'C:\\docs\\release-notes.md',
    sentence: 'Please read the release notes and say whether they can go out.', closes: [],
    ask: '## What changed\n\n- **Refunds** now cap at the new limit\n- The `export` button keeps its place\n\nRun this to see it:\n\n```\nnpm run build\n```\n\nSee [the notes](https://example.com/release-notes) and `C:\\docs\\release-notes.md`.' },
  { ...base, deliverable: 'ENG-D34', deliverableTitle: 'Old report', member: 'DeveloperAda', at: ago(1500), sentence: null,
    ask: 'I could not finish the migration because the staging database refused the login and I do not know which account the person wants me to use for it, so I stopped.' },
];
const SENTENCE_160 = 'B1427 is finished. Close it so the team can move on, and keep the other one open for the review tomorrow morning, when the person is back from leave.'.slice(0, 160);
const bellAlert = (id: number, title: string, minutes: number) => ({ kind: 'blocked', id: String(id), fingerprint: `f${id}`, title, team: 'payments', teamId: TEAM1_UID, at: ago(minutes) });

async function open(browser: Browser, w: number, h: number, theme: 'light' | 'dark') {
  const s = fakeRemote(builtDir);
  s.core.setAsks(false);
  s.core.setNeedsYou(false);
  s.core.setNeedsYouEntries(ENTRIES);
  s.core.setAlerts([bellAlert(1, SENTENCE_160, 5), bellAlert(2, 'Old report: I could not finish the migration because the staging database refused the login', 60)]);
  const mobile = w < 760;
  const ctx = await browser.newContext({ viewport: { width: w, height: h }, isMobile: mobile, hasTouch: mobile, colorScheme: theme, reducedMotion: 'reduce' });
  await s.attach(ctx);
  const page = await ctx.newPage();
  const errors: string[] = [];
  page.on('pageerror', (e) => errors.push(e.message));
  await page.goto(s.url);
  await expect(page.locator('[data-test=sidebar]')).toBeAttached({ timeout: 30_000 });
  await expect(page.locator('[data-test=alert-bell-button]')).toBeVisible({ timeout: 15_000 });
  return { s, page, ctx, errors };
}
const noSideScroll = async (page: import('./phone/fixtures').Page) => page.evaluate(() => document.scrollingElement!.scrollWidth <= window.innerWidth + 1);

test('at 390px: the bell row shows the Needs You lane again after a swipe to another lane', async ({ browser }) => {
  const { page, ctx, errors } = await open(browser, 390, 2600, 'light');
  const rows = page.locator('[data-test=alert-list] [data-test=alert-row]');
  const tab = page.locator('[data-test=lane-tab-blocked]');
  const swipe = async (dx: number) => page.locator('[data-test=board-lanes]').evaluate((el, dx) => {
    const ev = (type: string, x: number) => new PointerEvent(type, { clientX: x, clientY: 300, pointerId: 5, isPrimary: true, pointerType: 'touch', bubbles: true });
    el.dispatchEvent(ev('pointerdown', 180)); el.dispatchEvent(ev('pointermove', 180 + dx / 2)); el.dispatchEvent(ev('pointerup', 180 + dx));
  }, dx);
  await page.locator('[data-test=alert-bell-button]').click();
  await rows.nth(0).click();
  await expect(tab).toHaveAttribute('aria-selected', 'true');
  await expect(page.locator('[data-test=lane-blocked] [data-test=needs-you-blocked]').first()).toBeVisible();
  await swipe(-120);
  await expect(tab).toHaveAttribute('aria-selected', 'false');
  await expect(page.locator('[data-test=lane-blocked] [data-test=needs-you-blocked]').first()).toBeHidden();
  await page.locator('[data-test=alert-bell-button]').click();
  await rows.nth(0).click();
  await expect(tab).toHaveAttribute('aria-selected', 'true');
  await expect(page.locator('[data-test=lane-blocked] [data-test=needs-you-blocked]').first()).toBeVisible();
  expect(errors).toEqual([]);
  await ctx.close();
});

for (const [w, h, theme] of [[1280, 2200, 'light'], [1280, 2200, 'dark'], [390, 2600, 'light'], [390, 2600, 'dark']] as const) {
  test(`at ${w}px (${theme}): the bell reads the sentence whole; the lane shows four cards`, async ({ browser }) => {
    const { page, ctx, errors } = await open(browser, w, h, theme);

    await page.locator('[data-test=alert-bell-button]').click();
    const rows = page.locator('[data-test=alert-list] [data-test=alert-row]');
    await expect(rows).toHaveCount(2);
    const title = rows.nth(0).locator('[data-test=alert-title]');
    await expect(title).toHaveText(SENTENCE_160);
    const clipped = await title.evaluate((el) => el.scrollHeight > el.clientHeight + 1);
    expect(clipped, 'the 160-character sentence is not cut off').toBe(false);
    expect(await page.locator('[data-test=alert-list] .bell-item').first().locator('button').count(), 'the row has Discuss and no other button').toBe(2);
    expect(await noSideScroll(page)).toBe(true);
    if (shots) await page.screenshot({ path: path.join(shots, `bell-${w}-${theme}.png`) });

    await rows.nth(0).click();
    const lane = page.locator('[data-test=lane-blocked]');
    await expect(lane.locator('[data-test=needs-you-blocked]')).toHaveCount(4, { timeout: 15_000 });
    const cards = lane.locator('[data-test=needs-you-blocked]');
    await expect(cards.nth(0).locator('[data-test=needs-you-entry-title]')).toHaveText('Tell me which refund limit to use: 500 or 1,000 per day.');
    await expect(cards.nth(1).locator('[data-test=needs-you-closes-item]')).toHaveText(['ENG-D21 Plan B: the printer driver', 'ENG-D22 Plan C: the scanner driver']);
    await expect(cards.nth(1).locator('[data-test=needs-you-closes-close]')).toBeVisible();
    await expect(cards.nth(1).locator('[data-test=needs-you-closes-keep]')).toBeVisible();
    await expect(cards.nth(3).locator('[data-test=needs-you-entry-title]')).toHaveText('DeveloperAda needs an answer from you');
    const cut = await cards.nth(0).locator('[data-test=needs-you-meta-title]').evaluate((el) => el.scrollWidth > el.clientWidth);
    expect(cut, 'the long deliverable title is cut to one line').toBe(true);
    await expect(cards.nth(0).locator('[data-test=needs-you-ask]')).toHaveCount(0);

    await cards.nth(2).locator('[data-test=needs-you-more]').click();
    const ask = cards.nth(2).locator('[data-test=needs-you-ask]');
    await expect(ask.locator('h2')).toHaveText('What changed');
    await expect(ask.locator('strong')).toHaveText('Refunds');
    await expect(ask.locator('li')).toHaveCount(2);
    expect(await noSideScroll(page), 'the page never scrolls sideways').toBe(true);
    if (shots) {
      await lane.scrollIntoViewIfNeeded();
      await lane.screenshot({ path: path.join(shots, `lane-${w}-${theme}.png`) });
    }
    expect(errors).toEqual([]);
    await ctx.close();
  });
}
