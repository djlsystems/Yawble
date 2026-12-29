import { reactive } from 'vue';
import type { BacklogType } from '../../../shared/coreTypes';

/**
 * What the person typed on the Backlog page and has not saved yet, kept here (not in the page) so that leaving the
 * page and coming back finds it again: the Add item form (open or closed, its title and spec) and the opened item's
 * unsaved title and spec. Add or Cancel clears the new item; Save, Discard, closing the item, or the item leaving the
 * list (archived, deleted) clears its edits.
 */
/** The Add item form: its title, spec, type ('' until the person picks one) and the team it is meant for ('' for none). */
export type NewItemDraft = { title: string; body: string; type: BacklogType | ''; team: string };
export const emptyNewItem = (): NewItemDraft => ({ title: '', body: '', type: '', team: '' });

export interface BacklogDraft {
  adding: boolean;
  draft: NewItemDraft;
  /** The opened item's unsaved edits (null when it has none). */
  edit: { id: number; title: string; body: string } | null;
  /** The last Item link the page acted on: coming back does not act on it again over the unsaved edits. */
  focusSeq: number | null;
}

export const backlogDraft = reactive<BacklogDraft>({ adding: false, draft: emptyNewItem(), edit: null, focusSeq: null });

/** Forget everything kept (tests start from an empty page). */
export function resetBacklogDraft() {
  backlogDraft.adding = false;
  backlogDraft.draft = emptyNewItem();
  backlogDraft.edit = null;
  backlogDraft.focusSeq = null;
}
