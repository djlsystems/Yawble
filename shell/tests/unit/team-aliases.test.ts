// @vitest-environment happy-dom
// On the team's page: the renamed integrations of THIS team whose entry was removed, beside the Ready box and also when the
// Ready list is empty; "Stop doing this" only at the computer's own window; a change of team never shows the old team's lines.
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import TeamView from '../../src/renderer/src/components/TeamView.vue';
import type { IntegrationAlias } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

let mounted: VueWrapper | null = null;
afterEach(() => { mounted?.unmount(); mounted = null; });

const team = (id: string) => ({ id, name: `team-${id}`, repoPath: null, members: 0, running: 0, queued: 0, paused: false, archived: false }) as any;
const row = (teamId: string, o: Partial<IntegrationAlias>): IntegrationAlias => ({ teamId: teamId as never, team: `team-${teamId}`, kind: 'api', alias: 'Twilio', removed: true, ...o });

function page(answer: (teamId: string | undefined) => unknown, remote = false, id = 'A') {
  const calls: { method: string; params: any }[] = [];
  const quiet: Record<string, unknown> = {
    'teams.agents': [], 'bus.decisions': [], 'integrations.asks': [], 'teams.bottleneck': { bottleneck: null }, 'bus.oldDecisions': [],
    'bus.deliverables': [], 'teams.syncToBase': { on: false, note: null, behind: null }, 'teams.readyChecklist': { items: [] },
  };
  const api = {
    remote: remote || undefined,
    getInfo: async () => { throw new Error('no'); },
    getAvailableBackends: async () => [],
    call: (async (method: string, params?: any) => {
      calls.push({ method, params });
      if (method === 'integrations.aliases') return answer(params?.teamId);
      if (method in quiet) return quiet[method];
      throw new Error(`unexpected ${method}`);
    }) as YawbleApi['call'],
    onEvent: () => () => {},
    openTerminal: async () => {},
    pickFolder: async () => null,
  } as unknown as YawbleApi;
  const w = (mounted = mount(TeamView, { props: { team: team(id), api, pollMs: 60_000 } }));
  return { w, calls };
}
const words = (w: VueWrapper) => w.findAll('[data-test=alias-words]').map((x) => x.text());

describe("the team's page", () => {
  it('shows only the removed ones of this team, also with an empty Ready list, and reads for this team', async () => {
    const { w, calls } = page(() => [row('A', {}), row('A', { alias: 'Calendar', removed: false, name: 'Calendar 2' })]);
    await flushPromises();
    expect(w.find('[data-test=ready-checklist]').exists()).toBe(false);
    expect(words(w)).toEqual(["'Twilio' was removed; scripts of team team-A that use it stop with an error (API)"]);
    expect(calls.find((c) => c.method === 'integrations.aliases')!.params).toEqual({ teamId: 'A' });
    expect(w.find('[data-test=alias-stop]').exists()).toBe(true);
  });

  it('the remote view sees the line without the button', async () => {
    const { w } = page(() => [row('A', {})], true);
    await flushPromises();
    expect(words(w).length).toBe(1);
    expect(w.find('[data-test=alias-stop]').exists()).toBe(false);
  });

  it('shows nothing for a core without the call, and nothing of the old team after a change of team', async () => {
    const none = page(() => { throw new Error('unknown_method'); });
    await flushPromises();
    expect(none.w.find('[data-test=removed-aliases]').exists()).toBe(false);
    none.w.unmount(); mounted = null;
    const { w } = page((t) => (t === 'A' ? [row('A', {})] : []));
    await flushPromises();
    expect(words(w).length).toBe(1);
    await w.setProps({ team: team('B') });
    await flushPromises();
    expect(words(w)).toEqual([]);
  });
});
