// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import App from '../../src/renderer/src/App.vue';
import TeamDeliverables from '../../src/renderer/src/components/TeamDeliverables.vue';
import DeliverablesView from '../../src/renderer/src/deliverables/DeliverablesView.vue';
import { noteChangeEvents } from '../../src/renderer/src/usePoll';
import type { TeamSummary } from '../../src/shared/coreTypes';
import { fakeCore, type FakeCore } from './change-events-fake';

// The deliverables: the sidebar's badge (5 s), the Deliverables page's list (3 s) and a team tile's deliverables (5 s)
// from a core that sends no change events; from one that does, when the bus moves and slowly beside that.
const counts = { all: 0, open: 0, needsYou: 0, done: 0, closed: 0 };
let open = 2;
let listed: unknown[] = [];
const summary = (id: string, title: string) =>
  ({ id, title, owner: 'Manager', state: 'open', undeclared: false, busy: [], ending: null, startedAt: '', lastAt: '2026-11-11T12:00:00Z', messages: 2 });

function core(changeEvents: boolean): FakeCore {
  const c = fakeCore(changeEvents, {
    'deliverables.list': () => ({ deliverables: [], counts: { ...counts, open }, truncated: false, backlog: true, now: '2026-11-20T09:00:00Z' }),
    'goals.list': () => ({ goals: [] }),
    'bus.deliverables': () => listed,
  });
  // The main window has read app.overview through this API: what it said about the core is known.
  if (changeEvents) noteChangeEvents(c.api, { changeEvents: true });
  return c;
}

let mounted: VueWrapper | null = null;
async function show(w: VueWrapper, c: FakeCore) {
  mounted = w;
  await flushPromises();
  await vi.advanceTimersByTimeAsync(0);
  c.reset();
}

beforeEach(() => {
  localStorage.clear(); sessionStorage.clear(); document.body.innerHTML = '';
  open = 2; listed = [summary('ENG-D3', 'Wire the overview')];
  vi.useFakeTimers();
});
afterEach(() => {
  mounted?.unmount();
  mounted = null;
  vi.useRealTimers();
});

describe('the sidebar badge of open deliverables', () => {
  it('is read every 5 s from a core that sends no change events', async () => {
    const c = core(false);
    await show(mount(App, { props: { api: c.api } }), c);
    await vi.advanceTimersByTimeAsync(30_000);
    expect(c.count('deliverables.list')).toBe(6);
  });

  it('is read every 30 s from a core that sends them, and at once when the bus moves', async () => {
    const c = core(true);
    await show(mount(App, { props: { api: c.api } }), c);
    await vi.advanceTimersByTimeAsync(29_000);
    expect(c.count('deliverables.list')).toBe(0);
    await vi.advanceTimersByTimeAsync(1000);
    expect(c.count('deliverables.list')).toBe(1);

    await vi.advanceTimersByTimeAsync(6000);
    open = 3;
    c.send('teams.changed');
    await flushPromises();
    expect(c.count('deliverables.list')).toBe(2);
    expect(mounted!.get('[data-test=nav-deliverables]').text()).toContain('3');

    c.send('overview.changed'); // not about the deliverables
    c.send('scripts.runChanged', {});
    await vi.advanceTimersByTimeAsync(10_000);
    expect(c.count('deliverables.list')).toBe(2);
  });
});

describe('the Deliverables page', () => {
  const page = (c: FakeCore) => mount(DeliverablesView, { props: { teams: [{ id: 'tm1', name: 'payments' }] as TeamSummary[], api: c.api }, attachTo: document.body });

  it('reads its list and the goals every 3 s from a core that sends no change events', async () => {
    const c = core(false);
    await show(page(c), c);
    await vi.advanceTimersByTimeAsync(12_000);
    expect(c.count('deliverables.list')).toBe(4);
    expect(c.count('goals.list')).toBe(4);
  });

  it('reads every 15 s from a core that sends them, and at once when the bus moves or a call changes something', async () => {
    const c = core(true);
    await show(page(c), c);
    await vi.advanceTimersByTimeAsync(14_000);
    expect(c.count('deliverables.list')).toBe(0);
    await vi.advanceTimersByTimeAsync(1000);
    expect(c.count('deliverables.list')).toBe(1);

    await vi.advanceTimersByTimeAsync(4000);
    c.send('teams.changed');
    await flushPromises();
    expect(c.count('deliverables.list')).toBe(2);
    await vi.advanceTimersByTimeAsync(4000);
    c.send('overview.changed'); // a goal saved in another window
    await flushPromises();
    expect(c.count('goals.list')).toBe(3);

    c.send('terminal.state', {});
    await vi.advanceTimersByTimeAsync(5000);
    expect(c.count('deliverables.list')).toBe(3);
  });
});

describe("a team tile's deliverables", () => {
  const tile = (c: FakeCore) => mount(TeamDeliverables, { props: { teamId: 'tm1', api: c.api }, attachTo: document.body });

  it('are read every 5 s from a core that sends no change events', async () => {
    const c = core(false);
    await show(tile(c), c);
    await vi.advanceTimersByTimeAsync(20_000);
    expect(c.count('bus.deliverables')).toBe(4);
  });

  it('are read every 15 s from a core that sends them, and at once when the bus moves, and show the change', async () => {
    const c = core(true);
    await show(tile(c), c);
    await vi.advanceTimersByTimeAsync(15_000);
    expect(c.count('bus.deliverables')).toBe(1);

    await vi.advanceTimersByTimeAsync(6000);
    listed = [summary('ENG-D3', 'Wire the overview'), summary('ENG-D4', 'Fix the parser')];
    c.send('teams.changed');
    await flushPromises();
    expect(c.count('bus.deliverables')).toBe(2);
    expect(mounted!.html()).toContain('Fix the parser');
  });
});
