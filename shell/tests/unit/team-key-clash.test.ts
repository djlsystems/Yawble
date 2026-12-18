// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import TeamKeyClashDialog from '../../src/renderer/src/components/TeamKeyClashDialog.vue';
import type { TeamKeyClashInfo } from '../../src/shared/coreTypes';
import type { CoreEvent, YawbleApi } from '../../src/shared/ipc';

// The clash window: a key, an old key or a branch name part the org holds for another team, with its two choices (a new
// key: teams.setKey, a new name: teams.rename), refreshed by the teams.keyClashes event. A scripted fake core.
type Answer = (params: any) => unknown;

const KEY_CLASH: TeamKeyClashInfo = {
  name: 'Web Platform', key: 'WP', uid: 'u-2', reason: 'key_taken', kind: 'key', value: 'WP', heldByAs: 'key', heldByComputer: 'BUILD-PC',
};
const PART_CLASH: TeamKeyClashInfo = { ...KEY_CLASH, name: 'Billing', key: 'BIL', uid: 'u-3', reason: 'part_taken', kind: 'part', value: 'billing', heldByComputer: null };

function fakeApi(answers: Record<string, Answer>) {
  const calls: { method: string; params: any }[] = [];
  const listeners: ((e: CoreEvent) => void)[] = [];
  const api: YawbleApi = {
    getInfo: async () => { throw new Error('no'); },
    getAvailableBackends: async () => [],
    call: async (method: string, params?: Record<string, unknown>) => {
      calls.push({ method, params });
      const answer = answers[method];
      if (!answer) throw new Error(`unexpected ${method}`);
      return answer(params) as any;
    },
    onEvent: (l: (e: CoreEvent) => void) => { listeners.push(l); return () => { listeners.splice(listeners.indexOf(l), 1); }; },
    openTerminal: async () => {},
    pickFolder: async () => null,
  };
  return { api, calls, listeners, of: (m: string) => calls.filter((c) => c.method === m) };
}

const wrappers: VueWrapper[] = [];
afterEach(() => { while (wrappers.length) wrappers.pop()!.unmount(); });
const el = (sel: string) => document.body.querySelector(sel) as HTMLElement | null;
const text = (sel: string) => el(sel)?.textContent?.replace(/\s+/g, ' ').trim() ?? '';
const click = async (sel: string) => { el(sel)!.click(); await flushPromises(); };
const type = async (value: string) => {
  const input = el('[data-test=key-clash-input]') as HTMLInputElement;
  input.value = value;
  input.dispatchEvent(new Event('input', { bubbles: true }));
  await flushPromises();
};
const escape = async () => { window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })); await flushPromises(); };

async function open(initial: TeamKeyClashInfo[], answers: Record<string, Answer> = {}) {
  let list = initial;
  const f = fakeApi({
    'teams.keyClashes': () => ({ clashes: list }),
    'teams.checkBranchName': () => ({ free: true }),
    ...answers,
  });
  const w = mount(TeamKeyClashDialog, { props: { api: f.api }, attachTo: document.body });
  wrappers.push(w);
  await flushPromises();
  return { w, ...f, set: (l: TeamKeyClashInfo[]) => { list = l; } };
}

describe('the clash window', () => {
  it('names the value, the team and who holds it, and offers a new key and a new name', async () => {
    await open([KEY_CLASH]);
    expect(text('[data-test=key-clash-text]')).toContain('The team Web Platform uses the key WP, and another team in the organization (on BUILD-PC) has it.');
    expect(text('[data-test=key-clash-text]')).toContain('Nothing was changed.');
    expect(el('[data-test=key-clash-new-key]')).not.toBeNull();
    expect(el('[data-test=key-clash-new-name]')).not.toBeNull();
  });

  it('says a branch name part clash as such', async () => {
    await open([PART_CLASH]);
    expect(text('[data-test=key-clash-text]')).toContain('The team Billing uses the branch name part billing, and another team in the organization has it.');
  });

  it('shows nothing without a clash, and nothing for an older core', async () => {
    await open([]);
    expect(el('[data-test=key-clash]')).toBeNull();
    await open([KEY_CLASH], { 'teams.keyClashes': () => { throw new Error('unknown method'); } });
    expect(el('[data-test=key-clash]')).toBeNull();
  });

  it('a new key: the rule is checked while typing, and the key goes to teams.setKey upper case', async () => {
    const { of } = await open([KEY_CLASH], { 'teams.setKey': () => ({}) });
    await click('[data-test=key-clash-new-key]');
    expect(document.activeElement).toBe(el('[data-test=key-clash-input]'));
    await type('1x');
    expect(text('[data-test=key-clash-problem]')).not.toBe('');
    expect((el('[data-test=key-clash-save]') as HTMLButtonElement).disabled).toBe(true);
    await type('webp');
    expect(el('[data-test=key-clash-problem]')).toBeNull();
    await click('[data-test=key-clash-save]');
    expect(of('teams.setKey').map((c) => c.params)).toEqual([{ team: 'u-2', key: 'WEBP' }]);
  });

  it('a new name: starts from the team name, the live branch check blocks a taken one, and teams.rename gets the trimmed name', async () => {
    const { of } = await open([{ ...PART_CLASH, kind: 'key' }], {
      'teams.checkBranchName': (p) => (p.name === 'Taken'
        ? { free: false, team: 'Other', suggestion: 'Taken 2', message: 'Another team has this branch name.' } : { free: true }),
      'teams.rename': () => ({ teamId: 3, name: 'Invoices', key: 'BIL', folder: 'Billing' }),
    });
    await click('[data-test=key-clash-new-name]');
    expect((el('[data-test=key-clash-input]') as HTMLInputElement).value).toBe('Billing');
    expect((el('[data-test=key-clash-save]') as HTMLButtonElement).disabled).toBe(true); // unchanged
    await type('Taken');
    await new Promise((r) => setTimeout(r, 320));
    await flushPromises();
    expect(text('[data-test=key-clash-taken]')).toContain('Another team has this branch name.');
    expect((el('[data-test=key-clash-save]') as HTMLButtonElement).disabled).toBe(true);
    await click('[data-test=key-clash-suggestion]');
    expect((el('[data-test=key-clash-input]') as HTMLInputElement).value).toBe('Taken 2');
    await type(' Invoices ');
    await new Promise((r) => setTimeout(r, 320));
    await flushPromises();
    await click('[data-test=key-clash-save]');
    expect(of('teams.rename').map((c) => c.params)).toEqual([{ team: 'u-3', name: 'Invoices' }]);
  });

  it('the core\'s refusal shows in the window, which stays open with the choice', async () => {
    await open([KEY_CLASH], { 'teams.setKey': () => { throw new Error('ENG is the key of the team Engineering. Choose another key.'); } });
    await click('[data-test=key-clash-new-key]');
    await type('eng');
    await click('[data-test=key-clash-save]');
    expect(text('[data-test=key-clash-error]')).toContain('ENG is the key of the team Engineering. Choose another key.');
    expect(el('[data-test=key-clash]')).not.toBeNull();
    expect(el('[data-test=key-clash-input]')).not.toBeNull();
  });

  it('after a choice the list is read again: a settled clash leaves, the next one shows', async () => {
    const { set, of } = await open([KEY_CLASH, PART_CLASH], { 'teams.setKey': () => ({}) });
    expect(text('[data-test=key-clash-more]')).toContain('1 more');
    set([PART_CLASH]);
    await click('[data-test=key-clash-new-key]');
    await type('WEBP');
    await click('[data-test=key-clash-save]');
    expect(of('teams.keyClashes')).toHaveLength(2);
    expect(el('[data-test=key-clash]')!.getAttribute('data-team')).toBe('u-3');
    expect(el('[data-test=key-clash-input]')).toBeNull(); // the choice was reset
  });

  it('the teams.keyClashes event reads the list again; an empty list closes the window', async () => {
    const { listeners, set, of } = await open([KEY_CLASH]);
    set([]);
    listeners.forEach((l) => l({ event: 'teams.other', data: null } as CoreEvent));
    await flushPromises();
    expect(of('teams.keyClashes')).toHaveLength(1);
    listeners.forEach((l) => l({ event: 'teams.keyClashes', data: null } as CoreEvent));
    await flushPromises();
    expect(of('teams.keyClashes')).toHaveLength(2);
    expect(el('[data-test=key-clash]')).toBeNull();
  });

  it('Later closes the window until the list changes again', async () => {
    const { listeners } = await open([KEY_CLASH]);
    await click('[data-test=key-clash-later]');
    expect(el('[data-test=key-clash]')).toBeNull();
    listeners.forEach((l) => l({ event: 'teams.keyClashes', data: null } as CoreEvent));
    await flushPromises();
    expect(el('[data-test=key-clash]')).not.toBeNull();
  });

  it('Cancel backs out of a choice; Escape does the same', async () => {
    await open([KEY_CLASH]);
    await click('[data-test=key-clash-new-key]');
    await click('[data-test=key-clash-cancel]');
    expect(el('[data-test=key-clash-input]')).toBeNull();
    expect(el('[data-test=key-clash]')).not.toBeNull();
    await click('[data-test=key-clash-new-name]');
    await escape();
    expect(el('[data-test=key-clash-input]')).toBeNull();
    expect(el('[data-test=key-clash]')).not.toBeNull();
  });

  it('while a choice runs Escape, the backdrop, ✕ and Cancel do nothing, and the refusal that comes back is still shown', async () => {
    let reject!: (e: Error) => void;
    const pending = new Promise((_, r) => { reject = r; });
    await open([KEY_CLASH], { 'teams.setKey': () => pending });
    await click('[data-test=key-clash-new-key]');
    await type('webp');
    await click('[data-test=key-clash-save]');
    await escape();
    el('.backdrop')!.dispatchEvent(new MouseEvent('mousedown', { bubbles: true }));
    await click('[data-test=modal-close]');
    expect((el('[data-test=key-clash-cancel]') as HTMLButtonElement).disabled).toBe(true);
    expect(el('[data-test=key-clash-input]')).not.toBeNull();
    reject(new Error('the org is not reachable'));
    await flushPromises();
    expect(text('[data-test=key-clash-error]')).toContain('the org is not reachable');
    expect((el('[data-test=key-clash-cancel]') as HTMLButtonElement).disabled).toBe(false);
  });

  it('a branch name part clash offers no New name and no New key, only Later, and says where to free it', async () => {
    await open([{ ...PART_CLASH, heldByComputer: 'OFFICE-PC' }]);
    expect(el('[data-test=key-clash-new-name]')).toBeNull();
    expect(el('[data-test=key-clash-new-key]')).toBeNull();
    expect(el('[data-test=key-clash-later]')).not.toBeNull();
    const way = text('[data-test=key-clash-way-out]');
    expect(way).toContain('git branch name and is kept when a team is renamed');
    expect(way).toContain('held by a team on OFFICE-PC');
    expect(way).toContain('delete or rename that team before it has branches');
  });

  it('a part held on an unnamed computer says another computer', async () => {
    await open([PART_CLASH]);
    expect(text('[data-test=key-clash-way-out]')).toContain('held by a team on another computer');
  });

  it('an old key held as an alias says how to release it, and New key stays offered', async () => {
    await open([{ ...KEY_CLASH, kind: 'alias', value: 'OLD', heldByAs: 'alias', heldByComputer: null }]);
    expect(text('[data-test=key-clash-way-out]')).toContain('on another computer: Settings > Team (the team that holds it) > Old keys > Release OLD');
    expect(el('[data-test=key-clash-new-key]')).not.toBeNull();
  });

  it('an alias held on a named computer says that computer', async () => {
    await open([{ ...KEY_CLASH, kind: 'alias', value: 'OLD', heldByAs: 'alias', heldByComputer: 'BUILD-PC' }]);
    expect(text('[data-test=key-clash-way-out]')).toContain('on BUILD-PC: Settings');
  });

  it('a key held as a key has no way-out text', async () => {
    await open([KEY_CLASH]);
    expect(el('[data-test=key-clash-way-out]')).toBeNull();
  });

  it('on open the window asks the recheck route and shows its answer, not the cached list', async () => {
    const { of } = await open([KEY_CLASH], { 'teams.keyClashes.recheck': () => ({ clashes: [PART_CLASH] }) });
    expect(of('teams.keyClashes.recheck')).toHaveLength(1);
    expect(of('teams.keyClashes')).toHaveLength(0);
    expect(el('[data-test=key-clash]')!.getAttribute('data-team')).toBe('u-3');
  });

  it('a core without the recheck route falls back to the plain list', async () => {
    await open([KEY_CLASH], { 'teams.keyClashes.recheck': () => { throw new Error('unknown method'); } });
    expect(el('[data-test=key-clash]')!.getAttribute('data-team')).toBe('u-2');
  });
});