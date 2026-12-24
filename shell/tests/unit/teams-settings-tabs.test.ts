// @vitest-environment happy-dom
// Settings > Teams: one group at a time, and Add or Edit of a member or a hire-list row opens a dialog that changes
// the list only. The page Save is still the one write for default agents, the hire list and member names.
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import { reactive, ref } from 'vue';
import HireListEditor from '../../src/renderer/src/components/HireListEditor.vue';
import TeamsSettings from '../../src/renderer/src/components/TeamsSettings.vue';
import type { HireRow, RoleRow, TeamDefaults } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

type Answer = (params: Record<string, unknown>) => unknown;
const ROLES: RoleRow[] = [
  { name: 'Developer', job: 'Writes the code.', agent: 'claude', model: 'opus' },
  { name: 'Tester', job: 'Checks the branch.', agent: 'codex', model: null },
];
const models: Answer = () => ({ models: ['opus', 'sonnet'], source: 'builtin' });

function fakeApi(answers: Record<string, Answer>) {
  const calls: { method: string; params: Record<string, unknown> | undefined }[] = [];
  const api = {
    call: async (method: string, params?: Record<string, unknown>) => {
      calls.push({ method, params });
      const answer = answers[method];
      if (!answer) throw new Error(`unexpected ${method}`);
      return answer(params ?? {});
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
  return { api, calls, of: (m: string) => calls.filter((c) => c.method === m) };
}

const defaults = (over: Partial<TeamDefaults> = {}): TeamDefaults => ({
  manager: { name: 'Lead', cli: 'codex' },
  members: [
    { name: 'Developer', cli: 'claude', onNewTeams: true },
    { name: 'Tester Ada', cli: 'codex', onNewTeams: false },
  ],
  memberNames: ['Amara', 'Tomas'],
  country: 'en-US',
  countries: [{ code: 'en-US', label: 'United States (US English)' }],
  usedCount: 1,
  hireList: [{ role: 'Developer', agent: 'claude', model: 'opus' }],
  ...over,
});

let wrappers: VueWrapper[] = [];
afterEach(() => { for (const w of wrappers) w.unmount(); wrappers = []; document.body.innerHTML = ''; });

async function open(over: Record<string, Answer> = {}, d = defaults()) {
  const f = fakeApi({
    'teams.defaults': () => d,
    'teams.setDefaults': () => ({ saved: true, rejected: [] }),
    'roles.list': () => ROLES.map((r) => ({ ...r })),
    'agentProfiles.list': () => [],
    'agents.models': models,
    ...over,
  });
  const w = mount(TeamsSettings, { props: { api: f.api }, attachTo: document.body });
  wrappers.push(w);
  await flushPromises();
  return { w, ...f };
}
const tab = (w: VueWrapper, id: string) => w.get(`[data-test=teams-tab-${id}]`);
const dialog = (w: VueWrapper) => w.find('[role=dialog]');
const escape = async () => { window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })); await flushPromises(); };
const focused = (test: string) => (document.activeElement as HTMLElement | null)?.getAttribute('data-test') === test;
const gone = (w: VueWrapper, id: string) => expect(w.find(`[data-test=${id}]`).exists(), id).toBe(false);

describe('Settings > Teams sub-tabs', () => {
  it('opens on Team keys, and the other groups are not in the page until their tab', async () => {
    const { w } = await open();
    expect(tab(w, 'keys').attributes('role')).toBe('tab');
    expect(tab(w, 'keys').attributes('aria-selected')).toBe('true');
    expect(tab(w, 'agents').attributes('aria-selected')).toBe('false');
    for (const id of ['teams-tab-keys', 'teams-tab-agents', 'teams-tab-hire', 'teams-tab-names', 'teams-tab-roles'])
      expect(w.get(`[data-test=${id}]`).attributes('role')).toBe('tab');
    gone(w, 'default-manager-name');
    gone(w, 'member-names');
    gone(w, 'default-hire');
    gone(w, 'roles');

    await tab(w, 'agents').trigger('click');
    expect(tab(w, 'agents').attributes('aria-selected')).toBe('true');
    expect(w.find('[data-test=default-manager-name]').exists()).toBe(true);
    gone(w, 'member-names');
    gone(w, 'default-hire');

    await tab(w, 'names').trigger('click');
    expect(w.find('[data-test=member-names]').exists()).toBe(true);
    gone(w, 'default-manager-name');
    gone(w, 'default-hire');

    await tab(w, 'hire').trigger('click');
    expect(w.find('[data-test=default-hire]').exists()).toBe(true);
    gone(w, 'member-names');
    gone(w, 'default-manager-name');

    await tab(w, 'roles').trigger('click');
    expect(w.find('[data-test=roles]').exists()).toBe(true);
    gone(w, 'default-hire');
  });

  it('hides the hire tab without a hire list, and the roles tab when the core has no roles', async () => {
    const noHire = await open({}, defaults({ hireList: undefined }));
    expect(noHire.w.find('[data-test=teams-tab-hire]').exists()).toBe(false);
    expect(noHire.w.find('[data-test=default-hire]').exists()).toBe(false);
    const noRoles = await open({ 'roles.list': () => { throw new Error('unknown method roles.list'); } });
    expect(noRoles.w.find('[data-test=teams-tab-roles]').exists()).toBe(false);
    expect(noRoles.w.find('[data-test=roles]').exists()).toBe(false);
  });

  it('an edit on any of the three shared tabs marks all three unsaved, and one Save writes all three', async () => {
    const { w, of } = await open();
    await tab(w, 'agents').trigger('click');
    await w.get('[data-test=default-manager-name]').setValue('Boss');
    for (const id of ['agents', 'hire', 'names']) expect(w.find(`[data-test=teams-unsaved-${id}]`).exists(), id).toBe(true);
    expect(w.find('[data-test=teams-unsaved-keys]').exists()).toBe(false);
    expect(w.get('[data-test=team-defaults-unsaved]').text()).toBe('Unsaved changes');

    await tab(w, 'hire').trigger('click');
    await w.get('[data-test=default-hire-edit-0]').trigger('click');
    await flushPromises();
    await w.get('[data-test=default-hire-agent]').setValue('codex');
    await w.get('[data-test=default-hire-save]').trigger('click');
    expect(of('teams.setDefaults')).toHaveLength(0);

    await tab(w, 'names').trigger('click');
    await w.get('[data-test=member-names]').setValue('Amara\nNoor');
    expect(w.get('[data-test=team-defaults-unsaved]').text()).toBe('Unsaved changes');
    await w.get('[data-test=team-defaults-save]').trigger('click');
    await flushPromises();
    expect(of('teams.setDefaults')).toHaveLength(1);
    expect(of('teams.setDefaults')[0]!.params).toMatchObject({
      manager: { name: 'Boss', cli: 'codex' },
      members: [
        { name: 'Developer', cli: 'claude', onNewTeams: true },
        { name: 'Tester Ada', cli: 'codex', onNewTeams: false },
      ],
      memberNamesText: 'Amara\nNoor',
      country: 'en-US',
      hireList: [{ role: 'Developer', agent: 'codex', model: null }],
    });
    expect(w.find('[data-test=teams-unsaved-names]').exists()).toBe(false);
    expect(w.find('[data-test=teams-unsaved-agents]').exists()).toBe(false);
    expect(w.get('[data-test=team-defaults-saved]').text()).toBe('Saved');
  });
});

describe('Add and Edit member', () => {
  it('opens a dialog on the name, and Save changes the row without writing', async () => {
    const { w, of } = await open();
    await tab(w, 'agents').trigger('click');
    expect(w.get('[data-test=default-member-label-0]').text()).toBe('Developer');
    expect(w.get('[data-test=default-member-agent-0]').text()).toBe('Claude Code');
    expect(w.get('[data-test=default-member-flag-0]').text()).toBe('On new teams');
    await w.get('[data-test=default-member-edit-0]').trigger('click');
    expect(dialog(w).find('h2').text()).toBe('Edit member');
    expect(focused('default-member-name')).toBe(true);
    expect((w.get('[data-test=default-member-name]').element as HTMLInputElement).value).toBe('Developer');
    expect((w.get('[data-test=default-member-cli]').element as HTMLSelectElement).value).toBe('claude');
    expect((w.get('[data-test=default-member-on]').element as HTMLInputElement).checked).toBe(true);
    await w.get('[data-test=default-member-name]').setValue('Writer');
    await w.get('[data-test=default-member-on]').setValue(false);
    await w.get('[data-test=default-member-save]').trigger('click');
    expect(dialog(w).exists()).toBe(false);
    expect(w.get('[data-test=default-member-label-0]').text()).toBe('Writer');
    expect(w.get('[data-test=default-member-flag-0]').text()).toBe('Offered');
    expect(of('teams.setDefaults')).toHaveLength(0);
    expect(w.find('[data-test=teams-unsaved-names]').exists()).toBe(true);
  });

  it('a blank name stays in the dialog with the problem, and adds nothing', async () => {
    const { w } = await open();
    await tab(w, 'agents').trigger('click');
    await w.get('[data-test=default-member-add]').trigger('click');
    expect(dialog(w).find('h2').text()).toBe('Add a member');
    expect(focused('default-member-name')).toBe(true);
    await w.get('[data-test=default-member-save]').trigger('click');
    expect(w.get('[data-test=default-member-problem]').text()).toBe('A name is required.');
    expect(dialog(w).exists()).toBe(true);
    expect(w.find('[data-test=default-member-2]').exists()).toBe(false);
  });

  it('Escape, the close control, the backdrop and Cancel add nothing', async () => {
    const { w, of } = await open();
    await tab(w, 'agents').trigger('click');
    const close = async (how: 'escape' | 'close' | 'backdrop' | 'cancel') => {
      await w.get('[data-test=default-member-add]').trigger('click');
      await w.get('[data-test=default-member-name]').setValue('Nobody');
      if (how === 'escape') await escape();
      else if (how === 'close') await w.get('[data-test=modal-close]').trigger('click');
      else if (how === 'backdrop') w.get('.backdrop').element.dispatchEvent(new MouseEvent('mousedown', { bubbles: true }));
      else await w.get('[data-test=default-member-cancel]').trigger('click');
      await flushPromises();
      expect(dialog(w).exists(), how).toBe(false);
      expect(w.find('[data-test=default-member-2]').exists(), how).toBe(false);
      expect(w.text(), how).not.toContain('Nobody');
    };
    await close('escape');
    await close('close');
    await close('backdrop');
    await close('cancel');
    expect(of('teams.setDefaults')).toHaveLength(0);
  });
});

describe('Add and Edit a hire-list row', () => {
  it('Teams opens a dialog; Escape adds nothing; a bad count stays inside; Save changes the list only', async () => {
    const { w, of } = await open();
    await tab(w, 'hire').trigger('click');
    expect(w.get('[data-test=default-hire-summary-0]').text()).toContain('Developer');
    expect(w.get('[data-test=default-hire-summary-0]').text()).toContain('opus');
    expect(w.find('[data-test=default-hire-role-0]').exists()).toBe(false);

    await w.get('[data-test=default-hire-add]').trigger('click');
    await flushPromises();
    expect(dialog(w).find('h2').text()).toBe('Add a role the Manager may hire');
    expect(focused('default-hire-role')).toBe(true);
    expect((w.get('[data-test=default-hire-role]').element as HTMLSelectElement).value).toBe('Tester');
    expect((w.get('[data-test=default-hire-agent]').element as HTMLSelectElement).value).toBe('codex');
    await escape();
    expect(dialog(w).exists()).toBe(false);
    expect(w.find('[data-test=default-hire-row-1]').exists()).toBe(false);
    expect(of('teams.setDefaults')).toHaveLength(0);

    await w.get('[data-test=default-hire-edit-0]').trigger('click');
    await flushPromises();
    expect(dialog(w).find('h2').text()).toBe('Edit a role the Manager may hire');
    await w.get('[data-test=default-hire-balance]').setValue('count');
    await w.get('[data-test=default-hire-number]').setValue('0');
    await w.get('[data-test=default-hire-save]').trigger('click');
    expect(w.get('[data-test=default-hire-problem]').text()).toBe('A count is a whole number from 1 to 40.');
    expect(dialog(w).exists()).toBe(true);
    await w.get('[data-test=default-hire-cancel]').trigger('click');
    expect(w.get('[data-test=default-hire-summary-0]').text()).toContain('Any number');

    await w.get('[data-test=default-hire-add]').trigger('click');
    await flushPromises();
    await w.get('[data-test=default-hire-save]').trigger('click');
    expect(dialog(w).exists()).toBe(false);
    expect(w.get('[data-test=default-hire-summary-1]').text()).toContain('Tester');
    expect(of('teams.setDefaults')).toHaveLength(0);
    expect(w.find('[data-test=teams-unsaved-agents]').exists()).toBe(true);
  });

  it('a count of 41 is refused in the dialog; 40 is taken and saved', async () => {
    const { w, of } = await open();
    await tab(w, 'hire').trigger('click');
    await w.get('[data-test=default-hire-edit-0]').trigger('click');
    await flushPromises();
    await w.get('[data-test=default-hire-balance]').setValue('count');
    expect(w.get('[data-test=default-hire-number]').attributes()).toMatchObject({ min: '1', max: '40' });
    await w.get('[data-test=default-hire-number]').setValue('41');
    await w.get('[data-test=default-hire-save]').trigger('click');
    expect(w.get('[data-test=default-hire-problem]').text()).toBe('A count is a whole number from 1 to 40.');
    expect(dialog(w).exists()).toBe(true);

    await w.get('[data-test=default-hire-number]').setValue('40');
    await w.get('[data-test=default-hire-save]').trigger('click');
    expect(dialog(w).exists()).toBe(false);
    expect(w.get('[data-test=default-hire-summary-0]').text()).toContain('Count 40');
    await w.get('[data-test=team-defaults-save]').trigger('click');
    await flushPromises();
    expect(of('teams.setDefaults')).toHaveLength(1);
    expect(of('teams.setDefaults')[0]!.params).toMatchObject({ hireList: [{ role: 'Developer', agent: 'claude', model: 'opus', count: 40 }] });
  });

  it('without the dialog the row stays inline and Add inserts it at once', async () => {
    const rows = reactive<HireRow[]>([{ role: 'Developer', agent: 'claude', model: 'opus' }]);
    const editorModels = {
      profiles: ref([]),
      defaultLabel: () => 'default',
      modelsOf: () => [{ model: 'opus', from: '', hint: '' }],
      offeredOf: () => () => true,
      loadModels: async () => {},
      loadProfiles: async () => {},
      agentReason: () => null,
      agentText: (_cli: string, label: string) => label,
    };
    const w = mount(HireListEditor, {
      props: {
        rows, roles: ROLES, testId: 'hire', api: fakeApi({}).api,
        agents: [{ id: 'claude', label: 'Claude Code' }, { id: 'codex', label: 'Codex (OpenAI)' }],
        models: editorModels as never,
      },
      attachTo: document.body,
    });
    wrappers.push(w);
    expect(w.find('[data-test=hire-role-0]').exists()).toBe(true);
    expect(w.find('[role=dialog]').exists()).toBe(false);
    await w.get('[data-test=hire-add]').trigger('click');
    expect(rows).toHaveLength(2);
    expect(rows[1]).toMatchObject({ role: 'Tester', agent: 'codex', model: null });
    expect(w.find('[role=dialog]').exists()).toBe(false);
  });
});
