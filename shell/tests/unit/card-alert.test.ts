// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import BoardView from '../../src/renderer/src/board/BoardView.vue';
import AlertMark from '../../src/renderer/src/components/AlertMark.vue';
import { alertKindSays, bindAlertOpener, cardIdOf, opensCard, opensNeedsYou, shownAlerts } from '../../src/renderer/src/teamAlerts';
import type { BoardCard, BoardCardDetail, TeamAlert } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// A card alert says "Card not done" and opens the board at its team with that card open (the alert's cardId); one
// without cardId opens the team's board. Fakes only.
const alert = (kind: string, over: Partial<TeamAlert> = {}): TeamAlert =>
  ({ kind, title: 'Ship it', team: 'payments', teamId: 'tm-pay', at: null, ...over });

afterEach(() => { shownAlerts.value = []; bindAlertOpener(null); });

describe('the words and the opening rule', () => {
  it('says card and release in their own words; only an unknown kind reads Needs you', () => {
    expect(alertKindSays('card')).toBe('Card not done');
    expect(alertKindSays('release')).toBe('Release setup');
    expect(alertKindSays('something-new')).toBe('Needs you');
  });

  it('a card alert is its own rule; blocked and stalled keep Needs You; cardId must be an identifier string, an old integer opens the board of the team', () => {
    expect(opensCard(alert('card'))).toBe(true);
    expect(opensCard(alert('question'))).toBe(false);
    expect(opensNeedsYou(alert('blocked'))).toBe(true);
    expect(opensNeedsYou(alert('card'))).toBe(false);
    expect(cardIdOf(alert('card', { cardId: 'ENG-3' }))).toBe('ENG-3');
    expect(cardIdOf(alert('card'))).toBeNull();
    expect(cardIdOf({ cardId: 7 as unknown as string })).toBeNull();
    expect(cardIdOf({ cardId: '' })).toBeNull();
  });
});

describe('the sidebar mark', () => {
  it('opens the team\'s card alert as the bell does, and does not reach the row', async () => {
    const card = alert('card', { cardId: 'ENG-3' });
    shownAlerts.value = [alert('question'), card];
    const opened: TeamAlert[] = [];
    bindAlertOpener((a) => opened.push(a));
    let row = 0;
    const w = mount({ components: { AlertMark }, template: '<button @click="row()"><AlertMark :count="2" team-id="tm-pay" /></button>', setup: () => ({ row: () => { row++; } }) });
    await w.get('[data-test=alert-mark]').trigger('click');
    expect(opened).toEqual([card]);
    expect(row).toBe(0);
    w.unmount();
  });

  it('a team without a card alert leaves the click to its row', async () => {
    shownAlerts.value = [alert('question')];
    const opened: TeamAlert[] = [];
    bindAlertOpener((a) => opened.push(a));
    let row = 0;
    const w = mount({ components: { AlertMark }, template: '<button @click="row()"><AlertMark :count="1" team-id="tm-pay" /></button>', setup: () => ({ row: () => { row++; } }) });
    await w.get('[data-test=alert-mark]').trigger('click');
    expect(opened).toEqual([]);
    expect(row).toBe(1);
    w.unmount();
  });
});

describe('the board opened from a card alert', () => {
  const lanes = [{ id: 'todo', label: 'To Do' }, { id: 'done', label: 'Done' }];
  const card = { id: 2400, team: 'payments', teamId: 'tm-pay', member: 'M', item: '', title: 'Restore', body: '', status: 'handback', lane: 'todo', placed: false,
    awaitingManager: false, deliverable: 'ENG-D1', createdAt: '2026-11-08T10:00:00Z', updatedAt: '2026-11-08T10:00:00Z', trailCount: 0 } as unknown as BoardCard;
  const api = {
    call: async (m: string) => {
      if (m === 'board.list') return { lanes, cards: [card], teams: [{ id: 'tm-pay', name: 'payments' }] };
      if (m === 'board.card') return { ...card, trail: [] } as unknown as BoardCardDetail;
      return null;
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;

  it('with a cardId the card panel is open at that card and the request is handed back', async () => {
    const w = mount(BoardView, { props: { api, pollMs: 60_000, teamId: 'tm-pay', cardId: 'ENG-3' } });
    await flushPromises();
    expect(w.findComponent({ name: 'CardPanel' }).exists()).toBe(true);
    expect(w.findComponent({ name: 'CardPanel' }).props('id')).toBe('ENG-3');
    expect(w.emitted('cardShown')).toHaveLength(1);
    w.unmount();
  });

  it('without a cardId the board shows with no card open', async () => {
    const w = mount(BoardView, { props: { api, pollMs: 60_000, teamId: 'tm-pay' } });
    await flushPromises();
    expect(w.findComponent({ name: 'CardPanel' }).exists()).toBe(false);
    expect(w.emitted('cardShown')).toBeUndefined();
    w.unmount();
  });
});
