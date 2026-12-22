// @vitest-environment happy-dom
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import ExportTeamDialog from '../../src/renderer/src/components/ExportTeamDialog.vue';
import Sidebar from '../../src/renderer/src/components/Sidebar.vue';
import { diagnosticsLine, estimateText, exportFilePath, exportSummary, leftOutLine, safePart } from '../../src/renderer/src/exportTeams';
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
  members: [], profiles: [{ key: 'essentials', label: 'Essentials', includes: ['board', 'files'], estimateBytes: 2.5 * 1024 ** 3 }],
  parts: [
    { key: 'closedDeliverables', label: 'Closed deliverables', hasDays: true, estimateBytes: 1024 ** 2 },
    { key: 'transcripts', label: 'Transcripts', hasDays: true, estimateBytes: 3 * 1024 ** 2 },
    { key: 'logs', label: 'Logs', hasDays: true, estimateBytes: 2 * 1024 ** 2 },
    { key: 'homeFiles', label: 'Large files in member homes', hasDays: false, estimateBytes: 0 },
  ],
  homeFiles: [{ member: 'Ann', path: 'members/Ann/home/big.bin', bytes: 50 * 1024 ** 2 }, { member: 'Bob', path: 'members/Bob/home/data.db', bytes: 20 * 1024 ** 2 }],
  ...over,
});

function mountDialog(opts: { fail?: Set<string>; selected?: string[]; teams?: TeamSummary[]; remote?: boolean; save?: string | null; diagnostics?: boolean; answerPath?: string; estimate?: (p: any) => number } = {}) {
  const calls: { method: string; params: any }[] = [];
  const failing = opts.fail ?? new Set<string>();
  const api = {
    call: async (method: string, params?: any) => {
      calls.push({ method, params });
      if (method === 'teams.dataDiagnostics') { if (opts.diagnostics) return diag({ teamId: params.teamId }); throw new Error('no diagnostics'); }
      if (method === 'teams.exportEstimate') { if (opts.estimate) return { bytes: opts.estimate(params), files: 0, leftOut: [] }; throw new Error('no estimate'); }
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
  return { w, calls: { all: calls, get starts() { return calls.filter((c) => c.method === 'teams.exportStart'); }, get estimates() { return calls.filter((c) => c.method === 'teams.exportEstimate'); } }, failing };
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
    expect(diagnosticsLine(diag())).toBe('Database 1,204 rows, 3 MB\u00a0· files 3.0 GB');
  });
  it('0 bytes reads "0 bytes", never "1 KB"; a non-empty size under 1 KB is 1 KB; the KB/MB/GB steps', () => {
    expect(estimateText(0)).toBe('0 bytes');
    expect(estimateText(1)).toBe('about 1 KB');
    expect(estimateText(1023)).toBe('about 1 KB');
    expect(estimateText(1024)).toBe('about 1 KB');
    expect(estimateText(1024 ** 2)).toBe('about 1 MB');
    expect(estimateText(1024 ** 3)).toBe('about 1.0 GB');
    expect(estimateText(-1)).toBe('');
    expect(estimateText(undefined)).toBe('');
    expect(diagnosticsLine(diag({ groups: [{ key: 'board', label: 'Board', rows: 0, bytes: 0 }], files: [] }))).toBe('Database 0 rows, 0 bytes\u00a0· files 0 bytes');
    expect(leftOutLine({ rule: 'tool caches', count: 0, bytes: 0 })).toBe('Tool caches left out: 0 files, 0 bytes.');
  });
});

describe('Export team dialog', () => {
  it('shows the diagnostics summary, the profile as a radio and the estimated size', async () => {
    const { w } = mountDialog({ teams: ALPHA, selected: ['tm1'], diagnostics: true });
    await flushPromises();
    expect(w.get('[data-test=export-diagnostics-tm1]').text()).toBe('Database 1,204 rows, 3 MB\u00a0· files 3.0 GB');
    const radio = w.get('[data-test=export-profile-essentials]');
    expect(radio.attributes('type')).toBe('radio');
    expect((radio.element as HTMLInputElement).checked).toBe(true);
    expect(w.get('[data-test=export-total]').text()).toBe('Estimated size: 2.5 GB');
    // The team line is the name and the counts as separate elements; the size is shown once, in the total.
    const li = w.get('[data-test=export-diagnostics] li');
    expect(li.findAll('strong.team-name, label.team-name')).toHaveLength(1);
    expect(li.get('.team-counts').element.parentElement).toBe(li.element);
    expect(li.text()).not.toContain('2.5 GB');
    expect(w.find('[data-test=export-estimate-tm1]').exists()).toBe(false);
    expect(w.text().match(/2\.5 GB/g)).toHaveLength(1);
    // Secrets are off by default: nothing asked for, no passphrase fields.
    expect((w.get('[data-test=export-include-secrets]').element as HTMLInputElement).checked).toBe(false);
    expect(w.find('[data-test=export-passphrase]').exists()).toBe(false);
  });

  it('Include secrets: passphrase fields (password type) gate Continue until both match and are 12+ characters', async () => {
    const { w, calls } = mountDialog({ teams: ALPHA, selected: ['tm1'], diagnostics: true, estimate: () => 5 });
    await flushPromises();
    const start = () => (w.get('[data-test=export-start]').element as HTMLButtonElement).disabled;
    expect(start()).toBe(false);
    await w.get('[data-test=export-include-secrets]').setValue(true);
    expect(w.get('[data-test=export-passphrase]').attributes('type')).toBe('password');
    expect(w.get('[data-test=export-passphrase-confirm]').attributes('type')).toBe('password');
    expect(w.get('[data-test=export-passphrase-rule]').text()).toContain('At least 12 characters');
    expect(start()).toBe(true);
    await w.get('[data-test=export-passphrase]').setValue('short');
    await w.get('[data-test=export-passphrase-confirm]').setValue('short');
    expect(start()).toBe(true);
    await w.get('[data-test=export-passphrase]').setValue('twelve chars!');
    await w.get('[data-test=export-passphrase-confirm]').setValue('twelve chars?');
    expect(start()).toBe(true);
    expect(w.find('[data-test=export-passphrase-mismatch]').exists()).toBe(true);
    await w.get('[data-test=export-passphrase-confirm]').setValue('twelve chars!');
    expect(w.find('[data-test=export-passphrase-mismatch]').exists()).toBe(false);
    expect(start()).toBe(false);
    await new Promise((r) => setTimeout(r, 300));
    await w.get('[data-test=export-start]').trigger('click');
    await flushPromises();
    expect(calls.starts.map((c) => c.params)).toEqual([{ teamId: 'tm1', profile: 'essentials', includeSecrets: true, passphrase: 'twelve chars!', path: 'C:\\out\\Alpha.yawble-team' }]);
    // The estimate is told the choice but never the passphrase.
    expect(calls.estimates.length).toBeGreaterThan(0);
    expect(calls.estimates.every((c) => !('passphrase' in c.params))).toBe(true);
    expect(calls.estimates.some((c) => c.params.includeSecrets === true)).toBe(true);
  });

  it('unticking Include secrets sends no passphrase and empties the fields', async () => {
    const { w, calls } = mountDialog({ teams: ALPHA, selected: ['tm1'], diagnostics: true });
    await flushPromises();
    await w.get('[data-test=export-include-secrets]').setValue(true);
    await w.get('[data-test=export-passphrase]').setValue('twelve chars!');
    await w.get('[data-test=export-passphrase-confirm]').setValue('twelve chars!');
    await w.get('[data-test=export-include-secrets]').setValue(false);
    await w.get('[data-test=export-include-secrets]').setValue(true);
    expect((w.get('[data-test=export-passphrase]').element as HTMLInputElement).value).toBe('');
    await w.get('[data-test=export-include-secrets]').setValue(false);
    await w.get('[data-test=export-start]').trigger('click');
    await flushPromises();
    expect(calls.starts[0].params).toEqual({ teamId: 'tm1', profile: 'essentials', path: 'C:\\out\\Alpha.yawble-team' });
  });

  it('with no diagnostics from the core it still opens, with the Essentials profile alone and no estimate', async () => {
    const { w } = mountDialog({ teams: ALPHA, selected: ['tm1'] });
    await flushPromises();
    expect(w.findAll('[data-test^=export-profile-]')).toHaveLength(1);
    expect(w.find('[data-test=export-total]').exists()).toBe(false);
    expect(w.find('[data-test=export-diagnostics-tm1]').exists()).toBe(false);
  });

  it('Continue starts one export through the save picker, once; the dialog stays open until Close', async () => {
    const { w, calls } = mountDialog({ teams: ALPHA, selected: ['tm1'], diagnostics: true });
    await flushPromises();
    expect(w.find('[data-test=export-folder]').exists()).toBe(false);
    await w.get('[data-test=export-start]').trigger('click');
    await flushPromises();
    expect(calls.starts.map((c) => c.params)).toEqual([{ teamId: 'tm1', profile: 'essentials', path: 'C:\\out\\Alpha.yawble-team' }]);
    expect(w.emitted('exported')).toHaveLength(1);
    expect(w.emitted('close')).toBeUndefined();
    await w.get('[data-test=export-close]').trigger('click');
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
    expect(calls.starts.map((c) => c.params)).toEqual([{ teamId: 'tm1', profile: 'essentials' }]);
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
    expect(Object.keys(calls.starts[0].params).sort()).toEqual(['path', 'profile', 'teamId']);
    expect(rowsOf(w)).toEqual(['done', 'done']);
    expect(w.emitted('close')).toBeUndefined();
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
    expect(w.get('[data-test=export-summary]').text()).toBe('2 started');
    expect(w.emitted('close')).toBeUndefined();
  });
});
describe('Export team dialog: optional parts', () => {
  const tick = async (w: VueWrapper, test: string) => { await w.get(`[data-test="${test}"]`).setValue(true); await flushPromises(); };
  const days = async (w: VueWrapper, key: string, v: string) => { await w.get(`[data-test=export-days-${key}]`).setValue(v); await flushPromises(); };
  const open = async (opts: Parameters<typeof mountDialog>[0] = {}) => {
    const m = mountDialog({ teams: ALPHA, selected: ['tm1'], diagnostics: true, ...opts });
    await flushPromises();
    return m;
  };

  it('lists one checkbox per part, a days box where the part has days, and the home files one by one, all unticked', async () => {
    const { w } = await open();
    expect(w.findAll('[data-test^=export-part-row-]').map((r) => r.attributes('data-test'))).toEqual(['export-part-row-closedDeliverables', 'export-part-row-transcripts', 'export-part-row-logs']);
    for (const k of ['closedDeliverables', 'transcripts', 'logs']) {
      expect((w.get(`[data-test=export-part-${k}]`).element as HTMLInputElement).checked).toBe(false);
      expect((w.get(`[data-test=export-days-${k}]`).element as HTMLInputElement).disabled).toBe(true);
    }
    const files = w.findAll('[data-test^="export-home-tm1-"]');
    expect(files.map((f) => f.attributes('data-test'))).toEqual(['export-home-tm1-members/Ann/home/big.bin', 'export-home-tm1-members/Bob/home/data.db']);
    expect(files.every((f) => !(f.element as HTMLInputElement).checked)).toBe(true);
    expect(w.get('[data-test=export-home-files]').text()).toContain('50 MB');
  });

  it('the days box always reads "last [N] days": empty shows "last [all] days", a number "last [14] days"; each home file is a path and one meta line', async () => {
    const { w } = await open();
    const row = w.get('[data-test=export-part-row-transcripts]');
    const box = () => row.get('[data-test=export-days-transcripts]');
    // The label around the box: "last", the box, "days", in that order, whether the box is empty or not.
    const words = () => row.get('.days').text().split(/\s+/);
    expect(words()).toEqual(['last', 'days']);
    expect(box().attributes('placeholder')).toBe('all');
    expect(row.get('[data-test=export-days-last]').element.nextElementSibling).toBe(box().element);
    await tick(w, 'export-part-transcripts');
    await days(w, 'transcripts', '14');
    expect(words()).toEqual(['last', 'days']);
    expect((box().element as HTMLInputElement).value).toBe('14');
    await days(w, 'transcripts', '  ');
    expect(words()).toEqual(['last', 'days']);
    expect(row.get('[data-test=export-days-last]').text()).toBe('last');
    const files = w.findAll('.home-file');
    expect(files).toHaveLength(2);
    for (const f of files) {
      expect(f.findAll('.home-path')).toHaveLength(1);
      expect(f.get('.home-meta').text()).toMatch(/^\S+\u00a0· \d/);
    }
    for (const r of w.findAll('[data-test^=export-part-row-]')) expect(r.findAll('.part-label')).toHaveLength(1);
  });

  it('phone layout (375 px): no wrapped line starts with "·": each separator is glued to the text before it', async () => {
    // The phone rules: the part's name takes the whole first line, the days box wraps to the second.
    const src = readFileSync(resolve(__dirname, '../../src/renderer/src/components/ExportTeamDialog.vue'), 'utf8').replace(/\r\n/g, '\n');
    const phone = /@media \(max-width: (\d+)px\) \{([\s\S]*?)\n\}/.exec(src);
    expect(Number(phone![1])).toBeGreaterThanOrEqual(375);
    expect(phone![2]).toMatch(/\.part-label \{[^}]*flex-basis: 100%/);
    const { w } = await open();
    await w.get('[data-test=export-include-secrets]').setValue(true);
    for (const row of w.findAll('[data-test^=export-part-row-]')) {
      // A line in the wrapping row starts at a flex item: none of them starts with the separator.
      for (const item of Array.from(row.element.children)) expect((item.textContent ?? '').trim()).not.toMatch(/^·/);
      // The size sits inside the name's label, right after the name, with a no-break space and no wrap of its own.
      const size = row.get('.part-size');
      expect(size.element.parentElement!.classList.contains('part-label')).toBe(true);
      expect(size.element.textContent).toMatch(/^\u00a0· \d+ (KB|MB|GB)$/);
      expect((size.element.previousSibling?.textContent ?? '')).toMatch(/\S$/);
    }
    expect(src).toMatch(/\.part-size \{[^}]*white-space: nowrap/);
    const transcripts = w.get('[data-test=export-part-row-transcripts]');
    expect(transcripts.get('.part-label').text()).toBe('Transcripts\u00a0· 3 MB');
    expect(transcripts.get('.days').text().split(/\s+/)).toEqual(['last', 'days']);
    // Everywhere in the dialog a "·" follows a no-break space: a line can break after it, never before it.
    const text = w.get('[data-test=export-teams]').element.textContent ?? '';
    expect(text).toContain('·');
    for (let i = text.indexOf('·'); i >= 0; i = text.indexOf('·', i + 1)) expect(text[i - 1]).toBe('\u00a0');
  });

  it('the default sends essentials and no parts', async () => {
    const { w, calls } = await open();
    await w.get('[data-test=export-start]').trigger('click');
    await flushPromises();
    expect(calls.starts[0].params).toEqual({ teamId: 'tm1', profile: 'essentials', path: 'C:\\out\\Alpha.yawble-team' });
  });

  it('each ticked part sends its key and days; an empty box is all (null); a part without days sends null', async () => {
    const { w, calls } = await open();
    await tick(w, 'export-part-closedDeliverables');
    await tick(w, 'export-part-transcripts');
    await days(w, 'transcripts', ' 30 ');
    await tick(w, 'export-part-logs');
    await w.get('[data-test=export-start]').trigger('click');
    await flushPromises();
    expect(calls.starts[0].params.parts).toEqual([
      { key: 'closedDeliverables', days: null, files: [] }, { key: 'transcripts', days: 30, files: [] }, { key: 'logs', days: null, files: [] },
    ]);
  });

  it('an unticked part sends nothing even with days typed; home files go only when ticked, as one homeFiles part', async () => {
    const { w, calls } = await open();
    await w.get('[data-test=export-part-logs]').setValue(true);
    await days(w, 'logs', '7');
    await w.get('[data-test=export-part-logs]').setValue(false);
    await tick(w, 'export-home-tm1-members/Bob/home/data.db');
    await w.get('[data-test=export-start]').trigger('click');
    await flushPromises();
    expect(calls.starts[0].params.parts).toEqual([{ key: 'homeFiles', days: null, files: ['members/Bob/home/data.db'] }]);
  });

  it('days that are not 1 to 36500 block Continue with a reason', async () => {
    const { w } = await open();
    await tick(w, 'export-part-logs');
    for (const bad of ['0', '36501', '1.5', 'x', '-3']) {
      await days(w, 'logs', bad);
      expect((w.get('[data-test=export-start]').element as HTMLButtonElement).disabled).toBe(true);
      expect(w.get('[data-test=export-days-error-logs]').text()).toContain('1 to 36500');
    }
    await days(w, 'logs', '36500');
    expect((w.get('[data-test=export-start]').element as HTMLButtonElement).disabled).toBe(false);
    expect(w.find('[data-test=export-days-error-logs]').exists()).toBe(false);
  });

  it('the estimate is asked again with the profile and parts chosen, and shown', async () => {
    const { w, calls } = await open({ estimate: (p) => (p.parts?.length ? 9 * 1024 ** 2 : 5 * 1024 ** 2) });
    expect(calls.estimates[0].params).toEqual({ teamId: 'tm1', profile: 'essentials' });
    expect(w.get('[data-test=export-total]').text()).toBe('Estimated size: 5 MB');
    await tick(w, 'export-part-transcripts');
    await days(w, 'transcripts', '14');
    await new Promise((r) => setTimeout(r, 400));
    await flushPromises();
    expect(calls.estimates.at(-1)!.params).toEqual({ teamId: 'tm1', profile: 'essentials', parts: [{ key: 'transcripts', days: 14, files: [] }] });
    expect(w.get('[data-test=export-total]').text()).toBe('Estimated size: 9 MB');
  });

  it('several teams: home files are listed per team and only the ticked team sends them', async () => {
    const { w, calls } = mountDialog({ diagnostics: true, selected: ['tm1', 'tm2'] });
    await flushPromises();
    await tick(w, 'export-home-tm2-members/Ann/home/big.bin');
    await w.get('[data-test=export-pick]').trigger('click');
    await flushPromises();
    await w.get('[data-test=export-start]').trigger('click');
    await flushPromises();
    expect(calls.starts.map((c) => [c.params.teamId, c.params.parts])).toEqual([['tm1', undefined], ['tm2', [{ key: 'homeFiles', days: null, files: ['members/Ann/home/big.bin'] }]]]);
  });

  it('an older core without parts shows no part boxes and still sends essentials', async () => {
    const old = mountDialog({ teams: ALPHA, selected: ['tm1'] });
    await flushPromises();
    expect(old.w.find('[data-test=export-parts]').exists()).toBe(false);
    expect(old.w.find('[data-test=export-home-files]').exists()).toBe(false);
    await old.w.get('[data-test=export-start]').trigger('click');
    await flushPromises();
    expect(old.calls.starts[0].params).toEqual({ teamId: 'tm1', profile: 'essentials', path: 'C:\\out\\Alpha.yawble-team' });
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
