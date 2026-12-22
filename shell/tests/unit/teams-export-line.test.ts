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

describe('one source', () => {
  it('the indicator, the page and its lines read the core once, and once more per event', async () => {
    const { show, publish, of } = mountPage([op()]);
    await show();
    expect(of('teams.backgroundOps')).toHaveLength(1);
    await publish([op({ step: 'zipping' })]);
    expect(of('teams.backgroundOps')).toHaveLength(2);
  });
});
