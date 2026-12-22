// The bell: what waits for the person, in headless Chrome against the fake core of phone-remote.spec.ts (the remote
// view, remote.html, its socket routed to the fake core). At 1280x800 and 375x740, light and dark:
//  - nothing waits: no bell in the title bar, none on a team;
//  - something waits: the bell sits between the theme switch and the Settings gear with its count; its list names each
//    thing with its team; choosing one opens that team's page; the same bell marks the team in the sidebar and on its
//    tile in the Teams list.
// Screenshots go to $YAWBLE_TEAM_DOCS/team-alerts/.
//
//   npx playwright test team-alerts      (E2E_SKIP_BUILD=1 reuses out/e2e/renderer)
import { TEAM1_UID, expect, test, type Browser } from './phone/fixtures';
import path from 'node:path';
import { buildRenderer, builtDir, ensureDir, fakeRemote } from './phone/server';

test.use({ channel: 'chrome', headless: true, actionTimeout: 8_000 });
test.setTimeout(60_000);

const shots = process.env.YAWBLE_TEAM_DOCS ? path.join(process.env.YAWBLE_TEAM_DOCS, 'team-alerts') : null;
test.beforeAll(async () => { test.setTimeout(600_000); if (shots) ensureDir(shots); await buildRenderer(); });

const at = (minutesAgo: number) => new Date(Date.now() - minutesAgo * 60_000).toISOString();
const ALERTS = [
  { kind: 'question', title: 'Refund the whole order or only the damaged item?', team: 'payments', teamId: TEAM1_UID, at: at(2) },
  { kind: 'folder', title: 'D:/work/fixtures', team: 'checkout-web-with-a-rather-long-team-name', teamId: 'tm2', at: at(9) },
  { kind: 'host', title: 'api.example.invalid', team: 'payments', teamId: TEAM1_UID, at: at(70) },
];

async function open(browser: Browser, w: number, h: number, theme: 'light' | 'dark', alerts: unknown[] | null) {
  const mobile = w < 760;
  const ctx = await browser.newContext({ viewport: { width: w, height: h }, isMobile: mobile, hasTouch: mobile, colorScheme: theme, reducedMotion: 'reduce' });
  const s = fakeRemote(builtDir);
  s.core.setAsks(false);
  s.core.setAlerts(alerts);
  await s.attach(ctx);
  const page = await ctx.newPage();
  const errors: string[] = [];
  page.on('pageerror', (e) => errors.push(e.message));
  await page.goto(s.url);
  await expect(page.locator('[data-test=sidebar]')).toBeAttached({ timeout: 30_000 });
  await expect(page.locator('[data-test=slots]')).toContainText('Run slots', { timeout: 15_000 });
  return { page, errors };
}

test('nothing waits: no bell in the title bar and none on a team', async ({ browser }) => {
  const { page, errors } = await open(browser, 1280, 800, 'dark', []);
  await expect(page.locator('[data-test=settings-gear]')).toBeVisible();
  await expect(page.locator('[data-test=alert-bell]')).toHaveCount(0);
  await expect(page.locator('[data-test=alert-mark]')).toHaveCount(0);
  expect(errors).toEqual([]);
});

for (const [w, h] of [[1280, 800], [375, 740]] as const) {
  for (const theme of ['light', 'dark'] as const) {
    test(`${w}x${h} ${theme}: the bell lists what waits with its team, opens the team, and marks the team`, async ({ browser }) => {
      const { page, errors } = await open(browser, w, h, theme, ALERTS);
      const bell = page.locator('[data-test=alert-bell-button]');
      await expect(bell).toBeVisible();
      await expect(bell.locator('[data-test=alert-count]')).toHaveText('3');
      await expect(bell).toHaveAttribute('aria-label', 'Notifications (3)');

      // Between the theme switch and the gear, on the bar's line.
      const box = async (sel: string) => (await page.locator(sel).boundingBox())!;
      const [toggle, b, gear] = [await box('[data-test=theme-toggle]'), await box('[data-test=alert-bell-button]'), await box('[data-test=settings-gear]')];
      expect(b.x).toBeGreaterThanOrEqual(toggle.x + toggle.width - 1);
      expect(gear.x).toBeGreaterThanOrEqual(b.x + b.width - 1);
      expect(Math.abs((b.y + b.height / 2) - (gear.y + gear.height / 2))).toBeLessThanOrEqual(3);

      await bell.click();
      const list = page.locator('[data-test=alert-list]');
      await expect(list).toBeVisible();
      await expect(list.locator('[data-test=alert-row]')).toHaveCount(3);
      await expect(list.locator('[data-test=alert-team]').first()).toHaveText('payments');
      await expect(list.locator('[data-test=alert-title]').first()).toHaveText(ALERTS[0].title);
      // The list stays inside the window.
      const lb = (await list.boundingBox())!;
      expect(lb.x).toBeGreaterThanOrEqual(0);
      expect(lb.x + lb.width).toBeLessThanOrEqual(w + 0.5);
      if (shots) await page.screenshot({ path: path.join(shots, `bell-open-${w}-${theme}.png`) });

      // Choosing the second one opens its team's page, and the list closes.
      await list.locator('[data-test=alert-row]').nth(1).click();
      await expect(list).toHaveCount(0);
      await expect(page.locator('[data-test=team-title]')).toContainText('checkout-web-with-a-rather-long-team-name');

      // The same bell marks the team: on its tile in the Teams list, and on its row in the sidebar (a phone's is in the drawer).
      if (w >= 760) {
        const rows = page.locator('[data-test=team-item]');
        await expect(rows.nth(0).locator('[data-test=alert-count]')).toHaveText('2');
        await expect(rows.nth(1).locator('[data-test=alert-count]')).toHaveText('1');
        await page.locator('[data-test=nav-teams]').click();
        await expect(page.locator('[data-test=team-card]').nth(0).locator('[data-test=alert-count]')).toHaveText('2');
        await expect(page.locator('[data-test=team-card]').nth(1).locator('[data-test=alert-count]')).toHaveText('1');
        if (shots) await page.screenshot({ path: path.join(shots, `teams-${w}-${theme}.png`) });
      }
      expect(errors).toEqual([]);
    });
  }
}
