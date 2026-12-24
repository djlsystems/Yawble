// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { agentClis, cliLabel, cliName } from '../../src/renderer/src/agentClis';
import { agentChoicesOf } from '../../src/renderer/src/agentOptions';
import BacklogView from '../../src/renderer/src/board/BacklogView.vue';
import NewTeamAgentSelect from '../../src/renderer/src/board/NewTeamAgentSelect.vue';
import ConciergeAgentPicker from '../../src/renderer/src/components/ConciergeAgentPicker.vue';
import MembersAgentDialog from '../../src/renderer/src/components/MembersAgentDialog.vue';
import MemberSettingsDialog from '../../src/renderer/src/components/MemberSettingsDialog.vue';
import NewTeamDialog from '../../src/renderer/src/components/NewTeamDialog.vue';
import SettingsView from '../../src/renderer/src/components/SettingsView.vue';
import TeamManageDialog from '../../src/renderer/src/components/TeamManageDialog.vue';
import { conciergeDefaults } from '../../src/renderer/src/conciergeDefault';
import ScriptCodePane from '../../src/renderer/src/scripts/ScriptCodePane.vue';
import type { AgentProfileRow, TeamSummary } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// Which agents a picker offers (the built-ins agentProfiles.list names, a fallback without it) and what a picker shows
// for a saved agent that is not offered: its name, still selected, and nothing saved. A scripted fake core only.
type Answer = (params: any) => unknown;

const row = (name: string, over: Partial<AgentProfileRow> = {}): AgentProfileRow =>
  ({ id: 0, name, baseCli: name, custom: false, defaultModel: '', argsBefore: [], argsAfter: [], removedArgs: [], ...over });
const mine = row('Reviewer', { id: 7, baseCli: 'claude', custom: true });
const OFFERED = ['claude', 'grok', 'codex', 'copilot', 'antigravity', 'yawble-agent'];
const OFFERED_LABELS = ['Claude Code', 'Grok Build (xAI)', 'Codex (OpenAI)', 'GitHub Copilot', 'Antigravity (Google)', 'Yawble Agent'];
const HIDDEN = 'grok-unified';
const HIDDEN_LABEL = 'Grok (unified)';

const roles = [{ name: 'Developer', job: 'Writes the code.', agent: HIDDEN, model: null }];
const hireList = [{ role: 'Developer', agent: HIDDEN, model: null }];
const teamDefaults = {
  manager: { name: 'Manager', cli: HIDDEN }, members: [{ name: 'Coder', cli: HIDDEN, onNewTeams: true }], memberNames: [], country: 'en-US',
  countries: [{ code: 'en-US', label: 'United States (US English)' }], usedCount: 0, hireList,
};
const savedDefault = { defaultAgent: HIDDEN, savedAgent: HIDDEN, savedModel: null, effectiveAgent: 'claude', effectiveModel: 'opus', fallbackReason: 'not offered' };
const member = { id: 3, teamId: 'tm4', team: 'payments', name: 'Ada', role: 'member', cli: HIDDEN, instructions: '', model: '', credential: 'default' };
const policy = {
  memberId: 3, backend: 'processcontainer', global: {}, override: {}, loosen: {}, widening: [], violations: [], loosenSummary: [], loosenApprovedAt: null,
  effective: { policy: {}, notes: [] }, implicit: { readwrite: [], readonly: [], denied: [] },
};
const item = {
  id: 1, label: 'B001', team: null, title: 'Item', body: '', state: 'ready', position: 1, createdAt: '', updatedAt: '', archivedAt: null,
  dispatchedTeam: null, dispatchedDeliverable: null, dispatchedAt: null, inFlight: false, dispatchCount: 0, type: 'Feature',
};

function core(over: Record<string, Answer> = {}) {
  const calls: { method: string; params: any }[] = [];
  const answers: Record<string, Answer> = {
    'agentProfiles.list': () => [...OFFERED.map((n) => row(n)), mine],
    'agents.models': () => ({ models: ['m1'], source: 'builtin' }),
    'roles.list': () => roles, 'teams.defaults': () => structuredClone(teamDefaults), 'concierge.defaults': () => savedDefault,
    'members.get': () => member, 'policy.getMember': () => policy, 'credentials.status': () => ({ claude: { mode: 'login' }, grok: { mode: 'login' } }),
    'teams.hireList': () => structuredClone(hireList), 'teams.allowHiring': () => ({ on: true }), 'teams.quiet': () => ({ quiet: true, working: [], openDeliverables: [] }),
    'teams.env': () => ({}), 'teams.agents': () => [], 'teams.repos': () => ({ main: null, extras: [] }),
    'scripts.codeChat': () => ({ scriptId: 9, agent: HIDDEN, model: '', messages: [], turn: null }),
    'backlog.list': (p) => (p?.archived ? [] : [item]), 'backlog.item': () => ({ ...item, dispatches: [] }), 'backlog.dispatchNew': () => item,
    ...over,
  };
  const api = {
    getInfo: async () => { throw new Error('no'); }, getAvailableBackends: async () => [], onEvent: () => () => {}, openTerminal: async () => {}, pickFolder: async () => null,
    call: async (method: string, params?: any) => {
      calls.push({ method, params });
      const answer = answers[method];
      if (!answer) throw new Error(`unknown method ${method}`);
      return answer(params);
    },
  } as unknown as YawbleApi;
  return { api, calls, of: (m: string) => calls.filter((c) => c.method === m) };
}

let wrappers: VueWrapper[] = [];
beforeEach(() => { conciergeDefaults.value = null; });
afterEach(() => { for (const w of wrappers) w.unmount(); wrappers = []; document.body.innerHTML = ''; conciergeDefaults.value = null; });
async function show(component: any, props: Record<string, unknown>, clicks: string[] = []): Promise<VueWrapper> {
  const w = mount(component, { props, attachTo: document.body }) as VueWrapper;
  wrappers.push(w);
  await flushPromises();
  for (const c of clicks) { await w.get(`[data-test="${c}"]`).trigger('click'); await flushPromises(); }
  return w;
}
const selectOf = (w: VueWrapper, test: string) => w.get(`[data-test="${test}"]`).element as HTMLSelectElement;
const labelsOf = (w: VueWrapper, test: string) => [...selectOf(w, test).options].map((o) => o.text.trim());
/** The selected option's text, found by the value: happy-dom keeps an old selectedIndex when options are added before it. */
const shownIn = (w: VueWrapper, test: string) => { const s = selectOf(w, test); return [...s.options].find((o) => o.value === s.value)?.text.trim() ?? ''; };

describe('the agents a picker offers', () => {
  it('Grok has one label everywhere, and its name is not cut to "Grok Build"', () => {
    expect(cliLabel('grok')).toBe('Grok Build (xAI)');
    expect(cliName('grok')).toBe('Grok Build (xAI)');
    expect(cliLabel(HIDDEN)).toBe(HIDDEN_LABEL);
    expect(cliName(HIDDEN)).toBe(HIDDEN_LABEL);
    expect(cliName('codex')).toBe('Codex');
    expect(cliName('antigravity')).toBe('Antigravity');
  });

  it('are the built-ins the core lists, in the UI\'s order, then the custom agents', () => {
    const labels = (rows: AgentProfileRow[]) => agentChoicesOf(rows).map((c) => c.label);
    expect(labels([mine, ...OFFERED.map((n) => row(n)).reverse()])).toEqual([...OFFERED_LABELS, 'Reviewer (my agent)']);
    // The core's switch decides: a core that lists the other Grok agent (an older one too) has it offered.
    expect(agentChoicesOf(agentClis.map((c) => row(c.id))).map((c) => c.id)).toEqual(agentClis.map((c) => c.id));
    // An agent this app does not know yet is offered by its id.
    expect(agentChoicesOf([row('newcli'), row('claude')])).toEqual([{ id: 'claude', label: 'Claude Code' }, { id: 'newcli', label: 'newcli' }]);
  });

  it('are the fallback, without Grok (unified) and Antigravity, when the core gives no built-ins', () => {
    const fallback = OFFERED.map((id, i) => ({ id, label: OFFERED_LABELS[i] })).filter((c) => c.id !== 'antigravity');
    expect(agentChoicesOf(null)).toEqual(fallback);
    expect(agentChoicesOf(undefined)).toEqual(fallback);
    expect(agentChoicesOf([])).toEqual(fallback);
    expect(agentChoicesOf([mine])).toEqual([...fallback, { id: 'Reviewer', label: 'Reviewer (my agent)' }]);
  });
});

describe('a new team made from the backlog', () => {
  const teams = [] as TeamSummary[];
  const FORMS: [string, string[], string, string][] = [
    ['the dispatch form', ['backlog-row', 'backlog-dispatch-open'], 'backlog-new-team', 'backlog-dispatch'],
    ['the bulk bar', ['backlog-pick', 'backlog-bulk-dispatch-open'], 'backlog-bulk-new-team', 'backlog-bulk-dispatch'],
  ];
  for (const [name, clicks, nameField, send] of FORMS) {
    it(`${name} offers the core's agents and sends the picked one`, async () => {
      const f = core();
      const w = await show(BacklogView, { api: f.api, teams, pollMs: 60_000 }, clicks);
      expect(labelsOf(w, 'backlog-new-team-agent')).toEqual(['Default (Settings > Teams)', ...OFFERED_LABELS, 'Reviewer (my agent)']);
      expect(shownIn(w, 'backlog-new-team-agent')).toBe('Default (Settings > Teams)');
      await w.get(`[data-test=${nameField}]`).setValue('Billing');
      await w.get('[data-test=backlog-new-team-agent]').setValue('grok');
      await w.get(`[data-test=${send}]`).trigger('click');
      await flushPromises();
      expect(f.of('backlog.dispatchNew')[0].params).toEqual({ id: 1, name: 'Billing', managerCli: 'grok' });
    });
  }

  it('the agent list is read only once the new team form is open', async () => {
    const f = core();
    await show(BacklogView, { api: f.api, teams, pollMs: 60_000 });
    expect(f.of('agentProfiles.list')).toEqual([]);
  });

  it('a picked agent that is no longer offered still shows by name', async () => {
    const w = await show(NewTeamAgentSelect, { api: core().api, modelValue: HIDDEN });
    expect(shownIn(w, 'backlog-new-team-agent')).toBe(HIDDEN_LABEL);
  });
});

it('Change agent / model for several members does not offer Grok (unified)', async () => {
  const w = await show(MembersAgentDialog, { api: core().api, cards: [] });
  expect(labelsOf(w, 'members-agent-cli')).toEqual([...OFFERED_LABELS, 'Reviewer (my agent)']);
  const failed = await show(MembersAgentDialog, { api: core({ 'agentProfiles.list': () => { throw new Error('down'); } }).api, cards: [] });
  expect(labelsOf(failed, 'members-agent-cli')).toEqual(OFFERED_LABELS.filter((l) => !l.startsWith('Antigravity')));
});

// Every screen where Grok (unified) may already be saved: [screen, how to open it, its select].
const team = { id: 'tm4', name: 'payments', members: 1, running: 0, queued: 0, repoPath: null } as unknown as TeamSummary;
const SAVED: [string, (api: YawbleApi) => Promise<VueWrapper>, string][] = [
  ['member settings', (api) => show(MemberSettingsDialog, { api, memberId: 3 }), 'member-cli'],
  ['Settings > Concierge', (api) => show(SettingsView, { api, tab: 'concierge', teams: [] }), 'concierge-default-agent'],
  ['the Concierge picker', (api) => show(ConciergeAgentPicker, { api, agents: [{ id: 'claude', label: 'Claude Code', ready: true }] }, ['concierge-agent-picker']), 'concierge-agent'],
  ['the default Manager', (api) => show(SettingsView, { api, tab: 'teams', teams: [] }, ['teams-tab-agents']), 'default-manager-cli'],
  ['a default member', (api) => show(SettingsView, { api, tab: 'teams', teams: [] }, ['teams-tab-agents', 'default-member-edit-0']), 'default-member-cli'],
  ['the default hire list', (api) => show(SettingsView, { api, tab: 'teams', teams: [] }, ['teams-tab-hire', 'default-hire-edit-0']), 'default-hire-agent'],
  ['a role', (api) => show(SettingsView, { api, tab: 'teams', teams: [] }, ['teams-tab-roles', 'role-edit-Developer']), 'role-agent'],
  ['a team\'s hire list', (api) => show(TeamManageDialog, { api, team }, ['manage-tab-hiring']), 'team-hire-agent-0'],
  ['New team, the Manager', (api) => show(NewTeamDialog, { api }), 'manager-cli'],
  ['New team, a member', (api) => show(NewTeamDialog, { api }), 'member-cli-0'],
  ['New team, the hire list', (api) => show(NewTeamDialog, { api }), 'new-hire-agent-0'],
  ['the script\'s agent', (api) => show(ScriptCodePane, { api, script: { id: 9, name: 'Logger' }, agents: [{ id: 'claude', label: 'Claude Code', ready: true }], agentsLoaded: true }), 'script-code-agent'],
];
const WRITES = /\.(set|save|update|create|add|remove|delete)|codeAgent|changeBase/;

describe('a saved Grok (unified) that is not offered', () => {
  for (const [screen, open, select] of SAVED) {
    it(`${screen}: shows by its name, selected, and nothing is saved`, async () => {
      for (const list of [undefined, () => { throw new Error('down'); }]) {
        const f = core(list ? { 'agentProfiles.list': list } : {});
        const w = await open(f.api);
        expect(selectOf(w, select).value).toBe(HIDDEN);
        expect(shownIn(w, select)).toMatch(/^Grok \(unified\)( \(unavailable on this computer\))?$/);
        expect(labelsOf(w, select).filter((l) => l.startsWith(HIDDEN_LABEL))).toHaveLength(1);
        expect(f.calls.map((c) => c.method).filter((m) => WRITES.test(m))).toEqual([]);
        w.unmount();
        wrappers = wrappers.filter((x) => x !== w);
      }
    });
  }

  it('the lists beside the pickers name it too: roles, default members, the default hire list', async () => {
    const w = await show(SettingsView, { api: core().api, tab: 'teams', teams: [] }, ['teams-tab-roles']);
    expect(w.get('[data-test="role-Developer"]').text()).toContain('Grok (unified) · agent default');
    await w.get('[data-test=teams-tab-agents]').trigger('click');
    expect(w.get('[data-test=default-member-agent-0]').text()).toBe(HIDDEN_LABEL);
    await w.get('[data-test=teams-tab-hire]').trigger('click');
    expect(w.get('[data-test=default-hire-summary-0]').text()).toContain('Grok (unified) · agent default');
  });
});
