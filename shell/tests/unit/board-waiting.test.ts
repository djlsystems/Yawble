// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { beforeEach, describe, expect, it } from 'vitest';
import BoardCardItem from '../../src/renderer/src/board/BoardCardItem.vue';
import BoardView from '../../src/renderer/src/board/BoardView.vue';
import CardPanel from '../../src/renderer/src/board/CardPanel.vue';
import { cardStatusLook, cardWaiting, StatusColor } from '../../src/renderer/src/board/cards';
import { discussRequest } from '../../src/renderer/src/conciergeDiscuss';
import type { BoardCard, BoardCardDetail } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// A handed-back (or finished) card outside Done waits for the Manager: the core's board.list / board.card give it
// `waiting` { kind, label, hint }, and the card, its dialog and the Concierge prompt show that label with the hint as
// the hover. The fake core below gives the core's own texts. Fakes only: no core, no network.
const Hint = 'A card moves to Done after the Manager reviews the hand-back and a tester passes it.';
const review = { kind: 'review', label: "Handed back, waiting for the Manager's review", hint: Hint } as const;
const paused = { kind: 'review-paused', label: 'Handed back, waiting for the Manager (team paused)', hint: `${Hint} Resume team to let the Manager run.` } as const;
const finished = { kind: 'review', label: "Run finished, waiting for the Manager's review", hint: Hint } as const;

const card = (over: Record<string, unknown> = {}): BoardCard => ({
  id: 9101, team: 'payments', teamId: 'tm1', member: 'DeveloperPriya', item: 'B007', title: 'Restore the packages', body: '', status: 'handback',
  lane: 'in-progress', placed: false, awaitingManager: false, deliverable: 'ENG-D12', createdAt: '2026-11-08T10:00:00Z', updatedAt: '2026-11-08T10:00:00Z',
  trailCount: 2, ...over,
} as BoardCard);
const detail = (over: Record<string, unknown> = {}): BoardCardDetail => ({
  ...card(over), trail: [{ id: 1, at: '2026-11-08T10:00:00Z', source: 'DeveloperPriya', kind: 'handback', text: 'Done, tests pass.' }],
} as BoardCardDetail);
const lanes = [{ id: 'todo', label: 'To Do' }, { id: 'in-progress', label: 'In Progress' }, { id: 'blocked', label: 'Needs You' }, { id: 'done', label: 'Done' }] as const;

describe('cardStatusLook: a card waiting for the Manager', () => {
  it('a running team: the review label and hint, in the completed colour', () => {
    expect(cardStatusLook(card({ waiting: review }))).toEqual({ label: review.label, hint: Hint, color: StatusColor.handback, stopped: false });
  });

  it('a paused team: the paused label, and the hint says to resume the team', () => {
    const look = cardStatusLook(card({ waiting: paused }));
    expect(look.label).toBe('Handed back, waiting for the Manager (team paused)');
    expect(look.hint).toBe(`${Hint} Resume team to let the Manager run.`);
    expect(look.color).toBe('var(--status-completed)');
  });

  it('a finished run (completed) reads the core\'s own label', () => {
    expect(cardStatusLook(card({ status: 'completed', waiting: finished })).label).toBe("Run finished, waiting for the Manager's review");
  });

  it('a Done card shows neither, even if a waiting came with it', () => {
    expect(cardStatusLook(card({ status: 'done', lane: 'done', waiting: null }))).toEqual({ label: 'Done', color: StatusColor.done, stopped: false });
    expect(cardStatusLook(card({ status: 'handback', lane: 'done', waiting: review })).label).toBe('Handed back');
    expect(cardStatusLook(card({ status: 'done', lane: 'done', waiting: review })).hint).toBeUndefined();
  });

  it('a stopped run still reads Stopped', () => {
    expect(cardStatusLook(card({ status: 'stopped', waiting: review }))).toMatchObject({ label: 'Stopped', stopped: true });
  });

  it.each([
    ['missing (an older core)', {}],
    ['null', { waiting: null }],
    ['a string', { waiting: 'review' }],
    ['an unknown kind', { waiting: { kind: 'other', label: 'x', hint: 'y' } }],
    ['no label', { waiting: { kind: 'review', hint: Hint } }],
    ['an empty label', { waiting: { kind: 'review', label: '  ', hint: Hint } }],
    ['a number label', { waiting: { kind: 'review', label: 5, hint: Hint } }],
  ])('a card whose waiting is %s reads as before', (_, over) => {
    expect(cardWaiting(card(over))).toBeNull();
    expect(cardStatusLook(card(over))).toEqual({ label: 'Handed back', color: StatusColor.handback, stopped: false });
  });

  it('a hint that is not a string is an empty hint, the label still shows', () => {
    expect(cardStatusLook(card({ waiting: { kind: 'review', label: review.label, hint: 7 } }))).toMatchObject({ label: review.label, hint: '' });
  });
});

describe('the Kanban card', () => {
  it('a paused team\'s card: the paused label, the Resume team hover, and the hint for a screen reader', () => {
    const w = mount(BoardCardItem, { props: { card: card({ waiting: paused }) } });
    const s = w.get('[data-test=card-status]');
    expect(s.text()).toBe('Handed back, waiting for the Manager (team paused)');
    expect(s.attributes('title')).toBe(`${Hint} Resume team to let the Manager run.`);
    expect(s.attributes('data-waiting')).toBe('review-paused');
    expect(w.get('[data-test=card-status-hint]').text()).toBe(`${Hint} Resume team to let the Manager run.`);
    expect(w.get('button').text()).toContain('Resume team to let the Manager run.'); // the button's name carries it
  });

  it('a running team\'s card: the review label with its hover', () => {
    const w = mount(BoardCardItem, { props: { card: card({ waiting: review }) } });
    expect(w.get('[data-test=card-status]').text()).toBe("Handed back, waiting for the Manager's review");
    expect(w.get('[data-test=card-status]').attributes('title')).toBe(Hint);
  });

  it('names an identifier deliverable "ENG-D12" and an old integer one "#12"', () => {
    expect(mount(BoardCardItem, { props: { card: card() } }).text()).toContain('card 9101 · ENG-D12');
    expect(mount(BoardCardItem, { props: { card: card({ deliverable: 12 }) } }).text()).toContain('card 9101 · #12');
  });

  it('a Done card and a card without waiting: no hover, no hint, as today', () => {
    for (const c of [card({ status: 'done', lane: 'done' }), card()]) {
      const w = mount(BoardCardItem, { props: { card: c } });
      expect(w.get('[data-test=card-status]').attributes('title')).toBeUndefined();
      expect(w.get('[data-test=card-status]').attributes('data-waiting')).toBeUndefined();
      expect(w.find('[data-test=card-status-hint]').exists()).toBe(false);
      expect(w.text()).not.toContain('waiting for the Manager');
    }
    expect(mount(BoardCardItem, { props: { card: card() } }).get('[data-test=card-status]').text()).toBe('Handed back');
  });
});

describe('a card left out when its deliverable ended', () => {
  const left = { kind: 'left-out', label: 'Left out when deliverable 12 completed', hint: 'Nobody works this card any more.' } as const;

  it('reads the left-out label for a card of any status outside Done, never "waiting for the Manager"', () => {
    for (const status of ['handback', 'completed', 'blocked', 'failed', 'running']) {
      const look = cardStatusLook(card({ status, waiting: left }));
      expect(look.label).toBe('Left out when deliverable 12 completed');
      expect(look.hint).toBe(left.hint);
    }
    expect(cardStatusLook(card({ status: 'handback', lane: 'done', waiting: left })).label).toBe('Handed back');
  });

  it('shows the label and both actions on the card; Move to Done moves it, Give back asks the Manager', async () => {
    const calls: { method: string; params: Record<string, unknown> }[] = [];
    (globalThis as unknown as { window: { yawble?: unknown } }).window.yawble = { call: async (method: string, params: Record<string, unknown>) => { calls.push({ method, params }); return {}; } };
    const w = mount(BoardCardItem, { props: { card: card({ waiting: left }) } });
    expect(w.get('[data-test=card-status]').text()).toBe('Left out when deliverable 12 completed');
    expect(w.get('[data-test=card-status]').attributes('data-waiting')).toBe('left-out');
    expect(w.get('[data-test=left-out-done]').text()).toBe('Move to Done');
    expect(w.get('[data-test=left-out-back]').text()).toBe('Give back to Developer Priya');

    await w.get('[data-test=left-out-done]').trigger('click');
    await flushPromises();
    expect(calls[0]).toEqual({ method: 'board.move', params: { id: 9101, lane: 'done', note: 'Left out when deliverable 12 completed' } });
    await w.get('[data-test=left-out-back]').trigger('click');
    await flushPromises();
    expect(calls[1].method).toBe('board.comment');
    expect(String(calls[1].params.text)).toContain('Give this card back to Developer Priya');
    expect(w.emitted('open')).toBeUndefined(); // neither action opens the card
    expect(w.emitted('changed')).toHaveLength(2);
  });

  it('an action that fails shows the refusal and does not announce a change', async () => {
    (globalThis as unknown as { window: { yawble?: unknown } }).window.yawble = { call: async () => { throw new Error('the card is in that lane already'); } };
    const w = mount(BoardCardItem, { props: { card: card({ waiting: left }) } });
    await w.get('[data-test=left-out-done]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=left-out-error]').text()).toContain('the card is in that lane already');
    expect(w.emitted('changed')).toBeUndefined();
  });

  it('a card with no member offers Give back to a member; a review wait and a Done card show no actions', () => {
    expect(mount(BoardCardItem, { props: { card: card({ member: null, waiting: left }) } }).get('[data-test=left-out-back]').text()).toBe('Give back to a member');
    for (const c of [card({ waiting: review }), card({ status: 'done', lane: 'done', waiting: left }), card()]) {
      expect(mount(BoardCardItem, { props: { card: c } }).find('[data-test=left-out-actions]').exists()).toBe(false);
    }
  });
});

describe('the board, the card dialog and the Concierge prompt', () => {
  beforeEach(() => { discussRequest.value = null; });

  it('the board shows each card as the core says it', async () => {
    const cards = [
      card({ waiting: paused }),
      card({ id: 9102, waiting: review }),
      card({ id: 9103, status: 'done', lane: 'done', waiting: null }),
      card({ id: 9104 }),
    ];
    const api = {
      call: async (method: string) => {
        if (method === 'board.list') return { lanes, cards, teams: [{ id: 'tm1', name: 'payments' }] };
        throw new Error(method);
      },
      onEvent: () => () => {},
    } as unknown as YawbleApi;
    const w = mount(BoardView, { props: { api, pollMs: 60_000 } });
    await flushPromises();
    const status = (id: number) => w.get(`[data-test=board-card-${id}] [data-test=card-status]`).text();
    expect(status(9101)).toBe('Handed back, waiting for the Manager (team paused)');
    expect(status(9102)).toBe("Handed back, waiting for the Manager's review");
    expect(status(9103)).toBe('Done');
    expect(status(9104)).toBe('Handed back');
    w.unmount();
  });

  it('the dialog names an identifier deliverable "ENG-D12" and an old integer one "#12"', async () => {
    for (const [id, text] of [['ENG-D12', 'deliverable ENG-D12'], [12, 'deliverable #12']] as const) {
      const api = { call: async (m: string) => (m === 'board.card' ? detail({ deliverable: id }) : null), onEvent: () => () => {} } as unknown as YawbleApi;
      const w = mount(CardPanel, { props: { id: 9101, lanes: [...lanes], api } });
      await flushPromises();
      expect(w.text()).toContain(text);
      w.unmount();
    }
  });

  it('the dialog: the label in its chip with the hover; Discuss with the Concierge says the same label', async () => {
    const api = { call: async (m: string) => (m === 'board.card' ? detail({ waiting: paused }) : null), onEvent: () => () => {} } as unknown as YawbleApi;
    const w = mount(CardPanel, { props: { id: 9101, lanes: [...lanes], api } });
    await flushPromises();
    const chip = w.get('[data-test=card-status-chip]');
    expect(chip.text()).toBe('Handed back, waiting for the Manager (team paused)');
    expect(chip.attributes('title')).toBe(`${Hint} Resume team to let the Manager run.`);
    expect(w.get('[data-test=card-status-hint]').text()).toBe(`${Hint} Resume team to let the Manager run.`);
    await w.get('[data-test=card-discuss]').trigger('click');
    expect(discussRequest.value!.text).toContain('Handed back, waiting for the Manager (team paused), in In Progress');
    w.unmount();
  });

  it('the dialog of a card without waiting reads as today', async () => {
    const api = { call: async (m: string) => (m === 'board.card' ? detail() : null), onEvent: () => () => {} } as unknown as YawbleApi;
    const w = mount(CardPanel, { props: { id: 9101, lanes: [...lanes], api } });
    await flushPromises();
    expect(w.get('[data-test=card-status-chip]').text()).toBe('Handed back');
    expect(w.get('[data-test=card-status-chip]').attributes('title')).toBeUndefined();
    expect(w.find('[data-test=card-status-hint]').exists()).toBe(false);
    w.unmount();
  });
});
