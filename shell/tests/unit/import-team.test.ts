// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import ImportTeamDialog from '../../src/renderer/src/components/ImportTeamDialog.vue';
import type { ImportPreviewAnswer } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// Import team: the preview, a name that clashes (blocking, a suggested new name, checked again as it is typed), and the
// import. A scripted fake core; no file is read.
const TEAM = { uid: '0193', key: 'ALP', name: 'Alpha' };
const base: ImportPreviewAnswer = {
  canImport: true, team: TEAM, finalName: 'Alpha', suggestedName: null, issues: [],
  counts: { cards: 3, deliverables: 2, runs: 5, documents: 1 }, repos: [{ name: 'repo', role: 'team', remoteUrl: 'https://example.test/a.git' }],
  secrets: [], notCarried: ['connections'], exportedAt: null, bytes: 10,
};
const clash: ImportPreviewAnswer = {
  ...base, canImport: false, finalName: 'Alpha', suggestedName: 'Alpha (2)',
  issues: [{ code: 'name_taken', message: "There is already a team named 'Alpha' on this computer.", blocking: true }],
};
const already: ImportPreviewAnswer = {
  ...base, canImport: false, issues: [{ code: 'already_here', message: 'This team is already on this computer.', blocking: true }],
};

function mountDialog(preview: (p: any) => ImportPreviewAnswer, progress?: () => any, hold?: () => Promise<void>) {
  const calls: { method: string; params: any }[] = [];
  const api = {
    call: async (method: string, params?: any) => {
      if (method !== 'teams.packageProgress') calls.push({ method, params });
      if (method === 'teams.importPreview') return preview(params);
      if (method === 'teams.packageProgress') return progress?.() ?? { op: null, step: null, percent: 0, running: false };
      if (method === 'teams.importApply') await hold?.();
      if (method === 'teams.importApply') return { teamId: 9, name: params.name ?? 'Alpha', key: 'ALP', needs: ['Enter the value of TOKEN again'] };
      throw new Error(`unexpected ${method}`);
    },
    onEvent: () => () => {},
    pickFile: async () => 'C:\\x\\alpha.yawble-team',
  } as unknown as YawbleApi;
  const w = mount(ImportTeamDialog, { props: { api }, attachTo: document.body });
  wrappers.push(w);
  return { w, of: (m: string) => calls.filter((c) => c.method === m) };
}

const wrappers: VueWrapper[] = [];
afterEach(() => { while (wrappers.length) wrappers.pop()!.unmount(); document.body.innerHTML = ''; });
const settle = async (ms = 300) => { await new Promise((r) => setTimeout(r, ms)); await flushPromises(); };
const applyDisabled = (w: VueWrapper) => (w.get('[data-test=import-apply]').element as HTMLButtonElement).disabled;

describe('Import team', () => {
  it('shows one line per left-out rule with its count and size, and none when leftOut is missing', async () => {
    const withRules = { ...base, leftOut: [{ rule: 'tool caches', count: 12345, bytes: 3.2 * 1024 ** 3 }, { rule: 'build output', count: 1, bytes: 5 * 1024 ** 2 }] };
    const a = mountDialog(() => withRules);
    await a.w.get('[data-test=import-pick]').trigger('click');
    await flushPromises();
    const lines = a.w.findAll('[data-test=import-left-out]').map((l) => l.text());
    expect(lines).toEqual(['Tool caches left out: 12,345 files, 3.2 GB.', 'Build output left out: 1 file, 5 MB.']);
    expect(a.w.get('[data-test=import-not-carried]').text()).toContain('connections');
    const b = mountDialog(() => base);
    await b.w.get('[data-test=import-pick]').trigger('click');
    await flushPromises();
    expect(b.w.findAll('[data-test=import-left-out]').length).toBe(0);
  });

  it('shows what the file holds and imports it when nothing blocks', async () => {
    const { w, of } = mountDialog(() => base);
    expect(applyDisabled(w)).toBe(true);
    await w.get('[data-test=import-pick]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=import-summary]').text()).toContain('Alpha');
    expect(w.get('[data-test=import-summary]').text()).toContain('3 cards');
    expect(w.get('[data-test=import-repo]').text()).toContain('https://example.test/a.git');
    expect(w.find('[data-test=import-name]').exists()).toBe(false);
    expect(applyDisabled(w)).toBe(false);
    await w.get('[data-test=import-apply]').trigger('click');
    await flushPromises();
    expect(of('teams.importApply')[0].params).toEqual({ path: 'C:\\x\\alpha.yawble-team' });
    expect(w.get('[data-test=import-needs]').text()).toContain('TOKEN');
  });

  it('shows the step and a bar from the core progress while it imports', async () => {
    let release: () => void = () => {};
    let now: any = { op: 'import', step: 'checking', percent: 10, running: true };
    const { w } = mountDialog(() => base, () => now, () => new Promise<void>((r) => { release = r; }));
    await w.get('[data-test=import-pick]').trigger('click');
    await flushPromises();
    await w.get('[data-test=import-apply]').trigger('click');
    await new Promise((r) => setTimeout(r, 100));
    await flushPromises();
    expect(w.get('[data-test=import-step]').text()).toBe('Checking the file…');
    now = { op: 'import', step: 'files', percent: 55, running: true };
    await new Promise((r) => setTimeout(r, 500));
    await flushPromises();
    expect((w.get('[data-test=import-bar]').element as HTMLProgressElement).value).toBe(55);
    release();
    await flushPromises();
    expect(w.find('[data-test=import-progress]').exists()).toBe(false);
  });

  it('a name that clashes blocks Import, prefills a free name and checks each typed name again', async () => {
    const { w, of } = mountDialog((p) => (p.name === 'Alpha (2)' || p.name === 'Beta' ? { ...base, finalName: p.name } : clash));
    await w.get('[data-test=import-pick]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=import-blocking]').text()).toContain("There is already a team named 'Alpha'");
    expect((w.get('[data-test=import-name]').element as HTMLInputElement).value).toBe('Alpha (2)');
    expect(applyDisabled(w)).toBe(true);

    await w.get('[data-test=import-name]').setValue('Alpha (2)');
    await settle();
    expect(of('teams.importPreview').at(-1)!.params).toEqual({ path: 'C:\\x\\alpha.yawble-team', name: 'Alpha (2)' });
    expect(applyDisabled(w)).toBe(false);

    await w.get('[data-test=import-name]').setValue('Alpha');
    await settle();
    expect(applyDisabled(w)).toBe(true);

    await w.get('[data-test=import-name]').setValue('Beta');
    await settle();
    await w.get('[data-test=import-apply]').trigger('click');
    await flushPromises();
    expect(of('teams.importApply')[0].params).toEqual({ path: 'C:\\x\\alpha.yawble-team', name: 'Beta' });
  });

  it('a team that is already here is blocked with no name to choose', async () => {
    const { w, of } = mountDialog(() => already);
    await w.get('[data-test=import-pick]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=import-blocking]').text()).toBe('This team is already on this computer.');
    expect(w.find('[data-test=import-name]').exists()).toBe(false);
    expect(applyDisabled(w)).toBe(true);
    expect(of('teams.importApply')).toEqual([]);
  });
});
