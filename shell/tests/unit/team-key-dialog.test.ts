// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import TeamManageDialog from '../../src/renderer/src/components/TeamManageDialog.vue';
import TeamKeyDialog from '../../src/renderer/src/components/TeamKeyDialog.vue';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import type { TeamKeyInfo, TeamSummary } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// Settings > Team > General: the team's key beside its name, old keys muted, and Change key… in a Modal dialog. A
// scripted fake core.
type Answer = (params: any) => unknown;

function fakeApi(answers: Record<string, Answer>) {
  const calls: { method: string; params: any }[] = [];
  const api = {
    call: async (method: string, params?: any) => {
      calls.push({ method, params });
      const answer = answers[method];
      if (!answer) throw new Error(`unexpected ${method}`);
      return answer(params);
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
  return { api, calls, of: (m: string) => calls.filter((c) => c.method === m) };
}

const wrappers: VueWrapper[] = [];
afterEach(() => { while (wrappers.length) wrappers.pop()!.unmount(); applyRemoteAccess('full'); document.body.innerHTML = ''; });

const team = { id: 'tm4', name: 'Web Platform', members: 1, running: 0, queued: 0, repoPath: null } as unknown as TeamSummary;
const info = (key: string, aliases: string[] = []): TeamKeyInfo => ({ name: 'Web Platform', uid: 'u4', key, keyConfirmed: true, aliases });
const base: Record<string, Answer> = { 'teams.quiet': () => ({ quiet: true, working: [], openDeliverables: [] }), 'teams.env': () => ({}), 'teams.agents': () => [] };

async function settings(answers: Record<string, Answer>) {
  const f = fakeApi({ ...base, ...answers });
  const w = mount(TeamManageDialog, { props: { team, api: f.api }, attachTo: document.body, global: { stubs: { IntegrationDialog: true } } });
  wrappers.push(w);
  await flushPromises();
  return { w, ...f };
}
const keyIn = (w: VueWrapper) => w.getComponent(TeamKeyDialog);
const saveBtn = (w: VueWrapper) => w.get('[data-test=team-key-dialog-save]');

describe('Settings > Team > General key', () => {
  it('shows the key beside the name and the old keys muted', async () => {
    const { w } = await settings({ 'teams.keys': () => ({ teams: [info('ENG', ['WEB', 'PLAT'])] }) });
    expect(w.get('[data-test=team-general-key]').text()).toBe('ENG');
    expect(w.get('[data-test=team-general-aliases]').text()).toBe('Old keys, kept for this team: WEB, PLAT');
    expect(w.get('[data-test=team-general-aliases]').classes()).toContain('muted');
  });

  it('shows no old-keys line when there are none', async () => {
    const { w } = await settings({ 'teams.keys': () => ({ teams: [info('ENG')] }) });
    expect(w.find('[data-test=team-general-aliases]').exists()).toBe(false);
  });

  it('Change key… opens a Modal dialog; a good key is saved upper case and the box updates', async () => {
    const { w, of } = await settings({
      'teams.keys': () => ({ teams: [info('ENG')] }),
      'teams.setKey': (p: any) => info(p.key, ['ENG']),
    });
    expect(document.body.querySelector('[role=dialog][aria-label="Change key of Web Platform"]')).toBeNull();
    await w.get('[data-test=team-key-open]').trigger('click');
    await flushPromises();
    expect(document.body.querySelector('[role=dialog][aria-label="Change key of Web Platform"]')).not.toBeNull();
    expect(document.body.querySelector('[data-test=team-key-dialog-rule]')?.textContent).toBe('A team key is 2 to 10 letters (A-Z) and digits, starting with a letter.');
    expect((saveBtn(w).element as HTMLButtonElement).disabled).toBe(true);
    await w.get('[data-test=team-key-dialog-input]').setValue(' web2 ');
    await saveBtn(w).trigger('click');
    await flushPromises();
    expect(of('teams.setKey').map((c) => c.params)).toEqual([{ teamId: 'tm4', key: 'WEB2' }]);
    expect(w.findComponent(TeamKeyDialog).exists()).toBe(false);
    expect(w.get('[data-test=team-general-key]').text()).toBe('WEB2');
    expect(w.get('[data-test=team-general-aliases]').text()).toContain('ENG');
    expect(w.emitted('changed')!.length).toBeGreaterThan(0);
  });

  it('a key that fails the rule shows its reason as the person types and sends nothing', async () => {
    const { w, of } = await settings({ 'teams.keys': () => ({ teams: [info('ENG')] }) });
    await w.get('[data-test=team-key-open]').trigger('click');
    await flushPromises();
    await w.get('[data-test=team-key-dialog-input]').setValue('1a');
    expect(w.get('[data-test=team-key-dialog-error]').text()).toContain('"1a" is not.');
    await w.get('[data-test=team-key-dialog-input]').setValue('b12');
    expect(w.get('[data-test=team-key-dialog-error]').text()).toBe('B12 reads as a backlog item (B and a number). Choose another key.');
    expect((saveBtn(w).element as HTMLButtonElement).disabled).toBe(true);
    await w.get('[data-test=team-key-dialog-input]').trigger('keydown', { key: 'Enter' });
    await flushPromises();
    expect(of('teams.setKey')).toEqual([]);
  });

  it('the core\'s refusal shows in the dialog, which stays open, and the box keeps the old key', async () => {
    const text = "the key 'OPS' belongs to another team. Choose another key.";
    const { w } = await settings({
      'teams.keys': () => ({ teams: [info('ENG')] }),
      'teams.setKey': () => { throw new Error(`CoreRpcError[taken]: ${text}`); },
    });
    await w.get('[data-test=team-key-open]').trigger('click');
    await flushPromises();
    await w.get('[data-test=team-key-dialog-input]').setValue('ops');
    await saveBtn(w).trigger('click');
    await flushPromises();
    const err = w.get('[data-test=team-key-dialog-error]');
    expect(err.text()).toBe(text);
    expect(err.attributes('role')).toBe('alert');
    expect(document.body.querySelector('[data-test=team-key-dialog-error]')?.closest('[role=dialog]')).not.toBeNull();
    expect(w.get('[data-test=team-general-key]').text()).toBe('ENG');
  });

  describe('while the save runs, closing is ignored', () => {
    function pending() {
      let reject!: (e: Error) => void;
      const promise = new Promise((_ok, fail) => { reject = fail; });
      return { answer: () => promise, reject };
    }
    const text = "the key 'OPS' is an old key of another team. Choose another key.";
    const tries: [string, (w: VueWrapper) => void][] = [
      ['Escape', () => { window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })); }],
      ['a backdrop click', () => { (document.body.querySelector('.backdrop') as HTMLElement).dispatchEvent(new MouseEvent('mousedown', { bubbles: true })); }],
      ['the close button', () => { (document.body.querySelector('[data-test=modal-close]') as HTMLButtonElement).click(); }],
      ['Cancel', (w) => { (w.get('[data-test=team-key-dialog-cancel]').element as HTMLButtonElement).dispatchEvent(new MouseEvent('click', { bubbles: true })); }],
    ];
    it.each(tries)('%s does not close it, and the refusal is then shown in it', async (_n, attempt) => {
      const p = pending();
      const { w } = await settings({ 'teams.keys': () => ({ teams: [info('ENG')] }), 'teams.setKey': p.answer });
      await w.get('[data-test=team-key-open]').trigger('click');
      await flushPromises();
      await w.get('[data-test=team-key-dialog-input]').setValue('ops');
      await saveBtn(w).trigger('click');
      await flushPromises();
      expect(saveBtn(w).attributes('aria-busy')).toBe('true');
      attempt(w);
      await flushPromises();
      expect(w.findComponent(TeamKeyDialog).exists()).toBe(true);
      p.reject(new Error(`CoreRpcError[taken]: ${text}`));
      await flushPromises();
      expect(w.findComponent(TeamKeyDialog).exists()).toBe(true);
      expect(w.get('[data-test=team-key-dialog-error]').text()).toBe(text);
      await keyIn(w).get('[data-test=team-key-dialog-cancel]').trigger('click');
      expect(w.findComponent(TeamKeyDialog).exists()).toBe(false);
    });
  });

  it('a read-only viewer sees the key but no Change key… button', async () => {
    applyRemoteAccess('read');
    const { w } = await settings({ 'teams.keys': () => ({ teams: [info('ENG')] }) });
    expect(w.get('[data-test=team-general-key]').text()).toBe('ENG');
    expect(w.find('[data-test=team-key-open]').exists()).toBe(false);
  });

  it('an older core without keys: no key, no button, the box as before', async () => {
    const { w } = await settings({});
    expect(w.find('[data-test=team-general-key]').exists()).toBe(false);
    expect(w.find('[data-test=team-key-open]').exists()).toBe(false);
    expect(w.get('[data-test=team-general-name]').text()).toBe('Web Platform');
    expect(w.find('[data-test=team-rename-open]').exists()).toBe(true);
  });

  it('a core that lists no row for this team shows no key and no button', async () => {
    const { w } = await settings({ 'teams.keys': () => ({ teams: [{ ...info('ENG'), name: 'Another team' }] }) });
    expect(w.find('[data-test=team-key-open]').exists()).toBe(false);
  });

  it('Teams > Team keys agrees: both read teams.keys, and a change emits changed so the page reads again', async () => {
    let key = 'ENG';
    const { w, of } = await settings({
      'teams.keys': () => ({ teams: [info(key)] }),
      'teams.setKey': (p: any) => { key = p.key; return info(key, ['ENG']); },
    });
    await w.get('[data-test=team-key-open]').trigger('click');
    await flushPromises();
    await w.get('[data-test=team-key-dialog-input]').setValue('web');
    await saveBtn(w).trigger('click');
    await flushPromises();
    expect(w.emitted('changed')).toBeTruthy();
    expect(w.get('[data-test=team-general-key]').text()).toBe(key);
    expect(of('teams.setKey')).toHaveLength(1);
  });
});
