import type { BoardCard, BoardList } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';

/**
 * The board's reads in pages. The poll reads the uncleared cards only, with Done capped to its newest cards
 * (doneLimit raises the cap); the cleared cards are read on their own, newest first, a page at a time.
 */

/** How many Done cards the poll asks for at first, and how many more each "Show more" adds. */
export const DonePage = 200;
/** How many cleared cards one page of "Show cleared" reads. */
export const ClearedPage = 50;

/** The poll's answer: the board, how many Done cards there are in all and whether some are left out. */
export interface BoardPollList extends BoardList {
  doneTotal?: number;
  doneMore?: boolean;
}
/** One page of cleared cards; next is the cursor for the page after it (null: none left). */
export interface ClearedCardsPage {
  cards: BoardCard[];
  clearedCount?: number;
  next: string | number | null;
}

export interface BoardPollParams { team?: string; doneLimit?: number }
export interface ClearedParams { team?: string; limit?: number; before?: string | number; q?: string }

type ListCall = (method: 'board.list', params: Record<string, unknown>) => Promise<unknown>;
const listCall = (api: YawbleApi): ListCall => api.call.bind(api) as unknown as ListCall;

/** Drops the params left unset, so the core sees only what was chosen. */
function given<T extends object>(params: T): Record<string, unknown> {
  return Object.fromEntries(Object.entries(params).filter(([, v]) => v !== undefined && v !== ''));
}

/** The poll: the uncleared cards (team: that team's only), Done capped to doneLimit (the core's own cap when unset). */
export async function listBoard(api: YawbleApi, params: BoardPollParams): Promise<BoardPollList> {
  return await listCall(api)('board.list', given(params)) as BoardPollList;
}

/** A page of cleared cards, newest first: the first page, or the one after `before`; q searches them. */
export async function listCleared(api: YawbleApi, params: ClearedParams): Promise<ClearedCardsPage> {
  const page = await listCall(api)('board.list', { cleared: true, ...given(params) }) as Partial<ClearedCardsPage>;
  return { cards: page.cards ?? [], clearedCount: page.clearedCount, next: page.next ?? null };
}
