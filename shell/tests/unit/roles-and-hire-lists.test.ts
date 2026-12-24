// @vitest-environment happy-dom
import { asLoose } from './loose-call';
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it, vi } from 'vitest';
import SettingsView from '../../src/renderer/src/components/SettingsView.vue';
import NewTeamDialog from '../../src/renderer/src/components/NewTeamDialog.vue';
import TeamManageDialog from '../../src/renderer/src/components/TeamManageDialog.vue';
import TeamMembers from '../../src/renderer/src/components/TeamMembers.vue';
import { hireRoleOf } from '../../src/renderer/src/agentModels';
import { applyRemoteAccess, READ_ONLY_TITLE } from '../../src/renderer/src/remoteAccess';
import type { HireRow, RoleRow, TeamDefaults, TeamHireRow, TeamSummary } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// Roles and hire lists: the role catalog (Settings > Teams > Roles), the default hire list (Settings > Teams), a team's hire list (Team
// settings > Hiring), the role picker and "Who the Manager may hire" on New team, and the role on a member's tile.
// A scripted fake core: no agent, no network.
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

const ROLES: RoleRow[] = [
  { name: 'Developer', job: 'Writes the code and its unit tests on its own branch.', agent: 'claude', model: 'opus' },
  { name: 'Tester', job: 'Builds the branches and checks them end to end.', agent: 'codex', model: null },
  { name: 'Reviewer', job: 'Reviews a branch for correctness.', agent: 'claude', model: 'sonnet' },
];
const models: Answer = (p) => ({ models: p.cli === 'claude' ? ['opus', 'sonnet', 'haiku'] : ['gpt-5.5', 'gpt-5.5-mini'], source: 'builtin' });

const defaults = (over: Partial<TeamDefaults> = {}): TeamDefaults => ({
  manager: { name: 'Manager', cli: 'claude' }, members: [], memberNames: ['Amara'], country: 'en-US',
  countries: [{ code: 'en-US', label: 'United States (US English)' }], usedCount: 0,
  hireList: [{ role: 'Developer', agent: 'claude', model: 'opus' }],
  ...over,
});

let wrappers: VueWrapper[] = [];
afterEach(() => { for (const w of wrappers) w.unmount(); wrappers = []; applyRemoteAccess('full'); document.body.innerHTML = ''; });
const keep = <T extends VueWrapper>(w: T) => { wrappers.push(w); return w; };
const val = (w: VueWrapper, t: string) => (w.get(`[data-test="${t}"]`).element as HTMLInputElement).value;

describe('Settings > Teams > Roles', () => {
  function rolesApi(over: Record<string, Answer> = {}) {
    let roles = ROLES.map((r) => ({ ...r }));
    return fakeApi({
      'teams.defaults': () => defaults(), 'agentProfiles.list': () => [], 'agents.models': models,
      'roles.list': () => roles.map((r) => ({ ...r })),
      'roles.save': (p) => {
        const row = { name: p.name, job: p.job, agent: p.agent, model: p.model };
        const at = roles.findIndex((r) => r.name === (p.originalName ?? p.name));
        if (at >= 0) roles[at] = row; else roles.push(row);
        return row;
      },
      'roles.remove': (p) => {
        if (p.name === 'Developer') throw new Error('Developer is on the hire list of payments and web; take it off there first.');
        roles = roles.filter((r) => r.name !== p.name);
        return {};
      },
      ...over,
    });
  }
  async function open(f: ReturnType<typeof rolesApi>) {
    const w = keep(mount(SettingsView, { props: { api: f.api, tab: 'teams', teams: [] } }));
    await flushPromises();
    if (w.find('[data-test=teams-tab-roles]').exists()) await w.get('[data-test=teams-tab-roles]').trigger('click');
    return w;
  }

  it('lists the roles with their job, agent and model', async () => {
    const w = await open(rolesApi());
    const dev = w.get('[data-test="role-Developer"]').text();
    expect(dev).toContain('Developer');
    expect(dev).toContain('Writes the code and its unit tests');
    expect(dev).toContain('Claude Code · opus');
    expect(w.get('[data-test="role-Tester"]').text()).toContain('Codex (OpenAI) · agent default');
  });

  it('adds a role: one word, its job, agent and model, saved at once with roles.save', async () => {
    const f = rolesApi();
    const w = await open(f);
    await w.get('[data-test=role-add]').trigger('click');
    await w.get('[data-test=role-name]').setValue('Two words');
    expect(w.find('[data-test=role-name-warn]').exists()).toBe(true);
    expect((w.get('[data-test=role-save]').element as HTMLButtonElement).disabled).toBe(true);
    await w.get('[data-test=role-name]').setValue('Writer');
    await w.get('[data-test=role-job]').setValue('Writes the docs.');
    await w.get('[data-test=role-agent]').setValue('codex');
    await flushPromises();
    await w.get('[data-test=role-model]').setValue('gpt-5.5-mini');
    await w.get('[data-test=role-save]').trigger('click');
    await flushPromises();
    expect(f.of('roles.save')[0].params).toEqual({ name: 'Writer', job: 'Writes the docs.', agent: 'codex', model: 'gpt-5.5-mini' });
    expect(w.find('[data-test=role-form]').exists()).toBe(false);
    expect(w.get('[data-test="role-Writer"]').text()).toContain('Writes the docs.');
  });

  it('edits a role: the form starts from it and roles.save names the original', async () => {
    const f = rolesApi();
    const w = await open(f);
    await w.get('[data-test="role-edit-Tester"]').trigger('click');
    expect(val(w, 'role-name')).toBe('Tester');
    expect(val(w, 'role-agent')).toBe('codex');
    expect(val(w, 'role-model')).toBe('');
    await w.get('[data-test=role-name]').setValue('QA');
    await w.get('[data-test=role-save]').trigger('click');
    await flushPromises();
    expect(f.of('roles.save')[0].params).toEqual({ name: 'QA', job: ROLES[1].job, agent: 'codex', model: null, originalName: 'Tester' });
    expect(w.find('[data-test="role-QA"]').exists()).toBe(true);
    expect(w.find('[data-test="role-Tester"]').exists()).toBe(false);
  });

  it('removes a role, and shows a refusal naming the teams as it is', async () => {
    const f = rolesApi();
    const w = await open(f);
    await w.get('[data-test="role-remove-Reviewer"]').trigger('click');
    await flushPromises();
    expect(f.of('roles.remove')[0].params).toEqual({ name: 'Reviewer' });
    expect(w.find('[data-test="role-Reviewer"]').exists()).toBe(false);
    await w.get('[data-test="role-remove-Developer"]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=roles-error]').text()).toContain('Developer is on the hire list of payments and web; take it off there first.');
    expect(w.find('[data-test="role-Developer"]').exists()).toBe(true);
  });

  it('an older core without roles shows no Roles section', async () => {
    const f = rolesApi({ 'roles.list': () => { throw new Error('unknown method roles.list'); } });
    const w = await open(f);
    expect(w.find('[data-test=teams-tab-roles]').exists()).toBe(false);
    expect(w.find('[data-test=roles]').exists()).toBe(false);
  });
});

describe('Settings > Teams: the default hire list', () => {
  function api(d = defaults()) {
    let saved = d;
    return fakeApi({
      'teams.defaults': () => saved, 'agentProfiles.list': () => [], 'agents.models': models, 'roles.list': () => ROLES,
      'teams.setDefaults': (p) => { saved = { ...saved, hireList: p.hireList }; return { saved: true, rejected: [] }; },
    });
  }

  it('shows the saved rows, adds one from a role, and Save sends hireList', async () => {
    const f = api();
    const w = keep(mount(SettingsView, { props: { api: f.api, tab: 'teams', teams: [] } }));
    await flushPromises();
    await w.get('[data-test=teams-tab-hire]').trigger('click');
    expect(w.get('[data-test=default-hire-summary-0]').text()).toContain('Developer');
    expect(w.get('[data-test=default-hire-summary-0]').text()).toContain('opus');
    expect(w.find('[data-test=default-hire-max-0]').exists()).toBe(false);
    await w.get('[data-test=default-hire-edit-0]').trigger('click');
    await flushPromises();
    expect(val(w, 'default-hire-role')).toBe('Developer');
    expect(val(w, 'default-hire-model')).toBe('opus');
    expect(w.find('[data-test=default-hire-number]').exists()).toBe(false); // no setting: no number
    await w.get('[data-test=default-hire-cancel]').trigger('click');
    await w.get('[data-test=default-hire-add]').trigger('click');
    await flushPromises();
    // The first role not on the list yet, with its suggested agent and model.
    expect(val(w, 'default-hire-role')).toBe('Tester');
    expect(val(w, 'default-hire-agent')).toBe('codex');
    await w.get('[data-test=default-hire-save]').trigger('click');
    await w.get('[data-test=team-defaults-save]').trigger('click');
    await flushPromises();
    expect(f.of('teams.setDefaults')[0].params.hireList).toEqual([
      { role: 'Developer', agent: 'claude', model: 'opus' },
      { role: 'Tester', agent: 'codex', model: null },
    ]);
  });

  it('an empty list says the Manager may hire any agent', async () => {
    const w = keep(mount(SettingsView, { props: { api: api(defaults({ hireList: [] })).api, tab: 'teams', teams: [] } }));
    await flushPromises();
    await w.get('[data-test=teams-tab-hire]').trigger('click');
    expect(w.get('[data-test=default-hire-empty]').text()).toContain('the Manager may hire any agent');
  });

  it('an older core without a default hire list: no section, and Save sends no hireList', async () => {
    const f = api(defaults({ hireList: undefined }));
    const w = keep(mount(SettingsView, { props: { api: f.api, tab: 'teams', teams: [] } }));
    await flushPromises();
    expect(w.find('[data-test=teams-tab-hire]').exists()).toBe(false);
    expect(w.find('[data-test=default-hire]').exists()).toBe(false);
    await w.get('[data-test=teams-tab-agents]').trigger('click');
    await w.get('[data-test=team-defaults-save]').trigger('click');
    await flushPromises();
    expect('hireList' in f.of('teams.setDefaults')[0].params).toBe(false);
  });
});

describe('New team: role picker and who the Manager may hire', () => {
  async function dialog(over: Record<string, Answer> = {}) {
    const f = fakeApi({
      'agentProfiles.list': () => [], 'agents.models': models, 'roles.list': () => ROLES, 'teams.defaults': () => defaults(),
      'teams.create': () => ({ teamId: 'tm9' }), ...over,
    });
    const w = keep(mount(NewTeamDialog, { props: { api: f.api }, attachTo: document.body }));
    await flushPromises();
    return { w, ...f };
  }

  it('picking a role fills the row\'s agent and model (and a blank name); both stay editable; create sends the role', async () => {
    const { w, of } = await dialog();
    await w.get('[data-test=add-member-row]').trigger('click');
    await flushPromises();
    const roleOptions = w.findAll('[data-test=member-role-0] option').map((o) => o.text());
    expect(roleOptions).toEqual(['no role', 'Developer', 'Tester', 'Reviewer']);
    await w.get('[data-test=member-role-0]').setValue('Reviewer');
    await flushPromises();
    expect(val(w, 'member-cli-0')).toBe('claude');
    expect(val(w, 'member-model-0')).toBe('sonnet');
    expect(val(w, 'member-name-0')).toBe('Reviewer');
    await w.get('[data-test=member-role-0]').setValue('Tester');
    await flushPromises();
    expect(val(w, 'member-cli-0')).toBe('codex');
    expect(val(w, 'member-model-0')).toBe('');
    expect(val(w, 'member-name-0')).toBe('Reviewer'); // a typed name is kept
    // Still editable after the role filled them.
    await w.get('[data-test=member-name-0]').setValue('Tester');
    await w.get('[data-test=member-cli-0]').setValue('claude');
    await flushPromises();
    await w.get('[data-test=member-model-0]').setValue('haiku');
    await w.get('[data-test=team-name]').setValue('alpha');
    await w.get('[data-test=team-no-repo]').setValue(true); // a team with no code: the explicit choice
    await w.get('[data-test=create-team]').trigger('click');
    await flushPromises();
    expect(of('teams.create')[0].params.members).toEqual([{ name: 'Tester', cli: 'claude', model: 'haiku', role: 'Tester' }]);
  });

  it('a row with a role and no name is sent (the core names it); one with neither is left out', async () => {
    const { w, of } = await dialog();
    await w.get('[data-test=add-member-row]').trigger('click');
    await w.get('[data-test=add-member-row]').trigger('click');
    await w.get('[data-test=member-role-1]').setValue('Reviewer');
    await w.get('[data-test=member-name-1]').setValue('  ');
    await w.get('[data-test=team-name]').setValue('alpha');
    await w.get('[data-test=team-no-repo]').setValue(true);
    await w.get('[data-test=create-team]').trigger('click');
    await flushPromises();
    expect(of('teams.create')[0].params.members).toEqual([{ cli: 'claude', model: 'sonnet', role: 'Reviewer' }]);
  });

  describe('a refused member row', () => {
    const TOP = 'Fix or remove the member marked below, then create the team.';
    /** Rows: 0 blank (never sent), 1 "Tester", 2 "challengerx"; Create is refused with `message`. */
    async function refused(message: string) {
      let answer = message;
      const d = await dialog({ 'teams.create': () => { if (answer) throw new Error(answer); return { teamId: 'tm9' }; } });
      for (let i = 0; i < 3; i++) await d.w.get('[data-test=add-member-row]').trigger('click');
      await d.w.get('[data-test=member-name-1]').setValue('Tester');
      await d.w.get('[data-test=member-name-2]').setValue('challengerx');
      await d.w.get('[data-test=team-name]').setValue('alpha');
      await d.w.get('[data-test=team-no-repo]').setValue(true);
      const create = async () => { await d.w.get('[data-test=create-team]').trigger('click'); await flushPromises(); };
      await create();
      return { ...d, create, setAnswer: (m: string) => { answer = m; } };
    }
    const errors = (w: VueWrapper) => w.findAll('[data-test^=member-error-]').map((e) => [e.attributes('data-test'), e.text()]);
    const top = (w: VueWrapper) => w.find('[data-test=team-error]');

    it('shows at its own row (blank rows above are not counted), tied to the name field, with a line at the top', async () => {
      const { w } = await refused("CoreRpcError[exists]: Member 2: another agent of the new team is already named 'challengerx'");
      expect(errors(w)).toEqual([['member-error-2', "another agent of the new team is already named 'challengerx'"]]);
      expect(top(w).text()).toBe(TOP);
      const field = w.get('[data-test=member-name-2]');
      expect(field.attributes('aria-invalid')).toBe('true');
      expect(field.attributes('aria-describedby')).toBe(w.get('[data-test=member-error-2]').attributes('id'));
      expect(w.get('[data-test=member-name-1]').attributes('aria-invalid')).toBe('false');
      expect(w.get('[data-test=member-name-1]').attributes('aria-describedby')).toBeUndefined();
      expect(w.emitted('created')).toBeUndefined();
    });

    it.each([
      ['its name', 'member-name-2', 'Sam'], ['its role', 'member-role-2', 'Tester'], ['its agent', 'member-cli-2', 'codex'], ['its model', 'member-model-2', 'haiku'],
    ])('goes when %s changes, and the line at the top with it; an edit in another row leaves it', async (_, field, value) => {
      const { w } = await refused('Member 2: no');
      await w.get('[data-test=member-name-1]').setValue('Developer');
      expect(errors(w)).toHaveLength(1);
      await w.get(`[data-test=${field}]`).setValue(value);
      expect(errors(w)).toEqual([]);
      expect(top(w).exists()).toBe(false);
      expect(w.get('[data-test=member-name-2]').attributes('aria-invalid')).toBe('false');
    });

    it('moves with its row, and goes with it when the row is removed', async () => {
      const { w } = await refused('Member 2: no');
      await w.get('[data-test=member-remove-0]').trigger('click');
      expect(errors(w)).toEqual([['member-error-1', 'no']]);
      await w.get('[data-test=member-remove-1]').trigger('click');
      expect(errors(w)).toEqual([]);
      expect(top(w).exists()).toBe(false);
    });

    it('goes on the next Create, also one refused for something else; any other error stays at the top', async () => {
      const { w, create, setAnswer } = await refused('Member 2: no');
      for (const other of ['a team named alpha already exists', 'Member 9: no such row', "the default member 'Sam' cannot be added: no. Change it in Settings > Teams."]) {
        setAnswer(other);
        await create();
        expect(errors(w)).toEqual([]);
        expect(top(w).text()).toBe(other);
      }
      setAnswer('');
      await create();
      expect(top(w).exists()).toBe(false);
      expect(w.emitted('created')).toEqual([['tm9']]);
    });
  });

  it('"Who the Manager may hire" starts from the defaults, can change, and is sent with teams.create', async () => {
    const { w, of } = await dialog();
    expect(w.text()).toContain('Who the Manager may hire');
    expect(val(w, 'new-hire-role-0')).toBe('Developer');
    expect(w.find('[data-test=new-hire-max-0]').exists()).toBe(false);
    await w.get('[data-test=new-hire-add]').trigger('click');
    await flushPromises();
    await w.get('[data-test=new-hire-role-1]').setValue('Reviewer');
    await flushPromises();
    expect(val(w, 'new-hire-agent-1')).toBe('claude');
    expect(val(w, 'new-hire-model-1')).toBe('sonnet');
    await w.get('[data-test=team-name]').setValue('alpha');
    await w.get('[data-test=team-no-repo]').setValue(true); // a team with no code: the explicit choice
    await w.get('[data-test=create-team]').trigger('click');
    await flushPromises();
    expect(of('teams.create')[0].params.hireList).toEqual([
      { role: 'Developer', agent: 'claude', model: 'opus' },
      { role: 'Reviewer', agent: 'claude', model: 'sonnet' },
    ]);
    expect(of('teams.create')[0].params.members).toEqual([]);
  });

  it('with no default list the section explains the Manager may hire any agent, and sends an empty list', async () => {
    const { w, of } = await dialog({ 'teams.defaults': () => defaults({ hireList: [] }) });
    expect(w.get('[data-test=new-hire-empty]').text()).toContain('the Manager may hire any agent');
    await w.get('[data-test=team-name]').setValue('alpha');
    await w.get('[data-test=team-no-repo]').setValue(true); // a team with no code: the explicit choice
    await w.get('[data-test=create-team]').trigger('click');
    await flushPromises();
    expect(of('teams.create')[0].params.hireList).toEqual([]);
  });

  it('an older core without roles: no role picker, members sent without a role', async () => {
    const { w, of } = await dialog({ 'roles.list': () => { throw new Error('unknown method'); } });
    await w.get('[data-test=add-member-row]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=member-role-0]').exists()).toBe(false);
    await w.get('[data-test=member-name-0]').setValue('Developer');
    await w.get('[data-test=team-name]').setValue('alpha');
    await w.get('[data-test=team-no-repo]').setValue(true); // a team with no code: the explicit choice
    await w.get('[data-test=create-team]').trigger('click');
    await flushPromises();
    expect(of('teams.create')[0].params.members).toEqual([{ name: 'Developer', cli: 'claude' }]);
  });
});

describe('Team settings > Hiring', () => {
  const team = { id: 'tm4', name: 'payments', members: 3, running: 0, queued: 0, repoPath: null } as unknown as TeamSummary;
  function api(list: TeamHireRow[] | null, allowHiring: boolean | null = true) {
    let rows = list;
    let hiringOn = allowHiring ?? true;
    return fakeApi({
      'teams.quiet': () => ({ quiet: true, working: [], openDeliverables: [] }), 'teams.env': () => ({}), 'teams.agents': () => [],
      'teams.push': () => ({ on: false, origin: null }), 'teams.approvals': () => [], 'teams.syncToBase': () => ({ on: true, note: null }),
      'teams.repos': () => ({ main: null, extras: [] }), 'teams.deliverableExpiry': () => ({ days: 3 }),
      'integrations.list': () => ({ integrations: [] }), 'integrations.mcpList': () => [], 'integrations.apiList': () => [],
      'agentProfiles.list': () => [], 'agents.models': models, 'roles.list': () => ROLES,
      'teams.hireList': () => { if (!rows) throw new Error('unknown method teams.hireList'); return rows; },
      'teams.allowHiring': (p) => { if (allowHiring === null) throw new Error('unknown method teams.allowHiring'); if (p.on !== undefined) hiringOn = p.on; return { on: hiringOn }; },
      'teams.setHireList': (p) => {
        rows = p.rows.map((r: HireRow) => ({ ...r, job: ROLES.find((x) => x.name === r.role)?.job ?? '' }));
        return {};
      },
    });
  }
  async function openHiring(a: YawbleApi) {
    const w = keep(mount(TeamManageDialog, { props: { team, api: a },
      global: { stubs: { IntegrationDialog: true, TeamNetworkAllows: true, Modal: { template: '<div><slot /></div>' } } } }));
    await flushPromises();
    await w.get('[data-test=manage-tab-hiring]').trigger('click');
    await flushPromises();
    return w;
  }

  it('shows the rows (no setting: no number), changes them, and Save sends teams.setHireList', async () => {
    const f = api([{ role: 'Developer', job: ROLES[0].job, agent: 'claude', model: 'opus' }]);
    const w = await openHiring(f.api);
    expect(w.get('[data-test=manage-tab-hiring]').text()).toBe('Hiring');
    expect(f.of('teams.hireList')[0].params).toMatchObject({ teamId: 'tm4', team: 'tm4' });
    expect(val(w, 'team-hire-role-0')).toBe('Developer');
    expect(val(w, 'team-hire-agent-0')).toBe('claude');
    expect(val(w, 'team-hire-model-0')).toBe('opus');
    expect(w.find('[data-test=team-hire-max-0]').exists()).toBe(false);
    expect(w.get('[data-test=team-hiring]').text()).not.toContain('hired');
    await w.get('[data-test=team-hire-model-0]').setValue(''); // back to the agent's default
    await w.get('[data-test=team-hire-add]').trigger('click');
    await flushPromises();
    expect(val(w, 'team-hire-role-1')).toBe('Tester');
    await w.get('[data-test=team-hire-save]').trigger('click');
    await flushPromises();
    expect(f.of('teams.setHireList')[0].params).toEqual({
      teamId: 'tm4', team: 'tm4',
      rows: [{ role: 'Developer', agent: 'claude', model: null }, { role: 'Tester', agent: 'codex', model: null }],
    });
    expect(w.find('[data-test=team-hire-saved]').exists()).toBe(true);
    expect(JSON.stringify(f.of('teams.setHireList')[0].params)).not.toContain('max');
    expect(w.findAll('[data-test=team-hire] input[type=number]')).toHaveLength(0);
    expect(w.get('[data-test=team-hiring]').text()).not.toContain('at most');
  });

  it('shows rows of exactly role, agent and model, with no setting, and sends them back as they are', async () => {
    const f = api([
      { role: 'Developer', job: ROLES[0].job, agent: 'claude', model: 'opus' },
      { role: 'Tester', job: '', agent: 'codex', model: null },
    ]);
    const w = await openHiring(f.api);
    expect(w.get('[data-test=team-hiring]').text()).not.toContain('hired');
    expect(w.get('[data-test=team-hiring]').text()).not.toContain('of max');
    await w.get('[data-test=team-hire-save]').trigger('click');
    await flushPromises();
    expect(f.of('teams.setHireList')[0].params.rows).toEqual([
      { role: 'Developer', agent: 'claude', model: 'opus' }, { role: 'Tester', agent: 'codex', model: null },
    ]);
  });

  it('offers custom agents in a row\'s agent picker', async () => {
    const f = api([]);
    (f as any).api.call = ((orig) => async (m: string, p?: any) => m === 'agentProfiles.list'
      ? [{ id: 9, name: 'my-agent', baseCli: 'claude', custom: true, defaultModel: '', argsBefore: [], argsAfter: [], removedArgs: [] }]
      : orig(m, p))(asLoose(f.api.call));
    const w = await openHiring(f.api);
    await w.get('[data-test=team-hire-add]').trigger('click');
    await flushPromises();
    expect(w.findAll('[data-test=team-hire-agent-0] option').map((o) => o.text())).toContain('my-agent (my agent)');
  });

  it('an empty list explains that the Manager may hire any agent; removing the last row saves an empty list', async () => {
    const f = api([{ role: 'Tester', job: '', agent: 'codex', model: null }]);
    const w = await openHiring(f.api);
    await w.get('[data-test=team-hire-remove-0]').trigger('click');
    expect(w.get('[data-test=team-hire-empty]').text()).toContain('the Manager may hire any agent');
    await w.get('[data-test=team-hire-save]').trigger('click');
    await flushPromises();
    expect(f.of('teams.setHireList')[0].params.rows).toEqual([]);
  });

  it('a row can set none, a count or a ratio of another role on the list; Save sends only the setting it has', async () => {
    const f = api([
      { role: 'Developer', job: ROLES[0].job, agent: 'claude', model: 'opus' },
      { role: 'Tester', job: '', agent: 'codex', model: null },
      { role: 'Reviewer', job: '', agent: 'claude', model: null },
    ]);
    const w = await openHiring(f.api);
    expect(val(w, 'team-hire-balance-0')).toBe('none');
    expect(w.findAll('[data-test=team-hire-balance-0] option').map((o) => o.text())).toEqual(['Any number', 'Count', 'Ratio']);
    expect(w.find('[data-test=team-hire-number-0]').exists()).toBe(false);

    // Developer: count 2. Tester: 1 per 3 Developer (the role picker offers the other rows). Reviewer: count, then back to none.
    await w.get('[data-test=team-hire-balance-0]').setValue('count');
    expect(val(w, 'team-hire-number-0')).toBe('1');
    expect(w.get('[data-test=team-hire-number-0]').attributes()).toMatchObject({ min: '1', max: '40' });
    await w.get('[data-test=team-hire-number-0]').setValue('2');
    await w.get('[data-test=team-hire-balance-1]').setValue('ratio');
    expect(w.findAll('[data-test=team-hire-ratio-of-1] option').map((o) => o.text())).toEqual(['Developer', 'Reviewer']);
    expect(val(w, 'team-hire-ratio-of-1')).toBe('Developer');
    expect(w.get('[data-test=team-hire-number-1]').attributes()).toMatchObject({ min: '1', max: '10' });
    await w.get('[data-test=team-hire-number-1]').setValue('3');
    expect(w.get('[data-test=team-hire-row-1]').text()).toContain('1 per');
    await w.get('[data-test=team-hire-balance-2]').setValue('count');
    await w.get('[data-test=team-hire-balance-2]').setValue('none');
    expect(w.find('[data-test=team-hire-number-2]').exists()).toBe(false);

    await w.get('[data-test=team-hire-save]').trigger('click');
    await flushPromises();
    expect(f.of('teams.setHireList')[0].params.rows).toEqual([
      { role: 'Developer', agent: 'claude', model: 'opus', count: 2 },
      { role: 'Tester', agent: 'codex', model: null, ratioOf: 'Developer', ratioEvery: 3 },
      { role: 'Reviewer', agent: 'claude', model: null },
    ]);
  });

  it('shows a saved count and ratio, a ratio\'s role can change, and a ratio whose role leaves the list is cleared', async () => {
    const f = api([
      { role: 'Developer', job: ROLES[0].job, agent: 'claude', model: 'opus', count: 4 },
      { role: 'Tester', job: '', agent: 'codex', model: null, ratioOf: 'Developer', ratioEvery: 2 },
      { role: 'Reviewer', job: '', agent: 'claude', model: null, ratioOf: 'Developer', ratioEvery: 5 },
    ]);
    const w = await openHiring(f.api);
    expect([val(w, 'team-hire-balance-0'), val(w, 'team-hire-number-0')]).toEqual(['count', '4']);
    expect([val(w, 'team-hire-balance-1'), val(w, 'team-hire-number-1'), val(w, 'team-hire-ratio-of-1')]).toEqual(['ratio', '2', 'Developer']);
    await w.get('[data-test=team-hire-ratio-of-2]').setValue('Tester');
    await w.get('[data-test=team-hire-remove-0]').trigger('click'); // Developer goes: the Tester ratio counted it
    await flushPromises();
    expect(val(w, 'team-hire-balance-0')).toBe('none');
    expect([val(w, 'team-hire-balance-1'), val(w, 'team-hire-ratio-of-1')]).toEqual(['ratio', 'Tester']);
    await w.get('[data-test=team-hire-save]').trigger('click');
    await flushPromises();
    expect(f.of('teams.setHireList')[0].params.rows).toEqual([
      { role: 'Tester', agent: 'codex', model: null },
      { role: 'Reviewer', agent: 'claude', model: null, ratioOf: 'Tester', ratioEvery: 5 },
    ]);
  });

  it('a lone row cannot pick a ratio (there is no other role to count)', async () => {
    const w = await openHiring(api([{ role: 'Tester', job: '', agent: 'codex', model: null }]).api);
    const ratio = w.findAll('[data-test=team-hire-balance-0] option').find((o) => o.text() === 'Ratio')!;
    expect((ratio.element as HTMLOptionElement).disabled).toBe(true);
  });

  it('the default hire list shows and sends the setting too', async () => {
    const f = fakeApi({
      'teams.defaults': () => defaults({ hireList: [{ role: 'Developer', agent: 'claude', model: 'opus', count: 3 }, { role: 'Tester', agent: 'codex', model: null, ratioOf: 'Developer', ratioEvery: 2 }] }),
      'agentProfiles.list': () => [], 'agents.models': models, 'roles.list': () => ROLES,
      'teams.setDefaults': () => ({ saved: true, rejected: [] }),
    });
    const w = keep(mount(SettingsView, { props: { api: f.api, tab: 'teams', teams: [] } }));
    await flushPromises();
    await w.get('[data-test=teams-tab-hire]').trigger('click');
    await w.get('[data-test=default-hire-edit-0]').trigger('click');
    await flushPromises();
    expect([val(w, 'default-hire-balance'), val(w, 'default-hire-number')]).toEqual(['count', '3']);
    await w.get('[data-test=default-hire-number]').setValue('5');
    await w.get('[data-test=default-hire-save]').trigger('click');
    await w.get('[data-test=default-hire-edit-1]').trigger('click');
    expect(val(w, 'default-hire-ratio-of')).toBe('Developer');
    await w.get('[data-test=default-hire-cancel]').trigger('click');
    await w.get('[data-test=team-defaults-save]').trigger('click');
    await flushPromises();
    expect(f.of('teams.setDefaults')[0].params.hireList).toEqual([
      { role: 'Developer', agent: 'claude', model: 'opus', count: 5 },
      { role: 'Tester', agent: 'codex', model: null, ratioOf: 'Developer', ratioEvery: 2 },
    ]);
  });

  it('an older core without hire lists says so', async () => {
    const w = await openHiring(api(null).api);
    expect(w.get('[data-test=team-hiring-missing]').text()).toContain('the Manager may hire any agent');
    expect(w.find('[data-test=team-hire]').exists()).toBe(false);
  });

  it('allows new hiring by default, shows the exact note, and persists a toggle before re-reading it', async () => {
    const f = api([]);
    const w = await openHiring(f.api);
    const control = w.get('[data-test=team-allow-hiring-toggle]').element as HTMLInputElement;
    expect(control.checked).toBe(true);
    expect(w.get('[data-test=team-allow-hiring-note]').text()).toBe('When off, the Manager uses the members the team already has. A team with no members can still hire its first ones.');
    control.checked = false;
    await w.get('[data-test=team-allow-hiring-toggle]').trigger('change');
    await flushPromises();
    expect(f.of('teams.allowHiring').at(-2)?.params).toEqual({ teamId: 'tm4', on: false });
    expect(f.of('teams.allowHiring').at(-1)?.params).toEqual({ teamId: 'tm4' });
    expect(control.checked).toBe(false);
  });

  it('hides the control on an older core and shows a failed change without changing the checked value', async () => {
    const older = await openHiring(api([], null).api);
    expect(older.find('[data-test=team-allow-hiring]').exists()).toBe(false);
    older.unmount();

    const f = api([]);
    const original = f.api.call;
    f.api.call = (async (method: string, params?: any) => {
      if (method === 'teams.allowHiring' && params.on !== undefined) throw new Error('saving failed');
      return original(method as any, params);
    }) as any;
    const failed = await openHiring(f.api);
    const control = failed.get('[data-test=team-allow-hiring-toggle]').element as HTMLInputElement;
    control.checked = false;
    await failed.get('[data-test=team-allow-hiring-toggle]').trigger('change');
    await flushPromises();
    expect(failed.get('[data-test=manage-error]').text()).toContain('saving failed');
    expect(control.checked).toBe(true);
  });

  it('is read-only for a remote Visitor', async () => {
    applyRemoteAccess('read');
    const w = await openHiring(api([]).api);
    const control = w.get('[data-test=team-allow-hiring-toggle]').element as HTMLInputElement;
    expect(control.disabled).toBe(true);
    expect(control.title).toBe(READ_ONLY_TITLE);
  });

  it('shows the Hiring section on a phone and opens its control', async () => {
    vi.stubGlobal('matchMedia', vi.fn(() => ({ matches: true, addEventListener: () => {}, removeEventListener: () => {} })));
    const w = await openHiring(api([]).api);
    expect(w.get('[data-test=manage-section-title]').text()).toBe('Hiring');
    expect(w.find('[data-test=team-allow-hiring]').exists()).toBe(true);
  });
});

describe('the role on a member\'s tile', () => {
  it('hireRoleOf reads only hireRole, never member.role', () => {
    expect(hireRoleOf({ hireRole: 'Developer' })).toBe('Developer');
    expect(hireRoleOf({ hireRole: ' Tester ' })).toBe('Tester');
    expect(hireRoleOf({ hireRole: null })).toBeNull();
    expect(hireRoleOf({ hireRole: '' })).toBeNull();
    expect(hireRoleOf({ role: 'Tester', hireRole: null } as any)).toBeNull(); // no fallback to role
  });

  it('the Teams list tile names the member\'s role', async () => {
    const card = (id: number, name: string, role: 'manager' | 'member', hireRole: string | null) => ({
      member: { id, teamId: 'tm1', team: 'payments', name, role, cli: 'claude', instructions: '', model: '', credential: '', hireRole },
      state: 'idle', queuePosition: null, queueLength: 0, queuedInstructions: 0, statusLine: null, runId: null, runStartedAt: null, lastRunState: null, lastRunReason: null,
    });
    const f = fakeApi({ 'teams.agents': () => [card(1, 'Manager', 'manager', null), card(2, 'DeveloperKofi', 'member', 'Developer')] });
    const w = keep(mount(TeamMembers, { props: { teamId: 'tm1', api: f.api, fallback: '' } }));
    await flushPromises();
    const faces = w.findAll('[data-test=team-member]');
    expect(faces[0].attributes('title')).toMatch(/^Manager · manager\n/);
    expect(faces[0].attributes('data-role')).toBeUndefined();
    expect(faces[1].attributes('title')).toMatch(/ · member · Developer\n/);
    expect(faces[1].attributes('data-role')).toBe('Developer');
  });
});
