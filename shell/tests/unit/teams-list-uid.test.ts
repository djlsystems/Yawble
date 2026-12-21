// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { beforeEach, describe, expect, it } from 'vitest';
import TeamsList from '../../src/renderer/src/components/TeamsList.vue';
import { withTeamId } from '../../src/renderer/src/teamRows';
import type { YawbleApi } from '../../src/shared/ipc';
import type { TeamSummary } from '../../src/shared/coreTypes';

// A teams.list row as the core sends it: the team's uid and key, and no `id`.
const row = (over: Record<string, unknown> = {}) =>
  ({ uid: 'tm-uid-7', key: 'ALP', name: 'Alpha', repoPath: null, members: 1, running: 0, queued: 0, paused: false, archived: false, ...over }) as unknown as TeamSummary;

function mountWith(teams: TeamSummary[], archived: TeamSummary[] = []) {
  const calls: Array<[string, any]> = [];
  const api = {
    call: async (method: string, params: any) => {
      calls.push([method, params]);
      if (method === 'teams.exportStart') return { opId: 'op1', path: params.path ?? '/data/exports/Alpha.yawble-team' };
      return method === 'bus.deliverables' ? [] : { ok: true };
    },
    onEvent: () => () => {},
    pickSaveFile: async () => 'C:\\out\\Alpha.yawble-team',
    remote: false,
  } as unknown as YawbleApi;
  const w = mount(TeamsList, { props: { teams, archived, api, pollMs: 60_000, refresh: async () => {} }, attachTo: document.body });
  return { w, calls };
}
const of = (calls: Array<[string, any]>, method: string) => calls.filter(([m]) => m === method).map(([, p]) => p);

describe('Teams list names each team by its uid when the row has no id', () => {
  beforeEach(() => { document.body.innerHTML = ''; });

  it('pause sends the uid', async () => {
    const { w, calls } = mountWith([row()]);
    await w.get('[data-test=card-pause]').trigger('click');
    await flushPromises();
    expect(of(calls, 'teams.pause')).toEqual([{ teamId: 'tm-uid-7' }]);
    w.unmount();
  });

  it('resume sends the uid', async () => {
    const { w, calls } = mountWith([row({ paused: true })]);
    await w.get('[data-test=card-resume]').trigger('click');
    await flushPromises();
    expect(of(calls, 'teams.resume')).toEqual([{ teamId: 'tm-uid-7' }]);
    w.unmount();
  });

  it('archive sends the uid', async () => {
    const { w, calls } = mountWith([row()]);
    await w.get('[data-test=card-archive]').trigger('click');
    await flushPromises();
    expect(of(calls, 'teams.archive')).toEqual([{ teamId: 'tm-uid-7' }]);
    w.unmount();
  });

  it('unarchive sends the uid', async () => {
    const { w, calls } = mountWith([], [row({ archived: true })]);
    await w.get('[data-test=show-archived]').trigger('click');
    await w.get('[data-test=card-unarchive]').trigger('click');
    await flushPromises();
    expect(of(calls, 'teams.unarchive')).toEqual([{ teamId: 'tm-uid-7' }]);
    w.unmount();
  });

  it('delete, after the confirm, sends the uid and the name', async () => {
    const { w, calls } = mountWith([row()]);
    await w.get('[data-test=card-delete]').trigger('click');
    expect(of(calls, 'teams.delete')).toEqual([]);
    await w.get('[data-test=card-delete-yes]').trigger('click');
    await flushPromises();
    expect(of(calls, 'teams.delete')).toEqual([{ teamId: 'tm-uid-7', confirm: 'Alpha' }]);
    w.unmount();
  });

  it('export sends the uid', async () => {
    const { w, calls } = mountWith([row()]);
    await w.get('[data-test=card-export]').trigger('click');
    await flushPromises();
    await w.get('[data-test=export-start]').trigger('click');
    await flushPromises();
    expect(of(calls, 'teams.exportStart')).toEqual([{ teamId: 'tm-uid-7', profile: 'essentials', path: 'C:\\out\\Alpha.yawble-team' }]);
    w.unmount();
  });

  it("the card's deliverables read sends the uid", async () => {
    const { w, calls } = mountWith([row()]);
    await flushPromises();
    const reads = of(calls, 'bus.deliverables');
    expect(reads.length).toBeGreaterThan(0);
    for (const p of reads) expect(p.teamId).toBe('tm-uid-7');
    w.unmount();
  });

  it('keeps the id of a row that has a uid equal to it, and of an older row that has only an id', () => {
    expect(withTeamId([{ id: 'u1', uid: 'u1' } as TeamSummary])[0].id).toBe('u1');
    expect(withTeamId([{ id: 'old' } as TeamSummary])[0].id).toBe('old');
    expect(withTeamId([{ uid: 'u2' } as unknown as TeamSummary])[0].id).toBe('u2');
  });
});
