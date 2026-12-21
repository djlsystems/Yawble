// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { describe, expect, it } from 'vitest';
import TeamsList from '../../src/renderer/src/components/TeamsList.vue';
import type { YawbleApi } from '../../src/shared/ipc';
import type { TeamSummary } from '../../src/shared/coreTypes';

const team = { id: 'tm7', name: 'Alpha', repoPath: null, members: 1, running: 0, queued: 0, paused: false, archived: false } as TeamSummary;

function mountWith(startResult: () => unknown, remote = false) {
  const calls: Array<[string, any]> = [];
  const api = {
    call: async (method: string, params: any) => {
      calls.push([method, params]);
      if (method === 'teams.exportStart') return startResult();
      if (method === 'teams.dataDiagnostics' || method === 'teams.exportEstimate') throw new Error('unknown method');
      return method === 'bus.deliverables' ? [] : { ok: true };
    },
    onEvent: () => () => {},
    pickSaveFile: remote ? async () => null : async () => 'C:\\out\\ALP-Alpha.yawble-team',
    remote,
  } as unknown as YawbleApi;
  const w = mount(TeamsList, { props: { teams: [team], archived: [], api, pollMs: 60_000, refresh: async () => {} }, attachTo: document.body });
  return { w, calls };
}
const starts = (calls: Array<[string, any]>) => calls.filter(([m]) => m === 'teams.exportStart');

describe('Teams tile Export', () => {
  it('opens the export dialog; Continue starts the background export with the picked file, Cancel starts nothing', async () => {
    const { w, calls } = mountWith(() => ({ opId: 'op1', path: 'C:\\out\\ALP-Alpha.yawble-team' }));
    const btn = w.get('[data-test=card-export]');
    expect(btn.attributes('aria-label')).toBe('Export Alpha');
    await btn.trigger('click');
    await flushPromises();
    expect(starts(calls)).toEqual([]);
    await w.get('[data-test=export-cancel]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=export-teams]').exists()).toBe(false);
    expect(starts(calls)).toEqual([]);
    await btn.trigger('click');
    await flushPromises();
    await w.get('[data-test=export-start]').trigger('click');
    await flushPromises();
    expect(starts(calls)).toEqual([['teams.exportStart', { teamId: 'tm7', profile: 'essentials', path: 'C:\\out\\ALP-Alpha.yawble-team' }]]);
    w.unmount();
  });

  it('shows the reason when the start is refused as busy, and stays open', async () => {
    const { w } = mountWith(() => { throw new Error('An export or import is already running for Alpha.'); });
    await w.get('[data-test=card-export]').trigger('click');
    await flushPromises();
    await w.get('[data-test=export-start]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=export-error]').text()).toContain('already running');
    w.unmount();
  });

  it('in the remote view the button is there, opens the dialog, and Continue sends no path and shows the one the core answers', async () => {
    const { w, calls } = mountWith(() => ({ opId: 'op1', path: '/data/exports/Alpha-2026.yawble-team' }), true);
    await w.get('[data-test=card-export]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=export-folder]').exists()).toBe(false);
    await w.get('[data-test=export-start]').trigger('click');
    await flushPromises();
    expect(starts(calls)).toEqual([['teams.exportStart', { teamId: 'tm7', profile: 'essentials' }]]);
    expect(w.get('[data-test=export-path]').text()).toBe('/data/exports/Alpha-2026.yawble-team');
    w.unmount();
  });
});
