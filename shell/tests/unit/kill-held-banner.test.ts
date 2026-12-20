// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { describe, expect, it } from 'vitest';
import TeamView from '../../src/renderer/src/components/TeamView.vue';
import type { YawbleApi } from '../../src/shared/ipc';

// A team the organization's Kill Switch holds paused: the banner says so, and a refused resume shows the core's text. Fakes only.
const TEXT = "The organization's Kill Switch is on. An Org Admin must switch it back to ON in Yawble Cloud.";

function setup(team: Record<string, unknown>, resume: () => unknown) {
  const calls: string[] = [];
  const api: YawbleApi = {
    getInfo: async () => { throw new Error('no'); },
    getAvailableBackends: async () => [],
    call: (async (method: string) => {
      calls.push(method);
      if (method === 'teams.resume') return resume() as any;
      if (method === 'teams.agents' || method === 'bus.decisions' || method === 'integrations.asks') return [] as any;
      throw new Error(`unexpected ${method}`);
    }) as YawbleApi['call'],
    onEvent: () => () => {},
    openTerminal: async () => {},
    pickFolder: async () => null,
  };
  const base = { id: 'tm-3', name: 'hello-world', repoPath: null, members: 2, running: 0, queued: 0, archived: false };
  const w = mount(TeamView, { props: { team: { ...base, ...team } as any, api, pollMs: 100000 }, global: { stubs: { TaskAskCard: true, TeamSyncBanner: true } } });
  return { w, calls };
}

describe('a team held paused by the Kill Switch', () => {
  it('shows the held line beside the paused banner', async () => {
    const { w } = setup({ paused: true, killHeld: true }, () => ({ ok: true }));
    await flushPromises();
    expect(w.get('[data-test="team-kill-held"]').text()).toBe(TEXT);
  });

  it('shows no held line for a team paused by hand', async () => {
    const { w } = setup({ paused: true }, () => ({ ok: true }));
    await flushPromises();
    expect(w.find('[data-test="team-paused"]').exists()).toBe(true);
    expect(w.find('[data-test="team-kill-held"]').exists()).toBe(false);
  });

  it('shows the core\'s text when the resume is refused', async () => {
    const { w, calls } = setup({ paused: true, killHeld: true }, () => { throw new Error(TEXT); });
    await flushPromises();
    await w.get('[data-test="team-resume-banner"]').trigger('click');
    await flushPromises();
    expect(calls).toContain('teams.resume');
    expect(w.text()).toContain(TEXT);
  });

  it('drops the held line and a kept refusal when the hold clears, without a reload', async () => {
    const { w } = setup({ paused: true, killHeld: true }, () => { throw new Error(TEXT); });
    await flushPromises();
    await w.get('[data-test="team-resume-banner"]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test="team-error"]').exists()).toBe(true);

    await w.setProps({ team: { ...(w.props('team') as object), paused: true, killHeld: false } as any });
    await flushPromises();
    expect(w.find('[data-test="team-kill-held"]').exists()).toBe(false);
    expect(w.find('[data-test="team-error"]').exists()).toBe(false);
    expect(w.text()).not.toContain(TEXT);
  });

  it('drops a kept refusal when the team runs again', async () => {
    const { w } = setup({ paused: true, killHeld: true }, () => { throw new Error(TEXT); });
    await flushPromises();
    await w.get('[data-test="team-resume-banner"]').trigger('click');
    await flushPromises();
    await w.setProps({ team: { ...(w.props('team') as object), paused: false, killHeld: false } as any });
    await flushPromises();
    expect(w.text()).not.toContain(TEXT);
  });
});
