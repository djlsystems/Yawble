// A request to run a program on this computer, in a real browser (headless Chrome), on remote.html against the FAKE
// core of phone-remote.spec.ts with one request waiting for the team payments (setProgramAsks). At 1280 and 375 px:
//  - the bell names it "Program to run" with its team; choosing it opens the team's page, where the card says who asks
//    and why, shows the program's full path, each argument, the folder, the script and its branch, the time limit and
//    the secret by its Connection, warns in one line, and offers Allow once, Always allow for this team, Don't allow;
//  - Always allow for this team sends the answer and the card goes;
//  - the Board's Needs You lane shows the same card and counts it; Don't allow there sends the note;
//  - a Visitor (read-only) sees the card with its answers held;
//  - Settings > Integrations lists it under "Programs agents may run": waiting with the same three answers, then, once
//    allowed, as an entry with its command in one line, who asked and why, and Revoke and Advanced; "Add a program
//    yourself" opens the options form empty.
// The page never scrolls sideways. Screenshots go to $YAWBLE_TEAM_DOCS/program-asks/.
//
//   npx playwright test tests/e2e/program-asks.spec.ts --project=phone      (E2E_SKIP_BUILD=1 reuses out/e2e/renderer)
import { TEAM1_UID, expect, test, type Browser } from './phone/fixtures';
import { mkdirSync } from 'node:fs';
import path from 'node:path';
import { type Access } from './phone/fake-core';
import { buildRenderer, builtDir, fakeRemote } from './phone/server';

test.use({ channel: 'chrome', headless: true, actionTimeout: 8_000 });
test.setTimeout(60_000);

test.beforeAll(async () => { test.setTimeout(600_000); await buildRenderer(); });
// The fake core's request is shared by every spec file the worker runs: none is left waiting after a test.
test.afterEach(() => { const { core } = fakeRemote(builtDir); core.setProgramAsks(false); core.setAlerts(null); core.setNeedsYou(true); core.setAccess('full'); });

const shots = process.env.YAWBLE_TEAM_DOCS ? path.join(process.env.YAWBLE_TEAM_DOCS, 'program-asks') : null;
if (shots) mkdirSync(shots, { recursive: true });

const ALERT = { kind: 'program', title: 'pwsh.exe -File scripts/deploy.ps1 -Target production', team: 'payments', teamId: TEAM1_UID, at: new Date(Date.now() - 180_000).toISOString() };

async function open(browser: Browser, access: Access, w: number, h: number, theme: 'light' | 'dark') {
  const s = fakeRemote(builtDir);
  s.core.setAsks(false);
  s.core.setNeedsYou(false);
  s.core.setProgramAsks(true);
  s.core.setAlerts([ALERT]);
  s.core.setAccess(access);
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
const noSideScroll = async (page: import('./phone/fixtures').Page) =>
  page.evaluate(() => document.scrollingElement!.scrollWidth <= window.innerWidth + 1);

for (const [w, h, theme] of [[1280, 800, 'dark'], [375, 740, 'light']] as const) {
  test(`at ${w}px (${theme}): the bell names the program to run, the team's page shows its card, Always allow answers it`, async ({ browser }) => {
    const { s, page, ctx, errors } = await open(browser, 'full', w, h, theme);
    await page.locator('[data-test=alert-bell-button]').click();
    const row = page.locator('[data-test=alert-list] [data-test=alert-row]');
    await expect(row).toHaveCount(1);
    await expect(row.locator('[data-test=alert-team]')).toHaveText('payments');
    await expect(row).toContainText('Program to run');
    await expect(row.locator('[data-test=alert-title]')).toHaveText(ALERT.title);
    if (shots) await page.screenshot({ path: path.join(shots, `bell-${w}-${theme}.png`) });

    await row.click();
    await expect(page.locator('[data-test=team-title]')).toContainText('payments');
    const card = page.locator('[data-test=task-ask]');
    await expect(card).toBeVisible();
    await expect(card.locator('[data-test=task-ask-title]')).toHaveText("payments's Manager asks to run a program on this computer");
    await expect(card.locator('[data-test=task-ask-reason]')).toHaveText('Deploy the payments site you asked for.');
    await expect(card.locator('[data-test=task-ask-program]')).toHaveText('C:\\Program Files\\PowerShell\\7\\pwsh.exe');
    await expect(card.locator('[data-test=task-ask-arg]')).toHaveText(['-File', 'scripts/deploy.ps1', '-Target', 'production']);
    await expect(card.locator('[data-test=task-ask-folder]')).toHaveText('Z:\\work\\payments');
    await expect(card.locator('[data-test=task-ask-script]')).toHaveText('scripts/deploy.ps1');
    await expect(card.locator('[data-test=task-ask-repo]')).toContainText('in the repository main, branch main');
    await expect(card.locator('[data-test=task-ask-limit]')).toHaveText('10 minutes');
    await expect(card.locator('[data-test=task-ask-binding]')).toHaveText('the deploy token from your Azure connection (as AZURE_TOKEN)');
    await expect(card.locator('[data-test=task-ask-warning]')).toHaveText('It runs outside the sandbox, as you. Allow it only if you know what this command does.');
    await expect(card.locator('[data-test=task-ask-buttons] button')).toHaveText(['Allow once', 'Always allow for this team', "Don't allow"]);
    await expect(card).not.toContainText(/host task|pin mode/i);
    // The program's path is monospaced.
    expect(await card.locator('[data-test=task-ask-program]').evaluate((e) => getComputedStyle(e).fontFamily)).toMatch(/mono|Consolas/i);
    expect(await noSideScroll(page), 'the page never scrolls sideways').toBe(true);
    if (w < 760) {
      const [a, b] = await card.locator('[data-test=task-ask-buttons] button').evaluateAll((els) => els.slice(0, 2).map((e) => e.getBoundingClientRect()));
      expect(b.top).toBeGreaterThan(a.top); // a phone: the buttons stack
    }
    if (shots) await card.screenshot({ path: path.join(shots, `card-${w}-${theme}.png`) });

    await card.locator('[data-test=task-ask-always]').click();
    await expect(page.locator('[data-test=task-ask]')).toHaveCount(0);
    expect(s.core.programAnswer()).toEqual({ answer: 'always' });
    expect(errors).toEqual([]);
    await ctx.close();
  });
}

test("the Board's Needs You lane shows the request and counts it; Don't allow sends the note", async ({ browser }) => {
  const { s, page, ctx, errors } = await open(browser, 'full', 1280, 800, 'light');
  await page.locator('[data-test=nav-board]').click();
  const lane = page.locator('[data-test=lane-blocked]');
  const card = lane.locator('[data-test=task-ask]');
  await expect(card).toBeVisible({ timeout: 15_000 });
  await expect(card.locator('[data-test=task-ask-title]')).toHaveText("payments's Manager asks to run a program on this computer");
  const before = Number(await lane.locator('header .count').innerText());
  expect(before).toBeGreaterThanOrEqual(1);
  expect(await noSideScroll(page), 'the page never scrolls sideways').toBe(true);
  if (shots) await lane.screenshot({ path: path.join(shots, 'board-lane.png') });

  await card.locator('input').fill('not before the weekend');
  await card.locator('[data-test=task-ask-decline]').click();
  await expect(lane.locator('[data-test=task-ask]')).toHaveCount(0);
  expect(s.core.programAnswer()).toEqual({ answer: 'decline', note: 'not before the weekend' });
  await expect(lane.locator('header .count')).toHaveText(String(before - 1));
  expect(errors).toEqual([]);
  await ctx.close();
});

test('a Visitor (read-only) sees the request with its answers held', async ({ browser }) => {
  const { s, page, ctx, errors } = await open(browser, 'read', 1280, 800, 'dark');
  await page.locator('[data-test=alert-bell-button]').click();
  await page.locator('[data-test=alert-list] [data-test=alert-row]').click();
  const card = page.locator('[data-test=task-ask]');
  await expect(card).toBeVisible();
  for (const b of ['once', 'always', 'decline']) await expect(card.locator(`[data-test=task-ask-${b}]`)).toBeDisabled();
  expect(s.core.programAnswer()).toBeNull();
  expect(errors).toEqual([]);
  await ctx.close();
});

test('Settings > Integrations: Programs agents may run lists the waiting request, then the allowed entry', async ({ browser }) => {
  const { s, page, ctx, errors } = await open(browser, 'full', 1280, 800, 'light');
  await page.getByTestId('settings-gear').click();
  await expect(page.locator('[data-test=settings]')).toBeVisible();
  await page.locator('[data-test=settings] [data-test=open-integrations]').first().click();
  const panel = page.locator('[data-test=tasks]');
  await expect(panel.locator('h3')).toHaveText('Programs agents may run');
  await expect(panel).not.toContainText(/host task|pin mode/i);
  await expect(panel.locator('[data-test=tasks-waiting-title]')).toHaveText('Waiting for your answer');
  const card = panel.locator('[data-test=task-ask]');
  await expect(card.locator('[data-test=task-ask-buttons] button')).toHaveText(['Allow once', 'Always allow for this team', "Don't allow"]);
  await expect(panel.locator('[data-test=tasks-empty]')).toHaveText('Nothing is allowed for this team yet.');
  await expect(panel.locator('[data-test=task-form]')).toHaveCount(0);
  if (shots) await panel.screenshot({ path: path.join(shots, 'settings-waiting.png') });

  await card.locator('[data-test=task-ask-once]').click();
  await expect(panel.locator('[data-test=task-ask]')).toHaveCount(0);
  expect(s.core.programAnswer()).toEqual({ answer: 'once' });
  const entry = panel.locator('[data-test=task-deploy]');
  await expect(entry.locator('[data-test=task-command]')).toHaveText('pwsh -File scripts/deploy.ps1 -Target production');
  await expect(entry.locator('[data-test=task-approval]')).toHaveText('Allowed once: you are asked each time');
  await expect(entry.locator('[data-test=task-asked]')).toHaveText('Asked by Manager: Deploy the payments site you asked for.');
  await expect(entry.locator('[data-test=task-last]')).toHaveText('Has not run yet.');
  await expect(entry.locator('[data-test=task-revoke]')).toHaveText('Revoke');
  await entry.locator('[data-test=task-advanced]').click();
  const options = page.locator('[role=dialog]');
  await expect(options.locator('h2')).toHaveText('Advanced options of deploy');
  await expect(options.locator('[data-test=task-name]')).toHaveValue('deploy');
  if (shots) await page.screenshot({ path: path.join(shots, 'settings-allowed.png') });
  await options.locator('[data-test=task-cancel-edit]').click();
  await expect(page.locator('[role=dialog]')).toHaveCount(0);

  await panel.locator('[data-test=task-add]').click();
  const dialog = page.locator('[role=dialog]');
  await expect(dialog.locator('h2')).toHaveText('Add a program yourself');
  const form = dialog.locator('[data-test=task-form]');
  await expect(form.locator('[data-test=task-program]')).toHaveValue('');
  expect(await noSideScroll(page), 'the page never scrolls sideways').toBe(true);
  expect(errors).toEqual([]);
  await ctx.close();
});
