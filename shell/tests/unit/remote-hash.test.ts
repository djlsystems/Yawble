// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import App from '../../src/renderer/src/App.vue';
import { parseRemoteHash } from '../../src/renderer/src/remoteHash';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import { screensLoaded } from './screens-loaded';
import type { YawbleApi } from '../../src/shared/ipc';

describe('parseRemoteHash (the remote view opened from the org dashboard)', () => {
  it('#deliverable={identifier} asks for that deliverable, its team still to be found; an old integer is dropped', () => {
    expect(parseRemoteHash('#deliverable=ENG-D413')).toEqual({ kind: 'deliverable', deliverable: 'ENG-D413', team: null });
    expect(parseRemoteHash('#deliverable=413')).toBeNull();
  });

  it('#team={uid} asks for that team; an old integer is dropped', () => {
    expect(parseRemoteHash('#team=tm-3')).toEqual({ kind: 'team', team: 'tm-3' });
    expect(parseRemoteHash('#team=3')).toBeNull();
  });

  it('#teamName={name} asks for that team by its name, URL-decoded; a uid wins over a name', () => {
    expect(parseRemoteHash('#teamName=Engineering')).toEqual({ kind: 'teamName', name: 'Engineering' });
    expect(parseRemoteHash('#teamname=DJL%20Websites%20System')).toEqual({ kind: 'teamName', name: 'DJL Websites System' });
    expect(parseRemoteHash('#teamName=a%26b')).toEqual({ kind: 'teamName', name: 'a&b' });
    expect(parseRemoteHash('#team=tm-3&teamName=web')).toEqual({ kind: 'team', team: 'tm-3' });
    // An old integer team is dropped, the name still opens the team.
    expect(parseRemoteHash('#team=3&teamName=web')).toEqual({ kind: 'teamName', name: 'web' });
    for (const h of ['#teamName=', '#teamName=%20', '#teamName=%E0%A4%A', `#teamName=${'x'.repeat(201)}`]) expect(parseRemoteHash(h)).toBeNull();
  });

  it('both: the deliverable wins and the team is its hint, in either order', () => {
    expect(parseRemoteHash('#deliverable=ENG-D413&team=tm-3')).toEqual({ kind: 'deliverable', deliverable: 'ENG-D413', team: 'tm-3' });
    expect(parseRemoteHash('#team=tm-3&deliverable=ENG-D413')).toEqual({ kind: 'deliverable', deliverable: 'ENG-D413', team: 'tm-3' });
    // An old integer team hint is dropped; the deliverable still opens.
    expect(parseRemoteHash('#deliverable=ENG-D413&team=3')).toEqual({ kind: 'deliverable', deliverable: 'ENG-D413', team: null });
  });

  it('both, with a bad deliverable id: the team alone', () => {
    expect(parseRemoteHash('#deliverable=a%20b&team=tm-3')).toEqual({ kind: 'team', team: 'tm-3' });
    expect(parseRemoteHash('#deliverable=413&team=tm-3')).toEqual({ kind: 'team', team: 'tm-3' });
  });

  it('neither: no hash, an empty one, or other keys', () => {
    for (const h of ['', '#', '#view=board', '#foo=1&bar=2']) expect(parseRemoteHash(h)).toBeNull();
  });

  it('garbage ids are ignored, not opened', () => {
    for (const h of ['#deliverable=', '#deliverable=0', '#deliverable=-4', '#deliverable=1.5', '#deliverable=1e3', '#deliverable=12%20abc', '#deliverable=%3Cb%3E',
      '#deliverable=99999999999999999999', '#team=%31', '#team=7', '#=5', '#deliverable', '#<script>', '#deliverable=ENG-D413=1', `#deliverable=${'x'.repeat(65)}`])
      expect(parseRemoteHash(h)).toBeNull();
  });

  it('#terminal/N is left to main.ts (an agent\'s terminal window), whatever follows', () => {
    expect(parseRemoteHash('#terminal/7')).toBeNull();
    expect(parseRemoteHash('#terminal/7&deliverable=ENG-D413')).toBeNull();
  });

  it('takes the first of a repeated key, case and spaces aside, and works without the #', () => {
    expect(parseRemoteHash('#team=tm-3&team=tm-9')).toEqual({ kind: 'team', team: 'tm-3' });
    expect(parseRemoteHash('#Deliverable= ENG-D413 ')).toEqual({ kind: 'deliverable', deliverable: 'ENG-D413', team: null });
    expect(parseRemoteHash('team=tm-3')).toEqual({ kind: 'team', team: 'tm-3' });
  });
});

// ---- the remote view itself: App mounted as remote.html would, with the hash set ----

// Teams are named by uid ("tm-2"), deliverables by identifier ("ENG-D413"); the fake keeps their numbers to build the rows.
const D = (n: number) => `ENG-D${n}`;
const dNo = (id: string) => Number(id.replace('ENG-D', ''));
const U = (n: number) => `tm-${n}`;
const uNo = (uid: string) => Number(uid.replace('tm-', ''));

const wf = (n: number) => ({ id: D(n), title: `Work ${n}`, owner: 'Manager', state: 'open', undeclared: false, busy: [], ending: null, startedAt: '', lastAt: '2026-11-16T10:00:00Z', messages: 2 });
const teams = [
  { id: U(1), name: 'payments', repoPath: null, members: 2, running: 0, queued: 0 },
  { id: U(2), name: 'web', repoPath: null, members: 2, running: 0, queued: 0 },
  { id: U(3), name: 'busy', repoPath: null, members: 2, running: 0, queued: 0 },
  { id: U(4), name: 'huge', repoPath: null, members: 2, running: 0, queued: 0 },
];
// Newest first, as core lists them. busy: 120 deliverables (1120 newest ... 1001), so 1030 is the 91st newest.
// huge: 250 (2250 ... 2001), so 2030 is the 221st newest, past core's most (200).
const newestFirst = (top: number, n: number) => Array.from({ length: n }, (_, i) => top - i);
const deliverablesOf: Record<number, number[]> = { 1: [10, 11], 2: [413, 20], 3: newestFirst(1120, 120), 4: newestFirst(2250, 250) };
const calls: { method: string; p: any }[] = [];
const teamOf = (n: number) => Number(Object.keys(deliverablesOf).find((t) => deliverablesOf[Number(t)]!.includes(n)) ?? 0);
/** A Deliverables page row (deliverables.list / deliverables.get) for a deliverable of the fake. */
const pageRow = (n: number) => {
  const t = teams.find((x) => uNo(x.id) === teamOf(n))!;
  return { ...wf(n), ownerId: 1, endedAt: null, expiredAt: null, expiresAt: null, expiryWarning: null, question: null, time: null, team: t.name, teamId: t.id,
    waitingFor: null, working: false, item: null, members: [], status: 'idle' };
};
/** The page's list: each team's newest 50 only, so an older deliverable is not among its rows. */
const listed = (teamId?: string) => Object.entries(deliverablesOf).filter(([t]) => teamId === undefined || U(Number(t)) === teamId)
  .flatMap(([, ids]) => ids.slice(0, 50)).map(pageRow);

function remoteApi(): YawbleApi {
  return {
    remote: true,
    getInfo: async () => { throw new Error('no'); },
    getAvailableBackends: async () => [],
    call: async (method: string, p?: any) => {
      calls.push({ method, p });
      switch (method) {
        case 'app.overview': return { slots: { running: 0, limit: 8, queued: 0 }, teams } as any;
        case 'bus.deliverables': {
          // Core's limit: default 30, clamped to 1..200 (BusEngine.DeliverablesAsync).
          return (deliverablesOf[uNo(p.teamId)] ?? []).slice(0, Math.min(Math.max(p.limit ?? 30, 1), 200)).map(wf) as any;
        }
        case 'deliverables.list': {
          const rows = listed(p?.teamId);
          return { deliverables: rows, counts: { all: rows.length, open: rows.length, needsYou: 0, done: 0, closed: 0, completedToday: 0 }, truncated: true, backlog: true, now: '' } as any;
        }
        case 'deliverables.get': {
          const n = dNo(String(p.deliverable));
          if (!teamOf(n)) throw Object.assign(new Error(`there is no deliverable ${p.deliverable}`), { code: 'no_such_deliverable' });
          return { deliverable: pageRow(n), cards: [], messages: [], spec: null, backlog: true } as any;
        }
        case 'monitor.messages': return { end: 0, messages: [] } as any;
        case 'monitor.steps': return { end: 0, pending: false, steps: [] } as any;
        default: return [] as any;
      }
    },
    onEvent: () => () => {},
    openTerminal: async () => {},
  } as unknown as YawbleApi;
}

/** Waits for the place the link opens; the Deliverables page is loaded when first opened (App.vue's async component). */
async function settle(w: VueWrapper, page: boolean) {
  for (let i = 0; i < 8; i++) await flushPromises();
  if (page) await vi.waitFor(() => expect(w.find('[data-test=deliverables-view]').exists()).toBe(true));
  for (let i = 0; i < 8; i++) await flushPromises();
}
async function open(hash: string, opts: { readOnly?: boolean; page?: boolean } = {}) {
  window.location.hash = hash;
  applyRemoteAccess(opts.readOnly ? 'read' : 'full');
  await screensLoaded();
  const w = mount(App, { props: { api: remoteApi(), pollMs: 60_000 }, attachTo: document.body });
  await settle(w, opts.page ?? true);
  return w;
}
const teamFilter = (w: VueWrapper) => (w.get('[data-test=deliverables-team-filter]').element as HTMLSelectElement).value;
const selectedRows = (w: VueWrapper) => w.findAll('[data-test=deliverables-row]').filter((e) => e.classes().includes('sel')).map((e) => e.attributes('data-wf'));
const pane = (w: VueWrapper) => w.find('[data-test=deliverable-pane]');

describe('the remote view opens where the link says', () => {
  beforeEach(() => { localStorage.clear(); sessionStorage.clear(); document.body.innerHTML = ''; calls.length = 0; });
  afterEach(() => { window.location.hash = ''; applyRemoteAccess('full'); });

  it('#deliverable=ENG-D413 opens the Deliverables page at it: its team (web) the filter, selected, its pane open, no dialog', async () => {
    const w = await open('#deliverable=ENG-D413');
    expect(teamFilter(w)).toBe('tm-2');
    expect(selectedRows(w)).toEqual(['ENG-D413']);
    expect(pane(w).attributes('data-id')).toBe('ENG-D413');
    expect(document.querySelector('[aria-modal="true"]')).toBeNull();
    expect(w.find('[data-test=deliverables-not-found]').exists()).toBe(false);
    w.unmount();
  });

  it('a read-only Visitor can still open it', async () => {
    const w = await open('#deliverable=ENG-D413', { readOnly: true });
    expect(document.documentElement.dataset.remoteAccess).toBe('read');
    expect(pane(w).attributes('data-id')).toBe('ENG-D413');
    w.unmount();
  });

  it('#team=tm-1 opens that team', async () => {
    const w = await open('#team=tm-1', { page: false });
    expect(document.title).toContain('payments');
    expect(w.find('[data-test=deliverables-view]').exists()).toBe(false);
    w.unmount();
  });

  it('#teamName=web opens that team (the cloud dashboard knows teams by name)', async () => {
    const w = await open('#teamName=web', { page: false });
    expect(document.title).toContain('web');
    w.unmount();
  });

  it('an unknown team, an old integer link or garbage leaves the start page, with no error', async () => {
    for (const h of ['#team=tm-42', '#team=1', '#deliverable=413', '#teamName=nobody', '#deliverable=x y']) {
      const w = await open(h, { page: false });
      expect(w.find('[data-test=concierge-hero]').exists()).toBe(true);
      expect(w.find('[data-test=deliverables-view]').exists()).toBe(false);
      expect(w.find('.error').exists()).toBe(false);
      w.unmount();
    }
  });

  it('a deliverable older than the page\'s rows (the 91st newest of 120) is read by itself and opens with its pane', async () => {
    const w = await open('#deliverable=ENG-D1030');
    expect(teamFilter(w)).toBe('tm-3');
    expect(pane(w).attributes('data-id')).toBe('ENG-D1030');
    expect(selectedRows(w)).toEqual(['ENG-D1030']);
    expect(calls.some((c) => c.method === 'deliverables.get' && c.p.deliverable === 'ENG-D1030')).toBe(true);
    expect(calls.some((c) => c.method === 'bus.deliverables')).toBe(false); // no hunt through each team's newest
    w.unmount();
  });

  it('one past every team\'s newest 200 opens too (the core knows it)', async () => {
    const w = await open('#deliverable=ENG-D2030');
    expect(teamFilter(w)).toBe('tm-4');
    expect(pane(w).attributes('data-id')).toBe('ENG-D2030');
    w.unmount();
  });

  it('a deliverable the core does not know: the page says it was not found, no pane; Dismiss hides it', async () => {
    const w = await open('#deliverable=ENG-D999');
    expect(w.get('[data-test=deliverables-not-found]').text()).toContain('Deliverable ENG-D999 was not found');
    expect(pane(w).exists()).toBe(false);
    expect(selectedRows(w)).toEqual([]);
    expect(teamFilter(w)).toBe('');
    expect(w.find('.error').exists()).toBe(false);
    await w.get('[data-test=deliverables-not-found-dismiss]').trigger('click');
    expect(w.find('[data-test=deliverables-not-found]').exists()).toBe(false);
    w.unmount();
  });

  it('unknown, with a known team as the hint: that team is the filter, with the note', async () => {
    const w = await open('#deliverable=ENG-D999&team=tm-4');
    expect(teamFilter(w)).toBe('tm-4');
    expect(w.get('[data-test=deliverables-not-found]').text()).toContain('Deliverable ENG-D999 was not found');
    expect(pane(w).exists()).toBe(false);
    w.unmount();
  });

  it('a later change of the hash opens the new place', async () => {
    const w = await open('', { page: false });
    expect(w.find('[data-test=concierge-hero]').exists()).toBe(true);
    window.location.hash = '#deliverable=ENG-D11';
    window.dispatchEvent(new HashChangeEvent('hashchange'));
    await settle(w, true);
    expect(teamFilter(w)).toBe('tm-1');
    expect(pane(w).attributes('data-id')).toBe('ENG-D11');
    w.unmount();
  });
});
