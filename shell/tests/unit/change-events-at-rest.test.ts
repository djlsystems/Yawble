// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { fakeCore, type FakeCore } from './change-events-fake';

// How many calls the main window makes in a minute in which nothing changes: on the Concierge place, on a team's
// page and on the Monitor, from a core that sends no change events and from one that does. Counted from the fake
// core's call log over 60 s of fake time, after the page has settled. The wall is a fake scene.
vi.mock('../../src/renderer/src/monitor/scene', async (orig) => {
  const real = await orig<typeof import('../../src/renderer/src/monitor/scene')>();
  class FakeScene {
    model: unknown; onHover?: unknown; onPick?: unknown; onOpenDeliverable?: unknown; effects: unknown[] = [];
    setPinned() {} setLayout() {} setTeams() {} setUsageHolds() {} setPicked() {} destroy() {} fit() {} clearFiles() {}
  }
  return { ...real, MonitorScene: FakeScene };
});
const { default: App } = await import('../../src/renderer/src/App.vue');
// The places are fetched when first opened (lazy.ts): read here, they are there at once when the window opens on one.
await import('../../src/renderer/src/components/TeamView.vue');
await import('../../src/renderer/src/monitor/MonitorView.vue');
// So are the window's own watchers. Each reads once on mount (link.orgActions, teams.keyClashes.recheck): a file that
// arrived late, in real time while the clock is fake, put that read inside the counted minute.
await Promise.all([
  import('../../src/renderer/src/components/DeviceApprovalDialog.vue'),
  import('../../src/renderer/src/components/YuriRequestDialog.vue'),
  import('../../src/renderer/src/components/OrgActionPrompt.vue'),
  import('../../src/renderer/src/components/TeamKeyClashDialog.vue'),
  import('../../src/renderer/src/components/TeamKeyNotice.vue'),
]);

const card = (id: number, name: string) => ({
  member: { id, teamId: 'tm1', team: 'payments', name, role: 'member', cli: 'claude', instructions: '', model: '', credential: 'default' },
  state: 'idle', queuePosition: null, queueLength: 0, queuedInstructions: 0, statusLine: 'hello', runId: null,
  runStartedAt: null, lastRunState: null, lastRunReason: null, net: 'model + bus', wallTimeout: '2 h', loosened: [], policyProblems: [],
});
const cards = [card(7, 'DeveloperMarlo'), card(8, 'TesterWren')];

function core(changeEvents: boolean): FakeCore {
  return fakeCore(changeEvents, {
    'teams.agents': () => cards,
    'monitor.snapshot': () => [{ id: 'tm1', name: 'payments', members: cards }],
    'monitor.messages': () => ({ end: 0, messages: [] }),
    'monitor.steps': () => ({ end: 0, pending: false, steps: [] }),
    'deliverables.list': () => ({ deliverables: [], counts: { all: 0, open: 0, needsYou: 0, done: 0, closed: 0 }, truncated: false, backlog: true, now: '2026-11-20T09:00:00Z' }),
    'concierge.list': () => [],
  });
}

let mounted: VueWrapper | null = null;
beforeEach(() => {
  localStorage.clear(); sessionStorage.clear(); document.body.innerHTML = '';
  HTMLCanvasElement.prototype.getContext = (() => ({})) as any;
  vi.useFakeTimers();
});
afterEach(() => {
  mounted?.unmount();
  mounted = null;
  vi.useRealTimers();
});

type Place = 'concierge' | 'team' | 'monitor';

/** The calls of one minute at rest on a place, by method. */
async function minuteAtRest(place: Place, changeEvents: boolean): Promise<Map<string, number>> {
  const c = core(changeEvents);
  // A reload keeps the place (start-place.test.ts): the window opens where the test says.
  sessionStorage.setItem('yawble.place', JSON.stringify({ view: place === 'team' ? 'teams' : place, conversationId: null, teamId: place === 'team' ? 'tm1' : null }));
  mounted = mount(App, { props: { api: c.api }, attachTo: document.body });
  // Settle: the first reads, and a slow poll's turn, so the minute starts in the page's steady state.
  for (let i = 0; i < 8; i++) { await flushPromises(); await vi.advanceTimersByTimeAsync(0); }
  await vi.advanceTimersByTimeAsync(30_000);
  c.reset();
  await vi.advanceTimersByTimeAsync(60_000);
  const by = new Map<string, number>();
  for (const m of c.calls) by.set(m, (by.get(m) ?? 0) + 1);
  mounted.unmount();
  mounted = null;
  return by;
}
const total = (by: Map<string, number>) => [...by.values()].reduce((a, b) => a + b, 0);
const line = (by: Map<string, number>) => [...by.entries()].sort((a, b) => b[1] - a[1]).map(([m, n]) => `${m} ${n}`).join(', ');

describe('calls in a minute at rest', () => {
  for (const place of ['concierge', 'team', 'monitor'] as Place[]) {
    it(`on the ${place} place: far fewer from a core that sends change events`, async () => {
      const before = await minuteAtRest(place, false);
      const after = await minuteAtRest(place, true);
      console.log(`[at rest, ${place}] without events: ${total(before)} calls/min (${line(before)})`);
      console.log(`[at rest, ${place}] with events: ${total(after)} calls/min (${line(after)})`);
      // The converted reads, at their slow rate.
      expect(before.get('app.overview')).toBeGreaterThanOrEqual(place === 'monitor' ? 100 : 60);
      expect(after.get('app.overview') ?? 0).toBeLessThanOrEqual(place === 'monitor' ? 8 : 4);
      if (place === 'team') {
        expect(before.get('teams.agents')).toBe(60);
        expect(after.get('teams.agents')).toBe(4);
        expect(before.get('monitor.steps')).toBe(40);
        expect(after.get('monitor.steps')).toBe(4);
        // Old questions change rarely: once a minute without events, not at all at rest with them.
        expect(before.get('bus.oldDecisions')).toBe(1);
        expect(after.get('bus.oldDecisions') ?? 0).toBe(0);
        // So does the Ready on this computer checklist, read with them.
        expect(before.get('teams.readyChecklist')).toBe(1);
        expect(after.get('teams.readyChecklist') ?? 0).toBe(0);
      }
      if (place === 'monitor') {
        expect(before.get('monitor.snapshot')).toBe(50);
        expect(after.get('monitor.snapshot')).toBe(4);
      }
      // What waits for the person: each list every 15 s, not every 5 s (the companion's: 3 s). The banners read each
      // list once; a team's page reads the folder asks for each of its two members too, the Monitor every list again.
      const lists = { concierge: [4, 4, 4], team: [4, 4, 12], monitor: [8, 8, 8] }[place];
      expect(['network.asks', 'tools.asks', 'folder.asks'].map((m) => before.get(m))).toEqual(lists.map((n) => n * 3));
      expect(['network.asks', 'tools.asks', 'folder.asks'].map((m) => after.get(m))).toEqual(lists);
      expect(before.get('companion.list')).toBe(20);
      expect(after.get('companion.list')).toBe(4);
      // The usage-limit holds: with the overview poll without events, one read every 15 s with them.
      expect(before.get('bus.usageHolds')).toBeGreaterThanOrEqual(60);
      expect(after.get('bus.usageHolds')).toBe(4);
      // The whole minute.
      expect(total(after)).toBe({ concierge: 28, team: 57, monitor: 64 }[place]);
      expect(total(after)).toBeLessThan(total(before) / 5);
    });
  }
});
