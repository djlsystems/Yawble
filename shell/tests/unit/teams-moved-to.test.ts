// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import TeamsList from '../../src/renderer/src/components/TeamsList.vue';
import TeamsTable from '../../src/renderer/src/components/TeamsTable.vue';
import type { TeamSummary } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

const mk = (id: string, name: string, over: Partial<TeamSummary> = {}): TeamSummary =>
  ({ id, name, repoPath: null, members: 2, running: 0, queued: 0, paused: false, archived: false, ...over });
const CODE = 'ABCDEFGHIJKLMNOPQRST';
const moved = (over: Partial<TeamSummary>) => mk('t1', 'Atlas', { archived: true, movedTo: 'Lantern', ...over });

let mounted: VueWrapper | null = null;
beforeEach(() => { localStorage.clear(); });
afterEach(() => { mounted?.unmount(); mounted = null; });

describe('Moved to mark on the Teams table', () => {
  const table = (teams: TeamSummary[]) => (mounted = mount(TeamsTable, { props: { teams, selected: [] } }));

  it('shows the other computer on an archived team that moved, and nothing on a team that did not', () => {
    const w = table([mk('t1', 'Alpha', { archived: true, movedTo: 'Other PC' }), mk('t2', 'Beta', { archived: true }), mk('t3', 'Gamma', { movedTo: 'Stale PC' })]);
    const marks = w.findAll('[data-test=teams-moved-to]');
    expect(marks).toHaveLength(1);
    expect(marks[0].text()).toBe('Moved to Other PC');
  });

  it('a checked move says so, without a code', () => {
    const w = table([moved({ movedChecked: true })]);
    expect(w.get('[data-test=teams-moved-to]').text()).toBe('Moved to Lantern · Package checked');
    expect(w.find('[data-test=teams-moved-code]').exists()).toBe(false);
  });

  it('no receipt: the code, and when to compare it', () => {
    const w = table([moved({ movedCode: CODE, movedUnconfirmed: true })]);
    expect(w.get('[data-test=teams-moved-to]').text()).toBe('Moved to Lantern');
    expect(w.get('[data-test=teams-moved-code]').text()).toBe('Package code ABCDE FGHIJ KLMNO PQRST');
    expect(w.get('[data-test=teams-moved-no-receipt]').text()).toBe('Lantern sent no receipt. If Lantern says Package checked, that is enough; otherwise compare the codes.');
  });

  it('both names when the cloud uses another', () => {
    const w = table([moved({ movedChecked: true, movedCloudName: 'Boathouse' })]);
    expect(w.get('[data-test=teams-moved-to]').text()).toBe('Moved to Lantern (the cloud now calls it Boathouse) · Package checked');
  });

  it('a move without a check: the code alone, on the line it had', () => {
    const w = table([moved({ movedCode: CODE })]);
    expect(w.get('[data-test=teams-moved-code]').text()).toBe('Package code ABCDE FGHIJ KLMNO PQRST');
    expect(w.find('[data-test=teams-moved-no-receipt]').exists()).toBe(false);
    expect(w.find('.moved-wrap').exists()).toBe(false);
  });
});

describe('Moved to on an archived tile', () => {
  const tile = async (over: Partial<TeamSummary>) => {
    const api = { call: async (m: string) => (m === 'bus.deliverables' ? [] : { ok: true }), onEvent: () => () => {} } as unknown as YawbleApi;
    const w = (mounted = mount(TeamsList, { props: { teams: [], archived: [moved(over)], api, pollMs: 60_000, refresh: async () => {} } }));
    await flushPromises();
    await w.get('[data-test=show-archived]').trigger('click');
    return w.get('[data-test=archived-team-card]');
  };

  it('a checked move, and one without a receipt', async () => {
    expect((await tile({ movedChecked: true })).get('[data-test=archived-moved-to]').text()).toBe('Moved to Lantern · Package checked');
    mounted?.unmount();
    expect((await tile({ movedCode: CODE, movedUnconfirmed: true })).get('[data-test=archived-moved-to]').text()).toBe('Moved to Lantern · No receipt: open the team');
  });

  it('a move without a check shows nothing more than before', async () => {
    expect((await tile({ movedCode: CODE })).find('[data-test=archived-moved-to]').exists()).toBe(false);
  });
});
