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
import ScriptCodePane from '../../src/renderer/src/scripts/ScriptCodePane.vue';
import type { AgentProfileRow, DetectedCli, NotOfferedAgent, TeamSummary } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// A setting that already names an agent Yawble does not offer, or a custom agent based on one: every screen keeps it
// selected by name, shows the core's sentence with one button, and changes it only on a click, with its own save call.
// A scripted fake core only.
type Answer = (params: any) => unknown;

const NOTICE = 'Yawble does not offer Grok 2.x yet. Switch to Grok Build (xAI), which uses Grok 1.0.x.';
const SWITCH = 'Switch to Grok Build (xAI)';
const HIDDEN = 'grok-unified';
const MINE = 'My Grok';
const notOffered: NotOfferedAgent = { cli: HIDDEN, name: 'Grok (unified)', notice: NOTICE, switchTo: { cli: 'grok', name: 'Grok Build (xAI)' } };

const row = (name: string, over: Partial<AgentProfileRow> = {}): AgentProfileRow =>
  ({ id: 0, name, baseCli: name, custom: false, defaultModel: '', argsBefore: [], argsAfter: [], removedArgs: [], ...over });
const mine = row(MINE, { id: 5, baseCli: HIDDEN, custom: true, defaultModel: 'grok-4.6', argsBefore: ['--verbose'] });
const OFFERED = ['claude', 'grok', 'codex', 'copilot', 'antigravity', 'yawble-agent'];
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
const nameOf = (agent: string) => (agent === HIDDEN ? 'Grok (unified)' : agent);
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

describe('a saved agent that is not offered: the sentence and the switch', () => {
  for (const s of SCREENS) {
    for (const agent of AGENTS) {
      it(`${s.name}, ${nameOf(agent)}: kept by name with the sentence; only the click saves, and only the switch`, async () => {
        const f = core(s.where, agent);
        const w = await s.open(f.api);
        if (s.select) {
          expect(selectOf(w, s.select).value).toBe(agent);
          expect(shownIn(w, s.select)).toBe(nameOf(agent));
          expect(optionsOf(w, s.select).filter((l) => l.startsWith(MINE) || l.startsWith('Grok (unified)'))).toEqual([nameOf(agent)]);
        } else expect(w.get(`[data-test="${s.line}"]`).text()).toContain(nameOf(agent));
        const notice = noticeOf(w);
        expect(notice.get('[data-test=not-offered-notice]').text()).toBe(NOTICE);
        expect(notice.findAll('button').map((b) => b.text())).toEqual([SWITCH]);
        expect(f.writes()).toEqual([]);

        await click(w, '[data-test=not-offered-switch]');
        expect(f.writes()).toEqual([{ method: s.save, params: s.saved }]);
      });
    }

    it(`${s.name}: a read-only viewer sees the sentence, not the button`, async () => {
      applyRemoteAccess('read');
      const f = core(s.where, HIDDEN);
      const w = await s.open(f.api);
      expect(noticeOf(w).text()).toBe(NOTICE);
      expect(w.find('[data-test=not-offered-switch]').exists()).toBe(false);
      expect(f.writes()).toEqual([]);
    });

    it(`${s.name}: an offered agent has no notice`, async () => {
      const w = await s.open(core(s.where, 'claude').api);
      expect(w.find('[data-test=not-offered]').exists()).toBe(false);
    });
  }

  it('the model becomes the default when Grok Build (xAI) does not offer it, or its list cannot be read', async () => {
    const models = [undefined, () => { throw new Error('down'); }];
    for (const [i, answer] of models.entries()) {
      const f = core('member', HIDDEN, answer ? { 'agents.models': answer } : {}, i === 0 ? 'grok-4.7' : 'grok-4.6');
      const w = await show(MemberSettingsDialog, { api: f.api, memberId: 3 });
      await click(w, '[data-test=not-offered-switch]');
      expect(f.of('members.update')).toEqual([{ memberId: 3, cli: 'grok', model: '', credential: 'default', instructions: 'Be brief.' }]);
      w.unmount();
      wrappers = [];
    }
  });

  it('member settings: what else is typed is neither saved nor lost', async () => {
    const f = core('member', HIDDEN);
    const w = await show(MemberSettingsDialog, { api: f.api, memberId: 3 });
    await w.get('[data-test=member-instructions]').setValue('Half a thought');
    await click(w, '[data-test=not-offered-switch]');
    expect(f.of('members.update')[0].instructions).toBe('Be brief.');
    expect((w.get('[data-test=member-instructions]').element as HTMLTextAreaElement).value).toBe('Half a thought');
    expect(selectOf(w, 'member-cli').value).toBe('grok');
    expect(w.find('[data-test=not-offered]').exists()).toBe(false);
  });

  it('member settings: a refused switch leaves the agent as it was, with the core\'s words', async () => {
    const f = core('member', HIDDEN, { 'members.update': () => { throw new Error('no such agent here'); } });
    const w = await show(MemberSettingsDialog, { api: f.api, memberId: 3 });
    await click(w, '[data-test=not-offered-switch]');
    expect(w.get('[data-test=settings-error]').text()).toContain('no such agent here');
    expect(selectOf(w, 'member-cli').value).toBe(HIDDEN);
    expect(noticeOf(w).text()).toContain(NOTICE);
  });

  it('with another edit unsaved, the switch waits for Save: Settings > Teams and a team\'s hire list', async () => {
    const f = core('defaultManager', HIDDEN);
    const w = await show(SettingsView, { api: f.api, tab: 'teams', teams: [] }, ['teams-tab-agents']);
    await w.get('[data-test=default-manager-name]').setValue('Boss');
    await click(w, '[data-test=not-offered-switch]');
    expect(selectOf(w, 'default-manager-cli').value).toBe('grok');
    expect(f.writes()).toEqual([]);
    expect(w.find('[data-test=team-defaults-unsaved]').exists()).toBe(true);
    await click(w, '[data-test=team-defaults-save]');
    expect(f.of('teams.setDefaults')[0].manager).toEqual({ name: 'Boss', cli: 'grok' });

    const t = core('teamHire', HIDDEN);
    const m = await show(TeamManageDialog, { api: t.api, team }, ['manage-tab-hiring']);
    await m.get('[data-test=team-hire-number-0]').setValue('3');
    await click(m, '[data-test=not-offered-switch]');
    expect(selectOf(m, 'team-hire-agent-0').value).toBe('grok');
    expect(t.writes()).toEqual([]);
  });

  it('in the dialogs of a role, a default member and a default hire row it fills the form, and Save keeps it', async () => {
    const DIALOGS: [Where, string[], string, string, string][] = [
      ['role', ['teams-tab-roles', 'role-edit-Developer'], 'role-form', 'role-agent', 'role-save'],
      ['defaultMember', ['teams-tab-agents', 'default-member-edit-0'], 'default-member-form', 'default-member-cli', 'default-member-save'],
      ['defaultHire', ['teams-tab-hire', 'default-hire-edit-0'], 'default-hire-form', 'default-hire-agent', 'default-hire-save'],
    ];
    for (const [where, clicks, form, select, save] of DIALOGS) {
      const f = core(where, HIDDEN);
      const w = await show(SettingsView, { api: f.api, tab: 'teams', teams: [] }, clicks);
      await click(w, `[data-test=${form}] [data-test=not-offered-switch]`);
      expect(selectOf(w, select).value, form).toBe('grok');
      expect(f.writes(), form).toEqual([]);
      await click(w, `[data-test=${save}]`);
      expect(f.of('roles.save').map((p) => p.agent), form).toEqual(where === 'role' ? ['grok'] : []);
      w.unmount();
      wrappers = [];
    }
  });
});

describe('a new team that starts on a saved agent that is not offered', () => {
  const FORMS: [string, Where, string, (created: any) => string][] = [
    ['the Manager', 'defaultManager', 'manager-cli', (c) => c.managerCli],
    ['a member', 'defaultMember', 'member-cli-0', (c) => c.members[0].cli],
    ['the hire list', 'defaultHire', 'new-hire-agent-0', (c) => c.hireList[0].agent],
  ];
  for (const [name, where, select, sent] of FORMS) {
    for (const agent of AGENTS) {
      it(`${name}, ${nameOf(agent)}: the click changes the form, and Create team sends it`, async () => {
        const f = core(where, agent);
        const w = await show(NewTeamDialog, { api: f.api });
        expect(shownIn(w, select)).toBe(nameOf(agent));
        expect(noticeOf(w).get('[data-test=not-offered-notice]').text()).toBe(NOTICE);
        await click(w, '[data-test=not-offered-switch]');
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

describe('a custom agent based on an agent that is not offered', () => {
  it('is not offered as a new pick: several members, a new team from the backlog, a member\'s settings', async () => {
    const PICKERS: [any, Record<string, unknown>, string][] = [
      [MembersAgentDialog, { cards: [] }, 'members-agent-cli'],
      [NewTeamAgentSelect, { modelValue: '' }, 'backlog-new-team-agent'],
      [MemberSettingsDialog, { memberId: 3 }, 'member-cli'],
    ];
    for (const [component, props, select] of PICKERS) {
      const labels = optionsOf(await show(component, { api: core(null, '').api, ...props }), select);
      expect(labels).toContain('Reviewer (my agent)');
      expect(labels.filter((l) => l.includes(MINE)), select).toEqual([]);
    }
    const picker = await show(ConciergeAgentPicker, { api: core(null, '').api, agents: READY }, ['concierge-agent-picker']);
    expect(optionsOf(picker, 'concierge-agent')).toEqual(['Claude Code', 'Grok Build (xAI)', 'Reviewer (my agent)']);
  });

  const CARD = `[data-test="agent-custom-${MINE}"]`;
  const cli: DetectedCli = {
    cliId: HIDDEN, found: true, launcherPath: '/usr/bin/grok', executablePath: '/opt/grok/grok', version: '2.0.9', installKind: 'native', readOnlyFolders: [], configFolders: [],
    problems: [], installHelp: 'help', signIn: { status: 'signed-in', detail: null }, wrongAgent: null, variant: 'unified',
  };
  const claude: DetectedCli = { ...cli, cliId: 'claude', variant: null };
  const refusal = (code: string, message: string) => Object.assign(new Error(`CoreRpcError[${code}]: ${message}`), { code });
  async function agents(over: Record<string, Answer> = {}, detected: DetectedCli = cli) {
    let base = HIDDEN;
    const f = core(null, '', {
      'agents.detect': () => [claude], 'agents.testSessions': () => [], 'agents.versionStatus': () => null, 'agents.commandLine': () => null,
      'agents.notOffered': (p) => [p?.detect ? { ...notOffered, detected } : notOffered],
      'agentProfiles.list': () => PROFILES.map((p) => (p.id === mine.id ? { ...p, baseCli: base } : p)),
      'agentProfiles.changeBase': (p) => { base = p.baseCli; return { ...mine, baseCli: base }; },
      ...over,
    });
    const w = await show(AgentsDialog, { api: f.api, inline: true });
    return { ...f, w };
  }

  it('its card has the sentence and the button, and Terminal and Test where its CLI runs; the built-in has no card', async () => {
    const { w, writes, of } = await agents();
    const card = w.get(CARD);
    expect(card.get('[data-test=not-offered-notice]').text()).toBe(NOTICE);
    expect(card.get('[data-test=not-offered-switch]').text()).toBe(SWITCH);
    expect(card.find(`[data-test=terminal-${HIDDEN}]`).exists()).toBe(true);
    expect(card.find(`[data-test=test-${HIDDEN}]`).exists()).toBe(true);
    expect(card.get('[data-test=cli-version]').text()).toBe('2.0.9');
    expect(card.find('[data-test=tile-duplicate]').exists()).toBe(false);
    expect(card.find('[data-test=tile-edit]').exists()).toBe(true);
    expect(w.find(`[data-test=agent-cli-${HIDDEN}]`).exists()).toBe(false);
    expect(w.findAll('[data-test=not-offered]')).toHaveLength(1);
    expect(of('agents.notOffered')).toContainEqual({ detect: true });
    expect(writes()).toEqual([]);
  });

  it('where its CLI cannot run, or is not installed: no Terminal or Test, and the sentence once', async () => {
    for (const detected of [{ ...cli, wrongAgent: NOTICE, problems: [NOTICE], notOnThisSystem: true }, { ...cli, found: false, installHelp: NOTICE }]) {
      const { w } = await agents({}, detected);
      const card = w.get(CARD);
      expect(card.find(`[data-test=terminal-${HIDDEN}]`).exists()).toBe(false);
      expect(card.find(`[data-test=test-${HIDDEN}]`).exists()).toBe(false);
      expect(card.text().split(NOTICE)).toHaveLength(2);
      expect(card.find('[data-test=cli-install-help]').exists()).toBe(false);
      w.unmount();
      wrappers = [];
    }
  });

  it('with only grok 1.0.x installed on macOS or Linux: what is installed is said beside the sentence, which is there once', async () => {
    const wrongAgent = `grok 1.0.100 is installed, and Grok (unified) needs Grok 2.x. ${NOTICE}`;
    const { w } = await agents({}, { ...cli, version: '1.0.100', variant: 'legacy', wrongAgent, problems: [wrongAgent] });
    const card = w.get(CARD);
    expect(card.get('[data-test=not-offered-notice]').text()).toBe(NOTICE);
    expect(card.findAll('[data-test=cli-problems] li').map((l) => l.text())).toEqual(['grok 1.0.100 is installed, and Grok (unified) needs Grok 2.x.']);
    expect(card.text().split(NOTICE)).toHaveLength(2);
    expect(card.find(`[data-test=terminal-${HIDDEN}]`).exists()).toBe(false);
  });

  it('the click moves it to the other base with its model, and the card changes', async () => {
    const { w, writes } = await agents();
    await click(w, `${CARD} [data-test=not-offered-switch]`);
    expect(writes()).toEqual([{ method: 'agentProfiles.changeBase', params: { id: 5, baseCli: 'grok', defaultModel: 'grok-4.6' } }]);
    expect(w.get('[data-test=agents-notice]').text()).toBe('My Grok is now based on Grok Build (xAI).');
    expect(w.get(`${CARD} [data-test=tile-chip]`).text()).toBe('My agent · based on Grok Build (xAI)');
    expect(w.find('[data-test=not-offered]').exists()).toBe(false);
  });

  it('a refused argument is named and nothing changes', async () => {
    const { w } = await agents({ 'agentProfiles.changeBase': () => { throw refusal('invalid_params', '--verbose: Grok Build (xAI) does not take it'); } });
    await click(w, `${CARD} [data-test=not-offered-switch]`);
    expect(w.get('[data-test=agents-error]').text()).toBe('--verbose: Grok Build (xAI) does not take it');
    expect(w.get(`${CARD} [data-test=not-offered-switch]`).attributes('disabled')).toBeUndefined();
  });

  for (const remove of [false, true]) {
    it(`grants the new CLI would refuse are asked about as a delete does: ${remove ? 'Remove sends it again' : 'Cancel changes nothing'}`, async () => {
      const { w, of } = await agents({ 'agentProfiles.changeBase': (p) => { if (!p.removeConflictingGrants) throw refusal('cli_guardrail', 'Alpha/Ada overlaps'); return mine; } });
      await click(w, `${CARD} [data-test=not-offered-switch]`);
      expect(confirmState.value?.message).toContain('Alpha/Ada overlaps');
      expect(confirmState.value?.okLabel).toBe('Remove the conflicting grants');
      confirmState.value!.resolve(remove);
      await flushPromises();
      const first = { id: 5, baseCli: 'grok', defaultModel: 'grok-4.6' };
      expect(of('agentProfiles.changeBase')).toEqual(remove ? [first, { ...first, removeConflictingGrants: true }] : [first]);
      expect(w.find('[data-test=agents-notice]').exists()).toBe(remove);
      expect(w.find('[data-test=agents-error]').exists()).toBe(false);
    });
  }

  describe('deleting it while members use it', () => {
    const DIALOG = '[data-test=delete-dialog]';
    const inUse = (name: string, base: string): Answer => (p) => {
      if (!p.moveToBase) throw new Error(`${name} is in use by Alpha/Ada; move them to ${base} or choose another agent for them first`);
      return { deleted: true };
    };
    async function deleteDialog(over: Record<string, Answer> = {}, name = MINE, base = HIDDEN) {
      const f = await agents({ 'agentProfiles.delete': inUse(name, base), ...over });
      await click(f.w, `[data-test="agent-custom-${name}"] [data-test=tile-delete]`);
      await click(f.w, `${DIALOG} [data-test=delete-confirm]`);
      return f;
    }
    const first = { id: 5, baseCli: 'grok', defaultModel: 'grok-4.6' };

    it('no move to the base that is not offered: the sentence and the switch, and nothing sent without a click', async () => {
      const { w, writes } = await deleteDialog();
      const dialog = w.get(DIALOG);
      expect(dialog.get('[data-test=delete-in-use] .error').text()).toBe('My Grok is in use by Alpha/Ada.');
      expect(dialog.find('[data-test=delete-move]').exists()).toBe(false);
      expect(dialog.text()).not.toMatch(/Grok \(unified\)|grok-unified/);
      expect(dialog.get('[data-test=not-offered-notice]').text()).toBe(NOTICE);
      expect(dialog.get('[data-test=not-offered-switch]').text()).toBe(SWITCH);
      expect(writes()).toEqual([{ method: 'agentProfiles.delete', params: { id: 5, moveToBase: false } }]);
    });

    it('after the switch the same dialog offers the move to Grok Build (xAI), and the move deletes it', async () => {
      const { w, of } = await deleteDialog();
      await click(w, `${DIALOG} [data-test=not-offered-switch]`);
      expect(of('agentProfiles.changeBase')).toEqual([first]);
      expect(w.find(`${DIALOG} [data-test=not-offered]`).exists()).toBe(false);
      expect(w.get(`${DIALOG} [data-test=delete-move]`).text()).toBe('Move those members to Grok Build (xAI) and delete');
      expect(of('agentProfiles.delete')).toHaveLength(1);
      await click(w, `${DIALOG} [data-test=delete-move]`);
      expect(of('agentProfiles.delete')[1]).toEqual({ id: 5, moveToBase: true });
      expect(w.find(DIALOG).exists()).toBe(false);
    });

    for (const remove of [false, true]) {
      it(`grants the new CLI would refuse are asked about: ${remove ? 'Remove switches' : 'Cancel keeps the dialog as it was'}`, async () => {
        let base = HIDDEN;
        const { w, of } = await deleteDialog({
          'agentProfiles.list': () => PROFILES.map((p) => (p.id === mine.id ? { ...p, baseCli: base } : p)),
          'agentProfiles.changeBase': (p) => { if (!p.removeConflictingGrants) throw refusal('cli_guardrail', 'Alpha/Ada overlaps'); base = p.baseCli; return { ...mine, baseCli: base }; },
        });
        await click(w, `${DIALOG} [data-test=not-offered-switch]`);
        expect(confirmState.value?.message).toContain('Alpha/Ada overlaps');
        confirmState.value!.resolve(remove);
        await flushPromises();
        expect(of('agentProfiles.changeBase')).toEqual(remove ? [first, { ...first, removeConflictingGrants: true }] : [first]);
        expect(w.find(`${DIALOG} [data-test=delete-move]`).exists()).toBe(remove);
        expect(w.find(`${DIALOG} [data-test=not-offered]`).exists()).toBe(!remove);
      });
    }

    it('a refused switch says why in the dialog, which still offers no move', async () => {
      const { w } = await deleteDialog({ 'agentProfiles.changeBase': () => { throw refusal('invalid_params', '--verbose: Grok Build (xAI) does not take it'); } });
      await click(w, `${DIALOG} [data-test=not-offered-switch]`);
      expect(w.get(`${DIALOG} [data-test=delete-switch-error]`).text()).toBe('--verbose: Grok Build (xAI) does not take it');
      expect(w.find(`${DIALOG} [data-test=delete-move]`).exists()).toBe(false);
    });

    it('an offered base, and an older core: the move as before', async () => {
      const offered = await deleteDialog({}, 'Reviewer', 'claude');
      expect(offered.w.get(`${DIALOG} [data-test=delete-in-use] .error`).text()).toContain('; move them to claude or choose another agent');
      expect(offered.w.get(`${DIALOG} [data-test=delete-move]`).text()).toMatch(/^Move those members to Claude.* and delete$/);
      expect(offered.w.find(`${DIALOG} [data-test=not-offered]`).exists()).toBe(false);
      offered.w.unmount();
      wrappers = [];
      const older = await deleteDialog({ 'agents.notOffered': () => { throw new Error('unknown method agents.notOffered'); } });
      expect(older.w.get(`${DIALOG} [data-test=delete-move]`).text()).toBe('Move those members to Grok (unified) and delete');
      expect(older.w.find(`${DIALOG} [data-test=not-offered]`).exists()).toBe(false);
    });

    it('with no members on it, Delete deletes it', async () => {
      const { w, of } = await deleteDialog({ 'agentProfiles.delete': () => ({ deleted: true }) });
      expect(of('agentProfiles.delete')).toEqual([{ id: 5, moveToBase: false }]);
      expect(of('agentProfiles.changeBase')).toEqual([]);
      expect(w.find(DIALOG).exists()).toBe(false);
    });
  });

  it('a read-only viewer sees the sentence on the card, not the button', async () => {
    applyRemoteAccess('read');
    const { w } = await agents();
    expect(w.get(`${CARD} [data-test=not-offered]`).text()).toBe(NOTICE);
  });
});

describe('an older core, without agents.notOffered, that still lists Grok (unified)', () => {
  const older = {
    'agents.notOffered': () => { throw new Error('unknown method agents.notOffered'); },
    'agentProfiles.list': () => [...PROFILES, row(HIDDEN)],
  };
  for (const s of SCREENS) {
    it(`${s.name}: the saved agents show by name, with no notice`, async () => {
      for (const agent of AGENTS) {
        const f = core(s.where, agent, older);
        const w = await s.open(f.api);
        if (s.select) {
          expect(selectOf(w, s.select).value).toBe(agent);
          expect(shownIn(w, s.select)).toContain(nameOf(agent));
        } else expect(w.get(`[data-test="${s.line}"]`).text()).toContain(nameOf(agent));
        expect(w.find('[data-test=not-offered]').exists()).toBe(false);
        expect(f.writes()).toEqual([]);
        w.unmount();
        wrappers = [];
      }
    });
  }
});
