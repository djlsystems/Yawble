// @vitest-environment happy-dom
import { asLoose } from './loose-call';
import { enableAutoUnmount, flushPromises, mount } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type {
  ItemTime, DeliverableCounts, DeliverableDetail, DeliverableRow, DeliverablesListAnswer, TeamSummary,
} from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import DeliverablesView from '../../src/renderer/src/deliverables/DeliverablesView.vue';
import {
  backlogRequest, DefaultFilters, formatHash, highlight, inChip, loadFilters, matchesText, nextSort, parseHash, saveFilters, sortRows, statusTip,
  StorageKey, summaryLine, timeBar, deliverablesRequest,
} from '../../src/renderer/src/deliverables/page';
import { closeTimeline, timelineTarget } from '../../src/renderer/src/timeline/time';
import { confirmState } from '../../src/renderer/src/confirm';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';

// The Deliverables page against a FAKE core answering the core's deliverables contract:
// the filters (team, text with highlight, chips with counts), the hash and localStorage, the default order and the column
// sorts, the ticking elapsed time and its time bar, the Timeline link, the item link, the pane (spec, cards, activity,
// time), the actions (asked first, none for a Visitor) and reduced motion. Fakes only.

const PAY = 'a1b2c3d4e5f6' as unknown as number; // team uids: the shared types still say number
const BILL = 'b7c8d9e0f1a2' as unknown as number;
const NOW = Date.parse('2026-11-19T10:00:00Z');
const iso = (minAgo: number) => new Date(NOW - minAgo * 60_000).toISOString();
function time(ms: number, open: boolean, breakdown: [string, number][] = [['agent-working', ms]]): ItemTime {
  return { createdAt: iso(ms / 60_000), startedAt: null, endedAt: open ? null : iso(1), endedHow: open ? null : 'completed', open, overallMs: ms, rebuilt: false,
    breakdown: breakdown.map(([category, m]) => ({ category, ms: m })) as ItemTime['breakdown'] };
}
function row(p: Partial<DeliverableRow> & Pick<DeliverableRow, 'id' | 'status'>): DeliverableRow {
  const ended = ['completed', 'closed', 'expired'].includes(p.status);
  return {
    title: `Deliverable ${p.id}`, owner: 'Manager', ownerId: 1, state: ended ? (p.status as DeliverableRow['state']) : 'open', undeclared: false, busy: [], ending: null,
    startedAt: iso(120), lastAt: iso(5), messages: 3, endedAt: ended ? iso(30) : null, expiredAt: null, expiresAt: null, question: null,
    time: time(3_600_000, !ended), team: 'payments', teamId: PAY, waitingFor: null, working: p.status === 'running', item: null, members: [], ...p,
  };
}
const rows: DeliverableRow[] = [
  row({ id: 'ENG-D10', status: 'completed', title: 'Refund model', endedAt: iso(60), lastAt: iso(60) }),
  row({ id: 'ENG-D11', status: 'running', title: 'Partial refunds', item: { label: 'B006', title: 'Partial refunds', archived: false }, members: [{ id: 2, name: 'DeveloperAda', state: 'running' }],
    time: time(5_400_000, true, [['agent-working', 3_600_000], ['stalled', 600_000], ['idle', 1_200_000]]) }),
  row({ id: 'ENG-D12', status: 'needs-you', title: 'Refund limits', question: 3, lastAt: iso(50) }),
  row({ id: 'ENG-D13', status: 'idle', title: 'Old export', team: 'billing', teamId: BILL, expiresAt: new Date(NOW + 5 * 3_600_000).toISOString(), lastAt: iso(500),
    item: { label: 'B005', title: 'Old export', archived: true } }),
  row({ id: 'ENG-D14', status: 'closed', title: 'Abandoned idea', endedAt: iso(10), lastAt: iso(10) }),
];
const counts: DeliverableCounts = { all: 5, open: 3, needsYou: 1, done: 1, closed: 1, running: 1, waiting: 0, idle: 1, stopped: 0, completed: 1, expired: 0, completedToday: 1 };
const detail = (w: DeliverableRow): DeliverableDetail => ({
  deliverable: w,
  cards: [
    { id: 476, title: 'Deliverables core', lane: 'in-progress', member: 'DeveloperTomas', status: 'running', time: time(600_000, true) },
    { id: 477, title: 'Deliverables shell', lane: 'todo', member: null, status: 'queued', time: time(60_000, true) },
  ],
  messages: [
    { seq: 9, at: iso(1), kind: 'progress', from: 'DeveloperAda', member: 'DeveloperAda', text: 'Writing the page' },
    { seq: 8, at: iso(9), kind: 'instruction', from: 'person', member: 'Manager', text: 'Build it' },
  ],
  spec: '**Why:** deliverables are what the teams do.\n\n' + Array.from({ length: 12 }, (_, i) => `- line ${i}`).join('\n'),
  backlog: true,
});

interface Fake { api: YawbleApi; calls: { method: string; params: any }[]; backlog: boolean; list: DeliverableRow[] }
function fake(): Fake {
  const f: Fake = { calls: [], backlog: true, list: rows, api: null as unknown as YawbleApi };
  f.api = {
    call: async (method: string, params: any) => {
      f.calls.push({ method, params });
      if (method === 'board.card') return { id: params.id, team: 'payments', teamId: PAY, member: null, item: null, title: 'Deliverables core', body: '', status: 'running', lane: 'in-progress', placed: false, awaitingManager: false, deliverable: 'ENG-D11', createdAt: iso(10), updatedAt: iso(5), trailCount: 0, trail: [] };
      if (method === 'deliverables.list') return { deliverables: f.list, counts: f.list.length ? counts : { ...counts, all: 0, open: 0, needsYou: 0, done: 0, closed: 0 }, truncated: false, backlog: f.backlog, now: new Date(NOW).toISOString() } satisfies DeliverablesListAnswer;
      if (method === 'deliverables.get') return { ...detail(f.list.find((w) => w.id === params.deliverable)!), backlog: f.backlog, ...(f.backlog ? {} : { spec: null }) };
      return {};
    },
  } as unknown as YawbleApi;
  return f;
}
async function page(f = fake(), props: Record<string, unknown> = {}) {
  const w = mount(DeliverablesView, { props: { teams: [{ id: PAY, name: 'payments' }, { id: BILL, name: 'billing' }] as TeamSummary[], api: f.api, pollMs: 600_000, ...props }, attachTo: document.body });
  await flushPromises();
  return w;
}
const ids = (w: Awaited<ReturnType<typeof page>>) => w.findAll('[data-test=deliverables-row]').map((r) => r.attributes('data-wf'));
/** This computer's zone: deliverables.list is asked for its local day's "completed today". */
const ZONE = Intl.DateTimeFormat().resolvedOptions().timeZone;
const lastList = (f: Fake) => [...f.calls].reverse().find((c) => c.method === 'deliverables.list')!.params;

enableAutoUnmount(afterEach);
beforeEach(() => {
  localStorage.clear();
  history.replaceState(null, '', '/');
  vi.spyOn(Date, 'now').mockReturnValue(NOW);
});
afterEach(() => {
  vi.restoreAllMocks();
  vi.useRealTimers();
  applyRemoteAccess('full');
  closeTimeline();
  confirmState.value?.resolve(false);
  backlogRequest.value = null;
  deliverablesRequest.value = null;
  document.body.innerHTML = '';
});

describe('the pure parts (page.ts)', () => {
  it('chips: Open is every open one; Needs you, Done and Closed/Expired by status', () => {
    expect(rows.filter((w) => inChip(w, 'open')).map((w) => w.id)).toEqual(['ENG-D11', 'ENG-D12', 'ENG-D13']);
    expect(rows.filter((w) => inChip(w, 'needs-you')).map((w) => w.id)).toEqual(['ENG-D12']);
    expect(rows.filter((w) => inChip(w, 'done')).map((w) => w.id)).toEqual(['ENG-D10']);
    expect(rows.filter((w) => inChip(w, 'closed')).map((w) => w.id)).toEqual(['ENG-D14']);
    expect(rows.filter((w) => inChip(w, 'all'))).toHaveLength(5);
  });

  it('text: every word must match one field (id, title, item, team, member); the matches are highlighted', () => {
    expect(rows.filter((w) => matchesText(w, 'b006 ada')).map((w) => w.id)).toEqual(['ENG-D11']);
    expect(rows.filter((w) => matchesText(w, 'ENG-D13')).map((w) => w.id)).toEqual(['ENG-D13']);
    expect(rows.filter((w) => matchesText(w, 'billing')).map((w) => w.id)).toEqual(['ENG-D13']);
    expect(rows.filter((w) => matchesText(w, 'refund nothing')).map((w) => w.id)).toEqual([]);
    expect(highlight('Partial refunds', 'REF ial')).toEqual([{ text: 'Part', hit: false }, { text: 'ial', hit: true }, { text: ' ', hit: false }, { text: 'ref', hit: true }, { text: 'unds', hit: false }]);
    expect(highlight('abc', '')).toEqual([{ text: 'abc', hit: false }]);
  });

  it('the default order: needs you, running, other open, then ended ones newest end first', () => {
    expect(sortRows(rows, { key: 'default', desc: false }).map((w) => w.id)).toEqual(['ENG-D12', 'ENG-D11', 'ENG-D13', 'ENG-D14', 'ENG-D10']);
  });

  it('column sorts, and a header click flips the direction', () => {
    expect(sortRows(rows, { key: 'id', desc: false }).map((w) => w.id)).toEqual(['ENG-D10', 'ENG-D11', 'ENG-D12', 'ENG-D13', 'ENG-D14']);
    expect(sortRows(rows, { key: 'title', desc: false }).map((w) => w.id)).toEqual(['ENG-D14', 'ENG-D13', 'ENG-D11', 'ENG-D12', 'ENG-D10']);
    expect(sortRows(rows, { key: 'elapsed', desc: true })[0].id).toBe('ENG-D11');
    expect(sortRows(rows, { key: 'status', desc: false }).map((w) => w.status)).toEqual(['needs-you', 'running', 'idle', 'completed', 'closed']);
    expect(sortRows(rows, { key: 'item', desc: false }).slice(0, 2).map((w) => w.id)).toEqual(['ENG-D13', 'ENG-D11']);
    expect(nextSort({ key: 'default', desc: false }, 'title')).toEqual({ key: 'title', desc: false });
    expect(nextSort({ key: 'title', desc: false }, 'title')).toEqual({ key: 'title', desc: true });
    expect(nextSort({ key: 'title', desc: false }, 'last')).toEqual({ key: 'last', desc: true });
  });

  it('the time bar has one segment per category with time, in the breakdown order, shares adding to 100', () => {
    const segs = timeBar(rows[1].time);
    expect(segs.map((s) => [s.category, s.label, s.ms])).toEqual([['agent-working', 'Agent working', 3_600_000], ['stalled', 'Stalled', 600_000], ['idle', 'Idle', 1_200_000]]);
    expect(segs.map((s) => s.pct)).toEqual([67, 11, 22]);
    expect(segs[0].color).toBe('var(--tl-agent-working)');
    expect(timeBar(null)).toEqual([]);
  });

  it('the hash keeps the filters and the selection, never with keys the remote hash reads', () => {
    const f = { teamId: String(PAY), q: 'b006 ada', chip: 'needs-you' as const, sort: { key: 'last' as const, desc: true } };
    const h = formatHash(f, 'ENG-D12');
    expect(h).toBe(`#deliverables?t=${PAY}&q=b006+ada&s=needs-you&o=last.desc&sel=ENG-D12`);
    expect(h).not.toMatch(/[?&](team|deliverable)=/);
    expect(parseHash(h)).toEqual({ ...f, selected: 'ENG-D12' });
    expect(formatHash(DefaultFilters, null)).toBe('#deliverables');
    expect(parseHash('#deliverable=10')).toBeNull();
    expect(parseHash('#deliverables?s=bogus&t=-1')).toEqual({ teamId: null });
  });

  it('localStorage remembers the filters; anything broken reads as the defaults', () => {
    const f = { teamId: String(BILL), q: 'x', chip: 'done' as const, sort: { key: 'team' as const, desc: true } };
    saveFilters(f);
    expect(loadFilters()).toEqual(f);
    localStorage.setItem(StorageKey, '{nope');
    expect(loadFilters()).toEqual(DefaultFilters);
  });

  it('the summary line and the idle tooltip with its expiry countdown', () => {
    expect(summaryLine(counts)).toBe('3 open · 1 needs you · 1 completed today');
    expect(statusTip(rows[3], NOW)).toBe('Open, nobody is working it. Expires in 5h 0m if nothing happens in it');
    expect(statusTip({ ...rows[3], status: 'waiting', waitingFor: 'lease' }, NOW)).toBe('Waiting for the heavy-work lease');
  });
});

describe('the Deliverables page', () => {
  it('opens on the Open chip (default order), with the chips counted and the summary line', async () => {
    const f = fake();
    const w = await page(f);
    expect(lastList(f)).toEqual({ state: 'open', limit: 500, tz: ZONE });
    expect(ids(w)).toEqual(['ENG-D12', 'ENG-D11', 'ENG-D13']);
    expect(w.get('[data-test=deliverables-chip-open]').text()).toContain('3');
    expect(w.get('[data-test=deliverables-chip-needs-you]').text()).toContain('1');
    expect(w.get('[data-test=deliverables-chip-all]').text()).toContain('5');
    expect(w.get('[data-test=deliverables-summary]').text()).toContain('3 open · 1 needs you · 1 completed today');
    expect(w.findAll('[data-test=deliverables-status]').map((s) => s.text())).toEqual(['Needs you', 'Running', 'Idle']);
    w.unmount();
  });

  it('a chip asks the core with that state and shows its rows; the choice is in the hash and remembered', async () => {
    const f = fake();
    const w = await page(f);
    await w.get('[data-test=deliverables-chip-all]').trigger('click');
    await flushPromises();
    expect(lastList(f).state).toBe('all');
    expect(ids(w)).toEqual(['ENG-D12', 'ENG-D11', 'ENG-D13', 'ENG-D14', 'ENG-D10']);
    expect(location.hash).toBe('#deliverables?s=all');
    expect(JSON.parse(localStorage.getItem(StorageKey)!).chip).toBe('all');
    w.unmount();
    expect(location.hash).toBe(''); // the hash goes with the page
  });

  it('the team filter asks for that team only', async () => {
    const f = fake();
    const w = await page(f);
    await w.get('[data-test=deliverables-team-filter]').setValue(BILL);
    await flushPromises();
    expect(lastList(f).teamId).toBe(BILL);
    expect(ids(w)).toEqual(['ENG-D13']);
    expect(location.hash).toBe(`#deliverables?t=${BILL}`);
    w.unmount();
  });

  it('typing filters at once with the matches highlighted, then asks the core with q', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
    const f = fake();
    const w = mount(DeliverablesView, { props: { teams: [], api: f.api, pollMs: 600_000 }, attachTo: document.body });
    await flushPromisesFake();
    await w.get('[data-test=deliverables-search]').setValue('refund');
    expect(ids(w)).toEqual(['ENG-D12', 'ENG-D11']);
    expect(w.findAll('[data-test=deliverables-hit]').map((m) => m.text())).toEqual(['Refund', 'refund']);
    expect(f.calls.filter((c) => c.method === 'deliverables.list' && c.params.q)).toEqual([]);
    vi.advanceTimersByTime(250);
    await flushPromisesFake();
    expect(lastList(f).q).toBe('refund');
    w.unmount();
  });

  it('opens with the filters a #deliverables hash names', async () => {
    history.replaceState(null, '', `/#deliverables?t=${PAY}&s=all`);
    const f = fake();
    const w = await page(f);
    expect(lastList(f)).toEqual({ teamId: PAY, state: 'all', limit: 500, tz: ZONE });
    expect(ids(w)).not.toContain('ENG-D13'); // the other team's row
    w.unmount();
  });

  it('a request opens it at a deliverable: its team, All and that deliverable selected', async () => {
    const f = fake();
    const w = await page(f, { request: { teamId: PAY, deliverable: 'ENG-D14', seq: 1 } });
    expect(lastList(f)).toEqual({ teamId: PAY, state: 'all', limit: 500, tz: ZONE });
    expect(w.get('[data-test=deliverable-pane]').attributes('data-id')).toBe('ENG-D14');
    w.unmount();
  });

  it('a header click sorts by that column, again the other way', async () => {
    const w = await page();
    await w.get('[data-test=deliverables-sort-title]').trigger('click');
    expect(ids(w)).toEqual(['ENG-D13', 'ENG-D11', 'ENG-D12']);
    await w.get('[data-test=deliverables-sort-title]').trigger('click');
    expect(ids(w)).toEqual(['ENG-D12', 'ENG-D11', 'ENG-D13']);
    expect(w.get('[data-test=deliverables-sort-title]').attributes('aria-sort')).toBe('descending');
    w.unmount();
  });

  it('the elapsed time of an open deliverable ticks on the shared 1 s timer; an ended one stands still', async () => {
    vi.restoreAllMocks();
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval', 'Date'], now: NOW });
    const f = fake();
    f.list = rows;
    const w = mount(DeliverablesView, { props: { teams: [], api: f.api, pollMs: 600_000 }, attachTo: document.body });
    await flushPromisesFake();
    await w.get('[data-test=deliverables-chip-all]').trigger('click');
    await flushPromisesFake();
    const value = (id: string) => w.get(`[data-wf="${id}"] [data-test=overall-time-value]`).text();
    expect(value('ENG-D11')).toBe('1h 30m 00s');
    expect(value('ENG-D10')).toBe('1h 00m 00s');
    vi.advanceTimersByTime(3000);
    await flushPromisesFake();
    expect(value('ENG-D11')).toBe('1h 30m 03s');
    expect(value('ENG-D10')).toBe('1h 00m 00s');
    w.unmount();
  });

  it("the time bar's segments match the breakdown, each named on hover", async () => {
    const w = await page();
    const segs = w.findAll('[data-wf="ENG-D11"] [data-test=deliverable-time-seg]');
    expect(segs.map((s) => s.attributes('data-category'))).toEqual(['agent-working', 'stalled', 'idle']);
    expect(segs[1].attributes('title')).toBe('Stalled: 10m (11%)');
    expect(w.get('[data-wf="ENG-D11"] [data-test=deliverable-time-bar]').attributes('title')).toContain('Agent working 1h (67%)');
    w.unmount();
  });

  it('the elapsed link and the timeline icon both open the Timeline dialog for the deliverable', async () => {
    const w = await page();
    await w.get('[data-wf="ENG-D11"] [data-test=overall-time]').trigger('click');
    expect(timelineTarget.value).toMatchObject({ kind: 'deliverable', id: 'ENG-D11', team: 'payments' });
    closeTimeline();
    await w.get('[data-wf="ENG-D13"] [data-test=deliverables-timeline]').trigger('click');
    expect(timelineTarget.value).toMatchObject({ kind: 'deliverable', id: 'ENG-D13', team: 'billing' });
    expect(w.find('[data-test=deliverable-pane]').exists()).toBe(false); // the row was not opened by it
    w.unmount();
  });

  it('the item link opens the Backlog at the item (an archived one in the archive); "—" without one', async () => {
    const w = await page();
    await w.get('[data-wf="ENG-D11"] [data-test=deliverable-item-link]').trigger('click');
    expect(backlogRequest.value).toMatchObject({ label: 'B006', archived: false });
    await w.get('[data-wf="ENG-D13"] [data-test=deliverable-item-link]').trigger('click');
    expect(backlogRequest.value).toMatchObject({ label: 'B005', archived: true });
    expect(w.find('[data-wf="ENG-D12"] [data-test=deliverable-item-none]').text()).toBe('—');
    w.unmount();
  });

  it('when the session may not read the backlog the label is plain text and the pane has no spec', async () => {
    const f = fake();
    f.backlog = false;
    const w = await page(f);
    expect(w.find('[data-wf="ENG-D11"] [data-test=deliverable-item-link]').exists()).toBe(false);
    expect(w.get('[data-wf="ENG-D11"] [data-test=deliverable-item-text]').text()).toBe('B006');
    await w.get('[data-wf="ENG-D11"]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=deliverable-pane-spec]').exists()).toBe(false);
    expect(w.find('[data-test=deliverable-pane-cards]').exists()).toBe(true);
    w.unmount();
  });

  it('a row opens the pane: header, spec (collapsed, Show all), cards by lane, activity newest first, time', async () => {
    const f = fake();
    const w = await page(f);
    await w.get('[data-wf="ENG-D11"]').trigger('click');
    await flushPromises();
    expect(f.calls.find((c) => c.method === 'deliverables.get')!.params).toEqual({ deliverable: 'ENG-D11' });
    const pane = w.get('[data-test=deliverable-pane]');
    expect(pane.get('[data-test=deliverable-pane-title]').text()).toBe('Partial refunds');
    expect(pane.get('[data-test=deliverable-pane-status]').text()).toBe('Running');
    expect(pane.get('[data-test=deliverable-pane-spec] .md').html()).toContain('<strong>Why:</strong>');
    expect(pane.get('[data-test=deliverable-pane-spec] .md').classes()).toContain('collapsed');
    await pane.get('[data-test=deliverable-pane-spec-toggle]').trigger('click');
    expect(pane.get('[data-test=deliverable-pane-spec] .md').classes()).not.toContain('collapsed');
    // cards by lane: To Do before In Progress
    expect(pane.findAll('[data-test=deliverable-pane-card]').map((c) => c.attributes('data-id'))).toEqual(['477', '476']);
    expect(pane.findAll('[data-test=deliverable-pane-message]').map((m) => m.attributes('data-kind'))).toEqual(['progress', 'instruction']);
    expect(pane.findAll('[data-test=deliverable-pane-message]')[1].text()).toContain('You');
    expect(pane.findAll('[data-test=deliverable-pane-breakdown-row]')).toHaveLength(3);
    await pane.get('[data-test=deliverable-pane-timeline]').trigger('click');
    expect(timelineTarget.value).toMatchObject({ kind: 'deliverable', id: 'ENG-D11' });
    // a card opens in the board's card panel
    await pane.get('[data-test=deliverable-pane-card][data-id="476"]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=card-panel]').exists()).toBe(true);
    w.unmount();
  });

  it('actions ask first in the app\'s confirm dialog: Cancel calls nothing, OK calls with the row\'s team', async () => {
    const f = fake();
    const w = await page(f);
    await w.get('[data-wf="ENG-D13"]').trigger('click');
    await flushPromises();
    // idle, nobody on it, will expire: Nudge, Extend and Close; nothing runs, so no Stop
    expect(w.find('[data-test=deliverable-pane-nudge]').exists()).toBe(true);
    expect(w.find('[data-test=deliverable-pane-extend]').exists()).toBe(true);
    expect(w.find('[data-test=deliverable-pane-stop]').exists()).toBe(false);
    await w.get('[data-test=deliverable-pane-nudge]').trigger('click');
    expect(confirmState.value?.message).toContain('Nudge #ENG-D13');
    confirmState.value!.resolve(false);
    await flushPromises();
    expect(f.calls.map((c) => c.method)).not.toContain('bus.nudgeDeliverable');
    await w.get('[data-test=deliverable-pane-close-wf]').trigger('click');
    expect(confirmState.value).toMatchObject({ okLabel: 'Close it', danger: true });
    confirmState.value!.resolve(true);
    await flushPromises();
    expect(f.calls.find((c) => c.method === 'bus.closeDeliverable')!.params).toEqual({ teamId: BILL, deliverable: 'ENG-D13' });
    w.unmount();
  });

  it('a running deliverable offers Stop (not Nudge)', async () => {
    const w = await page();
    await w.get('[data-wf="ENG-D11"]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=deliverable-pane-stop]').exists()).toBe(true);
    expect(w.find('[data-test=deliverable-pane-nudge]').exists()).toBe(false);
    w.unmount();
  });

  it('a Visitor sees no actions at all', async () => {
    applyRemoteAccess('read');
    const w = await page();
    await w.get('[data-wf="ENG-D13"]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=deliverable-pane]').exists()).toBe(true);
    expect(w.find('[data-test=deliverable-pane-actions]').exists()).toBe(false);
    w.unmount();
  });

  it('a working deliverable\'s icon is animated, and not under prefers-reduced-motion', async () => {
    let w = await page();
    expect(w.get('[data-wf="ENG-D11"] [data-test=deliverable-status-icon]').attributes('data-animated')).toBe('true');
    expect(w.get('[data-wf="ENG-D13"] [data-test=deliverable-status-icon]').attributes('data-animated')).toBe('false');
    w.unmount();
    vi.stubGlobal('matchMedia', (q: string) => ({ matches: q.includes('reduced-motion'), media: q, addEventListener() {}, removeEventListener() {} }));
    try {
      w = await page();
      expect(w.get('[data-wf="ENG-D11"] [data-test=deliverable-status-icon]').attributes('data-animated')).toBe('false');
      w.unmount();
    } finally { vi.unstubAllGlobals(); }
  });

  it('the keyboard: down and up move the selection, Enter opens the pane, Esc closes it', async () => {
    const w = await page();
    const key = (k: string) => window.dispatchEvent(new KeyboardEvent('keydown', { key: k, bubbles: true, cancelable: true }));
    key('ArrowDown');
    await flushPromises();
    expect(w.get('[data-wf="ENG-D12"]').classes()).toContain('cur');
    key('ArrowDown');
    await flushPromises();
    expect(w.get('[data-wf="ENG-D11"]').classes()).toContain('cur');
    key('ArrowUp'); key('ArrowDown');
    await flushPromises();
    expect(w.find('[data-test=deliverable-pane]').exists()).toBe(false);
    key('Enter');
    await flushPromises();
    expect(w.get('[data-test=deliverable-pane]').attributes('data-id')).toBe('ENG-D11');
    key('Escape');
    await flushPromises();
    expect(w.find('[data-test=deliverable-pane]').exists()).toBe(false);
    w.unmount();
  });

  it('retrospectives are left out until the Retrospectives toggle asks for them; each says what it looks back on', async () => {
    const f = fake();
    const retro = row({ id: 'ENG-D15', status: 'completed', title: 'Deliverable 10 is complete: do its retrospective', retroOf: 'ENG-D10', endedAt: iso(2), lastAt: iso(2) });
    const inner = f.api.call;
    f.api = { call: async (method: string, params: any) => {
      const a = await (inner as any)(method, params);
      if (method !== 'deliverables.list') return a;
      return { ...a, deliverables: params.retros ? [retro, ...rows] : rows, counts: { ...counts, retros: 1 } };
    } } as unknown as YawbleApi;
    const w = await page(f);
    await w.get('[data-test=deliverables-chip-all]').trigger('click');
    await flushPromises();
    expect(lastList(f).retros).toBeUndefined();
    expect(ids(w)).not.toContain('ENG-D15');
    expect(w.get('[data-test=deliverables-retros-count]').text()).toBe('1');

    await w.get('[data-test=deliverables-retros-toggle]').setValue(true);
    await flushPromises();
    expect(lastList(f).retros).toBe(true);
    expect(ids(w)).toContain('ENG-D15');
    const tag = w.findAll('[data-test=deliverables-row]').find((r) => r.attributes('data-wf') === 'ENG-D15')!.get('[data-test=deliverables-retro-tag]');
    expect(tag.text()).toBe('Retro of ENG-D10');
    expect(w.findAll('[data-test=deliverables-retro-tag]')).toHaveLength(1);

    await w.get('[data-test=deliverables-retros-toggle]').setValue(false);
    await flushPromises();
    expect(ids(w)).not.toContain('ENG-D15');
    w.unmount();
  });

  it('no retrospectives (or an older core): no toggle', async () => {
    const w = await page();
    expect(w.find('[data-test=deliverables-retros]').exists()).toBe(false);
    w.unmount();
  });

  it('nothing open: a friendly empty state with a button to the Backlog', async () => {
    const f = fake();
    f.list = [];
    const w = await page(f);
    expect(w.get('[data-test=deliverables-empty]').text()).toContain('All quiet');
    await w.get('[data-test=deliverables-empty-backlog]').trigger('click');
    expect(w.emitted('backlog')).toHaveLength(1);
    w.unmount();
  });

  it('asks the core only in the contract\'s words: deliverables.list {teamId?, q?, state?, limit?}, deliverables.get {deliverable}', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
    const f = fake();
    const w = mount(DeliverablesView, { props: { teams: [{ id: PAY, name: 'payments' }, { id: BILL, name: 'billing' }] as TeamSummary[], api: f.api, pollMs: 600_000 }, attachTo: document.body });
    await flushPromisesFake();
    for (const c of ['needs-you', 'done', 'closed', 'all', 'open']) { await w.get(`[data-test=deliverables-chip-${c}]`).trigger('click'); await flushPromisesFake(); }
    await w.get('[data-test=deliverables-team-filter]').setValue(BILL);
    await w.get('[data-test=deliverables-search]').setValue('  b006 ada ');
    vi.advanceTimersByTime(250);
    await flushPromisesFake();
    await w.get('[data-test=deliverables-team-filter]').setValue('');
    await w.get('[data-test=deliverables-chip-all]').trigger('click');
    await flushPromisesFake();
    await w.get('[data-wf="ENG-D11"]').trigger('click');
    await flushPromisesFake();
    const lists = f.calls.filter((c) => c.method === 'deliverables.list').map((c) => c.params);
    expect(lists.length).toBeGreaterThan(6);
    for (const p of lists) {
      expect(Object.keys(p).every((k) => ['teamId', 'q', 'state', 'limit', 'tz'].includes(k))).toBe(true);
      expect(p.tz).toBe(ZONE);
      expect(['all', 'open', 'needs-you', 'done', 'closed']).toContain(p.state);
      expect(Number.isInteger(p.limit) && p.limit >= 1 && p.limit <= 1000).toBe(true);
      if ('teamId' in p) expect(typeof p.teamId).toBe('string');
      if ('q' in p) expect(p.q).toBe(p.q.trim());
    }
    expect(lists.some((p) => p.teamId === BILL && p.q === 'b006 ada')).toBe(true);
    expect(f.calls.filter((c) => c.method === 'deliverables.get').map((c) => c.params)).toEqual([{ deliverable: 'ENG-D11' }]);
    w.unmount();
  });

  it('says when the core cut ended rows off (truncated)', async () => {
    const f = fake();
    const call = asLoose(f.api.call);
    f.api.call = (async (m: string, p: any) => (m === 'deliverables.list' ? { ...(await call(m, p)) as object, truncated: true } : call(m, p))) as YawbleApi['call'];
    const w = await page(f);
    expect(w.get('[data-test=deliverables-truncated]').text()).toContain('newest 500');
    w.unmount();
  });

  it('a team filter the core no longer knows (no_such_team) goes back to every team', async () => {
    history.replaceState(null, '', '/#deliverables?t=uid9x');
    const f = fake();
    const call = asLoose(f.api.call);
    f.api.call = (async (m: string, p: any) => {
      if (m === 'deliverables.list' && p.teamId === 'uid9x') { f.calls.push({ method: m, params: p }); throw Object.assign(new Error('no such team'), { code: 'no_such_team' }); }
      return call(m, p);
    }) as YawbleApi['call'];
    const w = await page(f);
    expect(lastList(f)).toEqual({ state: 'open', limit: 500, tz: ZONE });
    expect(ids(w)).toEqual(['ENG-D12', 'ENG-D11', 'ENG-D13']);
    expect(w.find('[data-test=deliverables-error]').exists()).toBe(false);
    w.unmount();
  });

  it('shows no tokens or cost anywhere', async () => {
    const w = await page();
    await w.get('[data-wf="ENG-D11"]').trigger('click');
    await flushPromises();
    expect(w.text()).not.toMatch(/token|cost|\$\d/i);
    w.unmount();
  });
});

/** flushPromises without setTimeout (faked in some tests). */
async function flushPromisesFake() { for (let i = 0; i < 10; i++) await Promise.resolve(); }
