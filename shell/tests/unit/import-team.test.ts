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

const missingGit: ImportPreviewAnswer = {
  ...base, dependencies: { ready: false, missing: [{ kind: 'toolchain', name: 'git', fix: 'Install Git, then check again.' }] },
};
const allHere: ImportPreviewAnswer = { ...base, dependencies: { ready: true, missing: [] } };
const REFUSAL = 'This computer is missing what the team needs (1: git). Fix it and check again, or go ahead anyway.';
const refusal = () => Object.assign(new Error(`CoreRpcError[dependencies_missing]: ${REFUSAL}`), { code: 'dependencies_missing' });

function mountDialog(preview: (p: any) => ImportPreviewAnswer | Promise<ImportPreviewAnswer>, hold?: (p: any) => Promise<void> | void) {
  const calls: { method: string; params: any }[] = [];
  const api = {
    call: async (method: string, params?: any) => {
      calls.push({ method, params });
      if (method === 'teams.importPreview') return preview(params);
      if (method === 'teams.importCheckPassphrase') {
        if (params.passphrase !== 'right passphrase') throw Object.assign(new Error('The passphrase is wrong, or the secrets were changed.'), { code: 'secrets_wrong_key' });
        return { ok: true };
      }
      if (method === 'teams.importStart') { await hold?.(params); return { opId: 'op1' }; }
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

describe('Import team: sealed secrets', () => {
  const sealed = { ...base, secretsSealed: 4 };
  const open = async (preview: ImportPreviewAnswer) => {
    const a = mountDialog(() => preview);
    await a.w.get('[data-test=import-pick]').trigger('click');
    await flushPromises();
    return a;
  };
  it('shows nothing about secrets when none are sealed, and imports with no passphrase params', async () => {
    const a = await open(base);
    expect(a.w.find('[data-test=import-secrets]').exists()).toBe(false);
    await a.w.get('[data-test=import-apply]').trigger('click');
    await flushPromises();
    expect(a.of('teams.importCheckPassphrase')).toHaveLength(0);
    expect(a.of('teams.importStart')[0].params).toEqual({ path: 'C:\\x\\alpha.yawble-team' });
  });
  it('shows the count, asks for the passphrase (password field), checks it, then imports with it', async () => {
    const a = await open(sealed);
    expect(a.w.get('[data-test=import-secrets-sealed]').text()).toBe('Secrets sealed: 4');
    expect(a.w.get('[data-test=import-passphrase]').attributes('type')).toBe('password');
    expect(applyDisabled(a.w)).toBe(true);
    await a.w.get('[data-test=import-passphrase]').setValue('right passphrase');
    expect(applyDisabled(a.w)).toBe(false);
    await a.w.get('[data-test=import-apply]').trigger('click');
    await flushPromises();
    expect(a.of('teams.importCheckPassphrase')[0].params).toEqual({ path: 'C:\\x\\alpha.yawble-team', passphrase: 'right passphrase' });
    expect(a.of('teams.importStart')[0].params).toEqual({ path: 'C:\\x\\alpha.yawble-team', passphrase: 'right passphrase' });
    expect(a.w.emitted('started')).toHaveLength(1);
  });
  it('a wrong passphrase says so, starts nothing and offers Go on without secrets, which imports withoutSecrets', async () => {
    const a = await open(sealed);
    await a.w.get('[data-test=import-passphrase]').setValue('nope');
    await a.w.get('[data-test=import-apply]').trigger('click');
    await flushPromises();
    expect(a.of('teams.importStart')).toHaveLength(0);
    expect(a.w.get('[data-test=import-wrong-key]').text()).toContain('wrong');
    expect(a.w.get('[data-test=import-wrong-key]').text()).toContain('set again');
    expect(a.w.text()).not.toContain('nope');
    await a.w.get('[data-test=import-without-secrets]').trigger('click');
    await flushPromises();
    expect(a.of('teams.importStart')[0].params).toEqual({ path: 'C:\\x\\alpha.yawble-team', withoutSecrets: true });
    expect(a.w.emitted('started')).toHaveLength(1);
  });
  it('a wrong passphrase can be typed again and then imports', async () => {
    const a = await open(sealed);
    await a.w.get('[data-test=import-passphrase]').setValue('nope');
    await a.w.get('[data-test=import-apply]').trigger('click');
    await flushPromises();
    await a.w.get('[data-test=import-passphrase]').setValue('right passphrase');
    expect(a.w.find('[data-test=import-wrong-key]').exists()).toBe(false);
    await a.w.get('[data-test=import-apply]').trigger('click');
    await flushPromises();
    expect(a.of('teams.importStart')[0].params.passphrase).toBe('right passphrase');
  });
  it('Go ahead anyway and Go on without secrets together: importStart sends goAheadAnyway and withoutSecrets', async () => {
    const a = await open({ ...sealed, dependencies: missingGit.dependencies });
    expect(applyDisabled(a.w)).toBe(true);
    await a.w.get('[data-test=import-passphrase]').setValue('nope');
    await a.w.get('[data-test=dependency-go-ahead]').trigger('click');
    await flushPromises();
    expect(a.of('teams.importStart')).toHaveLength(0);
    await a.w.get('[data-test=import-without-secrets]').trigger('click');
    await flushPromises();
    expect(a.of('teams.importStart')[0].params).toEqual({ path: 'C:\\x\\alpha.yawble-team', goAheadAnyway: true, withoutSecrets: true });
    expect(a.w.emitted('started')).toHaveLength(1);
  });
  it('Go ahead anyway with the right passphrase sends both goAheadAnyway and the passphrase', async () => {
    const a = await open({ ...sealed, dependencies: missingGit.dependencies });
    await a.w.get('[data-test=import-passphrase]').setValue('right passphrase');
    await a.w.get('[data-test=dependency-go-ahead]').trigger('click');
    await flushPromises();
    expect(a.of('teams.importStart')[0].params).toEqual({ path: 'C:\\x\\alpha.yawble-team', goAheadAnyway: true, passphrase: 'right passphrase' });
  });
});

describe('Import team', () => {
  it('shows the package profile and parts; a legacy package (everything, no parts) reads Everything', async () => {
    const a = mountDialog(() => ({ ...base, profile: 'essentials', parts: [{ key: 'transcripts', days: 30, files: [] }, { key: 'logs', days: null, files: [] }, { key: 'homeFiles', days: null, files: ['members/Ann/home/big.bin'] }] }));
    await a.w.get('[data-test=import-pick]').trigger('click');
    await flushPromises();
    expect(a.w.get('[data-test=import-profile]').text()).toBe('Package: Essentials, with transcripts (last 30 days), logs and 1 large home file');
    const b = mountDialog(() => ({ ...base, profile: 'essentials', parts: [] }));
    await b.w.get('[data-test=import-pick]').trigger('click');
    await flushPromises();
    expect(b.w.get('[data-test=import-profile]').text()).toBe('Package: Essentials');
    const c = mountDialog(() => ({ ...base, profile: 'everything', parts: [] }));
    await c.w.get('[data-test=import-pick]').trigger('click');
    await flushPromises();
    expect(c.w.get('[data-test=import-profile]').text()).toBe('Package: Everything');
  });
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
    expect(of('teams.importStart')[0].params).toEqual({ path: 'C:\\x\\alpha.yawble-team' });
    expect(w.emitted('close')).toHaveLength(1);
  });

  it('starts the import in the background (teams.importStart), closes at once and shows no progress of its own', async () => {
    let release: () => void = () => {};
    const { w, of } = mountDialog(() => base, () => new Promise<void>((r) => { release = r; }));
    await w.get('[data-test=import-pick]').trigger('click');
    await flushPromises();
    await w.get('[data-test=import-apply]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=import-progress]').exists()).toBe(false);
    expect(w.emitted('close')).toBeUndefined();
    release();
    await flushPromises();
    expect(of('teams.importStart')).toHaveLength(1);
    expect(w.emitted('close')).toHaveLength(1);
    expect(w.emitted('started')).toHaveLength(1);
  });

  it('a refused start (busy) is shown inside the dialog, which stays open', async () => {
    const { w } = mountDialog(() => base, () => { throw new Error('An import is already running for this team.'); });
    await w.get('[data-test=import-pick]').trigger('click');
    await flushPromises();
    await w.get('[data-test=import-apply]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=import-failure]').text()).toBe('An import is already running for this team.');
    expect(w.emitted('close')).toBeUndefined();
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
    expect(of('teams.importStart')[0].params).toEqual({ path: 'C:\\x\\alpha.yawble-team', name: 'Beta' });
  });

  it('a team that is already here is blocked with no name to choose', async () => {
    const { w, of } = mountDialog(() => already);
    await w.get('[data-test=import-pick]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=import-blocking]').text()).toBe('This team is already on this computer.');
    expect(w.find('[data-test=import-name]').exists()).toBe(false);
    expect(applyDisabled(w)).toBe(true);
    expect(of('teams.importStart')).toEqual([]);
  });
});

describe('Import team: what this computer is missing', () => {
  const pickIn = async (w: VueWrapper) => { await w.get('[data-test=import-pick]').trigger('click'); await flushPromises(); };
  const held = (w: VueWrapper, t: string) => (w.get(`[data-test=${t}]`).element as HTMLButtonElement).disabled;

  it('lists each missing thing with its fix and holds Import while something is missing', async () => {
    const { w } = mountDialog(() => missingGit);
    await pickIn(w);
    const items = w.findAll('[data-test=dependency-item]');
    expect(items).toHaveLength(1);
    expect(items[0].get('[data-test=dependency-name]').text()).toBe('git');
    expect(items[0].get('[data-test=dependency-fix]').text()).toBe('Install Git, then check again.');
    expect(held(w, 'dependency-recheck')).toBe(false);
    expect(held(w, 'dependency-go-ahead')).toBe(false);
    expect(applyDisabled(w)).toBe(true);
  });

  it('Check again asks the preview again and clears the list once all is there', async () => {
    let answer = missingGit;
    const { w, of } = mountDialog(() => answer);
    await pickIn(w);
    expect(w.findAll('[data-test=dependency-item]')).toHaveLength(1);
    answer = allHere;
    await w.get('[data-test=dependency-recheck]').trigger('click');
    await flushPromises();
    expect(of('teams.importPreview')).toHaveLength(2);
    expect(w.findAll('[data-test=dependency-item]')).toHaveLength(0);
    expect(w.find('[data-test=dependency-go-ahead]').exists()).toBe(false);
    expect(w.get('[data-test=dependency-ready]').text()).toContain('Everything the team needs');
    expect(applyDisabled(w)).toBe(false);
    await w.get('[data-test=import-apply]').trigger('click');
    await flushPromises();
    expect(of('teams.importStart')[0].params).toEqual({ path: 'C:\\x\\alpha.yawble-team' });
  });

  it('holds both buttons while Check again or the start is in flight', async () => {
    let releasePreview: () => void = () => {};
    let slow = false;
    let releaseStart: () => void = () => {};
    const { w } = mountDialog(
      () => (slow ? new Promise<ImportPreviewAnswer>((r) => { releasePreview = () => r(missingGit); }) : missingGit),
      () => new Promise<void>((r) => { releaseStart = r; }),
    );
    await pickIn(w);
    slow = true;
    await w.get('[data-test=dependency-recheck]').trigger('click');
    await flushPromises();
    expect(held(w, 'dependency-recheck')).toBe(true);
    expect(held(w, 'dependency-go-ahead')).toBe(true);
    releasePreview();
    await flushPromises();
    expect(held(w, 'dependency-go-ahead')).toBe(false);
    await w.get('[data-test=dependency-go-ahead]').trigger('click');
    await flushPromises();
    expect(held(w, 'dependency-recheck')).toBe(true);
    expect(held(w, 'dependency-go-ahead')).toBe(true);
    releaseStart();
    await flushPromises();
    expect(w.emitted('close')).toHaveLength(1);
  });

  it('Go ahead anyway starts the import with goAheadAnyway: true, and the chosen name', async () => {
    const { w, of } = mountDialog((p) => (p.name === 'Beta' ? { ...missingGit, finalName: 'Beta' } : { ...clash, dependencies: missingGit.dependencies }));
    await pickIn(w);
    expect(held(w, 'dependency-go-ahead')).toBe(true); // the taken name still blocks
    await w.get('[data-test=import-name]').setValue('Beta');
    await settle();
    await w.get('[data-test=dependency-go-ahead]').trigger('click');
    await flushPromises();
    expect(of('teams.importStart')[0].params).toEqual({ path: 'C:\\x\\alpha.yawble-team', name: 'Beta', goAheadAnyway: true });
    expect(w.emitted('started')).toHaveLength(1);
    expect(w.emitted('close')).toHaveLength(1);
  });

  it('a ready computer shows no list and Import sends no goAheadAnyway key', async () => {
    const { w, of } = mountDialog(() => allHere);
    await pickIn(w);
    expect(w.find('[data-test=dependency-list]').exists()).toBe(false);
    await w.get('[data-test=import-apply]').trigger('click');
    await flushPromises();
    expect(of('teams.importStart')[0].params).toEqual({ path: 'C:\\x\\alpha.yawble-team' });
    expect('goAheadAnyway' in of('teams.importStart')[0].params).toBe(false);
  });

  it('a dependencies_missing refusal is shown in plain words with the list and both buttons, and the dialog stays open', async () => {
    let answer = allHere;
    const { w, of } = mountDialog(() => answer, (p) => { if (!p.goAheadAnyway) { answer = missingGit; throw refusal(); } });
    await pickIn(w);
    await w.get('[data-test=import-apply]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=import-dependencies-refused]').text()).toBe(REFUSAL);
    expect(w.find('[data-test=import-failure]').exists()).toBe(false);
    expect(of('teams.importPreview')).toHaveLength(2);
    expect(w.findAll('[data-test=dependency-item]')).toHaveLength(1);
    expect(w.find('[data-test=dependency-recheck]').exists()).toBe(true);
    expect(w.emitted('close')).toBeUndefined();
    await w.get('[data-test=dependency-go-ahead]').trigger('click');
    await flushPromises();
    expect(of('teams.importStart').at(-1)!.params).toEqual({ path: 'C:\\x\\alpha.yawble-team', goAheadAnyway: true });
    expect(w.emitted('close')).toHaveLength(1);
  });

  it('Check again clears the refusal', async () => {
    let answer = allHere;
    const { w } = mountDialog(() => answer, () => { answer = missingGit; throw refusal(); });
    await pickIn(w);
    await w.get('[data-test=import-apply]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=import-dependencies-refused]').exists()).toBe(true);
    answer = allHere;
    await w.get('[data-test=dependency-recheck]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=import-dependencies-refused]').exists()).toBe(false);
    expect(w.findAll('[data-test=dependency-item]')).toHaveLength(0);
  });

  it('an older core (no dependencies, or null) shows nothing and imports as before', async () => {
    for (const answer of [base, { ...base, dependencies: null }]) {
      const { w, of } = mountDialog(() => answer);
      await pickIn(w);
      expect(w.find('[data-test=dependency-list]').exists()).toBe(false);
      expect(applyDisabled(w)).toBe(false);
      await w.get('[data-test=import-apply]').trigger('click');
      await flushPromises();
      expect(of('teams.importStart')[0].params).toEqual({ path: 'C:\\x\\alpha.yawble-team' });
    }
  });
});
