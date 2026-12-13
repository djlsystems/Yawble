// Attach by request in the desktop window, in headless Chrome: the built renderer (index.html) with a test bridge for
// the preload API and a fake core (no real core, cloud or system program). The Cloud Link part of the fake keeps the
// link.status contract as the core does: off -> link.pair -> starting (code, pairUrl) -> awaiting {org, workgroup,
// requestedBy, expiresAt} -> connecting/connected on approval; denied / cancelled end in off with a one-shot ended
// {outcome, reason, rule, at} until link.dismissEnded. Pushes go to the window as link.state, as the core sends them.
// The browser is never opened: window.open is recorded.
//
//   npx playwright test cloud-link-attach   (E2E_SKIP_BUILD=1 reuses out/e2e/renderer)
import { expect, test, type Browser, type Page } from './phone/fixtures';
import { existsSync } from 'node:fs';
import path from 'node:path';
import { createFakeCore } from './phone/fake-core';
import { buildRenderer, builtDir } from './phone/server';

test.use({ channel: 'chrome', headless: true, actionTimeout: 8_000 });
test.setTimeout(90_000);

const SITE = 'https://yawble-window.test';
const HAND_OVER = "Attaching hands control of this computer's org-managed settings to the organization. Its Org Admins decide what runs here. You can detach at any time.";
const AWAITING = { org: 'Acme', workgroup: 'Platform', requestedBy: 'pat@example.com', expiresAt: '2026-12-12T18:00:00Z' };

test.beforeAll(async () => { test.setTimeout(600_000); await buildRenderer(); });

function computer() {
  const core = createFakeCore();
  core.setAsks(false);
  core.setNeedsYou(false);
  const off = {
    state: 'off', url: null, defaultUrl: 'https://cloud.yawble.ai/', pairUrl: null, machineName: 'FAKE-PC', appVersion: '1.42.0', code: null, codeExpiresAt: null,
    awaiting: null, ended: null, instanceId: null, instanceName: null, org: null, workgroup: null, attachedBy: null, attachedAt: null, allows: { yawbleAgent: true }, viewers: [] as string[], error: null,
  };
  let link: Record<string, unknown> = { ...off };
  const sent: string[] = [];
  const onChange: (() => void)[] = [];
  const set = (s: Record<string, unknown>) => { link = { ...link, ...s }; for (const f of onChange) f(); };

  function fromWindow(method: string, params: any): { result?: unknown; error?: { code: string; message: string } } {
    if (method.startsWith('link.') && ['link.status', 'link.pair', 'link.cancel', 'link.dismissEnded', 'link.forget', 'link.setAllows'].includes(method)) sent.push(method);
    switch (method) {
      case 'link.status': return { result: link };
      case 'link.pair':
        link = { ...link, state: 'starting', url: params.url, code: 'ABCD-2345', codeExpiresAt: '2026-12-11T18:10:00Z', pairUrl: 'https://cloud.yawble.ai/attach?code=ABCD-2345', ended: null };
        return { result: link };
      case 'link.cancel':
        if (link.state !== 'starting' && link.state !== 'awaiting') return { error: { code: 'bad_state', message: 'nothing to cancel' } };
        link = { ...off, ended: { outcome: 'cancelled', reason: 'You cancelled the request.', rule: null, at: new Date().toISOString() } };
        return { result: link };
      case 'link.dismissEnded': link = { ...link, ended: null }; return { result: link };
      case 'link.forget': link = { ...off }; return { result: link };
      case 'link.devices': return { result: { signing: 'warn', people: [], pending: [], yuriRequests: [] } };
      case 'link.orgActions': return { result: null };
    }
    const out = JSON.parse(core.answer(JSON.stringify({ id: 1, method, params }))!);
    return out.error ? { error: out.error } : { result: out.result };
  }

  return {
    sent, onChange, link: () => link, fromWindow,
    /** The site took the request: an Org Admin of Acme must approve. */
    claim() { set({ state: 'awaiting', code: null, codeExpiresAt: null, pairUrl: null, awaiting: AWAITING }); },
    approve() {
      set({ state: 'connecting', awaiting: null, instanceId: 'i1', instanceName: 'FAKE-PC', org: 'Acme', workgroup: 'Platform', attachedBy: 'pat@example.com', attachedAt: '2026-12-11T17:00:00Z' });
      set({ state: 'connected' });
    },
    deny() { set({ ...off, ended: { outcome: 'denied', reason: 'Robin denied the request', rule: null, at: new Date().toISOString() } }); },
  };
}
type Computer = ReturnType<typeof computer>;

async function openWindow(browser: Browser, pc: Computer) {
  const ctx = await browser.newContext({ viewport: { width: 1280, height: 800 }, reducedMotion: 'reduce' });
  await ctx.route(`${SITE}/**`, async (route) => {
    const rel = decodeURIComponent(new URL(route.request().url()).pathname).replace(/^\/+/, '');
    const file = path.resolve(builtDir, rel || 'index.html');
    if (!file.startsWith(builtDir) || !existsSync(file)) return route.fulfill({ status: 404, body: 'not found' });
    return route.fulfill({ path: file });
  });
  // Nothing leaves the test: any other address is refused.
  await ctx.route((url) => !url.href.startsWith(SITE), (route) => route.abort());
  const page = await ctx.newPage();
  const errors: string[] = [];
  page.on('pageerror', (e) => errors.push(e.message));
  await page.exposeFunction('__core', (method: string, params: unknown) => JSON.stringify(pc.fromWindow(method, params)));
  await page.addInitScript(() => {
    const listeners = new Set<(e: unknown) => void>();
    const call = async (method: string, params?: unknown) => {
      const r = JSON.parse(await (window as any).__core(method, params ?? null));
      if (r.error) throw Object.assign(new Error(r.error.message), { code: r.error.code });
      return r.result;
    };
    (window as any).__opened = [];
    window.open = ((u?: string | URL) => { (window as any).__opened.push(String(u)); return null; }) as typeof window.open;
    (window as any).__push = (e: unknown) => { for (const l of listeners) l(e); };
    (window as any).yawble = {
      call, getInfo: () => call('core.getInfo'), getAvailableBackends: () => call('sandbox.getAvailableBackends'),
      onEvent: (l: (e: unknown) => void) => { listeners.add(l); return () => listeners.delete(l); },
      openTerminal: async () => {}, pickFolder: async () => null, platform: 'win32',
    };
  });
  const pushNow = () => { void page.evaluate((d) => (window as any).__push({ event: 'link.state', data: d }), pc.link()).catch(() => {}); };
  pc.onChange.push(pushNow);
  await page.goto(`${SITE}/index.html`);
  await expect(page.locator('[data-test=cloud-link-indicator]')).toBeVisible({ timeout: 30_000 });
  return { ctx, page, errors };
}

const indicator = (page: Page) => page.locator('[data-test=cloud-link-indicator]');
const colourOf = (page: Page) => indicator(page).evaluate((el) => getComputedStyle(el).color);
const themeVar = (page: Page, name: string) => page.evaluate((n) => {
  const probe = document.createElement('span');
  probe.style.color = `var(${n})`;
  document.body.appendChild(probe);
  const c = getComputedStyle(probe).color;
  probe.remove();
  return c;
}, name);

/** From off: Attach to an organization, the hand-over statement, Continue: the code, and the attach page "opened". */
async function attach(page: Page, pc: Computer) {
  await indicator(page).click();
  const dialog = page.locator('section[role=dialog][aria-label="Cloud Link"]');
  await expect(dialog.locator('[data-test=link-state]')).toHaveText('Not attached');
  await dialog.locator('[data-test=link-attach]').click();
  await expect(dialog.locator('[data-test=link-hand-over-text]')).toHaveText(HAND_OVER);
  expect(pc.sent.filter((m) => m === 'link.pair')).toEqual([]);
  await dialog.locator('[data-test=link-hand-over-continue]').click();
  await expect(dialog.locator('[data-test=link-code]')).toHaveText('ABCD-2345');
  expect(await page.evaluate(() => (window as any).__opened)).toEqual(['https://cloud.yawble.ai/attach?code=ABCD-2345']);
  await expect(indicator(page)).toHaveClass(/\bstarting\b/);
  return dialog;
}

test('attach -> awaiting (orange icon, awaiting view) -> approved: connected, attached view', async ({ browser }) => {
  const pc = computer();
  const { page, ctx, errors } = await openWindow(browser, pc);
  await expect(indicator(page)).toHaveClass(/\boff\b/);

  const dialog = await attach(page, pc);
  pc.claim();
  await expect(dialog.locator('[data-test=link-awaiting-text]')).toContainText('Waiting for an Org Admin of Acme to approve (requested by pat@example.com');
  await expect(dialog.locator('[data-test=link-cancel-request]')).toHaveText('Cancel request');
  await expect(indicator(page)).toHaveClass(/\bawaiting\b/);
  expect(await colourOf(page)).toBe(await themeVar(page, '--warn'));

  pc.approve();
  await expect(dialog.locator('[data-test=link-state]')).toHaveText('Connected');
  await expect(dialog.locator('[data-test=link-org]')).toHaveText('Acme');
  await expect(dialog.locator('[data-test=link-workgroup]')).toHaveText('Platform');
  await expect(dialog.locator('[data-test=link-attached-by]')).toHaveText('pat@example.com');
  await expect(dialog.locator('[data-test=link-version]')).toHaveText('1.42.0');
  await expect(dialog.locator('[data-test=link-forget]')).toBeVisible();
  await expect(dialog.locator('[data-test=link-show-code]')).toHaveCount(0);
  await expect(dialog.locator('[data-test=link-allow-all]')).toHaveCount(0);
  await expect(indicator(page)).toHaveClass(/\bconnected\b/);
  expect(await colourOf(page)).toBe(await themeVar(page, '--dot-ok'));
  expect(pc.sent).not.toContain('link.cancel');
  expect(errors).toEqual([]);
  await ctx.close();
});

test('attach -> awaiting -> denied: off, the reason once in the dialog and as a notice, dismissed', async ({ browser }) => {
  const pc = computer();
  const { page, ctx, errors } = await openWindow(browser, pc);
  const dialog = await attach(page, pc);
  pc.claim();
  await expect(indicator(page)).toHaveClass(/\bawaiting\b/);
  pc.deny();
  await expect(dialog.locator('[data-test=link-ended-text]')).toHaveText('Robin denied the request');
  await expect(page.locator('[data-test=link-ended-notice]')).toContainText('Cloud Link: Robin denied the request');
  await expect(indicator(page)).toHaveClass(/\boff\b/);
  await dialog.locator('[data-test=link-ended-ok]').click();
  await expect(dialog.locator('[data-test=link-ended]')).toHaveCount(0);
  await expect(page.locator('[data-test=link-ended-notice]')).toHaveCount(0);
  expect(pc.sent.filter((m) => m === 'link.dismissEnded')).toHaveLength(1);
  expect(errors).toEqual([]);
  await ctx.close();
});

test('attach -> awaiting -> Cancel request: link.cancel, off, "You cancelled the request." once', async ({ browser }) => {
  const pc = computer();
  const { page, ctx, errors } = await openWindow(browser, pc);
  const dialog = await attach(page, pc);
  pc.claim();
  await dialog.locator('[data-test=link-cancel-request]').click();
  await expect(dialog.locator('[data-test=link-ended-text]')).toHaveText('You cancelled the request.');
  await expect(indicator(page)).toHaveClass(/\boff\b/);
  expect(pc.sent.filter((m) => m === 'link.cancel')).toHaveLength(1);
  // Closed and dismissed from the notice: it does not come back on the next open.
  await dialog.locator('[data-test=modal-close]').click();
  await page.locator('[data-test=link-ended-dismiss]').click();
  await expect(page.locator('[data-test=link-ended-notice]')).toHaveCount(0);
  await indicator(page).click();
  await expect(page.locator('[data-test=link-attach]')).toBeVisible();
  await expect(page.locator('[data-test=link-ended]')).toHaveCount(0);
  expect(errors).toEqual([]);
  await ctx.close();
});

test('hand-over Cancel sends nothing', async ({ browser }) => {
  const pc = computer();
  const { page, ctx, errors } = await openWindow(browser, pc);
  await indicator(page).click();
  await page.locator('[data-test=link-attach]').click();
  await page.locator('[data-test=link-hand-over-cancel]').click();
  await expect(page.locator('[data-test=link-hand-over]')).toHaveCount(0);
  expect(pc.sent.filter((m) => m !== 'link.status')).toEqual([]);
  expect(await page.evaluate(() => (window as any).__opened)).toEqual([]);
  expect(errors).toEqual([]);
  await ctx.close();
});

test('restart while awaiting: the reloaded window shows the orange icon and the awaiting view comes back', async ({ browser }) => {
  const pc = computer();
  const { page, ctx, errors } = await openWindow(browser, pc);
  await attach(page, pc);
  pc.claim();
  await expect(indicator(page)).toHaveClass(/\bawaiting\b/);

  await page.reload();
  await expect(indicator(page)).toHaveClass(/\bawaiting\b/, { timeout: 30_000 });
  expect(await colourOf(page)).toBe(await themeVar(page, '--warn'));
  await expect(indicator(page)).toHaveAttribute('title', /Waiting for an Org Admin of Acme to approve/);
  await indicator(page).click();
  await expect(page.locator('[data-test=link-awaiting-text]')).toContainText('Waiting for an Org Admin of Acme to approve (requested by pat@example.com');
  await expect(page.locator('[data-test=link-cancel-request]')).toBeVisible();
  expect(errors).toEqual([]);
  await ctx.close();
});
