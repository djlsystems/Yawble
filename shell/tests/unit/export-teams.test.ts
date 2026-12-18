// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import ExportTeamsDialog from '../../src/renderer/src/components/ExportTeamsDialog.vue';
import Sidebar from '../../src/renderer/src/components/Sidebar.vue';
import { exportFilePath, exportSummary, safePart } from '../../src/renderer/src/exportTeams';
import type { TeamSummary } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// Export teams: one file per team in one folder, one team at a time; a failure is listed and the rest carry on; Retry
// failed runs just those; Cancel stops after the current team. A scripted fake core; no file is written.
const team = (id: string, name: string) => ({ id, name } as TeamSummary);
const TEAMS = [team('tm1', 'Alpha'), team('tm2', 'Beta'), team('tm3', 'Gamma')];

function mountDialog(opts: { fail?: Set<string>; selected?: string[] } = {}) {
  const calls: { method: string; params: any }[] = [];
  const failing = opts.fail ?? new Set<string>();
  const api = {
    call: async (method: string, params?: any) => {
      if (method === 'teams.exportEstimate') throw new Error('no estimate');
      calls.push({ method, params });
      if (method !== 'teams.exportStart') throw new Error(`unexpected ${method}`);
      if (failing.has(params.teamId)) throw Object.assign(new Error('An export is already running for this team.'), { code: 'busy' });
      return { opId: 'op' + params.teamId };
    },
    onEvent: () => () => {},
    pickFolder: async () => 'C:\\out',
  } as unknown as YawbleApi;
  const w = mount(ExportTeamsDialog, { props: { teams: TEAMS, selected: opts.selected ?? ['tm1', 'tm2'], api }, attachTo: document.body });
  wrappers.push(w);
  return { w, calls, failing };
}
const wrappers: VueWrapper[] = [];
afterEach(() => { while (wrappers.length) wrappers.pop()!.unmount(); document.body.innerHTML = ''; });
const rowsOf = (w: VueWrapper) => w.findAll('[data-test=export-row]').map((r) => r.attributes('data-state'));

describe('file names', () => {
  it('keeps names safe, and numbers two teams that would share a file', () => {
    expect(safePart('a/b:c ')).toBe('a-b-c');
    expect(safePart('...')).toBe('team');
    const taken = new Set<string>();
    expect(exportFilePath('C:\\out\\', 'Alpha', '2026-12-16', taken)).toBe('C:\\out\\Alpha-2026-12-16.yawble-team');
    expect(exportFilePath('C:\\out', 'alpha', '2026-12-16', taken)).toBe('C:\\out\\alpha-2026-12-16 (2).yawble-team');
    expect(exportFilePath('/home/x', 'Beta', '2026-12-16', taken)).toBe('/home/x/Beta-2026-12-16.yawble-team');
  });
  it('summarises while running and when it ends', () => {
    const rows = [{ id: 1, name: 'A', state: 'done' }, { id: 2, name: 'B', state: 'failed' }, { id: 3, name: 'C', state: 'skipped' }] as any;
    expect(exportSummary(rows, false)).toBe('2 of 3 done');
    expect(exportSummary(rows, true)).toBe('1 exported, 1 failed, 1 not started');
  });
});

describe('Export teams dialog', () => {
  it('shows an estimated size per team on open, in MB under 1 GB, and nothing when the route fails', async () => {
    const api = {
      call: async (method: string, params?: any) => {
        if (method === 'teams.exportEstimate') {
          if (params.teamId === 'tm1') return { bytes: 2.5 * 1024 ** 3, files: 10, leftOut: [] };
          if (params.teamId === 'tm2') return { bytes: 300 * 1024 ** 2, files: 3, leftOut: [] };
          throw new Error('unknown method');
        }
        if (method === 'teams.exportStart') return { opId: 'op' + params.teamId };
        throw new Error(`unexpected ${method}`);
      },
      onEvent: () => () => {},
      pickFolder: async () => 'C:\\out',
    } as unknown as YawbleApi;
    const w = mount(ExportTeamsDialog, { props: { teams: TEAMS, selected: ['tm1', 'tm3'], api }, attachTo: document.body });
    wrappers.push(w);
    await flushPromises();
    expect(w.get('[data-test=export-estimate-tm1]').text()).toBe('about 2.5 GB');
    expect(w.get('[data-test=export-estimate-tm2]').text()).toBe('about 300 MB');
    expect(w.find('[data-test=export-estimate-tm3]').exists()).toBe(false);
    await w.get('[data-test=export-pick]').trigger('click');
    await flushPromises();
    await w.get('[data-test=export-start]').trigger('click');
    await flushPromises();
    expect(rowsOf(w)).toEqual(['done', 'done']);
  });

  it('starts with the selected teams ticked and needs a folder', async () => {
    const { w } = mountDialog();
    expect((w.get('[data-test=export-team-tm1]').element as HTMLInputElement).checked).toBe(true);
    expect((w.get('[data-test=export-team-tm3]').element as HTMLInputElement).checked).toBe(false);
    expect((w.get('[data-test=export-start]').element as HTMLButtonElement).disabled).toBe(true);
    await w.get('[data-test=export-pick]').trigger('click');
    await flushPromises();
    expect((w.get('[data-test=export-folder]').element as HTMLInputElement).value).toBe('C:\\out');
    expect((w.get('[data-test=export-start]').element as HTMLButtonElement).disabled).toBe(false);
    await w.get('[data-test=export-all]').setValue(true);
    expect(w.get('[data-test=export-start]').text()).toBe('Export 3 teams');
  });

  it('starts one background export per team (teams.exportStart), then closes with nothing left to wait for', async () => {
    const { w, calls } = mountDialog();
    await w.get('[data-test=export-pick]').trigger('click');
    await flushPromises();
    await w.get('[data-test=export-start]').trigger('click');
    await flushPromises();
    expect(calls.map((c) => c.method)).toEqual(['teams.exportStart', 'teams.exportStart']);
    expect(calls.map((c) => [c.params.teamId, c.params.path.replace(/\d{4}-\d\d-\d\d/, 'DAY')])).toEqual([
      ['tm1', 'C:\\out\\Alpha-DAY.yawble-team'], ['tm2', 'C:\\out\\Beta-DAY.yawble-team'],
    ]);
    expect(Object.keys(calls[0].params).sort()).toEqual(['path', 'teamId']);
    expect(w.emitted('exported')).toHaveLength(1);
    expect(w.emitted('close')).toHaveLength(1);
  });

  it('a team that cannot start (busy) is listed with the reason; the rest start; Retry failed starts only it again', async () => {
    const { w, calls, failing } = mountDialog({ fail: new Set(['tm1']) });
    await w.get('[data-test=export-pick]').trigger('click');
    await flushPromises();
    await w.get('[data-test=export-start]').trigger('click');
    await flushPromises();
    expect(rowsOf(w)).toEqual(['failed', 'done']);
    expect(w.get('[data-test=export-error]').text()).toBe('An export is already running for this team.');
    expect(w.get('[data-test=export-summary]').text()).toBe('1 started, 1 could not start');
    expect(w.emitted('close')).toBeUndefined();
    failing.clear();
    await w.get('[data-test=export-retry]').trigger('click');
    await flushPromises();
    expect(calls.map((c) => c.params.teamId)).toEqual(['tm1', 'tm2', 'tm1']);
    expect(rowsOf(w)).toEqual(['done', 'done']);
    expect(w.find('[data-test=export-retry]').exists()).toBe(false);
    expect(w.emitted('close')).toHaveLength(1);
  });

  it('no longer uses the old blocking route or the progress poll', async () => {
    const { w, calls } = mountDialog({ selected: ['tm1'] });
    await w.get('[data-test=export-pick]').trigger('click');
    await flushPromises();
    await w.get('[data-test=export-start]').trigger('click');
    await flushPromises();
    expect(calls.map((c) => c.method)).toEqual(['teams.exportStart']);
  });
});
describe('the sidebar', () => {
  it('has an Import team entry that asks the window to open the import dialog, and none in a remote view', async () => {
    const base = { view: 'teams', conversations: [], teams: [], conversationId: null, teamId: null, slots: null, remote: false } as any;
    const w = mount(Sidebar, { props: base });
    await w.get('[data-test=import-team]').trigger('click');
    expect(w.emitted('importTeam')).toHaveLength(1);
    expect(mount(Sidebar, { props: { ...base, remote: true } }).find('[data-test=import-team]').exists()).toBe(false);
  });
});
