// @vitest-environment happy-dom
import { enableAutoUnmount, flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import AgentCommandLineDialog from '../../src/renderer/src/components/AgentCommandLineDialog.vue';
import AgentEditDialog from '../../src/renderer/src/components/AgentEditDialog.vue';
import AgentModelDialog from '../../src/renderer/src/components/AgentModelDialog.vue';
import AgentsDialog from '../../src/renderer/src/components/AgentsDialog.vue';
import ConciergeView from '../../src/renderer/src/components/ConciergeView.vue';
import MemberSettingsDialog from '../../src/renderer/src/components/MemberSettingsDialog.vue';
import TeamView from '../../src/renderer/src/components/TeamView.vue';
import ScriptCodePane from '../../src/renderer/src/scripts/ScriptCodePane.vue';
import TerminalApp from '../../src/renderer/src/TerminalApp.vue';
import type { AgentProfileRow, NotOfferedAgent, TerminalBanner } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// The core answers agents.commandLine, models, versionStatus, checkForUpdates, install, update and signIn for Antigravity
// (and a custom agent based on it) with the error code not_offered and the notice as its message; a tell, a terminal, a
// Concierge turn, a script chat and an agent test are refused with the same code and sentence. Every pane that makes such
// a call opens, shows the sentence once, as it is, and offers no retry and no raw error. A scripted fake core only.
enableAutoUnmount(afterEach);

const SENTENCE = 'Yawble does not support Antigravity.';
const HIDDEN = 'antigravity';
const MINE = 'My Agy';
const notOffered: NotOfferedAgent = { cli: HIDDEN, name: 'Antigravity', notice: SENTENCE, switchTo: { cli: 'grok', name: 'Grok Build (xAI)' }, chooseAgent: true };

type Answer = (params: any) => unknown;
/** The two shapes a refusal arrives in: the error's own code (a remote view, the bridge) or the desktop's text. */
type Form = 'code' | 'text';
const refusal = (form: Form) => () => {
  if (form === 'code') throw Object.assign(new Error(SENTENCE), { code: 'not_offered' });
  throw new Error(`Error invoking remote method 'core:call': CoreRpcError[not_offered]: ${SENTENCE}`);
};

/** The two cases of every screen: Antigravity itself and a custom agent based on it. */
const CASES: { name: string; agent: string; form: Form }[] = [
  { name: 'Antigravity itself', agent: HIDDEN, form: 'text' },
  { name: 'a custom agent based on it', agent: MINE, form: 'code' },
];

const row = (name: string, over: Partial<AgentProfileRow> = {}): AgentProfileRow =>
  ({ id: 0, name, baseCli: name, custom: false, defaultModel: '', argsBefore: [], argsAfter: [], removedArgs: [], ...over });
const mine = row(MINE, { id: 5, baseCli: HIDDEN, custom: true });
const PROFILES = ['claude', 'grok', 'codex', 'copilot', 'yawble-agent'].map((n) => row(n)).concat(mine);
const team = { id: 'tm4', name: 'payments', members: 1, running: 0, queued: 0, repoPath: null } as any;

function core(answers: Record<string, Answer>) {
  const calls: { method: string; params: any }[] = [];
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
const WRITES = /\.(set|save|update|create|add|remove|delete|duplicate|changeBase|codeAgent)/;
const BASE: Record<string, Answer> = { 'agents.notOffered': () => [notOffered], 'agentProfiles.list': () => PROFILES };

/** The sentence is on the screen once, with no error code or retry beside it. */
function expectSentenceOnce(w: VueWrapper) {
  expect(w.text().split(SENTENCE)).toHaveLength(2);
  expect(w.text()).not.toMatch(/not_offered|RpcError|Error invoking/);
  expect(w.text()).not.toMatch(/\bretry\b|try again/i);
}

describe.each(CASES)('a refused call: $name', ({ agent, form }) => {
  it('the command line dialog shows the sentence once and nothing else of the agent', async () => {
    const f = core({ ...BASE, 'agents.commandLine': refusal(form) });
    const w = mount(AgentCommandLineDialog, { props: { api: f.api, cli: agent, title: 'Antigravity', detected: null }, attachTo: document.body });
    await flushPromises();
    expect(w.get('[data-test=cmd-not-offered]').text()).toBe(SENTENCE);
    expect(w.find('[data-test=cmd-error]').exists()).toBe(false);
    expect(w.find('[data-test=cmd-sandbox]').exists()).toBe(false);
    expect(w.find('[data-test=cmd-headless]').exists()).toBe(false);
    expectSentenceOnce(w);
    expect(f.of('agents.commandLine')).toHaveLength(1);
  });

  it('the default model dialog shows the sentence once, with no list, no Refresh and no Save', async () => {
    const f = core({ ...BASE, 'agents.models': refusal(form) });
    const w = mount(AgentModelDialog, { props: { api: f.api, agent: agent === HIDDEN ? row(HIDDEN) : mine, title: 'Antigravity' }, attachTo: document.body });
    await flushPromises();
    expect(w.get('[data-test=model-dialog-not-offered]').text()).toBe(SENTENCE);
    expect(w.find('[data-test=model-dialog-error]').exists()).toBe(false);
    expect(w.find('[data-test=model-dialog-refresh]').exists()).toBe(false);
    expect(w.find('[data-test=model-dialog-pick]').exists()).toBe(false);
    expect(w.get('[data-test=model-dialog-save]').attributes('disabled')).toBeDefined();
    expectSentenceOnce(w);
    expect(f.of('agents.models')).toHaveLength(1);
    expect(f.calls.filter((c) => WRITES.test(c.method))).toEqual([]);
  });

  it('the custom agent editor shows the sentence once, asks for no preview again and offers no retry', async () => {
    const f = core({ ...BASE, 'agentProfiles.check': () => [], 'agents.commandLine': refusal(form), 'agents.models': refusal(form) });
    const initial = { name: MINE, defaultModel: '', argsBefore: [], argsAfter: [], removedArgs: [] };
    const w = mount(AgentEditDialog, { props: { api: f.api, mode: 'edit', baseCli: agent === HIDDEN ? HIDDEN : mine.baseCli, baseTitle: 'Antigravity', initial }, attachTo: document.body });
    await flushPromises();
    expect(w.get('[data-test=editor-not-offered]').text()).toBe(SENTENCE);
    expect(w.find('[data-test=editor-error]').exists()).toBe(false);
    expect(w.find('[data-test=editor-preview]').exists()).toBe(false);
    expectSentenceOnce(w);
    expect(f.of('agents.commandLine')).toHaveLength(1);
    expect(f.calls.filter((c) => WRITES.test(c.method) && c.method !== 'agentProfiles.check')).toEqual([]);
  });

  it('Member settings opens, shows the notice once and no error, and saves nothing', async () => {
    const f = core({
      ...BASE,
      'agents.models': refusal(form), 'agents.commandLine': refusal(form),
      'members.get': () => ({ id: 3, teamId: 'tm4', team: 'payments', name: 'Ada', role: 'member', cli: agent, instructions: 'Be brief.', model: '', credential: 'default' }),
      'policy.getMember': () => ({
        memberId: 3, backend: 'processcontainer', global: {}, override: {}, loosen: {}, widening: [], violations: [], loosenSummary: [], loosenApprovedAt: null,
        effective: { policy: {}, notes: [] }, implicit: { readwrite: [], readonly: [], denied: [] },
      }),
      'credentials.status': () => ({ claude: { mode: 'login' }, grok: { mode: 'login' } }),
    });
    const w = mount(MemberSettingsDialog, { props: { api: f.api, memberId: 3 }, attachTo: document.body });
    await flushPromises();
    expect(w.findAll('[data-test=not-offered]')).toHaveLength(1);
    expect(w.get('[data-test=not-offered-notice]').text()).toBe(SENTENCE);
    expectSentenceOnce(w);
    expect(f.of('agents.models').length).toBeGreaterThan(0);
    expect(f.calls.filter((c) => WRITES.test(c.method))).toEqual([]);
  });

  it('Agents opens with every call refused: the notice once, no error, no install, update or sign-in offer, nothing saved', async () => {
    const f = core({
      ...BASE,
      'agents.detect': () => [], 'agents.testSessions': () => [],
      'agents.versionStatus': refusal(form), 'agents.commandLine': refusal(form), 'agents.models': refusal(form),
      'agents.checkForUpdates': refusal(form), 'agents.install': refusal(form), 'agents.update': refusal(form), 'agents.signIn': refusal(form),
    });
    const w = mount(AgentsDialog, { props: { api: f.api, inline: true }, attachTo: document.body });
    await flushPromises();
    expect(w.find('[data-test=agents-error]').exists()).toBe(false);
    expect(w.find(`[data-test=agent-cli-${HIDDEN}]`).exists()).toBe(false);
    expect(w.text()).not.toMatch(/not_offered|RpcError|Error invoking/);
    expect(w.findAll('[data-test=not-offered]')).toHaveLength(1); // the one custom agent's tile
    expect(w.get('[data-test=not-offered-notice]').text()).toBe(SENTENCE);
    for (const t of ['tile-install-btn', 'tile-update', 'tile-signin']) expect([t, w.get(`[data-test="agent-custom-${MINE}"]`).find(`[data-test=${t}]`).exists()]).toEqual([t, false]);
    expect(f.calls.filter((c) => WRITES.test(c.method))).toEqual([]);
  });
});

describe.each(CASES)('a run refused with not_offered: $name', ({ agent, form }) => {
  it('Tell Manager shows the sentence as it is', async () => {
    const f = core({
      'teams.agents': () => [], 'bus.decisions': () => [], 'integrations.asks': () => [], 'teams.syncToBase': () => ({ on: false, note: null, behind: null }),
      'bus.deliverables': () => [], 'bus.tellManager': refusal(form),
    });
    const w = mount(TeamView, { props: { team, api: f.api, pollMs: 100000 }, attachTo: document.body });
    await flushPromises();
    await w.get('[data-test=tell-text]').setValue(`Use ${agent} please`);
    await w.get('[data-test=tell-send]').trigger('click');
    await flushPromises();
    expect(w.text().split(SENTENCE)).toHaveLength(2);
    expect(w.text()).not.toMatch(/not_offered|RpcError|Error invoking/);
  });

  it('the member terminal shows the sentence as it is', async () => {
    const banner = { title: 't', details: [], loosened: [], state: 'idle', runId: null, queuePosition: null, queueLength: 0, lastRunState: null, lastRunReason: null, memberId: 7, channel: 'c' } as TerminalBanner;
    const f = core({ 'terminal.banner': () => banner, 'terminal.attach': () => null, 'terminal.session': () => null, 'terminal.openInteractive': refusal(form) });
    const w = mount(TerminalApp, { props: { memberId: 7, api: f.api, pollMs: 60_000, embedded: true }, global: { stubs: { TerminalScreen: { template: '<div></div>', methods: { size: () => ({}) } } } }, attachTo: document.body });
    await flushPromises();
    await w.get('[data-test=open-interactive]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=terminal-error]').text()).toBe(SENTENCE);
    expect(w.text()).not.toMatch(/not_offered|RpcError|Error invoking/);
  });

  it('a Concierge turn shows the sentence as it is', async () => {
    const f = core({ 'concierge.send': refusal(form), 'concierge.get': () => null, 'concierge.defaults': () => ({}) });
    const agents = [{ id: 'claude', label: 'Claude', ready: true }];
    const w = mount(ConciergeView, { props: { conversationId: null, teams: [team], agents, defaultCli: 'claude', focusTeamId: null, api: f.api }, attachTo: document.body });
    await w.get('[data-test=composer-text]').setValue('Hello');
    await w.get('[data-test=composer-send]').trigger('click');
    await flushPromises();
    expect(w.text().split(SENTENCE)).toHaveLength(2);
    expect(w.text()).not.toMatch(/not_offered|RpcError|Error invoking/);
  });

  it('a script chat shows the sentence as it is', async () => {
    const f = core({
      'scripts.codeChat': () => ({ scriptId: 9, agent: 'claude', model: '', messages: [], turn: null }), 'scripts.codeSend': refusal(form),
      'agents.models': () => ({ models: [], source: 'builtin' }), ...BASE,
    });
    const w = mount(ScriptCodePane, { props: { api: f.api, script: { id: 9, name: 'Logger' }, agents: [{ id: 'claude', label: 'Claude', ready: true }], agentsLoaded: true }, attachTo: document.body });
    await flushPromises();
    await w.get('[data-test=script-code-text]').setValue('Add a log line');
    await w.get('[data-test=script-code-send]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=script-code-error]').text()).toBe(SENTENCE);
    expect(w.text()).not.toMatch(/not_offered|RpcError|Error invoking/);
  });

  it('an agent test on Agents shows the sentence as it is', async () => {
    const f = core({
      ...BASE, 'agents.detect': () => [{ cliId: 'claude', found: true, launcherPath: 'c', executablePath: 'c', version: '1.0.0', installKind: 'native', readOnlyFolders: [], configFolders: [], problems: [], installHelp: '', signIn: { status: 'signed-in', detail: null }, wrongAgent: null, variant: null }],
      'agents.testSessions': () => [], 'agents.versionStatus': () => null, 'agents.commandLine': () => null, 'agents.test': refusal(form),
    });
    const w = mount(AgentsDialog, { props: { api: f.api, inline: true }, attachTo: document.body });
    await flushPromises();
    await w.get('[data-test=test-claude]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=agents-error]').text()).toBe(SENTENCE);
  });
});
