// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { beforeEach, describe, expect, it } from 'vitest';
import TeamsList from '../../src/renderer/src/components/TeamsList.vue';
import TeamsTable from '../../src/renderer/src/components/TeamsTable.vue';
import TeamsToolbar from '../../src/renderer/src/components/TeamsToolbar.vue';
import { backlogRequest, deliverablesRequest, type BacklogRequest, type DeliverablesRequest } from '../../src/renderer/src/deliverables/page';
import { reloadTeamsViewMode, setTeamsViewMode, syncTeamsViewMode, teamsViewMode } from '../../src/renderer/src/teamsViewMode';
import { reloadTeamsSort, setTeamsSort, teamsSort, type TeamsSort } from '../../src/renderer/src/teamsSort';
import { nextTeamsSort, orderTeams } from '../../src/renderer/src/teamsOrder';
import type { YawbleApi } from '../../src/shared/ipc';
import type { TeamSummary } from '../../src/shared/coreTypes';

const mk = (n: number, name: string, over: Partial<TeamSummary> = {}): TeamSummary =>
  ({ id: `tm${n}`, name, repoPath: null, members: 2, running: 0, queued: 0, paused: false, archived: false, ...over });

function fakeApi(calls: string[] = []): YawbleApi {
  return {
    call: async (method: string) => { calls.push(method); return method === 'bus.deliverables' ? [] : { ok: true }; },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
}
function mountList(teams: TeamSummary[], archived: TeamSummary[] = [], teamAlerts: Record<string, number> = {}) {
  return mount(TeamsList, { props: { teams, archived, api: fakeApi(), pollMs: 60_000, refresh: async () => {}, teamAlerts }, attachTo: document.body });
}
/** A core that keeps the Teams view like the computer does (tiles by default), recording every call. */
function viewCore(opts: { failRead?: boolean; failSet?: boolean } = {}) {
  let view: 'tiles' | 'details' = 'tiles';
  const calls: { method: string; params: unknown }[] = [];
  const api = {
    call: async (method: string, params?: unknown) => {
      calls.push({ method, params });
      if (method === 'app.teamsView') { if (opts.failRead) throw new Error('no such method'); return { view }; }
      if (method === 'app.setTeamsView') {
        if (opts.failSet) throw new Error('refused');
        view = (params as { view: 'tiles' | 'details' }).view;
        return { view };
      }
      return method === 'bus.deliverables' ? [] : { ok: true };
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
  return { api, calls, kept: () => view };
}
function mountWith(api: YawbleApi) {
  return mount(TeamsList, { props: { teams: three(), archived: [], api, pollMs: 60_000, refresh: async () => {} }, attachTo: document.body });
}
/** The table on its own, keeping the selection as the page does (v-model). */
function mountTable(teams: TeamSummary[], selected: string[] = []) {
  const w = mount(TeamsTable, { props: { teams, selected, 'onUpdate:selected': (ids: string[]) => { void w.setProps({ selected: ids }); } } });
  return w;
}
type W = ReturnType<typeof mount>;
const names = (w: W, scope = '[data-test=teams-table]') => w.get(scope).findAll('[data-test=teams-open]').map((b) => b.text());
const boxes = (w: W) => w.findAll<HTMLInputElement>('[data-test=teams-pick]');
const lastSelected = (w: W) => (w.emitted('update:selected') ?? []).at(-1)?.[0];

const three = () => [
  mk(1, 'Bravo', { running: 2, queued: 0, repoPath: 'C:\\code\\bravo-repo' }),
  mk(2, 'alpha', { running: 0, queued: 3, paused: true }),
  mk(3, 'Charlie', { running: 1, queued: 1, waiting: 1 }),
];

describe('Teams page: Tiles | Details switch', () => {
  beforeEach(() => { localStorage.clear(); reloadTeamsViewMode(); reloadTeamsSort(); setTeamsViewMode('tiles'); document.body.innerHTML = ''; });

  it('shows Tiles by default, switches to Details and back, pressed state and tooltips', async () => {
    const w = mountList(three());
    const tiles = w.get('[data-test=teams-view-tiles]');
    const details = w.get('[data-test=teams-view-details]');
    expect(tiles.attributes('aria-pressed')).toBe('true');
    expect(details.attributes('aria-pressed')).toBe('false');
    expect(tiles.attributes('title')).toMatch(/^Tiles/);
    expect(details.attributes('title')).toMatch(/^Details/);
    expect(w.findAll('[data-test=team-card]')).toHaveLength(3);
    expect(w.find('[data-test=teams-details]').exists()).toBe(false);

    await details.trigger('click');
    expect(details.attributes('aria-pressed')).toBe('true');
    expect(w.find('[data-test=team-grid]').exists()).toBe(false);
    expect(w.findAll('[data-test=teams-row]')).toHaveLength(3);

    await tiles.trigger('click');
    expect(w.findAll('[data-test=team-card]')).toHaveLength(3);
    expect(w.find('[data-test=team-card-new]').exists()).toBe(false); // New team is the toolbar's now
    expect(w.find('[data-test=card-settings]').exists()).toBe(true);
    w.unmount();
  });

  it('the switch keeps the view on the computer: app.setTeamsView with details, then tiles', async () => {
    const core = viewCore();
    const w = mountWith(core.api);
    await flushPromises();
    expect(core.calls.filter((c) => c.method === 'app.teamsView')).toHaveLength(1); // read when the list is shown
    await w.get('[data-test=teams-view-details]').trigger('click');
    await w.get('[data-test=teams-view-tiles]').trigger('click');
    await flushPromises();
    expect(core.calls.filter((c) => c.method === 'app.setTeamsView').map((c) => c.params)).toEqual([{ view: 'details' }, { view: 'tiles' }]);
    expect(core.kept()).toBe('tiles');
    w.unmount();
  });

  it('a remount reads app.teamsView and shows the view the computer keeps', async () => {
    const core = viewCore();
    const w = mountWith(core.api);
    await flushPromises();
    await w.get('[data-test=teams-view-details]').trigger('click');
    await flushPromises();
    w.unmount();

    // A fresh page with nothing in this window's storage (the cloud's opaque frame): only the computer remembers.
    localStorage.clear();
    reloadTeamsViewMode();
    expect(teamsViewMode.value).toBe('tiles');
    const reads = core.calls.filter((c) => c.method === 'app.teamsView').length;
    const again = mountWith(core.api);
    await flushPromises();
    expect(core.calls.filter((c) => c.method === 'app.teamsView')).toHaveLength(reads + 1);
    expect(again.get('[data-test=teams-view-details]').attributes('aria-pressed')).toBe('true');
    expect(again.find('[data-test=teams-details]').exists()).toBe(true);
    again.unmount();
  });

  it('a failed read keeps Tiles; a failed change keeps the view shown; no error', async () => {
    const core = viewCore({ failRead: true, failSet: true });
    const w = mountWith(core.api);
    await flushPromises();
    expect(w.get('[data-test=teams-view-tiles]').attributes('aria-pressed')).toBe('true');
    expect(w.findAll('[data-test=team-card]')).toHaveLength(3);
    await w.get('[data-test=teams-view-details]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=teams-view-details]').attributes('aria-pressed')).toBe('true');
    expect(w.find('[data-test=teams-details]').exists()).toBe(true);
    w.unmount();

    // An answer that is not a view (an older core) keeps the view shown too.
    await syncTeamsViewMode({ call: async () => ({ view: 'nonsense' }) } as unknown as YawbleApi);
    expect(teamsViewMode.value).toBe('details');
  });

  it('a read that answers after a switch does not undo it', async () => {
    let answer: (v: unknown) => void = () => {};
    const api = { call: (method: string) => (method === 'app.teamsView' ? new Promise((r) => { answer = r; }) : Promise.resolve({ view: 'details' })) } as unknown as YawbleApi;
    const reading = syncTeamsViewMode(api);
    setTeamsViewMode('details');
    answer({ view: 'tiles' });
    await reading;
    expect(teamsViewMode.value).toBe('details');
  });

  it('this window keeps the view as its first guess; the default is not stored', () => {
    setTeamsViewMode('details');
    expect(localStorage.getItem('yawble.teamsView')).toBe('details');
    teamsViewMode.value = 'tiles';
    reloadTeamsViewMode();
    expect(teamsViewMode.value).toBe('details');
    setTeamsViewMode('tiles');
    expect(localStorage.getItem('yawble.teamsView')).toBeNull();
    localStorage.setItem('yawble.teamsView', 'nonsense');
    reloadTeamsViewMode();
    expect(teamsViewMode.value).toBe('tiles');
  });

});

describe('Teams page: the Details table', () => {
  beforeEach(() => { localStorage.clear(); reloadTeamsViewMode(); reloadTeamsSort(); setTeamsViewMode('details'); document.body.innerHTML = ''; });

  it('one row per team with its columns; no member icons, no deliverables', async () => {
    const w = mountList(three(), [], { tm3: 2 });
    await flushPromises();
    const rows = w.findAll('[data-test=teams-row]');
    expect(rows).toHaveLength(3);
    const bravo = rows[0];
    expect(bravo.get('[data-test=teams-open]').text()).toBe('Bravo');
    expect(bravo.get('[data-test=teams-state]').text()).toBe('Running');
    expect(bravo.get('[data-test=teams-members]').text()).toBe('2 agents');
    expect(bravo.get('[data-test=teams-running]').text()).toBe('2');
    expect(bravo.get('[data-test=teams-queued]').text()).toBe('0');
    expect(bravo.get('[data-test=teams-paused]').text()).toBe('—');
    expect(bravo.get('[data-test=teams-repo]').text()).toBe('bravo-repo');
    expect(bravo.get('[data-test=teams-repo]').attributes('title')).toBe('C:\\code\\bravo-repo');
    expect(bravo.get('[data-test=teams-last]').text()).toBe('—'); // the core does not send it yet
    expect(rows[1].get('[data-test=teams-paused]').text()).toBe('Paused');
    expect(rows[1].get('[data-test=teams-repo]').text()).toBe('—');
    expect(bravo.find('[data-test=alert-mark]').exists()).toBe(false);
    expect(rows[2].get('[data-test=alert-mark]').attributes('aria-label')).toBeTruthy();
    expect(w.find('[data-test=team-members]').exists()).toBe(false);
    expect(w.find('.team-members').exists()).toBe(false);
    expect(w.find('[data-test=team-deliverables]').exists()).toBe(false);
    // Each row has the two buttons, named for its team (tooltip and aria-label).
    expect(w.findAll('[data-test=team-row-backlog]')).toHaveLength(3);
    expect(w.findAll('[data-test=team-row-deliverables]')).toHaveLength(3);
    const bl = bravo.get('[data-test=team-row-backlog]');
    const dl = bravo.get('[data-test=team-row-deliverables]');
    // Icon-only like Export and Settings: no text, an svg, the name in the tooltip and aria-label.
    for (const b of [bl, dl]) {
      expect(b.text()).toBe('');
      expect(b.find('.lbl').exists()).toBe(false);
      expect(b.find('svg').exists()).toBe(true);
      expect(b.classes()).toEqual(expect.arrayContaining(['row-btn', 'icon']));
    }
    expect(bl.attributes('aria-label')).toBe('Backlog of Bravo');
    expect(bl.attributes('title')).toBe('Backlog of Bravo');
    expect(dl.attributes('aria-label')).toBe('Deliverables of Bravo');
    expect(dl.attributes('title')).toBe('Deliverables of Bravo');
    await bl.trigger('click');
    await dl.trigger('click');
    expect(w.getComponent(TeamsTable).emitted('backlog')).toEqual([['tm1']]);
    expect(w.getComponent(TeamsTable).emitted('deliverables')).toEqual([['tm1']]);
    w.unmount();
  });

  it.each(['details', 'tiles'] as const)('%s: a team\'s mark is purple with its asks, quiet with info items only', async (mode) => {
    setTeamsViewMode(mode);
    const w = mountList(three(), [], { tm1: 2, tm2: 1 });
    await w.setProps({ teamInfo: { tm2: 3, tm3: 1 } });
    await flushPromises();
    const marks = w.findAll(mode === 'details' ? '[data-test=teams-row]' : '[data-test=team-card]').map((r) => r.get('[data-test=alert-mark]'));
    expect(marks.map((m) => m.attributes('title'))).toEqual(['2 things need you', '1 thing needs you', '1 notification']);
    expect(marks.map((m) => m.classes('quiet'))).toEqual([false, false, true]);
    w.unmount();
  });

  it('the name opens the team; the Backlog button says which team', async () => {
    const w = mountList(three());
    await w.findAll('[data-test=teams-open]')[1].trigger('click');
    expect(w.emitted('open')).toEqual([['tm2']]);
    const table = w.getComponent(TeamsTable);
    await w.findAll('[data-test=team-row-backlog]')[2].trigger('click');
    expect(table.emitted('backlog')).toEqual([['tm3']]);
    w.unmount();
  });

  it('a row\'s Deliverables button opens the Deliverables page for that team, in the active and the archived table', async () => {
    deliverablesRequest.value = null;
    const req = (): DeliverablesRequest | null => deliverablesRequest.value; // read afresh (not narrowed to null)
    const w = mountList(three(), [mk(7, 'old-one', { archived: true }), mk(8, 'old-two', { archived: true })]);
    const active = w.get('[data-test=teams-details]');
    await active.findAll('[data-test=team-row-deliverables]')[2].trigger('click');
    expect(w.getComponent(TeamsTable).emitted('deliverables')).toEqual([['tm3']]);
    expect(req()).toMatchObject({ teamId: 'tm3' });
    expect(req()?.deliverable).toBeUndefined();
    const first = req()?.seq ?? 0;
    // The same row again asks again (a new request, so the page reacts even when already on it).
    await active.findAll('[data-test=team-row-deliverables]')[2].trigger('click');
    expect(req()?.seq).toBeGreaterThan(first);
    await active.findAll('[data-test=team-row-deliverables]')[0].trigger('click');
    expect(req()).toMatchObject({ teamId: 'tm1' });

    await w.get('[data-test=show-archived]').trigger('click');
    await w.get('[data-test=teams-details-archived]').findAll('[data-test=team-row-deliverables]')[1].trigger('click');
    expect(req()).toMatchObject({ teamId: 'tm8' });
    // Neither button changes the selection or opens the team.
    expect(w.emitted('open')).toBeUndefined();
    expect(w.findAll<HTMLInputElement>('[data-test=teams-pick]').every((b) => !b.element.checked)).toBe(true);
    w.unmount();
  });

  it('a click ticks one row; select-all ticks all, is indeterminate when partial, and clears', async () => {
    const w = mountTable(three());
    const all = () => w.get<HTMLInputElement>('[data-test=teams-pick-all]').element;
    expect(all().checked).toBe(false);
    expect(all().indeterminate).toBe(false);
    await boxes(w)[1].trigger('click');
    expect(lastSelected(w)).toEqual(['tm2']);
    expect(all().indeterminate).toBe(true);
    await boxes(w)[1].trigger('click');
    expect(lastSelected(w)).toEqual([]);
    await boxes(w)[0].trigger('click');
    await boxes(w)[2].trigger('click');
    expect(lastSelected(w)).toEqual(['tm1', 'tm3']);
    await w.get('[data-test=teams-pick-all]').trigger('change');
    expect(lastSelected(w)).toEqual(['tm1', 'tm2', 'tm3']);
    expect(all().checked).toBe(true);
    expect(all().indeterminate).toBe(false);
    await w.get('[data-test=teams-pick-all]').trigger('change');
    expect(lastSelected(w)).toEqual([]);
    expect(boxes(w).every((b) => !b.element.checked)).toBe(true);
  });

  it('a shift-click sets the range from the last clicked row, in the order shown', async () => {
    const teams = [mk(1, 'a'), mk(2, 'b'), mk(3, 'c'), mk(4, 'd'), mk(5, 'e')];
    const w = mountTable(teams);
    await boxes(w)[1].trigger('click');
    await boxes(w)[3].trigger('click', { shiftKey: true });
    expect(lastSelected(w)).toEqual(['tm2', 'tm3', 'tm4']);
    // Unticking with shift unticks the range back to the last clicked row.
    await boxes(w)[2].trigger('click', { shiftKey: true });
    expect(lastSelected(w)).toEqual(['tm2']);
    // Sorted by name descending, a range follows the rows as shown.
    await w.get('[data-test=teams-sort-name]').trigger('click');
    await w.get('[data-test=teams-sort-name]').trigger('click');
    expect(names(w)).toEqual(['e', 'd', 'c', 'b', 'a']);
    await boxes(w)[0].trigger('click'); // e
    await boxes(w)[2].trigger('click', { shiftKey: true }); // c
    expect(lastSelected(w)).toEqual(['tm2', 'tm3', 'tm4', 'tm5']);
  });

  it('sorts by name, state, running, queued and last activity, both ways, with aria-sort', async () => {
    const teams = [...three(), mk(4, 'delta')];
    const w = mountTable(teams);
    const th = (key: string) => w.get(`[data-test=teams-sort-${key}]`).element.closest('th')!;
    expect(names(w)).toEqual(['Bravo', 'alpha', 'Charlie', 'delta']); // the given order until a header is clicked
    expect(th('name').getAttribute('aria-sort')).toBe('none');

    await w.get('[data-test=teams-sort-name]').trigger('click');
    expect(names(w)).toEqual(['alpha', 'Bravo', 'Charlie', 'delta']);
    expect(th('name').getAttribute('aria-sort')).toBe('ascending');
    await w.get('[data-test=teams-sort-name]').trigger('click');
    expect(names(w)).toEqual(['delta', 'Charlie', 'Bravo', 'alpha']);
    expect(th('name').getAttribute('aria-sort')).toBe('descending');

    await w.get('[data-test=teams-sort-state]').trigger('click');
    expect(th('name').getAttribute('aria-sort')).toBe('none');
    expect(th('state').getAttribute('aria-sort')).toBe('ascending');
    // running (Bravo, Charlie: by name) > paused (alpha) > idle (delta)
    expect(names(w)).toEqual(['Bravo', 'Charlie', 'alpha', 'delta']);
    await w.get('[data-test=teams-sort-state]').trigger('click');
    expect(names(w)).toEqual(['delta', 'alpha', 'Charlie', 'Bravo']);

    await w.get('[data-test=teams-sort-running]').trigger('click');
    expect(names(w)).toEqual(['alpha', 'delta', 'Charlie', 'Bravo']);
    await w.get('[data-test=teams-sort-running]').trigger('click');
    expect(names(w)).toEqual(['Bravo', 'Charlie', 'delta', 'alpha']);
    expect(th('running').getAttribute('aria-sort')).toBe('descending');

    await w.get('[data-test=teams-sort-queued]').trigger('click');
    expect(names(w)).toEqual(['Bravo', 'delta', 'Charlie', 'alpha']);
    await w.get('[data-test=teams-sort-queued]').trigger('click');
    expect(names(w)).toEqual(['alpha', 'Charlie', 'delta', 'Bravo']); // a tie reverses too

    // No team has a last activity: all tie, so the name decides (and reverses with the direction).
    await w.get('[data-test=teams-sort-last]').trigger('click');
    expect(th('last').getAttribute('aria-sort')).toBe('ascending');
    expect(names(w)).toEqual(['alpha', 'Bravo', 'Charlie', 'delta']);
    await w.get('[data-test=teams-sort-last]').trigger('click');
    expect(th('last').getAttribute('aria-sort')).toBe('descending');
    expect(names(w)).toEqual(['delta', 'Charlie', 'Bravo', 'alpha']);
  });

  it('archived teams sit under the "Show archived teams (n)" toggle, in their own table; selecting in one table clears the other', async () => {
    const w = mountList(three(), [mk(7, 'old-one', { archived: true }), mk(8, 'old-two', { archived: true })]);
    expect(w.find('[data-test=teams-details-archived]').exists()).toBe(false);
    const toggle = w.get('[data-test=show-archived]');
    expect(toggle.text()).toBe('Show archived teams (2)');
    await toggle.trigger('click');
    expect(toggle.text()).toBe('Hide archived teams (2)');
    expect(names(w, '[data-test=teams-details-archived]')).toEqual(['old-one', 'old-two']);
    expect(names(w, '[data-test=teams-details]')).toEqual(['Bravo', 'alpha', 'Charlie']);

    const active = () => w.get('[data-test=teams-details]').findAll<HTMLInputElement>('[data-test=teams-pick]');
    const old = () => w.get('[data-test=teams-details-archived]').findAll<HTMLInputElement>('[data-test=teams-pick]');
    await active()[0].trigger('click');
    await active()[2].trigger('click');
    expect(active().map((b) => b.element.checked)).toEqual([true, false, true]);
    await old()[1].trigger('click');
    expect(old().map((b) => b.element.checked)).toEqual([false, true]);
    expect(active().map((b) => b.element.checked)).toEqual([false, false, false]);
    await active()[1].trigger('click');
    expect(old().map((b) => b.element.checked)).toEqual([false, false]);
    expect(active().map((b) => b.element.checked)).toEqual([false, true, false]);

    // A selected team that leaves the list leaves the selection.
    await w.setProps({ teams: three().filter((t) => t.id !== 'tm2') });
    await w.setProps({ teams: three() });
    expect(active().map((b) => b.element.checked)).toEqual([false, false, false]);

    await toggle.trigger('click');
    expect(w.find('[data-test=teams-details-archived]').exists()).toBe(false);
    w.unmount();
  });

  it('a row\'s Backlog button opens the Backlog filtered to that team, in the active and the archived table', async () => {
    backlogRequest.value = null;
    const req = (): BacklogRequest | null => backlogRequest.value;
    const w = mountList(three(), [mk(7, 'old-one', { archived: true }), mk(8, 'old-two', { archived: true })]);
    await w.get('[data-test=teams-details]').findAll('[data-test=team-row-backlog]')[2].trigger('click');
    expect(req()).toMatchObject({ teamId: 'tm3' });
    expect(req()?.label).toBeUndefined();
    const first = req()?.seq ?? 0;
    await w.get('[data-test=teams-details]').findAll('[data-test=team-row-backlog]')[0].trigger('click');
    expect(req()).toMatchObject({ teamId: 'tm1' });
    expect(req()?.seq).toBeGreaterThan(first);
    await w.get('[data-test=show-archived]').trigger('click');
    await w.get('[data-test=teams-details-archived]').findAll('[data-test=team-row-backlog]')[0].trigger('click');
    expect(req()).toMatchObject({ teamId: 'tm7' });
    expect(w.emitted('open')).toBeUndefined();
    w.unmount();
  });

  it('each row shows its team\'s state like a tile: is-<state> and data-state from teamState(); archived rows are plain', async () => {
    const teams = [
      mk(1, 'run', { running: 1 }),
      mk(2, 'wait', { waiting: 1 }),
      mk(3, 'pause', { paused: true }),
      mk(4, 'queue', { queued: 2 }),
      mk(5, 'idle'),
      mk(6, 'host', { hostRunning: 1 }),
    ];
    const w = mountList(teams, [mk(7, 'old', { archived: true, running: 1 })]);
    const rows = w.get('[data-test=teams-details]').findAll('[data-test=teams-row]');
    const want = ['running', 'waiting', 'paused', 'queued', 'idle', 'running'];
    rows.forEach((r, i) => {
      expect(r.classes()).toContain(`is-${want[i]}`);
      expect(r.attributes('data-state')).toBe(want[i]);
      expect(r.classes().filter((c) => c.startsWith('is-'))).toHaveLength(1);
    });
    await w.get('[data-test=show-archived]').trigger('click');
    const old = w.get('[data-test=teams-details-archived]').get('[data-test=teams-row]');
    expect(old.classes().filter((c) => c.startsWith('is-'))).toEqual([]);
    expect(old.attributes('data-state')).toBeUndefined();
    // A picked row keeps its state class beside .picked.
    await rows[0].get('[data-test=teams-pick]').trigger('click');
    expect(w.get('[data-test=teams-details]').findAll('[data-test=teams-row]')[0].classes()).toEqual(expect.arrayContaining(['picked', 'is-running']));
    w.unmount();
  });

  it('the state edge: theme colours per state, queued dashed, running moves and stands still under reduced motion, .picked still shown', () => {
    const css = readFileSync(join(__dirname, '../../src/renderer/src/components/TeamsTable.vue'), 'utf8').split('<style scoped>')[1]!;
    /** The declarations of the first rule written exactly `<sel> { ... }`. */
    const rule = (sel: string) => {
      const at = css.indexOf(sel);
      return at < 0 ? '' : css.slice(at + sel.length, css.indexOf('}', at));
    };
    expect(rule('.list tr.is-waiting {')).toContain('var(--state-decision)');
    expect(rule('.list tr.is-queued {')).toContain('var(--state-waiting)');
    expect(rule('.list tr.is-paused {')).toContain('var(--state-blocked)');
    expect(rule('.list tr.is-running {')).toContain('var(--state-running)');
    expect(css).toMatch(/tr\.is-waiting td\.pk, \.list tr\.is-queued td\.pk, \.list tr\.is-paused td\.pk \{ border-left-color: var\(--team-state\); \}/);
    expect(rule('.list tr.is-queued td.pk {')).toContain('border-left-style: dashed');
    expect(css).not.toMatch(/tr\.is-idle/); // idle stays plain
    expect(css).not.toMatch(/tr\.archived/); // archived too
    // Running: a moving edge, solid when motion is reduced.
    const running = rule('.list tr.is-running td.pk::before {');
    expect(running).toMatch(/animation: teams-row-running [^;]*infinite/);
    expect(css).toMatch(/@keyframes teams-row-running/);
    const reduced = css.split('@media (prefers-reduced-motion: reduce)')[1] ?? '';
    expect(reduced).toMatch(/\.list tr\.is-running td\.pk::before \{ animation: none; background: var\(--team-state\); \}/);
    // The selection's background stays on the cells; the edge is a border / pseudo-element, never a background on them.
    expect(css).toMatch(/\.list tr\.picked td \{ background:/);
    expect(css).not.toMatch(/tr\.is-[a-z]+ td \{[^}]*background/);
    // Theme colours only.
    expect(css).not.toMatch(/#[0-9a-fA-F]{3,8}\b|rgba?\(|hsla?\(/);
  });

  it('on a phone: the switch shows, the table scrolls in its own wrapper, its tap targets are 44 px', async () => {
    const real = window.matchMedia;
    window.matchMedia = ((q: string) => ({ matches: true, media: q, addEventListener: () => {}, removeEventListener: () => {} })) as unknown as typeof window.matchMedia;
    try {
      const w = mountList(three());
      expect(w.get('.teams-list').classes()).toContain('phone');
      expect(w.find('[data-test=teams-view-switch]').exists()).toBe(true);
      const wrap = w.get('[data-test=teams-details]');
      expect(wrap.classes()).toEqual(expect.arrayContaining(['teams-table-wrap', 'phone']));
      expect(w.findAll('[data-test=teams-row]')).toHaveLength(3);
      w.unmount();
    } finally { window.matchMedia = real; }
    // The rules behind it: the wrapper scrolls sideways; on a phone the box's hit area, the name, the sort buttons,
    // Backlog and Deliverables (both .row-btn) and the view switch are 44 px.
    const table = readFileSync(join(__dirname, '../../src/renderer/src/components/TeamsTable.vue'), 'utf8');
    expect(table).toMatch(/\.teams-table-wrap \{[^}]*overflow-x: auto/);
    expect(table).toMatch(/\.phone \.pkhit \{ width: 44px; height: 44px; \}/);
    expect(table).toMatch(/\.phone \.open, \.phone \.sort \{ min-height: 44px; \}/);
    expect(table).toMatch(/\.phone \.row-btn \{ height: 44px; min-width: 44px;/);
    const list = readFileSync(join(__dirname, '../../src/renderer/src/components/TeamsList.vue'), 'utf8');
    expect(list).toMatch(/\.phone \.view-btn \{ width: 44px; height: 44px; \}/);
  });
});

describe('Teams page: the toolbar', () => {
  beforeEach(() => { localStorage.clear(); reloadTeamsViewMode(); reloadTeamsSort(); setTeamsViewMode('tiles'); document.body.innerHTML = ''; });

  type Call = { method: string; params: Record<string, unknown> };
  function mountWithCalls(teams: TeamSummary[], archived: TeamSummary[] = []) {
    const calls: Call[] = [];
    const api = {
      call: async (method: string, params: Record<string, unknown>) => { calls.push({ method, params }); return method === 'bus.deliverables' ? [] : { ok: true }; },
      onEvent: () => () => {},
    } as unknown as YawbleApi;
    let refreshed = 0;
    const w = mount(TeamsList, { props: { teams, archived, api, pollMs: 60_000, refresh: () => { refreshed++; }, teamAlerts: {} }, attachTo: document.body });
    return { w, calls, refreshed: () => refreshed };
  }
  const bar = (w: W) => w.getComponent(TeamsToolbar);
  const acting = (calls: Call[], method: string) => calls.filter((c) => c.method === method).map((c) => c.params.teamId);

  it('Tiles: no toolbar; New team is a button in the page head, beside the view switch, that opens the new-team flow', async () => {
    const { w, calls } = mountWithCalls(three());
    expect(w.find('[data-test=teams-toolbar]').exists()).toBe(false);
    expect(w.find('[data-test=teams-tb-new-team]').exists()).toBe(false);
    const head = w.get('.teams-head');
    const btn = head.get('[data-test=teams-new-team]');
    expect(btn.text()).toBe('New team');
    expect(btn.attributes('title')).toBe('New team');
    expect(btn.attributes('aria-label')).toBe('New team');
    expect(btn.find('svg').exists()).toBe(true);
    expect(btn.element.parentElement).toBe(head.get('[data-test=teams-view-switch]').element.parentElement);
    await btn.trigger('click');
    expect(w.emitted('new-team')).toEqual([[]]);
    expect(calls.map((c) => c.method)).not.toContain('teams.create');
    w.unmount();
  });

  it('Details: the same head New team (the same flow), and a toolbar with no New team and no Settings button', async () => {
    const { w } = mountWithCalls(three());
    await w.get('[data-test=teams-view-details]').trigger('click');
    expect(w.find('[data-test=teams-toolbar]').exists()).toBe(true);
    const head = w.get('.teams-head');
    expect(head.findAll('[data-test=teams-new-team]')).toHaveLength(1);
    expect(w.find('[data-test=teams-tb-new-team]').exists()).toBe(false);
    expect(w.find('[data-test=teams-tb-settings]').exists()).toBe(false);
    expect(w.find('[data-test=team-card-new]').exists()).toBe(false);
    expect(bar(w).props('selected')).toEqual([]);
    expect(bar(w).props('archivedView')).toBe(false);
    await w.findAll('[data-test=teams-pick]')[0].trigger('click');
    expect(w.find('[data-test=teams-tb-settings]').exists()).toBe(false); // one team ticked: still none
    await head.get('[data-test=teams-new-team]').trigger('click');
    expect(w.emitted('new-team')).toEqual([[]]);
    w.unmount();
  });

  it('a row\'s Settings opens that team\'s settings and does not tick the row; archived rows have none', async () => {
    setTeamsViewMode('details');
    const teams = three();
    const { w } = mountWithCalls(teams, [mk(7, 'old-one', { archived: true })]);
    const rows = () => w.get('[data-test=teams-details]').findAll('[data-test=teams-row]');
    expect(w.get('[data-test=teams-details]').findAll('[data-test=team-row-settings]')).toHaveLength(3);
    const s = rows()[2].get('[data-test=team-row-settings]');
    expect(s.attributes('title')).toBe('Settings of Charlie');
    expect(s.attributes('aria-label')).toBe('Settings of Charlie');
    expect(s.find('svg').exists()).toBe(true);
    await s.trigger('click');
    expect(w.emitted('settings')).toEqual([[teams[2]]]);
    expect(w.findAll<HTMLInputElement>('[data-test=teams-pick]').every((b) => !b.element.checked)).toBe(true);
    expect(bar(w).props('selected')).toEqual([]);
    expect(w.emitted('open')).toBeUndefined();
    // With a row ticked, another row's Settings leaves the selection as it was.
    await rows()[0].get('[data-test=teams-pick]').trigger('click');
    await rows()[1].get('[data-test=team-row-settings]').trigger('click');
    expect(w.emitted('settings')).toEqual([[teams[2]], [teams[1]]]);
    expect(bar(w).props('selected').map((t: TeamSummary) => t.id)).toEqual(['tm1']);

    await w.get('[data-test=show-archived]').trigger('click');
    expect(w.get('[data-test=teams-details-archived]').find('[data-test=team-row-settings]').exists()).toBe(false);
    w.unmount();
  });

  it('switching Details -> Tiles clears the selection', async () => {
    setTeamsViewMode('details');
    const { w } = mountWithCalls(three(), [mk(7, 'old-one', { archived: true })]);
    await w.findAll('[data-test=teams-pick]')[0].trigger('click');
    await w.findAll('[data-test=teams-pick]')[2].trigger('click');
    expect(bar(w).props('selected').map((t: TeamSummary) => t.id)).toEqual(['tm1', 'tm3']);
    await w.get('[data-test=teams-view-tiles]').trigger('click');
    expect(w.find('[data-test=teams-toolbar]').exists()).toBe(false);
    await w.get('[data-test=teams-view-details]').trigger('click');
    expect(bar(w).props('selected')).toEqual([]);
    expect(w.findAll<HTMLInputElement>('[data-test=teams-pick]').every((b) => !b.element.checked)).toBe(true);
    // An archived selection too: Details comes back on the active teams.
    await w.get('[data-test=show-archived]').trigger('click');
    await w.get('[data-test=teams-details-archived]').get('[data-test=teams-pick]').trigger('click');
    expect(bar(w).props('archivedView')).toBe(true);
    await w.get('[data-test=teams-view-tiles]').trigger('click');
    await w.get('[data-test=teams-view-details]').trigger('click');
    expect(bar(w).props('archivedView')).toBe(false);
    expect(bar(w).props('selected')).toEqual([]);
    w.unmount();
  });

  it('gets the ticked teams, acts on each of several, refreshes, then clears the selection', async () => {
    setTeamsViewMode('details');
    const { w, calls, refreshed } = mountWithCalls(three());
    const picks = () => w.findAll<HTMLInputElement>('[data-test=teams-pick]');
    await picks()[0].trigger('click');
    await picks()[2].trigger('click');
    expect(bar(w).props('selected').map((t: TeamSummary) => t.name)).toEqual(['Bravo', 'Charlie']);

    await w.get('[data-test=teams-tb-pause]').trigger('click');
    await flushPromises();
    expect(acting(calls, 'teams.pause')).toEqual(['tm1', 'tm3']);
    expect(refreshed()).toBe(1);
    expect(bar(w).emitted('done')).toHaveLength(1);
    expect(bar(w).props('selected')).toEqual([]);
    expect(picks().every((b) => !b.element.checked)).toBe(true);
    w.unmount();
  });

  it('a selection in the archived table: archivedView, and Unarchive runs on every ticked archived team', async () => {
    setTeamsViewMode('details');
    const { w, calls } = mountWithCalls(three(), [mk(7, 'old-one', { archived: true }), mk(8, 'old-two', { archived: true })]);
    await w.get('[data-test=show-archived]').trigger('click');
    const old = () => w.get('[data-test=teams-details-archived]').findAll<HTMLInputElement>('[data-test=teams-pick]');
    await old()[0].trigger('click');
    await old()[1].trigger('click');
    expect(bar(w).props('archivedView')).toBe(true);
    expect(bar(w).props('selected').map((t: TeamSummary) => t.id)).toEqual(['tm7', 'tm8']);
    expect(w.find('[data-test=teams-tb-pause]').exists()).toBe(false);

    await w.get('[data-test=teams-tb-unarchive]').trigger('click');
    await flushPromises();
    expect(acting(calls, 'teams.unarchive')).toEqual(['tm7', 'tm8']);
    expect(old().every((b) => !b.element.checked)).toBe(true);
    expect(bar(w).props('selected')).toEqual([]);
    expect(bar(w).props('archivedView')).toBe(false);
    w.unmount();
  });
});

describe('Teams page: the kept sort orders the rows and the tiles', () => {
  beforeEach(() => { localStorage.clear(); reloadTeamsViewMode(); reloadTeamsSort(); setTeamsViewMode('details'); document.body.innerHTML = ''; });

  /** A core that keeps the Teams view and sort like the computer does (none by default), recording every call. */
  function sortCore(opts: { failRead?: boolean; failSet?: boolean } = {}) {
    let sort: TeamsSort = null;
    const calls: { method: string; params: unknown }[] = [];
    const api = {
      call: async (method: string, params?: unknown) => {
        calls.push({ method, params });
        if (method === 'app.teamsSort') { if (opts.failRead) throw new Error('no such method'); return { sort }; }
        if (method === 'app.setTeamsSort') {
          if (opts.failSet) throw new Error('refused');
          sort = (params as { sort: TeamsSort }).sort;
          return { sort };
        }
        if (method === 'app.teamsView') return { view: teamsViewMode.value };
        return method === 'bus.deliverables' ? [] : { ok: true };
      },
      onEvent: () => () => {},
    } as unknown as YawbleApi;
    return { api, calls, kept: () => sort, keep: (s: TeamsSort) => { sort = s; } };
  }
  /** The teams with a last activity each (not in TeamSummary's type yet), so every column orders them differently. */
  const withLast = (t: TeamSummary, at: string): TeamSummary => Object.assign({}, t, { lastActivityAt: at });
  const four = () => [
    withLast(mk(1, 'Bravo', { running: 2, queued: 0 }), '2026-12-01T10:00:00Z'),
    withLast(mk(2, 'alpha', { running: 0, queued: 3, paused: true }), '2026-12-03T10:00:00Z'),
    withLast(mk(3, 'Charlie', { running: 1, queued: 1, waiting: 1 }), '2026-11-20T10:00:00Z'),
    mk(4, 'delta', { queued: 2 }),
  ];
  const archivedTwo = () => [mk(7, 'old-b', { archived: true, running: 1 }), mk(8, 'Old-a', { archived: true, queued: 4 })];
  function mountSorted(api: YawbleApi, teams = four(), archived = archivedTwo()) {
    return mount(TeamsList, { props: { teams, archived, api, pollMs: 60_000, refresh: async () => {} }, attachTo: document.body });
  }
  const tileNames = (w: W, sel = '[data-test=team-card]') => w.findAll(`${sel} .card-name`).map((n) => n.text());
  const th = (w: W, key: string) => w.get(`[data-test=teams-sort-${key}]`).element.closest('th')!;

  it('a header click sorts ascending, then descending, and keeps each on the computer (app.setTeamsSort)', async () => {
    const core = sortCore();
    const w = mountSorted(core.api);
    await flushPromises();
    expect(core.calls.filter((c) => c.method === 'app.teamsSort')).toHaveLength(1); // read when the list is shown
    expect(names(w, '[data-test=teams-details]')).toEqual(['Bravo', 'alpha', 'Charlie', 'delta']);
    await w.get('[data-test=teams-sort-running]').trigger('click');
    expect(names(w, '[data-test=teams-details]')).toEqual(['alpha', 'delta', 'Charlie', 'Bravo']);
    expect(th(w, 'running').getAttribute('aria-sort')).toBe('ascending');
    expect(w.get('[data-test=teams-sort-running]').text()).toBe('Running ▴');
    await w.get('[data-test=teams-sort-running]').trigger('click');
    expect(names(w, '[data-test=teams-details]')).toEqual(['Bravo', 'Charlie', 'delta', 'alpha']);
    expect(th(w, 'running').getAttribute('aria-sort')).toBe('descending');
    expect(w.get('[data-test=teams-sort-running]').text()).toBe('Running ▾');
    await w.get('[data-test=teams-sort-name]').trigger('click');
    await flushPromises();
    expect(core.calls.filter((c) => c.method === 'app.setTeamsSort').map((c) => c.params)).toEqual([
      { sort: { key: 'running', dir: 'asc' } }, { sort: { key: 'running', dir: 'desc' } }, { sort: { key: 'name', dir: 'asc' } },
    ]);
    expect(core.kept()).toEqual({ key: 'name', dir: 'asc' });
    expect(teamsSort.value).toEqual({ key: 'name', dir: 'asc' });
    w.unmount();
  });

  it('the sort survives a reload: nothing in this window, the core answers the kept sort, rows and tiles show it', async () => {
    const core = sortCore();
    const w = mountSorted(core.api);
    await flushPromises();
    await w.get('[data-test=teams-sort-queued]').trigger('click');
    await w.get('[data-test=teams-sort-queued]').trigger('click');
    await flushPromises();
    w.unmount();

    localStorage.clear();
    reloadTeamsSort();
    expect(teamsSort.value).toBeNull();
    const again = mountSorted(core.api);
    await flushPromises();
    expect(teamsSort.value).toEqual({ key: 'queued', dir: 'desc' });
    expect(names(again, '[data-test=teams-details]')).toEqual(['alpha', 'delta', 'Charlie', 'Bravo']);
    expect(th(again, 'queued').getAttribute('aria-sort')).toBe('descending');
    await again.get('[data-test=teams-view-tiles]').trigger('click');
    expect(tileNames(again)).toEqual(['alpha', 'delta', 'Charlie', 'Bravo']);
    again.unmount();
  });

  it('the tiles (and the archived tiles) show the same order as the rows, for every column and both directions', async () => {
    const core = sortCore();
    for (const key of ['name', 'state', 'running', 'queued', 'last'] as const) {
      for (const dir of ['asc', 'desc'] as const) {
        core.keep({ key, dir });
        setTeamsViewMode('details');
        const w = mountSorted(core.api);
        await flushPromises();
        expect(teamsSort.value).toEqual({ key, dir });
        await w.get('[data-test=show-archived]').trigger('click');
        const rows = names(w, '[data-test=teams-details]');
        const oldRows = names(w, '[data-test=teams-details-archived]');
        expect(rows).toEqual(orderTeams(four(), { key, dir }).map((t) => t.name));
        await w.get('[data-test=teams-view-tiles]').trigger('click');
        if (!w.find('[data-test=archived-grid]').exists()) await w.get('[data-test=show-archived]').trigger('click');
        expect(tileNames(w), `${key} ${dir}`).toEqual(rows);
        expect(tileNames(w, '[data-test=archived-team-card]'), `${key} ${dir} archived`).toEqual(oldRows);
        w.unmount();
      }
    }
    // Spot checks of the shared order: last activity puts the team without one first ascending; state ranks the busiest first.
    expect(orderTeams(four(), { key: 'last', dir: 'asc' }).map((t) => t.name)).toEqual(['delta', 'Charlie', 'Bravo', 'alpha']);
    expect(orderTeams(four(), { key: 'state', dir: 'asc' }).map((t) => t.name)).toEqual(['Bravo', 'Charlie', 'alpha', 'delta']);
    expect(orderTeams(archivedTwo(), { key: 'name', dir: 'asc' }).map((t) => t.name)).toEqual(['Old-a', 'old-b']);
  });

  it('no sort chosen: the order given, in the rows and the tiles, and nothing is kept', async () => {
    const core = sortCore();
    const w = mountSorted(core.api);
    await flushPromises();
    expect(teamsSort.value).toBeNull();
    expect(names(w, '[data-test=teams-details]')).toEqual(['Bravo', 'alpha', 'Charlie', 'delta']);
    expect(['name', 'state', 'running', 'queued', 'last'].map((k) => th(w, k).getAttribute('aria-sort'))).toEqual(Array(5).fill('none'));
    await w.get('[data-test=show-archived]').trigger('click');
    expect(names(w, '[data-test=teams-details-archived]')).toEqual(['old-b', 'Old-a']);
    await w.get('[data-test=teams-view-tiles]').trigger('click');
    expect(tileNames(w)).toEqual(['Bravo', 'alpha', 'Charlie', 'delta']);
    expect(tileNames(w, '[data-test=archived-team-card]')).toEqual(['old-b', 'Old-a']);
    expect(core.calls.some((c) => c.method === 'app.setTeamsSort')).toBe(false);
    // The order helpers: no sort returns the list as given; a click on another column starts ascending.
    const given = four();
    expect(orderTeams(given, null)).toBe(given);
    expect(nextTeamsSort(null, 'last')).toEqual({ key: 'last', dir: 'asc' });
    expect(nextTeamsSort({ key: 'last', dir: 'desc' }, 'last')).toEqual({ key: 'last', dir: 'asc' });
    expect(nextTeamsSort({ key: 'last', dir: 'desc' }, 'name')).toEqual({ key: 'name', dir: 'asc' });
    w.unmount();
  });

  it('a failed core read keeps the sort shown; a failed change still sorts what is shown; no error', async () => {
    setTeamsSort({ key: 'name', dir: 'desc' }); // this window's sort, before any core
    const core = sortCore({ failRead: true, failSet: true });
    const w = mountSorted(core.api);
    await flushPromises();
    expect(teamsSort.value).toEqual({ key: 'name', dir: 'desc' });
    expect(names(w, '[data-test=teams-details]')).toEqual(['delta', 'Charlie', 'Bravo', 'alpha']);
    await w.get('[data-test=teams-sort-name]').trigger('click');
    await flushPromises();
    expect(names(w, '[data-test=teams-details]')).toEqual(['alpha', 'Bravo', 'Charlie', 'delta']);
    expect(w.find('[data-test=teams-action-error]').exists()).toBe(false);
    await w.get('[data-test=teams-view-tiles]').trigger('click');
    expect(tileNames(w)).toEqual(['alpha', 'Bravo', 'Charlie', 'delta']);
    w.unmount();
  });
});
