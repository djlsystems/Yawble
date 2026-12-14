// @vitest-environment happy-dom
// The team-level usage-limit wait: header words, member card words, timed / untimed / needs-you holds, and the two
// actions (Switch the team to another agent now, Resume now). No real agent or provider: the api is a fake.
import { flushPromises, mount } from '@vue/test-utils';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import TeamStateChip from '../../src/renderer/src/components/TeamStateChip.vue';
import UsageWaitNotice from '../../src/renderer/src/components/UsageWaitNotice.vue';
import { cardText, headerText, headline, holdForMember, holdsForTeam, loadUsageHolds, localResetTime, usageHolds, forgetUsageHoldsRead } from '../../src/renderer/src/usageHolds';
import type { AgentCard, UsageHold } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import { noteChangeEvents } from '../../src/renderer/src/usePoll';

const hold = (o: Partial<UsageHold> = {}): UsageHold => ({
  failedSeq: 1, deliverable: 9, member: 'alpha/Ann', key: 'agent:claude/default', scope: 'agent', agent: 'claude', credential: 'default',
  kind: 'usage', until: '2026-12-14T18:30:00Z', resetKnown: true, actionRequired: false, step: 0, reason: null, evidence: null,
  since: '2026-12-14T16:00:00Z', active: true, endedBy: null, ...o,
});
const card = (name: string, cli: string): AgentCard => ({ member: { id: 1, teamId: 1, team: 'alpha', name, role: 'member', cli, instructions: '', model: '', credential: 'default' } } as unknown as AgentCard);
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
