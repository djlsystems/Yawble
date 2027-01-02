// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { needsYouToast } from '../../src/main/background';
import { NeedsYouNotice, ToastSlot, type ToastLike } from '../../src/main/toastHold';
import { AlertSound } from '../../src/renderer/src/alertSound';
import AlertBell from '../../src/renderer/src/components/AlertBell.vue';
import OutlookList from '../../src/renderer/src/components/OutlookList.vue';
import DeliverablePane from '../../src/renderer/src/deliverables/DeliverablePane.vue';
import { deliverablesRequest } from '../../src/renderer/src/deliverables/page';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import { alertKindSays, alertSays, canDismiss } from '../../src/renderer/src/teamAlerts';
import { closeTimeline, openTimeline, waitedSays } from '../../src/renderer/src/timeline/time';
import TimelineDialog from '../../src/renderer/src/timeline/TimelineDialog.vue';
import type { NeedsOutlook, OutlookLine, TeamAlert } from '../../src/shared/coreTypes';
import type { CoreEvent, YawbleApi } from '../../src/shared/ipc';
import { fakeCore } from './change-events-fake';
import { paneRow } from './deliverable-pane-fake';

// The list of one deliverable in its own view, the bell's one entry for it (approval-list), and how long it waited for
// the person. Fake cores only, with the core's field names.

const line = (over: Partial<OutlookLine>): OutlookLine => ({
  key: 'k', kind: 'other', what: 'Something', when: null, state: 'waiting', ask: null, since: null, cards: [], ...over,
});
const host = (id: number) => line({ key: `network-${id}`, kind: 'host', what: `Reach host ${id}`, ask: { kind: 'network', id } });
const later = line({ key: 'merge', kind: 'merge', what: 'Merge the branch', state: 'expected' });
const netAsk = (id: number) => ({ id, at: '2026-12-31T20:00:00Z', teamId: 'tm1', team: 'Site', member: 'Site/Ada', memberName: 'Ada', host: `host${id}.example.com`, reason: 'fetch', method: null, pathSample: null, count: 1, lastSeen: '', hint: null, deliverable: 'D1', state: 'pending', scope: null, decidedBy: null, decidedAt: null, plainHttp: false, choices: [] });

const outlook = (mine: OutlookLine[], o: { listed?: boolean; other?: OutlookLine[]; another?: OutlookLine[] } = {}): NeedsOutlook => ({
  at: '2026-12-31T21:00:00Z', waiting: 0, expected: 0, unlisted: 0,
  teams: [{ teamId: 'tm1', team: 'Site', other: o.other ?? [], deliverables: [
    { deliverable: 'D1', title: 'New front page', item: null, listed: o.listed ?? true, updatedAt: null, lines: mine },
    { deliverable: 'D2', title: 'Another', item: null, listed: true, updatedAt: null, lines: o.another ?? [] },
  ] }],
});

function fake(first: NeedsOutlook, over: Record<string, (p: any) => unknown> = {}) {
  const state = { outlook: first };
  const calls: { method: string; params: any }[] = [];
  const listeners = new Set<(e: CoreEvent) => void>();
  const row = paneRow({ id: 'D1', teamId: 'tm1', team: 'Site' });
  const answers: Record<string, (p: any) => unknown> = {
    'needs.outlook': () => structuredClone(state.outlook),
    'network.asks': () => [netAsk(3), netAsk(4), netAsk(9)],
    'deliverables.get': () => ({ deliverable: row, cards: [], messages: [], spec: null, backlog: true }),
    ...over,
  };
  const api = {
    call: async (method: string, params?: unknown) => {
      calls.push({ method, params });
      const answer = answers[method];
      if (!answer) throw new Error(`unknown method: ${method}`);
      return answer(params);
    },
    onEvent: (l: (e: CoreEvent) => void) => { listeners.add(l); return () => listeners.delete(l); },
  } as unknown as YawbleApi;
  const emit = (event: string) => { const e = { event, data: {} } as CoreEvent; listeners.forEach((l) => l(e)); };
  const count = (method: string) => calls.filter((c) => c.method === method).length;
  return { api, calls, state, emit, count, row };
}

const mounted: VueWrapper<any>[] = [];
afterEach(() => {
  for (const w of mounted.splice(0)) w.unmount();
  applyRemoteAccess('full');
  closeTimeline();
  deliverablesRequest.value = null;
  document.body.innerHTML = '';
  vi.useRealTimers();
});
async function settle() { for (let i = 0; i < 4; i++) await flushPromises(); }
async function pane(f: ReturnType<typeof fake>, over: Partial<ReturnType<typeof paneRow>> = {}) {
  const w = mount(DeliverablePane, { props: { row: { ...f.row, ...over }, api: f.api, pollMs: 600_000 }, attachTo: document.body });
  mounted.push(w);
  await settle();
  return w;
}

describe('the list in a deliverable\'s own view', () => {
  it('holds this deliverable\'s lines only, each answered there, and is answered by the same part', async () => {
    const f = fake(outlook([host(3), later], { other: [host(9)], another: [host(4)] }), {
      'network.answer': () => { f.state.outlook = outlook([later]); return { ok: true }; },
    });
    const w = await pane(f);
    expect(f.calls.find((c) => c.method === 'needs.outlook')!.params).toEqual({ teamId: 'tm1' });
    expect(w.findAll('[data-test=outlook-line]').map((l) => l.attributes('data-key'))).toEqual(['network-3', 'merge']);
    expect(w.get('[data-test=outlook-list] h4').text()).toBe('Needs from you');
    expect(w.get('[data-key="network-3"]').text()).toContain('host3.example.com');
    expect(w.get('[data-key="network-3"]').text()).not.toContain('New front page');
    expect(w.get('[data-key="merge"]').findAll('button, input')).toHaveLength(0);
    expect(f.count('app.overview')).toBe(0);
    await w.get('[data-key="network-3"] [data-test=network-asks] button').trigger('click');
    await settle();
    expect(f.calls.some((c) => c.method === 'network.answer')).toBe(true);
    expect(w.find('[data-key="network-3"]').exists()).toBe(false);
  });

  it('says nothing waits, or that no list was given; an ended one and an older core show no section', async () => {
    expect((await pane(fake(outlook([])))).get('[data-test=outlook-nothing]').text()).toBe('Nothing waits for you');
    const unlisted = await pane(fake(outlook([], { listed: false })));
    expect(unlisted.get('[data-test=outlook-unknown]').text()).toContain('gave no list');
    const done = paneRow({ id: 'D1', teamId: 'tm1', team: 'Site', status: 'completed' });
    const ended = fake(outlook([host(3)]), { 'deliverables.get': () => ({ deliverable: done, cards: [], messages: [], spec: null, backlog: true }) });
    expect((await pane(ended, done)).find('[data-test=outlook-list]').exists()).toBe(false);
    expect(ended.count('needs.outlook')).toBe(0);
    const older = await pane(fake(outlook([]), { 'needs.outlook': () => { throw new Error('unknown method'); } }));
    expect(older.find('[data-test=outlook-list]').exists()).toBe(false);
    expect(older.find('[data-test=outlook-error]').exists()).toBe(false);
  });

  it('a read-only view sees the lines without buttons', async () => {
    applyRemoteAccess('read');
    const w = await pane(fake(outlook([host(3)])));
    expect(w.get('[data-test=outlook-line]').findAll('button, input, select, textarea')).toHaveLength(0);
  });

  it('is read on a change event and never as time passes', async () => {
    vi.useFakeTimers();
    const f = fake(outlook([later]));
    const w = mount(OutlookList, { props: { api: f.api, teamId: 'tm1', deliverable: 'D1' } });
    mounted.push(w);
    await vi.advanceTimersByTimeAsync(120_000);
    expect(f.count('needs.outlook')).toBe(1);
    f.emit('overview.changed');
    await vi.advanceTimersByTimeAsync(0);
    expect(f.count('needs.outlook')).toBe(2);
  });

  it('lines of one kind share one read, on opening and on a change event', async () => {
    const f = fake(outlook([host(3), host(4)]));
    await pane(f);
    expect(f.count('network.asks')).toBe(1);
    f.emit('network.asksChanged');
    await settle();
    expect(f.count('network.asks')).toBe(2);
  });

  it('a blocked line of no open deliverable still has its reply box: the ask id is the deliverable', async () => {
    const blocked = line({ key: 'blocked-d7', what: 'Sign in to Azure', ask: { kind: 'blocked', id: 'D7' } });
    const f = fake(outlook([], { other: [blocked] }), {
      'app.needsYou': () => ({ entries: [{ kind: 'blocked', team: 'Site', teamId: 'tm1', deliverable: 'D7', deliverableTitle: 'Old', member: 'Ada', ask: 'Sign in', sentence: 'Sign in to Azure', links: [], at: '', actions: ['reply'] }] }),
      'app.overview': () => ({ teams: [], alerts: [] }),
    });
    const w = mount(OutlookList, { props: { api: f.api } });
    mounted.push(w);
    await settle();
    expect(w.find('[data-key="blocked-d7"] [data-test=needs-you-reply]').exists()).toBe(true);
  });
});

const entry = (over: Partial<TeamAlert> = {}): TeamAlert => ({
  kind: 'approval-list', id: '1/7', fingerprint: 'network:3', title: '1 answer needed: New front page', team: 'payments', teamId: 'tm1',
  at: '2026-12-31T20:00:00Z', info: false, deliverable: 'ENG-D7', waiting: 1, expected: 0, asks: [], ...over,
});
const two = entry({ title: '2 answers needed: New front page', at: '2026-12-31T20:05:00Z', fingerprint: 'network:3,network:4', waiting: 2 });
const quiet = entry({ title: 'May need you later: New front page', fingerprint: 'expected:merge', info: true, waiting: 0, expected: 1 });

describe('the bell\'s one entry for a deliverable', () => {
  it('is named for what it is, can be removed, and a quiet one is quiet', async () => {
    expect(alertKindSays('approval-list')).toBe('Answers needed');
    expect(alertSays(quiet)).toBe('Later');
    expect(canDismiss(entry())).toBe(true);
    const w = mount(AlertBell, { props: { alerts: [entry(), quiet], api: null }, attachTo: document.body });
    mounted.push(w);
    await w.get('[data-test=alert-bell-button]').trigger('click');
    const rows = w.findAll('[data-test=alert-row]');
    expect(rows.map((r) => r.classes('info'))).toEqual([false, true]);
    expect(rows[0].text()).toContain('1 answer needed: New front page');
  });

  it.each([['waiting', entry()], ['quiet', quiet]])('choosing a %s one opens its deliverable, and removes nothing', async (_, alert) => {
    const { default: App } = await import('../../src/renderer/src/App.vue');
    const core = fakeCore(true, {
      'app.overview': () => ({ changeEvents: true, slots: { running: 0, limit: 8, queued: 0 }, needsYou: 1,
        teams: [{ id: 'tm1', name: 'payments', repoPath: null, members: 2, running: 0, queued: 0 }], alerts: [alert] }),
    });
    const w = mount(App, { props: { api: core.api, pollMs: 60_000 }, attachTo: document.body });
    mounted.push(w);
    await settle();
    await w.get('[data-test=alert-bell-button]').trigger('click');
    await w.get('[data-test=alert-row]').trigger('click');
    await settle();
    expect(deliverablesRequest.value).toMatchObject({ teamId: 'tm1', deliverable: 'ENG-D7' });
    expect(core.count('alerts.dismiss')).toBe(0);
  });

  it('sounds once when something starts to wait, not for a further request, never for a quiet one', () => {
    let played = 0;
    const sound = new AlertSound(() => { played++; });
    sound.hear([], true, 0);
    sound.hear([quiet], true, 10_000);
    expect(played).toBe(0);
    sound.hear([entry()], true, 20_000);
    expect(played).toBe(1);
    sound.hear([two], true, 30_000);
    expect(played).toBe(1);
    sound.hear([quiet], true, 40_000);
    sound.hear([entry()], true, 50_000);
    expect(played).toBe(2);
  });

  it('notifies once the same way: the shell follows needsYou, which counts the entry as 1 and a quiet one as 0', () => {
    const shown: string[] = [];
    const slot = new ToastSlot((o) => ({ show: () => { shown.push(o.body); }, close: () => {}, on: () => {} }) as ToastLike, () => {});
    const notice = new NeedsYouNotice(slot, () => true);
    const newest = (a: TeamAlert) => ({ kind: a.kind, title: a.title, team: a.team, at: a.at! });
    notice.update(0, null, false);
    notice.update(0, null, false); // a quiet entry counts in notifications only
    expect(shown).toHaveLength(0);
    notice.update(1, newest(entry()), false);
    notice.update(1, newest(two), false);
    expect(shown).toEqual([needsYouToast(1, newest(entry()))]);
    expect(shown[0]).toContain('requests for a deliverable from payments: 1 answer needed: New front page');
  });
});

describe('how long it waited for the person', () => {
  const H = 3_600_000, M = 60_000;

  it('is said in hours and minutes, and says when the work did not stand still', () => {
    expect(waitedSays({ ms: 13 * H, stoodStillMs: 12 * H + 40 * M })).toBe('Waited for you: 13 h 0 m (work stood still 12 h 40 m)');
    expect(waitedSays({ ms: 5 * M, stoodStillMs: 0 })).toBe('Waited for you: 5 m (work did not stand still)');
    expect(waitedSays({ ms: 30_000, stoodStillMs: 20_000 })).toBe('Waited for you: under 1 m (work stood still under 1 m)');
  });

  const time = (waited?: { ms: number; stoodStillMs: number }) => ({
    createdAt: '2026-12-31T08:00:00Z', startedAt: null, endedAt: '2026-12-31T22:00:00Z', endedHow: 'completed' as const, open: false,
    overallMs: 14 * H, rebuilt: false, breakdown: [], ...(waited ? { waitedForYou: waited } : {}),
  });

  it('is in the timeline dialog, and absent when the core sends none', async () => {
    for (const waited of [{ ms: 2 * H, stoodStillMs: H }, undefined]) {
      const f = fake(outlook([]), { 'timeline.get': () => ({ time: time(waited), rows: [], summary: [], markers: [] }) });
      openTimeline({ kind: 'deliverable', id: 'D1' });
      const w = mount(TimelineDialog, { props: { api: f.api }, attachTo: document.body });
      mounted.push(w);
      await settle();
      const said = w.find('[data-test=timeline-waited]');
      if (waited) expect(said.text()).toBe('Waited for you: 2 h 0 m (work stood still 1 h 0 m)');
      else expect(said.exists()).toBe(false);
      closeTimeline();
      w.unmount();
      mounted.pop();
    }
  });

  it('is in the deliverable\'s view, and absent when the core sends none', async () => {
    const waited = { ms: 2 * H, stoodStillMs: H };
    for (const t of [time(waited), time()]) {
      const f = fake(outlook([]), { 'deliverables.get': () => ({ deliverable: { ...f.row, time: t }, cards: [], messages: [], spec: null, backlog: true }) });
      const w = await pane(f, { time: t });
      const said = w.find('[data-test=deliverable-pane-waited]');
      if (t.waitedForYou) expect(said.text()).toBe(waitedSays(waited));
      else expect(said.exists()).toBe(false);
    }
  });
});
