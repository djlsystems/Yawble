// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import { defineComponent, h } from 'vue';
import MemberPane from '../../src/renderer/src/components/MemberPane.vue';
import TeamMembers from '../../src/renderer/src/components/TeamMembers.vue';
import { isPolicyRefusedStart, memberStateLabel, memberStateOf } from '../../src/renderer/src/faces/faces';
import type { AgentCard } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

/**
 * A policy-refused start says "cannot start: <reason>" and links the reason to that member's Guardrails.
 * The mark is the boolean: the same class and reason without it stay "Last run failed". A rate-limited
 * wait is unchanged.
 */

const Reason = 'the effective policy is refused: network is closed';
const member = { id: 7, teamId: 'tm1', team: 'payments', name: 'DeveloperMarlo', role: 'member', cli: 'claude', instructions: '', model: '', credential: 'default' } as const;
const card = (over: Partial<AgentCard> = {}): AgentCard => ({
  member: { ...member }, state: 'idle', queuePosition: null, queueLength: 0, queuedInstructions: 0, statusLine: null, runId: null,
  runStartedAt: null, lastRunState: 'failed', lastRunReason: Reason, lastRunFailureClass: 'start_failed', attention: 'failed',
  net: 'model + bus', wallTimeout: '2 h', loosened: [], policyProblems: [], ...over,
});

function fakeApi(agents: AgentCard[] = []): YawbleApi {
  return {
    getInfo: async () => { throw new Error('no'); }, getAvailableBackends: async () => [],
    call: async (method: string) => (method === 'teams.agents' ? agents : {}),
    onEvent: () => () => {},
    openTerminal: async () => {}, pickFolder: async () => null,
  } as unknown as YawbleApi;
}
const FakeScreen = defineComponent({ props: { channel: String }, setup: () => () => h('div') });
const mounted: { unmount(): void }[] = [];
afterEach(() => { while (mounted.length) { try { mounted.pop()!.unmount(); } catch { /* already */ } } });
const pane = (c: AgentCard) => {
  const w = mount(MemberPane, { props: { card: c, api: fakeApi() } as any, global: { stubs: { TerminalScreen: FakeScreen } } });
  mounted.push(w);
  return w;
};

describe('the words for a policy-refused start', () => {
  const marked = { state: 'idle' as const, attention: 'failed' as const, lastRunFailureClass: 'start_failed' as const, lastRunReason: Reason, policyRefusedStart: true };

  it('needs the mark, the class and the phrase together', () => {
    expect(isPolicyRefusedStart(marked)).toBe(true);
    expect(memberStateOf(marked)).toBe('failed');
    expect(memberStateLabel(marked)).toBe(`cannot start: ${Reason}`);
    expect(memberStateLabel({ ...marked, policyRefusedStart: false })).toBe('Last run failed');
    expect(memberStateLabel({ ...marked, policyRefusedStart: undefined })).toBe('Last run failed');
    expect(memberStateLabel({ ...marked, lastRunFailureClass: 'failed' })).toBe('Last run failed');
    expect(memberStateLabel({ ...marked, lastRunReason: 'not signed in' })).toBe('Last run failed');
    expect(memberStateLabel({ ...marked, lastRunReason: 'The effective policy is refused: closed' })).toBe('Last run failed');
  });

  it('a rate-limited wait stays Rate limited, on the stopped ring', () => {
    const rate = { state: 'idle' as const, attention: 'failed' as const, lastRunFailureClass: 'rate' as const, lastRunReason: 'rate limited; next run no sooner than 2026-12-14 01:02:03 UTC', policyRefusedStart: true };
    expect(memberStateOf(rate)).toBe('stopped');
    expect(memberStateLabel(rate)).toBe('Rate limited');
  });
});

describe('MemberPane: cannot start, and the reason opens Guardrails', () => {
  it('says cannot start and not Last run failed, and the reason opens the Guardrails tab', async () => {
    const w = pane(card({ policyRefusedStart: true }));
    expect(w.get('[data-test=agent-face-state]').text()).toBe(`cannot start: ${Reason}`);
    expect(w.get('[data-test=agent-face-state]').text()).not.toContain('Last run failed');
    const line = w.get('[data-test=agent-state]');
    expect(line.text()).toContain(`cannot start: ${Reason}`);
    expect(line.text().toLowerCase()).not.toContain('last run failed');
    expect(w.get('[data-test=agent-DeveloperMarlo]').classes()).toContain('is-failed');
    const link = w.get('[data-test=cannot-start-reason]');
    expect(link.text()).toBe(`cannot start: ${Reason}`);
    expect(link.attributes('title')).toContain('Guardrails');
    await link.trigger('click');
    await flushPromises();
    expect(w.get('[data-test=tab-guardrails]').classes()).toContain('on');
    expect(w.get('[data-test=tab-general]').classes()).not.toContain('on');
  });

  it('without the mark the same run stays Last run failed, and the link is gone', () => {
    const w = pane(card({ policyRefusedStart: false }));
    expect(w.get('[data-test=agent-face-state]').text()).toBe('Last run failed');
    expect(w.get('[data-test=agent-state]').text()).toContain(`last run failed: ${Reason}`);
    expect(w.find('[data-test=cannot-start-reason]').exists()).toBe(false);
    const absent = pane(card());
    expect(absent.get('[data-test=agent-face-state]').text()).toBe('Last run failed');
  });

  it('a start that failed for another reason stays Last run failed', () => {
    const w = pane(card({ policyRefusedStart: true, lastRunReason: 'not signed in' }));
    expect(w.get('[data-test=agent-face-state]').text()).toBe('Last run failed');
    expect(w.get('[data-test=agent-state]').text()).toContain('last run failed: not signed in');
    expect(w.find('[data-test=cannot-start-reason]').exists()).toBe(false);
  });
});

describe('the teams list says cannot start', () => {
  it('the marked member says cannot start, and one whose mark is clear stays Last run failed', async () => {
    const w = mount(TeamMembers, {
      props: {
        teamId: 'tm1',
        api: fakeApi([
          card({ policyRefusedStart: true }),
          card({ policyRefusedStart: false, member: { ...member, id: 8, name: 'TesterKofi' } }),
        ]),
        fallback: '',
      },
    });
    mounted.push(w);
    await flushPromises();
    const faces = w.findAll('[data-test=team-member]');
    expect(faces.map((f) => f.attributes('data-state'))).toEqual(['failed', 'failed']);
    expect(faces[0]!.attributes('title')).toContain(`cannot start: ${Reason}`);
    expect(faces[0]!.attributes('title')).not.toContain('Last run failed');
    expect(faces[1]!.attributes('title')).toContain('Last run failed');
  });
});
