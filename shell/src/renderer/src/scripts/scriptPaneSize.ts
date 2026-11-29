import { computed, ref } from 'vue';
import type { GripStore } from '../gripStore';

/**
 * The widths of the designer's side panes on the Scripts page: the files list on the left and the code concierge on the
 * right, each dragged by the handle in the gap beside it (TileGrip). Same pattern as teamTileSize.ts: a shared reactive
 * value, a preview while dragging, saved on release in this viewer's storage (a blocked storage just means the default
 * next time), double-click for the default. The editor between them always keeps EDITOR_MIN_W.
 */
/** One smallest and one largest width for every pane, the editor included: a pane can be dragged down to a sliver or out to almost the whole row. */
export const PANE_MIN_W = 48;
export const PANE_MAX_W = 4000;
export const FILES_MIN_W = PANE_MIN_W;
export const FILES_MAX_W = PANE_MAX_W;
export const FILES_DEFAULT_W = 220;
export const CODE_MIN_W = PANE_MIN_W;
export const CODE_MAX_W = PANE_MAX_W;
export const CODE_DEFAULT_W = 340;
/** What the editor keeps however the panes are dragged. */
export const EDITOR_MIN_W = PANE_MIN_W;
/** The gap between two panes, which is the handle's hit area. */
export const PANE_GAP = 14;
const KEY = 'yawble.scriptPanes';

export interface ScriptPanes { files: number; code: number }
const clamp = (n: number, lo: number, hi: number): number => Math.min(hi, Math.max(lo, Math.round(Number.isFinite(n) ? n : lo)));
export const clampPanes = (p: ScriptPanes): ScriptPanes => ({ files: clamp(p.files, FILES_MIN_W, FILES_MAX_W), code: clamp(p.code, CODE_MIN_W, CODE_MAX_W) });

function load(): ScriptPanes {
  try {
    const p = JSON.parse(localStorage.getItem(KEY) ?? 'null') as Partial<ScriptPanes> | null;
    if (p && Number.isFinite(p.files) && Number.isFinite(p.code)) return clampPanes({ files: p.files as number, code: p.code as number });
  } catch { /* default */ }
  return { files: FILES_DEFAULT_W, code: CODE_DEFAULT_W };
}

/** The widths last chosen (dragged or kept), before the room the page has is taken into account. */
export const scriptPanes = ref<ScriptPanes>(load());
/** The width of the row the panes share (Infinity until it is measured), and whether the code concierge is in it. Set by the Scripts page. */
export const paneRowWidth = ref(Infinity);
export const codePaneShown = ref(true);

/**
 * The widths as drawn: never so wide that the editor has less than EDITOR_MIN_W. The code concierge gives way first
 * (down to its minimum), then the files list.
 */
export const renderedPanes = computed<ScriptPanes>(() => {
  const want = clampPanes(scriptPanes.value);
  const row = paneRowWidth.value;
  if (!Number.isFinite(row)) return want;
  const shown = codePaneShown.value;
  const code = shown ? clamp(want.code, CODE_MIN_W, Math.max(CODE_MIN_W, row - EDITOR_MIN_W - want.files - 2 * PANE_GAP)) : want.code;
  const files = clamp(want.files, FILES_MIN_W, Math.max(FILES_MIN_W, row - EDITOR_MIN_W - PANE_GAP - (shown ? code + PANE_GAP : 0)));
  return { files, code };
});

/** The widest each pane can be dragged now: its own limit, and what leaves the editor its minimum beside the other pane as drawn. */
function room(which: keyof ScriptPanes): number {
  const max = which === 'files' ? FILES_MAX_W : CODE_MAX_W;
  const min = which === 'files' ? FILES_MIN_W : CODE_MIN_W;
  const row = paneRowWidth.value;
  if (!Number.isFinite(row)) return max;
  const other = which === 'files' ? (codePaneShown.value ? renderedPanes.value.code + PANE_GAP : 0) : renderedPanes.value.files + PANE_GAP;
  return Math.max(min, Math.min(max, Math.round(row - EDITOR_MIN_W - PANE_GAP - other)));
}

function fit(which: keyof ScriptPanes, w: number): ScriptPanes {
  const min = which === 'files' ? FILES_MIN_W : CODE_MIN_W;
  return { ...scriptPanes.value, [which]: clamp(w, min, room(which)) };
}

function keep(): void { try { localStorage.setItem(KEY, JSON.stringify(scriptPanes.value)); } catch { /* not kept */ } }

/** Sets one pane's width (clamped) without saving: used while dragging. */
export function previewScriptPane(which: keyof ScriptPanes, w: number): void { scriptPanes.value = fit(which, w); }

/** Sets one pane's width (clamped) and keeps it. */
export function setScriptPane(which: keyof ScriptPanes, w: number): void { scriptPanes.value = fit(which, w); keep(); }

/** Puts one pane back at its default width; with both at their defaults nothing is kept. */
export function resetScriptPane(which: keyof ScriptPanes): void {
  scriptPanes.value = { ...scriptPanes.value, [which]: which === 'files' ? FILES_DEFAULT_W : CODE_DEFAULT_W };
  if (scriptPanes.value.files === FILES_DEFAULT_W && scriptPanes.value.code === CODE_DEFAULT_W) { try { localStorage.removeItem(KEY); } catch { /* ignore */ } }
  else keep();
}

/** Re-reads the saved widths (a fresh start of the page; tests use it to show the widths survive a remount). */
export function reloadScriptPanes(): void { scriptPanes.value = load(); }

function store(which: keyof ScriptPanes, label: string, testId: string, minW: number, maxW: number): GripStore {
  const width = computed(() => renderedPanes.value[which]);
  return {
    noun: label, label, testId, width, size: computed(() => ({ w: width.value, h: 0 })),
    limits: { minW, maxW, minH: 0, maxH: 0 },
    preview: (s) => previewScriptPane(which, s.w), commit: () => setScriptPane(which, scriptPanes.value[which]),
    reset: () => resetScriptPane(which), set: (s) => setScriptPane(which, s.w),
  };
}

/** What the handle right of the files list resizes (data-test script-files-handle-w). */
export const filesPaneStore = store('files', 'the files list', 'script-files', FILES_MIN_W, FILES_MAX_W);
/** What the handle left of the code concierge resizes (data-test script-code-handle-w); TileGrip takes it reversed. */
export const codePaneStore = store('code', 'the Concierge pane', 'script-code-pane', CODE_MIN_W, CODE_MAX_W);
