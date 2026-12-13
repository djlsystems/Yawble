import { computed, ref, type Ref } from 'vue';
import type { GripStore } from './gripStore';

/**
 * The width of the file list in the documents browser (the Documents page and a team's Documents dialog share it),
 * dragged by the handle in the gap between the list and the reader (TileGrip). Same pattern as the Scripts page's
 * panes: one shared reactive width, a preview while dragging, saved on release in this viewer's storage (a blocked
 * storage just means the default next time), double-click for the default. The reader always keeps READER_MIN_W.
 */
export const DOCS_LIST_MIN_W = 120;
export const DOCS_LIST_MAX_W = 4000;
/** The list's width before any drag: what the list had before it could be dragged. */
export const DOCS_LIST_DEFAULT_W = 400;
/** What the reader (or the editor) keeps however the list is dragged. */
export const READER_MIN_W = 240;
/** The gap between the list and the reader, which is the handle's hit area. */
export const DOCS_GAP = 12;
const KEY = 'yawble.docsListWidth';

const clamp = (n: number, lo: number, hi: number): number => Math.min(hi, Math.max(lo, Math.round(Number.isFinite(n) ? n : lo)));
export const clampDocsList = (w: number): number => clamp(w, DOCS_LIST_MIN_W, DOCS_LIST_MAX_W);

function load(): number {
  try {
    const raw = localStorage.getItem(KEY);
    const w = raw == null ? NaN : Number(raw);
    if (raw != null && raw.trim() !== '' && Number.isFinite(w)) return clampDocsList(w);
  } catch { /* default */ }
  return DOCS_LIST_DEFAULT_W;
}

/** The width last chosen (dragged or kept), before the room a browser has is taken into account. */
export const docsListWidth = ref<number>(load());

/** The widest the list can be in a row this wide (Infinity: not measured yet): what leaves the reader its minimum. */
export function docsListRoom(row: number): number {
  if (!Number.isFinite(row)) return DOCS_LIST_MAX_W;
  return Math.max(DOCS_LIST_MIN_W, Math.min(DOCS_LIST_MAX_W, Math.round(row - READER_MIN_W - DOCS_GAP)));
}

/** The width as drawn in a row this wide: the chosen width, narrowed so the reader keeps its minimum. */
export function fitDocsList(want: number, row: number): number {
  return clamp(want, DOCS_LIST_MIN_W, docsListRoom(row));
}

function keep(): void { try { localStorage.setItem(KEY, String(docsListWidth.value)); } catch { /* not kept */ } }

/** Sets the width (clamped to the room in a row this wide) without saving: used while dragging. */
export function previewDocsList(w: number, row = Infinity): void { docsListWidth.value = fitDocsList(w, row); }

/** Sets the width (clamped to the room in a row this wide) and keeps it. */
export function setDocsList(w: number, row = Infinity): void { docsListWidth.value = fitDocsList(w, row); keep(); }

/** Puts the list back at its default width; nothing is kept. */
export function resetDocsList(): void {
  docsListWidth.value = DOCS_LIST_DEFAULT_W;
  try { localStorage.removeItem(KEY); } catch { /* ignore */ }
}

/** Re-reads the saved width (a fresh start; tests use it to show the width survives a restart). */
export function reloadDocsList(): void { docsListWidth.value = load(); }

/**
 * What the handle right of the file list resizes (data-test docs-list-handle-w), for one browser: `row` is the width
 * of that browser's list-and-reader row (Infinity until measured), so the dialog and the page each fit the one shared
 * width to their own room.
 */
export function docsListStore(row: Readonly<Ref<number>>): GripStore {
  const width = computed(() => fitDocsList(docsListWidth.value, row.value));
  return {
    noun: 'the file list', label: 'the file list', testId: 'docs-list', width, size: computed(() => ({ w: width.value, h: 0 })),
    limits: { minW: DOCS_LIST_MIN_W, maxW: DOCS_LIST_MAX_W, minH: 0, maxH: 0 },
    preview: (s) => previewDocsList(s.w, row.value), commit: () => setDocsList(docsListWidth.value, row.value),
    reset: resetDocsList, set: (s) => setDocsList(s.w, row.value),
  };
}
