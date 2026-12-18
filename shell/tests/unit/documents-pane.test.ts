// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ref } from 'vue';
import DocumentsBrowser from '../../src/renderer/src/components/DocumentsBrowser.vue';
import {
  DOCS_GAP, DOCS_LIST_DEFAULT_W, DOCS_LIST_MAX_W, DOCS_LIST_MIN_W, READER_MIN_W,
  docsListStore, docsListWidth, fitDocsList, previewDocsList, reloadDocsList, resetDocsList, setDocsList,
} from '../../src/renderer/src/documentsPaneSize';
import type { TeamSummary } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// The documents browser's file list is dragged wider or narrower by the handle in the gap to the reader (TileGrip),
// stepped with the arrow keys, put back by a double-click, kept for the next visit (the dialog and the page share it),
// and never so wide that the reader has less than its minimum. On a phone the list and the reader stack, no handle.
const KEY = 'yawble.docsListWidth';
const team = { id: 'tm1', name: 'payments' } as TeamSummary;
const api = {
  call: async (m: string) => (m === 'docs.list' ? { path: '', entries: [{ name: 'a.md', path: 'a.md', folder: false, size: 3, modified: '' }] } : null),
  onEvent: () => () => {},
} as unknown as YawbleApi;

/** matchMedia answering the phone query for a window `width` px wide. */
function screen(width: number) {
  vi.stubGlobal('matchMedia', (query: string) => {
    const max = /\(max-width:\s*([\d.]+)px\)/.exec(query);
    return { matches: max ? width <= Number(max[1]) : false, media: query, addEventListener: () => {}, removeEventListener: () => {} };
  });
}

/** A ResizeObserver whose callbacks the test fires after setting an element's clientWidth. */
let observed: { el: Element; fire: () => void }[] = [];
class FakeObserver {
  constructor(private cb: () => void) {}
  observe(el: Element) { observed.push({ el, fire: this.cb }); }
  disconnect() { observed = observed.filter((o) => o.fire !== this.cb); }
  unobserve() {}
}

let wrappers: VueWrapper[] = [];
beforeEach(() => { localStorage.clear(); reloadDocsList(); observed = []; vi.stubGlobal('ResizeObserver', FakeObserver); screen(1280); });
afterEach(() => { for (const w of wrappers) w.unmount(); wrappers = []; vi.unstubAllGlobals(); document.body.innerHTML = ''; });

async function browser(fill = false) {
  const w = mount(DocumentsBrowser, { props: { team, api, fill }, attachTo: document.body });
  wrappers.push(w);
  await flushPromises();
  return w;
}
const columns = (w: VueWrapper) => (w.get('[data-test=docs-split]').element as HTMLElement).style.gridTemplateColumns;
const handle = (w: VueWrapper) => w.get('[data-test=docs-list-handle-w]');
const down = (h: any, x = 0) => h.trigger('pointerdown', { clientX: x, clientY: 0, pointerId: 1, button: 0 });
const move = (x: number) => window.dispatchEvent(new MouseEvent('pointermove', { clientX: x, clientY: 0 }));
const up = () => window.dispatchEvent(new MouseEvent('pointerup'));
/** Gives the browser's list-and-reader row this width, as the ResizeObserver would see it. */
async function rowIs(w: VueWrapper, width: number) {
  const el = w.get('[data-test=docs-split]').element;
  Object.defineProperty(el, 'clientWidth', { configurable: true, get: () => width });
  for (const o of observed.filter((x) => x.el === el)) o.fire();
  await flushPromises();
}

describe('the documents file list width (the store)', () => {
  it('starts at the default, which is the width the list had before it could be dragged', () => {
    expect(DOCS_LIST_DEFAULT_W).toBe(400);
    expect(docsListWidth.value).toBe(DOCS_LIST_DEFAULT_W);
  });

  it('loads a kept width, clamped to its limits; junk or nothing kept is the default', () => {
    localStorage.setItem(KEY, '275');
    reloadDocsList();
    expect(docsListWidth.value).toBe(275);
    localStorage.setItem(KEY, '5');
    reloadDocsList();
    expect(docsListWidth.value).toBe(DOCS_LIST_MIN_W);
    localStorage.setItem(KEY, '99999');
    reloadDocsList();
    expect(docsListWidth.value).toBe(DOCS_LIST_MAX_W);
    for (const junk of ['abc', '', 'NaN', 'Infinity']) {
      localStorage.setItem(KEY, junk);
      reloadDocsList();
      expect(docsListWidth.value, junk).toBe(DOCS_LIST_DEFAULT_W);
    }
  });

  it('a preview is not kept; a set is; a reset goes back to the default and forgets it', () => {
    previewDocsList(300);
    expect(docsListWidth.value).toBe(300);
    expect(localStorage.getItem(KEY)).toBeNull();
    setDocsList(320.4);
    expect(docsListWidth.value).toBe(320);
    expect(localStorage.getItem(KEY)).toBe('320');
    reloadDocsList();
    expect(docsListWidth.value).toBe(320);
    resetDocsList();
    expect(docsListWidth.value).toBe(DOCS_LIST_DEFAULT_W);
    expect(localStorage.getItem(KEY)).toBeNull();
  });

  it('the drawn width leaves the reader its minimum in the row there is; an unmeasured row is not limited', () => {
    expect(fitDocsList(400, Infinity)).toBe(400);
    expect(fitDocsList(400, 1000)).toBe(400);
    expect(fitDocsList(900, 1000)).toBe(1000 - READER_MIN_W - DOCS_GAP);
    expect(fitDocsList(400, 300)).toBe(DOCS_LIST_MIN_W);
    const row = ref(600);
    const store = docsListStore(row);
    expect(store.width.value).toBe(600 - READER_MIN_W - DOCS_GAP);
    row.value = 2000;
    expect(store.width.value).toBe(400);
    // A drag past the room stops at the room.
    store.preview({ w: 5000, h: 0 });
    expect(docsListWidth.value).toBe(2000 - READER_MIN_W - DOCS_GAP);
  });

  it('a blocked storage: the default is read, a set still applies for now and is not kept', () => {
    const blocked = { getItem: () => { throw new Error('blocked'); }, setItem: () => { throw new Error('blocked'); }, removeItem: () => { throw new Error('blocked'); }, clear: () => {} };
    vi.stubGlobal('localStorage', blocked);
    reloadDocsList();
    expect(docsListWidth.value).toBe(DOCS_LIST_DEFAULT_W);
    expect(() => setDocsList(250)).not.toThrow();
    expect(docsListWidth.value).toBe(250);
    expect(() => resetDocsList()).not.toThrow();
    expect(docsListWidth.value).toBe(DOCS_LIST_DEFAULT_W);
  });
});

describe('the documents browser: the handle beside the file list', () => {
  it('on a wide window: the list at the default width, a handle in the gap named for the file list', async () => {
    const w = await browser();
    expect(columns(w)).toBe(`${DOCS_LIST_DEFAULT_W}px minmax(0, 1fr)`);
    const h = handle(w);
    expect(h.attributes('aria-label')).toBe('Resize the file list: width');
    expect(h.attributes('title')).toBe('Drag to resize the file list · double-click to reset');
    expect(h.attributes('aria-valuenow')).toBe(String(DOCS_LIST_DEFAULT_W));
    expect(h.attributes('aria-valuemin')).toBe(String(DOCS_LIST_MIN_W));
    const style = (h.element as HTMLElement).style;
    expect(style.left).toBe(`${DOCS_LIST_DEFAULT_W}px`);
    expect(style.width).toBe(`${DOCS_GAP}px`);
  });

  it('dragging widens the list live; the width is kept on release and survives closing and reopening', async () => {
    const w = await browser();
    await down(handle(w), 400);
    move(480);
    await flushPromises();
    expect(columns(w)).toBe('480px minmax(0, 1fr)');
    expect(localStorage.getItem(KEY)).toBeNull();
    up();
    expect(localStorage.getItem(KEY)).toBe('480');
    w.unmount();
    wrappers = [];
    reloadDocsList();
    const again = await browser(true);
    expect(columns(again)).toBe('480px minmax(0, 1fr)');
  });

  it('the dialog and the page share the one width', async () => {
    const dialog = await browser();
    const page = await browser(true);
    await down(handle(dialog), 400);
    move(300);
    up();
    await flushPromises();
    expect(columns(page)).toBe('300px minmax(0, 1fr)');
  });

  it('the arrow keys step it; a double-click puts back the default', async () => {
    const w = await browser();
    await handle(w).trigger('keydown', { key: 'ArrowLeft' });
    expect(columns(w)).toBe('384px minmax(0, 1fr)');
    expect(localStorage.getItem(KEY)).toBe('384');
    await handle(w).trigger('dblclick');
    expect(columns(w)).toBe(`${DOCS_LIST_DEFAULT_W}px minmax(0, 1fr)`);
    expect(localStorage.getItem(KEY)).toBeNull();
  });

  it('a narrower row (the window resized) narrows the drawn list so the reader keeps its minimum; the kept width stays', async () => {
    setDocsList(700);
    const w = await browser();
    await rowIs(w, 800);
    expect(columns(w)).toBe(`${800 - READER_MIN_W - DOCS_GAP}px minmax(0, 1fr)`);
    expect(handle(w).attributes('aria-valuenow')).toBe(String(800 - READER_MIN_W - DOCS_GAP));
    expect(docsListWidth.value).toBe(700);
    await rowIs(w, 1600);
    expect(columns(w)).toBe('700px minmax(0, 1fr)');
  });

  it('on a phone: the stacked layout, no handle and no width set on the row', async () => {
    screen(390);
    setDocsList(500);
    const w = await browser(true);
    expect(w.find('[data-test=docs-list-handle-w]').exists()).toBe(false);
    expect(columns(w)).toBe('');
  });
});
