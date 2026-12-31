// @vitest-environment happy-dom
import { asLoose } from './loose-call';
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it, vi } from 'vitest';
import BoardView from '../../src/renderer/src/board/BoardView.vue';
import ConfirmDialog from '../../src/renderer/src/components/ConfirmDialog.vue';
import { confirmState } from '../../src/renderer/src/confirm';
import type { BoardCard } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

const card = (id: number, lane: BoardCard['lane'], status: BoardCard['status'], member: string | null, title: string, team = 'payments'): BoardCard => ({
  id, team, teamId: 'tm1', member, item: id === 3 ? 'B007' : null, title, body: `${title} in full`, status, lane, placed: false,
  awaitingManager: id === 2, deliverable: `ENG-D${10 + id}`, createdAt: '2026-11-08T10:00:00Z', updatedAt: `2026-11-08T10:0${id}:00Z`, trailCount: id,
});

function fakeApi() {
  const calls: { method: string; params: any }[] = [];
  const cards = [
    card(1, 'in-progress', 'running', 'DeveloperPriya', 'Write the README'),
    card(2, 'blocked', 'needs-decision', 'TesterWren', 'Pick a licence'),
    card(3, 'todo', 'queued', null, 'Add LICENSE'),
    card(4, 'done', 'handback', 'DeveloperKofi', 'Greet in French', 'i18n'),
  ];
  const api = {
    call: async (method: string, params?: any) => {
      calls.push({ method, params });
      if (method === 'board.list') return { lanes: [{ id: 'todo', label: 'To Do' }, { id: 'in-progress', label: 'In Progress' }, { id: 'blocked', label: 'Needs You' }, { id: 'done', label: 'Done' }], cards, teams: [{ id: 'tm1', name: 'payments' }, { id: 'tm2', name: 'i18n' }] };
      if (method === 'board.card') return { ...cards.find((c) => c.id === params.id)!, trail: [{ id: 1, at: '2026-11-08T10:00:00Z', source: 'Manager', kind: 'told', text: 'Write it' }] };
      if (method === 'board.move') return { ...cards.find((c) => c.id === params.id)!, lane: params.lane, awaitingManager: true, trail: [] };
      throw new Error(method);
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
  return { api, calls };
}

describe('the Board', () => {
  it('puts each card in its lane with its member, and filters by team, member and search', async () => {
    const { api } = fakeApi();
    const w = mount(BoardView, { props: { api, pollMs: 60_000 } });
    await flushPromises();
    expect(w.get('[data-test=lane-in-progress]').text()).toContain('Write the README');
    expect(w.get('[data-test=lane-blocked]').text()).toContain('Pick a licence');
    expect(w.get('[data-test=lane-blocked]').text()).toContain('Needs your decision');
    expect(w.get('[data-test=lane-blocked]').text()).toContain('awaiting Manager');
    expect(w.get('[data-test=lane-todo]').text()).toContain('Unassigned');
    expect(w.get('[data-test=lane-todo]').text()).toContain('B007');
    expect(w.get('[data-test=board-card-1]').text()).toContain('Developer Priya');

    await w.get('[data-test=board-team]').setValue('i18n');
    expect(w.findAll('[data-card]')).toHaveLength(1);
    await w.get('[data-test=board-clear]').trigger('click');
    await w.get('[data-test=board-search]').setValue('licen');
    expect(w.findAll('[data-card]').map((c) => c.text())).toHaveLength(2);
  });

  it('opens a card and moves it, which the Manager is told', async () => {
    const { api, calls } = fakeApi();
    const w = mount(BoardView, { props: { api, pollMs: 60_000 } });
    await flushPromises();
    await w.get('[data-test=board-card-1]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=card-panel]').text()).toContain('Write the README in full');
    expect(w.get('[data-test=card-panel]').text()).toContain('Write it');
    await w.get('[data-test=card-lane]').setValue('done');
    await w.get('[data-test=card-note]').setValue('it shipped');
    await w.get('[data-test=card-move]').trigger('click');
    await flushPromises();
    expect(calls.find((c) => c.method === 'board.move')!.params).toEqual({ id: 1, lane: 'done', note: 'it shipped' });
    expect(w.get('[data-test=card-panel]').text()).toContain('awaiting Manager');
  });
});

describe('the Board: Needs You', () => {
  it('lists a connection that needs reconnecting, with its reason and where to fix it, and opens Connections', async () => {
    const { api, calls } = fakeApi();
    const call = asLoose(api.call.bind(api));
    let attention = [{ id: 7, name: 'Pets key', reason: 'the service answered 401 Unauthorized', where: 'Settings → Integrations → Connections' }];
    // every view's listener (the Board's and its Needs You network asks'), as the real bridge keeps them
    const listeners: ((e: { event: string; data: unknown }) => void)[] = [];
    const listener = (e: { event: string; data: unknown }) => { for (const l of [...listeners]) l(e); };
    (api as any).onEvent = (l: (typeof listeners)[number]) => { listeners.push(l); return () => { listeners.splice(listeners.indexOf(l), 1); }; };
    (api as any).call = async (method: string, params?: any) => {
      if (method === 'integrations.connectionAttention') { calls.push({ method, params }); return attention; }
      return call(method, params);
    };
    const w = mount(BoardView, { props: { api, pollMs: 60_000 } });
    await flushPromises();
    const item = w.get('[data-test=needs-reconnect-7]');
    expect(item.text()).toContain('The connection Pets key needs reconnecting');
    expect(item.text()).toContain('the service answered 401 Unauthorized');
    expect(item.text()).toContain('Settings → Integrations → Connections');
    expect(w.get('[data-test=lane-blocked] .count').text()).toBe('2'); // the question card and the connection
    await item.trigger('click');
    expect(w.emitted('connections')).toBeTruthy();

    attention = [];
    listener({ event: 'connections.changed', data: null });
    await flushPromises();
    expect(w.find('[data-test=needs-reconnect-7]').exists()).toBe(false);
  });

  it('lists a network ask with its four answers, counts it, and follows the team filter', async () => {
    const { api, calls } = fakeApi();
    const call = asLoose(api.call.bind(api));
    let pending = [{ id: 5, at: '2026-11-13T21:00:00Z', teamId: 'tm1', team: 'payments', member: 'payments/DeveloperPriya', memberName: 'DeveloperPriya',
      host: 'registry.npmjs.org', reason: 'npm ci for the site', method: null, pathSample: null, count: 2, lastSeen: '2026-11-13T21:01:00Z',
      hint: 'npm: Node.js packages (npm install, npm ci)', deliverable: 11, state: 'pending', scope: null, decidedBy: null, decidedAt: null,
      choices: ['agent', 'team', 'everywhere', 'deny'] }];
    (api as any).call = async (method: string, params?: any) => {
      if (method === 'network.asks') { calls.push({ method, params }); return pending; }
      if (method === 'network.answer') { calls.push({ method, params }); pending = []; return { ok: true, id: 5, host: 'registry.npmjs.org', choice: params.choice, closed: [5], told: [] }; }
      return call(method, params);
    };
    const w = mount(BoardView, { props: { api, pollMs: 60_000 } });
    await flushPromises();
    const lane = w.get('[data-test=lane-blocked]');
    const item = lane.get('[data-test=network-ask]');
    expect(item.text()).toContain('Developer Priya');
    expect(item.text()).toContain('registry.npmjs.org');
    expect(item.text()).toContain('npm ci for the site');
    expect(lane.get('.count').text()).toBe('2'); // the question card and the network ask
    expect(w.find('[data-test=network-asks].banner').exists()).toBe(false);

    await w.get('[data-test=board-team]').setValue('i18n');
    expect(w.find('[data-test=network-ask]').exists()).toBe(false);
    expect(w.get('[data-test=lane-blocked] .count').text()).toBe('0');
    expect(w.get('[data-test=lane-blocked]').text()).toContain('Nothing needs you.');
    await w.get('[data-test=board-team]').setValue('payments');

    await w.get('[data-test=network-ask-team]').trigger('click');
    await flushPromises();
    expect(calls.find((c) => c.method === 'network.answer')!.params).toEqual({ id: 5, choice: 'team' });
    expect(w.find('[data-test=network-ask]').exists()).toBe(false);
  });

  it('lists a tool ask with Install and Not now, counts it, and follows the team filter', async () => {
    const { api, calls } = fakeApi();
    const call = asLoose(api.call.bind(api));
    let pending = [{ id: 3, at: '2026-11-13T21:00:00Z', teamId: 'tm1', team: 'payments', member: 'payments/DeveloperPriya', memberName: 'DeveloperPriya',
      tool: 'nodejs-lts', displayName: 'Node.js LTS', publisher: 'OpenJS Foundation', wingetId: 'OpenJS.NodeJS.LTS', scope: 'machine',
      reason: 'build the site', count: 1, lastSeen: '2026-11-13T21:00:00Z', deliverable: 11, state: 'pending', attempts: 0, error: null,
      decidedBy: null, decidedVia: null, decidedAt: null, canInstall: true, command: 'winget install --id OpenJS.NodeJS.LTS --exact', choices: ['install', 'notNow'] }];
    (api as any).call = async (method: string, params?: any) => {
      if (method === 'tools.asks') { calls.push({ method, params }); return pending; }
      if (method === 'tools.notNow') { calls.push({ method, params }); pending = []; return { ok: true, id: 3, tool: 'nodejs-lts', told: null }; }
      return call(method, params);
    };
    const w = mount(BoardView, { props: { api, pollMs: 60_000 } });
    await flushPromises();
    const lane = w.get('[data-test=lane-blocked]');
    const item = lane.get('[data-test=tool-ask]');
    expect(item.text()).toContain('Developer Priya');
    expect(item.text()).toContain('Node.js LTS');
    expect(item.text()).toContain('build the site');
    expect(item.findAll('button:not(.discuss)').map((b) => b.text())).toEqual(['Install', 'Not now']);
    expect(lane.get('.count').text()).toBe('2'); // the question card and the tool ask
    expect(w.find('[data-test=tool-asks].banner').exists()).toBe(false);

    await w.get('[data-test=board-team]').setValue('i18n');
    expect(w.find('[data-test=tool-ask]').exists()).toBe(false);
    expect(w.get('[data-test=lane-blocked] .count').text()).toBe('0');
    await w.get('[data-test=board-team]').setValue('payments');

    await w.get('[data-test=tool-ask-notNow]').trigger('click');
    await flushPromises();
    expect(calls.find((c) => c.method === 'tools.notNow')!.params).toEqual({ id: 3 });
    expect(w.find('[data-test=tool-ask]').exists()).toBe(false);
  });

  it('a remote view never asks for connections', async () => {
    const { api, calls } = fakeApi();
    (api as any).remote = true;
    mount(BoardView, { props: { api, pollMs: 60_000 } });
    await flushPromises();
    expect(calls.some((c) => c.method.startsWith('integrations.connection'))).toBe(false);
  });
});

describe('the Board: Clear done', () => {
  /**
   * A fake core with Done cards in two teams, answering board.list as the core does: the poll ({team?, doneLimit?})
   * gives the uncleared cards with Done capped to its newest doneLimit (200), and clearedCount, doneTotal, doneMore;
   * {cleared: true, limit?, before?, q?} gives a page of cleared cards, newest (highest id) first, and next.
   * clearDone hides the ids given that are in Done, or with a filter every Done card it matches that was in Done at its
   * upTo mark; restore brings one back; both push board.changed, as the core does.
   * core: 'marks' = doneMember and doneQ narrow Done, and the answer has doneMark and doneFilter; 'total' = an older
   * core (those params ignored, no mark); 'bare' = an older one still, without doneTotal and doneMore.
   */
  function clearingApi(extra: BoardCard[] = [], core: 'marks' | 'total' | 'bare' = 'marks') {
    const calls: { method: string; params: any }[] = [];
    const marks = new Map<string, Set<number>>();
    const finds = (c: BoardCard, member?: string | null, q?: string | null) =>
      (!member || (c.member ?? '').toLowerCase() === member.toLowerCase())
      && (!q || `${c.title} ${c.body} ${c.item ?? ''} ${c.member ?? ''} ${c.team}`.toLowerCase().includes(q.toLowerCase()));
    const cards = [
      card(1, 'in-progress', 'running', 'DeveloperPriya', 'Write the README'),
      card(4, 'done', 'handback', 'DeveloperKofi', 'Greet in French', 'i18n'),
      card(5, 'done', 'done', 'DeveloperPriya', 'Ship the README'),
      card(6, 'done', 'done', 'TesterWren', 'Test the README'),
      ...extra,
    ];
    const hidden = new Set<number>();
    const listeners = new Set<(e: { event: string; data: unknown }) => void>();
    const changed = () => { for (const l of [...listeners]) l({ event: 'board.changed', data: null }); };
    const lanes = [{ id: 'todo', label: 'To Do' }, { id: 'in-progress', label: 'In Progress' }, { id: 'blocked', label: 'Needs You' }, { id: 'done', label: 'Done' }];
    const api = {
      call: async (method: string, params?: any) => {
        calls.push({ method, params });
        if (method === 'board.list') {
          const ofTeam = cards.filter((c) => !params?.team || c.team === params.team);
          const clearedCount = ofTeam.filter((c) => hidden.has(c.id)).length;
          if (params?.cleared) {
            const q = (params.q ?? '').toLowerCase();
            const all = ofTeam.filter((c) => hidden.has(c.id) && c.title.toLowerCase().includes(q) && (params.before === undefined || c.id < params.before))
              .sort((a, b) => b.id - a.id).map((c) => ({ ...c, clearedAt: '2026-11-12T09:00:00Z' }));
            const page = all.slice(0, Math.min(params.limit ?? 50, 200)); // the core caps a page at 200
            return { cards: page, clearedCount, next: all.length > page.length ? page[page.length - 1]!.id : null };
          }
          const open = ofTeam.filter((c) => !hidden.has(c.id));
          const doneFilter = { member: (core === 'marks' && params?.doneMember) || null, q: (core === 'marks' && params?.doneQ?.trim()) || null };
          const done = open.filter((c) => c.lane === 'done' && finds(c, doneFilter.member, doneFilter.q)).sort((a, b) => b.id - a.id);
          const kept = new Set(done.slice(0, params?.doneLimit ?? 200).map((c) => c.id));
          const doneMark = `mark-${marks.size + 1}`;
          marks.set(doneMark, new Set(cards.filter((c) => c.lane === 'done' && !hidden.has(c.id)).map((c) => c.id)));
          return {
            lanes, teams: [{ id: 'tm1', name: 'payments' }, { id: 'tm2', name: 'i18n' }],
            cards: open.filter((c) => c.lane !== 'done' || kept.has(c.id)).map((c) => ({ ...c, clearedAt: null })),
            clearedCount,
            ...(core === 'bare' ? {} : { doneTotal: done.length, doneMore: done.length > kept.size }),
            ...(core === 'marks' ? { doneMark, doneFilter } : {}),
          };
        }
        if (method === 'board.clearDone') {
          const f = params.filter;
          if (f && (core !== 'marks' || !marks.has(f.upTo))) throw new Error('bad_params');
          const wanted = (c: BoardCard) => (f
            ? marks.get(f.upTo)!.has(c.id) && (!f.team || c.team === f.team) && finds(c, f.member, f.q)
            : params.ids.includes(c.id));
          const n = cards.filter((c) => c.lane === 'done' && !hidden.has(c.id) && wanted(c));
          n.forEach((c) => hidden.add(c.id));
          if (n.length) changed();
          return { cleared: n.length };
        }
        if (method === 'board.restore') {
          const restored = hidden.delete(params.id);
          if (restored) changed();
          return { restored };
        }
        throw new Error(method);
      },
      onEvent: (l: (e: { event: string; data: unknown }) => void) => { listeners.add(l); return () => listeners.delete(l); },
    } as unknown as YawbleApi;
    return { api, calls, hidden, changed, cards };
  }
  const lists = (calls: { method: string }[]) => calls.filter((c) => c.method === 'board.list').length;

  it('an older core: shows Clear only when Done has cards, and clears exactly the Done cards shown, without asking', async () => {
    const { api, calls } = clearingApi([], 'total');
    const w = mount(BoardView, { props: { api, pollMs: 60_000 } });
    await flushPromises();
    expect(calls[0]).toEqual({ method: 'board.list', params: {} }); // the poll: no cleared cards, the core's Done cap
    const clear = w.get('[data-test=board-clear-done]');
    expect(clear.text()).toBe('Clear');
    expect(clear.attributes('title')).toBe('Hide the 3 cards shown in Done from the board; nothing is deleted');
    expect(w.find('[data-test=board-show-cleared]').exists()).toBe(false); // nothing cleared yet

    // payments, and only Priya's: Tessa's Done card is filtered out of sight and is not cleared.
    await w.get('[data-test=board-team]').setValue('payments');
    await flushPromises();
    expect(calls.filter((c) => c.method === 'board.list').at(-1)!.params).toEqual({ team: 'payments' }); // the count is the team's
    await w.get('[data-test=board-member]').setValue('DeveloperPriya');
    await flushPromises();
    expect(w.get('[data-test=board-clear-done]').attributes('title')).toBe('Hide the 1 card shown in Done from the board; nothing is deleted');
    const before = lists(calls);
    await w.get('[data-test=board-clear-done]').trigger('click');
    await flushPromises();
    expect(calls.find((c) => c.method === 'board.clearDone')!.params).toEqual({ ids: [5] });
    expect(lists(calls)).toBe(before + 1); // reloaded once, by board.changed
    expect(w.get('[data-test=lane-done]').text()).not.toContain('Ship the README');
    expect(w.find('[data-test=board-clear-done]').exists()).toBe(false); // nothing shown in Done now
    expect(w.get('[data-test=board-show-cleared]').text()).toBe('Show cleared (1)');

    // Everyone in payments: Tessa's card is still there, and Clear sends only it.
    await w.get('[data-test=board-member]').setValue('');
    await flushPromises();
    expect(w.get('[data-test=lane-done]').text()).toContain('Test the README');
    await w.get('[data-test=board-clear-done]').trigger('click');
    await flushPromises();
    expect(calls.filter((c) => c.method === 'board.clearDone')[1].params).toEqual({ ids: [6] });
    expect(w.get('[data-test=board-show-cleared]').text()).toBe('Show cleared (2)');
    await w.get('[data-test=board-team]').setValue('');
    await flushPromises();
    expect(w.get('[data-test=lane-done]').text()).toContain('Greet in French'); // i18n was never touched
    expect(w.get('[data-test=board-show-cleared]').text()).toBe('Show cleared (2)');
    expect(calls.some((c) => c.method === 'board.list' && ('includeCleared' in (c.params ?? {}) || c.params?.cleared))).toBe(false);
  });

  it('without events (an older bridge) an action reloads by itself', async () => {
    const { api, calls } = clearingApi([], 'total');
    (api as any).onEvent = undefined;
    const w = mount(BoardView, { props: { api, pollMs: 60_000 } });
    await flushPromises();
    const before = lists(calls);
    await w.get('[data-test=board-clear-done]').trigger('click');
    await flushPromises();
    expect(lists(calls)).toBe(before + 1);
    expect(w.find('[data-test=board-clear-done]').exists()).toBe(false);
  });

  it('Show cleared reads the first page and lists them dimmed with Restore, which refreshes the board and the list', async () => {
    const { api, calls, hidden } = clearingApi();
    hidden.add(5); hidden.add(6);
    const w = mount(BoardView, { props: { api, pollMs: 60_000 } });
    await flushPromises();
    expect(w.find('[data-test=board-cleared]').exists()).toBe(false);
    expect(w.get('[data-test=board-show-cleared]').text()).toBe('Show cleared (2)'); // the poll's clearedCount
    const before = lists(calls);
    await w.get('[data-test=board-show-cleared]').trigger('click');
    await flushPromises();
    expect(lists(calls)).toBe(before + 1);
    expect(calls.at(-1)).toEqual({ method: 'board.list', params: { cleared: true, limit: 50 } });
    expect(w.findAll('[data-test^=cleared-card-]').map((c) => c.attributes('data-test'))).toEqual(['cleared-card-6', 'cleared-card-5']);
    expect(w.get('[data-test=board-show-cleared]').text()).toBe('Hide cleared (2)');
    expect(w.find('[data-test=board-cleared-more]').exists()).toBe(false); // one page holds them

    await w.get('[data-test=board-restore-5]').trigger('click');
    await flushPromises();
    expect(calls.find((c) => c.method === 'board.restore')!.params).toEqual({ id: 5 });
    const after = calls.slice(calls.findIndex((c) => c.method === 'board.restore') + 1).filter((c) => c.method === 'board.list').map((c) => c.params);
    expect(after).toEqual([{}, { cleared: true, limit: 50 }]); // board.changed: the board, and the list as long as it shows
    expect(w.get('[data-test=lane-done]').text()).toContain('Ship the README');
    expect(w.find('[data-test=cleared-card-5]').exists()).toBe(false);
    expect(w.find('[data-test=cleared-card-6]').exists()).toBe(true);
    expect(w.get('[data-test=board-show-cleared]').text()).toBe('Hide cleared (1)');

    await w.get('[data-test=board-restore-6]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=board-show-cleared]').exists()).toBe(false); // nothing cleared any more
    expect(w.find('[data-test=board-cleared]').exists()).toBe(false);
  });

  it('the cleared count and list follow the team filter: the poll and the page read send the team', async () => {
    const { api, calls, hidden } = clearingApi();
    hidden.add(4); hidden.add(5); hidden.add(6);
    const w = mount(BoardView, { props: { api, pollMs: 60_000 } });
    await flushPromises();
    expect(w.get('[data-test=board-show-cleared]').text()).toBe('Show cleared (3)');
    await w.get('[data-test=board-show-cleared]').trigger('click');
    await flushPromises();
    expect(w.findAll('[data-test^=cleared-card-]')).toHaveLength(3);
    await w.get('[data-test=board-team]').setValue('payments');
    await flushPromises();
    expect(w.get('[data-test=board-show-cleared]').text()).toBe('Hide cleared (2)');
    expect(calls.filter((c) => c.method === 'board.list' && c.params?.cleared).at(-1)!.params).toEqual({ cleared: true, limit: 50, team: 'payments' });
    expect(w.findAll('[data-test^=cleared-card-]').map((c) => c.attributes('data-test'))).toEqual(['cleared-card-6', 'cleared-card-5']);
  });

  it('refreshes on board.changed (a card un-cleared by a move, or a clear made elsewhere), one load at a time', async () => {
    const { api, calls, hidden, changed } = clearingApi();
    hidden.add(5);
    const w = mount(BoardView, { props: { api, pollMs: 60_000 } });
    await flushPromises();
    expect(w.get('[data-test=lane-done]').text()).not.toContain('Ship the README');
    const before = lists(calls);
    hidden.delete(5); // moved out of Done and back, by an agent
    changed(); changed(); changed(); // a burst while the first reload runs
    await flushPromises();
    expect(lists(calls)).toBe(before + 2); // the first, then one more for the rest
    expect(w.get('[data-test=lane-done]').text()).toContain('Ship the README');
  });

  const many = (from: number, n: number, title = 'Old work') =>
    Array.from({ length: n }, (_, i) => card(from + i, 'done', 'done', 'DeveloperPriya', `${title} ${from + i}`));

  it('Done shows "Show more" while the core left cards out; it raises doneLimit by 200, kept across polls', async () => {
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] });
    try {
      const { api, calls, changed } = clearingApi(many(100, 250));
      const w = mount(BoardView, { props: { api, pollMs: 1000 } });
      await flushPromises();
      expect(w.get('[data-test=lane-done]').findAll('[data-card]')).toHaveLength(200);
      const more = w.get('[data-test=board-done-more]');
      expect(more.text()).toBe('Show more');
      expect(more.attributes('title')).toBe('Showing the newest 200 of 253 done cards; show 200 more');
      await more.trigger('click');
      await flushPromises();
      expect(calls.filter((c) => c.method === 'board.list').at(-1)!.params).toEqual({ doneLimit: 400 });
      expect(w.get('[data-test=lane-done]').findAll('[data-card]')).toHaveLength(253);
      expect(w.find('[data-test=board-done-more]').exists()).toBe(false);

      // The next poll and a board.changed keep the raised cap.
      vi.advanceTimersByTime(1000);
      await flushPromises();
      changed();
      await flushPromises();
      const polls = calls.filter((c) => c.method === 'board.list').slice(-2).map((c) => c.params);
      expect(polls).toEqual([{ doneLimit: 400 }, { doneLimit: 400 }]);
      w.unmount();
    } finally { vi.useRealTimers(); }
  });

  it('the poll never reads the cleared cards, even while Show cleared is open', async () => {
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] });
    try {
      const { api, calls, hidden } = clearingApi();
      hidden.add(5);
      const w = mount(BoardView, { props: { api, pollMs: 1000 } });
      await flushPromises();
      await w.get('[data-test=board-show-cleared]').trigger('click');
      await flushPromises();
      const reads = () => calls.filter((c) => c.method === 'board.list' && c.params?.cleared).length;
      expect(reads()).toBe(1);
      const polls = lists(calls);
      for (let i = 0; i < 3; i++) { vi.advanceTimersByTime(1000); await flushPromises(); }
      expect(lists(calls)).toBe(polls + 3);
      expect(reads()).toBe(1);
      expect(w.find('[data-test=cleared-card-5]').exists()).toBe(true);
      w.unmount();
    } finally { vi.useRealTimers(); }
  });

  it('Show more under the cleared list reads the next page with before, until next is null', async () => {
    const { api, calls, hidden } = clearingApi(many(100, 120));
    for (let id = 100; id < 220; id++) hidden.add(id);
    const w = mount(BoardView, { props: { api, pollMs: 60_000 } });
    await flushPromises();
    expect(w.get('[data-test=board-show-cleared]').text()).toBe('Show cleared (120)');
    await w.get('[data-test=board-show-cleared]').trigger('click');
    await flushPromises();
    const shownIds = () => w.findAll('[data-test^=cleared-card-]').map((c) => Number(c.attributes('data-test')!.slice('cleared-card-'.length)));
    expect(shownIds()).toHaveLength(50);
    expect(shownIds()[0]).toBe(219);
    await w.get('[data-test=board-cleared-more]').trigger('click');
    await flushPromises();
    expect(calls.at(-1)!.params).toEqual({ cleared: true, limit: 50, before: 170 });
    expect(shownIds()).toHaveLength(100);
    await w.get('[data-test=board-cleared-more]').trigger('click');
    await flushPromises();
    expect(calls.at(-1)!.params).toEqual({ cleared: true, limit: 50, before: 120 });
    expect(shownIds()).toHaveLength(120);
    expect(shownIds().at(-1)).toBe(100);
    expect(w.find('[data-test=board-cleared-more]').exists()).toBe(false); // next: null
  });

  it('the search box sends q once typing pauses and starts again from page one; an older answer is dropped', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
    try {
      const { api, calls, hidden } = clearingApi([...many(100, 60), card(9000, 'done', 'done', 'DeveloperKofi', 'Greet in German', 'i18n')]);
      for (let id = 100; id < 160; id++) hidden.add(id);
      hidden.add(4); hidden.add(9000);
      const w = mount(BoardView, { props: { api, pollMs: 60_000 } });
      await flushPromises();
      await w.get('[data-test=board-show-cleared]').trigger('click');
      await flushPromises();
      await w.get('[data-test=board-cleared-more]').trigger('click');
      await flushPromises();
      expect(w.findAll('[data-test^=cleared-card-]')).toHaveLength(62);

      const reads = () => calls.filter((c) => c.method === 'board.list' && c.params?.cleared);
      const n = reads().length;
      await w.get('[data-test=board-cleared-search]').setValue('gree');
      vi.advanceTimersByTime(200);
      await w.get('[data-test=board-cleared-search]').setValue('greet');
      vi.advanceTimersByTime(299);
      expect(reads()).toHaveLength(n); // still typing
      vi.advanceTimersByTime(1);
      await flushPromises();
      expect(reads()).toHaveLength(n + 1);
      expect(reads().at(-1)!.params).toEqual({ cleared: true, limit: 50, q: 'greet' }); // page one: no before
      expect(w.findAll('[data-test^=cleared-card-]').map((c) => c.attributes('data-test'))).toEqual(['cleared-card-9000', 'cleared-card-4']);
      expect(w.find('[data-test=board-cleared-more]').exists()).toBe(false);

      await w.get('[data-test=board-cleared-search]').setValue('nothing like it');
      vi.advanceTimersByTime(300);
      await flushPromises();
      expect(w.get('[data-test=board-cleared-none]').text()).toBe('No cleared cards match.');
      expect(w.get('[data-test=board-show-cleared]').text()).toBe('Hide cleared (62)'); // the count is not the search's
      w.unmount();
    } finally { vi.useRealTimers(); }
  });

  it('a slow answer for an older search never replaces the newer one', async () => {
    const { api, hidden } = clearingApi();
    hidden.add(4); hidden.add(5);
    const real = asLoose(api.call.bind(api));
    const held: (() => void)[] = [];
    (api as any).call = async (method: string, params?: any) => {
      const answer = await real(method, params);
      if (method === 'board.list' && params?.q === 'french') await new Promise<void>((r) => held.push(r));
      return answer;
    };
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
    try {
      const w = mount(BoardView, { props: { api, pollMs: 60_000 } });
      await flushPromises();
      await w.get('[data-test=board-show-cleared]').trigger('click');
      await flushPromises();
      await w.get('[data-test=board-cleared-search]').setValue('french');
      vi.advanceTimersByTime(300);
      await flushPromises();
      await w.get('[data-test=board-cleared-search]').setValue('ship');
      vi.advanceTimersByTime(300);
      await flushPromises();
      expect(w.findAll('[data-test^=cleared-card-]').map((c) => c.attributes('data-test'))).toEqual(['cleared-card-5']);
      held.forEach((r) => r());
      await flushPromises();
      expect(w.findAll('[data-test^=cleared-card-]').map((c) => c.attributes('data-test'))).toEqual(['cleared-card-5']);
      w.unmount();
    } finally { vi.useRealTimers(); }
  });

  it('a board.changed while the list shows reads it again with as many cards as it shows', async () => {
    const { api, calls, hidden, changed } = clearingApi(many(100, 70));
    for (let id = 100; id < 170; id++) hidden.add(id);
    const w = mount(BoardView, { props: { api, pollMs: 60_000 } });
    await flushPromises();
    await w.get('[data-test=board-show-cleared]').trigger('click');
    await flushPromises();
    await w.get('[data-test=board-cleared-more]').trigger('click');
    await flushPromises();
    expect(w.findAll('[data-test^=cleared-card-]')).toHaveLength(70);
    hidden.add(5); // cleared in another view
    changed();
    await flushPromises();
    expect(calls.filter((c) => c.method === 'board.list' && c.params?.cleared).at(-1)!.params).toEqual({ cleared: true, limit: 70 });
    expect(w.findAll('[data-test^=cleared-card-]')).toHaveLength(70); // the newest 70 now, card 5 being older than them
    expect(w.get('[data-test=board-show-cleared]').text()).toBe('Hide cleared (71)');
    expect(w.find('[data-test=board-cleared-more]').exists()).toBe(true);
  });

  /** Show cleared, then Show more until `n` cards show. */
  async function showClearedTo(w: ReturnType<typeof mount>, n: number) {
    await w.get('[data-test=board-show-cleared]').trigger('click');
    await flushPromises();
    while (w.findAll('[data-test^=cleared-card-]').length < n) {
      await w.get('[data-test=board-cleared-more]').trigger('click');
      await flushPromises();
    }
  }
  const clearedReads = (calls: { method: string; params: any }[]) => calls.filter((c) => c.method === 'board.list' && c.params?.cleared).map((c) => c.params);

  it('a board.changed with more cleared cards shown than one page holds reads pages until as many show again', async () => {
    const { api, calls, hidden, changed } = clearingApi(many(100, 260));
    for (let id = 100; id < 360; id++) hidden.add(id);
    const w = mount(BoardView, { props: { api, pollMs: 60_000 } });
    await flushPromises();
    await showClearedTo(w, 250);
    expect(w.findAll('[data-test^=cleared-card-]')).toHaveLength(250);
    const n = clearedReads(calls).length;
    changed();
    await flushPromises();
    expect(clearedReads(calls).slice(n)).toEqual([{ cleared: true, limit: 200 }, { cleared: true, limit: 50, before: 160 }]);
    const ids = w.findAll('[data-test^=cleared-card-]').map((c) => Number(c.attributes('data-test')!.slice('cleared-card-'.length)));
    expect(ids).toHaveLength(250);
    expect(ids[0]).toBe(359);
    expect(ids.at(-1)).toBe(110);
    expect(new Set(ids).size).toBe(250);
    expect(w.find('[data-test=board-cleared-more]').exists()).toBe(true); // 10 more left
  });

  it('a board.changed when fewer cleared cards are left than were shown shows all that are left', async () => {
    const { api, calls, hidden, changed } = clearingApi(many(100, 260));
    for (let id = 100; id < 360; id++) hidden.add(id);
    const w = mount(BoardView, { props: { api, pollMs: 60_000 } });
    await flushPromises();
    await showClearedTo(w, 250);
    for (let id = 100; id < 140; id++) hidden.delete(id); // restored elsewhere: 220 left
    const n = clearedReads(calls).length;
    changed();
    await flushPromises();
    expect(clearedReads(calls).slice(n)).toEqual([{ cleared: true, limit: 200 }, { cleared: true, limit: 50, before: 160 }]);
    expect(w.findAll('[data-test^=cleared-card-]')).toHaveLength(220);
    expect(w.get('[data-test=board-show-cleared]').text()).toBe('Hide cleared (220)');
    expect(w.find('[data-test=board-cleared-more]').exists()).toBe(false); // next: null
  });

  // ---- Done's number and Clear over every finished card ----

  /** The board with the window's confirm dialog beside it (App.vue mounts it once). */
  async function board(api: YawbleApi) {
    const dialog = mount(ConfirmDialog, { attachTo: document.body });
    const w = mount(BoardView, { props: { api, pollMs: 60_000 } });
    await flushPromises();
    return { w, dialog };
  }
  afterEach(() => { confirmState.value = null; vi.unstubAllGlobals(); document.body.innerHTML = ''; });
  const header = (w: ReturnType<typeof mount>) => w.get('[data-test=lane-done] header .count').text();
  const total = (w: ReturnType<typeof mount>) => w.get('[data-test=board-count]').text();
  const listed = (w: ReturnType<typeof mount>) => w.get('[data-test=lane-done]').findAll('[data-card]').length;
  const note = (w: ReturnType<typeof mount>) => w.find('[data-test=board-done-note]');
  const press = (key: string) => document.dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true }));
  const clears = (calls: { method: string; params: any }[]) => calls.filter((c) => c.method === 'board.clearDone').map((c) => c.params);
  const polled = (calls: { method: string; params: any }[]) => calls.filter((c) => c.method === 'board.list' && !c.params?.cleared).at(-1)!.params;
  const memberNames = (w: ReturnType<typeof mount>) => w.findAll('[data-test=board-member] option').map((o) => o.attributes('value'));
  /** 1,745 Done cards: cards 4, 5 and 6 (old, so not among the newest 200), one new one of the first member's and 1,741 of the second's. */
  const lots = () => [...many(1000, 1741), card(9000, 'done', 'done', 'DeveloperKofi', 'Greet in German', 'i18n')];

  it('says Done\'s real number in the header and the top right, with what is listed of it', async () => {
    const { api } = clearingApi(lots());
    const { w } = await board(api);
    expect(listed(w)).toBe(200);
    expect(header(w)).toBe('1,745');
    expect(total(w)).toBe('1,746 cards'); // and the one in progress
    expect(note(w).text()).toBe('Showing the newest 200 of 1,745');
    expect(w.get('[data-test=board-clear-done]').attributes('title')).toBe('Clear all 1,745 finished cards from the board; nothing is deleted');
    await w.get('[data-test=board-done-more]').trigger('click');
    await flushPromises();
    expect(note(w).text()).toBe('Showing the newest 400 of 1,745');
  });

  it('a phone\'s Done tab has the real number and its lane says what is listed', async () => {
    vi.stubGlobal('matchMedia', (q: string) => ({ matches: q.includes('max-width'), media: q, addEventListener() {}, removeEventListener() {} }));
    const { api } = clearingApi(lots());
    const { w } = await board(api);
    expect(w.get('[data-test=lane-tab-done] [data-test=lane-tab-count]').text()).toBe('1,745');
    await w.get('[data-test=lane-tab-done]').trigger('click');
    expect(note(w).text()).toBe('Showing the newest 200 of 1,745');
  });

  it('Clear asks once and clears every finished card, listed or not', async () => {
    const { api, calls, hidden } = clearingApi(lots());
    const { w, dialog } = await board(api);
    await w.get('[data-test=board-clear-done]').trigger('click');
    expect(dialog.get('[data-test=confirm-message]').text()).toBe('Clear 1,745 finished cards from the board? Nothing is deleted; Show cleared lists them.');
    expect(clears(calls)).toEqual([]);
    const mark = calls.filter((c) => c.method === 'board.list').length;
    await dialog.get('[data-test=confirm-ok]').trigger('click');
    await flushPromises();
    expect(clears(calls)).toEqual([{ filter: { upTo: `mark-${mark}` } }]);
    expect(hidden.size).toBe(1745);
    expect(dialog.find('[data-test=confirm-dialog]').exists()).toBe(false);
    expect(header(w)).toBe('0');
    expect(total(w)).toBe('1 card');
    expect(note(w).exists()).toBe(false);
    expect(w.find('[data-test=board-clear-done]').exists()).toBe(false);
    expect(w.get('[data-test=lane-done]').text()).toContain('No cards.');
  });

  it('says one card as one, and Cancel clears nothing', async () => {
    const { api, calls, cards } = clearingApi();
    cards.splice(2, 2); // only card 4 stays in Done
    const { w, dialog } = await board(api);
    await w.get('[data-test=board-clear-done]').trigger('click');
    expect(dialog.get('[data-test=confirm-message]').text()).toBe('Clear 1 finished card from the board? Nothing is deleted; Show cleared lists it.');
    await dialog.get('[data-test=confirm-cancel]').trigger('click');
    await flushPromises();
    expect(dialog.find('[data-test=confirm-dialog]').exists()).toBe(false);
    expect(clears(calls)).toEqual([]);
  });

  it('the member filter narrows Done in the core, keeps every member in the list and clears only that member\'s', async () => {
    const { api, calls, hidden } = clearingApi(lots());
    const { w, dialog } = await board(api);
    const names = memberNames(w);
    expect(names).toEqual(['', 'DeveloperKofi', 'DeveloperPriya']);
    await w.get('[data-test=board-member]').setValue('DeveloperKofi');
    await flushPromises();
    expect(polled(calls)).toEqual({ doneMember: 'DeveloperKofi' });
    expect(listed(w)).toBe(2); // card 4 too, which the page did not hold before
    expect(header(w)).toBe('2');
    expect(total(w)).toBe('2 cards');
    expect(memberNames(w)).toEqual(names);
    await w.get('[data-test=board-clear-done]').trigger('click');
    expect(dialog.get('[data-test=confirm-message]').text()).toBe('Clear 2 finished cards from the board? Only the cards matching the filters are cleared. Nothing is deleted; Show cleared lists them.');
    await dialog.get('[data-test=confirm-ok]').trigger('click');
    await flushPromises();
    expect(clears(calls)[0].filter).toMatchObject({ member: 'DeveloperKofi' });
    expect([...hidden].sort((a, b) => a - b)).toEqual([4, 9000]);
  });

  it('the search goes to the core once typing pauses, is not filtered again, and clears only what matches', async () => {
    const { api, calls, hidden } = clearingApi(lots());
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
    try {
      const { w, dialog } = await board(api);
      const before = calls.filter((c) => c.method === 'board.list').length;
      await w.get('[data-test=board-search]').setValue('fren');
      vi.advanceTimersByTime(200);
      await w.get('[data-test=board-search]').setValue('french ');
      vi.advanceTimersByTime(299);
      await flushPromises();
      expect(calls.filter((c) => c.method === 'board.list')).toHaveLength(before); // still typing
      expect(header(w)).toBe('…');
      expect(total(w)).toBe('… cards');
      expect(w.get('[data-test=board-clear-done]').attributes('disabled')).toBeDefined();
      vi.advanceTimersByTime(1);
      await flushPromises();
      expect(polled(calls)).toEqual({ doneQ: 'french' });
      expect(header(w)).toBe('1');
      expect(listed(w)).toBe(1); // card 4, which the page did not hold before
      expect(memberNames(w)).toContain('DeveloperPriya');
      await w.get('[data-test=board-clear-done]').trigger('click');
      expect(dialog.get('[data-test=confirm-message]').text()).toContain('Only the cards matching the filters are cleared.');
      await dialog.get('[data-test=confirm-ok]').trigger('click');
      await flushPromises();
      expect(clears(calls)[0].filter).toMatchObject({ q: 'french' });
      expect([...hidden]).toEqual([4]);
      w.unmount();
    } finally { vi.useRealTimers(); }
  });

  it('the team filter counts and clears that team\'s', async () => {
    const { api, calls, hidden } = clearingApi();
    const { w, dialog } = await board(api);
    await w.get('[data-test=board-team]').setValue('payments');
    await flushPromises();
    expect(header(w)).toBe('2');
    await w.get('[data-test=board-clear-done]').trigger('click');
    await dialog.get('[data-test=confirm-ok]').trigger('click');
    await flushPromises();
    expect(clears(calls)[0].filter).toMatchObject({ team: 'payments' });
    expect([...hidden].sort()).toEqual([5, 6]);
  });

  it('until the answer is for the filters now set, Clear is disabled and no number is shown', async () => {
    const { api } = clearingApi();
    const real = asLoose(api.call.bind(api));
    const held: (() => void)[] = [];
    (api as any).call = async (method: string, params?: any) => {
      const answer = await real(method, params);
      if (method === 'board.list' && params?.doneMember) await new Promise<void>((r) => held.push(r));
      return answer;
    };
    const { w } = await board(api);
    await w.get('[data-test=board-member]').setValue('DeveloperPriya');
    await flushPromises();
    expect(header(w)).toBe('…');
    expect(w.get('[data-test=board-clear-done]').attributes('disabled')).toBeDefined();
    held.forEach((r) => r());
    await flushPromises();
    expect(header(w)).toBe('1');
    expect(w.get('[data-test=board-clear-done]').attributes('disabled')).toBeUndefined();
  });

  it('a card that reaches Done while the question is open stays, and the question does not change', async () => {
    const { api, calls, cards, hidden, changed } = clearingApi();
    const { w, dialog } = await board(api);
    await w.get('[data-test=board-clear-done]').trigger('click');
    cards.push(card(7, 'done', 'done', 'DeveloperPriya', 'Arrived late'));
    changed();
    await flushPromises();
    expect(header(w)).toBe('4');
    expect(dialog.get('[data-test=confirm-message]').text()).toContain('Clear 3 finished cards');
    await dialog.get('[data-test=confirm-ok]').trigger('click');
    await flushPromises();
    expect(clears(calls)).toEqual([{ filter: { upTo: 'mark-1' } }]);
    expect(hidden.has(7)).toBe(false);
    expect(header(w)).toBe('1');
    expect(w.get('[data-test=lane-done]').text()).toContain('Arrived late');
  });

  it('nothing closes the question while the clear runs, and an error shows inside it', async () => {
    const { api } = clearingApi();
    const real = asLoose(api.call.bind(api));
    let fail: (e: Error) => void = () => {};
    let sent = 0;
    (api as any).call = async (method: string, params?: any) => {
      if (method !== 'board.clearDone') return real(method, params);
      sent++;
      return new Promise((_resolve, reject) => { fail = reject; });
    };
    const { w, dialog } = await board(api);
    await w.get('[data-test=board-clear-done]').trigger('click');
    await dialog.get('[data-test=confirm-ok]').trigger('click');
    press('Escape');
    press('Enter');
    await dialog.get('[data-test=confirm-backdrop]').trigger('mousedown');
    await dialog.get('[data-test=confirm-cancel]').trigger('click');
    await dialog.get('[data-test=confirm-close]').trigger('click');
    await flushPromises();
    expect(dialog.find('[data-test=confirm-dialog]').exists()).toBe(true);
    expect(dialog.get('[data-test=confirm-ok]').text()).toBe('Clearing…');
    expect(sent).toBe(1);
    fail(new Error('the board is busy'));
    await flushPromises();
    expect(dialog.get('[data-test=confirm-error]').text()).toContain('the board is busy');
    expect(dialog.get('[data-test=confirm-ok]').attributes('disabled')).toBeUndefined();
    press('Escape');
    await flushPromises();
    expect(dialog.find('[data-test=confirm-dialog]').exists()).toBe(false);
  });

  it('an older core with doneTotal: the total without a member or search filter, else the loaded cards and saying so', async () => {
    const { api, calls } = clearingApi(many(100, 250), 'total');
    const { w, dialog } = await board(api);
    expect(header(w)).toBe('253');
    expect(total(w)).toBe('254 cards');
    expect(note(w).text()).toBe('Showing the newest 200 of 253');
    await w.get('[data-test=board-member]').setValue('DeveloperPriya');
    await flushPromises();
    expect(header(w)).toBe('200');
    expect(note(w).text()).toBe('Counts only the loaded cards.');
    await w.get('[data-test=board-clear-done]').trigger('click');
    await flushPromises();
    expect(dialog.find('[data-test=confirm-dialog]').exists()).toBe(false);
    expect(clears(calls)[0].ids).toHaveLength(200);
  });

  it('an older core without doneTotal: the loaded cards, as before', async () => {
    const { api, calls } = clearingApi(many(100, 250), 'bare');
    const { w, dialog } = await board(api);
    expect(header(w)).toBe('200');
    expect(total(w)).toBe('201 cards');
    expect(note(w).exists()).toBe(false);
    expect(w.find('[data-test=board-error]').exists()).toBe(false);
    await w.get('[data-test=board-clear-done]').trigger('click');
    await flushPromises();
    expect(dialog.find('[data-test=confirm-dialog]').exists()).toBe(false);
    expect(clears(calls)[0].ids).toHaveLength(200);
  });

  it('a refresh read over several pages is dropped when a newer read starts between its pages', async () => {
    const { api, hidden, changed } = clearingApi(many(100, 260));
    for (let id = 100; id < 360; id++) hidden.add(id);
    const real = asLoose(api.call.bind(api));
    const held: (() => void)[] = [];
    let hold = false;
    (api as any).call = async (method: string, params?: any) => {
      const answer = await real(method, params);
      if (hold && method === 'board.list' && params?.cleared && params.before !== undefined) await new Promise<void>((r) => held.push(r));
      return answer;
    };
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
    try {
      const w = mount(BoardView, { props: { api, pollMs: 60_000 } });
      await flushPromises();
      await showClearedTo(w, 250);
      hold = true;
      changed(); // its second page is held
      await flushPromises();
      expect(held).toHaveLength(1);
      await w.get('[data-test=board-cleared-search]').setValue('old work 35'); // a newer read: page one of a search
      vi.advanceTimersByTime(300);
      await flushPromises();
      const searched = w.findAll('[data-test^=cleared-card-]').map((c) => c.attributes('data-test'));
      expect(searched).toEqual(Array.from({ length: 10 }, (_, i) => `cleared-card-${359 - i}`));
      held.forEach((r) => r());
      await flushPromises();
      expect(w.findAll('[data-test^=cleared-card-]').map((c) => c.attributes('data-test'))).toEqual(searched);
      w.unmount();
    } finally { vi.useRealTimers(); }
  });
});

describe("In Progress's count and the global run limit", () => {
  it('shows "n of limit", and the limit opens a small dialog that changes it', async () => {
    const { api: base, calls } = fakeApi();
    let limit = 8;
    const saved: any[] = [];
    const doc = () => ({ filesystem: { grantableRoots: [], readonly: [], readwrite: [], denied: [] }, network: { allowHosts: ['x.test'] },
      compute: { idleTimeoutSec: 600, wallTimeoutSec: 7200 }, ui: { clipboard: 'ask' }, app: { maxConcurrentAgents: limit, backend: 'default', heavyWorkAtOnce: 1 } });
    const api = { ...base, call: async (method: string, params?: any) => {
      if (method === 'app.overview') return { slots: { running: 1, limit, queued: 0 }, teams: [] };
      if (method === 'policy.getGlobal') return doc();
      if (method === 'policy.saveGlobal') { saved.push(params.policy); limit = params.policy.app.maxConcurrentAgents; return doc(); }
      return asLoose(base.call)(method, params);
    } } as unknown as YawbleApi;
    const w = mount(BoardView, { props: { api, pollMs: 60_000 }, attachTo: document.body });
    await flushPromises();
    expect(w.get('[data-test=lane-in-progress-count]').text()).toBe('1 of 8');
    await w.get('[data-test=run-limit-link]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=run-limit-hint]').text()).toContain('across all teams');
    expect((w.get('[data-test=run-limit-value]').element as HTMLInputElement).value).toBe('8');

    await w.get('[data-test=run-limit-value]').setValue('0');
    await w.get('[data-test=run-limit-dialog]').trigger('submit');
    expect(w.get('[data-test=run-limit-error]').text()).toContain('1 to 64');
    expect(saved).toHaveLength(0);

    await w.get('[data-test=run-limit-value]').setValue('3');
    await w.get('[data-test=run-limit-dialog]').trigger('submit');
    await flushPromises();
    expect(saved[0].app.maxConcurrentAgents).toBe(3);
    expect(saved[0].network.allowHosts).toEqual(['x.test']); // the rest of the policy goes back unchanged
    expect(w.find('[data-test=run-limit-dialog]').exists()).toBe(false);
    expect(w.get('[data-test=lane-in-progress-count]').text()).toBe('1 of 3');
    expect(calls.some((c) => c.method === 'board.list')).toBe(true);
    w.unmount();
  });
});
