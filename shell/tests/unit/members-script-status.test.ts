// @vitest-environment happy-dom
// A script member's Status and Last report in the members table come from its script's own last run (scripts.list),
// the same words as its tile; an old agent run never decides them. Fakes only.
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import MembersTable from '../../src/renderer/src/components/MembersTable.vue';
import ScriptMemberPane from '../../src/renderer/src/components/ScriptMemberPane.vue';
import TeamMembers from '../../src/renderer/src/components/TeamMembers.vue';
import { orderMembers, reportOf, stateOfMember, statusOf } from '../../src/renderer/src/membersOrder';
import { scriptUsesOf } from '../../src/renderer/src/scripts/scriptUses';
import type { AgentCard } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

function card(id: number, name: string, p: Partial<AgentCard> = {}): AgentCard {
  return {
    member: { id, teamId: 'tm1', team: 'payments', name, role: 'member', cli: 'claude', instructions: '', model: '', credential: 'default' },
    state: 'idle', queuePosition: null, queueLength: 0, queuedInstructions: 0, statusLine: null,
    runId: null, runStartedAt: null, lastRunState: null, lastRunReason: null, ...p,
  } as AgentCard;
}
// The old agent run of the script's member: failed, with a stale "needs decision" report.
const staleScript = (id: number, name: string, p: Partial<AgentCard> = {}) => card(id, name, {
  kind: 'script', lastRunState: 'failed', attention: 'failed', statusLine: 'needs decision: The script release-watcher', ...p,
});

type Run = { id: number; status: string; reason: string | null };
const useOf = (memberId: number, lastRun: Run | null, reports: { id: number; text: string }[] = []) => ({
  useId: memberId, teamId: 'tm1', team: 'payments', memberId, member: 'x', timeoutMin: null, maxTells: 0, running: false, lastRun, reports,
});
const summary = (id: number, uses: ReturnType<typeof useOf>[]) => ({ id, key: `s${id}`, name: `s${id}`, description: '', saved: true, savedCommit: null, updatedAt: '', teams: uses, running: false, lastRun: null });

const watcher = () => staleScript(10, 'release-watcher');
const list = () => [summary(1, [useOf(10, { id: 6171, status: 'skipped', reason: 'nothing new' })])];
const uses = () => scriptUsesOf(list());

let mounted: { unmount(): void }[] = [];
afterEach(() => { for (const w of mounted) w.unmount(); mounted = []; });

describe('statusOf / reportOf', () => {
  it('a script member reads its last script run, not its old agent run', () => {
    expect(statusOf(watcher(), uses())).toBe('Skipped');
    expect(reportOf(watcher(), uses())).toBe('nothing new');
  });
  it('an open question reads Needs you', () => {
    expect(statusOf(staleScript(10, 'w', { attention: 'decision' }), uses())).toBe('Needs you');
    expect(statusOf(staleScript(10, 'w', { decisionId: 4 }), uses())).toBe('Needs you');
  });
  it('no run yet reads No runs yet and never the agent failure; not loaded reads a dash', () => {
    expect(statusOf(watcher(), scriptUsesOf([summary(1, [useOf(10, null)])]))).toBe('No runs yet');
    expect(statusOf(watcher(), null)).toBe('—');
    expect(reportOf(watcher(), null)).toBe('');
  });
  it('the newest report stands in when the run has no reason', () => {
    const u = scriptUsesOf([summary(1, [useOf(10, { id: 1, status: 'succeeded', reason: null }, [{ id: 1, text: 'checked 3' }])])]);
    expect(statusOf(watcher(), u)).toBe('Succeeded');
    expect(reportOf(watcher(), u)).toBe('checked 3');
  });
  it('an agent member is unchanged', () => {
    const a = card(2, 'DeveloperAda', { attention: 'failed', statusLine: ' did it ' });
    expect(statusOf(a, uses())).toBe('Last run failed');
    expect(reportOf(a, uses())).toBe('did it');
  });
});

const failedList = () => [summary(1, [useOf(10, { id: 6172, status: 'failed', reason: 'boom' })])];

describe('stateOfMember', () => {
  it('a script member follows its last run: skipped is not failed, failed is, a question is a decision', () => {
    expect(stateOfMember(watcher(), uses())).toBe('idle');
    expect(stateOfMember(watcher(), scriptUsesOf(failedList()))).toBe('failed');
    expect(stateOfMember(watcher(), scriptUsesOf([summary(1, [useOf(10, null)])]))).toBe('idle');
    expect(stateOfMember(watcher(), null)).toBe('idle');
    expect(stateOfMember(staleScript(10, 'w', { attention: 'decision' }), uses())).toBe('decision');
  });
  it('an agent member keeps its card state', () => {
    expect(stateOfMember(card(2, 'DeveloperAda', { attention: 'failed' }), uses())).toBe('failed');
    expect(stateOfMember(card(2, 'DeveloperAda'), uses())).toBe('idle');
  });
});

describe('Teams list tile strip', () => {
  const apiOf = (scripts: unknown[], calls: string[]) => ({
    call: async (m: string) => { calls.push(m); return m === 'scripts.list' ? scripts : [watcher(), card(2, 'DeveloperAda')]; },
    onEvent: () => () => {},
  }) as unknown as YawbleApi;
  it('the ring and tooltip of a script member are its last run, not the failed agent card', async () => {
    const calls: string[] = [];
    const t = mount(TeamMembers, { props: { teamId: 'tm1', api: apiOf(list(), calls), fallback: 'none', pollMs: 600000 } });
    mounted.push(t);
    await flushPromises();
    const [w, a] = t.findAll('[data-test=team-member]');
    expect(w.attributes('data-state')).toBe('idle');
    expect(w.attributes('title')).toContain('Skipped');
    expect(w.attributes('title')).not.toContain('failed');
    expect(a.attributes('data-state')).toBe('idle');
    expect(calls.filter((m) => m === 'scripts.list')).toHaveLength(1);
  });
  it('a failed script run rings failed', async () => {
    const t = mount(TeamMembers, { props: { teamId: 'tm1', api: apiOf(failedList(), []), fallback: 'none', pollMs: 600000 } });
    mounted.push(t);
    await flushPromises();
    const w = t.findAll('[data-test=team-member]')[0];
    expect(w.attributes('data-state')).toBe('failed');
    expect(w.attributes('title')).toContain('Failed');
  });
  it('a team with no script member never asks for scripts', async () => {
    const calls: string[] = [];
    const api = { call: async (m: string) => { calls.push(m); return [card(2, 'DeveloperAda')]; }, onEvent: () => () => {} } as unknown as YawbleApi;
    const t = mount(TeamMembers, { props: { teamId: 'tm1', api, fallback: 'none', pollMs: 600000 } });
    mounted.push(t);
    await flushPromises();
    expect(calls).not.toContain('scripts.list');
  });
});

describe('members table', () => {
  it('the row colour follows the script run: skipped has no is-failed, failed has', () => {
    const ok = mount(MembersTable, { props: { cards: [watcher()], selected: [], scriptUses: uses() } });
    mounted.push(ok);
    expect(ok.get('[data-test=members-row]').classes()).not.toContain('is-failed');
    const bad = mount(MembersTable, { props: { cards: [watcher()], selected: [], scriptUses: scriptUsesOf(failedList()) } });
    mounted.push(bad);
    expect(bad.get('[data-test=members-row]').classes()).toContain('is-failed');
  });
  it('shows the script status and reason; the tile shows the same status word', async () => {
    const t = mount(MembersTable, { props: { cards: [watcher()], selected: [], scriptUses: uses() } });
    mounted.push(t);
    expect(t.get('[data-test=members-status]').text()).toBe('Skipped');
    expect(t.get('[data-test=members-report]').text()).toBe('nothing new');
    const api = { call: async () => list(), onEvent: () => () => {} } as unknown as YawbleApi;
    const pane = mount(ScriptMemberPane, { props: { card: watcher(), api } });
    mounted.push(pane);
    await flushPromises();
    expect(pane.get('[data-test=script-member-last]').text()).toContain('Skipped');
    expect(pane.get('[data-test=script-member-last]').text()).toContain('nothing new');
  });
  it('sorts by the script value', () => {
    const a = card(2, 'DeveloperAda', { attention: 'failed' }); // "Last run failed"
    const w = watcher(); // "Skipped"
    const u = uses();
    expect(orderMembers([w, a], { key: 'status', dir: 'asc' }, () => [], u).map((c) => c.member.name)).toEqual(['DeveloperAda', 'release-watcher']);
    expect(orderMembers([a, w], { key: 'status', dir: 'desc' }, () => [], u).map((c) => c.member.name)).toEqual(['release-watcher', 'DeveloperAda']);
    const r = card(3, 'DeveloperBo', { statusLine: 'zzz' });
    expect(orderMembers([r, w], { key: 'report', dir: 'asc' }, () => [], u).map((c) => c.member.name)).toEqual(['release-watcher', 'DeveloperBo']);
  });
});
