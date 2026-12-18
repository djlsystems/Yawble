// @vitest-environment happy-dom
// The Deliverables page's pane: a card row whose card waits for the Manager (the core's `waiting` on deliverables.get's
// cards) reads as the board's card does: the core's label in the status colour, its hint as the hover and for screen
// readers. Without `waiting` (an older core, a Done card, any other status) the row reads the plain status word.
import { enableAutoUnmount } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import type { CardWaiting, DeliverableCardRow, DeliverableDetail } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import { cardStatusLook } from '../../src/renderer/src/board/cards';
import { mountPane, paneRow } from './deliverable-pane-fake';

const Hint = 'A card moves to Done after the Manager reviews the hand-back and a tester passes it.';
const review: CardWaiting = { kind: 'review', label: "Handed back, waiting for the Manager's review", hint: Hint };
const paused: CardWaiting = { kind: 'review-paused', label: 'Run finished, waiting for the Manager (team paused)', hint: `${Hint} Resume team to let the Manager run.` };

const row = (id: number, lane: DeliverableCardRow['lane'], status: string, waiting?: CardWaiting | null): DeliverableCardRow =>
  ({ id: `ENG-${id}`, title: `Card title ${id}`, lane, member: 'DeveloperAda', status, time: null, ...(waiting === undefined ? {} : { waiting }) });

function core(cards: DeliverableCardRow[]): YawbleApi {
  const deliverable = paneRow({ id: 'ENG-D40' });
  return {
    call: async (method: string) =>
      method === 'deliverables.get' ? ({ deliverable, cards, messages: [], spec: null, backlog: true } satisfies DeliverableDetail) : {},
    onEvent: () => () => {},
  } as unknown as YawbleApi;
}

async function pane(cards: DeliverableCardRow[]) {
  const w = await mountPane(paneRow({ id: 'ENG-D40' }), core(cards));
  const card = (id: number) => w.get(`[data-test=deliverable-pane-card][data-id="ENG-${id}"]`);
  return { w, card };
}

enableAutoUnmount(afterEach);
afterEach(() => { document.body.innerHTML = ''; });

describe('the pane card row and the waiting label', () => {
  it('a handed-back card outside Done reads the core\'s label in the status colour, with its hint as the hover and for screen readers', async () => {
    const { card } = await pane([row(41, 'in-progress', 'handback', review)]);
    const status = card(41).get('[data-test=deliverable-pane-card-status]');
    expect(status.text()).toBe("Handed back, waiting for the Manager's review");
    expect(status.attributes('title')).toBe(Hint);
    expect(status.attributes('data-waiting')).toBe('review');
    expect(status.attributes('style')).toContain('var(--status-completed)');
    expect(card(41).get('[data-test=deliverable-pane-card-status-hint]').text()).toBe(Hint);
    expect(card(41).get('.cwho').text()).toBe("Developer Ada · Handed back, waiting for the Manager's review");
  });

  it('reads the same text, colour and hint as the board card (cardStatusLook) for the same card, paused team too', async () => {
    const { card } = await pane([row(42, 'todo', 'completed', paused), row(43, 'blocked', 'handback', review)]);
    for (const [id, status, lane, waiting] of [[42, 'completed', 'todo', paused], [43, 'handback', 'blocked', review]] as const) {
      const look = cardStatusLook({ status, lane, waiting });
      const s = card(id).get('[data-test=deliverable-pane-card-status]');
      expect(s.text()).toBe(look.label);
      expect(s.attributes('title')).toBe(look.hint);
      expect(s.attributes('style')).toContain(look.color);
      expect(s.attributes('data-waiting')).toBe(waiting.kind);
    }
  });

  it('a card left out when the deliverable ended reads the left-out label, with Move to Done and Give back on its row', async () => {
    const left: CardWaiting = { kind: 'left-out', label: 'Left out when deliverable 40 expired', hint: 'Nobody works this card any more.' };
    const { card } = await pane([row(51, 'blocked', 'failed', left), row(52, 'done', 'done', null)]);
    expect(card(51).get('[data-test=deliverable-pane-card-status]').text()).toBe('Left out when deliverable 40 expired');
    expect(card(51).get('[data-test=deliverable-pane-card-status]').attributes('data-waiting')).toBe('left-out');
    expect(card(51).get('[data-test=left-out-done]').text()).toBe('Move to Done');
    expect(card(51).get('[data-test=left-out-back]').text()).toBe('Give back to Developer Ada');
    expect(card(52).find('[data-test=left-out-actions]').exists()).toBe(false);
  });

  it('with no waiting (an older core, null, a Done card, another status or a malformed one) reads the plain status word, no hover', async () => {
    const { card } = await pane([
      row(44, 'in-progress', 'handback'), // an older core: no field
      row(45, 'todo', 'completed', null),
      row(46, 'done', 'handback', review), // a Done card never waits
      row(47, 'in-progress', 'running', review), // another status never waits
      row(48, 'in-progress', 'handback', { kind: 'later', label: 'x', hint: '' } as unknown as CardWaiting),
      row(49, 'in-progress', 'handback', { kind: 'review', label: '  ', hint: Hint }),
    ]);
    const words: Record<number, string> = { 44: 'Handed back', 45: 'Completed', 46: 'Handed back', 47: 'Running', 48: 'Handed back', 49: 'Handed back' };
    for (const [id, word] of Object.entries(words)) {
      const c = card(Number(id));
      expect(c.find('[data-test=deliverable-pane-card-status]').exists()).toBe(false);
      expect(c.find('[data-test=deliverable-pane-card-status-hint]').exists()).toBe(false);
      expect(c.get('.cwho').text()).toBe(`Developer Ada · ${word}`);
      expect(c.find('[title]').exists()).toBe(false);
    }
  });
});
