import type { Ident } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { callByName } from '../api';

/** Moves a card left out of Done when its deliverable ended to Done; the note says why on its trail. */
export const moveLeftOutToDone = (api: YawbleApi, id: number | Ident, note: string) =>
  callByName(api, 'board.move', { id, lane: 'done', note });
