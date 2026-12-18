// @vitest-environment happy-dom
// The Backlog page's opened item pane is dragged wider or narrower by the handle in the gap on its left (TileGrip,
// reversed), stepped with the arrow keys, put back by a double-click, kept for the next visit and when the item is
// closed and another opened, and never so wide that the list has less than its minimum. A phone keeps today's layout
// with no handle. Fakes only.
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { defineComponent, h, ref } from 'vue';
import BacklogView from '../../src/renderer/src/board/BacklogView.vue';
import { resetBacklogDraft } from '../../src/renderer/src/board/backlogDraft';
import {
  BACKLOG_LIST_MIN_W, BACKLOG_PANE_DEFAULT_W, BACKLOG_PANE_MAX_W, BACKLOG_PANE_MIN_W, backlogPane,
} from '../../src/renderer/src/board/backlogPaneSize';
import { ITEM_PANE_GAP, deliverablePane } from '../../src/renderer/src/deliverables/deliverablePaneSize';
import type { TeamSummary } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

const KEY = 'yawble.backlogPaneW';
const item = (id: number) => ({
  id, label: `B00${id}`, team: 'payments', title: `Item ${id}`, body: '# Spec', state: 'pending', position: id, createdAt: '', updatedAt: '',
  archivedAt: null, dispatchedTeam: null, dispatchedDeliverable: null, dispatchedAt: null, inFlight: false, dispatchCount: 0, type: 'Feature', attachments: [],
});
const api = {
  call: async (m: string, p: any) => {
    if (m === 'backlog.list') return [item(1), item(2)];
    if (m === 'backlog.item') return { id: p.id, dispatches: [] };
    return null;
  },
  onEvent: () => () => {},
} as unknown as YawbleApi;
const narrow = (on: boolean) => vi.stubGlobal('matchMedia', (q: string) => ({ matches: on, media: q, addEventListener() {}, removeEventListener() {} }));

let wrappers: VueWrapper[] = [];
async function page(open: number | null = 1) {
  const w = mount(BacklogView, { props: { teams: [{ id: 'tm1', name: 'payments' }] as TeamSummary[], api, pollMs: 600_000 }, attachTo: document.body });
  wrappers.push(w);
  await flushPromises();
  if (open !== null) { await row(w, open).trigger('click'); await flushPromises(); }
  return w;
}
/** The row of item <id> (items 1 and 2 are listed in that order). */
const row = (w: VueWrapper, id: number) => w.findAll('[data-test=backlog-row]')[id - 1]!;
const columns = (w: VueWrapper) => (w.get('[data-test=backlog-split]').element as HTMLElement).style.gridTemplateColumns;
const handle = (w: VueWrapper) => w.get('[data-test=backlog-item-pane-handle-w]');
const down = (el: any, x: number) => el.trigger('pointerdown', { clientX: x, clientY: 0, pointerId: 1, button: 0 });
const move = (x: number) => window.dispatchEvent(new MouseEvent('pointermove', { clientX: x, clientY: 0 }));
const up = () => window.dispatchEvent(new MouseEvent('pointerup'));

beforeEach(() => {
  localStorage.clear(); narrow(false); backlogPane.reload(); backlogPane.rowWidth.value = Infinity;
  resetBacklogDraft();
});
afterEach(() => { for (const w of wrappers) w.unmount(); wrappers = []; vi.unstubAllGlobals(); document.body.innerHTML = ''; });

describe('the backlog item pane width (the store)', () => {
  it('starts at today\'s width, reads a kept value inside the limits, and a broken one as the default', () => {
    expect(backlogPane.rendered.value).toBe(440);
    localStorage.setItem(KEY, '600');
    backlogPane.reload();
    expect(backlogPane.wanted.value).toBe(600);
    localStorage.setItem(KEY, '-3');
    backlogPane.reload();
    expect(backlogPane.wanted.value).toBe(BACKLOG_PANE_MIN_W);
    localStorage.setItem(KEY, '1e9');
    backlogPane.reload();
    expect(backlogPane.wanted.value).toBe(BACKLOG_PANE_MAX_W);
    for (const bad of ['{', '"x"', 'null', '[500]']) {
      localStorage.setItem(KEY, bad);
      backlogPane.reload();
      expect(backlogPane.wanted.value, bad).toBe(BACKLOG_PANE_DEFAULT_W);
    }
  });

  it('is kept under its own key, apart from the Deliverables page\'s pane', () => {
    deliverablePane.reset();
    backlogPane.set(610);
    expect(localStorage.getItem(KEY)).toBe('610');
    expect(localStorage.getItem('yawble.deliverablePaneW')).toBeNull();
    deliverablePane.reload();
    expect(deliverablePane.wanted.value).toBe(420);
    backlogPane.preview(700);
    expect(localStorage.getItem(KEY)).toBe('610');
    backlogPane.reset();
    expect(backlogPane.wanted.value).toBe(BACKLOG_PANE_DEFAULT_W);
    expect(localStorage.getItem(KEY)).toBeNull();
  });

  it('a blocked storage: the width still changes for now and is the default next time', () => {
    const blocked = () => { throw new Error('blocked'); };
    vi.stubGlobal('localStorage', { getItem: blocked, setItem: blocked, removeItem: blocked });
    expect(() => backlogPane.set(600)).not.toThrow();
    expect(backlogPane.rendered.value).toBe(600);
    expect(() => backlogPane.reset()).not.toThrow();
    backlogPane.set(600);
    backlogPane.reload();
    expect(backlogPane.wanted.value).toBe(BACKLOG_PANE_DEFAULT_W);
  });

  it('the list keeps its minimum: the pane as drawn gives way in a narrow row, the width chosen is kept, a drag stops there', () => {
    backlogPane.set(800);
    backlogPane.rowWidth.value = 900;
    expect(backlogPane.rendered.value).toBe(900 - BACKLOG_LIST_MIN_W - ITEM_PANE_GAP);
    backlogPane.rowWidth.value = 400;
    expect(backlogPane.rendered.value).toBe(BACKLOG_PANE_MIN_W);
    expect(backlogPane.wanted.value).toBe(800);
    backlogPane.rowWidth.value = Infinity;
    expect(backlogPane.rendered.value).toBe(800);
    backlogPane.rowWidth.value = 900;
    backlogPane.set(5000);
    expect(backlogPane.wanted.value).toBe(900 - BACKLOG_LIST_MIN_W - ITEM_PANE_GAP);
  });

  it('the row is measured now and again when it is resized', async () => {
    let observed: (() => void) | null = null;
    vi.stubGlobal('ResizeObserver', class { constructor(cb: () => void) { observed = cb; } observe() {} disconnect() {} });
    let width = 1100;
    const Probe = defineComponent({
      setup() {
        const el = ref<HTMLElement | null>(null);
        backlogPane.watchRow(el);
        return () => h('div', { ref: (e: any) => { el.value = e; if (e) Object.defineProperty(e, 'clientWidth', { configurable: true, get: () => width }); } });
      },
    });
    const w = mount(Probe);
    await flushPromises();
    expect(backlogPane.rowWidth.value).toBe(1100);
    width = 650;
    observed!();
    expect(backlogPane.rendered.value).toBe(650 - BACKLOG_LIST_MIN_W - ITEM_PANE_GAP);
    w.unmount();
    expect(backlogPane.rowWidth.value).toBe(Infinity);
  });
});

describe('the backlog item pane width (the page)', () => {
  it('a wide window: the handle is on the item\'s left, named, and the columns are the kept width', async () => {
    const w = await page();
    expect(columns(w)).toBe(`minmax(0, 1fr) ${BACKLOG_PANE_DEFAULT_W}px`);
    const g = handle(w);
    expect(g.element.parentElement!.getAttribute('data-test')).toBe('backlog-item-side');
    expect(g.element.previousElementSibling!.getAttribute('data-test')).toBe('backlog-item');
    expect(g.attributes('aria-label')).toBe('Resize the item pane: width');
    expect(g.attributes('title')).toBe('Drag to resize the item pane · double-click to reset');
  });

  it('no item open: one column and no handle', async () => {
    const w = await page(null);
    expect(columns(w)).toBe('');
    expect(w.find('[data-test=backlog-item-pane-handle-w]').exists()).toBe(false);
  });

  it('dragging the handle left widens the pane, live; kept on release; arrow keys step; a double-click resets', async () => {
    const w = await page();
    await down(handle(w), 900);
    move(780);
    await flushPromises();
    expect(columns(w)).toBe(`minmax(0, 1fr) ${BACKLOG_PANE_DEFAULT_W + 120}px`);
    expect(localStorage.getItem(KEY)).toBeNull();
    up();
    expect(localStorage.getItem(KEY)).toBe(String(BACKLOG_PANE_DEFAULT_W + 120));
    await handle(w).trigger('keydown', { key: 'ArrowLeft', shiftKey: true });
    expect(backlogPane.wanted.value).toBe(BACKLOG_PANE_DEFAULT_W + 120 + 64);
    await handle(w).trigger('dblclick');
    await flushPromises();
    expect(columns(w)).toBe(`minmax(0, 1fr) ${BACKLOG_PANE_DEFAULT_W}px`);
    expect(localStorage.getItem(KEY)).toBeNull();
  });

  it('the width is kept when the item is closed and another opened, and across a restart', async () => {
    let w = await page();
    await down(handle(w), 900);
    move(860);
    up();
    await flushPromises();
    await w.get('[data-test=backlog-item] button[aria-label=Close]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=backlog-item]').exists()).toBe(false);
    expect(columns(w)).toBe('');
    await row(w, 2).trigger('click');
    await flushPromises();
    expect(columns(w)).toBe(`minmax(0, 1fr) ${BACKLOG_PANE_DEFAULT_W + 40}px`);
    w.unmount();
    wrappers = [];
    backlogPane.reload();
    w = await page(1);
    expect(columns(w)).toBe(`minmax(0, 1fr) ${BACKLOG_PANE_DEFAULT_W + 40}px`);
  });

  it('a phone: today\'s layout, no handle, no width on the split', async () => {
    narrow(true);
    backlogPane.set(700);
    const w = await page();
    expect(w.find('[data-test=backlog-item]').exists()).toBe(true);
    expect(w.find('[data-test=backlog-item-pane-handle-w]').exists()).toBe(false);
    expect(columns(w)).toBe('');
  });
});
