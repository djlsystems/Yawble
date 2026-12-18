// @vitest-environment happy-dom
// The team-level usage-limit wait: header words, member card words, timed / untimed / needs-you holds, and the two
// actions (Switch the team to another agent now, Resume now). No real agent or provider: the api is a fake.
import { flushPromises, mount } from '@vue/test-utils';
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { defineComponent, h } from 'vue';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import MemberPane from '../../src/renderer/src/components/MemberPane.vue';
import Sidebar from '../../src/renderer/src/components/Sidebar.vue';
import TeamStateChip from '../../src/renderer/src/components/TeamStateChip.vue';
import UsageWaitNotice from '../../src/renderer/src/components/UsageWaitNotice.vue';
import { cardText, headerText, headline, holdForMember, holdsForTeam, loadTeamAgents, loadUsageHolds, localResetTime, setTeamAgents, usageHolds, forgetUsageHoldsRead } from '../../src/renderer/src/usageHolds';
import type { AgentCard, TeamSummary, UsageHold } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import { noteChangeEvents } from '../../src/renderer/src/usePoll';

const hold = (o: Partial<UsageHold> = {}): UsageHold => ({
  failedSeq: 'ENG-M1', deliverable: 'ENG-D9', member: 'alpha/Ann', key: 'agent:claude/default', scope: 'agent', agent: 'claude', credential: 'default',
  kind: 'usage', until: '2026-12-14T18:30:00Z', resetKnown: true, actionRequired: false, step: 0, reason: null, evidence: null,
  since: '2026-12-14T16:00:00Z', active: true, endedBy: null, ...o,
});
const card = (name: string, cli: string): AgentCard => ({ member: { id: 1, teamId: 'tm1', team: 'alpha', name, role: 'member', cli, instructions: '', model: '', credential: 'default' } } as unknown as AgentCard);
const team = { running: 0, queued: 0, paused: false, waiting: 0 };
const timeOf = (iso: string) => localResetTime(iso, new Date(iso));

beforeEach(() => { usageHolds.value = []; forgetUsageHoldsRead(); });

describe('words', () => {
  it('timed: header and card say the agent and the local time', () => {
    const t = timeOf('2026-12-14T18:30:00Z');
    expect(headerText(hold())).toBe(`Waiting: Claude Code usage limit, resumes ${localResetTime('2026-12-14T18:30:00Z')}`);
    expect(cardText(hold())).toBe(`waiting for Claude Code usage limit, resets at ${localResetTime('2026-12-14T18:30:00Z')}`);
    expect(t).toMatch(/\d/);
  });
  it('an estimated reset is said to be one', () => expect(cardText(hold({ resetKnown: false }))).toMatch(/\(estimated\)$/));
  it('untimed monthly cap has no time', () => {
    const h = hold({ kind: 'monthly', until: null, actionRequired: true, agent: 'yawble-agent' });
    expect(headerText(h)).toMatch(/monthly usage limit/);
    expect(headerText(h)).not.toMatch(/resumes/);
    expect(cardText(h)).toMatch(/no reset time/);
  });
  it('a member-only rate hold says "rate limit", never "usage limit"', () => {
    const h = hold({ kind: 'rate', scope: 'member', member: 'alpha/Ann' });
    expect(headerText(h)).toMatch(/^Waiting: Claude Code rate limit, resumes /);
    expect(cardText(h)).toMatch(/^waiting for Claude Code rate limit, resets at /);
    expect(headerText(h)).not.toMatch(/usage limit/);
    expect(cardText(h)).not.toMatch(/usage limit/);
  });
  it('an untimed rate hold says "rate limit" and not "monthly"', () => {
    const h = hold({ kind: 'rate', until: null });
    expect(headerText(h)).toMatch(/rate limit/);
    expect(cardText(h)).toBe('waiting for Claude Code rate limit, no reset time given');
    expect(headerText(h) + cardText(h)).not.toMatch(/monthly|usage limit/);
  });
  it('a timed usage hold says "usage limit", not "monthly"', () => {
    expect(headerText(hold())).not.toMatch(/monthly|rate limit/);
    expect(cardText(hold())).not.toMatch(/monthly|rate limit/);
  });
  it('an untimed usage hold says "usage limit" and not "monthly"', () => {
    const h = hold({ kind: 'usage', until: null });
    expect(headerText(h)).toMatch(/usage limit/);
    expect(headerText(h) + cardText(h)).not.toMatch(/monthly|rate limit/);
  });
  it('only the monthly hold says "monthly usage limit", on header and card', () => {
    const h = hold({ kind: 'monthly', until: null, agent: 'yawble-agent' });
    expect(cardText(h)).toMatch(/monthly usage limit, no reset time given$/);
    expect(headerText(h)).not.toMatch(/rate limit/);
  });
  it('headline: a hold that needs a person first, then the soonest', () => {
    const soon = hold({ key: 'a', until: '2026-12-14T17:00:00Z' }), late = hold({ key: 'b', until: '2026-12-14T19:00:00Z' });
    expect(headline([late, soon])).toBe(soon);
    const need = hold({ key: 'c', until: null, actionRequired: true });
    expect(headline([soon, need])).toBe(need);
    expect(headline([])).toBeNull();
  });
  it('team and member selection: ended holds and other teams are ignored; an agent hold covers its agent', () => {
    const own = hold({ scope: 'member', member: 'alpha/Ann' }), other = hold({ scope: 'member', member: 'beta/Bob', key: 'member:beta/Bob' });
    const ended = hold({ active: false, member: 'alpha/Cy' });
    expect(holdsForTeam([own, other, ended], 'alpha')).toEqual([own]);
    expect(holdsForTeam([hold({ member: 'beta/Bob' })], 'alpha', ['claude'])).toHaveLength(1);
    expect(holdsForTeam([hold({ member: 'beta/Bob' })], 'alpha', ['codex'])).toHaveLength(0);
    expect(holdForMember([own], 'ALPHA/ann')).toBe(own);
    expect(holdForMember([own], 'alpha/Dan')).toBeNull();
  });
});

describe('TeamStateChip', () => {
  it('says the wait in place of Idle and Queued, with data-state=limit', () => {
    for (const q of [0, 2]) {
      const w = mount(TeamStateChip, { props: { team: { ...team, queued: q }, hold: hold() } });
      expect(w.text()).toMatch(/^Waiting: Claude Code usage limit, resumes /);
      expect(w.attributes('data-state')).toBe('limit');
    }
  });
  it('a running team keeps Running; no hold keeps Idle', () => {
    expect(mount(TeamStateChip, { props: { team: { ...team, running: 1 }, hold: hold() } }).text()).toBe('Running');
    expect(mount(TeamStateChip, { props: { team } }).text()).toBe('Idle');
    expect(mount(TeamStateChip, { props: { team, hold: null } }).attributes('data-state')).toBe('idle');
  });
});

describe('loadUsageHolds', () => {
  it('keeps only active holds; an older core without the call shows none', async () => {
    const call = vi.fn().mockResolvedValue({ holds: [hold(), hold({ key: 'x', active: false })], maxAutomaticResumes: 3, now: '' });
    await loadUsageHolds({ call } as unknown as YawbleApi);
    expect(call).toHaveBeenCalledWith('bus.usageHolds', {});
    expect(usageHolds.value).toHaveLength(1);
    await loadUsageHolds({ call: vi.fn().mockRejectedValue(new Error('unknown method')) } as unknown as YawbleApi);
    expect(usageHolds.value).toHaveLength(1); // a failed read leaves what showed
  });
  it('reads at most every 15 s unless forced', async () => {
    const call = vi.fn().mockResolvedValue({ holds: [], maxAutomaticResumes: 3, now: '' });
    const api = { call } as unknown as YawbleApi;
    noteChangeEvents(api, { changeEvents: true } as never);
    await loadUsageHolds(api); await loadUsageHolds(api);
    expect(call).toHaveBeenCalledTimes(1);
    await loadUsageHolds(api, true);
    expect(call).toHaveBeenCalledTimes(2);
  });
});

describe('MemberPane', () => {
  const paneCard = (name: string, cli: string): AgentCard => ({
    member: { id: 7, teamId: 'tm1', team: 'alpha', name, role: 'member', cli, instructions: '', model: '', credential: 'default' }, state: 'idle', queuePosition: null,
    queueLength: 0, queuedInstructions: 0, statusLine: '', runId: null, runStartedAt: null, lastRunState: null, lastRunReason: null, net: 'model + bus',
    wallTimeout: '2 h', loosened: [], policyProblems: [],
  } as unknown as AgentCard);
  const Screen = defineComponent({ setup: (_, { expose }) => { expose({ size: () => ({ cols: 80, rows: 24 }) }); return () => h('div'); } });
  const paneText = async (c: AgentCard) => {
    const w = mount(MemberPane, { props: { card: c, api: { call: vi.fn().mockResolvedValue(null) } as unknown as YawbleApi }, global: { stubs: { TerminalScreen: Screen } } });
    await flushPromises();
    const t = w.text();
    w.unmount();
    return t;
  };
  const words = `waiting for Claude Code usage limit, resets at ${localResetTime('2026-12-14T18:30:00Z')}`;

  it('a member-scoped hold shows on that member only', async () => {
    usageHolds.value = [hold({ scope: 'member', member: 'alpha/Ann', key: 'member:alpha/Ann' })];
    expect(await paneText(paneCard('Ann', 'claude'))).toContain(words);
    expect(await paneText(paneCard('Bob', 'claude'))).not.toContain('usage limit');
  });
  it('an agent-scoped hold shows on every member of that agent, and not on another agent', async () => {
    usageHolds.value = [hold({ member: 'beta/Zed' })];
    expect(await paneText(paneCard('Ann', 'claude'))).toContain(words);
    expect(await paneText(paneCard('Bob', 'codex'))).not.toContain('usage limit');
  });
});

describe('the agent list agrees across header, dot and chip', () => {
  it('an agent hold raised in another team shows in the sidebar dot, the Teams list and the Teams table once the team agents are known', async () => {
    usageHolds.value = [hold({ member: 'beta/Bob' })];
    const t = { id: 'tm1', name: 'alpha', repoPath: null, members: 1, running: 0, queued: 0 } as TeamSummary;
    setTeamAgents('alpha', ['claude']);
    expect(headline(holdsForTeam(usageHolds.value, 'alpha'))).not.toBeNull();
    const side = mount(Sidebar, { props: { view: 'teams', conversations: [], teams: [t], conversationId: null, teamId: null, slots: null, remote: false } });
    expect(side.find('[data-state=limit]').exists()).toBe(true);
    side.unmount();
    setTeamAgents('alpha', ['codex']);
    expect(holdsForTeam(usageHolds.value, 'alpha')).toHaveLength(0);
    const side2 = mount(Sidebar, { props: { view: 'teams', conversations: [], teams: [t], conversationId: null, teamId: null, slots: null, remote: false } });
    expect(side2.find('[data-state=limit]').exists()).toBe(false);
    side2.unmount();
    setTeamAgents('alpha', []);
  });
  it('loadTeamAgents reads each team members only while an agent hold is active', async () => {
    const call = vi.fn(async () => [card('Ann', 'claude')]);
    const api = { call } as unknown as YawbleApi;
    usageHolds.value = [];
    await loadTeamAgents(api, [{ id: 'tm1', name: 'gamma' }]);
    expect(call).not.toHaveBeenCalled();
    usageHolds.value = [hold()];
    await loadTeamAgents(api, [{ id: 'tm1', name: 'gamma' }]);
    expect(call).toHaveBeenCalledWith('teams.agents', { teamId: 'tm1' });
    expect(holdsForTeam([hold({ member: 'beta/Bob' })], 'gamma')).toHaveLength(1);
    setTeamAgents('gamma', []);
  });
  it('on a phone the notice buttons are 44px and full width', () => {
    const css = readFileSync(resolve(__dirname, '../../src/renderer/src/components/UsageWaitNotice.vue'), 'utf8');
    expect(css).toMatch(/@media \(max-width: 700px\)\s*\{\s*\.acts button \{[^}]*flex: 1 1 100%[^}]*min-height: 44px/);
  });
});

describe('UsageWaitNotice', () => {
  const api = () => ({ call: vi.fn(async (m: string) => (m === 'bus.usageHolds' ? { holds: [], maxAutomaticResumes: 3, now: '' } : { resumed: [] })) });
  const cards = [card('Ann', 'claude'), card('Bob', 'codex')];

  it('timed: shows the header words, one line per hold, and both actions', () => {
    const w = mount(UsageWaitNotice, { props: { api: api() as unknown as YawbleApi, holds: [hold()], cards } });
    expect(w.get('[data-test=usage-wait-text]').text()).toMatch(/^Waiting: Claude Code usage limit, resumes /);
    expect(w.get('[data-test=usage-wait-switch]').text()).toBe('Switch the team to another agent now');
    expect(w.get('[data-test=usage-wait-resume]').text()).toBe('Resume now');
    expect(w.find('[data-test=usage-wait-needs-you]').exists()).toBe(false);
    expect(w.find('[role=status]').exists()).toBe(true);
  });
  it('Switch opens the shared picker for every affected member only', async () => {
    const w = mount(UsageWaitNotice, { props: { api: api() as unknown as YawbleApi, holds: [hold()], cards } });
    await w.get('[data-test=usage-wait-switch]').trigger('click');
    const sent = w.emitted('switch')![0][0] as AgentCard[];
    expect(sent.map((c) => c.member.name)).toEqual(['Ann']);
  });
  it('untimed monthly cap needing a person says so', () => {
    const h = hold({ kind: 'monthly', until: null, actionRequired: true, agent: 'yawble-agent' });
    const w = mount(UsageWaitNotice, { props: { api: api() as unknown as YawbleApi, holds: [h], cards: [card('Zed', 'yawble-agent')] } });
    expect(w.get('[data-test=usage-wait-needs-you]').text()).toMatch(/Needs you/);
    expect(w.get('[data-test=usage-wait-text]').text()).not.toMatch(/resumes/);
  });
  it('Resume now resumes each hold by key, reads the holds again and says changed', async () => {
    const a = api();
    const w = mount(UsageWaitNotice, { props: { api: a as unknown as YawbleApi, holds: [hold(), hold({ key: 'member:alpha/Ann', scope: 'member' })], cards } });
    await w.get('[data-test=usage-wait-resume]').trigger('click');
    await flushPromises();
    expect(a.call).toHaveBeenCalledWith('bus.usageHoldResume', { key: 'agent:claude/default' });
    expect(a.call).toHaveBeenCalledWith('bus.usageHoldResume', { key: 'member:alpha/Ann' });
    expect(a.call).toHaveBeenCalledWith('bus.usageHolds', {});
    expect(w.emitted('changed')).toHaveLength(1);
  });
  it('a refused Resume shows the error and stays usable', async () => {
    const a = { call: vi.fn().mockRejectedValue(new Error('refused')) };
    const w = mount(UsageWaitNotice, { props: { api: a as unknown as YawbleApi, holds: [hold()], cards } });
    await w.get('[data-test=usage-wait-resume]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=usage-wait-error]').text()).toMatch(/refused/);
    expect(w.get('[data-test=usage-wait-resume]').attributes('disabled')).toBeUndefined();
  });
});
