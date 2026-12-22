// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { defineComponent, h } from 'vue';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import BackgroundOpStatus from '../../src/renderer/src/components/BackgroundOpStatus.vue';
import BackgroundOpsIndicator from '../../src/renderer/src/components/BackgroundOpsIndicator.vue';
import TeamsList from '../../src/renderer/src/components/TeamsList.vue';
import { exportsByTeam, runningLine } from '../../src/renderer/src/backgroundOps';
import { teamsViewMode } from '../../src/renderer/src/teamsViewMode';
import type { TeamSummary } from '../../src/shared/coreTypes';
import type { CoreEvent, YawbleApi } from '../../src/shared/ipc';
import type { BackgroundOp } from '../../src/shared/methods';
import { scopedCss } from './scoped-css';

// The Teams page's line of a team's export, with the export dialog closed: on the team's tile and under its Details row,
// from the same list the title bar's indicator reads.
const team = (id: string, name: string, archived = false) => ({ id, name, repoPath: null, members: 1, running: 0, queued: 0, paused: false, archived } as TeamSummary);
const TEAMS = [team('tm1', 'Alpha'), team('tm2', 'Beta')];
const op = (o: Partial<BackgroundOp> = {}): BackgroundOp => ({
  opId: 'op1', op: 'export', teamId: 'tm1', teamName: 'Alpha', state: 'running', step: 'documents', stepDetail: null, stepPercent: null, bytesWritten: 0,
  totalBytes: null, totalIsEstimate: true, percent: 40, startedAt: new Date(Date.now() - 65_000).toISOString(), endedAt: null, path: 'C:\\out\\a.yawble-team',
  sizeBytes: null, error: null, teamPaused: false, ...o,
});
const ended = (o: Partial<BackgroundOp>) => op({ endedAt: new Date().toISOString(), ...o });

const wrappers: VueWrapper[] = [];
beforeEach(() => { teamsViewMode.value = 'tiles'; });
afterEach(() => { while (wrappers.length) wrappers.pop()!.unmount(); document.body.innerHTML = ''; teamsViewMode.value = 'tiles'; });

function mountPage(ops: BackgroundOp[], opts: { remote?: boolean; archived?: TeamSummary[]; mode?: 'tiles' | 'details' } = {}) {
  const core = { ops };
  const calls: { method: string; params: any }[] = [];
  const shown: string[] = [];
  const listeners = new Set<(e: CoreEvent) => void>();
  const api = {
    call: async (method: string, params?: any) => {
      calls.push({ method, params });
      if (method === 'teams.backgroundOps') return { ops: core.ops };
      if (method === 'teams.backgroundOp.dismiss') { core.ops = core.ops.filter((o) => o.opId !== params.opId); return { ok: true }; }
      if (method === 'teams.backgroundOp.cancel') return { cancelled: true };
      if (method === 'bus.deliverables') return [];
      return { ok: true };
    },
    onEvent: (l: (e: CoreEvent) => void) => { listeners.add(l); return () => listeners.delete(l); },
    showInFolder: async (p: string) => { shown.push(p); },
    remote: !!opts.remote,
  } as unknown as YawbleApi;
  // As in the window: the title bar's indicator and the Teams page over one api.
  const Page = defineComponent(() => () => h('div', [
    h(BackgroundOpsIndicator, { api }),
    h(TeamsList, { teams: TEAMS, archived: opts.archived ?? [], api, pollMs: 60_000, refresh: async () => {} }),
  ]));
  const w = mount(Page, { attachTo: document.body });
  wrappers.push(w);
  const publish = async (next: BackgroundOp[]) => { core.ops = next; for (const l of [...listeners]) l({ event: 'teams.backgroundOps', data: null }); await flushPromises(); };
  const line = (id: string) => w.find(`[data-team-export=${id}]`);
  const show = async () => { await flushPromises(); teamsViewMode.value = opts.mode ?? 'tiles'; await flushPromises(); };
  return { w, calls, shown, publish, line, show, of: (m: string) => calls.filter((c) => c.method === m) };
}

describe('the words', () => {
  it('has the step and one percent: git\'s own when known, else the whole export\'s', () => {
    expect(runningLine(op())).toBe('Exporting: Documents, about 40%');
    expect(runningLine(op({ percent: null }))).toBe('Exporting: Documents');
    expect(runningLine(op({ step: 'repository', stepDetail: 'web', stepPercent: 43 }))).toBe('Exporting: Repository web bundle: 43%');
    expect(runningLine(op({ step: 'secrets', percent: null }))).toBe('Exporting: Sealing secrets');
    expect(runningLine(op({ state: 'cancelling' }))).toBe('Cancelling the export…');
  });

  it('each team shows its running export, else the newest that ended; imports are left out', () => {
    const old = ended({ opId: 'old', state: 'failed' });
    const last = ended({ opId: 'last', state: 'done' });
    expect(exportsByTeam([old, last]).tm1.opId).toBe('last');
    expect(exportsByTeam([op({ opId: 'now' }), last]).tm1.opId).toBe('now');
    expect(exportsByTeam([op({ op: 'import' }), op({ teamId: null })])).toEqual({});
  });
});

for (const mode of ['tiles', 'details'] as const) {
  describe(`the Teams page, ${mode}`, () => {
    it('shows the running export on its team only, with the step, the percent and the elapsed time, and follows the event', async () => {
      const { line, show, publish } = mountPage([op()], { mode });
      await show();
      expect(line('tm1').get('[data-test=bg-op-line]').text()).toMatch(/^Exporting: Documents, about 40%\u00a0· 1m 0\ds$/);
      expect(line('tm2').exists()).toBe(false);
      await publish([op(), op({ opId: 'op2', teamId: 'tm2', step: 'zipping', percent: null })]);
      expect(line('tm2').get('[data-test=bg-op-line]').text()).toContain('Exporting: Zipping');
    });

    it('Cancel cancels that export', async () => {
      const { line, show, of } = mountPage([op()], { mode });
      await show();
      await line('tm1').get('[data-test=bg-op-cancel]').trigger('click');
      await flushPromises();
      expect(of('teams.backgroundOp.cancel').map((c) => c.params)).toEqual([{ opId: 'op1' }]);
    });

    it('shows the result with Open folder until it is dismissed, on the page and in the title bar alike', async () => {
      const { w, line, show, shown } = mountPage([ended({ state: 'done', sizeBytes: 1024 })], { mode });
      await show();
      expect(line('tm1').get('[data-test=bg-op-done]').text()).toContain('Exported to C:\\out\\a.yawble-team (1 KB)');
      await line('tm1').get('[data-test=bg-op-open]').trigger('click');
      expect(shown).toEqual(['C:\\out\\a.yawble-team']);
      expect(w.find('[data-test=bg-ops-finished]').exists()).toBe(true);
      await line('tm1').get('[data-test=bg-op-dismiss]').trigger('click');
      await flushPromises();
      expect(line('tm1').exists()).toBe(false);
      expect(w.find('[data-test=bg-ops]').exists()).toBe(false);
    });

    it('shows the core\'s error in full', async () => {
      const error = 'git bundle for repository web stopped responding (no progress for 2 minutes); the export was stopped and nothing was kept. This is a fault in Yawble and trying again will probably stop the same way: please report it with the core log.';
      const { line, show } = mountPage([ended({ state: 'failed', error })], { mode });
      await show();
      expect(line('tm1').get('[data-test=bg-op-failed]').text()).toBe(error);
    });

    it('an archived team shows its export too', async () => {
      const { w, line, show } = mountPage([op({ teamId: 'tm9' })], { mode, archived: [team('tm9', 'Old', true)] });
      await show();
      await w.get('[data-test=show-archived]').trigger('click');
      expect(line('tm9').get('[data-test=bg-op-line]').text()).toContain('Exporting');
    });

    it('a remote view shows it with no Cancel, Open folder or Dismiss', async () => {
      const { line, show, publish } = mountPage([op()], { mode, remote: true });
      await show();
      expect(line('tm1').get('[data-test=bg-op-line]').text()).toContain('Exporting');
      expect(line('tm1').findAll('button')).toHaveLength(0);
      await publish([ended({ state: 'done' })]);
      expect(line('tm1').find('[data-test=bg-op-done]').exists()).toBe(true);
      expect(line('tm1').findAll('button')).toHaveLength(0);
    });
  });
}

describe('the layout of the export block', () => {
  const css = scopedCss('BackgroundOpStatus.vue');
  const page = scopedCss('TeamsList.vue');

  for (const mode of ['tiles', 'details'] as const) {
    it(`${mode}: everything in it starts at the left; Cancel is centred on the running line's height`, async () => {
      const { line, show, publish } = mountPage([op()], { mode });
      await show();
      const leftAligned = () => {
        const root = line('tm1').element;
        expect(css(root, 'flex-direction')).toBe('column');
        expect(css(root, 'align-items')).toBeUndefined(); // stretch: "center" here would centre each line of the block
        expect(css(root, 'flex-wrap')).toBeUndefined();
      };
      leftAligned();
      const cancel = line('tm1').get('[data-test=bg-op-cancel]').element;
      expect(css(cancel.parentElement!, 'display')).toBe('flex');
      expect(css(cancel.parentElement!, 'align-items')).toBe('center');
      expect(css(cancel, 'align-self')).toBe('center');
      expect(css(cancel, 'font-size')).toBe('12px'); // the variant's own rules still apply
      for (const o of [ended({ state: 'done' }), ended({ state: 'failed', error: 'no' })]) {
        await publish([o]);
        leftAligned();
        const acts = line('tm1').get('[data-test=bg-op-dismiss]').element.parentElement!;
        expect(css(acts, 'display')).toBe('flex');
        expect(css(acts, 'justify-content')).toBeUndefined();
      }
    });
  }

  it('a short tile: the deliverables give way first, then the error text; never the buttons', async () => {
    const { line, show } = mountPage([ended({ state: 'failed', error: 'long '.repeat(200) })]);
    await show();
    const block = line('tm1').element;
    const card = block.parentElement!;
    expect(page(card, 'overflow')).toBe('hidden');
    // The block may shrink below its content; its error is the one part of it that does.
    expect(page(block, 'flex')).toBe('0 1 auto');
    expect(page(block, 'min-height')).toBe('0');
    const error = line('tm1').get('[data-test=bg-op-clipped]').element;
    expect(css(error, 'flex')).toBe('0 1 auto');
    expect(css(error, 'min-height')).toBe('0');
    const acts = line('tm1').get('[data-test=bg-op-dismiss]').element.parentElement!;
    expect(css(acts, 'flex')).toBe('none');
    expect(error.nextElementSibling).toBe(acts); // Dismiss is under the error, not in what is clipped
    // The deliverables shrink a thousand times as readily, to nothing.
    const work = card.querySelector('[data-test=team-deliverables]')!.parentElement!;
    expect(block.nextElementSibling).toBe(work);
    expect(page(work, 'flex')).toBe('1 1000 auto');
    expect(page(work, 'min-height')).toBe('0');
    expect(page(work, 'overflow')).toBe('hidden');
    for (const part of ['.card-open', '.card-actions']) expect(page(card.querySelector(part)!, 'flex')).toBe('none');
  });

  it('an archived tile\'s export block shrinks the same way', async () => {
    const { w, line, show } = mountPage([ended({ teamId: 'tm9', state: 'failed', error: 'no' })], { archived: [team('tm9', 'Old', true)] });
    await show();
    await w.get('[data-test=show-archived]').trigger('click');
    expect(page(line('tm9').element, 'flex')).toBe('0 1 auto');
    expect(page(line('tm9').element, 'min-height')).toBe('0');
    expect(line('tm9').find('[data-test=bg-op-clipped]').exists()).toBe(true);
  });

  it('tiles: the text is one column of whole lines, four at most, and does not scroll', async () => {
    const { line, show } = mountPage([ended({ state: 'failed', error: 'long '.repeat(200) })]);
    await show();
    const box = line('tm1').get('[data-test=bg-op-clipped]').element;
    // A line is never split between columns: at any height the box shows whole lines, the rest is outside it.
    expect(css(box, 'column-count')).toBe('1');
    expect(css(box, 'column-fill')).toBe('auto');
    expect(css(box, 'overflow')).toBe('hidden');
    expect(css(box, 'overflow-y')).toBeUndefined();
    expect(parseFloat(css(box, 'max-height')!) / Number(css(box, 'line-height'))).toBe(4);
    const text = box.querySelector('[data-test=bg-op-failed]')!;
    for (const p of ['max-height', 'overflow-y', 'overflow']) expect(css(text, p), p).toBeUndefined();
    expect(css(text, 'orphans')).toBe('1');
    expect(css(text, 'widows')).toBe('1');
  });

  it('Details: the whole text, with no height cap, no scroll of its own and no Show all', async () => {
    const { line, show } = mountPage([ended({ state: 'failed', error: 'long '.repeat(200) })], { mode: 'details' });
    await show();
    expect(line('tm1').find('[data-test=bg-op-clipped]').exists()).toBe(false);
    expect(line('tm1').find('[data-test=bg-op-show-all]').exists()).toBe(false);
    const text = line('tm1').get('[data-test=bg-op-failed]').element;
    expect(text.parentElement).toBe(line('tm1').element);
    for (const p of ['max-height', 'height', 'overflow', 'overflow-y', 'column-count']) expect(css(text, p), p).toBeUndefined();
  });
});

describe('Show all, on a tile', () => {
  // The test DOM does no layout: the clipped box is given its sizes. Columns beside the box make its content wider than it.
  const NAMES = ['clientWidth', 'scrollWidth', 'clientHeight', 'scrollHeight'] as const;
  let size: Record<(typeof NAMES)[number], number>;
  let resized: Map<Element, () => void>;
  const kept = NAMES.map((n) => [n, Object.getOwnPropertyDescriptor(HTMLElement.prototype, n)] as const);
  const fits = () => { size = { clientWidth: 250, scrollWidth: 250, clientHeight: 36, scrollHeight: 36 }; };
  beforeEach(() => {
    fits();
    resized = new Map();
    for (const n of NAMES) Object.defineProperty(HTMLElement.prototype, n, { configurable: true, get(this: HTMLElement) { return this.classList.contains('clipped') ? size[n] : 0; } });
    vi.stubGlobal('ResizeObserver', class {
      constructor(private readonly cb: () => void) {}
      observe(el: Element) { resized.set(el, this.cb); }
      unobserve() {}
      disconnect() {}
    });
  });
  afterEach(() => {
    vi.unstubAllGlobals();
    for (const [n, d] of kept) { if (d) Object.defineProperty(HTMLElement.prototype, n, d); else delete (HTMLElement.prototype as unknown as Record<string, unknown>)[n]; }
  });
  const ERROR = `git bundle stopped. ${'long '.repeat(200)}the end`;
  const failed = () => ended({ state: 'failed', error: ERROR });
  const all = (l: { find(s: string): any }) => l.find('[data-test=bg-op-show-all]');
  const dialogText = () => document.querySelector('[data-test=bg-op-all-text]');

  it('is there only while text is hidden, and follows the tile\'s size', async () => {
    const { line, show } = mountPage([failed()]);
    await show();
    expect(all(line('tm1')).exists()).toBe(false);
    const box = line('tm1').get('[data-test=bg-op-clipped]');
    const resize = async () => { resized.get(box.element)!(); await flushPromises(); };
    size.scrollWidth = 800;
    await resize();
    expect(all(line('tm1')).text()).toBe('Show all');
    expect(line('tm1').find('[data-test=bg-op-dismiss]').exists()).toBe(true);
    expect(box.classes()).not.toContain('squeezed');
    // Room for less than one line: no cut line shows, only the button.
    size = { clientWidth: 250, scrollWidth: 250, clientHeight: 7, scrollHeight: 18 };
    await resize();
    expect(all(line('tm1')).exists()).toBe(true);
    expect(box.classes()).toContain('squeezed');
    expect(scopedCss('BackgroundOpStatus.vue')(box.element, 'visibility')).toBe('hidden');
    fits();
    await resize();
    expect(all(line('tm1')).exists()).toBe(false);
    expect(box.classes()).not.toContain('squeezed');
  });

  for (const remote of [false, true]) {
    it(`opens the whole text in a dialog outside the tile, and gives the focus back${remote ? ' (a remote view too)' : ''}`, async () => {
      size.scrollWidth = 800;
      const { line, show } = mountPage([failed()], { remote });
      await show();
      const button = all(line('tm1'));
      expect(button.element.tagName).toBe('BUTTON'); // mouse, touch and keyboard alike
      expect(line('tm1').findAll('button')).toHaveLength(remote ? 1 : 2);
      await button.trigger('click');
      await flushPromises();
      expect(dialogText()!.textContent).toBe(ERROR);
      expect(dialogText()!.closest('[role=dialog]')!.getAttribute('aria-label')).toBe('Export of Alpha');
      expect(dialogText()!.closest('[data-test=team-card]')).toBeNull();
      expect(document.activeElement).toBe(dialogText());
      window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', cancelable: true }));
      await flushPromises();
      expect(dialogText()).toBeNull();
      expect(document.activeElement).toBe(button.element);
    });
  }

  it('is 44 px high on a phone, like the other buttons', async () => {
    size.scrollWidth = 800;
    const { line, show } = mountPage([failed()]);
    await show();
    const css = scopedCss('BackgroundOpStatus.vue');
    for (const id of ['bg-op-show-all', 'bg-op-dismiss']) expect(css(line('tm1').get(`[data-test=${id}]`).element, 'min-height', true), id).toBe('44px');
  });

  it('a refused Cancel comes with it too while the export runs', async () => {
    size.scrollWidth = 800;
    const { w, line, show } = mountPage([op()]);
    await show();
    expect(all(line('tm1')).exists()).toBe(false); // no text to clip
    const status = w.findAllComponents(BackgroundOpStatus).find((c) => c.props('clip'))!;
    const api = status.props('api') as any;
    const call = api.call;
    api.call = async (m: string, p: any) => { if (m === 'teams.backgroundOp.cancel') throw new Error('It has just ended.'); return call(m, p); };
    await line('tm1').get('[data-test=bg-op-cancel]').trigger('click');
    await flushPromises();
    expect(line('tm1').get('[data-test=bg-op-clipped] [data-test=bg-op-failure]').text()).toBe('It has just ended.');
    await all(line('tm1')).trigger('click');
    await flushPromises();
    expect(dialogText()!.textContent).toBe('It has just ended.');
  });
});

describe('one source', () => {
  it('the indicator, the page and its lines read the core once, and once more per event', async () => {
    const { show, publish, of } = mountPage([op()]);
    await show();
    expect(of('teams.backgroundOps')).toHaveLength(1);
    await publish([op({ step: 'zipping' })]);
    expect(of('teams.backgroundOps')).toHaveLength(2);
  });
});
