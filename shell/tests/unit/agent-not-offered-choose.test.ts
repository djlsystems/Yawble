// @vitest-environment happy-dom
import { flushPromises, mount, type DOMWrapper, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import NewTeamAgentSelect from '../../src/renderer/src/board/NewTeamAgentSelect.vue';
import AgentsDialog from '../../src/renderer/src/components/AgentsDialog.vue';
import ConciergeAgentPicker from '../../src/renderer/src/components/ConciergeAgentPicker.vue';
import MembersAgentDialog from '../../src/renderer/src/components/MembersAgentDialog.vue';
import MemberSettingsDialog from '../../src/renderer/src/components/MemberSettingsDialog.vue';
import NewTeamDialog from '../../src/renderer/src/components/NewTeamDialog.vue';
import SettingsView from '../../src/renderer/src/components/SettingsView.vue';
import TeamManageDialog from '../../src/renderer/src/components/TeamManageDialog.vue';
import { conciergeDefaults } from '../../src/renderer/src/conciergeDefault';
import { confirmState } from '../../src/renderer/src/confirm';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import DependencyList from '../../src/renderer/src/components/DependencyList.vue';
import ReadyChecklist from '../../src/renderer/src/components/ReadyChecklist.vue';
import ScriptCodePane from '../../src/renderer/src/scripts/ScriptCodePane.vue';
import type { AgentProfileRow, Dependencies, DetectedCli, NotOfferedAgent, ReadyItem, TeamSummary } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// A setting that already names Antigravity, or a custom agent based on it: every screen keeps it selected by name, shows
// the core's sentence with the list of offered agents and a Switch button that waits for a choice, and changes the setting
// only on that click, with its own save call. A scripted fake core only.
type Answer = (params: any) => unknown;

const NOTICE = 'Yawble does not support Antigravity.';
const HIDDEN = 'antigravity';
const MINE = 'My Agy';
const notOffered: NotOfferedAgent = { cli: HIDDEN, name: 'Antigravity', notice: NOTICE, switchTo: { cli: 'grok', name: 'Grok Build (xAI)' }, chooseAgent: true };

const row = (name: string, over: Partial<AgentProfileRow> = {}): AgentProfileRow =>
  ({ id: 0, name, baseCli: name, custom: false, defaultModel: '', argsBefore: [], argsAfter: [], removedArgs: [], ...over });
const mine = row(MINE, { id: 5, baseCli: HIDDEN, custom: true, defaultModel: 'grok-4.6', argsBefore: ['--verbose'] });
const OFFERED = ['claude', 'grok', 'codex', 'copilot', 'yawble-agent'];
const PROFILES = [...OFFERED.map((n) => row(n)), row('Reviewer', { id: 7, baseCli: 'claude', custom: true }), mine];
const team = { id: 'tm4', name: 'payments', members: 1, running: 0, queued: 0, repoPath: null } as unknown as TeamSummary;

/** Where the saved agent is; every other setting is on claude. */
type Where = 'member' | 'role' | 'teamHire' | 'defaultHire' | 'defaultMember' | 'defaultManager' | 'concierge' | 'script';

function core(where: Where | null, agent: string, over: Record<string, Answer> = {}, model = 'grok-4.6') {
  const at = (w: Where) => (where === w ? agent : 'claude');
  const modelAt = (w: Where) => (where === w ? model : null);
  const calls: { method: string; params: any }[] = [];
  const answers: Record<string, Answer> = {
    'agents.notOffered': () => [notOffered],
    'agentProfiles.list': () => PROFILES,
    'agents.models': (p) => (p.cli === 'grok' ? { models: ['grok-4.6', 'grok-build'], source: 'builtin' } : { models: ['grok-4.7', 'grok-4.6'], source: 'builtin' }),
    'members.get': () => ({ id: 3, teamId: 'tm4', team: 'payments', name: 'Ada', role: 'member', cli: at('member'), instructions: 'Be brief.', model: modelAt('member') ?? '', credential: 'default' }),
    'members.update': (p) => ({ id: 3, teamId: 'tm4', team: 'payments', name: 'Ada', role: 'member', cli: p.cli, instructions: p.instructions, model: p.model, credential: p.credential }),
    'policy.getMember': () => ({
      memberId: 3, backend: 'processcontainer', global: {}, override: {}, loosen: {}, widening: [], violations: [], loosenSummary: [], loosenApprovedAt: null,
      effective: { policy: {}, notes: [] }, implicit: { readwrite: [], readonly: [], denied: [] },
    }),
    'credentials.status': () => ({ claude: { mode: 'login' }, grok: { mode: 'login' } }),
    'roles.list': () => [{ name: 'Developer', job: 'Writes the code.', agent: at('role'), model: modelAt('role') }], 'roles.save': () => [],
    'teams.defaults': () => ({
      manager: { name: 'Manager', cli: at('defaultManager') }, members: [{ name: 'Coder', cli: at('defaultMember'), onNewTeams: true }], memberNames: ['Ada'], country: 'en-US',
      countries: [{ code: 'en-US', label: 'United States (US English)' }], usedCount: 0, hireList: [{ role: 'Developer', agent: at('defaultHire'), model: modelAt('defaultHire'), count: 2 }],
    }),
    'teams.setDefaults': () => ({ rejected: [] }),
    'teams.hireList': () => [{ role: 'Developer', agent: at('teamHire'), model: modelAt('teamHire'), count: 2 }], 'teams.setHireList': () => [],
    'teams.allowHiring': () => ({ on: true }), 'teams.quiet': () => ({ quiet: true, working: [], openDeliverables: [] }),
    'teams.env': () => ({}), 'teams.agents': () => [], 'teams.repos': () => ({ main: null, extras: [] }), 'teams.create': () => ({ teamId: 'tm9' }),
    'concierge.defaults': () => ({ defaultAgent: at('concierge'), savedAgent: at('concierge'), savedModel: modelAt('concierge'), effectiveAgent: at('concierge'), effectiveModel: null, fallbackReason: null }),
    'concierge.setDefaults': (p) => ({ defaultAgent: p.defaultAgent, savedAgent: p.defaultAgent, savedModel: p.model ?? null, effectiveAgent: p.defaultAgent, effectiveModel: null, fallbackReason: null }),
    'scripts.codeChat': () => ({ scriptId: 9, agent: at('script'), model: modelAt('script') ?? '', messages: [], turn: null }), 'scripts.codeAgent': () => ({}),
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
  return { api, calls, of: (m: string) => calls.filter((c) => c.method === m).map((c) => c.params), writes: () => calls.filter((c) => WRITES.test(c.method)) };
}
const WRITES = /\.(set|save|update|create|add|remove|delete|duplicate|changeBase|codeAgent)/;

let wrappers: VueWrapper[] = [];
beforeEach(() => { conciergeDefaults.value = null; });
afterEach(() => {
  confirmState.value?.resolve(false);
  for (const w of wrappers) w.unmount();
  wrappers = [];
  applyRemoteAccess('full');
  document.body.innerHTML = '';
  conciergeDefaults.value = null;
});
async function show(component: any, props: Record<string, unknown>, clicks: string[] = []): Promise<VueWrapper> {
  const w = mount(component, { props, attachTo: document.body }) as VueWrapper;
  wrappers.push(w);
  await flushPromises();
  for (const c of clicks) await click(w, `[data-test="${c}"]`);
  return w;
}
async function click(w: VueWrapper, selector: string) { await w.get(selector).trigger('click'); await flushPromises(); }
const selectOf = (w: VueWrapper, test: string) => w.get(`[data-test="${test}"]`).element as HTMLSelectElement;
const optionsOf = (w: VueWrapper, test: string) => [...selectOf(w, test).options].map((o) => o.text.trim());
/** The selected option's text, found by the value: happy-dom keeps an old selectedIndex when options are added before it. */
const shownIn = (w: VueWrapper, test: string) => { const s = selectOf(w, test); return [...s.options].find((o) => o.value === s.value)?.text.trim() ?? ''; };
const nameOf = (agent: string) => (agent === HIDDEN ? 'Antigravity' : agent);
/** The one notice on the screen. */
function noticeOf(w: VueWrapper): DOMWrapper<Element> {
  const all = w.findAll('[data-test=not-offered]');
  expect(all).toHaveLength(1);
  return all[0]!;
}
const AGENTS = [HIDDEN, MINE];
const READY = [{ id: 'claude', label: 'Claude Code', ready: true }, { id: 'grok', label: 'Grok Build (xAI)', ready: true }];

interface Screen {
  name: string; where: Where; open: (api: YawbleApi) => Promise<VueWrapper>;
  /** The select that holds the agent, or the line of a list that names it. */
  select?: string; line?: string;
  save: string; saved: unknown;
}
const defaultsWith = (over: Record<string, unknown>) => ({
  manager: { name: 'Manager', cli: 'claude' }, members: [{ name: 'Coder', cli: 'claude', onNewTeams: true }], memberNamesText: 'Ada', country: 'en-US',
  hireList: [{ role: 'Developer', agent: 'claude', model: null, count: 2 }], ...over,
});
const SCREENS: Screen[] = [
  { name: 'member settings', where: 'member', open: (api) => show(MemberSettingsDialog, { api, memberId: 3 }), select: 'member-cli',
    save: 'members.update', saved: { memberId: 3, cli: 'grok', model: 'grok-4.6', credential: 'default', instructions: 'Be brief.' } },
  { name: 'Roles', where: 'role', open: (api) => show(SettingsView, { api, tab: 'teams', teams: [] }, ['teams-tab-roles']), line: 'role-Developer',
    save: 'roles.save', saved: { name: 'Developer', job: 'Writes the code.', agent: 'grok', model: 'grok-4.6', originalName: 'Developer' } },
  { name: "a team's hire list", where: 'teamHire', open: (api) => show(TeamManageDialog, { api, team }, ['manage-tab-hiring']), select: 'team-hire-agent-0',
    save: 'teams.setHireList', saved: { teamId: 'tm4', team: 'tm4', rows: [{ role: 'Developer', agent: 'grok', model: 'grok-4.6', count: 2 }] } },
  { name: 'the default hire list', where: 'defaultHire', open: (api) => show(SettingsView, { api, tab: 'teams', teams: [] }, ['teams-tab-hire']), line: 'default-hire-summary-0',
    save: 'teams.setDefaults', saved: defaultsWith({ hireList: [{ role: 'Developer', agent: 'grok', model: 'grok-4.6', count: 2 }] }) },
  { name: 'the default members', where: 'defaultMember', open: (api) => show(SettingsView, { api, tab: 'teams', teams: [] }, ['teams-tab-agents']), line: 'default-member-agent-0',
    save: 'teams.setDefaults', saved: defaultsWith({ members: [{ name: 'Coder', cli: 'grok', onNewTeams: true }] }) },
  { name: 'the default Manager', where: 'defaultManager', open: (api) => show(SettingsView, { api, tab: 'teams', teams: [] }, ['teams-tab-agents']), select: 'default-manager-cli',
    save: 'teams.setDefaults', saved: defaultsWith({ manager: { name: 'Manager', cli: 'grok' } }) },
  { name: 'Settings > Concierge', where: 'concierge', open: (api) => show(SettingsView, { api, tab: 'concierge', teams: [] }), select: 'concierge-default-agent',
    save: 'concierge.setDefaults', saved: { defaultAgent: 'grok', model: 'grok-4.6' } },
  { name: 'the Concierge picker', where: 'concierge', open: (api) => show(ConciergeAgentPicker, { api, agents: READY }, ['concierge-agent-picker']), select: 'concierge-agent',
    save: 'concierge.setDefaults', saved: { defaultAgent: 'grok', model: 'grok-4.6' } },
  { name: "the script's agent", where: 'script', open: (api) => show(ScriptCodePane, { api, script: { id: 9, name: 'Logger' }, agents: READY, agentsLoaded: true }), select: 'script-code-agent',
    save: 'scripts.codeAgent', saved: { id: 9, cli: 'grok', model: 'grok-4.6' } },
];
/** A saved agent that is no longer offered shows by its cliLabel; a custom agent by its name. */
const labelOf = (agent: string) => (agent === HIDDEN ? 'Antigravity (Google)' : agent);
const CHOOSE = '[data-test=not-offered-choose]';
const SWITCH = '[data-test=not-offered-switch]';
const CHOICES = ['Choose an agent', 'Claude Code', 'Grok Build (xAI)', 'Codex (OpenAI)', 'GitHub Copilot', 'Yawble Agent'];
/** The notice's list: built-in agents only (never Antigravity), and for Antigravity itself the person's own agents too. */
const choicesOf = (w: Pick<VueWrapper, 'findAll'>) => w.findAll(`${CHOOSE} option`).map((o) => o.text().trim());
async function choose(w: VueWrapper, scope = '', cli = 'grok') {
  await w.get(`${scope} ${CHOOSE}`.trim()).setValue(cli);
  await flushPromises();
}

describe('Antigravity, or a custom agent based on it, saved on a screen', () => {
  for (const s of SCREENS) {
    for (const agent of AGENTS) {
      it(`${s.name}, ${nameOf(agent)}: kept by name with the sentence; nothing is chosen or saved until Switch is clicked after a choice`, async () => {
        const f = core(s.where, agent);
        const w = await s.open(f.api);
        if (s.select) {
          expect(selectOf(w, s.select).value).toBe(agent);
          expect(shownIn(w, s.select)).toBe(labelOf(agent));
          expect(optionsOf(w, s.select).filter((l) => l.startsWith(MINE) || l.startsWith('Antigravity'))).toEqual([labelOf(agent)]);
        } else expect(w.get(`[data-test="${s.line}"]`).text()).toContain(nameOf(agent));
        const notice = noticeOf(w);
        expect(notice.get('[data-test=not-offered-notice]').text()).toBe(NOTICE);
        expect(choicesOf(notice)).toEqual(agent === HIDDEN ? [...CHOICES, 'Reviewer (my agent)'] : CHOICES);
        expect((notice.get(CHOOSE).element as HTMLSelectElement).value).toBe('');
        expect(notice.findAll('button').map((b) => b.text())).toEqual(['Switch']);
        expect(notice.get(SWITCH).attributes('disabled')).toBeDefined();
        expect(f.writes()).toEqual([]);

        await choose(w);
        expect(f.writes()).toEqual([]);
        expect(noticeOf(w).get(SWITCH).attributes('disabled')).toBeUndefined();
        await click(w, SWITCH);
        expect(f.writes()).toEqual([{ method: s.save, params: s.saved }]);
      });
    }

    it(`${s.name}: a read-only viewer sees the sentence, not the list or the button`, async () => {
      applyRemoteAccess('read');
      const f = core(s.where, HIDDEN);
      const w = await s.open(f.api);
      expect(noticeOf(w).text()).toBe(NOTICE);
      expect(w.find(CHOOSE).exists()).toBe(false);
      expect(w.find(SWITCH).exists()).toBe(false);
      expect(f.writes()).toEqual([]);
    });
  }

  it('a refused switch leaves the agent as it was, with the core\'s words', async () => {
    const f = core('member', HIDDEN, { 'members.update': () => { throw new Error('no such agent here'); } });
    const w = await show(MemberSettingsDialog, { api: f.api, memberId: 3 });
    await choose(w);
    await click(w, SWITCH);
    expect(w.get('[data-test=settings-error]').text()).toContain('no such agent here');
    expect(selectOf(w, 'member-cli').value).toBe(HIDDEN);
    expect(noticeOf(w).text()).toContain(NOTICE);
  });

  it('with another edit unsaved, the switch waits for Save: Settings > Teams and a team\'s hire list', async () => {
    const f = core('defaultManager', HIDDEN);
    const w = await show(SettingsView, { api: f.api, tab: 'teams', teams: [] }, ['teams-tab-agents']);
    await w.get('[data-test=default-manager-name]').setValue('Boss');
    await choose(w);
    await click(w, SWITCH);
    expect(selectOf(w, 'default-manager-cli').value).toBe('grok');
    expect(f.writes()).toEqual([]);
    await click(w, '[data-test=team-defaults-save]');
    expect(f.of('teams.setDefaults')[0].manager).toEqual({ name: 'Boss', cli: 'grok' });

    const t = core('teamHire', HIDDEN);
    const m = await show(TeamManageDialog, { api: t.api, team }, ['manage-tab-hiring']);
    await m.get('[data-test=team-hire-number-0]').setValue('3');
    await choose(m);
    await click(m, SWITCH);
    expect(selectOf(m, 'team-hire-agent-0').value).toBe('grok');
    expect(t.writes()).toEqual([]);
  });

  it('in the dialogs of a role, a default member and a default hire row, for both, it fills the form, and Save keeps it', async () => {
    const DIALOGS: [Where, string[], string, string, string][] = [
      ['role', ['teams-tab-roles', 'role-edit-Developer'], 'role-form', 'role-agent', 'role-save'],
      ['defaultMember', ['teams-tab-agents', 'default-member-edit-0'], 'default-member-form', 'default-member-cli', 'default-member-save'],
      ['defaultHire', ['teams-tab-hire', 'default-hire-edit-0'], 'default-hire-form', 'default-hire-agent', 'default-hire-save'],
    ];
    for (const agent of AGENTS) {
      for (const [where, clicks, form, select, save] of DIALOGS) {
        const f = core(where, agent);
        const w = await show(SettingsView, { api: f.api, tab: 'teams', teams: [] }, clicks);
        expect(w.get(`[data-test=${form}] [data-test=not-offered-switch]`).attributes('disabled'), form).toBeDefined();
        await choose(w, `[data-test=${form}]`);
        await click(w, `[data-test=${form}] ${SWITCH}`);
        expect(selectOf(w, select).value, form).toBe('grok');
        expect(f.writes(), form).toEqual([]);
        await click(w, `[data-test=${save}]`);
        expect(f.of('roles.save').map((p) => p.agent), form).toEqual(where === 'role' ? ['grok'] : []);
        w.unmount();
        wrappers = [];
      }
    }
  });
});

describe('a new team that starts on Antigravity or a custom agent based on it', () => {
  const FORMS: [string, Where, string, (created: any) => string][] = [
    ['the Manager', 'defaultManager', 'manager-cli', (c) => c.managerCli],
    ['a member', 'defaultMember', 'member-cli-0', (c) => c.members[0].cli],
    ['the hire list', 'defaultHire', 'new-hire-agent-0', (c) => c.hireList[0].agent],
  ];
  for (const [name, where, select, sent] of FORMS) {
    for (const agent of AGENTS) {
      it(`${name}, ${nameOf(agent)}: the choice and the click change the form, and Create team sends it`, async () => {
        const f = core(where, agent);
        const w = await show(NewTeamDialog, { api: f.api });
        expect(shownIn(w, select)).toBe(labelOf(agent));
        expect(noticeOf(w).get('[data-test=not-offered-notice]').text()).toBe(NOTICE);
        expect(noticeOf(w).get(SWITCH).attributes('disabled')).toBeDefined();
        await choose(w);
        expect(selectOf(w, select).value).toBe(agent);
        await click(w, SWITCH);
        expect(selectOf(w, select).value).toBe('grok');
        expect(w.find('[data-test=not-offered]').exists()).toBe(false);
        expect(f.writes()).toEqual([]);
        await w.get('[data-test=team-name]').setValue('Billing');
        await w.get('[data-test=team-no-repo]').setValue(true);
        await click(w, '[data-test=create-team]');
        expect(sent(f.of('teams.create')[0])).toBe('grok');
      });
    }
  }
});

describe('it is in no pick, and the lists that name it', () => {
  it('is not offered as a new pick, nor is a custom agent based on it, nor when the core cannot answer', async () => {
    const PICKERS: [any, Record<string, unknown>, string][] = [
      [MembersAgentDialog, { cards: [] }, 'members-agent-cli'],
      [NewTeamAgentSelect, { modelValue: '' }, 'backlog-new-team-agent'],
      [MemberSettingsDialog, { memberId: 3 }, 'member-cli'],
    ];
    const down = { 'agentProfiles.list': () => { throw new Error('down'); }, 'agents.notOffered': () => { throw new Error('down') } };
    for (const over of [{}, down]) {
      for (const [component, props, select] of PICKERS) {
        const labels = optionsOf(await show(component, { api: core(null, '', over).api, ...props }), select);
        expect(labels.filter((l) => l.includes(MINE) || l.includes('Antigravity')), select).toEqual([]);
        expect(labels).toContain('Claude Code');
      }
    }
    const picker = await show(ConciergeAgentPicker, { api: core(null, '').api, agents: READY }, ['concierge-agent-picker']);
    expect(optionsOf(picker, 'concierge-agent')).toEqual(['Claude Code', 'Grok Build (xAI)', 'Reviewer (my agent)']);
  });

  const uses = `Ada uses Antigravity. ${NOTICE}`;
  const customUses = `Ada uses My Agy, which is based on Antigravity. ${NOTICE}`;
  const coreFix = 'choose another agent';
  const answers = { 'agents.notOffered': () => [notOffered] };
  const item = (name: string, fails: string): ReadyItem => ({ kind: 'cliMissing', name, fails, fix: coreFix });

  it('the Ready list names it, or a custom agent based on it, "Agent not offered", with the sentence once and no word about Grok', async () => {
    for (const [name, fails] of [['antigravity', uses], ['Antigravity', uses], [MINE, customUses]]) {
      const f = core(null, '', answers);
      const w = await show(ReadyChecklist, { items: [item(name!, fails!)], api: f.api });
      const text = w.get('[data-test=ready-item]').text();
      expect(text).toMatch(new RegExp(`^Agent not offered: ${name === MINE ? MINE : 'Antigravity'}`));
      expect(text.split(NOTICE)).toHaveLength(2);
      expect(text).not.toMatch(/Grok|Fix:|Fails until done/);
    }
    const f = core(null, '', answers);
    const other = await show(ReadyChecklist, { items: [item('antigravity', 'Ada cannot run')], api: f.api });
    expect(other.get('[data-test=ready-fix]').text()).toBe('Fix: choose another agent');
    expect(other.text()).not.toContain('Grok');
  });

  it('the import check names it the same way, with the sentence and no word about Grok; an older core shows what it sends', async () => {
    const list: Dependencies['missing'] = [{ kind: 'cli', name: 'antigravity', fix: uses }, { kind: 'cli', name: MINE, fix: customUses }];
    const w = await show(DependencyList, { dependencies: { ready: false, missing: list }, api: core(null, '', answers).api });
    const rows = w.findAll('[data-test=dependency-item]').map((r) => r.text());
    expect(rows[0]).toMatch(/^Agent not offered: Antigravity/);
    expect(rows[1]).toMatch(/^Agent not offered: My Agy/);
    for (const r of rows) { expect(r.split(NOTICE)).toHaveLength(2); expect(r).not.toContain('Grok'); }
    const old = await show(DependencyList, { dependencies: { ready: false, missing: [{ kind: 'cli', name: 'antigravity', fix: 'install it' }] }, api: core(null, '', { 'agents.notOffered': () => { throw new Error('unknown method'); } }).api });
    expect(old.get('[data-test=dependency-item]').text()).toMatch(/^Agent CLI: antigravity/);
  });
});

describe('Agents: a custom agent based on Antigravity', () => {
  const CARD = `[data-test="agent-custom-${MINE}"]`;
  const cli: DetectedCli = {
    cliId: HIDDEN, found: true, launcherPath: '/usr/bin/agy', executablePath: '/opt/agy/agy', version: '1.0.0', installKind: 'native', readOnlyFolders: [], configFolders: [],
    problems: [], installHelp: 'help', signIn: { status: 'signed-in', detail: null }, wrongAgent: null, variant: null,
  };
  const claude: DetectedCli = { ...cli, cliId: 'claude' };
  const refusal = (code: string, message: string) => Object.assign(new Error(`CoreRpcError[${code}]: ${message}`), { code });
  async function agents(over: Record<string, Answer> = {}) {
    let base = HIDDEN;
    const f = core(null, '', {
      'agents.detect': () => [claude], 'agents.testSessions': () => [], 'agents.versionStatus': () => null, 'agents.commandLine': () => null,
      'agents.notOffered': (p) => [p?.detect ? { ...notOffered, detected: cli } : notOffered],
      'agentProfiles.list': () => PROFILES.map((p) => (p.id === mine.id ? { ...p, baseCli: base } : p)),
      'agentProfiles.changeBase': (p) => { base = p.baseCli; return { ...mine, baseCli: base }; },
      ...over,
    });
    const w = await show(AgentsDialog, { api: f.api, inline: true });
    return { ...f, w };
  }

  it('Antigravity has no tile; the custom agent\'s tile has the sentence, the list and a Switch that waits for a choice', async () => {
    const { w, writes } = await agents();
    expect(w.find(`[data-test=agent-cli-${HIDDEN}]`).exists()).toBe(false);
    const card = w.get(CARD);
    expect(card.get('[data-test=not-offered-notice]').text()).toBe(NOTICE);
    expect(choicesOf(card)).toEqual(CHOICES);
    expect(card.get(SWITCH).text()).toBe('Switch');
    expect(card.get(SWITCH).attributes('disabled')).toBeDefined();
    expect(card.find('[data-test=tile-duplicate]').exists()).toBe(false);
    expect(w.findAll('[data-test=not-offered]')).toHaveLength(1);
    expect(writes()).toEqual([]);
  });

  it('a row with no `detected`, also when asked with detect, opens the page with the sentence and no install, update or sign-in offer', async () => {
    const { w, writes } = await agents({ 'agents.notOffered': () => [notOffered] });
    const card = w.get(CARD);
    expect(card.get('[data-test=not-offered-notice]').text()).toBe(NOTICE);
    expect(w.find(`[data-test=agent-cli-${HIDDEN}]`).exists()).toBe(false);
    expect(card.text()).not.toMatch(/not installed|Not found|Install|Update|Sign in|Sign-in|signed/i);
    expect(w.find('[data-test=agents-error]').exists()).toBe(false);
    await click(w, `${CARD} [data-test=tile-delete]`);
    const dialog = w.get('[data-test=delete-dialog]');
    expect(dialog.text()).not.toMatch(/not installed|Install|Update|Sign in|Sign-in/i);
    expect(writes()).toEqual([]);
  });

  it('the choice and the click move it to the chosen base with its model, through agentProfiles.changeBase', async () => {
    const { w, writes } = await agents();
    await choose(w, CARD);
    expect(writes()).toEqual([]);
    await click(w, `${CARD} ${SWITCH}`);
    expect(writes()).toEqual([{ method: 'agentProfiles.changeBase', params: { id: 5, baseCli: 'grok', defaultModel: 'grok-4.6' } }]);
    expect(w.get('[data-test=agents-notice]').text()).toBe('My Agy is now based on Grok Build (xAI).');
    expect(w.find('[data-test=not-offered]').exists()).toBe(false);
  });

  it('a refused argument is named and nothing changes', async () => {
    const { w } = await agents({ 'agentProfiles.changeBase': () => { throw refusal('invalid_params', '--verbose: Grok Build (xAI) does not take it'); } });
    await choose(w, CARD);
    await click(w, `${CARD} ${SWITCH}`);
    expect(w.get('[data-test=agents-error]').text()).toBe('--verbose: Grok Build (xAI) does not take it');
    expect(w.find(`${CARD} [data-test=not-offered]`).exists()).toBe(true);
  });

  for (const remove of [false, true]) {
    it(`grants the new CLI would refuse (cli_guardrail) are asked about: ${remove ? 'Remove sends it again' : 'Cancel changes nothing'}`, async () => {
      const { w, of } = await agents({ 'agentProfiles.changeBase': (p) => { if (!p.removeConflictingGrants) throw refusal('cli_guardrail', 'Alpha/Ada overlaps'); return mine; } });
      await choose(w, CARD);
      await click(w, `${CARD} ${SWITCH}`);
      expect(confirmState.value?.message).toContain('Alpha/Ada overlaps');
      confirmState.value!.resolve(remove);
      await flushPromises();
      const first = { id: 5, baseCli: 'grok', defaultModel: 'grok-4.6' };
      expect(of('agentProfiles.changeBase')).toEqual(remove ? [first, { ...first, removeConflictingGrants: true }] : [first]);
      expect(w.find('[data-test=agents-notice]').exists()).toBe(remove);
    });
  }

  it('a read-only viewer sees the sentence on the card, not the list or the button', async () => {
    applyRemoteAccess('read');
    const { w } = await agents();
    expect(w.get(`${CARD} [data-test=not-offered]`).text()).toBe(NOTICE);
    expect(w.find(CHOOSE).exists()).toBe(false);
  });

  describe('its delete dialog, while members use it', () => {
    const DIALOG = '[data-test=delete-dialog]';
    const inUse: Answer = (p) => {
      if (!p.moveToBase) throw new Error(`${MINE} is in use by Alpha/Ada; move them to ${HIDDEN} or choose another agent for them first`);
      return { deleted: true };
    };
    async function deleteDialog(over: Record<string, Answer> = {}) {
      const f = await agents({ 'agentProfiles.delete': inUse, ...over });
      await click(f.w, `${CARD} [data-test=tile-delete]`);
      await click(f.w, `${DIALOG} [data-test=delete-confirm]`);
      return f;
    }

    it('no move to Antigravity: the sentence and the list; nothing is sent without a choice and a click', async () => {
      const { w, writes } = await deleteDialog();
      const dialog = w.get(DIALOG);
      expect(dialog.get('[data-test=delete-in-use] .error').text()).toBe('My Agy is in use by Alpha/Ada.');
      expect(dialog.find('[data-test=delete-move]').exists()).toBe(false);
      expect(dialog.text()).not.toMatch(/Antigravity (?!\()|antigravity/);
      expect(dialog.get('[data-test=not-offered-notice]').text()).toBe(NOTICE);
      expect(choicesOf(dialog)).toEqual(CHOICES);
      expect(dialog.get(SWITCH).attributes('disabled')).toBeDefined();
      expect(writes()).toEqual([{ method: 'agentProfiles.delete', params: { id: 5, moveToBase: false } }]);
    });

    it('after the choice and the switch the same dialog offers the move to the chosen agent, and the move deletes it', async () => {
      const { w, of } = await deleteDialog();
      await choose(w, DIALOG);
      await click(w, `${DIALOG} ${SWITCH}`);
      expect(of('agentProfiles.changeBase')).toEqual([{ id: 5, baseCli: 'grok', defaultModel: 'grok-4.6' }]);
      expect(w.find(`${DIALOG} [data-test=not-offered]`).exists()).toBe(false);
      expect(w.get(`${DIALOG} [data-test=delete-move]`).text()).toBe('Move those members to Grok Build (xAI) and delete');
      await click(w, `${DIALOG} [data-test=delete-move]`);
      expect(of('agentProfiles.delete')[1]).toEqual({ id: 5, moveToBase: true });
      expect(w.find(DIALOG).exists()).toBe(false);
    });

    it('a refused switch says why in the dialog, which still offers no move', async () => {
      const { w } = await deleteDialog({ 'agentProfiles.changeBase': () => { throw refusal('invalid_params', '--verbose: Grok Build (xAI) does not take it'); } });
      await choose(w, DIALOG);
      await click(w, `${DIALOG} ${SWITCH}`);
      expect(w.get(`${DIALOG} [data-test=delete-switch-error]`).text()).toBe('--verbose: Grok Build (xAI) does not take it');
      expect(w.find(`${DIALOG} [data-test=delete-move]`).exists()).toBe(false);
    });
  });
});

describe('an older core that sends Antigravity without chooseAgent', () => {
  it('shows its switch button as it did, and a saved Antigravity by its name', async () => {
    const old: NotOfferedAgent = { ...notOffered, chooseAgent: undefined, notice: 'Switch to Grok Build (xAI).' };
    const f = core('member', HIDDEN, { 'agents.notOffered': () => [old] });
    const w = await show(MemberSettingsDialog, { api: f.api, memberId: 3 });
    expect(w.find(CHOOSE).exists()).toBe(false);
    expect(noticeOf(w).get(SWITCH).text()).toBe('Switch to Grok Build (xAI)');
    await click(w, SWITCH);
    expect(f.writes()).toEqual([{ method: 'members.update', params: { memberId: 3, cli: 'grok', model: 'grok-4.6', credential: 'default', instructions: 'Be brief.' } }]);
  });
});
