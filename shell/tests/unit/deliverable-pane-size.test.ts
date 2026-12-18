// @vitest-environment happy-dom
// The Deliverables page's deliverable pane is dragged wider or narrower by the handle in the gap on its left (TileGrip,
// reversed, as the Scripts page's code pane), stepped with the arrow keys, put back by a double-click, kept for the next
// visit and when the pane is closed and reopened, and never so wide that the table has less than its minimum. A phone
// keeps today's layout with no handle. Fakes only.
import { enableAutoUnmount, flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { defineComponent, h, ref } from 'vue';
import type { DeliverableRow } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import DeliverablesView from '../../src/renderer/src/deliverables/DeliverablesView.vue';
import { deliverablesRequest } from '../../src/renderer/src/deliverables/page';
import {
  DELIVERABLE_PANE_DEFAULT_W, DELIVERABLE_PANE_MAX_W, DELIVERABLE_PANE_MIN_W, DELIVERABLES_LIST_MIN_W, ITEM_PANE_GAP, deliverablePane,
} from '../../src/renderer/src/deliverables/deliverablePaneSize';

const KEY = 'yawble.deliverablePaneW';
function row(id: string): DeliverableRow {
  return {
    id, title: `Deliverable ${id}`, owner: 'Manager', ownerId: 1, state: 'open', undeclared: false, busy: [], ending: null, startedAt: '2026-11-19T08:00:00Z',
    lastAt: '2026-11-19T09:00:00Z', messages: 3, endedAt: null, expiredAt: null, expiresAt: null, expiryWarning: null, question: null, time: null,
    team: 'payments', teamId: 'tm1', waitingFor: null, working: false, item: null, members: [], status: 'idle',
  } as DeliverableRow;
}
const api = {
  call: async (method: string, p: any) => {
    if (method === 'deliverables.list') return { deliverables: [row('ENG-D30'), row('ENG-D31')], counts: { all: 2, open: 2, needsYou: 0, done: 0, closed: 0, completedToday: 0 }, truncated: false, backlog: true, now: '' };
    if (method === 'deliverables.get') return { deliverable: row(p.deliverable), cards: [], messages: [], spec: null, backlog: true };
    return {};
  },
  onEvent: () => () => {},
} as unknown as YawbleApi;
const narrow = (on: boolean) => vi.stubGlobal('matchMedia', (q: string) => ({ matches: on, media: q, addEventListener() {}, removeEventListener() {} }));

async function page(deliverable: string | null = 'ENG-D30') {
  const w = mount(DeliverablesView, { props: { teams: [{ id: 'tm1', name: 'payments' }] as any, api, pollMs: 600_000, request: { deliverable, seq: 1 } }, attachTo: document.body });
  for (let i = 0; i < 6; i++) await flushPromises();
  return w;
}
const columns = (w: VueWrapper) => (w.get('[data-test=deliverables-split]').element as HTMLElement).style.gridTemplateColumns;
const handle = (w: VueWrapper) => w.get('[data-test=deliverable-pane-handle-w]');
const down = (el: any, x: number) => el.trigger('pointerdown', { clientX: x, clientY: 0, pointerId: 1, button: 0 });
const move = (x: number) => window.dispatchEvent(new MouseEvent('pointermove', { clientX: x, clientY: 0 }));
const up = () => window.dispatchEvent(new MouseEvent('pointerup'));

enableAutoUnmount(afterEach);
beforeEach(() => { localStorage.clear(); history.replaceState(null, '', '/'); deliverablesRequest.value = null; narrow(false); deliverablePane.reload(); deliverablePane.rowWidth.value = Infinity; });
afterEach(() => { vi.unstubAllGlobals(); document.body.innerHTML = ''; });

describe('the deliverable pane width (the store)', () => {
  it('starts at today\'s width, reads a kept value inside the limits, and a broken one as the default', () => {
    expect(deliverablePane.wanted.value).toBe(DELIVERABLE_PANE_DEFAULT_W);
    expect(deliverablePane.rendered.value).toBe(420);
    localStorage.setItem(KEY, '600');
    deliverablePane.reload();
    expect(deliverablePane.wanted.value).toBe(600);
    localStorage.setItem(KEY, '5');
    deliverablePane.reload();
    expect(deliverablePane.wanted.value).toBe(DELIVERABLE_PANE_MIN_W);
    localStorage.setItem(KEY, '99999');
    deliverablePane.reload();
    expect(deliverablePane.wanted.value).toBe(DELIVERABLE_PANE_MAX_W);
    for (const bad of ['not json', '"wide"', 'null', '{"w":500}']) {
      localStorage.setItem(KEY, bad);
      deliverablePane.reload();
      expect(deliverablePane.wanted.value, bad).toBe(DELIVERABLE_PANE_DEFAULT_W);
    }
  });

  it('a preview is not kept, a set is, and a reset puts the default back and forgets it', () => {
    deliverablePane.preview(500);
    expect(deliverablePane.rendered.value).toBe(500);
    expect(localStorage.getItem(KEY)).toBeNull();
    deliverablePane.set(520);
    expect(localStorage.getItem(KEY)).toBe('520');
    deliverablePane.set(1);
    expect(deliverablePane.wanted.value).toBe(DELIVERABLE_PANE_MIN_W);
    deliverablePane.reset();
    expect(deliverablePane.wanted.value).toBe(DELIVERABLE_PANE_DEFAULT_W);
    expect(localStorage.getItem(KEY)).toBeNull();
  });

  it('a blocked storage: the width still changes for now and is the default next time', () => {
    const blocked = () => { throw new Error('blocked'); };
    vi.stubGlobal('localStorage', { getItem: blocked, setItem: blocked, removeItem: blocked });
    expect(() => deliverablePane.set(600)).not.toThrow();
    expect(deliverablePane.rendered.value).toBe(600);
    expect(() => deliverablePane.reset()).not.toThrow();
    deliverablePane.set(600);
    deliverablePane.reload();
    expect(deliverablePane.wanted.value).toBe(DELIVERABLE_PANE_DEFAULT_W);
  });

  it('the table keeps its minimum: the pane as drawn gives way in a narrow row, the width chosen is kept, a drag stops there', () => {
    deliverablePane.set(900);
    deliverablePane.rowWidth.value = 1000;
    expect(deliverablePane.rendered.value).toBe(1000 - DELIVERABLES_LIST_MIN_W - ITEM_PANE_GAP);
    expect(deliverablePane.columns.value).toBe(`minmax(0, 1fr) ${1000 - DELIVERABLES_LIST_MIN_W - ITEM_PANE_GAP}px`);
    deliverablePane.rowWidth.value = 500;
    expect(deliverablePane.rendered.value).toBe(DELIVERABLE_PANE_MIN_W);
    expect(deliverablePane.wanted.value).toBe(900);
    deliverablePane.rowWidth.value = 2000;
    expect(deliverablePane.rendered.value).toBe(900);
    deliverablePane.rowWidth.value = 1000;
    deliverablePane.preview(5000);
    expect(deliverablePane.wanted.value).toBe(1000 - DELIVERABLES_LIST_MIN_W - ITEM_PANE_GAP);
  });

  it('the row is measured now and again when it is resized (window resize), and forgotten when it goes', async () => {
    let observed: (() => void) | null = null;
    let disconnected = 0;
    vi.stubGlobal('ResizeObserver', class { constructor(cb: () => void) { observed = cb; } observe() {} disconnect() { disconnected++; } });
    let width = 1200;
    const Probe = defineComponent({
      setup() {
        const el = ref<HTMLElement | null>(null);
        deliverablePane.watchRow(el);
        return () => h('div', { ref: (e: any) => { el.value = e; if (e) Object.defineProperty(e, 'clientWidth', { configurable: true, get: () => width }); } });
      },
    });
    const w = mount(Probe);
    await flushPromises();
    expect(deliverablePane.rowWidth.value).toBe(1200);
    width = 700;
    observed!();
    expect(deliverablePane.rowWidth.value).toBe(700);
    expect(deliverablePane.rendered.value).toBe(700 - DELIVERABLES_LIST_MIN_W - ITEM_PANE_GAP);
    w.unmount();
    expect(deliverablePane.rowWidth.value).toBe(Infinity);
    expect(disconnected).toBeGreaterThan(0);
  });
});

describe('the deliverable pane width (the page)', () => {
  it('a wide window: the handle is on the pane\'s left, named, and the columns are the kept width', async () => {
    const w = await page();
    expect(columns(w)).toBe(`minmax(0, 1fr) ${DELIVERABLE_PANE_DEFAULT_W}px`);
    const g = handle(w);
    expect(g.element.parentElement!.getAttribute('data-test')).toBe('deliverables-item-side');
    expect(g.element.previousElementSibling!.getAttribute('data-test')).toBe('deliverable-pane');
    expect(g.attributes('aria-label')).toBe('Resize the deliverable pane: width');
    expect(g.attributes('title')).toBe('Drag to resize the deliverable pane · double-click to reset');
    expect(g.attributes('aria-valuemin')).toBe(String(DELIVERABLE_PANE_MIN_W));
  });

  it('no pane open: one column and no handle', async () => {
    const w = await page(null);
    expect(columns(w)).toBe('');
    expect(w.find('[data-test=deliverable-pane-handle-w]').exists()).toBe(false);
  });

  it('dragging the handle left widens the pane, live; it is kept on release, and a double-click resets it', async () => {
    const w = await page();
    await down(handle(w), 900);
    move(800);
    await flushPromises();
    expect(columns(w)).toBe(`minmax(0, 1fr) ${DELIVERABLE_PANE_DEFAULT_W + 100}px`);
    expect(localStorage.getItem(KEY)).toBeNull();
    up();
    expect(localStorage.getItem(KEY)).toBe(String(DELIVERABLE_PANE_DEFAULT_W + 100));
    await handle(w).trigger('keydown', { key: 'ArrowRight' });
    expect(deliverablePane.wanted.value).toBe(DELIVERABLE_PANE_DEFAULT_W + 100 - 16);
    await handle(w).trigger('dblclick');
    await flushPromises();
    expect(columns(w)).toBe(`minmax(0, 1fr) ${DELIVERABLE_PANE_DEFAULT_W}px`);
    expect(localStorage.getItem(KEY)).toBeNull();
  });

  it('the width is kept when the pane is closed and reopened, and across a restart', async () => {
    let w = await page();
    await down(handle(w), 900);
    move(850);
    up();
    await flushPromises();
    await w.get('[data-test=deliverable-pane-close]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=deliverable-pane]').exists()).toBe(false);
    expect(columns(w)).toBe('');
    await w.get('[data-test=deliverables-row][data-wf="ENG-D31"]').trigger('click');
    await flushPromises();
    expect(columns(w)).toBe(`minmax(0, 1fr) ${DELIVERABLE_PANE_DEFAULT_W + 50}px`);
    w.unmount();
    deliverablePane.reload();
    w = await page('ENG-D31');
    expect(columns(w)).toBe(`minmax(0, 1fr) ${DELIVERABLE_PANE_DEFAULT_W + 50}px`);
  });

  it('a phone: today\'s layout, no handle, no width on the split', async () => {
    narrow(true);
    deliverablePane.set(700);
    const w = await page();
    expect(w.find('[data-test=deliverable-pane]').exists()).toBe(true);
    expect(w.find('[data-test=deliverable-pane-handle-w]').exists()).toBe(false);
    expect(columns(w)).toBe('');
  });
});
