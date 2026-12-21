// @vitest-environment happy-dom
import { mount } from '@vue/test-utils';
import { describe, expect, it } from 'vitest';
import TeamsList from '../../src/renderer/src/components/TeamsList.vue';
import TeamsTable from '../../src/renderer/src/components/TeamsTable.vue';
import { memberCounts } from '../../src/renderer/src/teamState';
import type { TeamSummary } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// A team's counts: a script is a member of its team but not an agent, so the core counts it apart (scripts) and the
// Teams list says so. A fake core only.
describe("a team's counts", () => {
  it('say the agents, and the scripts only when the team has some', () => {
    expect(memberCounts({ members: 3 })).toBe('3 agents');
    expect(memberCounts({ members: 3, scripts: 0 })).toBe('3 agents');
    expect(memberCounts({ members: 3, scripts: 1 })).toBe('3 agents · 1 script');
    expect(memberCounts({ members: 2, scripts: 4 })).toBe('2 agents · 4 scripts');
  });

  it('say "1 agent" for one and "0 agents" for none, with and without scripts', () => {
    expect(memberCounts({ members: 1 })).toBe('1 agent');
    expect(memberCounts({ members: 1, scripts: 0 })).toBe('1 agent');
    expect(memberCounts({ members: 1, scripts: 1 })).toBe('1 agent · 1 script');
    expect(memberCounts({ members: 1, scripts: 2 })).toBe('1 agent · 2 scripts');
    expect(memberCounts({ members: 0 })).toBe('0 agents');
    expect(memberCounts({ members: 0, scripts: 1 })).toBe('0 agents · 1 script');
    expect(memberCounts({ members: 0, scripts: 3 })).toBe('0 agents · 3 scripts');
  });

  it('the Teams table says "1 agent" on the row of a team with one', () => {
    const teams = [{ id: 'tm1', name: 'Photos', repoPath: null, members: 1, running: 0, queued: 0 }] as TeamSummary[];
    const w = mount(TeamsTable, { props: { teams, selected: [] } });
    expect(w.get('[data-test=teams-members]').text()).toBe('1 agent');
    w.unmount();
  });

  it('the Teams list shows them on a team whose members are not known yet, and on an archived team', async () => {
    const teams = [{ id: 'tm1', name: 'Photos', repoPath: null, members: 2, scripts: 1, running: 0, queued: 0 }] as TeamSummary[];
    const archived = [{ id: 'tm2', name: 'Old', repoPath: null, members: 3, scripts: 2, running: 0, queued: 0, archived: true }] as TeamSummary[];
    const api = { call: () => new Promise(() => {}), onEvent: () => () => {} } as unknown as YawbleApi;
    const w = mount(TeamsList, { props: { teams, archived, api, pollMs: 60_000, refresh: async () => {} }, attachTo: document.body });
    expect(w.get('[data-test=team-members-text]').text()).toBe('2 agents · 1 script · 0 running · 0 queued');
    await w.get('[data-test=show-archived]').trigger('click');
    expect(w.get('[data-test=archived-team-card]').text()).toContain('archived · 3 agents · 2 scripts');
    w.unmount();
  });
});
