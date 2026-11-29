// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import TeamView from '../../src/renderer/src/components/TeamView.vue';
import { noteChangeEvents } from '../../src/renderer/src/usePoll';
import type { AgentCard, TeamSummary } from '../../src/shared/api';
import { fakeCore, type FakeCore } from './change-events-fake';

// A team's page: its cards, questions and approvals every second, and its activity feed every 1.5 s, from a core that
// sends no change events; from one that does, when the bus moves and slowly beside that. While a member runs, the
// feed keeps its interval: a step is not told of by any event.
const team = { id: 1, name: 'payments', repoPath: null, members: 2, running: 0, queued: 0 } as TeamSummary;
const card = (id: number, name: string, state = 'idle', statusLine = 'hello'): AgentCard => ({
  member: { id, teamId: 1, team: 'payments', name, role: 'member', cli: 'claude', instructions: '', model: '', credential: 'default' },
  state, queuePosition: null, queueLength: 0, queuedInstructions: 0, statusLine, runId: null,
  runStartedAt: null, lastRunState: null, lastRunReason: null, net: 'model + bus', wallTimeout: '2 h', loosened: [], policyProblems: [],
}) as AgentCard;

let mounted: VueWrapper | null = null;
let cards: AgentCard[] = [];

function core(changeEvents: boolean): FakeCore {
  const c = fakeCore(changeEvents, {
    'teams.agents': () => cards,
    'monitor.messages': () => ({ end: 0, messages: [] }),
    'monitor.steps': () => ({ end: 0, pending: false, steps: [] }),
  });
  // The main window has read app.overview through this API: what it said about the core is known.
  if (changeEvents) noteChangeEvents(c.api, { changeEvents: true });
  return c;
}

async function open(c: FakeCore) {
  mounted = mount(TeamView, { props: { team, api: c.api }, attachTo: document.body });
  await flushPromises();
  await vi.advanceTimersByTimeAsync(0);
  c.reset();
}

beforeEach(() => {
  localStorage.clear();
  cards = [card(7, 'DeveloperMarlo'), card(8, 'TesterWren')];
  vi.useFakeTimers();
});
afterEach(() => {
  mounted?.unmount();
  mounted = null;
  vi.useRealTimers();
});

describe('a team page', () => {
  it('reads its cards every second and its feed every 1.5 s from a core that sends no change events', async () => {
    const c = core(false);
    await open(c);
    await vi.advanceTimersByTimeAsync(6000);
    expect(c.count('teams.agents')).toBe(6);
    expect(c.count('bus.decisions')).toBe(6);
    expect(c.count('integrations.asks')).toBe(6);
    expect(c.count('monitor.messages')).toBe(4);
    expect(c.count('monitor.steps')).toBe(4);
  });

  it('reads nothing between the slow polls from a core that sends them, while nothing changes', async () => {
    const c = core(true);
    await open(c);
    await vi.advanceTimersByTimeAsync(14_000);
    // (The page's folder requests have their own event and their own 5 s poll.)
    expect(c.calls.filter((m) => m !== 'folder.asks')).toEqual([]);
    await vi.advanceTimersByTimeAsync(1000);
    expect(c.count('teams.agents')).toBe(1);
    expect(c.count('bus.decisions')).toBe(1);
    expect(c.count('integrations.asks')).toBe(1);
    expect(c.count('monitor.messages')).toBe(1);
    expect(c.count('monitor.steps')).toBe(1);
  });

  it('reads its cards and its feed at once when the bus moves, and shows the change', async () => {
    const c = core(true);
    await open(c);
    await vi.advanceTimersByTimeAsync(3000);
    cards = [card(7, 'DeveloperMarlo', 'idle', 'parser half done'), card(8, 'TesterWren')];
    expect(mounted!.text()).not.toContain('parser half done');

    c.send('teams.changed');
    await flushPromises();
    expect(c.count('teams.agents')).toBe(1);
    expect(c.count('monitor.messages')).toBe(1);
    expect(mounted!.text()).toContain('parser half done');
  });

  it('reads its approvals when a tool call starts to wait, and not its feed', async () => {
    const c = core(true);
    await open(c);
    await vi.advanceTimersByTimeAsync(3000);
    c.send('overview.changed');
    await flushPromises();
    expect(c.count('integrations.asks')).toBe(1);
    expect(c.count('monitor.messages')).toBe(0);
  });

  it('ignores the events of other things', async () => {
    const c = core(true);
    await open(c);
    await vi.advanceTimersByTimeAsync(3000);
    for (const other of ['terminal.state', 'scripts.runChanged', 'board.changed', 'lease.changed']) c.send(other, {});
    await vi.advanceTimersByTimeAsync(5000);
    expect(c.count('teams.agents')).toBe(0);
  });

  it('keeps the feed at its interval while a member runs, and lets it rest when the run is over', async () => {
    cards = [card(7, 'DeveloperMarlo', 'running'), card(8, 'TesterWren')];
    const c = core(true);
    await open(c);
    await vi.advanceTimersByTimeAsync(6000);
    expect(c.count('monitor.steps')).toBe(4); // every 1.5 s, as from a core without events
    expect(c.count('teams.agents')).toBe(0); // the cards wait for an event

    cards = [card(7, 'DeveloperMarlo'), card(8, 'TesterWren')];
    c.send('teams.changed'); // the run ended
    await flushPromises();
    await vi.advanceTimersByTimeAsync(1500); // the feed's own next turn reads what the run wrote last
    c.reset();
    await vi.advanceTimersByTimeAsync(10_000);
    expect(c.count('monitor.steps')).toBe(0);
  });
});
