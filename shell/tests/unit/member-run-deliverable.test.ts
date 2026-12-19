// @vitest-environment happy-dom
import { mount } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { defineComponent, h } from 'vue';
import MemberPane from '../../src/renderer/src/components/MemberPane.vue';
import { resetMemberViews } from '../../src/renderer/src/memberPaneView';
import { deliverablesRequest } from '../../src/renderer/src/deliverables/page';
import type { AgentCard } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// The member card's "#N" links next to "Running": one per deliverable the run works on (teams.agents runDeliverables),
// each opening that deliverable on the Deliverables page. Fakes only: a scripted core, a stand-in terminal screen.
const member = { id: 7, teamId: 'k7Qm2xRt', team: 'payments', name: 'DeveloperMarlo', role: 'member', cli: 'claude', instructions: '', model: '', credential: 'default' } as unknown as AgentCard['member'];
/** A teams.agents card in the core's shape; runDeliverables as the core sends it ([] when not running). */
const card = (over: Record<string, unknown> = {}): AgentCard => ({
  member: { ...member }, state: 'idle', queuePosition: null, queueLength: 0, queuedInstructions: 0, statusLine: null, runId: null,
  runStartedAt: null, lastRunState: null, lastRunReason: null, net: 'model + bus', wallTimeout: '2 h', loosened: [], policyProblems: [],
  runDeliverables: [], ...over,
} as unknown as AgentCard);
const api = {
  getInfo: async () => { throw new Error('no'); }, getAvailableBackends: async () => [],
  call: async () => ({}), onEvent: () => () => {},
} as unknown as YawbleApi;
const FakeScreen = defineComponent({ setup: () => () => h('div') });
const mounted: { unmount(): void }[] = [];
const pane = (c: AgentCard) => {
  const w = mount(MemberPane, { props: { card: c, api } as any, global: { stubs: { TerminalScreen: FakeScreen } } });
  mounted.push(w);
  return w;
};

beforeEach(() => { localStorage.clear(); resetMemberViews(); deliverablesRequest.value = null; });
afterEach(() => { while (mounted.length) { try { mounted.pop()!.unmount(); } catch { /* already */ } } });

describe('member card: the deliverables its run works on', () => {
  it('shows one "#N" link per deliverable while running, oldest first, joined with commas, each with its tooltip', () => {
    const w = pane(card({ state: 'running', runId: 90, runDeliverables: ['ENG-D12', 'ENG-D15'] }));
    const links = w.findAll('[data-test=agent-run-deliverable]');
    expect(links.map((l) => l.text())).toEqual(['ENG-D12', 'ENG-D15']);
    expect(links.map((l) => l.attributes('data-id'))).toEqual(['ENG-D12', 'ENG-D15']);
    expect(links.map((l) => l.attributes('title'))).toEqual(['Open deliverable ENG-D12 on the Deliverables page', 'Open deliverable ENG-D15 on the Deliverables page']);
    expect(w.get('[data-test=agent-run-deliverables]').text()).toBe('ENG-D12, ENG-D15');
  });

  it('an old integer id is not linked (only identifiers are), so no "#12" link shows', () => {
    const w = pane(card({ state: 'running', runId: 90, runDeliverables: [12, '12'] }));
    expect(w.find('[data-test=agent-run-deliverable]').exists()).toBe(false);
  });

  it('sits right after the state word and before the "more waiting" note', () => {
    const w = pane(card({ state: 'running', runId: 90, runDeliverables: ['ENG-D12'], queuedInstructions: 2 }));
    const order = [...w.get('[data-test=agent-pills]').element.children].map((e) => (e as HTMLElement).dataset.test);
    const at = (t: string) => order.indexOf(t);
    expect(at('agent-run-deliverables')).toBe(at('agent-face-state') + 1);
    expect(at('agent-more-waiting')).toBe(at('agent-run-deliverables') + 1);
  });

  it('a click opens that deliverable on the Deliverables page for the member\'s team, no dialog', async () => {
    const w = pane(card({ state: 'running', runId: 90, runDeliverables: ['ENG-D12', 'ENG-D15'] }));
    await w.findAll('[data-test=agent-run-deliverable]')[1].trigger('click');
    expect(deliverablesRequest.value).toMatchObject({ teamId: 'k7Qm2xRt', deliverable: 'ENG-D15' });
    expect(w.find('[role=dialog]').exists()).toBe(false);
  });

  it('shows no link when not running, when the list is empty, or when an older core omits the field', () => {
    expect(pane(card({ state: 'idle', runDeliverables: ['ENG-D12'] })).find('[data-test=agent-run-deliverable]').exists()).toBe(false);
    expect(pane(card({ state: 'queued', queuePosition: 1, queueLength: 2, runDeliverables: ['ENG-D12'] })).find('[data-test=agent-run-deliverables]').exists()).toBe(false);
    expect(pane(card({ state: 'running', runId: 90, runDeliverables: [] })).find('[data-test=agent-run-deliverables]').exists()).toBe(false);
    const older = card({ state: 'running', runId: 90 });
    delete older.runDeliverables;
    const w = pane(older);
    expect(w.find('[data-test=agent-run-deliverables]').exists()).toBe(false);
    expect(w.get('[data-test=agent-face-state]').text()).toBe('Running');
  });
});
