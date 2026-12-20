// The Settings (i) tips in headless Chrome, in the desktop window of the built renderer over the FAKE core of
// phone-remote.spec.ts (a few Settings answers added here). No Electron, no real core, no agent.
// At 1280x800 light and dark and 375x740: on every tab, each (i) opens a popover that is inside the window, on top
// (not clipped or covered), drawn in the theme's --surface / --ink; Escape closes only the popover and Settings stays;
// a click outside closes it. In Guardrails and the Skills form the (i) is on the label title's line. A click on the
// (i) of a checkbox's label leaves the box as it was. Screenshots go to $YAWBLE_TEAM_DOCS/card1181/.
//
//   npx playwright test settings-info-tips-verify      (E2E_SKIP_BUILD=1 reuses out/e2e/renderer)
import { expect, test, type Browser, type Page } from './phone/fixtures';
import path from 'node:path';
import { existsSync } from 'node:fs';
import { createFakeCore } from './phone/fake-core';
import { ORIGIN, buildRenderer, builtDir, ensureDir } from './phone/server';

test.use({ channel: 'chrome', headless: true, actionTimeout: 8_000 });
test.setTimeout(120_000);

const shots = process.env.YAWBLE_TEAM_DOCS ? path.join(process.env.YAWBLE_TEAM_DOCS, 'card1181') : null;
test.beforeAll(async () => { test.setTimeout(600_000); if (shots) ensureDir(shots); await buildRenderer(); });

const extra: Record<string, unknown> = {
  // The System panel shows its three (i)s only once the core's info (with the sandbox's facts) has loaded.
  'core.getInfo': {
    product: 'Yawble', version: '0.0.0+dev.fake', platform: 'win32', os: 'Windows (fake)', dotnet: '10', pid: 1, schema: [], hostChecks: [],
    sandbox: { sdkVersion: '1.0.0', nativeVersion: '1.0.0', requestContract: 'v1', telemetryEnabled: false },
  },
  'scripts.appSettings': { tellOtherTeams: true, runLimit: 4 },
  'network.certCheckHosts': { port: 80, methods: ['GET', 'POST'], hosts: [{ pattern: '*.digicert.com', authority: 'DigiCert', pathPrefix: '/pki/' }] },
  'updates.status': { state: 'upToDate', current: '1.0.0', latest: '1.0.0', auto: true, managed: false, canInstall: true, available: false, notesUrl: '', checkedAt: null },
  'updates.autoStatus': { on: false, effective: true, disabledReason: null, phase: 'off', waitingFor: [], readySince: null, longWait: false, longWaitText: null, countdown: null, notNowUntil: null, updatedItself: null },
  'concierge.defaults': { defaultAgent: null, notesLimit: 10000, notesLimits: [10000, 20000], lessonsLimit: 4000, lessonsLimits: [4000, 8000] },
  'teams.defaults': { manager: { name: 'Manager', cli: 'claude' }, members: [], memberNames: ['Ana'], countries: [{ code: 'en-US', label: 'United States' }], country: 'en-US', usedCount: 0, hireList: [] },
  'link.status': {
    state: 'online', url: 'https://cloud.example.invalid/', defaultUrl: 'https://cloud.example.invalid/', pairUrl: null, machineName: 'DESK', code: null,
    codeExpiresAt: null, instanceId: 'i-1', instanceName: 'DESK', org: 'Contoso', workgroup: 'Platform', allowHostTerminals: false, viewers: [], error: null, showCode: true,
  },
  'link.devices': { signing: 'warn', people: [], pending: [] },
};

async function open(browser: Browser, w: number, h: number, theme: 'light' | 'dark') {
  const ctx = await browser.newContext({ viewport: { width: w, height: h }, colorScheme: theme, reducedMotion: 'reduce' });
  const core = createFakeCore();
  core.setAsks(false);
  let id = 0;
  const writes: string[] = [];
  await ctx.exposeBinding('__tipCall', (_src, method: string, params: unknown) => {
    if (/\.set|setShowCode|setAuto/.test(method)) writes.push(method);
    if (method in extra) return JSON.stringify({ id: ++id, result: extra[method] });
    return core.answer(JSON.stringify({ id: ++id, method, params }));
  });
  await ctx.addInitScript(() => {
    const call = async (method: string, params?: unknown) => {
      const out = JSON.parse(await (window as any).__tipCall(method, params ?? null));
      if (out.error) throw Object.assign(new Error(out.error.message), { code: out.error.code });
      return out.result;
    };
    (window as any).yawble = {
      platform: 'win32', getInfo: () => call('core.getInfo'), getAvailableBackends: async () => [], call,
      onEvent: () => () => {}, openTerminal: async () => {}, pickFolder: async () => null, setTheme: () => {},
    };
  });
  await ctx.route(`${ORIGIN}/**`, async (route) => {
    const rel = decodeURIComponent(new URL(route.request().url()).pathname).replace(/^\/+/, '');
    const file = path.resolve(builtDir, rel || 'index.html');
    if (!file.startsWith(builtDir) || !existsSync(file)) return route.fulfill({ status: 404, body: 'not found' });
    return route.fulfill({ path: file });
  });
  const page = await ctx.newPage();
  const errors: string[] = [];
  page.on('pageerror', (e) => errors.push(e.message));
  await page.goto(`${ORIGIN}/index.html`);
  await expect(page.locator('[data-test=sidebar]')).toBeAttached({ timeout: 30_000 });
  await page.getByTestId('settings-gear').click();
  await expect(page.locator('[data-test=settings]')).toBeVisible();
  return { page, errors, writes };
}

async function gotoTab(page: Page, test: string) {
  const back = page.locator('[data-test=settings-back]');
  if (await back.isVisible()) await back.click();
  await page.locator(`[data-test=${test}]`).click();
}

/** The popover's box, whether the point at its centre is in it, its colours and the theme's. */
async function measurePop(page: Page, popSel: string) {
  return page.locator(popSel).evaluate((pop) => {
    pop.scrollIntoView({ block: 'nearest', inline: 'nearest' });
    const r = pop.getBoundingClientRect();
    const hit = document.elementFromPoint(r.x + r.width / 2, r.y + Math.min(r.height / 2, 8));
    const probe = document.createElement('div');
    probe.style.cssText = 'background: var(--surface); color: var(--ink); position: absolute;';
    document.body.appendChild(probe);
    const want = getComputedStyle(probe);
    const out = {
      left: r.left, right: r.right, top: r.top, bottom: r.bottom, inner: window.innerWidth, innerH: window.innerHeight,
      onTop: !!hit && pop.contains(hit),
      bg: getComputedStyle(pop).backgroundColor, ink: getComputedStyle(pop).color, wantBg: want.backgroundColor, wantInk: want.color,
    };
    probe.remove();
    return out;
  });
}

const TABS: [string, string, number][] = [
  ['General', 'open-general', 2], ['Agents', 'open-agents', 6], ['Concierge', 'open-concierge', 1], ['Teams', 'open-teams', 1],
  ['Skills', 'open-skills', 0], ['Guardrails', 'open-global-policy', 1], ['Integrations', 'open-integrations', 1],
  ['Scripts', 'open-scripts-settings', 2], ['Cloud Link', 'open-link', 2], ['Health', 'open-health', 1], ['System', 'open-system', 3],
];

for (const [w, h, theme] of [[1280, 800, 'light'], [1280, 800, 'dark'], [375, 740, 'light']] as const) {
  test(`${w}px ${theme}: every (i) on every Settings tab opens on top, inside the window, in theme colours, and closes`, async ({ browser }) => {
    const { page, errors, writes } = await open(browser, w, h, theme);
    const seen: string[] = [];
    for (const [name, tabTest, atLeast] of TABS) {
      await gotoTab(page, tabTest);
      // Teams opens on Team keys, which has no (i): its (i)s are on the sections behind the other pills.
      if (name === 'Teams') await page.locator('[data-test=teams-tab-agents]').click();
      if (name === 'Skills') {
        await page.locator('[data-test=skill-new]').click();
        await expect(page.locator('[data-test=tip-skills-body]')).toBeVisible();
      } else if (atLeast) {
        await expect.poll(() => page.locator('.infotip-btn:visible').count(), name).toBeGreaterThanOrEqual(atLeast);
      }
      // Guardrails opens on Check (one (i)); Limits and Network (the certificate checks live there now) carry the rest.
      const ids = await page.locator('.infotip-btn:visible').evaluateAll((bs) => bs.map((b) => b.getAttribute('data-test')!));
      // General opens on Updates; Backups (and Running, which has none) are the other sub-tabs.
      const subOf = new Map<string, string>(ids.map((id) => [id, name === 'General' ? 'updates' : 'check']));
      const subs: Record<string, { prefix: string; list: readonly (readonly [string, number])[] }> = {
        Guardrails: { prefix: 'guardrails-tab-', list: [['limits', 4], ['network', 2]] },
        General: { prefix: 'general-tab-', list: [['running', 0], ['backups', 1]] },
      };
      const subTabs = subs[name];
      if (subTabs) {
        for (const [sub, atLeastSub] of subTabs.list) {
          await page.locator(`[data-test=${subTabs.prefix}${sub}]`).click();
          await expect.poll(() => page.locator('.infotip-btn:visible').count(), `${name} ${sub}`).toBeGreaterThanOrEqual(atLeastSub);
          for (const id of await page.locator('.infotip-btn:visible').evaluateAll((bs) => bs.map((b) => b.getAttribute('data-test')!))) {
            ids.push(id);
            subOf.set(id, sub);
          }
        }
      }
      for (const id of ids) {
        // Each (i) of Guardrails and General sits on its own sub-tab.
        if (subTabs) await page.locator(`[data-test=${subTabs.prefix}${subOf.get(id)}]`).click();
        const btn = page.locator(`[data-test=${id}]`);
        await expect(btn).toHaveAttribute('aria-label', /^About \S/);
        await btn.scrollIntoViewIfNeeded();
        await btn.click();
        const pop = page.locator(`[data-test=${id}-text]`);
        await expect(pop).toBeVisible();
        await expect(pop).toContainText('For example');
        const m = await measurePop(page, `[data-test=${id}-text]`);
        expect(m.left, `${id} left edge in the window`).toBeGreaterThanOrEqual(0);
        expect(m.right, `${id} right edge in the window`).toBeLessThanOrEqual(m.inner + 0.5);
        expect(m.onTop, `${id} popover on top (not clipped or covered)`).toBe(true);
        expect(m.bg, `${id} background is --surface`).toBe(m.wantBg);
        expect(m.ink, `${id} text is --ink`).toBe(m.wantInk);
        if (shots && seen.length % 7 === 0) await page.screenshot({ path: path.join(shots, `tip-${w}-${theme}-${id}.png`) });
        await page.keyboard.press('Escape');
        await expect(pop).toHaveCount(0);
        await expect(page.locator('[data-test=settings]')).toBeVisible();
        await btn.click();
        await expect(pop).toBeVisible();
        await page.mouse.click(2, h - 2);
        await expect(pop).toHaveCount(0);
        seen.push(id);
      }
    }
    // Every listed (i) was opened somewhere.
    for (const id of ['tip-general-updates-auto', 'tip-general-keep-daily', 'tip-agents-duplicate', 'tip-guardrails-heavy-work', 'tip-guardrails-check',
      'tip-skills-roles', 'tip-network-hosts', 'tip-scripts-run-limit', 'tip-link-signing', 'tip-health-run',
      'tip-system-sandbox-sdk', 'tip-system-request-contract', 'tip-system-schema']) {
      expect(seen, id).toContain(id);
    }
    expect(writes, 'no (i) click saved anything').toEqual([]);
    expect(errors).toEqual([]);
  });
}

test('1280px: the (i) sits on the label title line in Guardrails and the Skills form; a checkbox-label (i) never ticks', async ({ browser }) => {
  const { page, writes } = await open(browser, 1280, 800, 'light');
  await gotoTab(page, 'open-global-policy');
  await page.locator('[data-test=guardrails-tab-check]').waitFor();
  if (shots) await page.locator('[data-test=global-guardrail]').screenshot({ path: path.join(shots, 'guardrails-guardrail-check.png') });
  await page.locator('[data-test=guardrails-tab-limits]').click();
  await expect.poll(() => page.locator('.plabel .infotip-btn').count()).toBe(4);
  const rows = await page.locator('.plabel').evaluateAll((ls) => ls.filter((l) => l.querySelector('.infotip-btn')).map((l) => {
    const t = l.querySelector('.ptitle')!.getBoundingClientRect();
    const b = l.querySelector('.infotip-btn')!.getBoundingClientRect();
    const hint = l.querySelector('.hint')?.getBoundingClientRect() ?? null;
    return { text: l.textContent!.trim().slice(0, 30), titleH: t.height, dy: Math.abs((b.top + b.height / 2) - (t.top + t.height / 2)), bRight: b.right, labelRight: l.getBoundingClientRect().right, aboveHint: hint ? b.bottom <= hint.top + 1 : true };
  }));
  if (shots) await page.screenshot({ path: path.join(shots, 'guardrails-labels.png') });
  for (const r of rows) {
    expect(r.titleH, `${r.text}: title on one line`).toBeLessThanOrEqual(24);
    expect(r.dy, `${r.text}: (i) centred on the title line`).toBeLessThanOrEqual(3);
    expect(r.aboveHint, `${r.text}: (i) above the hint`).toBe(true);
    expect(r.bRight, `${r.text}: inside the label column`).toBeLessThanOrEqual(r.labelRight + 0.5);
  }

  await gotoTab(page, 'open-skills');
  await page.locator('[data-test=skill-new]').click();
  for (const id of ['tip-skills-name', 'tip-skills-description', 'tip-skills-body', 'tip-skills-roles']) {
    const m = await page.locator(`[data-test=${id}]`).evaluate((b) => {
      const line = (b.closest('.ltitle') ?? b.parentElement)!;
      const range = document.createRange();
      range.selectNodeContents(line);
      const first = [...range.getClientRects()][0]!;
      const r = b.getBoundingClientRect();
      const input = b.closest('label')?.querySelector('input, textarea')?.getBoundingClientRect() ?? null;
      return { dy: Math.abs((r.top + r.height / 2) - (first.top + first.height / 2)), aboveInput: input ? r.bottom <= input.top + 1 : true };
    });
    expect(m.dy, `${id} on its label's text line`).toBeLessThanOrEqual(4);
    expect(m.aboveInput, `${id} above its field, not on its own line under it`).toBe(true);
  }
  if (shots) await page.locator('[data-test=skills-pane]').screenshot({ path: path.join(shots, 'skills-form.png') });

  for (const [tab, tip, box] of [['open-scripts-settings', 'tip-scripts-tell-other-teams', 'scripts-tell-other-teams'], ['open-general', 'tip-general-updates-auto', 'updates-auto']] as const) {
    await gotoTab(page, tab);
    const input = page.locator(`[data-test=${box}]`);
    await expect(input).toBeChecked();
    await page.locator(`[data-test=${tip}]`).click();
    await expect(page.locator(`[data-test=${tip}-text]`)).toBeVisible();
    await expect(input, `${box} still ticked after the (i) click`).toBeChecked();
    await page.locator(`[data-test=${tip}]`).click();
    await expect(input).toBeChecked();
  }
  expect(writes).toEqual([]);
});
