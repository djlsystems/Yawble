// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { describe, expect, it } from 'vitest';
import BoardCardItem from '../../src/renderer/src/board/BoardCardItem.vue';
import BoardView from '../../src/renderer/src/board/BoardView.vue';
import { retryDeliverables, retryLabel } from '../../src/renderer/src/board/cards';
import type { BoardCard } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// A card the person's host allow retried (the core's board.card / board.list "retries": [{ deliverable, at }])
// shows a small chip on the original card; the retry deliverable makes no card of its own. Fakes only.
const card = (over: Record<string, unknown> = {}): BoardCard => ({
  id: 7, team: 'payments', teamId: 'tm1', member: 'DeveloperPriya', item: 'B007', title: 'Restore the packages', body: '', status: 'done',
  lane: 'done', placed: false, awaitingManager: false, deliverable: 'ENG-D12', createdAt: '2026-11-08T10:00:00Z', updatedAt: '2026-11-08T10:00:00Z',
  trailCount: 2, ...over,
} as BoardCard);
const at = '2026-12-02T20:00:00Z';

describe('Kanban card: the retry chip', () => {
  it('one retry: "Retried in deliverable N"', () => {
    const w = mount(BoardCardItem, { props: { card: card({ retries: [{ deliverable: 15, at }] }) } });
    expect(w.get('[data-test=card-retry]').text()).toBe('Retried in deliverable 15');
  });

  it('two retries: "Retried in deliverables N and M"; three: "N, M and K", in the core\'s order', () => {
    expect(mount(BoardCardItem, { props: { card: card({ retries: [{ deliverable: 15, at }, { deliverable: 21, at }] }) } })
      .get('[data-test=card-retry]').text()).toBe('Retried in deliverables 15 and 21');
    expect(retryLabel({ retries: [{ deliverable: 15, at }, { deliverable: 21, at }, { deliverable: 30, at }] }))
      .toBe('Retried in deliverables 15, 21 and 30');
  });

  // The core's own words for the same thing (BoardService.RetriedIn: "retried in deliverable 12" /
  // "retried in deliverables 12 and 15"), so the board tool and the window say it alike.
  it('says it as the core\'s board tool does', () => {
    expect(retryLabel({ retries: [{ deliverable: 12, at }] })!.toLowerCase()).toBe('retried in deliverable 12');
    expect(retryLabel({ retries: [{ deliverable: 12, at }, { deliverable: 15, at }] })!.toLowerCase()).toBe('retried in deliverables 12 and 15');
  });

  it.each([
    ['missing', {}],
    ['an empty list', { retries: [] }],
    ['null', { retries: null }],
    ['a number', { retries: 15 }],
    ['a string', { retries: '15' }],
    ['an object', { retries: { deliverable: 15 } }],
    ['an entry without a deliverable', { retries: [{ at }] }],
    ['a string deliverable', { retries: [{ deliverable: '15', at }] }],
    ['null entries and a NaN, 0, negative or fractional deliverable', { retries: [null, 7, 'x', { deliverable: Number.NaN }, { deliverable: 0 }, { deliverable: -3 }, { deliverable: 1.5 }, { deliverable: Infinity }] }],
  ])('no chip and no crash when retries is %s', (_, over) => {
    const w = mount(BoardCardItem, { props: { card: card(over) } });
    expect(w.find('[data-test=card-retry]').exists()).toBe(false);
    expect(w.get('[data-test=card-status]').text()).toBe('Done');
  });

  it('a list with good and bad entries shows the good ones, each once', () => {
    expect(retryDeliverables({ retries: [{ deliverable: 15, at }, { at }, null, { deliverable: 15, at }, { deliverable: 21 }] })).toEqual([15, 21]);
    expect(mount(BoardCardItem, { props: { card: card({ retries: [{ deliverable: 'x' }, { deliverable: 15, at }] }) } })
      .get('[data-test=card-retry]').text()).toBe('Retried in deliverable 15');
  });
});

describe('the Board: a retry is a chip, not a card', () => {
  it('the retried card shows once, with its chip; the retry deliverable has no card', async () => {
    const cards = [
      card({ retries: [{ deliverable: 15, at }] }),
      card({ id: 8, title: 'Write the README', status: 'running', lane: 'in-progress', deliverable: 'ENG-D13', retries: null }),
    ];
    const api = {
      call: async (method: string) => {
        if (method === 'board.list') return { lanes: [{ id: 'todo', label: 'To Do' }, { id: 'in-progress', label: 'In Progress' }, { id: 'blocked', label: 'Needs You' }, { id: 'done', label: 'Done' }], cards, teams: [{ id: 'tm1', name: 'payments' }] };
        throw new Error(method);
      },
      onEvent: () => () => {},
    } as unknown as YawbleApi;
    const w = mount(BoardView, { props: { api, pollMs: 60_000 } });
    await flushPromises();
    expect(w.findAll('[data-card]')).toHaveLength(2);
    expect(w.findAll('[data-test=card-retry]').map((c) => c.text())).toEqual(['Retried in deliverable 15']);
    expect(w.get('[data-test=board-card-7]').text()).toContain('Retried in deliverable 15');
    expect(w.get('[data-test=board-card-8]').find('[data-test=card-retry]').exists()).toBe(false);
    expect(w.text()).not.toContain('#15');
    w.unmount();
  });
});
