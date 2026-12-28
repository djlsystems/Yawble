// @vitest-environment happy-dom
// The team a backlog item is meant for (its export and move carry the item): shown in the list with the team it was sent
// to when that is another one, set in the opened item, the new item's dialog and the selection bar (archived items too),
// and filtered by; the Export dialog says how many items go with each team and how many belong to none. Fakes only.
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import BacklogView from '../../src/renderer/src/board/BacklogView.vue';
import ExportTeamDialog from '../../src/renderer/src/components/ExportTeamDialog.vue';
import { backlogLine, noTeamLine } from '../../src/renderer/src/exportTeams';
import { resetBacklogDraft } from '../../src/renderer/src/board/backlogDraft';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import type { DataDiagnosticsAnswer, TeamSummary } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

const item = (id: number, over: Record<string, unknown> = {}) => ({
  id, label: `B00${id}`, team: null as string | null, title: `Item ${id}`, body: `Spec ${id}`, state: 'pending', position: id, createdAt: '', updatedAt: '',
  archivedAt: null as string | null, dispatchedTeam: null as string | null, dispatchedDeliverable: null, dispatchedAt: null, inFlight: false, dispatchCount: 0, type: 'Fix', ...over,
});
const team = (id: string, name: string) => ({ id, name, repoPath: null, members: 2, running: 0, queued: 0 }) as TeamSummary;
const teams = [team('tm1', 'payments'), team('tm2', 'billing')];

/** A core keeping the items; backlog.edit stores what it is sent ('' clears the team, as the core does), or throws `refuse`. */
function core(start: ReturnType<typeof item>[], o: { refuse?: string } = {}) {
  let all = start;
  const calls: { method: string; params: Record<string, unknown> }[] = [];
  const api = {
    call: async (method: string, params: Record<string, unknown> = {}) => {
      calls.push({ method, params });
      if (method === 'backlog.list') return all.filter((i) => !!i.archivedAt === !!params.archived);
      if (method === 'backlog.item') return { ...all.find((i) => i.id === params.id), dispatches: [] };
      if (method === 'backlog.add') { const made = item(9, { ...params, team: params.team ?? null }); all = [...all, made]; return made; }
      if (method === 'backlog.edit') {
        if (o.refuse) throw new Error(o.refuse);
        all = all.map((i) => (i.id === params.id ? { ...i, ...params, ...('team' in params ? { team: (params.team as string) || null } : {}) } : i));
        return all.find((i) => i.id === params.id);
      }
      return [];
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
  return { api, sent: (m: string) => calls.filter((c) => c.method === m).map((c) => c.params) };
}

let wrappers: VueWrapper[] = [];
async function open(api: YawbleApi) {
  const w = mount(BacklogView, { props: { teams, api, pollMs: 60_000 }, attachTo: document.body });
  wrappers.push(w);
  await flushPromises();
  return w;
}
const rowTeams = (w: VueWrapper) => w.findAll('[data-test=backlog-row-team]').map((c) => c.text());
const labels = (w: VueWrapper) => w.findAll('[data-test=backlog-row] td.lbl').map((c) => c.text());
const value = (w: VueWrapper, test: string) => (w.get(`[data-test=${test}]`).element as HTMLSelectElement).value;
const options = (w: VueWrapper, test: string) => [...(w.get(`[data-test=${test}]`).element as HTMLSelectElement).options].map((o) => o.text);

beforeEach(() => { resetBacklogDraft(); applyRemoteAccess('full'); });
afterEach(() => { for (const w of wrappers) w.unmount(); wrappers = []; document.body.innerHTML = ''; applyRemoteAccess('full'); resetBacklogDraft(); });

describe('the Backlog list: Meant for', () => {
  const rows = [
    item(1, { team: 'payments' }),
    item(2),
    item(3, { team: 'payments', dispatchedTeam: 'Payments', dispatchCount: 1 }),
    item(4, { team: 'billing', dispatchedTeam: 'payments', dispatchCount: 2 }),
    item(5, { dispatchedTeam: 'billing', dispatchCount: 1 }),
  ];

  it('shows the team each item is meant for, and where it was sent only when that is another team', async () => {
    const w = await open(core(rows).api);
    expect(w.get('[data-test=backlog-team-head]').text()).toBe('Meant for');
    expect(rowTeams(w)[0]).toBe('payments');
    expect(rowTeams(w)[1]).toBe('No team');
    expect(rowTeams(w)[2]).toBe('payments');
    expect(rowTeams(w)[3]).toMatch(/^billing\s*sent to payments\s*×2$/);
    expect(rowTeams(w)[4]).toMatch(/^No team\s*sent to billing$/);
  });

  it('sorts by it, items of no team last', async () => {
    const w = await open(core(rows).api);
    await w.get('[data-test=backlog-team-head]').trigger('click');
    expect(labels(w)).toEqual(['B004', 'B001', 'B003', 'B002', 'B005']);
  });

  it('filters by the team an item is meant for or was sent to, and by No team', async () => {
    const w = await open(core(rows).api);
    expect(options(w, 'backlog-team-filter')).toEqual(['All teams', 'No team', 'billing', 'payments']);
    await w.get('[data-test=backlog-team-filter]').setValue('payments');
    expect(labels(w)).toEqual(['B001', 'B003', 'B004']);
    expect(w.get('[data-test=backlog-team-filtered]').text()).toContain('meant for or dispatched to payments');
    const select = w.get('[data-test=backlog-team-filter]').element as HTMLSelectElement;
    select.selectedIndex = 1;
    await w.get('[data-test=backlog-team-filter]').trigger('change');
    expect(labels(w)).toEqual(['B002', 'B005']);
    expect(w.get('[data-test=backlog-team-filtered]').text()).toContain('meant for no team');
    await w.get('[data-test=backlog-team-clear]').trigger('click');
    expect(labels(w)).toHaveLength(5);
  });
});

describe('the opened item: Meant for', () => {
  async function openItem(c: ReturnType<typeof core>, n = 0) {
    const w = await open(c.api);
    await w.findAll('[data-test=backlog-row]')[n].trigger('click');
    await flushPromises();
    return w;
  }

  it('sets the team at once with backlog.edit, and No team clears it', async () => {
    const c = core([item(1)]);
    const w = await openItem(c);
    expect(value(w, 'backlog-item-team')).toBe('');
    expect(options(w, 'backlog-item-team')).toEqual(['No team', 'payments', 'billing']);
    await w.get('[data-test=backlog-item-team]').setValue('billing');
    await flushPromises();
    expect(rowTeams(w)).toEqual(['billing']);
    await w.get('[data-test=backlog-item-team]').setValue('');
    await flushPromises();
    expect(rowTeams(w)).toEqual(['No team']);
    expect(c.sent('backlog.edit')).toEqual([{ id: 1, team: 'billing' }, { id: 1, team: '' }]);
  });

  it('keeps unsaved edits of the spec when the team is set', async () => {
    const c = core([item(1)]);
    const w = await openItem(c);
    await w.get('[data-test=backlog-item-title]').setValue('A better title');
    await w.get('[data-test=backlog-item-team]').setValue('billing');
    await flushPromises();
    expect((w.get('[data-test=backlog-item-title]').element as HTMLInputElement).value).toBe('A better title');
    expect(c.sent('backlog.edit')).toEqual([{ id: 1, team: 'billing' }]);
  });

  it('a refusal shows on the page and the select goes back to the saved team', async () => {
    const w = await openItem(core([item(1, { team: 'payments' })], { refuse: 'no can do' }));
    await w.get('[data-test=backlog-item-team]').setValue('billing');
    await flushPromises();
    expect(value(w, 'backlog-item-team')).toBe('payments');
    expect(w.get('[data-test=backlog-error]').text()).toContain('no can do');
  });

  it('shows a team that is not in the list by its name, and matches a name in another letter case', async () => {
    const w = await openItem(core([item(1, { team: 'retired' }), item(2, { team: 'BILLING' })]));
    expect(value(w, 'backlog-item-team')).toBe('retired');
    expect(options(w, 'backlog-item-team')).toEqual(['No team', 'retired', 'payments', 'billing']);
    await w.findAll('[data-test=backlog-row]')[1].trigger('click');
    await flushPromises();
    expect(value(w, 'backlog-item-team')).toBe('billing');
    expect(options(w, 'backlog-item-team')).toEqual(['No team', 'payments', 'billing']);
  });

  it('can be set on an archived item, and not by a Visitor', async () => {
    const c = core([item(1, { archivedAt: '2026-12-01T00:00:00Z' })]);
    const w = await open(c.api);
    await w.get('[data-test=backlog-tab-archived]').trigger('click');
    await flushPromises();
    await w.get('[data-test=backlog-row]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=backlog-item-team]').attributes('disabled')).toBeUndefined();
    await w.get('[data-test=backlog-item-team]').setValue('payments');
    await flushPromises();
    expect(c.sent('backlog.edit')).toEqual([{ id: 1, team: 'payments' }]);
    applyRemoteAccess('read');
    await flushPromises();
    expect(w.get('[data-test=backlog-item-team]').attributes('disabled')).toBeDefined();
  });
});

describe('a new item: Meant for', () => {
  async function add(c: ReturnType<typeof core>, pick?: string) {
    const w = await open(c.api);
    await w.get('[data-test=backlog-add]').trigger('click');
    await flushPromises();
    await w.get('[data-test=backlog-new-title]').setValue('New work');
    await w.get('[data-test=backlog-new-type]').setValue('Fix');
    if (pick) await w.get('[data-test=backlog-new-item-team]').setValue(pick);
    await w.get('[data-test=backlog-new-save]').trigger('click');
    await flushPromises();
  }
  it('sends the team picked, and none when none is', async () => {
    const c = core([]);
    await add(c, 'billing');
    await add(c);
    expect(c.sent('backlog.add')).toEqual([{ title: 'New work', body: '', type: 'Fix', team: 'billing' }, { title: 'New work', body: '', type: 'Fix' }]);
  });
});

describe('the selection bar: Meant for…', () => {
  it('sets the team of every ticked item, naming the ones that had it already', async () => {
    const c = core([item(1), item(2, { team: 'billing' }), item(3, { team: 'payments' })]);
    const w = await open(c.api);
    await w.get('[data-test=backlog-pick-all]').trigger('change');
    await w.get('[data-test=backlog-bulk-team-open]').trigger('click');
    // Nothing is chosen for the person: Set waits for a pick, so it never clears the teams by accident.
    expect(options(w, 'backlog-bulk-meant-for')).toEqual(['Choose a team…', 'No team', 'payments', 'billing']);
    expect(w.get('[data-test=backlog-bulk-team-set]').attributes('disabled')).toBeDefined();
    await w.get('[data-test=backlog-bulk-meant-for]').setValue('billing');
    await w.get('[data-test=backlog-bulk-team-set]').trigger('click');
    await flushPromises();
    expect(c.sent('backlog.edit')).toEqual([{ id: 1, team: 'billing' }, { id: 3, team: 'billing' }]);
    expect(rowTeams(w)).toEqual(['billing', 'billing', 'billing']);
    expect(w.get('[data-test=backlog-bulk-report-done]').text()).toBe('2 items now meant for billing.');
    expect(w.get('[data-test=backlog-bulk-report-skipped]').text()).toContain('B002 (already meant for billing)');
  });

  it('No team clears it once it is picked', async () => {
    const c = core([item(1, { team: 'payments' })]);
    const w = await open(c.api);
    await w.get('[data-test=backlog-pick]').trigger('click');
    await w.get('[data-test=backlog-bulk-team-open]').trigger('click');
    await w.get('[data-test=backlog-bulk-meant-for]').setValue('');
    await w.get('[data-test=backlog-bulk-team-set]').trigger('click');
    await flushPromises();
    expect(c.sent('backlog.edit')).toEqual([{ id: 1, team: '' }]);
    expect(w.get('[data-test=backlog-bulk-report-done]').text()).toBe('1 item now meant for no team.');
  });

  it('works on archived items', async () => {
    const c = core([item(1, { archivedAt: '2026-12-01T00:00:00Z' })]);
    const w = await open(c.api);
    await w.get('[data-test=backlog-tab-archived]').trigger('click');
    await flushPromises();
    await w.get('[data-test=backlog-pick]').trigger('click');
    await w.get('[data-test=backlog-bulk-team-open]').trigger('click');
    await w.get('[data-test=backlog-bulk-meant-for]').setValue('payments');
    await w.get('[data-test=backlog-bulk-team-set]').trigger('click');
    await flushPromises();
    expect(c.sent('backlog.edit')).toEqual([{ id: 1, team: 'payments' }]);
  });
});

describe('the Export dialog: the backlog', () => {
  const diag = (backlog?: DataDiagnosticsAnswer['backlog']): DataDiagnosticsAnswer => ({ teamId: 'tm1', measuredAt: '', groups: [], files: [], members: [], profiles: [], backlog });

  it('says how many items go with a team', () => {
    expect(backlogLine(diag({ items: 12, archived: 4, noTeam: 0 }))).toBe('12 backlog items, 4 of them archived');
    expect(backlogLine(diag({ items: 1, archived: 0, noTeam: 0 }))).toBe('1 backlog item');
    expect(backlogLine(diag({ items: 2, archived: 2, noTeam: 0 }))).toBe('2 backlog items, all archived');
    expect(backlogLine(diag({ items: 0, archived: 0, noTeam: 3 }))).toBe('No backlog items');
    expect(backlogLine(diag())).toBe('');
    expect(noTeamLine(0)).toBe('');
    expect(noTeamLine(1)).toContain('1 backlog item is meant for no team');
  });

  it('shows each team its count and once the items of no team; nothing for a core that does not say', async () => {
    const counts: Record<string, DataDiagnosticsAnswer['backlog']> = { tm1: { items: 3, archived: 1, noTeam: 2 }, tm2: { items: 0, archived: 0, noTeam: 2 } };
    const api = (known: boolean) => ({
      call: async (m: string, p: { teamId: string }) => { if (m === 'teams.dataDiagnostics') return { ...diag(known ? counts[p.teamId] : undefined), teamId: p.teamId }; throw new Error('not asked here'); },
      onEvent: () => () => {}, pickFolder: async () => null, pickSaveFile: async () => null,
    }) as unknown as YawbleApi;
    const w = mount(ExportTeamDialog, { props: { teams, selected: ['tm1'], api: api(true) }, attachTo: document.body });
    wrappers.push(w);
    await flushPromises();
    const $ = (t: string) => document.querySelectorAll(`[data-test=${t}]`);
    expect($('export-backlog-tm1')[0].textContent).toBe('3 backlog items, 1 of them archived');
    expect($('export-backlog-tm2')[0].textContent).toBe('No backlog items');
    expect($('export-no-team')).toHaveLength(1);
    expect($('export-no-team')[0].textContent).toContain('2 backlog items are meant for no team');
    w.unmount();
    wrappers = [];
    const old = mount(ExportTeamDialog, { props: { teams, selected: ['tm1'], api: api(false) }, attachTo: document.body });
    wrappers.push(old);
    await flushPromises();
    expect($('export-no-team')).toHaveLength(0);
    expect($('export-backlog-tm1')).toHaveLength(0);
  });
});
