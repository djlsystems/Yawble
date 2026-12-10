import { computed, getCurrentInstance, onBeforeUnmount, ref, watch, type ComputedRef, type Ref } from 'vue';
import type { GripStore } from '../gripStore';

/**
 * The width of an opened item's pane on the right of a list page (Deliverables, Backlog), dragged by the handle in the
 * gap on its left (TileGrip, reversed). Same pattern as the Scripts page's panes (scriptPaneSize.ts): a shared reactive
 * width, a preview while dragging, saved on release in this viewer's storage under the page's own key (a blocked storage
 * just means the default next time), double-click for the default. The list beside it always keeps its minimum: the
 * row is measured (watchRow) and the pane as drawn gives way in a narrow window, while the width chosen is kept.
 */
/** The gap between the list and the pane, which is the handle's hit area. */
export const ITEM_PANE_GAP = 14;

export interface ItemPaneOptions {
  /** The storage key. */
  key: string;
  /** The width before any drag: the pane's width before it could be dragged. */
  defaultW: number;
  minW: number;
  maxW: number;
  /** What the list beside the pane keeps however the pane is dragged. */
  listMinW: number;
  /** The handle's name ("Resize <label>: width") and its data-test prefix (<testId>-handle-w). */
  label: string;
  testId: string;
}

export interface ItemPaneSize {
  readonly options: ItemPaneOptions;
  /** The width last chosen (dragged or kept), before the room the row has is taken into account. */
  wanted: Ref<number>;
  /** The width of the row the list and the pane share (Infinity until it is measured). */
  rowWidth: Ref<number>;
  /** The width as drawn: never so wide that the list has less than its minimum. */
  rendered: ComputedRef<number>;
  /** The split's columns while the pane is open beside the list. */
  columns: ComputedRef<string>;
  preview: (w: number) => void;
  set: (w: number) => void;
  reset: () => void;
  /** Re-reads the kept width (a fresh start; tests use it to show the width survives a remount). */
  reload: () => void;
  store: GripStore;
  /** Measures the row the element is (now and as it is resized) for as long as the calling component is mounted. */
  watchRow: (el: Ref<HTMLElement | null>) => void;
}

const clamp = (n: number, lo: number, hi: number): number => Math.min(hi, Math.max(lo, Math.round(Number.isFinite(n) ? n : lo)));

export function itemPaneSize(o: ItemPaneOptions): ItemPaneSize {
  const load = (): number => {
    try {
      const v = JSON.parse(localStorage.getItem(o.key) ?? 'null') as unknown;
      if (typeof v === 'number' && Number.isFinite(v)) return clamp(v, o.minW, o.maxW);
    } catch { /* default */ }
    return o.defaultW;
  };
  const wanted = ref(load());
  const rowWidth = ref(Infinity);
  /** The widest the pane can be now: its own limit, and what leaves the list its minimum. */
  const room = (): number => {
    const row = rowWidth.value;
    return Number.isFinite(row) ? Math.max(o.minW, Math.min(o.maxW, Math.round(row - o.listMinW - ITEM_PANE_GAP))) : o.maxW;
  };
  const rendered = computed(() => clamp(wanted.value, o.minW, room()));
  const columns = computed(() => `minmax(0, 1fr) ${rendered.value}px`);
  const keep = (): void => { try { localStorage.setItem(o.key, JSON.stringify(wanted.value)); } catch { /* not kept */ } };
  const preview = (w: number): void => { wanted.value = clamp(w, o.minW, room()); };
  const set = (w: number): void => { preview(w); keep(); };
  const reset = (): void => { wanted.value = o.defaultW; try { localStorage.removeItem(o.key); } catch { /* ignore */ } };
  const reload = (): void => { wanted.value = load(); };
  const width = computed(() => rendered.value);
  const store: GripStore = {
    noun: o.label, label: o.label, testId: o.testId, width, size: computed(() => ({ w: width.value, h: 0 })),
    limits: { minW: o.minW, maxW: o.maxW, minH: 0, maxH: 0 },
    preview: (s) => preview(s.w), commit: () => set(wanted.value), reset, set: (s) => set(s.w),
  };
  function watchRow(el: Ref<HTMLElement | null>): void {
    let observer: ResizeObserver | null = null;
    const stop = watch(el, (node) => {
      observer?.disconnect();
      observer = null;
      if (!node) { rowWidth.value = Infinity; return; }
      const measure = () => { rowWidth.value = node.clientWidth > 0 ? node.clientWidth : Infinity; };
      measure();
      if (typeof ResizeObserver !== 'undefined') { observer = new ResizeObserver(measure); observer.observe(node); }
    }, { immediate: true, flush: 'post' });
    if (getCurrentInstance()) onBeforeUnmount(() => { stop(); observer?.disconnect(); observer = null; rowWidth.value = Infinity; });
  }
  return { options: o, wanted, rowWidth, rendered, columns, preview, set, reset, reload, store, watchRow };
}

/** The Deliverables page's deliverable pane (data-test deliverable-pane-handle-w). */
export const DELIVERABLE_PANE_DEFAULT_W = 420;
export const DELIVERABLE_PANE_MIN_W = 280;
export const DELIVERABLE_PANE_MAX_W = 4000;
export const DELIVERABLES_LIST_MIN_W = 320;
export const deliverablePane = itemPaneSize({
  key: 'yawble.deliverablePaneW', defaultW: DELIVERABLE_PANE_DEFAULT_W, minW: DELIVERABLE_PANE_MIN_W, maxW: DELIVERABLE_PANE_MAX_W,
  listMinW: DELIVERABLES_LIST_MIN_W, label: 'the deliverable pane', testId: 'deliverable-pane',
});
