// A new model list that comes while a model picker is open: the open list stays as it is, so Enter, Tab and Escape keep
// the chosen model and an arrow key picks the line it moved to; the new list is there when the picker opens again. Only a
// real browser shows this (the highlighted line of a native select). The built renderer over the fake core, headless:
// the script's Concierge and the role dialog (AgentModelPicker).
import { existsSync } from 'node:fs';
import path from 'node:path';
import { expect, test, type Browser, type Page } from './phone/fixtures';
import { createFakeCore } from './phone/fake-core';
import { ORIGIN, buildRenderer, builtDir } from './phone/server';

test.use({ channel: 'chrome', headless: true, actionTimeout: 8_000 });
test.beforeAll(async () => { test.setTimeout(600_000); await buildRenderer(); });

const STALE_MS = 5 * 60_000 + 1000;
const OLD = ['old-1', 'old-2'];
const NEW = ['new-1', 'old-1', 'old-2'];

/** The app's window with agents.models answering `state.models`, or failing, or waiting for `state.hold`. */
async function open(browser: Browser, o: { model?: string; fails?: boolean } = {}) {
  const chosen = o.model ?? 'old-2';
  const state = { models: OLD, fails: !!o.fails, hold: null as Promise<void> | null, asked: 0, sent: [] as string[], now: Date.parse('2027-01-01T10:00:00Z') };
  const script = { id: 9, key: 'refund-report', name: 'Refund report', description: '', saved: true, savedCommit: 'abc1234', updatedAt: '2026-11-28T09:00:00Z', teams: [], running: false, lastRun: null };
  const mine: Record<string, (p: any) => unknown> = {
    'agents.detect': () => [{ cliId: 'claude', found: true, launcherPath: '/a', executablePath: '/a', path: '/a', version: '2.0.0', installKind: 'other', readOnlyFolders: [], configFolders: [], problems: [], installHelp: '', signIn: { status: 'signed-in', detail: null } }],
    'agentProfiles.list': () => [{ id: 0, name: 'claude', baseCli: 'claude', custom: false, defaultModel: '', argsBefore: [], argsAfter: [], removedArgs: [] }],
    'roles.list': () => [{ name: 'Developer', job: 'Writes the code.', agent: 'claude', model: chosen }],
    'teams.defaults': () => ({ manager: { name: 'Manager', cli: 'claude' }, members: [], memberNames: ['Ana'], countries: [{ code: 'en-US', label: 'United States' }], country: 'en-US', usedCount: 0, hireList: [] }),
    'scripts.list': () => [script], 'scripts.proposals': () => [], 'scripts.breakpoints': () => [], 'scripts.debugState': () => ({ runId: null, paused: null }),
    'scripts.get': () => ({ ...script, unsaved: false, use: null, manifest: { name: 'Refund report', description: '', main: 'main.js', settings: [] }, files: [{ path: 'main.js', size: 10, folder: false }] }),
    'scripts.read': (p) => ({ path: p.path, text: 'let a = 1;\n', hash: 'h1' }), 'scripts.runs': () => [],
    'scripts.codeAgent': (p) => { state.sent.push(p.model); return { ok: true }; },
    'scripts.codeChat': () => ({ scriptId: 9, agent: 'claude', model: chosen, messages: [], turn: null }),
  };
  const core = createFakeCore();
  core.setAsks(false); core.setNeedsYou(false);
  const ctx = await browser.newContext({ viewport: { width: 1280, height: 800 }, reducedMotion: 'reduce' });
  await ctx.exposeBinding('__call', async (_s, method: string, params: any) => {
    if (method === 'agents.models') {
      state.asked++;
      if (state.hold) await state.hold;
      return JSON.stringify(state.fails ? { id: 1, error: { code: 'offline', message: 'the list could not be read' } } : { id: 1, result: { models: state.models, source: 'builtin' } });
    }
    if (method in mine) return JSON.stringify({ id: 1, result: mine[method]!(params) });
    return core.answer(JSON.stringify({ id: 1, method, params }));
  });
  await ctx.addInitScript(() => {
    const call = async (method: string, params?: unknown) => {
      const out = JSON.parse(await (window as any).__call(method, params ?? null));
      if (out.error) throw Object.assign(new Error(out.error.message), { code: out.error.code });
      return out.result;
    };
    (window as any).yawble = { platform: 'win32', getInfo: () => call('core.getInfo'), getAvailableBackends: async () => [], call, onEvent: () => () => {}, openTerminal: async () => {}, pickFolder: async () => null, setTheme: () => {} };
  });
  await ctx.route(`${ORIGIN}/**`, async (route) => {
    const rel = decodeURIComponent(new URL(route.request().url()).pathname).replace(/^\/+/, '');
    const file = path.resolve(builtDir, rel || 'index.html');
    if (!file.startsWith(builtDir) || !existsSync(file)) return route.fulfill({ status: 404, body: 'not found' });
    return route.fulfill({ path: file });
  });
  const page = await ctx.newPage();
  await page.clock.setFixedTime(state.now); // Date only: timers run as usual
  await page.goto(`${ORIGIN}/index.html`);
  await expect(page.locator('[data-test=sidebar]')).toBeAttached({ timeout: 30_000 });
  return { page, state };
}
type State = Awaited<ReturnType<typeof open>>['state'];

const PICKERS = [
  { name: 'script Concierge', sel: 'script-code-model', customText: false, go: async (p: Page) => {
    await p.locator('[data-test=sidebar] [data-test=nav-scripts]').first().click();
    await p.locator('[data-test=script-refund-report]').click();
  } },
  { name: 'role dialog', sel: 'role-model', customText: true, go: async (p: Page) => {
    await p.getByTestId('settings-gear').click();
    await p.locator('[data-test=open-teams]').click();
    await p.locator('[data-test=teams-tab-roles]').click();
    await p.locator('[data-test=role-edit-Developer]').click();
  } },
];

for (const k of PICKERS) {
  const select = (page: Page) => page.locator(`[data-test=${k.sel}]`);
  const look = (page: Page) => select(page).evaluate((el: HTMLSelectElement) => ({
    open: el.matches(':open'), focus: document.activeElement === el, value: el.value, list: [...el.options].map((o) => o.value).filter((v) => v && !v.startsWith('__')),
  }));
  const press = async (page: Page, key: string) => {
    await page.keyboard.press(key);
    await expect.poll(async () => (await look(page)).open).toBe(false);
  };
  /** Opens the picker with its list out of date, lets `meanwhile` happen, and then the new list come into the open picker. */
  async function openAndGetNewList(page: Page, state: State, meanwhile?: () => Promise<void>) {
    state.now += STALE_MS;
    await page.clock.setFixedTime(state.now);
    state.models = NEW;
    state.fails = false;
    let release!: () => void;
    state.hold = new Promise((r) => { release = r; });
    const asked = state.asked;
    await select(page).click();
    await expect.poll(() => state.asked).toBe(asked + 1);
    await meanwhile?.();
    const before = await look(page);
    expect(before.open).toBe(true);
    release();
    state.hold = null;
    await page.waitForTimeout(300); // the list has come: nothing may show it
    expect(await look(page)).toEqual(before);
  }

  for (const key of ['Enter', 'Tab']) {
    test(`${k.name}: ${key} keeps the chosen model when a new list came while the picker was open`, async ({ browser }) => {
      const { page, state } = await open(browser);
      await k.go(page);
      await expect.poll(async () => (await look(page)).list).toEqual(OLD);
      await openAndGetNewList(page, state);
      await press(page, key);
      await page.waitForTimeout(200);
      expect((await look(page)).value).toBe('old-2');
      expect(state.sent.filter((m) => m !== 'old-2')).toEqual([]);
      await select(page).click();
      expect(await look(page)).toMatchObject({ open: true, value: 'old-2', list: NEW });
    });
  }

  test(`${k.name}: after Escape the picker, still focused, opens with the new list, by mouse and by key`, async ({ browser }) => {
    for (const how of ['mouse', 'key']) {
      const { page, state } = await open(browser);
      await k.go(page);
      await expect.poll(async () => (await look(page)).list).toEqual(OLD);
      await openAndGetNewList(page, state);
      await press(page, 'Escape');
      expect(await look(page)).toMatchObject({ focus: true, value: 'old-2' });
      if (how === 'mouse') await select(page).click(); else await page.keyboard.press('Alt+ArrowDown');
      await expect.poll(() => look(page), how).toEqual({ open: true, focus: true, value: 'old-2', list: NEW });
      await press(page, 'Enter');
      expect((await look(page)).value).toBe('old-2');
    }
  });

  test(`${k.name}: Enter picks the line an arrow key moved to before the new list came`, async ({ browser }) => {
    const { page, state } = await open(browser);
    await k.go(page);
    await expect.poll(async () => (await look(page)).list).toEqual(OLD);
    await openAndGetNewList(page, state, () => page.keyboard.press('ArrowUp'));
    await press(page, 'Enter');
    await expect.poll(async () => (await look(page)).value).toBe('old-1');
    if (k.name === 'script Concierge') await expect.poll(() => state.sent).toEqual(['old-1']);
  });

  test(`${k.name}: the first list waits too, and a custom name stays through Enter and Tab`, async ({ browser }) => {
    for (const key of ['Enter', 'Tab']) {
      const { page, state } = await open(browser, { model: 'my-own', fails: true });
      await k.go(page);
      await expect.poll(() => state.asked).toBeGreaterThan(0);
      const custom = async () => (k.customText ? page.locator(`[data-test=${k.sel}-text]`).inputValue() : (await look(page)).value);
      await expect.poll(custom).toBe('my-own');
      await openAndGetNewList(page, state);
      await press(page, key);
      await page.waitForTimeout(200);
      expect(await custom(), key).toBe('my-own');
      await select(page).click();
      const now = await look(page);
      expect(now.open).toBe(true);
      expect(now.list.filter((m) => m !== 'my-own'), key).toEqual(NEW);
      expect(await custom(), key).toBe('my-own');
    }
  });

  test(`${k.name}: a list that comes while the picker is closed shows at once, focused or not`, async ({ browser }) => {
    for (const focused of [true, false]) {
      const { page, state } = await open(browser);
      await k.go(page);
      await expect.poll(async () => (await look(page)).list).toEqual(OLD);
      state.now += STALE_MS;
      await page.clock.setFixedTime(state.now);
      state.models = NEW;
      let release!: () => void;
      state.hold = new Promise((r) => { release = r; });
      const asked = state.asked;
      await select(page).focus();
      await expect.poll(() => state.asked).toBe(asked + 1);
      if (!focused) await select(page).blur();
      release();
      await expect.poll(() => look(page)).toEqual({ open: false, focus: focused, value: 'old-2', list: NEW });
    }
  });
}
