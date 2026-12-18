// @vitest-environment happy-dom
// Delete… for the members selected in the Team page's Details view: the toolbar action, the dialog, the exclusions, the
// per-row results and what stays selected. Fakes only.
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import TeamView from '../../src/renderer/src/components/TeamView.vue';
import { reloadMembersSort } from '../../src/renderer/src/membersSort';
import { reloadMembersViewMode } from '../../src/renderer/src/membersViewMode';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import type { AgentCard, TeamSummary } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

const team = { id: 'tm1', name: 'payments', repoPath: null, members: 4, running: 0, queued: 0 } as TeamSummary;

function card(id: number, name: string, p: { role?: 'manager' | 'member'; hireRole?: string; state?: AgentCard['state'] } = {}): AgentCard {
  return {
    member: { id, teamId: 'tm1', team: 'payments', name, role: p.role ?? 'member', cli: 'claude', instructions: '', model: '', credential: 'default', hireRole: p.hireRole },
    state: p.state ?? 'idle', queuePosition: null, queueLength: 0, queuedInstructions: 0, statusLine: null,
    runId: null, runStartedAt: null, lastRunState: null, lastRunReason: null,
  } as AgentCard;
}
const all = () => [
  card(3, 'Manager', { role: 'manager' }),
  card(1, 'DeveloperZoe', { hireRole: 'Developer' }),
  card(2, 'DeveloperAda', { hireRole: 'Developer', state: 'running' }),
  card(4, 'TesterBea', { hireRole: 'Tester' }),
];
const gitStatus = {
  members: [
    { branch: 'members/payments/DeveloperZoe', sha: 'a', aheadOfBase: 3, inTeamBranch: false },
    { branch: 'members/payments/TesterBea', sha: 'b', aheadOfBase: 2, inTeamBranch: true },
  ],
};

let wrappers: VueWrapper[] = [];
beforeEach(() => { try { localStorage.clear(); } catch { /* none */ } reloadMembersViewMode(); reloadMembersSort(); applyRemoteAccess('full'); });
afterEach(() => { for (const w of wrappers) w.unmount(); wrappers = []; document.body.innerHTML = ''; applyRemoteAccess('full'); });

async function page(cards: AgentCard[], refuse: Record<number, string> = {}) {
  const removed: number[] = [];
  const calls: string[] = [];
  const api = {
    getInfo: async () => ({ hostChecks: [] }), getAvailableBackends: async () => [],
    call: async (method: string, params: { memberId?: number }) => {
      calls.push(method);
      if (method === 'teams.agents') return cards.map((c) => ({ ...c, member: { ...c.member } }));
      if (method === 'git.status') return gitStatus;
      if (method === 'members.remove') {
        const id = params.memberId as number;
        if (refuse[id]) throw new Error(refuse[id]);
        removed.push(id);
        const at = cards.findIndex((c) => c.member.id === id);
        if (at >= 0) cards.splice(at, 1);
        return { removed: id };
      }
      if (method === 'monitor.messages') return { end: 0, messages: [] };
      if (method === 'monitor.steps') return { end: 0, pending: false, steps: [] };
      return [];
    },
    onEvent: () => () => {}, openTerminal: async () => {}, pickFolder: async () => null,
  } as unknown as YawbleApi;
  const w = mount(TeamView, { props: { team, api, pollMs: 60_000 }, attachTo: document.body });
  wrappers.push(w);
  await flushPromises();
  return { w, removed, calls };
}
async function openDelete(w: VueWrapper) {
  await w.get('[data-test=member-view-details]').trigger('click');
  await w.get('[data-test=members-pick-all]').trigger('change');
  await w.get('[data-test=members-delete]').trigger('click');
  await flushPromises();
}
const text = (w: VueWrapper, sel: string) => w.get(sel).text();

describe('Delete for selected members', () => {
  it('shows Delete… in the toolbar once rows are selected', async () => {
    const { w } = await page(all());
    await w.get('[data-test=member-view-details]').trigger('click');
    expect(w.find('[data-test=members-delete]').exists()).toBe(false);
    await w.get('[data-test=members-pick-all]').trigger('change');
    expect(w.get('[data-test=members-delete]').text()).toContain('Delete');
  });

  it('lists names and roles, warns about commits not on the team branch, and leaves out the Manager and a running member', async () => {
    const { w } = await page(all());
    await openDelete(w);
    const dialog = text(w, '[data-test=members-delete-dialog]');
    expect(dialog).toContain('DeveloperZoe');
    expect(dialog).toContain('Tester');
    expect(text(w, '[data-test=members-delete-warning]')).toBe('DeveloperZoe has 3 commits not on the team branch');
    expect(w.findAll('[data-test=members-delete-warning]')).toHaveLength(1);
    expect(text(w, '[data-test="members-delete-row-Manager"]')).toContain('The Manager cannot be deleted');
    expect(text(w, '[data-test="members-delete-row-DeveloperAda"]')).toContain('is running now');
    expect(text(w, '[data-test=members-delete-confirm]')).toBe('Delete 2 members');
  });

  it('reads "Delete 1 member" for one, and offers nothing to delete when only the Manager is selected', async () => {
    const one = await page([card(3, 'Manager', { role: 'manager' }), card(1, 'DeveloperZoe')]);
    await openDelete(one.w);
    expect(text(one.w, '[data-test=members-delete-confirm]')).toBe('Delete 1 member');
    one.w.unmount(); wrappers = []; document.body.innerHTML = '';
    const only = await page([card(3, 'Manager', { role: 'manager' })]);
    await openDelete(only.w);
    expect(only.w.get('[data-test=members-delete-confirm]').attributes('disabled')).toBeDefined();
    expect(text(only.w, '[data-test=members-delete-skip]')).toContain('The Manager cannot be deleted');
  });

  it('removes each member in turn, shows each result, and keeps only the failed ones selected', async () => {
    const { w, removed } = await page(all(), { 4: 'TesterBea is busy' });
    await openDelete(w);
    await w.get('[data-test=members-delete-confirm]').trigger('click');
    await flushPromises();
    expect(removed).toEqual([1]);
    expect(text(w, '[data-test="members-delete-row-DeveloperZoe"]')).toContain('Deleted');
    expect(text(w, '[data-test="members-delete-row-TesterBea"]')).toContain('TesterBea is busy');
    await w.get('[data-test=members-delete-cancel]').trigger('click');
    await flushPromises();
    const picked = w.findAll('[data-test=members-row]').filter((r) => (r.find('input[type=checkbox]').element as HTMLInputElement | null)?.checked).map((r) => r.attributes('data-member'));
    expect(picked).toEqual(['TesterBea']);
  });

  it('when every remove fails, shows each refusal, and keeps all the deletable members selected', async () => {
    const { w, removed, calls } = await page(all(), { 1: 'no zoe', 4: 'no bea' });
    await openDelete(w);
    await w.get('[data-test=members-delete-confirm]').trigger('click');
    await flushPromises();
    expect(removed).toEqual([]);
    expect(calls.filter((c) => c === 'members.remove')).toHaveLength(2);
    expect(text(w, '[data-test="members-delete-row-DeveloperZoe"]')).toContain('no zoe');
    expect(text(w, '[data-test="members-delete-row-TesterBea"]')).toContain('no bea');
    await w.get('[data-test=members-delete-cancel]').trigger('click');
    await flushPromises();
    const picked = w.findAll('[data-test=members-row]').filter((r) => (r.find('input[type=checkbox]').element as HTMLInputElement | null)?.checked).map((r) => r.attributes('data-member')).sort();
    expect(picked).toEqual(['DeveloperZoe', 'TesterBea']);
  });

  it('with nothing selected there is no toolbar and no Delete', async () => {
    const { w } = await page(all());
    await w.get('[data-test=member-view-details]').trigger('click');
    expect(w.find('[data-test=members-toolbar]').exists()).toBe(false);
    expect(w.find('[data-test=members-delete]').exists()).toBe(false);
  });

  it('does not show Delete… in a read-only view', async () => {
    applyRemoteAccess('read');
    const { w } = await page(all());
    await w.get('[data-test=member-view-details]').trigger('click');
    await w.get('[data-test=members-pick-all]').trigger('change');
    expect(w.find('[data-test=members-toolbar]').exists()).toBe(true);
    expect(w.find('[data-test=members-delete]').exists()).toBe(false);
  });
});
