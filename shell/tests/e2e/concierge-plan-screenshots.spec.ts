// The plan panel of a Concierge chat (ConciergePlan.vue) in headless Chrome against the phone-remote fake core: folded, open,
// waiting for a click, held, and a 10-step plan with very long lines; light and dark; 1280 and 375 wide. Each picture also
// measures: no sideways scrolling, the message box on screen, the panel at most 40% of the height, and on a phone every
// button of the panel at least 44 px tall.
//
//   npx playwright test concierge-plan-screenshots      (E2E_SKIP_BUILD=1 reuses out/e2e/renderer)
// Pictures go to $YAWBLE_TEAM_DOCS/concierge-plan/plan-<scene>-<size>-<theme>.png (else test-results/concierge-plan).
import { expect, test } from './phone/fixtures';
import { mkdirSync } from 'node:fs';
import path from 'node:path';
import type { Page } from '@playwright/test';
import { planFixture } from './phone/fake-core';
import { buildRenderer, builtDir, fakeRemote } from './phone/server';
import { settled } from './settle';

test.use({ channel: 'chrome', headless: true, actionTimeout: 8_000 });
test.setTimeout(180_000);

const SHOTS = path.join(process.env.YAWBLE_TEAM_DOCS || path.resolve(__dirname, '..', '..', 'test-results'), 'concierge-plan');
const SIZES = [{ name: '1280', w: 1280, h: 800 }, { name: '375', w: 375, h: 667 }];
const THEMES = ['light', 'dark'] as const;

type State = 'next' | 'later' | 'running' | 'asked' | 'waiting' | 'done';
const step = (n: number, state: State, extra: Record<string, unknown> = {}) => ({
  n, tool: 'tell', team: 'payments', text: `Tell the Manager to start the refund limit card (step ${n})`,
  detail: `tell payments: Start the card for the refund limit.\nUse 30 days.\n<b>Not bold</b> **not markdown**`, needs: null, state, ...extra });
const base = (steps: unknown[], extra: Record<string, unknown> = {}) => ({
  id: 7, agreedAt: '2026-12-26T10:00:00Z', expiresAt: '2026-12-28T10:00:00Z', held: null, waitingFor: 'payments to finish deliverable 35604', steps, ...extra });
const LONG = `${'A very long instruction line without a break that must wrap inside its own box. '.repeat(40)}\nhttps://example.invalid/${'segment/'.repeat(60)}\n${'x'.repeat(400)}`;

const SCENES: Record<string, { plan: unknown; open: boolean; details?: number[] }> = {
  folded: { plan: base([step(1, 'done'), step(2, 'waiting'), step(3, 'later', { needs: 'click' }), step(4, 'later')]), open: false },
  open: { plan: base([step(1, 'done'), step(2, 'waiting'), step(3, 'later', { needs: 'click' }), step(4, 'later', { needs: 'yes' })]), open: true, details: [2] },
  click: { plan: base([step(1, 'done'), step(2, 'asked', { tool: 'program_request', text: 'Run the program: dotnet build', needs: 'click' }), step(3, 'later')],
    { waitingFor: 'your click on request c12ab' }), open: true },
  held: { plan: base([step(1, 'done'), step(2, 'next'), step(3, 'later')], { held: 'cloud' }), open: true },
  long: { plan: base(Array.from({ length: 10 }, (_, i) => step(i + 1, i < 2 ? 'done' : i === 2 ? 'running' : i === 3 ? 'asked' : 'later',
    { text: `${'Step text that is as long as the core allows. '.repeat(4)}`.slice(0, 200), detail: LONG, needs: i % 2 ? 'click' : 'yes' })),
    { waitingFor: `Yawble Engineering Team to finish deliverable 35604, then ${'a very long wait '.repeat(12)}` }), open: true, details: [3, 4] },
};

test.beforeAll(async () => {
  test.setTimeout(600_000);
  mkdirSync(SHOTS, { recursive: true });
  await buildRenderer();
});
test.afterAll(() => { planFixture.current = null; });

async function openChat(page: Page, phone: boolean) {
  if (phone) await page.locator('[data-test=drawer-toggle]').click();
  await page.locator('[data-test=sidebar] [data-test=chat-item]').first().click();
  await expect(page.locator('[data-test=concierge-thread]')).toBeVisible();
}

for (const size of SIZES) {
  for (const theme of THEMES) {
    test(`plan panel ${size.name} ${theme}`, async ({ browser }) => {
      const s = fakeRemote(builtDir);
      s.core.setAsks(false);
      s.core.setNeedsYou(false);
      const phone = size.w < 760;
      const ctx = await browser.newContext({ viewport: { width: size.w, height: size.h }, isMobile: phone, hasTouch: phone, deviceScaleFactor: phone ? 2 : 1, colorScheme: theme });
      await ctx.addInitScript((t) => { try { localStorage.setItem('yawble.remoteTheme', t); } catch { /* none */ } }, theme);
      await s.attach(ctx);
      const errors: string[] = [];
      for (const [name, scene] of Object.entries(SCENES)) {
        planFixture.current = scene.plan;
        const page = await ctx.newPage();
        page.on('pageerror', (e) => errors.push(e.message));
        await page.goto(s.url);
        await expect(page.locator('[data-test=sidebar]')).toBeAttached({ timeout: 30_000 });
        await openChat(page, phone);
        const plan = page.locator('[data-test=plan]');
        await expect(plan).toBeVisible();
        const toggle = page.locator('[data-test=plan-toggle]');
        if ((await toggle.getAttribute('aria-expanded') === 'true') !== scene.open) await toggle.click();
        await expect(toggle).toHaveAttribute('aria-expanded', String(scene.open));
        if (scene.open) await expect(page.locator('[data-test=plan-step]')).toHaveCount((scene.plan as { steps: unknown[] }).steps.length);
        for (const i of scene.details ?? []) await page.locator('[data-test=plan-step-detail-toggle]').nth(i - 1).click();
        if (name === 'held') await expect(page.locator('[data-test=plan-held]')).toBeVisible();
        await settled(page);

        const m = await page.evaluate(() => {
          const rect = (sel: string) => document.querySelector(sel)?.getBoundingClientRect();
          const box = rect('[data-test=composer]');
          const p = rect('[data-test=plan]')!;
          const buttons = [...document.querySelectorAll<HTMLElement>('[data-test=plan] button')].map((b) => ({ t: b.textContent!.trim(), h: Math.round(b.getBoundingClientRect().height) }));
          const d = document.documentElement;
          return { sw: d.scrollWidth, iw: innerWidth, ih: innerHeight, planH: p.height, boxTop: box?.top ?? -1, boxBottom: box?.bottom ?? -1, boxH: box?.height ?? 0, buttons,
            planSideways: document.querySelector('[data-test=plan]')!.scrollWidth > document.querySelector('[data-test=plan]')!.clientWidth + 1 };
        });
        const where = `${name} ${size.name} ${theme}`;
        expect.soft(m.sw, `${where}: the page scrolls sideways`).toBeLessThanOrEqual(m.iw);
        expect.soft(m.planSideways, `${where}: the panel scrolls sideways`).toBe(false);
        expect.soft(m.planH, `${where}: the panel is at most 40% of the height`).toBeLessThanOrEqual(m.ih * 0.4 + 1);
        expect.soft(m.boxH, `${where}: the message box is shown`).toBeGreaterThan(30);
        expect.soft(m.boxTop, `${where}: the message box starts on screen`).toBeGreaterThanOrEqual(0);
        expect.soft(m.boxBottom, `${where}: the message box ends on screen`).toBeLessThanOrEqual(m.ih + 1);
        if (phone) expect.soft(m.buttons.filter((b) => b.h < 44), `${where}: panel buttons under 44 px`).toEqual([]);
        console.log(`[plan] ${where}: ${JSON.stringify({ planH: Math.round(m.planH), ih: m.ih, boxTop: Math.round(m.boxTop), boxBottom: Math.round(m.boxBottom), buttons: m.buttons.map((b) => b.h) })}`);
        await page.screenshot({ path: path.join(SHOTS, `plan-${name}-${size.name}-${theme}.png`) });
        await page.close();
      }
      expect(errors).toEqual([]);
      await ctx.close();
    });
  }
}
