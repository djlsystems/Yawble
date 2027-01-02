// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it, vi } from 'vitest';
import ImportTeamDialog from '../../src/renderer/src/components/ImportTeamDialog.vue';
import type { ImportPreviewAnswer } from '../../src/shared/coreTypes';
import { scopedCss } from './scoped-css';
import type { YawbleApi } from '../../src/shared/ipc';

// Import team: the preview, a name that clashes (blocking, a suggested new name, checked again as it is typed), and the
// import. A scripted fake core; no file is read.
const TEAM = { uid: '0193', key: 'ALP', name: 'Alpha' };
const base: ImportPreviewAnswer = {
  canImport: true, team: TEAM, finalName: 'Alpha', suggestedName: null, issues: [],
  counts: { cards: 3, deliverables: 2, runs: 5, documents: 1 }, repos: [{ name: 'repo', role: 'team', remoteUrl: 'https://example.test/a.git' }],
  secrets: [], notCarried: [{ key: 'connections', label: 'Connections', why: 'Sign in again on this computer.', count: 2 }], exportedAt: null, bytes: 10,
  copyAvailable: false, asCopy: false, finalKey: 'ALP', suggestedKey: null,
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
    expect(a.w.get('[data-test=import-not-carried]').text()).toContain('Connections');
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
  it('a name that clashes says why, prefills a free name and checks each typed name again', async () => {
    const { w, of } = mountDialog((p) => (p.name === 'Alpha (2)' || p.name === 'Beta' ? { ...base, finalName: p.name } : clash));
    await w.get('[data-test=import-pick]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=import-blocking]').exists()).toBe(false);
    expect(w.get('[data-test=import-name-why]').text()).toContain("There is already a team named 'Alpha'");

    await w.get('[data-test=import-name]').setValue('Alpha');
    expect(applyDisabled(w)).toBe(true); // held from the first letter, before the core has answered
    await settle();
    expect(of('teams.importPreview').at(-1)!.params).toEqual({ path: 'C:\\x\\alpha.yawble-team', name: 'Alpha' });
    expect((w.get('[data-test=import-name]').element as HTMLInputElement).value).toBe('Alpha');
    expect(w.get('[data-test=import-blocking]').text()).toContain("There is already a team named 'Alpha'");
    expect(w.find('[data-test=import-name-why]').exists()).toBe(false);
    expect(applyDisabled(w)).toBe(true);

    await w.get('[data-test=import-name]').setValue('Beta');
    await settle();
    expect(applyDisabled(w)).toBe(false);
    await w.get('[data-test=import-apply]').trigger('click');
    await flushPromises();
    expect(of('teams.importStart')[0].params).toEqual({ path: 'C:\\x\\alpha.yawble-team', name: 'Beta' });
  });

  it('asks the preview again with the suggested name it filled in, so Import works with nothing typed', async () => {
    const { w, of } = mountDialog((p) => (p.name === 'Alpha (2)' ? { ...base, finalName: p.name } : clash));
    await w.get('[data-test=import-pick]').trigger('click');
    await settle();
    expect((w.get('[data-test=import-name]').element as HTMLInputElement).value).toBe('Alpha (2)');
    expect(of('teams.importPreview').map((c) => c.params)).toEqual([
      { path: 'C:\\x\\alpha.yawble-team' }, { path: 'C:\\x\\alpha.yawble-team', name: 'Alpha (2)' },
    ]);
    expect(applyDisabled(w)).toBe(false);
    await w.get('[data-test=import-apply]').trigger('click');
    await flushPromises();
    expect(of('teams.importStart')[0].params).toEqual({ path: 'C:\\x\\alpha.yawble-team', name: 'Alpha (2)' });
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

describe('Import team: as a copy, the key and what is not carried', () => {
  const PATH = 'C:\\x\\alpha.yawble-team';
  const keyNote = { code: 'key_taken', message: 'The key ALP is used by another team here; the imported team gets a new key.', blocking: false };
  const nameTaken = clash.issues[0];
  const pickIn = async (w: VueWrapper) => { await w.get('[data-test=import-pick]').trigger('click'); await flushPromises(); };
  const click = async (w: VueWrapper, t: string) => { await w.get(`[data-test=${t}]`).trigger('click'); await flushPromises(); };
  const valueOf = (w: VueWrapper, t: string) => (w.get(`[data-test=${t}]`).element as HTMLInputElement).value;
  // A core that has team Alpha (ALP) already: the file blocks unless it is imported as a copy with a free name and key.
  const core = (extra: Partial<ImportPreviewAnswer> = {}) => (p: any): ImportPreviewAnswer => {
    const name = p.name ?? 'Alpha';
    const issues: ImportPreviewAnswer['issues'] = [];
    if (!p.asCopy) issues.push(already.issues[0]);
    else issues.push({ code: 'copy', message: 'The file is imported as a new team.', blocking: false });
    if (name === 'Alpha') issues.push(nameTaken);
    if (p.key === 'ALP') issues.push({ code: 'key_taken', message: 'The key ALP is used by another team here.', blocking: true });
    else if (p.key === '1') issues.push({ code: 'bad_key', message: 'A key is 2 to 10 letters or digits.', blocking: true });
    else if (!p.key) issues.push(keyNote);
    return {
      ...base, copyAvailable: true, asCopy: !!p.asCopy, issues, canImport: !issues.some((i) => i.blocking), finalName: name,
      suggestedName: name === 'Alpha' ? 'Alpha (2)' : null, finalKey: p.key ?? 'ALP2', suggestedKey: 'ALP2', ...extra,
    };
  };

  it('offers the copy when the team is already here; choosing it asks again and imports with the untouched suggestions', async () => {
    const { w, of } = mountDialog(core());
    await pickIn(w);
    expect(w.get('[data-test=import-blocking]').text()).toBe('This team is already on this computer.');
    expect(applyDisabled(w)).toBe(true);
    await click(w, 'import-as-copy');
    expect(of('teams.importPreview').at(-1)!.params).toEqual({ path: PATH, name: 'Alpha (2)', asCopy: true });
    const text = w.get('[data-test=import-copy-mode]').text();
    for (const part of ['new team', 'starts paused', 'already here is not changed']) expect(text).toContain(part);
    expect(w.find('[data-test=import-as-copy]').exists()).toBe(false);
    expect(w.find('[data-test=import-blocking]').exists()).toBe(false);
    expect(valueOf(w, 'import-name')).toBe('Alpha (2)');
    expect(valueOf(w, 'import-key')).toBe('ALP2');
    expect(applyDisabled(w)).toBe(false);
    await click(w, 'import-apply');
    expect(of('teams.importStart').map((c) => c.params)).toEqual([{ path: PATH, name: 'Alpha (2)', key: 'ALP2', asCopy: true }]);
    expect(w.emitted('close')).toHaveLength(1);
  });

  it('a copy shows the name and key fields even when neither clashes', async () => {
    const { w, of } = mountDialog((p) => (p.asCopy ? { ...base, asCopy: true } : { ...already, copyAvailable: true }));
    await pickIn(w);
    expect(w.find('[data-test=import-name]').exists()).toBe(false);
    expect(w.find('[data-test=import-key]').exists()).toBe(false);
    await click(w, 'import-as-copy');
    expect(valueOf(w, 'import-name')).toBe('Alpha');
    expect(valueOf(w, 'import-key')).toBe('ALP');
    expect(of('teams.importPreview')).toHaveLength(2);
    expect(applyDisabled(w)).toBe(false);
  });

  it('going back asks for the normal import again, which is blocked as before', async () => {
    const { w, of } = mountDialog(core());
    await pickIn(w);
    await click(w, 'import-as-copy');
    await w.get('[data-test=import-key]').setValue('NEW');
    await settle();
    const before = of('teams.importPreview').length;
    await click(w, 'import-copy-back');
    expect(of('teams.importPreview').slice(before).map((c) => c.params)).toEqual([{ path: PATH }, { path: PATH, name: 'Alpha (2)' }]);
    expect(w.find('[data-test=import-copy-mode]').exists()).toBe(false);
    expect(w.find('[data-test=import-as-copy]').exists()).toBe(true);
    expect(applyDisabled(w)).toBe(true);
  });

  it('a copy preview that fails can still be left', async () => {
    const { w } = mountDialog((p) => { if (p.asCopy) throw new Error('The file cannot be read.'); return core()(p); });
    await pickIn(w);
    await click(w, 'import-as-copy');
    expect(w.get('[data-test=import-failure]').text()).toBe('The file cannot be read.');
    await click(w, 'import-copy-back');
    expect(w.find('[data-test=import-as-copy]').exists()).toBe(true);
  });

  it('does not offer the copy for any other blocking issue, nor when the core says it is not available', async () => {
    for (const code of ['name_taken', 'branch_part_taken', 'bad_name', 'newer_schema', 'bad_file', 'key_taken', 'bad_key']) {
      const { w } = mountDialog(() => ({ ...base, canImport: false, copyAvailable: true, issues: [{ code, message: code, blocking: true }] }));
      await pickIn(w);
      const keyCode = code === 'key_taken' || code === 'bad_key';
      expect(w.find(keyCode ? '[data-test=import-key-error]' : '[data-test=import-blocking]').exists(), code).toBe(true);
      expect(w.find('[data-test=import-as-copy]').exists(), code).toBe(false);
    }
    const { w } = mountDialog(() => already);
    await pickIn(w);
    expect(w.find('[data-test=import-as-copy]').exists()).toBe(false);
  });

  it('a normal import whose key is taken shows the suggested key and sends it', async () => {
    const { w, of } = mountDialog(() => ({ ...base, issues: [keyNote], finalKey: 'ALP2', suggestedKey: 'ALP2' }));
    await pickIn(w);
    expect(valueOf(w, 'import-key')).toBe('ALP2');
    expect(w.find('[data-test=import-name]').exists()).toBe(false);
    expect(of('teams.importPreview').map((c) => c.params)).toEqual([{ path: PATH }]);
    await click(w, 'import-apply');
    expect(of('teams.importStart')[0].params).toEqual({ path: PATH, key: 'ALP2' });
  });

  it('checks a typed key once after the wait, shows bad_key and key_taken, and imports with a good one', async () => {
    const { w, of } = mountDialog(core());
    await pickIn(w);
    await click(w, 'import-as-copy');
    const before = of('teams.importPreview').length;
    await w.get('[data-test=import-key]').setValue('AL');
    await w.get('[data-test=import-key]').setValue('ALP');
    expect(of('teams.importPreview')).toHaveLength(before);
    expect(applyDisabled(w)).toBe(true);
    await settle();
    expect(of('teams.importPreview').slice(before).map((c) => c.params)).toEqual([{ path: PATH, name: 'Alpha (2)', key: 'ALP', asCopy: true }]);
    expect(w.get('[data-test=import-key-error]').text()).toBe('The key ALP is used by another team here.');
    expect(w.find('[data-test=import-blocking]').exists()).toBe(false);
    expect(valueOf(w, 'import-key')).toBe('ALP');
    expect(applyDisabled(w)).toBe(true);
    await w.get('[data-test=import-key]').setValue('1');
    await settle();
    expect(w.get('[data-test=import-key-error]').text()).toBe('A key is 2 to 10 letters or digits.');
    await w.get('[data-test=import-key]').setValue('NEW');
    await settle();
    await click(w, 'import-apply');
    expect(of('teams.importStart')[0].params).toEqual({ path: PATH, name: 'Alpha (2)', key: 'NEW', asCopy: true });
  });

  it('an untouched key follows a new suggestion; an edited one is kept', async () => {
    let suggestedKey = 'ALP2';
    const { w } = mountDialog((p) => core({ suggestedKey })(p));
    await pickIn(w);
    await click(w, 'import-as-copy');
    suggestedKey = 'BET';
    await w.get('[data-test=import-name]').setValue('Beta');
    await settle();
    expect(valueOf(w, 'import-key')).toBe('BET');
    await w.get('[data-test=import-key]').setValue('MINE');
    await settle();
    suggestedKey = 'GAM';
    await w.get('[data-test=import-name]').setValue('Gamma');
    await settle();
    expect(valueOf(w, 'import-key')).toBe('MINE');
  });

  it('an answer for the older text does not come in over what is being typed', async () => {
    let release: () => void = () => {};
    const { w } = mountDialog((p) => (p.key === 'ALP' ? new Promise<ImportPreviewAnswer>((r) => { release = () => r(core()(p)); }) : core()(p)));
    await pickIn(w);
    await click(w, 'import-as-copy');
    await w.get('[data-test=import-key]').setValue('ALP');
    await settle();
    await w.get('[data-test=import-key]').setValue('NEW');
    release();
    await flushPromises();
    expect(w.find('[data-test=import-blocking]').exists()).toBe(false);
    expect(applyDisabled(w)).toBe(true);
    await settle();
    expect(applyDisabled(w)).toBe(false);
  });

  it('a new file, picked or typed, clears copy mode, the key and an untouched name', async () => {
    for (const how of ['pick', 'type']) {
      const { w, of } = mountDialog(core());
      await pickIn(w);
      await click(w, 'import-as-copy');
      await w.get('[data-test=import-key]').setValue('NEW');
      await settle();
      const before = of('teams.importPreview').length;
      if (how === 'pick') await pickIn(w);
      else { await w.get('[data-test=import-path]').setValue('C:\\x\\other.yawble-team'); await w.get('[data-test=import-path]').trigger('change'); await flushPromises(); }
      expect(of('teams.importPreview')[before].params, how).toEqual({ path: how === 'pick' ? PATH : 'C:\\x\\other.yawble-team' });
      expect(w.find('[data-test=import-copy-mode]').exists(), how).toBe(false);
      expect(w.find('[data-test=import-key]').exists(), how).toBe(false); // the team is already here and no copy is chosen: no key field
    }
  });

  it('a copy keeps the passphrase, Check again and Go ahead anyway working', async () => {
    const { w, of } = mountDialog(core({ secretsSealed: 2, dependencies: missingGit.dependencies }));
    await pickIn(w);
    await w.get('[data-test=import-passphrase]').setValue('right passphrase');
    await click(w, 'import-as-copy');
    expect(valueOf(w, 'import-passphrase')).toBe('right passphrase');
    await click(w, 'dependency-recheck');
    expect(of('teams.importPreview').at(-1)!.params).toEqual({ path: PATH, name: 'Alpha (2)', asCopy: true });
    expect(applyDisabled(w)).toBe(true);
    await click(w, 'dependency-go-ahead');
    expect(of('teams.importStart')[0].params).toEqual({
      path: PATH, name: 'Alpha (2)', key: 'ALP2', asCopy: true, goAheadAnyway: true, passphrase: 'right passphrase',
    });
  });

  it('lists what is not carried, one line per group, and nothing when the list is empty', async () => {
    const a = mountDialog(() => ({
      ...base, notCarried: [
        { key: 'connections', label: 'Connections', why: 'Sign in again on this computer.', count: 1200 },
        { key: 'none', label: 'Triggers', why: 'There are none.', count: 0 },
        { key: 'caches', label: 'Caches', why: 'They are made again.', count: null },
      ],
    }));
    await pickIn(a.w);
    expect(a.w.findAll('[data-test=import-not-carried-line]').map((l) => l.text())).toEqual([
      'Connections (1,200): Sign in again on this computer.', 'Triggers (0): There are none.', 'Caches: They are made again.',
    ]);
    const b = mountDialog(() => ({ ...base, notCarried: [] }));
    await pickIn(b.w);
    expect(b.w.find('[data-test=import-not-carried]').exists()).toBe(false);
  });
});

describe('Import team: when it says "Reading the file"', () => {
  const OTHER = 'C:\\x\\other.yawble-team';
  const reading = (w: VueWrapper) => w.find('[data-test=import-reading]').exists();
  const click = async (w: VueWrapper, t: string) => { await w.get(`[data-test=${t}]`).trigger('click'); await flushPromises(); };
  const typePath = async (w: VueWrapper, p: string) => { await w.get('[data-test=import-path]').setValue(p); await w.get('[data-test=import-path]').trigger('change'); await flushPromises(); };
  // Every preview waits until the test answers it; `answer` settles the newest one.
  function slow() {
    const open: { p: any; ok: (r: ImportPreviewAnswer) => void; fail: (e: Error) => void }[] = [];
    const d = mountDialog((p) => new Promise<ImportPreviewAnswer>((ok, fail) => { open.push({ p, ok, fail }); }));
    const answer = async (r: Partial<ImportPreviewAnswer> | Error) => {
      const q = open.at(-1)!;
      if (r instanceof Error) q.fail(r); else q.ok({ ...base, finalName: q.p.name ?? 'Alpha', ...r });
      await flushPromises();
    };
    return { ...d, open, answer };
  }
  const bothTaken: Partial<ImportPreviewAnswer> = {
    canImport: false, suggestedName: 'Alpha (2)', suggestedKey: 'ALP2',
    issues: [clash.issues[0], { code: 'key_taken', message: 'The key ALP is used by another team here.', blocking: true }],
  };
  // A file read and shown, with the name and the key fields.
  async function shown() {
    const d = slow();
    await click(d.w, 'import-pick');
    expect(reading(d.w)).toBe(true);
    await d.answer(bothTaken);
    expect(reading(d.w)).toBe(true); // the filled-in name is asked about: still the first read
    await d.answer(bothTaken);
    expect(reading(d.w)).toBe(false);
    return d;
  }

  it('not for a key or a name edit, from the first letter to the answer, while Import is held', async () => {
    const { w, open, answer } = await shown();
    for (const [field, text] of [['import-key', 'NEW'], ['import-name', 'Beta']]) {
      const before = open.length;
      await w.get(`[data-test=${field}]`).setValue(text);
      expect(reading(w), field).toBe(false);
      expect(applyDisabled(w), field).toBe(true);
      await settle();
      expect(open, field).toHaveLength(before + 1); // the question is out
      expect(reading(w), field).toBe(false);
      expect(applyDisabled(w), field).toBe(true);
      await answer({});
      expect(applyDisabled(w), field).toBe(false);
    }
  });

  it('not for Import as a copy, Don\'t import as a copy or Check again', async () => {
    const { w, open, answer } = slow();
    const here = { ...already, copyAvailable: true, dependencies: missingGit.dependencies };
    await click(w, 'import-pick');
    await answer(here);
    for (const [button, r] of [['dependency-recheck', here], ['import-as-copy', { asCopy: true }], ['import-copy-back', here]] as const) {
      const before = open.length;
      await click(w, button);
      expect(open, button).toHaveLength(before + 1);
      expect(reading(w), button).toBe(false);
      await answer(r);
    }
  });

  it('back for a new file, picked or typed, until its own answer, also when the key is typed meanwhile', async () => {
    for (const how of ['pick', 'type']) {
      const { w, open, answer } = await shown();
      if (how === 'pick') await click(w, 'import-pick'); else await typePath(w, OTHER);
      expect(reading(w), how).toBe(true);
      await answer(bothTaken); // the new file's name is asked about too; its key field is there meanwhile
      expect(reading(w), how).toBe(true);
      const older = open.at(-1)!;
      await w.get('[data-test=import-key]').setValue('NEW');
      expect(reading(w), how).toBe(true);
      older.ok({ ...base });
      await flushPromises();
      expect(reading(w), how).toBe(true); // that answer was dropped
      await settle();
      expect(open.at(-1)!.p.key, how).toBe('NEW');
      expect(reading(w), how).toBe(true);
      await answer({});
      expect(reading(w), how).toBe(false);
    }
  });

  it('a key check that takes along a path still being typed reads a new file, and says so', async () => {
    const { w, open, answer } = slow();
    await click(w, 'import-pick');
    await answer({ issues: [{ code: 'key_taken', message: 'New key.', blocking: false }], suggestedKey: 'ALP2' });
    const path = w.get('[data-test=import-path]');
    (path.element as HTMLInputElement).value = OTHER;
    await path.trigger('input'); // typed, with no change event yet
    await w.get('[data-test=import-key]').setValue('NEW');
    await settle();
    expect(open.at(-1)!.p.path).toBe(OTHER);
    expect(reading(w)).toBe(true);
    await answer({});
    expect(reading(w)).toBe(false);
  });

  it('gone after a failure and when the path is emptied; a check with no preview shows it', async () => {
    const { w, answer } = await shown();
    await typePath(w, OTHER);
    await answer(new Error('The file cannot be read.'));
    expect(w.get('[data-test=import-failure]').text()).toBe('The file cannot be read.');
    expect(reading(w)).toBe(false);
    await w.get('[data-test=import-path]').trigger('keydown', { key: 'Enter' }); // the same path again, nothing shown yet
    expect(reading(w)).toBe(true);
    await typePath(w, '');
    expect(reading(w)).toBe(false);
  });

  it('the key field keeps one line of room under it, whether it says something or not', async () => {
    const { w } = await shown();
    const css = scopedCss('ImportTeamDialog.vue');
    const note = () => w.get('[data-test=import-key-note]');
    const error = note().get('[data-test=import-key-error]');
    expect(w.get('[data-test=import-key]').attributes('aria-describedby')).toBe(error.attributes('id'));
    await w.get('[data-test=import-key]').setValue('NEW');
    expect(note().find('[data-test=import-key-checking]').exists()).toBe(true);
    expect(css(note().element, 'display')).toBe('block');
    expect(css(note().element, 'min-height')).toBe('1.4em'); // one line at its line-height
    expect(css(note().element, 'line-height')).toBe('1.4');
  });

  it('the room is there with nothing to say', async () => {
    const { w, answer } = slow();
    await click(w, 'import-pick');
    await answer({ issues: [{ code: 'key_taken', message: 'New key.', blocking: false }], suggestedKey: 'ALP2' });
    expect(w.get('[data-test=import-key-note]').text()).toBe('');
    expect(w.get('[data-test=import-key]').attributes('aria-describedby')).toBeUndefined();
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

describe('Import team: the key error, a team already here, long paths', () => {
  const pickIn = async (w: VueWrapper) => { await w.get('[data-test=import-pick]').trigger('click'); await flushPromises(); };
  const click = async (w: VueWrapper, t: string) => { await w.get(`[data-test=${t}]`).trigger('click'); await flushPromises(); };
  const keyTaken = { code: 'key_taken', message: 'The key ALP is used by another team here.', blocking: true };
  const keyNote = { code: 'key_taken', message: 'The key ALP is used by another team here; the imported team gets a new key.', blocking: false };
  const nameTaken = clash.issues[0];
  const other = { code: 'newer_schema', message: 'The file is from a newer version.', blocking: true };

  it('a normal import: the key error stands under the key field, tied to it, and the top list keeps the others', async () => {
    const { w } = mountDialog(() => ({ ...base, canImport: false, suggestedKey: 'ALP2', issues: [keyTaken, other] }));
    await pickIn(w);
    const err = w.get('[data-test=import-key-error]');
    expect(err.text()).toBe('The key ALP is used by another team here.');
    const input = w.get('[data-test=import-key]');
    expect(input.attributes('aria-invalid')).toBe('true');
    expect(input.attributes('aria-describedby')).toBe(err.attributes('id'));
    expect(input.element.closest('label')!.contains(err.element)).toBe(true);
    expect(w.findAll('[data-test=import-blocking] li').map((l) => l.text())).toEqual(['The file is from a newer version.']);
  });

  it('with only a key issue the top list is not rendered', async () => {
    const { w } = mountDialog(() => ({ ...base, canImport: false, suggestedKey: 'ALP2', issues: [keyTaken] }));
    await pickIn(w);
    expect(w.find('[data-test=import-blocking]').exists()).toBe(false);
    expect(w.find('[data-test=import-key-error]').exists()).toBe(true);
  });

  it('typing in the key drops the old error at once for Checking the key, and a slow older answer never brings it back', async () => {
    const releases: (() => void)[] = [];
    const { w } = mountDialog((p) => {
      if (p.key === 'SLOW') return new Promise<ImportPreviewAnswer>((r) => { releases.push(() => r({ ...base, canImport: false, issues: [keyTaken] })); });
      if (p.key) return { ...base, finalKey: p.key, suggestedKey: 'ALP2' };
      return { ...base, canImport: false, issues: [keyTaken], suggestedKey: 'ALP2' };
    });
    await pickIn(w);
    expect(w.find('[data-test=import-key-error]').exists()).toBe(true);
    // the test drives the debounce: on a real clock a busy computer can let it fire before the checks between two letters
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
    const debounce = async () => { await vi.advanceTimersByTimeAsync(300); await flushPromises(); };
    try {
      await w.get('[data-test=import-key]').setValue('SLOW');
      expect(w.find('[data-test=import-key-error]').exists()).toBe(false);
      expect(w.get('[data-test=import-key-checking]').text()).toBe('Checking the key…');
      expect(w.get('[data-test=import-key]').attributes('aria-describedby')).toBe(w.get('[data-test=import-key-checking]').attributes('id'));
      expect(applyDisabled(w)).toBe(true);
      await debounce(); // the SLOW question is out
      expect(releases).toHaveLength(1);
      await w.get('[data-test=import-key]').setValue('NEW');
      releases.forEach((r) => r()); // the older answer arrives now, carrying the error
      await flushPromises();
      expect(w.find('[data-test=import-key-error]').exists()).toBe(false);
      expect(w.find('[data-test=import-key-checking]').exists()).toBe(true);
      await debounce();
      expect(w.find('[data-test=import-key-checking]').exists()).toBe(false);
      expect(w.find('[data-test=import-key-error]').exists()).toBe(false);
      expect(applyDisabled(w)).toBe(false);
    } finally { vi.useRealTimers(); }
  });

  it('editing only the name does not clear a key error that still holds', async () => {
    const { w } = mountDialog((p) => ({ ...base, canImport: false, finalName: p.name ?? 'Alpha', suggestedName: 'Alpha (2)', suggestedKey: 'ALP2', issues: [nameTaken, keyTaken] }));
    await pickIn(w);
    await settle();
    await w.get('[data-test=import-name]').setValue('Beta');
    expect(w.get('[data-test=import-key-error]').text()).toContain('The key ALP');
    expect(w.find('[data-test=import-key-checking]').exists()).toBe(false);
    await settle();
    expect(w.get('[data-test=import-key-error]').text()).toContain('The key ALP');
  });

  it('the key-taken note is hidden in a copy and shown in a normal import', async () => {
    const normal = mountDialog(() => ({ ...base, issues: [keyNote], suggestedKey: 'ALP2', finalKey: 'ALP2' }));
    await pickIn(normal.w);
    expect(normal.w.get('[data-test=import-notes]').text()).toContain('the imported team gets a new key');
    const copy = mountDialog((p) => (p.asCopy
      ? { ...base, asCopy: true, issues: [keyNote, { code: 'copy', message: 'The file is imported as a new team.', blocking: false }], suggestedKey: 'ALP2', finalKey: 'ALP2' }
      : { ...already, copyAvailable: true }));
    await pickIn(copy.w);
    await click(copy.w, 'import-as-copy');
    const notes = copy.w.get('[data-test=import-notes]').text();
    expect(notes).toContain('The file is imported as a new team.');
    expect(notes).not.toContain('gets a new key');
  });

  it('already here, no copy chosen: no fields and no name or key issue, but every other blocking issue stays; the copy shows them', async () => {
    const { w, of } = mountDialog((p) => (p.asCopy
      ? { ...base, asCopy: true, issues: [], suggestedName: null, suggestedKey: 'ALP2', finalKey: 'ALP2' }
      : { ...base, canImport: false, copyAvailable: true, suggestedName: 'Alpha (2)', suggestedKey: 'ALP2',
        issues: [already.issues[0], nameTaken, keyTaken, keyNote, other] }));
    await pickIn(w);
    await settle();
    expect(w.find('[data-test=import-name]').exists()).toBe(false);
    expect(w.find('[data-test=import-key]').exists()).toBe(false);
    expect(w.find('[data-test=import-key-error]').exists()).toBe(false);
    expect(w.find('[data-test=import-name-why]').exists()).toBe(false);
    expect(w.findAll('[data-test=import-blocking] li').map((l) => l.text())).toEqual(['This team is already on this computer.', 'The file is from a newer version.']);
    expect(w.find('[data-test=import-notes]').exists()).toBe(false);
    expect(w.find('[data-test=import-as-copy]').exists()).toBe(true);
    await click(w, 'import-as-copy');
    expect((w.get('[data-test=import-name]').element as HTMLInputElement).value).toBe('Alpha (2)');
    expect((w.get('[data-test=import-key]').element as HTMLInputElement).value).toBe('ALP2');
    expect(of('teams.importPreview').at(-1)!.params.asCopy).toBe(true);
  });

  it("after a copy, Don't import as a copy hides the fields again", async () => {
    const { w } = mountDialog((p) => (p.asCopy
      ? { ...base, asCopy: true, suggestedKey: 'ALP2', finalKey: 'ALP2' }
      : { ...already, copyAvailable: true, issues: [already.issues[0], nameTaken, keyTaken] }));
    await pickIn(w);
    await click(w, 'import-as-copy');
    expect(w.find('[data-test=import-key]').exists()).toBe(true);
    await click(w, 'import-copy-back');
    expect(w.find('[data-test=import-name]').exists()).toBe(false);
    expect(w.find('[data-test=import-key]').exists()).toBe(false);
    expect(w.findAll('[data-test=import-blocking] li').map((l) => l.text())).toEqual(['This team is already on this computer.']);
  });

  it('an ordinary name clash (team not here) still shows the name field', async () => {
    const { w } = mountDialog(() => clash);
    await pickIn(w);
    expect(w.find('[data-test=import-name]').exists()).toBe(true);
  });

  it('CSS: the paragraphs of the column and of the wrong-passphrase box have no margin, and long words wrap', async () => {
    const css = scopedCss('ImportTeamDialog.vue');
    const { w } = mountDialog(() => ({ ...base, secretsSealed: 1, leftOut: [{ rule: 'a', count: 1, bytes: 10 }, { rule: 'b', count: 2, bytes: 20 }] as any }));
    await pickIn(w);
    const root = w.get('[data-test=import-team]').element;
    const ps = Array.from(root.children).filter((c) => c.tagName === 'P');
    expect(ps.length).toBeGreaterThan(0);
    for (const p of ps) expect(css(p, 'margin'), p.textContent ?? '').toBe('0');
    const wrong = document.createElement('div');
    wrong.className = 'wrong-key';
    const wp = document.createElement('p');
    wrong.appendChild(wp);
    expect(css(wp, 'margin')).toBe('0');
    expect(css(root, 'overflow-wrap')).toBe('anywhere');
    expect(css(root, 'min-width')).toBe('min(560px, 100%)');
  });

  it('a long error with a path without spaces is shown in full, inside a column that wraps', async () => {
    const long = 'The file C:\\Users\\someone\\AppData\\Local\\Yawble\\data\\imports\\0193f2a4-7b1c-7d2e-9a3b-0123456789abcdef0123456789abcdef.yawble-team cannot be read.';
    const { w } = mountDialog(() => { throw new Error(long); });
    await pickIn(w);
    expect(w.get('[data-test=import-failure]').text()).toContain('0193f2a4-7b1c-7d2e-9a3b-0123456789abcdef0123456789abcdef');
    expect(scopedCss('ImportTeamDialog.vue')(w.get('[data-test=import-team]').element, 'overflow-wrap')).toBe('anywhere');
  });
});
