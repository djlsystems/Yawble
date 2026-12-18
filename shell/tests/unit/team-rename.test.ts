// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import TeamRenameDialog from '../../src/renderer/src/components/TeamRenameDialog.vue';
import TeamManageDialog from '../../src/renderer/src/components/TeamManageDialog.vue';
import { teamNameProblem } from '../../src/renderer/src/teamName';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import type { TeamSummary } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// Settings > Team > Rename: a Modal dialog of its own (never an inline form) with the new name; the name's problem shows
// under the field as the person types, the core's refusal shows in the dialog after Rename and the dialog stays open;
// a rename closes it and the team's Settings shows the new name at once. A scripted fake core.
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

function open(answers: Record<string, Answer>) {
  const f = fakeApi(answers);
  const w = mount(TeamRenameDialog, { props: { team: { id: 'tm4', name: 'Web Platform' }, api: f.api }, attachTo: document.body });
  wrappers.push(w);
  return { w, ...f };
}
const save = (w: VueWrapper) => w.get('[data-test=team-rename-save]');
const disabled = (w: VueWrapper) => (save(w).element as HTMLButtonElement).disabled;

describe('the name as the window checks it', () => {
  it.each(['Web', ' Web Platform 2 ', 'Équipe Paiements', 'a.b', 'R&D'])('allows %j', (n) => expect(teamNameProblem(n)).toBeNull());
  it.each([
    ['', 'Give the team a name.'],
    ['   ', 'Give the team a name.'],
    ['Web/Platform', "A team name has no '/'."],
    ['/', "A team name has no '/'."],
  ])('refuses %j: %s', (n, why) => expect(teamNameProblem(n)).toBe(why));
});

describe('the Rename dialog', () => {
  it('is a Modal dialog that starts with the team\'s name, and Rename waits for a change', async () => {
    const { w } = open({});
    await flushPromises();
    expect(document.body.querySelector('[role=dialog]')?.getAttribute('aria-label')).toBe('Rename Web Platform');
    expect((w.get('[data-test=team-rename-name]').element as HTMLInputElement).value).toBe('Web Platform');
    expect(disabled(w)).toBe(true);
    await w.get('[data-test=team-rename-name]').setValue('  Web Platform  '); // the same name, trimmed
    expect(disabled(w)).toBe(true);
  });

  it('shows the name\'s problem as the person types and sends nothing', async () => {
    const { w, calls } = open({});
    await w.get('[data-test=team-rename-name]').setValue('Web/Platform');
    expect(w.get('[data-test=team-rename-error]').text()).toBe("A team name has no '/'.");
    expect(disabled(w)).toBe(true);
    await w.get('[data-test=team-rename-name]').setValue('   ');
    expect(w.get('[data-test=team-rename-error]').text()).toBe('Give the team a name.');
    await w.get('[data-test=team-rename-name]').trigger('keydown', { key: 'Enter' });
    await flushPromises();
    expect(calls).toEqual([]);
  });

  it('sends teams.rename {teamId, name} trimmed, then says the new name and closes', async () => {
    const { w, of } = open({ 'teams.rename': (p: any) => ({ teamId: p.teamId, name: p.name, key: 'WP', folder: 'Web Platform' }) });
    await w.get('[data-test=team-rename-name]').setValue('  Payments  ');
    expect(disabled(w)).toBe(false);
    await save(w).trigger('click');
    await flushPromises();
    expect(of('teams.rename').map((c) => c.params)).toEqual([{ teamId: 'tm4', name: 'Payments' }]);
    expect(w.emitted('renamed')).toEqual([['Payments']]);
    expect(w.emitted('close')).toHaveLength(1);
  });

  it('a letter-case change alone is a rename', async () => {
    const { w, of } = open({ 'teams.rename': (p: any) => ({ teamId: 'tm4', name: p.name, key: 'WP', folder: 'WP' }) });
    await w.get('[data-test=team-rename-name]').setValue('web platform');
    await w.get('[data-test=team-rename-name]').trigger('keydown', { key: 'Enter' });
    await flushPromises();
    expect(of('teams.rename')[0]!.params).toEqual({ teamId: 'tm4', name: 'web platform' });
  });

  it.each([
    ['exists', "there is already a team named 'Payments'. Choose another name."],
    ['busy', "'Web Platform' cannot be renamed while Developer is running. Wait for that to finish, or stop it, then try again. Nothing was changed."],
  ])('shows the core\'s %s refusal in the dialog, which stays open', async (code, text) => {
    const { w } = open({ 'teams.rename': () => { throw new Error(`CoreRpcError[${code}]: ${text}`); } });
    await w.get('[data-test=team-rename-name]').setValue('Payments');
    await save(w).trigger('click');
    await flushPromises();
    const error = w.get('[data-test=team-rename-error]');
    expect(error.text()).toBe(text);
    expect(error.attributes('role')).toBe('alert');
    expect(w.emitted('close')).toBeUndefined();
    expect(w.emitted('renamed')).toBeUndefined();
    expect(document.body.querySelector('[data-test=team-rename-error]')?.closest('[role=dialog]')).not.toBeNull();
  });

  it('Cancel closes it without a call', async () => {
    const { w, calls } = open({});
    await w.get('[data-test=team-rename-cancel]').trigger('click');
    expect(w.emitted('close')).toHaveLength(1);
    expect(calls).toEqual([]);
  });

  describe('while the rename runs, the dialog stays open', () => {
    function pending() {
      let reject!: (reason: Error) => void;
      let resolve!: (value: unknown) => void;
      const promise = new Promise((ok, fail) => { resolve = ok; reject = fail; });
      return { answer: () => promise, reject, resolve };
    }
    async function start(answer: Answer) {
      const o = open({ 'teams.rename': answer });
      await flushPromises();
      await o.w.get('[data-test=team-rename-name]').setValue('Payments');
      await save(o.w).trigger('click');
      await flushPromises();
      return o;
    }
    const busyText = "'Web Platform' cannot be renamed while Developer is running. Wait for that to finish, or stop it, then try again. Nothing was changed.";
    const tries: [string, (w: VueWrapper) => Promise<void>][] = [
      ['Escape', async () => { window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })); }],
      ['a backdrop click', async () => {
        const backdrop = document.body.querySelector('.backdrop') as HTMLElement;
        expect(backdrop).not.toBeNull();
        backdrop.dispatchEvent(new MouseEvent('mousedown', { bubbles: true }));
      }],
      ['the close button', async () => {
        const x = document.body.querySelector('[data-test=modal-close]') as HTMLButtonElement;
        expect(x).not.toBeNull();
        x.click();
      }],
      ['Cancel', async (w) => {
        const cancel = w.get('[data-test=team-rename-cancel]');
        expect((cancel.element as HTMLButtonElement).disabled).toBe(true);
        await cancel.trigger('click');
        (cancel.element as HTMLButtonElement).dispatchEvent(new MouseEvent('click', { bubbles: true }));
      }],
    ];

    it.each(tries)('%s does not close it, and a busy refusal is then shown in it', async (_name, attempt) => {
      const p = pending();
      const { w } = await start(p.answer);
      expect(save(w).attributes('aria-busy')).toBe('true');
      await attempt(w);
      await flushPromises();
      expect(w.emitted('close')).toBeUndefined();
      p.reject(new Error(`CoreRpcError[busy]: ${busyText}`));
      await flushPromises();
      expect(w.emitted('close')).toBeUndefined();
      expect(w.emitted('renamed')).toBeUndefined();
      expect(w.get('[data-test=team-rename-error]').text()).toBe(busyText);
      expect(document.body.querySelector('[data-test=team-rename-error]')?.closest('[role=dialog]')).not.toBeNull();
      // Once refused, Cancel works again.
      expect((w.get('[data-test=team-rename-cancel]').element as HTMLButtonElement).disabled).toBe(false);
      await w.get('[data-test=team-rename-cancel]').trigger('click');
      expect(w.emitted('close')).toHaveLength(1);
    });

    it('Escape during the rename does not close it; when the rename succeeds it closes once', async () => {
      const p = pending();
      const { w } = await start(p.answer);
      window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
      await flushPromises();
      expect(w.emitted('close')).toBeUndefined();
      p.resolve({ teamId: 'tm4', name: 'Payments', key: 'WP', folder: 'Web Platform' });
      await flushPromises();
      expect(w.emitted('renamed')).toEqual([['Payments']]);
      expect(w.emitted('close')).toHaveLength(1);
    });

    it('inside Settings > Team, Escape during the rename keeps the dialog, which then shows the refusal', async () => {
      const p = pending();
      const team = { id: 'tm4', name: 'Web Platform', members: 1, running: 0, queued: 0, repoPath: null } as unknown as TeamSummary;
      const f = fakeApi({
        'teams.quiet': () => ({ quiet: true, working: [], openDeliverables: [] }), 'teams.env': () => ({}), 'teams.agents': () => [],
        'teams.rename': p.answer,
      });
      const w = mount(TeamManageDialog, { props: { team, api: f.api }, attachTo: document.body, global: { stubs: { IntegrationDialog: true } } });
      wrappers.push(w);
      await flushPromises();
      await w.get('[data-test=team-rename-open]').trigger('click');
      await flushPromises();
      const dialog = w.getComponent(TeamRenameDialog);
      await dialog.get('[data-test=team-rename-name]').setValue('Payments');
      await dialog.get('[data-test=team-rename-save]').trigger('click');
      await flushPromises();
      window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
      await flushPromises();
      p.reject(new Error(`CoreRpcError[busy]: ${busyText}`));
      await flushPromises();
      expect(w.findComponent(TeamRenameDialog).exists()).toBe(true);
      expect(document.body.querySelector('[data-test=team-rename-error]')?.textContent).toBe(busyText);
      expect(w.emitted('close')).toBeUndefined();
    });
  });

  it('a Visitor over the Cloud Link cannot rename', async () => {
    applyRemoteAccess('read');
    const { w, calls } = open({});
    await flushPromises();
    await w.get('[data-test=team-rename-name]').setValue('Payments');
    await save(w).trigger('click');
    await flushPromises();
    expect(calls).toEqual([]);
  });
});

describe('Settings > Team', () => {
  const team = { id: 'tm4', name: 'Web Platform', members: 1, running: 0, queued: 0, repoPath: null } as unknown as TeamSummary;
  const answers: Record<string, Answer> = {
    'teams.quiet': () => ({ quiet: true, working: [], openDeliverables: [] }), 'teams.env': () => ({}), 'teams.agents': () => [],
    'teams.rename': (p: any) => ({ teamId: 'tm4', name: p.name, key: 'WP', folder: 'Web Platform' }),
  };

  it('Rename opens the dialog; a rename shows the new name in Settings at once and tells the page', async () => {
    const f = fakeApi(answers);
    const w = mount(TeamManageDialog, { props: { team, api: f.api }, attachTo: document.body, global: { stubs: { IntegrationDialog: true } } });
    wrappers.push(w);
    await flushPromises();
    expect(document.body.querySelector('[data-test=team-rename]')).toBeNull();
    await w.get('[data-test=team-rename-open]').trigger('click');
    await flushPromises();
    const dialog = w.getComponent(TeamRenameDialog);
    await dialog.get('[data-test=team-rename-name]').setValue('Payments');
    await dialog.get('[data-test=team-rename-save]').trigger('click');
    await flushPromises();
    expect(f.of('teams.rename').map((c) => c.params)).toEqual([{ teamId: 'tm4', name: 'Payments' }]);
    expect(w.findComponent(TeamRenameDialog).exists()).toBe(false);
    expect(w.get('[data-test=team-general-name]').text()).toBe('Payments');
    expect(w.emitted('changed')!.length).toBeGreaterThan(0);
  });
});
