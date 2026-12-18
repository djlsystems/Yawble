// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { describe, expect, it, vi } from 'vitest';
import TeamView from '../../src/renderer/src/components/TeamView.vue';
import { noteChangeEvents, OVERVIEW_CHANGED, RECONNECTED, TEAMS_CHANGED } from '../../src/renderer/src/usePoll';
import type { YawbleApi } from '../../src/shared/ipc';
import { CORE_METHODS } from '../../src/shared/methods';

// The Team page's one-line bottleneck banner, from teams.bottleneck (the core's line, shown as it is sent). Fakes only.
function fakeApi(answers: Record<string, (params: any) => unknown>) {
  const calls: { method: string; params: any }[] = [];
  const api: YawbleApi = {
    getInfo: async () => { throw new Error('no'); },
    getAvailableBackends: async () => [],
    call: async (method: string, params?: Record<string, unknown>) => {
      calls.push({ method, params });
      const answer = answers[method];
      if (!answer) throw new Error(`unexpected ${method}`);
      return answer(params) as any;
    },
    onEvent: () => () => {},
    openTerminal: async () => {},
    pickFolder: async () => null,
  };
  return { api, calls };
}

const team = { id: 'tm3', name: 'hello-world', repoPath: null, members: 3, running: 1, queued: 0, paused: false, archived: false } as any;
const base = { 'teams.agents': () => [], 'bus.decisions': () => [], 'integrations.asks': () => [], 'teams.syncToBase': () => ({ on: false, note: null, behind: null }) };
const line = 'TesterYuki has 2 cards queued; 1 developer idle: hire a tester?';

describe('the Team page bottleneck banner', () => {
  it('is a core method the page may call', () => {
    expect(Object.keys(CORE_METHODS)).toContain('teams.bottleneck');
  });

  it('shows the core\'s line, exactly, for the team shown', async () => {
    const { api, calls } = fakeApi({ ...base, 'teams.bottleneck': () => ({ bottleneck: line }) });
    const w = mount(TeamView, { props: { team, api, pollMs: 60_000 } });
    await flushPromises();
    const banner = w.find('[data-test=team-bottleneck]');
    expect(banner.exists()).toBe(true);
    expect(banner.text()).toBe(line);
    expect(banner.attributes('role')).toBe('status');
    expect(calls.find((c) => c.method === 'teams.bottleneck')?.params).toEqual({ teamId: 'tm3' });
    w.unmount();
  });

  it('shows nothing when the core says null, or a core without the method', async () => {
    for (const answers of [{ ...base, 'teams.bottleneck': () => ({ bottleneck: null }) }, base]) {
      const { api } = fakeApi(answers);
      const w = mount(TeamView, { props: { team, api, pollMs: 60_000 } });
      await flushPromises();
      expect(w.find('[data-test=team-bottleneck]').exists()).toBe(false);
      // The cards still load: the banner never holds the page up.
      expect(w.text()).not.toContain('Loading the team');
      w.unmount();
    }
  });

  it('goes away when the bottleneck clears', async () => {
    let now: string | null = line;
    const { api } = fakeApi({ ...base, 'teams.bottleneck': () => ({ bottleneck: now }) });
    const w = mount(TeamView, { props: { team, api, pollMs: 60_000 } });
    await flushPromises();
    expect(w.find('[data-test=team-bottleneck]').exists()).toBe(true);
    now = null;
    await (w.vm as unknown as { refresh: () => Promise<unknown> }).refresh();
    await flushPromises();
    expect(w.find('[data-test=team-bottleneck]').exists()).toBe(false);
    w.unmount();
  });

  it('with a core that sends change events: read once at rest, again on teams.changed, overview.changed and a reconnect', async () => {
    vi.useFakeTimers();
    try {
      let now: string | null = line;
      const { api, calls } = fakeApi({ ...base, 'teams.bottleneck': () => ({ bottleneck: now }) });
      const listeners: ((e: { event: string; data: unknown }) => void)[] = [];
      api.onEvent = (l) => { listeners.push(l); return () => { listeners.splice(listeners.indexOf(l), 1); }; };
      noteChangeEvents(api, { changeEvents: true });
      const emitEvent = async (event: string) => { for (const l of [...listeners]) l({ event, data: null }); await flushPromises(); };
      const reads = () => calls.filter((c) => c.method === 'teams.bottleneck').length;
      const w = mount(TeamView, { props: { team, api, pollMs: 1000 } });
      await flushPromises();
      expect(reads()).toBe(1);
      // A minute at rest: the cards' slow turns run, the banner is not read again.
      await vi.advanceTimersByTimeAsync(60_000);
      expect(calls.filter((c) => c.method === 'teams.agents').length).toBeGreaterThan(1);
      expect(reads()).toBe(1);
      now = null;
      await emitEvent(TEAMS_CHANGED);
      expect(reads()).toBe(2);
      expect(w.find('[data-test=team-bottleneck]').exists()).toBe(false);
      await emitEvent(OVERVIEW_CHANGED);
      await emitEvent(RECONNECTED);
      expect(reads()).toBe(4);
      // Another event is no read.
      await emitEvent('monitor.something');
      expect(reads()).toBe(4);
      w.unmount();
      await emitEvent(TEAMS_CHANGED);
      expect(reads()).toBe(4);
    } finally {
      vi.useRealTimers();
    }
  });

  it('with a core not known to send change events: read with the cards on every run of the poll', async () => {
    vi.useFakeTimers();
    try {
      const { api, calls } = fakeApi({ ...base, 'teams.bottleneck': () => ({ bottleneck: line }) });
      const w = mount(TeamView, { props: { team, api, pollMs: 1000 } });
      await flushPromises();
      await vi.advanceTimersByTimeAsync(5_000);
      const n = (m: string) => calls.filter((c) => c.method === m).length;
      expect(n('teams.bottleneck')).toBe(n('teams.agents'));
      expect(n('teams.bottleneck')).toBeGreaterThan(1);
      w.unmount();
    } finally {
      vi.useRealTimers();
    }
  });
});
