// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import App from '../../src/renderer/src/App.vue';
import { fakeCore } from './change-events-fake';

// The main window's read of app.overview: every second from a core that sends no change events, and on the core's
// events (with a slow poll beside them) from one that says it sends them.
let mounted: VueWrapper | null = null;

beforeEach(() => {
  localStorage.clear();
  sessionStorage.clear();
  vi.useFakeTimers();
});
afterEach(() => {
  mounted?.unmount();
  mounted = null;
  vi.useRealTimers();
});

async function open(core: ReturnType<typeof fakeCore>) {
  mounted = mount(App, { props: { api: core.api } });
  await flushPromises();
  await vi.advanceTimersByTimeAsync(0);
  core.reset();
}

describe('app.overview in the main window', () => {
  it('is read every second from a core that sends no change events', async () => {
    const core = fakeCore(false);
    await open(core);
    await vi.advanceTimersByTimeAsync(10_000);
    expect(core.count('app.overview')).toBe(10);
    // An event from such a core changes nothing: the timer reads.
    core.send('teams.changed');
    await vi.advanceTimersByTimeAsync(500);
    expect(core.count('app.overview')).toBe(10);
  });

  it('is read every 15 s, not every second, once the core says it sends change events', async () => {
    const core = fakeCore(true);
    await open(core);
    await vi.advanceTimersByTimeAsync(14_000);
    expect(core.count('app.overview')).toBe(0);
    await vi.advanceTimersByTimeAsync(1000);
    expect(core.count('app.overview')).toBe(1);
    await vi.advanceTimersByTimeAsync(45_000);
    expect(core.count('app.overview')).toBe(4);
  });

  it('is read at once when the bus moves, something else it counts changes, or yawble-companion asks', async () => {
    const core = fakeCore(true);
    await open(core);
    await vi.advanceTimersByTimeAsync(3000);
    expect(core.count('app.overview')).toBe(0);

    core.send('teams.changed');
    await flushPromises();
    expect(core.count('app.overview')).toBe(1);

    await vi.advanceTimersByTimeAsync(2000);
    core.send('overview.changed');
    await flushPromises();
    expect(core.count('app.overview')).toBe(2);

    await vi.advanceTimersByTimeAsync(2000);
    core.send('companion.changed');
    await flushPromises();
    expect(core.count('app.overview')).toBe(3);
  });

  it('is not read on an event that is not about it', async () => {
    const core = fakeCore(true);
    await open(core);
    await vi.advanceTimersByTimeAsync(3000);
    for (const other of ['terminal.state', 'scripts.filesChanged', 'board.changed', 'link.state', 'logs.tailEntry']) core.send(other, {});
    await vi.advanceTimersByTimeAsync(5000);
    expect(core.count('app.overview')).toBe(0);
  });

  it('shows what changed after an event', async () => {
    let needsYou = 0;
    const core = fakeCore(true, {
      'app.overview': () => ({
        changeEvents: true, slots: { running: 0, limit: 8, queued: 0 }, needsYou,
        teams: [{ id: 'tm1', name: needsYou > 0 ? 'payments-renamed' : 'payments', repoPath: null, members: 2, running: 0, queued: 0 }],
      }),
    });
    await open(core);
    expect(mounted!.text()).toContain('payments');
    needsYou = 1;
    await vi.advanceTimersByTimeAsync(5000);
    expect(mounted!.text()).not.toContain('payments-renamed'); // no event, and the slow poll's turn has not come
    core.send('teams.changed');
    await flushPromises();
    expect(mounted!.text()).toContain('payments-renamed');
  });
});
