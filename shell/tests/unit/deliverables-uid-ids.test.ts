// @vitest-environment happy-dom
// The Deliverables page with the core's shapes: a team is its uid, a deliverable is "ENG-D12". The page opens at an
// identifier, filters by uid, keeps both in the hash and the saved filter, and drops an old integer instead of showing nothing.
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { enableAutoUnmount, flushPromises, mount } from '@vue/test-utils';
import DeliverablesView from '../../src/renderer/src/deliverables/DeliverablesView.vue';
import {
  deliverableIdentOf, DefaultFilters, formatHash, loadFilters, parseHash, saveFilters, StorageKey, teamUidOf, sortRows,
} from '../../src/renderer/src/deliverables/page';
import type { YawbleApi } from '../../src/shared/ipc';

const PAY = 'u7k2m9pq4x1c';
const BILL = 'u3f8d6zt0w5e';

function row(id: string, p: Record<string, unknown> = {}): any {
  return {
    id, title: `Deliverable ${id}`, owner: 'Manager', ownerId: 1, state: 'open', undeclared: false, busy: [], ending: null, startedAt: '2026-11-19T08:00:00Z',
    lastAt: '2026-11-19T09:00:00Z', messages: 3, endedAt: null, expiredAt: null, expiresAt: null, expiryWarning: null, question: null, time: null,
    team: 'payments', teamId: PAY, waitingFor: null, working: false, item: null, members: [], status: 'idle', ...p,
  };
}
const listed = [row('ENG-D30'), row('ENG-D31', { team: 'billing', teamId: BILL }), row('ENG-D32', { status: 'completed', state: 'completed', endedAt: '2026-11-19T09:30:00Z' })];
const old = row('ENG-D4', { title: 'An old one', status: 'completed', state: 'completed', endedAt: '2026-10-01T09:00:00Z' });

function fake() {
  const calls: { method: string; params: any }[] = [];
  const api = {
    call: async (method: string, params: any) => {
      calls.push({ method, params });
      if (method === 'deliverables.list') {
        return { deliverables: listed.filter((w) => params?.teamId === undefined || w.teamId === params.teamId), counts: { all: 3, open: 2, needsYou: 0, done: 1, closed: 0, completedToday: 0 }, truncated: false, backlog: true, now: '' };
      }
      if (method === 'deliverables.get') {
        const w = [...listed, old].find((x) => x.id === params.deliverable);
        if (!w) throw Object.assign(new Error(`there is no deliverable ${params.deliverable}`), { code: 'no_such_deliverable' });
        return { deliverable: w, cards: [], messages: [], spec: null, backlog: true };
      }
      return {};
    },
  } as unknown as YawbleApi;
  return { api, calls, lists: () => calls.filter((c) => c.method === 'deliverables.list').map((c) => c.params), gets: () => calls.filter((c) => c.method === 'deliverables.get').map((c) => c.params.deliverable) };
}
async function page(f: ReturnType<typeof fake>, request?: Record<string, unknown>) {
  const props: Record<string, unknown> = { teams: [{ id: PAY, name: 'payments' }, { id: BILL, name: 'billing' }], api: f.api, pollMs: 600_000 };
  if (request) props.request = { ...request, seq: 1 };
  const w = mount(DeliverablesView, { props: props as any, attachTo: document.body });
  for (let i = 0; i < 6; i++) await flushPromises();
  return w;
}
const rowIds = (w: Awaited<ReturnType<typeof page>>) => w.findAll('[data-test=deliverables-row]').map((r) => r.attributes('data-wf'));
const selectedRows = (w: Awaited<ReturnType<typeof page>>) => w.findAll('[data-test=deliverables-row]').filter((r) => r.classes().includes('sel')).map((r) => r.attributes('data-wf'));

enableAutoUnmount(afterEach);
beforeEach(() => { localStorage.clear(); history.replaceState(null, '', '/'); });

describe('the page.ts filters with uids and identifiers', () => {
  it('reads a team uid and a deliverable identifier; an old integer is none', () => {
    expect(teamUidOf(PAY)).toBe(PAY);
    expect(teamUidOf('3')).toBeNull();
    expect(teamUidOf(3)).toBeNull();
    expect(teamUidOf('-1')).toBeNull();
    expect(teamUidOf('')).toBeNull();
    expect(deliverableIdentOf('ENG-D12')).toBe('ENG-D12');
    expect(deliverableIdentOf('eng-d12')).toBe('ENG-D12');
    expect(deliverableIdentOf('12')).toBeNull();
    expect(deliverableIdentOf('ENG-3')).toBeNull(); // a card
    expect(deliverableIdentOf('ENG-S7')).toBeNull(); // a script run
    expect(deliverableIdentOf(12)).toBeNull();
  });

  it('the hash keeps t=<uid> and sel=ENG-D12 and reads them back', () => {
    const f = { teamId: PAY, q: '', chip: 'all' as const, sort: { key: 'default' as const, desc: false } };
    const h = formatHash(f, 'ENG-D12');
    expect(h).toBe(`#deliverables?t=${PAY}&s=all&sel=ENG-D12`);
    expect(parseHash(h)).toEqual({ teamId: PAY, chip: 'all', selected: 'ENG-D12' });
  });

  it('an old integer t= or sel= in a hash is dropped, not kept as a filter', () => {
    expect(parseHash('#deliverables?t=3&sel=12')).toEqual({ teamId: null, selected: null });
  });

  it('the saved filter keeps a uid; an integer saved before the change reads as every team', () => {
    saveFilters({ ...DefaultFilters, teamId: BILL, chip: 'all' });
    expect(loadFilters().teamId).toBe(BILL);
    localStorage.setItem(StorageKey, JSON.stringify({ teamId: 3, q: 'x', chip: 'done', sort: { key: 'team', desc: true } }));
    expect(loadFilters()).toEqual({ teamId: null, q: 'x', chip: 'done', sort: { key: 'team', desc: true } });
  });

  it('sorts identifiers by their number', () => {
    const rows = [row('ENG-D9'), row('ENG-D100'), row('ENG-D12')];
    expect(sortRows(rows, { key: 'id', desc: false }).map((w) => w.id)).toEqual(['ENG-D9', 'ENG-D12', 'ENG-D100']);
    expect(sortRows(rows, { key: 'default', desc: false }).map((w) => w.id)).toEqual(['ENG-D100', 'ENG-D12', 'ENG-D9']);
  });
});

describe('the Deliverables page with uid teams and identifier deliverables', () => {
  it('opens at "ENG-D32" from a team tile or a Monitor node: selected, its pane open, the team the filter, All', async () => {
    const f = fake();
    const w = await page(f, { teamId: PAY, deliverable: 'ENG-D32' });
    expect(selectedRows(w)).toEqual(['ENG-D32']);
    expect(w.get('[data-test=deliverable-pane]').attributes('data-id')).toBe('ENG-D32');
    expect((w.get('[data-test=deliverables-team-filter]').element as HTMLSelectElement).value).toBe(PAY);
    expect(w.get('[data-test=deliverables-chip-all]').attributes('aria-selected')).toBe('true');
    expect(f.lists().at(-1)).toMatchObject({ teamId: PAY, state: 'all' });
    expect(w.find('[data-test=deliverables-not-found]').exists()).toBe(false);
    expect(location.hash).toBe(`#deliverables?t=${PAY}&s=all&sel=ENG-D32`);
  });

  it('an old one outside the rows is read with deliverables.get by its identifier', async () => {
    const f = fake();
    const w = await page(f, { teamId: null, deliverable: 'ENG-D4' });
    expect(f.gets()).toContain('ENG-D4');
    expect(rowIds(w)).toContain('ENG-D4');
    expect(selectedRows(w)).toEqual(['ENG-D4']);
  });

  it('one the core does not know is named by its identifier and opens no pane', async () => {
    const w = await page(fake(), { teamId: null, deliverable: 'ENG-D999' });
    expect(w.get('[data-test=deliverables-not-found]').text()).toContain('ENG-D999');
    expect(w.find('[data-test=deliverable-pane]').exists()).toBe(false);
  });

  it('the team filter picks a uid: the list is asked for it, only its rows show, the hash keeps it', async () => {
    const f = fake();
    const w = await page(f);
    await w.get('[data-test=deliverables-team-filter]').setValue(BILL);
    await flushPromises();
    expect(f.lists().at(-1)?.teamId).toBe(BILL);
    expect(rowIds(w)).toEqual(['ENG-D31']);
    expect(location.hash).toBe(`#deliverables?t=${BILL}`);
    await w.get('[data-test=deliverables-team-filter]').setValue('');
    await flushPromises();
    expect('teamId' in f.lists().at(-1)).toBe(false);
  });

  it('opens from a hash with t=<uid>&sel=ENG-D31', async () => {
    history.replaceState(null, '', `/#deliverables?t=${BILL}&s=all&sel=ENG-D31`);
    const f = fake();
    const w = await page(f);
    expect(f.lists().at(-1)).toMatchObject({ teamId: BILL, state: 'all' });
    expect(w.get('[data-test=deliverable-pane]').attributes('data-id')).toBe('ENG-D31');
  });

  it('a hash or saved filter from before the change (integers) opens the page with every team, never empty', async () => {
    history.replaceState(null, '', '/#deliverables?t=1&s=all&sel=12');
    localStorage.setItem(StorageKey, JSON.stringify({ teamId: 2, q: '', chip: 'all', sort: { key: 'default', desc: false } }));
    const f = fake();
    const w = await page(f);
    expect('teamId' in f.lists().at(-1)).toBe(false);
    expect(rowIds(w)).toHaveLength(3);
    expect(w.find('[data-test=deliverable-pane]').exists()).toBe(false);
    expect(w.find('[data-test=deliverables-not-found]').exists()).toBe(false);
  });

  it('a saved uid filter is applied on the next open', async () => {
    saveFilters({ ...DefaultFilters, teamId: BILL, chip: 'all' });
    const f = fake();
    const w = await page(f);
    expect(f.lists().at(-1)).toMatchObject({ teamId: BILL });
    expect(rowIds(w)).toEqual(['ENG-D31']);
  });

  it('a caller that still passes an integer team shows every team rather than an empty page', async () => {
    const f = fake();
    const w = await page(f, { teamId: 1, deliverable: 'ENG-D30' });
    expect('teamId' in f.lists().at(-1)).toBe(false);
    expect(selectedRows(w)).toEqual(['ENG-D30']);
  });
});
