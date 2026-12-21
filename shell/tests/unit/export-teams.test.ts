// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import ExportTeamDialog from '../../src/renderer/src/components/ExportTeamDialog.vue';
import Sidebar from '../../src/renderer/src/components/Sidebar.vue';
import { diagnosticsLine, exportFilePath, exportSummary, safePart } from '../../src/renderer/src/exportTeams';
import type { DataDiagnosticsAnswer, TeamSummary } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// The export dialog: the diagnostics and the estimate on top, the profile, Continue starting one background export per team;
// a failure is listed and the rest carry on; Retry failed runs just those; Cancel calls nothing. A scripted fake core; no file is written.
const team = (id: string, name: string) => ({ id, name } as TeamSummary);
const TEAMS = [team('tm1', 'Alpha'), team('tm2', 'Beta'), team('tm3', 'Gamma')];

const diag = (over: Partial<DataDiagnosticsAnswer> = {}): DataDiagnosticsAnswer => ({
  teamId: 'tm1', measuredAt: '2026-12-21T00:00:00Z',
  groups: [{ key: 'board', label: 'Board', rows: 1000, bytes: 1024 ** 2 }, { key: 'runs', label: 'Runs', rows: 204, bytes: 2 * 1024 ** 2 }],
  files: [{ kind: 'documents', bytes: 3 * 1024 ** 3, count: 10, largest: [] }],
  members: [], profiles: [{ key: 'today', label: 'Everything today', includes: ['board', 'files'], estimateBytes: 2.5 * 1024 ** 3 }],
  ...over,
});

function mountDialog(opts: { fail?: Set<string>; selected?: string[]; teams?: TeamSummary[]; remote?: boolean; save?: string | null; diagnostics?: boolean; answerPath?: string } = {}) {
  const calls: { method: string; params: any }[] = [];
  const failing = opts.fail ?? new Set<string>();
  const api = {
    call: async (method: string, params?: any) => {
      calls.push({ method, params });
      if (method === 'teams.dataDiagnostics') { if (opts.diagnostics) return diag({ teamId: params.teamId }); throw new Error('no diagnostics'); }
      if (method === 'teams.exportEstimate') throw new Error('no estimate');
      if (method !== 'teams.exportStart') throw new Error(`unexpected ${method}`);
      if (failing.has(params.teamId)) throw Object.assign(new Error('An export is already running for this team.'), { code: 'busy' });
      return { opId: 'op' + params.teamId, path: opts.answerPath ?? params.path ?? '' };
    },
    onEvent: () => () => {},
    pickFolder: async () => 'C:\\out',
    pickSaveFile: async () => (opts.save === undefined ? 'C:\\out\\Alpha.yawble-team' : opts.save),
    remote: !!opts.remote,
  } as unknown as YawbleApi;
  const w = mount(ExportTeamDialog, { props: { teams: opts.teams ?? TEAMS, selected: opts.selected ?? ['tm1', 'tm2'], api }, attachTo: document.body });
  wrappers.push(w);
  return { w, calls: { all: calls, get starts() { return calls.filter((c) => c.method === 'teams.exportStart'); } }, failing };
}
const wrappers: VueWrapper[] = [];
afterEach(() => { while (wrappers.length) wrappers.pop()!.unmount(); document.body.innerHTML = ''; });
const rowsOf = (w: VueWrapper) => w.findAll('[data-test=export-row]').map((r) => r.attributes('data-state'));
const ALPHA = [team('tm1', 'Alpha')];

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
  it('sums the diagnostics into one line', () => {
    expect(diagnosticsLine(diag())).toBe('Database 1,204 rows, 3 MB · files 3.0 GB');
  });
});

describe('Export team dialog', () => {
  it('shows the diagnostics summary, the profile as a radio and the estimated size', async () => {
    const { w } = mountDialog({ teams: ALPHA, selected: ['tm1'], diagnostics: true });
    await flushPromises();
    expect(w.get('[data-test=export-diagnostics-tm1]').text()).toBe('Database 1,204 rows, 3 MB · files 3.0 GB');
    const radio = w.get('[data-test=export-profile-today]');
    expect(radio.attributes('type')).toBe('radio');
    expect((radio.element as HTMLInputElement).checked).toBe(true);
    expect(w.get('[data-test=export-estimate-tm1]').text()).toBe('about 2.5 GB');
    expect(w.get('[data-test=export-total]').text()).toBe('Estimated size: 2.5 GB');
    expect(w.text()).not.toContain('Include secrets');
  });

  it('with no diagnostics from the core it still opens, with the one profile that exists today and no estimate', async () => {
    const { w } = mountDialog({ teams: ALPHA, selected: ['tm1'] });
    await flushPromises();
    expect(w.findAll('[data-test^=export-profile-]')).toHaveLength(1);
    expect(w.find('[data-test=export-total]').exists()).toBe(false);
    expect(w.find('[data-test=export-diagnostics-tm1]').exists()).toBe(false);
  });

  it('Continue starts one export through the save picker, once; the dialog closes', async () => {
    const { w, calls } = mountDialog({ teams: ALPHA, selected: ['tm1'], diagnostics: true });
    await flushPromises();
    expect(w.find('[data-test=export-folder]').exists()).toBe(false);
    await w.get('[data-test=export-start]').trigger('click');
    await flushPromises();
    expect(calls.starts.map((c) => c.params)).toEqual([{ teamId: 'tm1', path: 'C:\\out\\Alpha.yawble-team' }]);
    expect(w.emitted('exported')).toHaveLength(1);
    expect(w.emitted('close')).toHaveLength(1);
  });

  it('Cancel calls nothing', async () => {
    const { w, calls } = mountDialog({ teams: ALPHA, selected: ['tm1'], diagnostics: true });
    await flushPromises();
    await w.get('[data-test=export-cancel]').trigger('click');
    await flushPromises();
    expect(calls.starts).toHaveLength(0);
    expect(w.emitted('close')).toHaveLength(1);
  });

  it('a cancelled save picker starts nothing and leaves the dialog as it was', async () => {
    const { w, calls } = mountDialog({ teams: ALPHA, selected: ['tm1'], save: null });
    await flushPromises();
    await w.get('[data-test=export-start]').trigger('click');
    await flushPromises();
    expect(calls.starts).toHaveLength(0);
    expect(w.emitted('close')).toBeUndefined();
    expect(w.find('[data-test=export-start]').exists()).toBe(true);
  });

  it('remote view: Continue sends no path and shows the path the core answered; the dialog stays for Close', async () => {
    const { w, calls } = mountDialog({ teams: ALPHA, selected: ['tm1'], remote: true, answerPath: '/data/exports/Alpha.yawble-team' });
    await flushPromises();
    await w.get('[data-test=export-start]').trigger('click');
    await flushPromises();
    expect(calls.starts.map((c) => c.params)).toEqual([{ teamId: 'tm1' }]);
    expect(w.get('[data-test=export-path]').text()).toBe('/data/exports/Alpha.yawble-team');
    expect(w.emitted('close')).toBeUndefined();
    await w.get('[data-test=export-close]').trigger('click');
    expect(w.emitted('close')).toHaveLength(1);
  });

  it('several teams: starts with the selected ticked, needs a folder, names one file per team in it', async () => {
    const { w, calls } = mountDialog();
    expect((w.get('[data-test=export-team-tm1]').element as HTMLInputElement).checked).toBe(true);
    expect((w.get('[data-test=export-team-tm3]').element as HTMLInputElement).checked).toBe(false);
    expect((w.get('[data-test=export-start]').element as HTMLButtonElement).disabled).toBe(true);
    await w.get('[data-test=export-pick]').trigger('click');
    await flushPromises();
    expect((w.get('[data-test=export-folder]').element as HTMLInputElement).value).toBe('C:\\out');
    expect((w.get('[data-test=export-start]').element as HTMLButtonElement).disabled).toBe(false);
    await w.get('[data-test=export-start]').trigger('click');
    await flushPromises();
    expect(calls.starts.map((c) => [c.params.teamId, c.params.path.replace(/\d{4}-\d\d-\d\d/, 'DAY')])).toEqual([
      ['tm1', 'C:\\out\\Alpha-DAY.yawble-team'], ['tm2', 'C:\\out\\Beta-DAY.yawble-team'],
    ]);
    expect(Object.keys(calls.starts[0].params).sort()).toEqual(['path', 'teamId']);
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
    expect(calls.starts.map((c) => c.params.teamId)).toEqual(['tm1', 'tm2', 'tm1']);
    expect(rowsOf(w)).toEqual(['done', 'done']);
    expect(w.find('[data-test=export-retry]').exists()).toBe(false);
    expect(w.emitted('close')).toHaveLength(1);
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
