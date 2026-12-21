// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import TeamData from '../../src/renderer/src/components/TeamData.vue';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import { confirmState } from '../../src/renderer/src/confirm';
import { stopConfirmStubs, stubConfirm } from './confirm-stub';
import type { DataDiagnosticsAnswer } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// Team settings > Data: the read-only tables from teams.dataDiagnostics, and the clean-up buttons of a member that is not running.
// A fake core only.
const GB = 1024 ** 3;
const MB = 1024 ** 2;
const answer = (): DataDiagnosticsAnswer => ({
  teamId: 'tm1', measuredAt: '2026-12-21T00:00:00Z',
  groups: [
    { key: 'runs', label: 'Runs and logs', rows: 200, bytes: 2 * MB },
    { key: 'board', label: 'Board cards', rows: 1000, bytes: MB },
  ],
  files: [
    { kind: 'documents', bytes: 3 * GB, count: 10, largest: [] },
    { kind: 'otherHome', bytes: GB, count: 4, largest: [{ path: 'C:\\homes\\big.bin', bytes: 600 * MB }] },
  ],
  members: [
    { member: 'TesterWren', running: false, homeBytes: 20 * GB, cloneBytes: GB, worktreeBytes: 2 * GB, profileBytes: 5 * MB, tempBytes: 17.2 * GB },
    { member: 'DeveloperJennifer', running: true, homeBytes: GB, cloneBytes: GB, worktreeBytes: GB, profileBytes: MB, tempBytes: GB },
  ],
  profiles: [{ key: 'essentials', label: 'Essentials', includes: ['board', 'files'], estimateBytes: 2.5 * GB }],
});

function fake(opts: { refuse?: string } = {}) {
  const calls: { method: string; params: any }[] = [];
  const api = {
    call: async (method: string, params: any) => {
      calls.push({ method, params });
      if (method === 'teams.dataDiagnostics') return answer();
      if (method === 'teams.dataCleanup') {
        if (opts.refuse) throw Object.assign(new Error(opts.refuse), { code: 'busy' });
        return { removedBytes: 1, removedEntries: 1, skipped: [] };
      }
      throw new Error(`unexpected ${method}`);
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
  return { api, calls, of: (m: string) => calls.filter((c) => c.method === m) };
}

let wrappers: VueWrapper[] = [];
beforeEach(() => applyRemoteAccess('full'));
afterEach(() => { for (const w of wrappers) w.unmount(); wrappers = []; stopConfirmStubs(); confirmState.value?.resolve(false); });
async function shown(f = fake()) {
  const w = mount(TeamData, { props: { api: f.api, teamId: 'tm1' }, attachTo: document.body });
  wrappers.push(w);
  await flushPromises();
  return { w, f };
}
const CLEAN = '[data-test=data-cleanup-TesterWren-temp]';

describe('Team settings > Data', () => {
  it('renders the sums from the answer: groups in the core order with its labels, files, members, profiles', async () => {
    const { w } = await shown();
    expect(w.findAll('[data-test^=data-group-]').map((r) => r.attributes('data-test'))).toEqual(['data-group-board', 'data-group-runs']);
    expect(w.get('[data-test=data-group-board]').text()).toContain('Board cards');
    expect(w.get('[data-test=data-groups-total]').text()).toBe('Total1,2003 MB');
    expect(w.get('[data-test=data-file-documents]').text()).toContain('3.0 GB');
    expect(w.get('[data-test=data-files-total]').text()).toBe('Total144.0 GB');
    expect(w.get('[data-test=data-largest-otherHome]').text()).toContain('C:\\homes\\big.bin');
    expect(w.get('[data-test=data-member-TesterWren]').text()).toContain('17.2 GB');
    expect(w.get('[data-test=data-profile-essentials]').text()).toContain('2.5 GB');
  });

  it('hides the clean-up buttons for a running member', async () => {
    const { w } = await shown();
    expect(w.find(CLEAN).exists()).toBe(true);
    expect(w.findAll('[data-test^=data-cleanup-DeveloperJennifer-]')).toHaveLength(0);
  });

  it('the confirm names the size; Cancel calls nothing', async () => {
    const asked = stubConfirm(() => false);
    const { w, f } = await shown();
    await w.get(CLEAN).trigger('click');
    await flushPromises();
    expect(asked).toHaveBeenCalledWith('Remove 17.2 GB of temp folders for TesterWren?');
    expect(f.of('teams.dataCleanup')).toHaveLength(0);
    expect(f.of('teams.dataDiagnostics')).toHaveLength(1);
  });

  it('Continue calls dataCleanup once, then reads the diagnostics again', async () => {
    stubConfirm(() => true);
    const { w, f } = await shown();
    await w.get(CLEAN).trigger('click');
    await flushPromises();
    expect(f.of('teams.dataCleanup').map((c) => c.params)).toEqual([{ teamId: 'tm1', member: 'TesterWren', kinds: ['temp'] }]);
    expect(f.of('teams.dataDiagnostics')).toHaveLength(2);
  });

  it("shows the core's refusal text", async () => {
    stubConfirm(() => true);
    const { w } = await shown(fake({ refuse: 'TesterWren is running; clean up when it is idle.' }));
    await w.get(CLEAN).trigger('click');
    await flushPromises();
    expect(w.get('[data-test=team-data-error]').text()).toBe('TesterWren is running; clean up when it is idle.');
  });
});
