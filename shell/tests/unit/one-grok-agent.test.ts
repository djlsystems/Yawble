// @vitest-environment happy-dom
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import { agentClis, canonicalCli, cliLabel, cliName, installable, oneGrok, oneGrokProfiles, wrongBuildLabel } from '../../src/renderer/src/agentClis';
import { agentPillText, agentPillTitle } from '../../src/renderer/src/memberModel';
import { pausedReason, usePolicy } from '../../src/renderer/src/policyView';
import { holdAgentName, holdForMember, holdsForTeam } from '../../src/renderer/src/usageHolds';
import { conciergeDefaults, rememberConciergeDefaults, savedConciergeAgent } from '../../src/renderer/src/conciergeDefault';
import { hireRowOf } from '../../src/renderer/src/hireRows';
import { useAgentOptions } from '../../src/renderer/src/agentOptions';
import ChatMessage from '../../src/renderer/src/components/ChatMessage.vue';
import MemberSettingsDialog from '../../src/renderer/src/components/MemberSettingsDialog.vue';
import MembersAgentDialog from '../../src/renderer/src/components/MembersAgentDialog.vue';
import type { AgentProfileRow, ComputerPolicyDoc, UsageHold } from '../../src/shared/coreTypes';
import { notSignedIn, legacy, signInApi } from './grok-signin-fixtures';

// There is one Grok agent, `grok`. "grok-unified" is an older name of it: old history, stored settings and an older core
// may still say it. It reads as Grok everywhere and no picker offers it. Made-up answers only.
const OLD = 'grok-unified';
const profile = (name: string, extra: Partial<AgentProfileRow> = {}): AgentProfileRow =>
  ({ id: 0, name, baseCli: name, custom: false, defaultModel: '', argsBefore: [], argsAfter: [], removedArgs: [], ...extra });

afterEach(() => { document.body.innerHTML = ''; conciergeDefaults.value = null; savedConciergeAgent.value = null; });

describe('the older id of Grok', () => {
  it('reads as grok in any letter case with spaces around it, and nothing else does', () => {
    for (const id of [OLD, 'GROK-UNIFIED', ' Grok-Unified ']) {
      expect(canonicalCli(id), id).toBe('grok');
      expect(cliLabel(id), id).toBe('Grok');
      expect(cliName(id), id).toBe('Grok');
      expect(wrongBuildLabel(id), id).toBe('Needs Grok 2.x');
    }
    for (const id of ['grok', 'grok-unified-x', 'My Grok', 'claude', '']) expect(canonicalCli(id), id).toBe(id);
  });

  it('is in no list of agents: one row, "Grok", with no Install', () => {
    expect(agentClis.filter((c) => /grok/i.test(c.id))).toEqual([{ id: 'grok', label: 'Grok' }]);
    expect(installable).not.toContain('grok');
    expect(installable).not.toContain(OLD);
  });

  it('detection from an older core with two rows is one Grok: the row that describes 2.x, in Grok\'s place', () => {
    const older = notSignedIn({}, { cliId: OLD });
    const codex = notSignedIn({}, { cliId: 'codex' });
    expect(oneGrok([legacy('old words'), older, codex])).toEqual([{ ...older, cliId: 'grok' }, codex]);
    expect(oneGrok([codex, older])).toEqual([codex, { ...older, cliId: 'grok' }]);
    const now = [notSignedIn(), codex];
    expect(oneGrok(now)).toBe(now);
  });

  it('agent rows from an older core are one built-in Grok, and an agent based on the older id is based on grok', () => {
    const mine = profile('Mine', { id: 4, custom: true, baseCli: OLD });
    const rows = oneGrokProfiles([profile('claude'), profile('grok', { defaultModel: 'grok-4.5' }), profile(OLD, { defaultModel: 'grok-4.6' }), mine]);
    expect(rows.map((r) => [r.name, r.baseCli, r.defaultModel])).toEqual([['claude', 'claude', ''], ['grok', 'grok', 'grok-4.6'], ['Mine', 'grok', '']]);
    expect(oneGrokProfiles([profile('grok', { defaultModel: 'grok-4.5' }), profile(OLD)])[0]!.defaultModel).toBe('grok-4.5');
    expect(oneGrokProfiles([profile(OLD)]).map((r) => r.name)).toEqual(['grok']);
  });

  it('shows as Grok in old history: a member\'s pill and a chat\'s answer', () => {
    const shown = { name: 'grok-4.7', source: 'settings', at: null } as const;
    expect(agentPillText(OLD, shown)).toBe('grok/grok-4.7');
    expect(agentPillText(OLD, null)).toBe('grok');
    expect(agentPillTitle(OLD, shown)).toBe('grok/grok-4.7\nFrom your Grok settings');
    const answer = mount(ChatMessage, { props: { role: 'assistant', text: 'Done.', cli: OLD } });
    expect(answer.get('.who').text()).toMatch(/· grok$/);
  });

  it('is the same agent for a usage wait, whichever id the wait or the member has', () => {
    const hold = (agent: string) => ({ active: true, scope: 'agent', member: 'other/Ann', agent }) as UsageHold;
    for (const [wait, member] of [[OLD, 'grok'], ['grok', OLD]] as const) {
      expect(holdForMember([hold(wait)], 'team/Ben', member)?.agent).toBe(wait);
      expect(holdsForTeam([hold(wait)], 'team', [member])).toHaveLength(1);
      expect(holdAgentName(hold(wait))).toBe('Grok');
    }
    expect(holdForMember([hold(OLD)], 'team/Ben', 'claude')).toBeNull();
    expect(holdForMember([hold(OLD)], 'team/Ben', null)).toBeNull();
  });

  it('a saved Concierge default and a hire row under it are Grok\'s', () => {
    rememberConciergeDefaults({ defaultAgent: OLD, savedAgent: OLD, savedModel: null, effectiveAgent: OLD, effectiveModel: null, fallbackReason: null });
    expect(savedConciergeAgent.value).toBe('grok');
    expect(conciergeDefaults.value).toMatchObject({ savedAgent: 'grok', effectiveAgent: 'grok' });
    expect(hireRowOf({ role: 'Developer', agent: OLD, model: null }).agent).toBe('grok');
  });
});

describe('the organization\'s policy with Grok\'s older id', () => {
  const doc = (allowed: Record<string, string[]>, agent = 'claude') =>
    ({ managed: true, restrictsAgents: true, org: 'Acme', allowed, default: { agent, model: 'grok-4.7' } }) as unknown as ComputerPolicyDoc;

  it('uses the older id\'s list when there is one, else grok\'s', () => {
    const both = doc({ grok: ['grok-3'], [OLD]: ['grok-4.7'] });
    expect(pausedReason(both, 'grok', 'grok-4.7')).toBeNull();
    expect(pausedReason(both, 'grok', 'grok-3')).toBe('Acme does not allow grok / grok-3 here. Choose an allowed one.');
    expect(pausedReason(doc({ [OLD]: ['*'] }), 'grok', 'x')).toBeNull();
    expect(pausedReason(doc({ grok: ['*'] }), OLD, 'x')).toBeNull();
    expect(pausedReason(doc({ claude: ['*'] }), OLD)).toBe('Acme does not allow grok here. Choose an allowed one.');
  });

  it('a default that names it is Grok', async () => {
    const policy = usePolicy(signInApi({ 'policy.view': () => doc({ [OLD]: ['*'] }, OLD) }).api);
    await policy.load();
    expect(policy.agentReason('grok')).toBeNull();
    expect(policy.defaultChoice.value).toEqual({ agent: 'grok', model: 'grok-4.7' });
  });
});

describe('pickers never offer the older id', () => {
  const olderList = () => [profile('claude'), profile('grok'), profile(OLD), profile('Mine', { id: 4, custom: true, baseCli: OLD })];

  it('the shared agent picker and the Members page\'s', async () => {
    const { api } = signInApi({ 'agentProfiles.list': olderList, 'agents.models': () => ({ models: [], source: 'builtin' }) });
    let options!: ReturnType<typeof useAgentOptions>;
    mount({ setup() { options = useAgentOptions(api); return () => null; } });
    const dialog = mount(MembersAgentDialog, { props: { api, cards: [] }, attachTo: document.body });
    await flushPromises();
    expect(options.value.map((o) => o.id)).not.toContain(OLD);
    expect(options.value.filter((o) => o.label === 'Grok')).toHaveLength(1);
    const offered = Array.from(document.querySelectorAll('option')).map((o) => o.value);
    expect(offered).toContain('grok');
    expect(offered).not.toContain(OLD);
    dialog.unmount();
  });

  it('the backlog\'s new-team pickers, whose options are written in the template', () => {
    for (const file of ['BacklogDispatch.vue', 'BacklogBulkBar.vue']) {
      const source = readFileSync(resolve(__dirname, '../../src/renderer/src/board', file), 'utf8');
      expect(source.match(/<option value="grok[^<]*<\/option>/g), file).toEqual(['<option value="grok">Grok</option>']);
    }
  });
});

describe('Member settings: the credential of a Grok member', () => {
  function open(cli: string, credential: string) {
    const member = { id: 3, teamId: 'tm1', team: 'T', name: 'Ada', role: 'member', cli, instructions: '', model: '', credential };
    const lines = { headless: { argv: [], env: [] }, interactive: { argv: [], env: [] }, model: { model: '', source: 'cli', label: '' } };
    const f = signInApi({
      'members.get': () => member,
      'policy.getMember': () => ({ backend: 'x', global: {}, override: {}, loosen: {}, widening: [], violations: [], effective: { notes: [] }, implicit: { readwrite: [], readonly: [], denied: [] }, loosenSummary: [] }),
      'credentials.status': () => ({ claude: { mode: 'subscription' }, grok: { mode: 'apiKey', apiKey: { connected: true } } }),
      'agentProfiles.list': () => [profile('claude'), profile('grok'), profile('Mine', { id: 4, custom: true, baseCli: 'grok' })],
      'agents.models': () => ({ models: ['grok-4.7'], source: 'builtin' }),
      'agents.commandLine': () => lines,
      'members.update': (p: Record<string, unknown>) => ({ ...member, ...p }),
    });
    const w = mount(MemberSettingsDialog, { props: { memberId: 3, api: Object.assign(f.api, { getAvailableBackends: async () => [] }) } });
    return { ...f, w };
  }

  it.each([
    ['grok', 'apiKey'], ['grok', 'login'], ['grok', 'default'], [OLD, 'default'], ['Mine', 'apiKey'],
  ])('%s with "%s" stored opens on the one sign-in its runs use, saves, and touches no key', async (cli, stored) => {
    const { w, calls } = open(cli, stored);
    await flushPromises();
    const select = w.get('[data-test=member-credential]');
    expect(select.findAll('option').map((o) => o.text())).toEqual(['Its own sign-in on this computer']);
    expect((select.element as HTMLSelectElement).value).toBe('default');
    expect(w.text()).not.toContain('xAI');
    await w.get('[data-test=save-general]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=settings-saved]').text()).toBe('Saved.');
    expect(calls.find((c) => c.method === 'members.update')!.params).toMatchObject({ cli: cli === OLD ? 'grok' : cli, credential: 'default' });
    expect(calls.map((c) => c.method).filter((m) => m.startsWith('credentials.') && m !== 'credentials.status')).toEqual([]);
    w.unmount();
  });

  it('a Claude Code member keeps its three choices and its stored one', async () => {
    const { w } = open('claude', 'apiKey');
    await flushPromises();
    const select = w.get('[data-test=member-credential]');
    expect(select.findAll('option').map((o) => (o.element as HTMLOptionElement).value)).toEqual(['default', 'subscription', 'apiKey']);
    expect((select.element as HTMLSelectElement).value).toBe('apiKey');
    w.unmount();
  });
});
