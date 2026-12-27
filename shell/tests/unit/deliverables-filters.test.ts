// @vitest-environment happy-dom
// The Deliverables page's filters, the team and status drop-downs and the text box, against a FAKE core that filters as the core
// does: what a text finds (TEXTS, the list of examples), what each filter applies to, how long it is remembered, what an
// old stored filter or address does, and the ways into the page.
import { enableAutoUnmount, flushPromises, mount } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { DeliverableRow, DeliverableRowStatus, TeamSummary } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import DeliverablesView from '../../src/renderer/src/deliverables/DeliverablesView.vue';
import { DefaultFilters, matchesText, saveFilters, statusChoiceOf, StatusChoices, StatusLooks, StorageKey } from '../../src/renderer/src/deliverables/page';

const row = (id: string, p: Partial<DeliverableRow> = {}) => ({
  id, title: `Deliverable ${id}`, owner: 'Manager', ownerId: 1, state: 'open', status: 'idle', undeclared: false, busy: [], ending: null, startedAt: '2026-11-19T08:00:00Z',
  lastAt: '2026-11-19T09:00:00Z', messages: 1, endedAt: null, expiredAt: null, expiresAt: null, question: null, time: null, team: 'payments', teamId: 'tm1', waitingFor: null,
  working: false, item: null, members: [], goal: null, ...p,
}) as unknown as DeliverableRow;

// ---- the text rules, as examples: every word must be found, each in any of the fields, in any order and any case ----
const REFUNDS = row('ENG-D12', {
  title: 'Partial refunds', team: 'Payments Web', owner: 'Manager',
  item: { label: 'B006', title: 'Refund a part of an order', archived: false }, members: [{ id: 2, name: 'DeveloperAda', state: 'running' }] as DeliverableRow['members'],
});
const TEXTS: [text: string, found: boolean, why: string][] = [
  ['', true, 'no text filters nothing'],
  ['   ', true, 'spaces only are no text'],
  ['refunds', true, 'a word of the title'],
  ['REFUNDS', true, 'upper or lower case'],
  ['fund', true, 'a part of a word'],
  ['refunds partial', true, 'the words in any order'],
  ['  partial   refunds  ', true, 'extra spaces'],
  ['eng-d12', true, 'the number as written, any case'],
  ['12', true, 'the number alone'],
  ['b006', true, 'the backlog item'],
  ['order', true, "the backlog item's title"],
  ['payments', true, 'the team'],
  ['ada', true, 'a member'],
  ['manager', true, 'the owner'],
  ['ada b006 web', true, 'each word in another field'],
  ['refunds checkout', false, 'one word is found nowhere'],
  ['running', false, 'the status is not searched'],
  ['b007', false, 'another item'],
];

// ---- the page ----
const ROWS = [
  row('ENG-D1', { title: 'Refund model', lastAt: '2026-11-19T09:10:00Z', goal: { id: 4, name: 'Launch' } }),
  row('ENG-D2', { title: 'Done long ago', state: 'completed', status: 'completed', lastAt: '2026-11-19T09:40:00Z', endedAt: '2026-11-19T09:40:00Z' }),
  row('ENG-D3', { title: 'Which limit?', status: 'needs-you', question: 'ENG-M3', lastAt: '2026-11-19T09:05:00Z' }),
  row('ENG-D4', { title: 'Refund export', team: 'web', teamId: 'tm2', state: 'expired', status: 'expired', lastAt: '2026-11-19T09:20:00Z', endedAt: '2026-11-19T08:00:00Z' }),
  row('ENG-D5', { title: 'Buttons', team: 'web', teamId: 'tm3', state: 'closed', status: 'closed', lastAt: '2026-11-19T09:30:00Z', endedAt: '2026-11-19T09:30:00Z' }),
];
const ALL_NEWEST_FIRST = ['ENG-D2', 'ENG-D5', 'ENG-D4', 'ENG-D1', 'ENG-D3'];
const RETRO = row('ENG-D6', { title: 'Look back', state: 'completed', status: 'completed', endedAt: '2026-11-19T09:50:00Z', retroOf: 'ENG-D2' });
/** Two of the teams have the same name. */
const TEAMS = [{ id: 'tm1', name: 'payments', running: 1 }, { id: 'tm2', name: 'web', running: 2 }, { id: 'tm3', name: 'web', running: 4 }] as TeamSummary[];

function fake() {
  const lists: any[] = [], series: any[] = [];
  const api = { call: async (method: string, p: any) => {
    if (method === 'deliverables.list') {
      lists.push(p);
      const kept = ROWS.filter((w) => (!p.teamId || w.teamId === p.teamId) && matchesText(w, p.q ?? '') && (!p.goal || (p.goal === 'none' ? !w.goal : w.goal?.id === p.goal)));
      return { deliverables: kept, counts: { all: kept.length, open: kept.filter((w) => w.state === 'open').length, retros: 1 }, truncated: false, backlog: true, now: '' };
    }
    if (method === 'deliverables.get') return { deliverable: [...ROWS, RETRO].find((w) => w.id === p.deliverable), cards: [], messages: [], spec: null, backlog: true };
    if (method === 'goals.list') return { goals: [{ id: 4, name: 'Launch' }] };
    if (method === 'stats.workSeries') series.push(p);
    if (method === 'stats.workSeries') return { buckets: [{ start: '2026-11-19T00:00:00Z', deliverables: { open: 0, completed: 1, closed: 0 }, agentMs: 0, scriptMs: 0 }] };
    return {};
  } } as unknown as YawbleApi;
  return { api, lists, series };
}
let seq = 0;
async function page(request?: Record<string, unknown>, f = fake()) {
  const w = mount(DeliverablesView, { props: { teams: TEAMS, api: f.api, pollMs: 600_000, ...(request ? { request: { ...request, seq: ++seq } } : {}) } as any, attachTo: document.body });
  for (let i = 0; i < 4; i++) await flushPromises();
  return w;
}
type Page = Awaited<ReturnType<typeof page>>;
const ids = (w: Page) => w.findAll('[data-test=deliverables-row]').map((r) => r.attributes('data-wf'));
const team = (w: Page) => (w.get('[data-test=deliverables-team-filter]').element as HTMLSelectElement).value;
const status = (w: Page) => (w.get('[data-test=deliverables-status-filter]').element as HTMLSelectElement).value;
const text = (w: Page) => (w.get('[data-test=deliverables-search]').element as HTMLInputElement).value;
const tile = (w: Page, t: string) => w.get(`[data-test=tile-${t}] .n`).text();
const has = (w: Page, t: string) => w.find(`[data-test=${t}]`).exists();
const pick = async (w: Page, id: string) => { await w.get('[data-test=deliverables-team-filter]').setValue(id); await flushPromises(); };
const pickStatus = async (w: Page, id: string) => { await w.get('[data-test=deliverables-status-filter]').setValue(id); await flushPromises(); };
const type = async (w: Page, q: string) => { await w.get('[data-test=deliverables-search]').setValue(q); await new Promise((r) => setTimeout(r, 220)); await flushPromises(); };
const goal = { id: 4, name: 'Launch' };

enableAutoUnmount(afterEach);
beforeEach(() => { saveFilters(DefaultFilters); localStorage.clear(); history.replaceState(null, '', '/'); });

describe('the text box finds', () => {
  for (const [q, found, why] of TEXTS) it(`${JSON.stringify(q)}: ${found ? 'found' : 'not found'} (${why})`, () => { expect(matchesText(REFUNDS, q)).toBe(found); });
});

describe('the status drop-down', () => {
  const WORDS: [status: DeliverableRowStatus, word: string][] = [
    ['needs-you', 'Needs you'], ['running', 'Running'], ['waiting', 'Waiting'], ['idle', 'Idle'], ['stopped', 'Stopped'],
    ['completed', 'Completed'], ['closed', 'Closed'], ['expired', 'Expired'],
  ];
  it('puts every status under its own choice, the word its row shows; a status it does not know is under the word its row shows', () => {
    for (const [s, word] of WORDS) {
      expect(statusChoiceOf(row('ENG-D1', { status: s })), s).toBe(s);
      expect(StatusChoices.find((c) => c.id === s)?.label, s).toBe(word);
      expect(StatusLooks[s].label, s).toBe(word);
    }
    // A row that needs the person while a run is on it is under Needs you, as its row says.
    expect(statusChoiceOf(row('ENG-D1', { status: 'needs-you', working: true }))).toBe('needs-you');
    expect(statusChoiceOf(row('ENG-D1', { status: 'new-one' as DeliverableRowStatus }))).toBe('idle');
    expect(statusChoiceOf(row('ENG-D1', { status: 'new-one' as DeliverableRowStatus, state: 'closed' }))).toBe('closed');
  });

  it('always offers the same choices in the same order, the first being All statuses', async () => {
    const w = await page(); // no row is running or waiting
    expect(w.get('[data-test=deliverables-status-filter]').attributes('aria-label')).toBe('Status');
    expect(w.findAll('[data-test=deliverables-status-filter] option').map((o) => o.text()))
      .toEqual(['All statuses', 'Needs you', 'Running', 'Waiting', 'Idle', 'Stopped', 'Completed', 'Closed', 'Expired']);
    expect(status(w)).toBe('');
  });

  it('filters the list only: the tiles, the chart and both questions stay as they are', async () => {
    const f = fake();
    const w = await page(undefined, f);
    const rest = () => [tile(w, 'teams'), tile(w, 'agents'), tile(w, 'deliverables'), w.get('[data-test=deliverables-work-chart]').html()];
    const before = rest();
    const asked = [f.lists.length, f.series.length];
    const want: [string, string[]][] = [['running', []], ['waiting', []], ['needs-you', ['ENG-D3']], ['idle', ['ENG-D1']], ['stopped', []], ['completed', ['ENG-D2']], ['closed', ['ENG-D5']], ['expired', ['ENG-D4']], ['', ALL_NEWEST_FIRST]];
    for (const [s, rows] of want) {
      await pickStatus(w, s);
      expect(ids(w), s).toEqual(rows);
      expect(rest(), s).toEqual(before);
    }
    expect([f.lists.length, f.series.length]).toEqual(asked);
    await pickStatus(w, 'closed');
    await pick(w, 'tm3'); // another question, asked without the status
    expect(ids(w)).toEqual(['ENG-D5']);
    expect(f.lists.at(-1).state).toBe('all');
    expect(f.series.at(-1).filter).toEqual({ teamId: 'tm3', state: 'all' });
  });

  it('Clear filters shows for it and clears it; no match gives the same line and link', async () => {
    const w = await page();
    await pickStatus(w, 'completed');
    await w.get('[data-test=deliverables-clear]').trigger('click');
    await flushPromises();
    expect([status(w), ids(w), has(w, 'deliverables-clear')]).toEqual(['', ALL_NEWEST_FIRST, false]);
    await pickStatus(w, 'running');
    expect(w.get('[data-test=deliverables-empty]').text()).toBe('No deliverables that match Clear filters');
    await w.get('[data-test=deliverables-empty-clear]').trigger('click');
    await flushPromises();
    expect([status(w), ids(w)]).toEqual(['', ALL_NEWEST_FIRST]);
  });

  it('is kept between two visits of the page, in neither the address nor the storage; a fresh start begins without it', async () => {
    const w = await page();
    await pickStatus(w, 'expired');
    expect(location.hash).toBe('#deliverables');
    w.unmount();
    expect(localStorage.getItem(StorageKey)).not.toContain('expired');
    const v = await page();
    expect([status(v), ids(v)]).toEqual(['expired', ['ENG-D4']]);
    vi.resetModules(); // a new window reads the page's files anew
    const fresh = await import('../../src/renderer/src/deliverables/page');
    expect(fresh.loadFilters().status).toBeNull();
  });

  it('is cleared when the page is opened at one deliverable or for a goal', async () => {
    for (const request of [{ deliverable: 'ENG-D1' }, { goal }]) {
      saveFilters({ ...DefaultFilters, status: 'closed' });
      const w = await page(request);
      expect(status(w)).toBe('');
      expect(ids(w)).toContain('ENG-D1');
      w.unmount();
    }
  });
});

describe('the filters', () => {
  it('stand in this order between the chart and the list; every deliverable shows, the newest activity first', async () => {
    const f = fake();
    const w = await page(undefined, f);
    const html = w.html();
    const order = ['deliverables-tiles', 'deliverables-work-chart', 'deliverables-team-filter', 'deliverables-status-filter', 'deliverables-search', 'deliverables-table'].map((t) => html.indexOf(`data-test="${t}"`));
    expect(order.every((x) => x > 0)).toBe(true);
    expect([...order].sort((a, b) => a - b)).toEqual(order);
    expect(w.findAll('[data-test=deliverables-team-filter] option')[0].text()).toBe('All teams');
    expect(w.get('[data-test=deliverables-search]').attributes('placeholder')).toBe('Filter: id, title, item, team, member');
    expect(ids(w)).toEqual(ALL_NEWEST_FIRST);
    expect(f.lists.at(-1).state).toBe('all');
    expect('retros' in f.lists.at(-1)).toBe(false);
    for (const gone of ['deliverables-chips', 'deliverables-retros', 'deliverables-summary', 'deliverables-sparkline']) expect(has(w, gone), gone).toBe(false);
  });

  it('a team applies to all three tiles and the list; of two teams with one name, the one picked', async () => {
    const w = await page();
    expect([tile(w, 'teams'), tile(w, 'agents'), tile(w, 'deliverables')]).toEqual(['3', '7', '2 / 1']);
    expect(w.findAll('[data-test=deliverables-team-filter] option').map((o) => o.text())).toEqual(['All teams', 'payments', 'web', 'web']);
    await pick(w, 'tm3');
    expect(ids(w)).toEqual(['ENG-D5']);
    expect([tile(w, 'teams'), tile(w, 'agents'), tile(w, 'deliverables')]).toEqual(['1', '4', '0 / 1']);
    await pick(w, 'tm2');
    expect(ids(w)).toEqual(['ENG-D4']);
    expect(tile(w, 'agents')).toBe('2');
  });

  it('a text, and a goal, apply to the deliverables tile and the list, not to teams and agents', async () => {
    const w = await page();
    await type(w, 'refund');
    expect(ids(w)).toEqual(['ENG-D4', 'ENG-D1']);
    expect([tile(w, 'teams'), tile(w, 'agents'), tile(w, 'deliverables')]).toEqual(['3', '7', '1 / 1']);
    const v = await page({ goal });
    expect([tile(v, 'teams'), tile(v, 'agents'), tile(v, 'deliverables')]).toEqual(['3', '7', '1 / 1']);
  });

  it('Clear filters shows only while a team, a text or a goal is on, and clears all three; on a phone in the same words', async () => {
    vi.stubGlobal('matchMedia', (q: string) => ({ matches: q.includes('max-width'), media: q, addEventListener() {}, removeEventListener() {} }));
    try {
      const w = await page();
      expect(has(w, 'deliverables-clear')).toBe(false);
      await type(w, '   ');
      expect(has(w, 'deliverables-clear')).toBe(false);
      await type(w, 'refund');
      expect(has(w, 'deliverables-clear')).toBe(true);
      await type(w, '');
      expect(has(w, 'deliverables-clear')).toBe(false);
      const v = await page({ goal });
      expect(has(v, 'deliverables-clear')).toBe(true);
      await pick(v, 'tm1');
      await type(v, 'model');
      expect(v.get('[data-test=deliverables-clear]').text()).toBe('Clear filters');
      await v.get('[data-test=deliverables-clear]').trigger('click');
      await flushPromises();
      expect([team(v), text(v), has(v, 'deliverables-goal-chip'), has(v, 'deliverables-clear')]).toEqual(['', '', false, false]);
    } finally { vi.unstubAllGlobals(); }
  });

  it('no match: the line and the same link, which brings every row back', async () => {
    const w = await page();
    await type(w, 'zzz');
    expect(w.get('[data-test=deliverables-empty]').text()).toBe('No deliverables that match Clear filters');
    expect(has(w, 'deliverables-empty-backlog')).toBe(false);
    await w.get('[data-test=deliverables-empty-clear]').trigger('click');
    await new Promise((r) => setTimeout(r, 220));
    await flushPromises();
    expect(ids(w)).toHaveLength(5);
  });
});

describe('what is remembered', () => {
  it('the team and the text stay between two visits of the page, in no storage; the sort is stored', async () => {
    const w = await page();
    await pick(w, 'tm1');
    await type(w, 'refund');
    await w.get('[data-test=deliverables-sort-title]').trigger('click');
    w.unmount();
    expect(JSON.parse(localStorage.getItem(StorageKey)!)).toEqual({ sort: { key: 'title', desc: false } });
    const v = await page();
    expect([team(v), text(v), ids(v)]).toEqual(['tm1', 'refund', ['ENG-D1']]);
  });

  it('a fresh start begins with All teams and no text, in the stored sort', async () => {
    saveFilters({ ...DefaultFilters, teamId: 'tm1', q: 'refund', sort: { key: 'title', desc: true } });
    vi.resetModules(); // a new window reads the page's files anew
    const fresh = await import('../../src/renderer/src/deliverables/page');
    expect(fresh.loadFilters()).toEqual({ teamId: null, status: null, q: '', sort: { key: 'title', desc: true } });
  });

  it('a chip, team and text stored by an earlier version, and an old s= in the address, hide nothing', async () => {
    localStorage.setItem(StorageKey, JSON.stringify({ teamId: 'tm2', q: 'zzz', chip: 'done', status: 'closed', sort: { key: 'default', desc: false } }));
    history.replaceState(null, '', '/#deliverables?s=needs-you');
    const f = fake();
    const w = await page(undefined, f);
    expect(ids(w)).toEqual(ALL_NEWEST_FIRST);
    expect([team(w), status(w), text(w), f.lists.at(-1).state]).toEqual(['', '', '', 'all']);
    expect(location.hash).toBe('#deliverables');
  });

  it('t and q in the address are read, and written as they change', async () => {
    history.replaceState(null, '', '/#deliverables?t=tm1&q=refund&s=done');
    const w = await page();
    expect([team(w), text(w), ids(w)]).toEqual(['tm1', 'refund', ['ENG-D1']]);
    expect(location.hash).toBe('#deliverables?t=tm1&q=refund');
    await pick(w, 'tm2');
    await type(w, 'export');
    expect(location.hash).toBe('#deliverables?t=tm2&q=export');
  });
});

describe('opened from another page', () => {
  it('for a team: the drop-down shows it, with no label', async () => {
    const w = await page({ teamId: 'tm3' });
    expect([team(w), ids(w), has(w, 'deliverables-goal-chip')]).toEqual(['tm3', ['ENG-D5'], false]);
  });

  it('for a goal, and for no goal: its label beside the filters, whose x clears it; the kept team and text go', async () => {
    saveFilters({ ...DefaultFilters, teamId: 'tm2', q: 'zzz' });
    const w = await page({ goal });
    expect([team(w), text(w), ids(w)]).toEqual(['', '', ['ENG-D1']]);
    expect(w.get('[data-test=deliverables-filters] [data-test=deliverables-goal-chip]').text()).toContain('Goal: Launch');
    await w.get('[data-test=deliverables-goal-chip-clear]').trigger('click');
    await flushPromises();
    expect(ids(w)).toHaveLength(5);
    expect(ids(await page({ goal: { id: 'none', name: 'Unassigned' } }))).toEqual(['ENG-D2', 'ENG-D5', 'ENG-D4', 'ENG-D3']);
  });

  it('for one deliverable, whatever its state: its pane and its row, though another team and a text were kept', async () => {
    for (const w of ROWS) {
      saveFilters({ ...DefaultFilters, teamId: w.teamId === 'tm2' ? 'tm1' : 'tm2', q: 'zzz' });
      const v = await page({ deliverable: w.id });
      expect(v.get('[data-test=deliverable-pane]').attributes('data-id'), w.id).toBe(w.id);
      expect(ids(v), w.id).toEqual(ALL_NEWEST_FIRST);
      expect(text(v)).toBe('');
      v.unmount();
    }
  });

  it('for a retrospective, which the list leaves out: its pane and its row', async () => {
    const w = await page({ teamId: 'tm1', deliverable: 'ENG-D6' });
    expect(w.get('[data-test=deliverable-pane]').attributes('data-id')).toBe('ENG-D6');
    expect(ids(w)).toContain('ENG-D6');
    expect(w.get('[data-wf="ENG-D6"] [data-test=deliverables-retro-tag]').text()).toBe('Retro of ENG-D2');
  });
});
