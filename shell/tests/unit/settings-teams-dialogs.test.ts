// @vitest-environment happy-dom
// Settings and Teams: every add and edit opens a dialog (Modal.vue), never a form inline in the page. For each one: its
// button opens the dialog with a title naming what is added or edited and the focus in the first field; Save calls the
// same method as before and closes the dialog; Cancel, Escape and the dialog's close button close it without saving;
// a refused save keeps the dialog open with the error in it. The New member dialog (TeamView) is covered the same way in
// member-tile-grid.test.ts. A scripted fake core only: no agent, no network.
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import SettingsView from '../../src/renderer/src/components/SettingsView.vue';
import WatchesSection from '../../src/renderer/src/components/WatchesSection.vue';
import TeamReadWeb from '../../src/renderer/src/components/TeamReadWeb.vue';
import TriggersDialog from '../../src/renderer/src/components/TriggersDialog.vue';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import { TEAM_READ_WEB, TEAM_READ_WEB_ADD_PASSTHROUGH, TEAM_READ_WEB_SITES } from '../../src/shared/coreTypes';
import type { AgentCard, ReadWebState, RoleRow, TeamDefaults, TeamSummary, Trigger } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

type Answer = (params: any) => unknown;
function fakeApi(answers: Record<string, Answer>) {
  const calls: { method: string; params: any }[] = [];
  const api: YawbleApi = {
    getInfo: async () => { throw new Error('no'); },
    getAvailableBackends: async () => [],
    call: async (method: string, params?: Record<string, unknown>) => {
      calls.push({ method, params });
      const answer = answers[method];
      if (!answer) throw new Error(`unexpected ${method}`);
      return answer(params) as any;
    },
    onEvent: () => () => {},
    openTerminal: async () => {},
    pickFolder: async () => null,
  };
  return { api, calls, of: (m: string) => calls.filter((c) => c.method === m) };
}

let wrappers: VueWrapper[] = [];
afterEach(() => { for (const w of wrappers) w.unmount(); wrappers = []; applyRemoteAccess('full'); document.body.innerHTML = ''; });
const keep = <T extends VueWrapper>(w: T) => { wrappers.push(w); return w; };
const dialogs = (w: VueWrapper) => w.findAll('[role=dialog]');
const topDialog = (w: VueWrapper) => dialogs(w).at(-1)!;
async function escape(w: VueWrapper) {
  window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
  await w.vm.$nextTick();
}

const team = { id: 'tm1', name: 'payments', repoPath: null, members: 2, running: 0, queued: 0 } as TeamSummary;

describe('Settings > Teams > Roles: Add a role and Edit open the role dialog', () => {
  const ROLES: RoleRow[] = [
    { name: 'Developer', job: 'Writes the code.', agent: 'claude', model: 'opus' },
    { name: 'Tester', job: 'Checks the branches.', agent: 'claude', model: null },
  ];
  const defaults = (): TeamDefaults => ({
    manager: { name: 'Manager', cli: 'claude' }, members: [], memberNames: ['Amara'], country: 'en-US',
    countries: [{ code: 'en-US', label: 'United States (US English)' }], usedCount: 0, hireList: [],
  });
  function rolesApi(refuse?: string) {
    let roles = ROLES.map((r) => ({ ...r }));
    return fakeApi({
      'teams.defaults': () => defaults(), 'agentProfiles.list': () => [],
      'agents.models': () => ({ models: ['opus', 'sonnet'], source: 'builtin' }),
      'roles.list': () => roles.map((r) => ({ ...r })),
      'roles.save': (p) => {
        if (refuse) throw new Error(refuse);
        const row = { name: p.name, job: p.job, agent: p.agent, model: p.model };
        const at = roles.findIndex((r) => r.name === (p.originalName ?? p.name));
        if (at >= 0) roles[at] = row; else roles = [...roles, row];
        return row;
      },
      'roles.remove': () => ({}),
    });
  }
  async function open(f: ReturnType<typeof rolesApi>) {
    const w = keep(mount(SettingsView, { props: { api: f.api, tab: 'teams', teams: [] }, attachTo: document.body }));
    await flushPromises();
    await w.get('[data-test=teams-tab-roles]').trigger('click');
    await flushPromises();
    return w;
  }

  it('no role form is in the page until a button opens the dialog', async () => {
    const w = await open(rolesApi());
    expect(w.find('[data-test=role-form]').exists()).toBe(false);
    expect(w.find('[data-test=role-name]').exists()).toBe(false);
  });

  it('Add a role opens "Add a role" with the focus on the name; Save calls roles.save and closes it', async () => {
    const f = rolesApi();
    const w = await open(f);
    await w.get('[data-test=role-add]').trigger('click');
    await flushPromises();
    expect(topDialog(w).attributes('aria-label')).toBe('Add a role');
    expect(topDialog(w).find('[data-test=role-form]').exists()).toBe(true);
    expect(document.activeElement).toBe(w.get('[data-test=role-name]').element);
    await w.get('[data-test=role-name]').setValue('Writer');
    await w.get('[data-test=role-job]').setValue('Writes the docs.');
    await w.get('[data-test=role-save]').trigger('click');
    await flushPromises();
    expect(f.of('roles.save').map((c) => c.params)).toEqual([{ name: 'Writer', job: 'Writes the docs.', agent: 'claude', model: null }]);
    expect(dialogs(w)).toHaveLength(0);
    expect(w.get('[data-test="role-Writer"]').text()).toContain('Writes the docs.');
  });

  it('Edit opens "Edit role Tester" from the role; Save names the original and closes it', async () => {
    const f = rolesApi();
    const w = await open(f);
    await w.get('[data-test="role-edit-Tester"]').trigger('click');
    await flushPromises();
    expect(topDialog(w).attributes('aria-label')).toBe('Edit role Tester');
    expect((w.get('[data-test=role-name]').element as HTMLInputElement).value).toBe('Tester');
    await w.get('[data-test=role-name]').setValue('QA');
    // The title keeps the role being edited while its name is typed over.
    expect(topDialog(w).attributes('aria-label')).toBe('Edit role Tester');
    await w.get('[data-test=role-save]').trigger('click');
    await flushPromises();
    expect(f.of('roles.save')[0]!.params).toEqual({ name: 'QA', job: 'Checks the branches.', agent: 'claude', model: null, originalName: 'Tester' });
    expect(dialogs(w)).toHaveLength(0);
  });

  it('Cancel, Escape and the close button close it without saving', async () => {
    const f = rolesApi();
    const w = await open(f);
    for (const close of [
      () => w.get('[data-test=role-cancel]').trigger('click'),
      () => escape(w),
      () => w.get('[data-test=modal-close]').trigger('click'),
    ]) {
      await w.get('[data-test=role-add]').trigger('click');
      await w.get('[data-test=role-name]').setValue('Writer');
      await close();
      await flushPromises();
      expect(dialogs(w)).toHaveLength(0);
    }
    expect(f.of('roles.save')).toEqual([]);
    expect(w.find('[data-test="role-Writer"]').exists()).toBe(false);
  });

  it('a refused save keeps the dialog open with the error in it and what was typed', async () => {
    const f = rolesApi('A role named Developer already exists.');
    const w = await open(f);
    await w.get('[data-test=role-add]').trigger('click');
    await w.get('[data-test=role-name]').setValue('Developer');
    await w.get('[data-test=role-save]').trigger('click');
    await flushPromises();
    expect(topDialog(w).get('[data-test=role-form-error]').text()).toContain('already exists');
    expect(w.find('[data-test=roles-error]').exists()).toBe(false);
    expect((w.get('[data-test=role-name]').element as HTMLInputElement).value).toBe('Developer');
    expect((w.get('[data-test=role-save]').element as HTMLButtonElement).disabled).toBe(false);
    // Cancel then drops the error with the dialog.
    await w.get('[data-test=role-cancel]').trigger('click');
    expect(w.find('[data-test=roles-error]').exists()).toBe(false);
  });
});

describe('Triggers > Watches: New watch opens the watch dialog', () => {
  function watchApi(refuse?: string) {
    return fakeApi({
      'integrations.watches': () => [],
      'integrations.list': () => ({ integrations: [{ name: 'gh', all: true, teams: [] }] }),
      'integrations.saveWatch': () => { if (refuse) throw new Error(refuse); return {}; },
    });
  }
  async function open(f: ReturnType<typeof watchApi>) {
    const w = keep(mount(WatchesSection, { props: { api: f.api, team }, attachTo: document.body }));
    await flushPromises();
    return w;
  }

  it('New watch opens "New watch · payments" with the focus on the name; Save calls integrations.saveWatch and closes it', async () => {
    const f = watchApi();
    const w = await open(f);
    expect(w.find('[data-test=watch-name]').exists()).toBe(false);
    await w.get('[data-test=watch-new]').trigger('click');
    expect(topDialog(w).attributes('aria-label')).toBe('New watch · payments');
    expect(document.activeElement).toBe(w.get('[data-test=watch-name]').element);
    await w.get('[data-test=watch-name]').setValue('open PRs');
    await w.get('[data-test=watch-save]').trigger('click');
    await flushPromises();
    expect(f.of('integrations.saveWatch').map((c) => c.params)).toEqual([{
      teamId: 'tm1', name: 'open PRs', integration: 'gh', args: ['pr', 'list', '--state', 'open', '--json', 'number,title,url,author'],
      keyField: 'number', eventName: 'payments.open-prs', intervalSec: 300,
    }]);
    expect(dialogs(w)).toHaveLength(0);
  });

  it('Cancel, Escape and the close button close it without saving', async () => {
    const f = watchApi();
    const w = await open(f);
    for (const close of [
      () => w.get('[data-test=watch-cancel]').trigger('click'),
      () => escape(w),
      () => w.get('[data-test=modal-close]').trigger('click'),
    ]) {
      await w.get('[data-test=watch-new]').trigger('click');
      await w.get('[data-test=watch-name]').setValue('open PRs');
      await close();
      expect(dialogs(w)).toHaveLength(0);
    }
    expect(f.of('integrations.saveWatch')).toEqual([]);
  });

  it('a refused save keeps the dialog open with the error in it', async () => {
    const w = await open(watchApi('gh pr list is not allowed for payments without asking.'));
    await w.get('[data-test=watch-new]').trigger('click');
    await w.get('[data-test=watch-name]').setValue('open PRs');
    await w.get('[data-test=watch-save]').trigger('click');
    await flushPromises();
    expect(topDialog(w).get('[data-test=watch-form-error]').text()).toContain('not allowed');
    expect(w.find('[data-test=watches-error]').exists()).toBe(false);
    expect((w.get('[data-test=watch-name]').element as HTMLInputElement).value).toBe('open PRs');
  });
});

describe('Team settings > Read the web: Add a passthrough host opens a dialog', () => {
  function webApi() {
    const state: ReadWebState = {
      on: false, passthrough: [], risks: { repository: false, variables: [], connections: [], any: false },
      limits: { methods: ['GET', 'HEAD'], maxUrlBytes: 2048, maxResponseBytes: 1, maxRunBytes: 1 },
    };
    return fakeApi({
      [TEAM_READ_WEB]: () => structuredClone(state),
      [TEAM_READ_WEB_SITES]: () => ({ sites: [] }),
      [TEAM_READ_WEB_ADD_PASSTHROUGH]: (p) => { state.passthrough.push(p.host); return structuredClone(state); },
    });
  }

  it('opens with the focus on the host; Cancel, Escape and the close button add nothing', async () => {
    const f = webApi();
    const w = keep(mount(TeamReadWeb, { props: { teamId: 'tm4', api: f.api }, attachTo: document.body }));
    await flushPromises();
    for (const close of [
      () => w.get('[data-test=read-web-passthrough-cancel]').trigger('click'),
      () => escape(w),
      () => w.get('[data-test=modal-close]').trigger('click'),
    ]) {
      await w.get('[data-test=read-web-passthrough-new]').trigger('click');
      expect(topDialog(w).attributes('aria-label')).toBe('Add a passthrough host');
      expect(document.activeElement).toBe(w.get('[data-test=read-web-passthrough-host]').element);
      await w.get('[data-test=read-web-passthrough-host]').setValue('pinned.example.com');
      await close();
      expect(dialogs(w)).toHaveLength(0);
    }
    expect(f.of(TEAM_READ_WEB_ADD_PASSTHROUGH)).toEqual([]);
    // Add (the button) calls the same method and closes it.
    await w.get('[data-test=read-web-passthrough-new]').trigger('click');
    await w.get('[data-test=read-web-passthrough-host]').setValue('pinned.example.com');
    await w.get('[data-test=read-web-passthrough-add]').trigger('click');
    await flushPromises();
    expect(f.of(TEAM_READ_WEB_ADD_PASSTHROUGH).map((c) => c.params)).toEqual([{ teamId: 'tm4', host: 'pinned.example.com' }]);
    expect(dialogs(w)).toHaveLength(0);
  });
});

describe('Triggers: New trigger and Edit open the trigger dialog over the list', () => {
  const card = (id: number, name: string, role: 'manager' | 'member'): AgentCard => ({
    member: { id, teamId: 'tm1', team: 'payments', name, role, cli: 'claude', instructions: '', model: '', credential: 'default' },
    state: 'idle', queuePosition: null, queueLength: 0, queuedInstructions: 0, statusLine: null, runId: null, runStartedAt: null,
    lastRunState: null, lastRunReason: null, net: 'model + bus', wallTimeout: '2 h', loosened: [], policyProblems: [],
  } as AgentCard);
  const nightly: Trigger = {
    id: 7, teamId: 'tm1', memberId: 2, name: 'nightly', instruction: 'Check the build.', onlyWhenIdle: true, enabled: true,
    schedule: { kind: 'every', intervalSec: 86400, cron: null, timezone: null, fireAt: null },
    nextDueAt: null, lastFiredAt: null, lastOutcome: null, lastReason: null, lastSeq: null, missedCount: 0, wakeManager: 'onHandbackOrFailure',
  };
  function trigApi(refuse?: string) {
    return fakeApi({
      'triggers.list': () => [nightly],
      'triggers.preview': () => ({ error: null, next: [] }),
      'triggers.save': (p) => { if (refuse) throw new Error(refuse); return { ...nightly, ...p, id: p.id ?? 8 }; },
      'integrations.watches': () => [], 'integrations.list': () => ({ integrations: [] }),
    });
  }
  async function open(f: ReturnType<typeof trigApi>) {
    const w = keep(mount(TriggersDialog, { props: { api: f.api, team, agents: [card(1, 'Manager', 'manager'), card(2, 'Ada', 'member')] }, attachTo: document.body }));
    await flushPromises();
    return w;
  }

  it('New trigger opens "New trigger · payments" over the list, the focus on the name; Save calls triggers.save and closes only it', async () => {
    const f = trigApi();
    const w = await open(f);
    expect(dialogs(w)).toHaveLength(1);
    await w.get('[data-test=trigger-new]').trigger('click');
    await flushPromises();
    expect(dialogs(w)).toHaveLength(2);
    expect(topDialog(w).attributes('aria-label')).toBe('New trigger · payments');
    // The list stays under it.
    expect(w.find('[data-test=triggers-table]').exists()).toBe(true);
    expect(document.activeElement).toBe(w.get('[data-test=trigger-name]').element);
    await w.get('[data-test=trigger-name]').setValue('weekly');
    await w.get('[data-test=trigger-instruction]').setValue('Report.');
    await w.get('[data-test=trigger-save]').trigger('click');
    await flushPromises();
    expect(f.of('triggers.save')).toHaveLength(1);
    expect(f.of('triggers.save')[0]!.params).toMatchObject({ id: null, name: 'weekly', memberId: 1, kind: 'every', instruction: 'Report.' });
    expect(dialogs(w)).toHaveLength(1);
    expect(w.get('[data-test=triggers-note]').text()).toContain('Saved weekly');
  });

  it('Edit opens "Edit trigger nightly" from the trigger', async () => {
    const f = trigApi();
    const w = await open(f);
    await w.get('[data-test=trigger-edit]').trigger('click');
    expect(topDialog(w).attributes('aria-label')).toBe('Edit trigger nightly');
    expect((w.get('[data-test=trigger-name]').element as HTMLInputElement).value).toBe('nightly');
    await w.get('[data-test=trigger-save]').trigger('click');
    await flushPromises();
    expect(f.of('triggers.save')[0]!.params).toMatchObject({ id: 7, name: 'nightly', memberId: 2 });
    expect(dialogs(w)).toHaveLength(1);
  });

  it('Cancel, Escape and the close button close the trigger dialog only, without saving', async () => {
    const f = trigApi();
    const w = await open(f);
    for (const close of [
      () => w.get('[data-test=trigger-cancel]').trigger('click'),
      () => escape(w),
      () => topDialog(w).get('[data-test=modal-close]').trigger('click'),
    ]) {
      await w.get('[data-test=trigger-edit]').trigger('click');
      expect(dialogs(w)).toHaveLength(2);
      await close();
      expect(dialogs(w)).toHaveLength(1);
      expect(w.emitted('close')).toBeUndefined();
    }
    expect(f.of('triggers.save')).toEqual([]);
  });

  it('a refused save keeps the trigger dialog open with the error in it', async () => {
    const w = await open(trigApi('cron is not valid'));
    await w.get('[data-test=trigger-edit]').trigger('click');
    await w.get('[data-test=trigger-save]').trigger('click');
    await flushPromises();
    expect(dialogs(w)).toHaveLength(2);
    expect(topDialog(w).get('[data-test=trigger-form-error]').text()).toContain('cron is not valid');
    expect(w.find('[data-test=triggers-error]').exists()).toBe(false);
  });
});
