// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import { effectScope, nextTick, ref } from 'vue';
import BacklogView from '../../src/renderer/src/board/BacklogView.vue';
import { backlogRequest, openBacklogItem, openBacklogPage } from '../../src/renderer/src/deliverables/page';
import { useNavigation } from '../../src/renderer/src/useNavigation';
import { resetBacklogDraft } from '../../src/renderer/src/board/backlogDraft';
import type { TeamSummary } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

const item = (id: number, over: Record<string, unknown>) => ({
  id, label: `B00${id}`, team: null, title: `Item ${id}`, body: '', state: 'ready', position: id, createdAt: '', updatedAt: '',
  archivedAt: null, dispatchedTeam: null, dispatchedDeliverable: null, dispatchedAt: null, inFlight: false, dispatchCount: 0, type: 'Feature', ...over,
});
const items = [
  item(1, { state: 'pending' }),
  item(2, { dispatchedTeam: 'payments', dispatchedDeliverable: 9, dispatchCount: 1 }),
  item(3, { dispatchedTeam: 'billing', dispatchedDeliverable: 10, dispatchCount: 1 }),
  item(4, { dispatchedTeam: 'payments', dispatchedDeliverable: 11, dispatchCount: 1 }),
];
const team = (id: string, name: string): TeamSummary => ({ id, name, repoPath: null, members: 2, running: 0, queued: 0 });
// The core keeps the name a team had when the item was dispatched; it compares names ignoring case.
const teams = [team('tm1', 'Payments'), team('tm2', 'billing'), team('tm3', 'search')];
const api = {
  call: async (m: string) => (m === 'backlog.list' ? items : m === 'backlog.item' ? { ...items[0], dispatches: [] } : []),
  onEvent: () => () => {},
} as unknown as YawbleApi;

const titles = (w: ReturnType<typeof mount>) => w.findAll('[data-test=backlog-row]').map((r) => r.get('.ttl').text());
const filterValue = (w: ReturnType<typeof mount>) => (w.get('[data-test=backlog-team-filter]').element as HTMLSelectElement).value;
async function view(props: Record<string, unknown> = {}) {
  const w = mount(BacklogView, { props: { teams, api, pollMs: 60_000, focus: backlogRequest.value, ...props } });
  await flushPromises();
  return w;
}

afterEach(() => { backlogRequest.value = null; resetBacklogDraft(); document.body.innerHTML = ''; });

describe('the Backlog team filter', () => {
  it('starts on All teams and narrows the rows to one team; Show all teams clears it', async () => {
    const w = await view();
    expect(filterValue(w)).toBe('');
    expect(w.get('[data-test=backlog-team-filter] option').text()).toBe('All teams');
    expect(titles(w)).toEqual(['Item 1', 'Item 2', 'Item 3', 'Item 4']);
    expect(w.find('[data-test=backlog-team-filtered]').exists()).toBe(false);

    await w.get('[data-test=backlog-team-filter]').setValue('payments');
    expect(titles(w)).toEqual(['Item 2', 'Item 4']);
    // A filtered view says which team it shows and how to clear the filter.
    expect(w.get('[data-test=backlog-team-filtered]').text()).toContain('payments');
    await w.get('[data-test=backlog-team-clear]').trigger('click');
    expect(filterValue(w)).toBe('');
    expect(titles(w)).toEqual(['Item 1', 'Item 2', 'Item 3', 'Item 4']);
    expect(w.find('[data-test=backlog-team-filtered]').exists()).toBe(false);
  });

  it('openBacklogPage({ teamId }) switches the app to the Backlog filtered to that team', async () => {
    const scope = effectScope();
    const nav = scope.run(() => useNavigation(api, ref(false)))!;
    nav.view.value = 'teams';
    openBacklogPage({ teamId: 'tm2' });
    await nextTick();
    expect(nav.view.value).toBe('backlog');
    scope.stop();
    expect(backlogRequest.value).toMatchObject({ teamId: 'tm2' });
    expect(backlogRequest.value?.label).toBeUndefined();

    const w = await view();
    expect(filterValue(w)).toBe('billing');
    expect(titles(w)).toEqual(['Item 3']);
    expect(w.get('[data-test=backlog-team-filtered]').text()).toContain('billing');
    // No item is opened by it.
    expect(w.find('[data-test=backlog-split]').classes()).not.toContain('withItem');
  });

  it('matches the team name ignoring case, and waits for the teams when they are still loading', async () => {
    openBacklogPage({ teamId: 'tm1' });
    const w = await view({ teams: [], teamsLoading: true });
    expect(titles(w)).toEqual(['Item 1', 'Item 2', 'Item 3', 'Item 4']);
    await w.setProps({ teams, teamsLoading: false });
    await flushPromises();
    expect(titles(w)).toEqual(['Item 2', 'Item 4']);
    expect(w.get('[data-test=backlog-team-filtered]').text()).toContain('Payments');
  });

  it('a team with nothing dispatched shows an empty list and is still the chosen option', async () => {
    openBacklogPage({ teamId: 'tm3' });
    const w = await view();
    expect(filterValue(w)).toBe('search');
    expect(titles(w)).toEqual([]);
  });

  it('a team that is gone shows all teams', async () => {
    openBacklogPage({ teamId: 'tm99' });
    const w = await view();
    expect(filterValue(w)).toBe('');
    expect(titles(w)).toEqual(['Item 1', 'Item 2', 'Item 3', 'Item 4']);
  });

  it('openBacklogPage() with no team, or teamId null, shows all teams, clearing a filter set before', async () => {
    openBacklogPage({ teamId: 'tm2' });
    const w = await view();
    expect(titles(w)).toEqual(['Item 3']);
    openBacklogPage();
    expect(backlogRequest.value).toMatchObject({ teamId: null });
    await w.setProps({ focus: backlogRequest.value });
    await flushPromises();
    expect(filterValue(w)).toBe('');
    expect(titles(w)).toEqual(['Item 1', 'Item 2', 'Item 3', 'Item 4']);

    await w.get('[data-test=backlog-team-filter]').setValue('billing');
    openBacklogPage({ teamId: null });
    await w.setProps({ focus: backlogRequest.value });
    await flushPromises();
    expect(filterValue(w)).toBe('');
  });

  it('openBacklogItem still selects its item and leaves the team filter as it is', async () => {
    openBacklogItem('B004');
    expect(backlogRequest.value).toMatchObject({ label: 'B004', archived: false });
    expect(backlogRequest.value && 'teamId' in backlogRequest.value).toBe(false);
    const w = await view();
    expect(w.get('[data-test=backlog-split]').classes()).toContain('withItem');
    expect(w.get('[data-test=backlog-row].sel').text()).toContain('Item 4');

    await w.get('[data-test=backlog-team-filter]').setValue('payments');
    openBacklogItem('B002');
    await w.setProps({ focus: backlogRequest.value });
    await flushPromises();
    expect(filterValue(w)).toBe('payments');
  });
});
