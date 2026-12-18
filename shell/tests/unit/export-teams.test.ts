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
const team = (id: number, name: string) => ({ id, name } as TeamSummary);
const TEAMS = [team(1, 'Alpha'), team(2, 'Beta'), team(3, 'Gamma')];

function mountDialog(opts: { fail?: Set<number>; selected?: number[]; hold?: () => Promise<void>; progress?: () => any } = {}) {
  const calls: { method: string; params: any }[] = [];
  const failing = opts.fail ?? new Set<number>();
  const api = {
    call: async (method: string, params?: any) => {
      if (method === 'teams.packageProgress') return opts.progress?.() ?? { op: null, step: null, percent: 0, running: false };
      if (method === 'teams.exportEstimate') throw new Error('no estimate');
      calls.push({ method, params });
      if (method !=='teams.exportTeam') throw new Error(`unexpected ${method}`);
      await opts.hold?.();
      if (failing.has(params.teamId)) throw new Error('disk full');
      return { path: params.path, bytes: 1, key: 'K', name: 'n' };
    },
    onEvent: () => () => {},
    pickFolder: async () => 'C:\\out',
  } as unknown as YawbleApi;
  const w = mount(ExportTeamsDialog, { props: { teams: TEAMS, selected: opts.selected ?? [1, 2], api }, attachTo: document.body });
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
          if (params.teamId === 1) return { bytes: 2.5 * 1024 ** 3, files: 10, leftOut: [] };
          if (params.teamId === 2) return { bytes: 300 * 1024 ** 2, files: 3, leftOut: [] };
          throw new Error('unknown method');
        }
        if (method === 'teams.packageProgress') return { op: null, step: null, percent: 0, running: false };
        if (method === 'teams.exportTeam') return { path: params.path, bytes: 1, key: 'K', name: 'n' };
        throw new Error(`unexpected ${method}`);
      },
      onEvent: () => () => {},
      pickFolder: async () => 'C:\\out',
    } as unknown as YawbleApi;
    const w = mount(ExportTeamsDialog, { props: { teams: TEAMS, selected: [1, 3], api }, attachTo: document.body });
    wrappers.push(w);
    await flushPromises();
    expect(w.get('[data-test=export-estimate-1]').text()).toBe('about 2.5 GB');
    expect(w.get('[data-test=export-estimate-2]').text()).toBe('about 300 MB');
    expect(w.find('[data-test=export-estimate-3]').exists()).toBe(false);
    await w.get('[data-test=export-pick]').trigger('click');
    await flushPromises();
    await w.get('[data-test=export-start]').trigger('click');
    await flushPromises();
    expect(rowsOf(w)).toEqual(['done', 'done']);
  });

  it('starts with the selected teams ticked and needs a folder', async () => {
    const { w } = mountDialog();
    expect((w.get('[data-test=export-team-1]').element as HTMLInputElement).checked).toBe(true);
    expect((w.get('[data-test=export-team-3]').element as HTMLInputElement).checked).toBe(false);
    expect((w.get('[data-test=export-start]').element as HTMLButtonElement).disabled).toBe(true);
    await w.get('[data-test=export-pick]').trigger('click');
    await flushPromises();
    expect((w.get('[data-test=export-folder]').element as HTMLInputElement).value).toBe('C:\\out');
    expect((w.get('[data-test=export-start]').element as HTMLButtonElement).disabled).toBe(false);
    await w.get('[data-test=export-all]').setValue(true);
    expect(w.get('[data-test=export-start]').text()).toBe('Export 3 teams');
  });

  it('exports one file per team, in order, and reports it', async () => {
    const { w, calls } = mountDialog();
    await w.get('[data-test=export-pick]').trigger('click');
    await flushPromises();
    await w.get('[data-test=export-start]').trigger('click');
    await flushPromises();
    expect(calls.map((c) => [c.params.teamId, c.params.path.replace(/\d{4}-\d\d-\d\d/, 'DAY')])).toEqual([
      [1, 'C:\\out\\Alpha-DAY.yawble-team'], [2, 'C:\\out\\Beta-DAY.yawble-team'],
    ]);
    expect(rowsOf(w)).toEqual(['done', 'done']);
    expect(w.get('[data-test=export-summary]').text()).toBe('2 exported');
  });

  it('one failing does not stop the rest; Retry failed runs only it again', async () => {
    const { w, calls, failing } = mountDialog({ fail: new Set([1]) });
    await w.get('[data-test=export-pick]').trigger('click');
    await flushPromises();
    await w.get('[data-test=export-start]').trigger('click');
    await flushPromises();
    expect(rowsOf(w)).toEqual(['failed', 'done']);
    expect(w.get('[data-test=export-error]').text()).toBe('disk full');
    expect(w.get('[data-test=export-summary]').text()).toBe('1 exported, 1 failed');
    failing.clear();
    await w.get('[data-test=export-retry]').trigger('click');
    await flushPromises();
    expect(calls.map((c) => c.params.teamId)).toEqual([1, 2, 1]);
    expect(rowsOf(w)).toEqual(['done', 'done']);
    expect(w.find('[data-test=export-retry]').exists()).toBe(false);
  });

  it('Cancel stops after the current team; the rest are not started', async () => {
    let release: () => void = () => {};
    const { w, calls } = mountDialog({ hold: () => new Promise<void>((r) => { release = r; }) });
    await w.get('[data-test=export-pick]').trigger('click');
    await flushPromises();
    await w.get('[data-test=export-start]').trigger('click');
    await flushPromises();
    expect(rowsOf(w)).toEqual(['pausing', 'waiting']);
    await w.get('[data-test=export-cancel]').trigger('click');
    release();
    await flushPromises();
    expect(calls.map((c) => c.params.teamId)).toEqual([1]);
    expect(rowsOf(w)).toEqual(['done', 'skipped']);
    expect(w.get('[data-test=export-summary]').text()).toBe('1 exported, 1 not started');
  });

  it('shows Pausing…, then an Exporting… bar from the core progress, then Done · Paused', async () => {
    let release: () => void = () => {};
    let step: any = { op: 'export', step: 'pausing', percent: 0, running: true };
    const { w } = mountDialog({ selected: [1], hold: () => new Promise<void>((r) => { release = r; }), progress: () => step });
    await w.get('[data-test=export-pick]').trigger('click');
    await flushPromises();
    await w.get('[data-test=export-start]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=export-row]').text()).toContain('Pausing…');
    step = { op: 'export', step: 'files', percent: 40, running: true };
    await new Promise((r) => setTimeout(r, 500));
    await flushPromises();
    expect(w.get('[data-test=export-row]').text()).toContain('Exporting…');
    expect((w.get('[data-test=export-bar]').element as HTMLProgressElement).value).toBe(40);
    release();
    await flushPromises();
    expect(w.get('[data-test=export-row]').text()).toContain('Done · Paused');
    expect(w.find('[data-test=export-bar]').exists()).toBe(false);
  });

  it('ignores a progress answer of an import', async () => {
    let release: () => void = () => {};
    const { w } = mountDialog({ selected: [1], hold: () => new Promise<void>((r) => { release = r; }), progress: () => ({ op: 'import', step: 'rows', percent: 70, running: true }) });
    await w.get('[data-test=export-pick]').trigger('click');
    await flushPromises();
    await w.get('[data-test=export-start]').trigger('click');
    await new Promise((r) => setTimeout(r, 500));
    await flushPromises();
    expect(rowsOf(w)).toEqual(['pausing']);
    release();
    await flushPromises();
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
