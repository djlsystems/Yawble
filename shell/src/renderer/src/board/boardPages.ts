import type { BoardClearedPage, BoardList, BoardListParams } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';

/**
 * The board's reads in pages. The poll reads the uncleared cards only, with Done capped to its newest cards
 * (doneLimit raises the cap); the cleared cards are read on their own, newest first, a page at a time.
 */

/** How many Done cards the poll asks for at first, and how many more each "Show more" adds. */
export const DonePage = 200;
/** How many cleared cards one page of "Show cleared" reads. */
export const ClearedPage = 50;

/** The poll's params: a team's cards only, Done capped to doneLimit. */
export type BoardPollParams = Pick<BoardListParams, 'team' | 'doneLimit'>;
/** One page of cleared cards: the first, or the one after `before` (the previous page's next); q searches them. */
export type ClearedParams = Pick<BoardListParams, 'team' | 'limit' | 'q'> & { before?: string };

/** Drops the params left unset, so the core sees only what was chosen. */
function given(params: BoardListParams): BoardListParams {
  return Object.fromEntries(Object.entries(params).filter(([, v]) => v !== undefined && v !== ''));
}

/** The poll: the uncleared cards (team: that team's only), Done capped to doneLimit (the core's own cap when unset). */
export async function listBoard(api: YawbleApi, params: BoardPollParams): Promise<BoardList> {
  const list = await api.call('board.list', given(params));
  if (!('lanes' in list)) throw new Error('The core answered the board with a page of cleared cards.');
  return list;
}

/** A page of cleared cards, newest first: the first page, or the one after `before`; q searches them. */
export async function listCleared(api: YawbleApi, params: ClearedParams): Promise<BoardClearedPage> {
  const page: Partial<BoardList & BoardClearedPage> = await api.call('board.list', { cleared: true, ...given(params) });
  return { cards: page.cards ?? [], clearedCount: page.clearedCount ?? 0, next: page.next ?? null };
}
