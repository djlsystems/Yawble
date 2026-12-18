// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { describe, expect, it } from 'vitest';
import TeamsList from '../../src/renderer/src/components/TeamsList.vue';
import type { YawbleApi } from '../../src/shared/ipc';
import type { TeamSummary } from '../../src/shared/coreTypes';

const team = { id: 'tm7', name: 'Alpha', repoPath: null, members: 1, running: 0, queued: 0, paused: false, archived: false } as TeamSummary;

function mountWith(startResult: () => unknown) {
  const calls: Array<[string, any]> = [];
  const api = {
    call: async (method: string, params: any) => {
      calls.push([method, params]);
      if (method === 'teams.exportStart') return startResult();
      return method === 'bus.deliverables' ? [] : { ok: true };
    },
    onEvent: () => () => {},
    pickSaveFile: async () => 'C:\\out\\ALP-Alpha.yawble-team',
    remote: false,
  } as unknown as YawbleApi;
  const w = mount(TeamsList, { props: { teams: [team], archived: [], api, pollMs: 60_000, refresh: async () => {} }, attachTo: document.body });
  return { w, calls };
}

describe('Teams tile Export', () => {
  it('starts the background export with the contract params and returns at once', async () => {
    const { w, calls } = mountWith(() => ({ opId: 'op1' }));
    const btn = w.get('[data-test=card-export]');
    expect(btn.attributes('title')).toContain('Alpha');
    expect(btn.attributes('aria-label')).toBe('Export Alpha');
    await btn.trigger('click');
    await flushPromises();
    expect(calls.filter(([m]) => m === 'teams.exportStart')).toEqual([['teams.exportStart', { teamId: 'tm7', path: 'C:\\out\\ALP-Alpha.yawble-team' }]]);
    expect(calls.some(([m]) => m === 'teams.exportTeam')).toBe(false);
    expect(w.get('[data-test=teams-exported]').text()).toContain('started');
    expect(w.find('[data-test=teams-action-error]').exists()).toBe(false);
    w.unmount();
  });

  it('shows the reason when the start is refused as busy', async () => {
    const { w } = mountWith(() => { throw new Error('An export or import is already running for Alpha.'); });
    await w.get('[data-test=card-export]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=teams-action-error]').text()).toContain('already running');
    expect(w.find('[data-test=teams-exported]').exists()).toBe(false);
    w.unmount();
  });
});
