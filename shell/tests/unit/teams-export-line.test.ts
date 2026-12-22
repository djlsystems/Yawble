// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { defineComponent, h } from 'vue';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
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

  it('a short tile: the deliverables give way first, then the error text, which scrolls; never the buttons', async () => {
    const { line, show } = mountPage([ended({ state: 'failed', error: 'long '.repeat(200) })]);
    await show();
    const block = line('tm1').element;
    const card = block.parentElement!;
    expect(page(card, 'overflow')).toBe('hidden');
    // The block may shrink below its content; its error is the one part of it that does.
    expect(page(block, 'flex')).toBe('0 1 auto');
    expect(page(block, 'min-height')).toBe('0');
    const error = line('tm1').get('[data-test=bg-op-failed]').element;
    expect(css(error, 'flex')).toBe('0 1 auto');
    expect(css(error, 'min-height')).toBe('0');
    expect(css(error, 'overflow-y')).toBe('auto');
    expect(css(error, 'max-height')).toBe('6em');
    const acts = line('tm1').get('[data-test=bg-op-dismiss]').element.parentElement!;
    expect(css(acts, 'flex')).toBe('none');
    expect(error.nextElementSibling).toBe(acts); // Dismiss is under the error, not in what scrolls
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
