// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import App from '../../src/renderer/src/App.vue';
import { dismissedAlerts } from '../../src/renderer/src/teamAlerts';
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

describe('a finished export in the bell and on the Teams page', () => {
  /** A core with one finished export: its bell item, its op, and what each call does to them. */
  function exportCore(refuse = false) {
    const state = { bell: true, op: true, dismissals: [] as unknown[] };
    const core = fakeCore(true, {
      'app.overview': () => ({
        changeEvents: true, slots: { running: 0, limit: 8, queued: 0 }, needsYou: 0, notifications: state.bell ? 1 : 0,
        teams: [{ id: 'tm1', name: 'payments', repoPath: null, members: 2, running: 0, queued: 0 }],
        alerts: state.bell ? [{ kind: 'package', title: 'Exported to D:/p.zip', team: 'payments', teamId: 'tm1', at: null, id: 'op1', fingerprint: 'f1', info: true, outcome: 'done' }] : [],
      }),
      'teams.backgroundOps': () => ({ ops: state.op ? [{
        opId: 'op1', op: 'export', teamId: 'tm1', teamName: 'payments', state: 'done', step: 'done', stepDetail: null, bytesWritten: 10, totalBytes: 10, totalIsEstimate: false,
        percent: 100, startedAt: '2026-01-01T00:00:00Z', endedAt: '2026-01-01T00:01:00Z', path: 'D:/p.zip', sizeBytes: 10, error: null, teamPaused: true }] : [] }),
      'alerts.dismiss': (p) => {
        state.dismissals.push(p);
        if (refuse) throw new Error('viewers may not change this');
        state.bell = false;
        if (!p?.opened) state.op = false;
        return p;
      },
      'teams.backgroundOp.dismiss': () => { state.op = false; state.bell = false; return { ok: true }; },
    });
    const tell = async () => { core.send('teams.backgroundOps'); core.send('overview.changed'); await vi.advanceTimersByTimeAsync(2000); await flushPromises(); };
    return { core, state, tell };
  }
  const has = (test: string) => mounted!.find(`[data-test=${test}]`).exists();
  const openTeams = async () => {
    await mounted!.get('[data-test=nav-teams]').trigger('click');
    await vi.waitFor(() => expect(has('team-card')).toBe(true));
    await flushPromises();
  };

  beforeEach(async () => {
    dismissedAlerts.value = [];
    await import('../../src/renderer/src/components/TeamsList.vue'); // the lazy page's file, there before the fake clock runs
  });

  it('Close in the bell clears the row and the title bar\'s mark too, on the core\'s events', async () => {
    const { core, state, tell } = exportCore();
    await open(core);
    await openTeams();
    expect(mounted!.get('[data-test=team-item] [data-test=alert-mark]').attributes('title')).toBe('1 notification');
    expect([has('bg-op-done'), has('bg-ops')]).toEqual([true, true]);
    await mounted!.get('[data-test=alert-bell-button]').trigger('click');
    await mounted!.get('[data-test=alert-dismiss]').trigger('click');
    await flushPromises();
    expect(has('alert-bell')).toBe(false);
    await tell();
    expect(state.dismissals).toEqual([{ kind: 'package', id: 'op1', fingerprint: 'f1' }]);
    expect([has('alert-bell'), has('bg-op-done'), has('bg-ops')]).toEqual([false, false, false]);
  });

  it('Dismiss on the row clears the bell item', async () => {
    const { core, tell } = exportCore();
    await open(core);
    await openTeams();
    expect(has('alert-bell')).toBe(true);
    await mounted!.get('[data-test=bg-op-dismiss]').trigger('click');
    await tell();
    expect([has('alert-bell'), has('bg-op-done'), has('bg-ops')]).toEqual([false, false, false]);
  });

  it('a click on the item opens the Teams page, clears it as opened, and leaves the row', async () => {
    const { core, state, tell } = exportCore();
    await open(core);
    await mounted!.get('[data-test=alert-bell-button]').trigger('click');
    await mounted!.get('[data-test=alert-row]').trigger('click');
    await vi.waitFor(() => expect(has('team-card')).toBe(true));
    await tell();
    expect(state.dismissals).toEqual([{ kind: 'package', id: 'op1', fingerprint: 'f1', opened: true }]);
    expect([has('alert-bell'), has('bg-op-done')]).toEqual([false, true]);
  });

  it('refused on a click: the page still opens, the item stays and no error shows', async () => {
    const { core, tell } = exportCore(true);
    await open(core);
    await mounted!.get('[data-test=alert-bell-button]').trigger('click');
    await mounted!.get('[data-test=alert-row]').trigger('click');
    await vi.waitFor(() => expect(has('team-card')).toBe(true));
    await tell();
    expect(has('alert-bell')).toBe(true);
    expect(mounted!.text()).not.toContain('viewers may not change this');
    await mounted!.get('[data-test=alert-bell-button]').trigger('click');
    expect(has('alert-dismiss-error')).toBe(false);
  });
});
