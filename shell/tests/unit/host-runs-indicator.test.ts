// @vitest-environment happy-dom
// The title bar's host-runs mark (HostRunsIndicator.vue): shown only while a team runs or queues a program on this
// computer, moving while one runs and still while all wait (still under reduced motion, yet reading as running), its
// badge the running count and its title in words. Its list names every team's runs, running first then queued, and a row
// (click or Enter) opens the run's live view, App.vue's HostRunDialog. Arrows move between rows, Escape and a click
// outside close it, and on a phone it is a bottom sheet with 44 px rows. Fakes only.
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import HostRunsIndicator from '../../src/renderer/src/components/HostRunsIndicator.vue';
import { closeHostRun, hostRunsNow, openRunId } from '../../src/renderer/src/hostRuns';
import type { HostTask } from '../../src/shared/hostTasks';
import type { YawbleApi } from '../../src/shared/ipc';
import { screensLoaded } from './screens-loaded';

const Now = Date.parse('2026-12-06T12:00:00Z');
const ago = (min: number) => new Date(Now - min * 60_000).toISOString();

function run(p: Partial<HostTask> & Pick<HostTask, 'runId' | 'task'>): HostTask {
  return { team: 'Yawble Ops', teamId: 1, startedAt: ago(6), script: null, state: 'running', values: null, requestedBy: null, waitsFor: null,
    member: null, deliverable: null, ...p };
}
const Ops59 = run({ runId: 59, task: 'test-ref', values: { commit: '1a2b3c4d5e6f7a8b9c0d1e2f3a4b5c6d7e8f9a0b' }, member: 'Manager' });
const Eng61 = run({ runId: 61, task: 'build', team: 'Yawble Engineering Team', teamId: 2, startedAt: ago(65), requestedBy: '_concierge/42' });
const Ops60 = run({ runId: 60, task: 'build', state: 'queued', waitsFor: 59, startedAt: ago(1), requestedBy: 'Yawble Ops/Developer' });
const Eng62 = run({ runId: 62, task: 'publish', state: 'queued', team: 'Yawble Engineering Team', teamId: 2, startedAt: ago(1), values: { config: 'Release' } });

/** matchMedia: a window `width` px wide, and whether the person asked for less motion. */
function screen(width = 1280, reduce = false) {
  vi.stubGlobal('matchMedia', (q: string) => {
    const max = /\(max-width:\s*([\d.]+)px\)/.exec(q);
    const matches = max ? width <= Number(max[1]) : q.includes('prefers-reduced-motion') ? reduce : false;
    return { matches, media: q, addEventListener: () => {}, removeEventListener: () => {} };
  });
}

const wrappers: VueWrapper[] = [];
function show(): VueWrapper {
  const w = mount(HostRunsIndicator, { attachTo: document.body });
  wrappers.push(w);
  return w;
}
const q = (sel: string) => document.body.querySelector<HTMLElement>(sel);
const rows = () => [...document.body.querySelectorAll<HTMLElement>('[data-test="host-runs-row"]')];

describe('the host-runs mark in the title bar', () => {
  beforeEach(() => { vi.useFakeTimers({ toFake: ['Date'] }); vi.setSystemTime(Now); screen(); hostRunsNow.value = []; closeHostRun(); });
  afterEach(() => {
    while (wrappers.length) wrappers.pop()!.unmount();
    document.body.innerHTML = '';
    hostRunsNow.value = [];
    closeHostRun();
    vi.useRealTimers();
    vi.unstubAllGlobals();
  });

  it('is not there at all with no runs (no gap left)', () => {
    const w = show();
    expect(w.find('[data-test="host-runs-indicator"]').exists()).toBe(false);
    expect(w.html()).toBe('<!--v-if-->');
  });

  it('with runs going: moving, counted, and said in words', async () => {
    hostRunsNow.value = [Ops59, Eng61, Ops60, Eng62];
    const w = show();
    await flushPromises();
    const btn = w.get('[data-test="host-runs-button"]');
    expect(btn.attributes('title')).toBe('Host runs: 2 going, 2 queued');
    expect(btn.attributes('aria-label')).toBe('Host runs: 2 going, 2 queued');
    expect(btn.attributes('aria-haspopup')).toBe('menu');
    expect(btn.attributes('aria-expanded')).toBe('false');
    expect(w.get('[data-test="host-runs-count"]').text()).toBe('2');
    const mark = w.get('[data-test="host-runs-mark"]');
    expect(mark.attributes('data-motion')).toBe('moving');
    expect(mark.classes()).toContain('going');
    expect(mark.find('.hri-spin').exists()).toBe(true);
    expect(mark.find('[data-test="host-runs-play"]').attributes('fill')).toBe('currentColor');

    hostRunsNow.value = [Ops59];
    await flushPromises();
    expect(btn.attributes('title')).toBe('Host runs: 1 going');
    expect(w.get('[data-test="host-runs-count"]').text()).toBe('1');
  });

  it('only queued: still, no moving part, said without the zero', async () => {
    hostRunsNow.value = [Ops60, Eng62];
    const w = show();
    await flushPromises();
    expect(w.get('[data-test="host-runs-button"]').attributes('title')).toBe('Host runs: 2 queued');
    const mark = w.get('[data-test="host-runs-mark"]');
    expect(mark.attributes('data-motion')).toBe('still');
    expect(mark.classes()).toContain('still');
    expect(mark.find('.hri-spin').exists()).toBe(false);
    expect(mark.find('[data-test="host-runs-pause"]').exists()).toBe(true);
    expect(mark.find('[data-test="host-runs-play"]').exists()).toBe(false);
    expect(w.get('[data-test="host-runs-count"]').classes()).toContain('quiet');
  });

  it('reduced motion: nothing turns, yet the mark still reads as running', async () => {
    screen(1280, true);
    hostRunsNow.value = [Ops59];
    const w = show();
    await flushPromises();
    const mark = w.get('[data-test="host-runs-mark"]');
    expect(mark.attributes('data-motion')).toBe('still');
    expect(mark.classes()).toContain('reduced');
    expect(mark.classes()).toContain('going');
    expect(mark.find('[data-test="host-runs-play"]').attributes('fill')).toBe('currentColor');
    expect(mark.find('.hri-spin').exists()).toBe(true); // a whole, still ring
    const css = readFileSync(resolve(__dirname, '../../src/renderer/src/components/HostRunsIndicator.vue'), 'utf8');
    expect(css).toMatch(/\.hri-mark\.reduced \.hri-spin \{ animation: none;/);
    expect(css).toMatch(/@media \(prefers-reduced-motion: reduce\) \{ \.hri-spin \{ animation: none;/);
  });

  it('lists every team, running first then queued in the overview\'s order, with task, values, state, time and who asked', async () => {
    hostRunsNow.value = [Ops60, Ops59, Eng62, Eng61];
    const w = show();
    await w.get('[data-test="host-runs-button"]').trigger('click');
    await flushPromises();
    const list = q('[data-test="host-runs-list"]')!;
    expect(list.getAttribute('role')).toBe('menu');
    expect(rows().map((r) => r.getAttribute('data-run'))).toEqual(['59', '61', '60', '62']);
    expect(rows().every((r) => r.getAttribute('role') === 'menuitem')).toBe(true);
    const text = (r: HTMLElement, t: string) => r.querySelector(`[data-test="host-runs-${t}"]`)!.textContent;
    const [a, b, c, d] = rows();
    expect(text(a, 'team')).toBe('Yawble Ops');
    expect(text(a, 'task')).toBe('Run #59 · test-ref · commit 1a2b3c4');
    expect(text(a, 'when')).toBe('running · 6m');
    expect(text(a, 'who')).toBe('asked by Manager');
    expect(text(b, 'team')).toBe('Yawble Engineering Team');
    expect(text(b, 'when')).toBe('running · 1h 5m');
    expect(text(b, 'who')).toBe('asked by Concierge');
    expect(text(c, 'when')).toBe('queued · waits for #59');
    expect(text(c, 'who')).toBe('asked by Yawble Ops/Developer');
    expect(text(d, 'task')).toBe('Run #62 · publish · config Release');
    expect(text(d, 'when')).toBe('queued · queued');
    expect(text(d, 'who')).toBe('asked by you');
    expect(a.getAttribute('title')).toContain('Click to see its log live.');
  });

  it('a click on a row opens that run and closes the list; Enter on a row does the same', async () => {
    hostRunsNow.value = [Ops59, Eng61];
    const w = show();
    await w.get('[data-test="host-runs-button"]').trigger('click');
    await flushPromises();
    rows()[1].click();
    await flushPromises();
    expect(openRunId.value).toBe(61);
    expect(q('[data-test="host-runs-list"]')).toBeNull();

    closeHostRun();
    await w.get('[data-test="host-runs-button"]').trigger('click');
    await flushPromises();
    const first = rows()[0];
    expect(document.activeElement).toBe(first); // the list opens on its first row
    // A button's Enter is its click (the browser's default action), so the row's click is what Enter runs.
    first.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
    first.click();
    await flushPromises();
    expect(openRunId.value).toBe(59);
    expect(q('[data-test="host-runs-list"]')).toBeNull();
    expect(first.tagName).toBe('BUTTON');
    expect(first.getAttribute('type')).toBe('button');
  });

  it('follows hostRunsNow live: a run that ends drops off, and the last one takes the mark and its open list with it', async () => {
    hostRunsNow.value = [Ops59, Ops60];
    const w = show();
    await w.get('[data-test="host-runs-button"]').trigger('click');
    await flushPromises();
    expect(rows()).toHaveLength(2);
    hostRunsNow.value = [{ ...Ops60, state: 'running', waitsFor: null, startedAt: ago(0.5) }];
    await flushPromises();
    expect(rows().map((r) => r.getAttribute('data-run'))).toEqual(['60']);
    expect(w.get('[data-test="host-runs-button"]').attributes('title')).toBe('Host runs: 1 going');
    hostRunsNow.value = [];
    await flushPromises();
    expect(w.find('[data-test="host-runs-indicator"]').exists()).toBe(false);
    expect(q('[data-test="host-runs-list"]')).toBeNull();
    hostRunsNow.value = [Ops59];
    await flushPromises();
    expect(w.find('[data-test="host-runs-indicator"]').exists()).toBe(true);
    expect(q('[data-test="host-runs-list"]')).toBeNull(); // comes back closed
  });

  it('arrows move between rows (wrapping), Escape closes and gives focus back to the button, a click outside closes', async () => {
    hostRunsNow.value = [Ops59, Eng61, Ops60];
    const w = show();
    const btn = w.get('[data-test="host-runs-button"]');
    await btn.trigger('click');
    await flushPromises();
    const key = (k: string) => document.activeElement!.dispatchEvent(new KeyboardEvent('keydown', { key: k, bubbles: true, cancelable: true }));
    const at = () => rows().indexOf(document.activeElement as HTMLElement);
    expect(at()).toBe(0);
    key('ArrowDown'); expect(at()).toBe(1);
    key('ArrowDown'); expect(at()).toBe(2);
    key('ArrowDown'); expect(at()).toBe(0);
    key('ArrowUp'); expect(at()).toBe(2);
    key('ArrowUp'); expect(at()).toBe(1);
    expect(btn.attributes('aria-expanded')).toBe('true');

    key('Escape');
    await flushPromises();
    expect(q('[data-test="host-runs-list"]')).toBeNull();
    expect(document.activeElement).toBe(btn.element);
    expect(btn.attributes('aria-expanded')).toBe('false');

    await btn.trigger('click');
    await flushPromises();
    expect(q('[data-test="host-runs-list"]')).not.toBeNull();
    rows()[0].dispatchEvent(new Event('pointerdown', { bubbles: true })); // inside: stays open
    await flushPromises();
    expect(q('[data-test="host-runs-list"]')).not.toBeNull();
    document.body.dispatchEvent(new Event('pointerdown', { bubbles: true }));
    await flushPromises();
    expect(q('[data-test="host-runs-list"]')).toBeNull();
    expect(openRunId.value).toBeNull();
  });

  it('desktop: the list hangs under the mark; a phone: a bottom sheet with 44 px rows and safe-area padding', async () => {
    hostRunsNow.value = [Ops59, Ops60];
    const w = show();
    await w.get('[data-test="host-runs-button"]').trigger('click');
    await flushPromises();
    let list = q('[data-test="host-runs-list"]')!;
    expect(list.classList.contains('sheet')).toBe(false);
    expect(list.style.top).toMatch(/px$/);
    w.unmount(); wrappers.length = 0;

    screen(375);
    const p = show();
    expect(p.get('[data-test="host-runs-indicator"]').classes()).toContain('phone');
    await p.get('[data-test="host-runs-button"]').trigger('click');
    await flushPromises();
    list = q('[data-test="host-runs-list"]')!;
    expect(list.classList.contains('sheet')).toBe(true);
    expect(list.getAttribute('style') ?? '').toBe(''); // no desktop placement on the sheet
    const src = readFileSync(resolve(__dirname, '../../src/renderer/src/components/HostRunsIndicator.vue'), 'utf8');
    const rule = (sel: string) => new RegExp(`${sel.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')} \\{([^}]*)\\}`).exec(src)?.[1] ?? '';
    expect(rule('.hri-list.sheet')).toMatch(/bottom: 0;/);
    expect(rule('.hri-list.sheet')).toMatch(/left: 0;/);
    expect(rule('.hri-list.sheet')).toMatch(/top: auto;/);
    expect(rule('.hri-list.sheet')).toMatch(/env\(safe-area-inset-bottom\)/);
    expect(rule('.hri-list.sheet .hri-row')).toMatch(/min-height: 44px;/);
    expect(rule('.phone .hri-btn')).toMatch(/min-height: 44px;/);
    const media = /@media \(max-width: 759\.98px\) \{([\s\S]*?)\n\}/.exec(src)?.[1] ?? '';
    expect(media).toMatch(/\.hri-row \{ min-height: 44px;/);
    expect(media).toMatch(/safe-area-inset-bottom/);
  });
});

describe('in App.vue: after the bell, before the gear, and a row opens App\'s HostRunDialog', { timeout: 30_000 }, () => {
  let tasks: unknown[] = [];
  function api(): YawbleApi {
    return {
      platform: 'win32',
      getInfo: async () => { throw new Error('no'); },
      getAvailableBackends: async () => [],
      call: async (method: string) => {
        switch (method) {
          case 'app.overview': return { slots: { running: 1, limit: 8, queued: 0 }, teams: [], hostTasks: tasks } as any;
          case 'link.status': return { state: 'off', viewers: [] } as any;
          case 'tasks.run': throw new Error('the core did not answer');
          default: return [] as any;
        }
      },
      onEvent: () => () => {},
      openTerminal: async () => {},
    } as unknown as YawbleApi;
  }
  beforeEach(async () => { vi.resetModules(); localStorage.clear(); sessionStorage.clear(); screen(); await screensLoaded(); });
  afterEach(() => { document.body.innerHTML = ''; delete (window as any).yawble; vi.unstubAllGlobals(); });

  for (const width of [1280, 375]) {
    it(`${width} px: placed right after the bell's spot and before the gear; a row click opens the run's live view`, async () => {
      screen(width);
      tasks = [{ task: 'test-ref', team: 'Yawble Ops', teamId: 1, runId: 59, startedAt: new Date(Date.now() - 360_000).toISOString(), state: 'running' }];
      (window as any).yawble = { setTheme: vi.fn() };
      const App = (await import('../../src/renderer/src/App.vue')).default;
      const w = mount(App, { props: { api: api(), pollMs: 60_000 }, attachTo: document.body });
      await flushPromises();
      const ind = w.get('[data-test="host-runs-indicator"]');
      expect(ind.element.parentElement?.tagName).toBe('HEADER');
      expect(ind.element.nextElementSibling?.getAttribute('data-test')).toBe('settings-gear');
      expect(ind.element.previousElementSibling?.getAttribute('data-test')).toBe('theme-toggle'); // no alerts: the bell is not there
      expect(w.find('[data-test="host-run-view"]').exists()).toBe(false);
      await w.get('[data-test="host-runs-button"]').trigger('click');
      await flushPromises();
      (document.body.querySelector('[data-test="host-runs-row"]') as HTMLElement).click();
      await flushPromises();
      expect(document.body.querySelector('[data-test="host-runs-list"]')).toBeNull();
      expect(document.body.querySelector('[data-test="host-run-view"]')).not.toBeNull();
      w.unmount();
    });
  }
});

// A request folded into another run (coveredBy): listed after the queue, said "covered by run N" with the commit
// relation, never as queued or waiting; "Covered by run N" opens run N, the row itself the request. coveredBy null (or
// absent) leaves a row as it was.
describe('a covered request in the host-runs list', () => {
  const Older = '1111111aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa';
  const Newer = '2222222bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb';
  const Fold64 = run({ runId: 64, task: 'test-ref', state: 'queued', startedAt: ago(1), values: { commit: Older },
    coveredBy: { runId: 59, relation: 'ancestor', commit: Older, coveringCommit: Newer } });
  const Join65 = run({ runId: 65, task: 'test-ref', state: 'queued', startedAt: ago(1), values: { commit: Newer },
    coveredBy: { runId: 59, relation: 'same', commit: null, coveringCommit: null } });
  beforeEach(() => { vi.useFakeTimers({ toFake: ['Date'] }); vi.setSystemTime(Now); screen(); hostRunsNow.value = []; closeHostRun(); });
  afterEach(() => {
    while (wrappers.length) wrappers.pop()!.unmount();
    document.body.innerHTML = '';
    hostRunsNow.value = [];
    closeHostRun();
    vi.useRealTimers();
    vi.unstubAllGlobals();
  });
  async function openList() {
    show();
    await flushPromises();
    q('[data-test="host-runs-button"]')!.click();
    await flushPromises();
  }

  it('lists covered requests after the queued ones, with "covered by run N" and the relation (ancestor and same)', async () => {
    hostRunsNow.value = [Ops59, Fold64, Ops60, Join65];
    await openList();
    expect(rows().map((r) => r.dataset.run)).toEqual(['59', '60', '64', '65']);
    expect(rows().map((r) => r.dataset.state)).toEqual(['running', 'queued', 'covered', 'covered']);
    const when = (i: number) => rows()[i].querySelector('[data-test="host-runs-when"]')!.textContent;
    expect(when(2)).toBe('covered by #59');
    expect(when(3)).toBe('covered by #59');
    expect(when(2)).not.toMatch(/queued|waits/);
    const covers = [...document.body.querySelectorAll<HTMLElement>('[data-test="host-runs-cover"]')];
    expect(covers.map((c) => c.textContent!.replace(/\s+/g, ' ').trim())).toEqual([
      'Covered by #59: 1111111 is an ancestor of 2222222',
      'Covered by #59: same task and values',
    ]);
    expect(q('[data-test="host-runs-button"]')!.getAttribute('title')).toBe('Host runs: 1 going, 1 queued'); // joined requests are not runs
  });

  it('"Covered by #59" opens run 59 and closes the list; the row opens the request itself', async () => {
    hostRunsNow.value = [Ops59, Fold64];
    await openList();
    q('[data-test="host-runs-cover"]')!.click();
    await flushPromises();
    expect(openRunId.value).toBe(59);
    expect(q('[data-test="host-runs-list"]')).toBeNull();
    closeHostRun();
    q('[data-test="host-runs-button"]')!.click();
    await flushPromises();
    rows()[1].click();
    expect(openRunId.value).toBe(64);
  });

  it('arrows reach the cover link too', async () => {
    hostRunsNow.value = [Ops59, Fold64];
    await openList();
    expect(document.activeElement).toBe(rows()[0]);
    q('[data-test="host-runs-list"]')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'End', bubbles: true }));
    expect(document.activeElement?.getAttribute('data-test')).toBe('host-runs-cover');
  });

  it('only covered requests: the badge counts them, quietly, and the mark is still', async () => {
    hostRunsNow.value = [Fold64];
    show();
    await flushPromises();
    expect(q('[data-test="host-runs-count"]')!.textContent).toBe('1');
    expect(q('[data-test="host-runs-count"]')!.classList.contains('quiet')).toBe(true);
    expect(q('[data-test="host-runs-mark"]')!.dataset.motion).toBe('still');
    expect(q('[data-test="host-runs-button"]')!.getAttribute('title')).toBe('Host runs: 1 covered');
  });

  it('coveredBy null: a queued row is as before, with no cover link', async () => {
    hostRunsNow.value = [Ops59, { ...Ops60, coveredBy: null }];
    await openList();
    expect(rows()[1].dataset.state).toBe('queued');
    expect(rows()[1].querySelector('[data-test="host-runs-when"]')!.textContent).toBe('queued · waits for #59');
    expect(q('[data-test="host-runs-cover"]')).toBeNull();
    expect(q('[data-test="host-runs-button"]')!.getAttribute('title')).toBe('Host runs: 1 going, 1 queued');
  });
});
