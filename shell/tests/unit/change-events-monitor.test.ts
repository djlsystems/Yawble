// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { fakeCore, type FakeCore } from './change-events-fake';

// The Monitor's wall read (app.overview, monitor.snapshot, the message, step and code feeds): every 1.2 s from a core
// that sends no change events; from one that does, when the bus moves and slowly beside that, and at its own interval
// while an agent runs (its steps and commits are told of by no event). The wall is a fake scene.
vi.mock('../../src/renderer/src/monitor/scene', async (orig) => {
  const real = await orig<typeof import('../../src/renderer/src/monitor/scene')>();
  class FakeScene {
    model: unknown; onHover?: unknown; onPick?: unknown; onOpenDeliverable?: unknown; effects: unknown[] = [];
    setPinned() {} setLayout() {} setTeams() {} setPicked() {} destroy() {} fit() {} clearFiles() {}
  }
  return { ...real, MonitorScene: FakeScene };
});
const { default: MonitorView } = await import('../../src/renderer/src/monitor/MonitorView.vue');

const Wall = ['app.overview', 'monitor.snapshot', 'monitor.messages', 'monitor.steps', 'monitor.codeEvents'];
let mounted: VueWrapper | null = null;
let running = 0;
let status = 'hello';

function core(changeEvents: boolean): FakeCore {
  return fakeCore(changeEvents, {
    'app.overview': () => ({
      ...(changeEvents ? { changeEvents: true } : {}),
      slots: { running, limit: 8, queued: 0 },
      teams: [{ id: 1, name: 'payments', repoPath: null, members: 1, running, queued: 0 }],
    }),
    'monitor.snapshot': () => [{
      id: 1, name: 'payments', members: [{
        member: { id: 7, teamId: 1, team: 'payments', name: 'DeveloperMarlo', role: 'member', cli: 'claude' },
        state: running > 0 ? 'running' : 'idle', queuePosition: null, queueLength: 0, queuedInstructions: 0, statusLine: status, runId: null,
      }],
    }],
    'monitor.messages': () => ({ end: 0, messages: [] }),
    'monitor.steps': () => ({ end: 0, pending: false, steps: [] }),
  });
}

async function open(c: FakeCore) {
  mounted = mount(MonitorView, { props: { api: c.api }, attachTo: document.body });
  for (let i = 0; i < 8; i++) { await flushPromises(); await vi.advanceTimersByTimeAsync(0); }
  c.reset();
}
const wallReads = (c: FakeCore) => Wall.map((m) => c.count(m));

beforeEach(() => {
  localStorage.clear(); document.body.innerHTML = '';
  running = 0; status = 'hello';
  HTMLCanvasElement.prototype.getContext = (() => ({})) as any;
  vi.useFakeTimers();
});
afterEach(() => {
  mounted?.unmount();
  mounted = null;
  vi.useRealTimers();
});

describe('the Monitor wall', () => {
  it('reads every 1.2 s from a core that sends no change events', async () => {
    const c = core(false);
    await open(c);
    await vi.advanceTimersByTimeAsync(12_000);
    expect(wallReads(c)).toEqual([10, 10, 10, 10, 10]);
  });

  it('reads every 15 s, not every 1.2 s, from a core that sends them, while nothing runs', async () => {
    const c = core(true);
    await open(c);
    await vi.advanceTimersByTimeAsync(14_000);
    expect(wallReads(c)).toEqual([0, 0, 0, 0, 0]);
    await vi.advanceTimersByTimeAsync(2000);
    expect(wallReads(c)).toEqual([1, 1, 1, 1, 1]);
  });

  it('reads at once when the bus moves or something app.overview counts changes, and shows the change', async () => {
    const c = core(true);
    await open(c);
    await vi.advanceTimersByTimeAsync(3000);
    status = 'parser half done';
    c.send('teams.changed');
    await flushPromises();
    await vi.advanceTimersByTimeAsync(0);
    expect(wallReads(c)).toEqual([1, 1, 1, 1, 1]);

    await vi.advanceTimersByTimeAsync(3000);
    c.send('overview.changed');
    await flushPromises();
    await vi.advanceTimersByTimeAsync(0);
    expect(c.count('app.overview')).toBe(2);
  });

  it('ignores the events of other things', async () => {
    const c = core(true);
    await open(c);
    await vi.advanceTimersByTimeAsync(3000);
    for (const other of ['terminal.state', 'scripts.runChanged', 'board.changed', 'concierge.update']) c.send(other, {});
    await vi.advanceTimersByTimeAsync(6000);
    expect(wallReads(c)).toEqual([0, 0, 0, 0, 0]);
  });

  it('keeps its 1.2 s interval while an agent runs, and rests again when the run is over', async () => {
    running = 1;
    const c = core(true);
    await open(c);
    await vi.advanceTimersByTimeAsync(12_000);
    expect(wallReads(c)).toEqual([10, 10, 10, 10, 10]);

    running = 0;
    await vi.advanceTimersByTimeAsync(1200); // the read that sees the run is over
    c.reset();
    await vi.advanceTimersByTimeAsync(12_000);
    expect(wallReads(c)).toEqual([0, 0, 0, 0, 0]);
  });
});
