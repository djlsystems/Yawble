// The pictures of "Start again from main" in the Git dialog's Tidy, in a real browser (headless Chrome, never a window on the
// desktop) on remote.html against the FAKE core (tests/e2e/phone/fake-core.ts answers git.branchRestart, git.branchBackups,
// git.branchRestore and git.branchBackupDelete). At 1280 and 375 px, light and dark, six pictures each:
//   plan (the dialog with every fact), refusal (a running member's restart refused, inside the dialog), stale (the new plan after
//   a stale answer), backups (the list: ready, unfinished, unreadable journal, cannot be put back), restore (the plan of
//   "Put the old branch back"), delete (the plan of "Delete backup").
// Each test also checks that nothing in the dialog or the list scrolls sideways and that focus starts on Cancel.
// Pictures go to $START_AGAIN_OUT (scripts/start-again-pictures.mjs sets it); without it the test only checks and saves nothing.
//
//   node scripts/start-again-pictures.mjs --out <folder>      (E2E_SKIP_BUILD=1 reuses out/e2e/renderer)
import { expect, teamHash, test, type Browser, type Page } from './phone/fixtures';
import { mkdirSync } from 'node:fs';
import path from 'node:path';
import { buildRenderer, builtDir, fakeRemote } from './phone/server';

test.use({ channel: 'chrome', headless: true, actionTimeout: 8_000 });
test.setTimeout(90_000);
test.beforeAll(async () => { test.setTimeout(600_000); await buildRenderer(); });

const OUT = process.env.START_AGAIN_OUT ? path.resolve(process.env.START_AGAIN_OUT) : null;
if (OUT) mkdirSync(OUT, { recursive: true });

async function tidyPanel(browser: Browser, w: number, h: number, theme: 'light' | 'dark') {
  const s = fakeRemote(builtDir);
  s.core.setAccess('full');
  s.core.setAsks(false);
  s.core.setNeedsYou(false);
  s.core.resetTidy();
  const mobile = w < 760;
  const ctx = await browser.newContext({ viewport: { width: w, height: h }, isMobile: mobile, hasTouch: mobile, deviceScaleFactor: mobile ? 2 : 1, colorScheme: theme, reducedMotion: 'reduce' });
  await s.attach(ctx);
  const page = await ctx.newPage();
  const errors: string[] = [];
  page.on('pageerror', (e) => errors.push(e.message));
  await page.goto(`${s.url}${teamHash()}`);
  await expect(page.locator('[data-test=team-title]')).toBeVisible({ timeout: 30_000 });
  if (await page.locator('[data-test=team-more]').count()) {
    await page.locator('[data-test=team-more]').click();
    await page.locator('[data-test=team-more-menu] [data-test=open-git]').click();
  } else {
    await page.locator('[data-test=open-git]').click();
  }
  await expect(page.locator('[data-test=git-merge-state]')).toBeVisible({ timeout: 15_000 });
  await page.locator('[data-test=git-tidy]').click();
  await expect(page.locator('[data-test=backups]')).toBeVisible({ timeout: 15_000 });
  return { s, page, errors };
}

/** Nothing in the dialog or the list is past the right edge, and the page does not scroll sideways. */
async function noSideways(page: Page, root: string) {
  const m = await page.evaluate((sel) => {
    const vw = innerWidth;
    const past = [...document.querySelectorAll(`${sel} *`)].filter((e) => { const r = e.getBoundingClientRect(); return r.width > 0 && r.height > 0 && r.right > vw + 0.5; })
      .map((e) => `${e.tagName}[${e.getAttribute('data-test') ?? ''}]`).slice(0, 8);
    return { doc: document.documentElement.scrollWidth, vw, past };
  }, root);
  expect(m.doc, 'page scroll width').toBeLessThanOrEqual(m.vw);
  expect(m.past, `elements of ${root} past the right edge`).toEqual([]);
}
const shot = async (page: Page, name: string, tag: string) => { if (OUT) await page.screenshot({ path: path.join(OUT, `${name}-${tag}.png`) }); };
const dialog = (page: Page) => page.locator('[data-test^=branch-action-]').first();

for (const [w, h, theme] of [[1280, 1000, 'light'], [1280, 1000, 'dark'], [375, 1500, 'light'], [375, 1500, 'dark']] as const) {
  test(`Start again from main at ${w}px (${theme}): plan, refusal, stale plan, backups, put back, delete`, async ({ browser }) => {
    const { s, page, errors } = await tidyPanel(browser, w, h, theme);
    const tag = `${w}-${theme}`;
    const restartButton = (branch: string) => page.locator(`[data-test="tidy-row-${branch}"] [data-test=tidy-restart]`);

    // The plan, with focus on Cancel
    await restartButton('members/payments/testerben').click();
    await expect(page.locator('[data-test=restart-copies]')).toBeVisible();
    await expect(page.locator('[data-test=restart-lost-more]')).toHaveText('and 50 more commits not listed (53 in all)');
    await expect(page.locator('[data-test=branch-action-cancel]')).toBeFocused();
    await noSideways(page, '.branch-action');
    await shot(page, 'plan', tag);
    await page.locator('[data-test=branch-action-cancel]').click();
    await expect(page.locator('[data-test=branch-action-restart]')).toHaveCount(0);

    // A refusal: DeveloperAda is running
    await restartButton('members/payments/developerada-moved').click();
    await expect(page.locator('[data-test=branch-action-error]')).toContainText('Refused: DeveloperAda is running');
    await noSideways(page, '.branch-action');
    await shot(page, 'refusal', tag);
    await page.locator('[data-test=branch-action-cancel]').click();

    // A stale plan: the yes answers the new plan and nothing is started
    s.core.setRestartStale(true);
    await restartButton('members/payments/testerben').click();
    await expect(page.locator('[data-test=restart-copies]')).toBeVisible();
    await page.locator('[data-test=branch-action-yes]').click();
    await expect(page.locator('[data-test=branch-action-stale]')).toBeVisible();
    await expect(page.locator('[data-test=restart-lost-head]')).toContainText('(54)');
    await noSideways(page, '.branch-action');
    await shot(page, 'stale', tag);
    await page.locator('[data-test=branch-action-cancel]').click();

    // The backups list
    const backups = page.locator('[data-test=backups]');
    await backups.scrollIntoViewIfNeeded();
    await expect(backups.locator('[data-test=backup-unfinished]')).toHaveCount(3);
    await expect(backups.locator('[data-test=backup-why-not]')).toHaveCount(2);
    await expect(backups.locator('[data-test=backup-orphan]')).toHaveCount(1);
    await expect(backups.locator('[data-test=backup-delete]')).toHaveCount(4);
    await noSideways(page, '[data-test=backups]');
    if (OUT) await backups.screenshot({ path: path.join(OUT, `${'backups'}-${tag}.png`) });

    // Put the old branch back, and Delete backup: each shows its own plan first
    await backups.locator('[data-test=backup-restore]:not([disabled])').first().click();
    await expect(page.locator('[data-test=branch-action-restore] [data-test=restart-copies]')).toBeVisible();
    await noSideways(page, '.branch-action');
    await shot(page, 'restore', tag);
    await page.locator('[data-test=branch-action-cancel]').click();
    // The unfinished backup of a member who is gone can be deleted: its plan is the picture.
    await backups.locator('[data-test=backup-20261222-140000-mara] [data-test=backup-delete]').click();
    await expect(page.locator('[data-test=delete-plan]')).toBeVisible();
    await noSideways(page, '.branch-action');
    await shot(page, 'delete', tag);
    await page.locator('[data-test=branch-action-cancel]').click();
    await expect(dialog(page)).toHaveCount(0);
    expect(errors, 'page errors').toEqual([]);
  });
}
