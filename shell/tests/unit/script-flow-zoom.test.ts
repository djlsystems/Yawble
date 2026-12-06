// @vitest-environment happy-dom
// The Explain chart zooms and pans inside its pane: Ctrl/Cmd + wheel (and a trackpad pinch) zoom toward the pointer, a
// plain wheel pans, 20%-300%; a drag on the canvas pans and picks nothing, a short press on a box still picks it; the
// zoom control (-, percent, +, Fit) and the keys + - 0 F and the arrows; the box picked or the walk-through's step now
// is panned into view at the zoom it is at; two fingers pinch. happy-dom does no layout, so the pane's box is faked.
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import ScriptFlowChart from '../../src/renderer/src/scripts/ScriptFlowChart.vue';
import type { FlowLayout, PlacedNode } from '../../src/renderer/src/scripts/scriptFlowLayout';
import { MAX_SCALE, MIN_SCALE, fitView, openingView, panIntoView, zoomAt } from '../../src/renderer/src/scripts/chartZoom';

/** The pane: 800 x 600 at (100, 50) in the window. */
const PANE = { left: 100, top: 50, width: 800, height: 600 };

const node = (id: string, x: number, y: number): PlacedNode => ({
  node: { id, kind: 'step', title: id, file: 'main.js', lines: [1, 1], code: '' }, x, y, w: 200, h: 52, rank: 0,
});
const chart = (width: number, height: number, nodes: PlacedNode[]): FlowLayout => ({ nodes, edges: [], loops: [], width, height });
/** Fits at 76.8%: opens fitted. */
const MEDIUM = chart(1000, 700, [node('a', 40, 40), node('b', 700, 600)]);
/** Fits at 100%: opens at 100%, centred. */
const SMALL = chart(600, 400, [node('a', 40, 40), node('b', 300, 300)]);
/** Would fit only at 20%: opens at 100% at the top and start. */
const LARGE = chart(4000, 3000, [node('a', 40, 40), node('far', 3000, 2500)]);

let wrappers: VueWrapper[] = [];
beforeEach(() => {
  vi.spyOn(HTMLElement.prototype, 'getBoundingClientRect').mockImplementation(function (this: HTMLElement) {
    return this.dataset.test === 'explain-chart-view' ? new DOMRect(PANE.left, PANE.top, PANE.width, PANE.height) : new DOMRect(0, 0, 0, 0);
  });
});
afterEach(() => { for (const w of wrappers) w.unmount(); wrappers = []; vi.restoreAllMocks(); vi.unstubAllGlobals(); document.body.innerHTML = ''; });

async function chartOf(layout: FlowLayout, props: { selected?: string | null; current?: string | null } = {}) {
  const w = mount(ScriptFlowChart, {
    props: { layout, selected: props.selected ?? null, current: props.current ?? null, lit: null, litEdges: null, badges: {} },
    attachTo: document.body,
  });
  wrappers.push(w);
  await flushPromises();
  return w;
}
const pane = (w: VueWrapper) => w.get('[data-test="explain-chart-view"]');
/** The view the stage is drawn at, read back from its transform. */
function viewOf(w: VueWrapper) {
  const t = w.get<HTMLElement>('[data-test="explain-chart"]').element.style.transform;
  const m = /translate\((-?[\d.e-]+)px, (-?[\d.e-]+)px\) scale\(([\d.e-]+)\)/.exec(t);
  if (!m) throw new Error(`no transform: ${t}`);
  return { x: Number(m[1]), y: Number(m[2]), scale: Number(m[3]) };
}
/** The chart point under the window point (cx, cy). */
function chartPointAt(w: VueWrapper, cx: number, cy: number) {
  const v = viewOf(w);
  return { x: (cx - PANE.left - v.x) / v.scale, y: (cy - PANE.top - v.y) / v.scale };
}
const pct = (w: VueWrapper) => w.get('[data-test="explain-zoom-pct"]').text();
async function pointer(w: VueWrapper, type: string, at: [number, number], id = 1, on = '[data-test="explain-chart-view"]') {
  w.get(on).element.dispatchEvent(new PointerEvent(type, { bubbles: true, cancelable: true, clientX: at[0], clientY: at[1], pointerId: id, pointerType: 'mouse', button: 0 }));
  await w.vm.$nextTick();
}
/** Whether the chart box `id` lies wholly inside the pane at the view drawn now. */
function boxInPane(w: VueWrapper, layout: FlowLayout, id: string) {
  const v = viewOf(w);
  const p = layout.nodes.find((n) => n.node.id === id)!;
  const l = v.x + p.x * v.scale, t = v.y + p.y * v.scale;
  return l >= 0 && t >= 0 && l + p.w * v.scale <= PANE.width && t + p.h * v.scale <= PANE.height;
}
const stillMotion = () => vi.stubGlobal('matchMedia', vi.fn((q: string) => ({ matches: q.includes('reduce'), media: q, addEventListener: () => {}, removeEventListener: () => {} })));

describe('opening', () => {
  it('opens fitted when the fitted chart is readable, else at 100% at the top and start', async () => {
    expect(viewOf(await chartOf(MEDIUM))).toEqual(fitView(MEDIUM, PANE));
    expect(viewOf(await chartOf(MEDIUM)).scale).toBeCloseTo(0.768, 3);
    const small = await chartOf(SMALL);
    expect(viewOf(small)).toEqual({ x: 100, y: 100, scale: 1 });
    expect(pct(small)).toBe('100%');
    expect(viewOf(await chartOf(LARGE))).toEqual({ x: 16, y: 16, scale: 1 });
    expect(openingView(LARGE, PANE).scale).toBe(1);
  });

  it('draws the chart with a transform (vectors, never a bitmap) and the dotted canvas follows the pan and the zoom', async () => {
    const w = await chartOf(SMALL);
    expect(w.find('canvas').exists()).toBe(false);
    expect(w.find('svg').exists()).toBe(true);
    await pane(w).trigger('keydown', { key: '+' });
    const v = viewOf(w);
    const style = pane(w).element.getAttribute('style') ?? '';
    expect(style).toContain(`background-size: ${18 * v.scale}px ${18 * v.scale}px`);
    expect(style).toContain(`background-position: ${v.x}px ${v.y}px`);
  });
});

describe('wheel', () => {
  it('Ctrl + wheel zooms toward the pointer: the chart point under it stays put', async () => {
    const w = await chartOf(MEDIUM);
    const at: [number, number] = [430, 270];
    const before = chartPointAt(w, ...at);
    const s0 = viewOf(w).scale;
    await pane(w).trigger('wheel', { deltaY: -100, ctrlKey: true, clientX: at[0], clientY: at[1] });
    expect(viewOf(w).scale).toBeGreaterThan(s0);
    const after = chartPointAt(w, ...at);
    expect(after.x).toBeCloseTo(before.x, 6);
    expect(after.y).toBeCloseTo(before.y, 6);
    // Cmd on a Mac, zooming out
    await pane(w).trigger('wheel', { deltaY: 100, metaKey: true, clientX: at[0], clientY: at[1] });
    await pane(w).trigger('wheel', { deltaY: 100, metaKey: true, clientX: at[0], clientY: at[1] });
    expect(viewOf(w).scale).toBeLessThan(s0);
    expect(chartPointAt(w, ...at).x).toBeCloseTo(before.x, 6);
  });

  it('a plain wheel pans and does not zoom', async () => {
    const w = await chartOf(LARGE);
    const v0 = viewOf(w);
    await pane(w).trigger('wheel', { deltaY: 120, deltaX: 30, clientX: 300, clientY: 300 });
    const v1 = viewOf(w);
    expect(v1.scale).toBe(v0.scale);
    expect(v1).toEqual({ x: v0.x - 30, y: v0.y - 120, scale: 1 });
    expect(pct(w)).toBe('100%');
  });

  it('stops at 20% and at 300%', async () => {
    const w = await chartOf(SMALL);
    for (let i = 0; i < 40; i++) await pane(w).trigger('wheel', { deltaY: -200, ctrlKey: true, clientX: 500, clientY: 350 });
    expect(viewOf(w).scale).toBe(MAX_SCALE);
    expect(pct(w)).toBe('300%');
    expect(w.get('[data-test="explain-zoom-in"]').attributes('disabled')).toBeDefined();
    for (let i = 0; i < 60; i++) await pane(w).trigger('wheel', { deltaY: 200, ctrlKey: true, clientX: 500, clientY: 350 });
    expect(viewOf(w).scale).toBe(MIN_SCALE);
    expect(pct(w)).toBe('20%');
    expect(w.get('[data-test="explain-zoom-out"]').attributes('disabled')).toBeDefined();
  });
});

describe('the zoom control', () => {
  it('has -, the percent, + and Fit, each with an aria-label', async () => {
    const w = await chartOf(SMALL);
    for (const k of ['out', 'pct', 'in', 'fit']) expect(w.get(`[data-test="explain-zoom-${k}"]`).attributes('aria-label')).toBeTruthy();
  });

  it('+ and - zoom about the pane centre, the percent goes back to 100%, Fit shows the whole chart', async () => {
    const w = await chartOf(MEDIUM);
    const fitted = viewOf(w);
    const centre = chartPointAt(w, PANE.left + 400, PANE.top + 300);
    await w.get('[data-test="explain-zoom-in"]').trigger('click');
    expect(viewOf(w).scale).toBeCloseTo(fitted.scale * 1.25, 9);
    expect(chartPointAt(w, PANE.left + 400, PANE.top + 300).x).toBeCloseTo(centre.x, 6);
    await w.get('[data-test="explain-zoom-in"]').trigger('click');
    await w.get('[data-test="explain-zoom-out"]').trigger('click');
    expect(viewOf(w).scale).toBeCloseTo(fitted.scale * 1.25, 9);
    await w.get('[data-test="explain-zoom-pct"]').trigger('click');
    expect(viewOf(w).scale).toBe(1);
    expect(pct(w)).toBe('100%');
    await w.get('[data-test="explain-zoom-fit"]').trigger('click');
    expect(viewOf(w)).toEqual(fitted);
    expect(pct(w)).toBe('77%');
  });

  it('the canvas takes touches itself (touch-action: none) and the control buttons are 44 px tap targets on a phone', async () => {
    const css = readFileSync(resolve(__dirname, '../../src/renderer/src/scripts/ScriptFlowChart.vue'), 'utf8').split('<style scoped>')[1];
    expect(css).toMatch(/\.viewport \{[^}]*touch-action: none/);
    expect(css).toMatch(/\.viewport\.phone \.zoom button \{[^}]*min-width: 44px; min-height: 44px/);
    expect(css).toMatch(/@media \(max-width: 759\.98px\) \{ \.zoom button \{[^}]*min-width: 44px; min-height: 44px/);
    vi.stubGlobal('matchMedia', vi.fn((q: string) => ({ matches: q.includes('max-width'), media: q, addEventListener: () => {}, removeEventListener: () => {} })));
    expect(pane(await chartOf(SMALL)).classes()).toContain('phone');
  });

  it('a press on the control does not start a pan', async () => {
    const w = await chartOf(SMALL);
    const v0 = viewOf(w);
    await pointer(w, 'pointerdown', [880, 620], 1, '[data-test="explain-zoom-fit"]');
    await pointer(w, 'pointermove', [700, 500], 1, '[data-test="explain-zoom-fit"]');
    await pointer(w, 'pointerup', [700, 500], 1, '[data-test="explain-zoom-fit"]');
    expect(viewOf(w)).toEqual(v0);
  });
});

describe('drag and click', () => {
  it('a drag on the canvas pans the view; a drag that starts on a box does not pick it', async () => {
    const w = await chartOf(LARGE);
    const v0 = viewOf(w);
    await pointer(w, 'pointerdown', [400, 400]);
    expect(pane(w).classes()).not.toContain('panning');
    await pointer(w, 'pointermove', [380, 350]);
    expect(pane(w).classes()).toContain('panning');
    await pointer(w, 'pointermove', [300, 250]);
    await pointer(w, 'pointerup', [300, 250]);
    expect(viewOf(w)).toEqual({ x: v0.x - 100, y: v0.y - 150, scale: 1 });
    expect(pane(w).classes()).not.toContain('panning');

    const a = '[data-test="explain-box-a"]';
    await pointer(w, 'pointerdown', [200, 150], 1, a);
    await pointer(w, 'pointermove', [230, 150], 1, a);
    await pointer(w, 'pointerup', [230, 150], 1, a);
    await w.get(a).trigger('click');
    expect(w.emitted('select')).toBeUndefined();
  });

  it('a press on a box that moves under 4 px is a click and picks it', async () => {
    const w = await chartOf(SMALL);
    const a = '[data-test="explain-box-a"]';
    const v0 = viewOf(w);
    await pointer(w, 'pointerdown', [200, 150], 1, a);
    await pointer(w, 'pointermove', [202, 152], 1, a);
    await pointer(w, 'pointerup', [202, 152], 1, a);
    await w.get(a).trigger('click');
    expect(w.emitted('select')).toEqual([['a']]);
    expect(viewOf(w)).toEqual(v0);
    // Enter on a box after a drag still picks it
    await pointer(w, 'pointerdown', [400, 400]);
    await pointer(w, 'pointermove', [450, 400]);
    await pointer(w, 'pointerup', [450, 400]);
    await w.get('[data-test="explain-box-b"]').trigger('keydown', { key: 'Enter' });
    await w.get('[data-test="explain-box-b"]').trigger('click');
    expect(w.emitted('select')).toEqual([['a'], ['b']]);
  });

  it('two pointers pinch: the scale follows the distance between them', async () => {
    const w = await chartOf(SMALL);
    const s0 = viewOf(w).scale;
    await pointer(w, 'pointerdown', [PANE.left + 300, PANE.top + 300], 1);
    await pointer(w, 'pointerdown', [PANE.left + 500, PANE.top + 300], 2);
    const mid = chartPointAt(w, PANE.left + 400, PANE.top + 300);
    await pointer(w, 'pointermove', [PANE.left + 600, PANE.top + 300], 2);
    const v = viewOf(w);
    expect(v.scale).toBeCloseTo(s0 * 1.5, 9);
    // the chart point under the two fingers' midpoint moved with the midpoint
    const now = chartPointAt(w, PANE.left + 450, PANE.top + 300);
    expect(now.x).toBeCloseTo(mid.x, 6);
    expect(now.y).toBeCloseTo(mid.y, 6);
    await pointer(w, 'pointerup', [PANE.left + 600, PANE.top + 300], 2);
    await pointer(w, 'pointerup', [PANE.left + 300, PANE.top + 300], 1);
    await w.get('[data-test="explain-box-a"]').trigger('click');
    expect(w.emitted('select')).toBeUndefined();
  });
});

describe('keys', () => {
  it('+ / = zoom in, - zooms out, 0 is 100%, F fits, the arrows pan', async () => {
    const w = await chartOf(MEDIUM);
    const fitted = viewOf(w);
    const key = (key: string) => pane(w).trigger('keydown', { key });
    expect(pane(w).attributes('tabindex')).toBe('0');
    await key('+');
    expect(viewOf(w).scale).toBeCloseTo(fitted.scale * 1.25, 9);
    await key('=');
    expect(viewOf(w).scale).toBeCloseTo(fitted.scale * 1.25 * 1.25, 9);
    await key('-');
    expect(viewOf(w).scale).toBeCloseTo(fitted.scale * 1.25, 9);
    await key('0');
    expect(viewOf(w).scale).toBe(1);
    const v = viewOf(w);
    await key('ArrowRight');
    expect(viewOf(w)).toEqual({ ...v, x: v.x - 48 });
    await key('ArrowDown');
    expect(viewOf(w)).toEqual({ ...v, x: v.x - 48, y: v.y - 48 });
    await key('ArrowLeft');
    await key('ArrowUp');
    expect(viewOf(w)).toEqual(v);
    await key('f');
    expect(viewOf(w)).toEqual(fitted);
    await key('+');
    await key('F');
    expect(viewOf(w)).toEqual(fitted);
  });
});

describe('the box picked and the step now', () => {
  it('a new selected box is panned into view at the zoom it is at', async () => {
    stillMotion();
    const w = await chartOf(LARGE);
    await pane(w).trigger('keydown', { key: '+' });
    const s = viewOf(w).scale;
    expect(s).toBe(1.25);
    expect(boxInPane(w, LARGE, 'far')).toBe(false);
    await w.setProps({ selected: 'far' });
    await flushPromises();
    expect(viewOf(w).scale).toBe(s);
    expect(boxInPane(w, LARGE, 'far')).toBe(true);
    // already in view: nothing moves
    const v = viewOf(w);
    await w.setProps({ selected: null, current: 'far' });
    await flushPromises();
    expect(viewOf(w)).toEqual(v);
  });

  it('the walk-through step now glides into view smoothly, keeping the zoom', async () => {
    const w = await chartOf(LARGE);
    await pane(w).trigger('wheel', { deltaY: 100, ctrlKey: true, clientX: 300, clientY: 300 });
    const s = viewOf(w).scale;
    await w.setProps({ current: 'far' });
    await vi.waitFor(() => expect(boxInPane(w, LARGE, 'far')).toBe(true), { timeout: 2000 });
    expect(viewOf(w).scale).toBe(s);
  });

  it('panIntoView moves only as far as needed and never zooms', () => {
    const v = { x: 16, y: 16, scale: 2 };
    expect(panIntoView(v, { x: 10, y: 10, w: 100, h: 50 }, PANE)).toEqual(v);
    const to = panIntoView(v, { x: 3000, y: 10, w: 200, h: 52 }, PANE);
    expect(to.scale).toBe(2);
    expect(to.y).toBe(16);
    expect(to.x + 3200 * 2).toBe(PANE.width - 24);
    expect(zoomAt(v, 100, 100, 99).scale).toBe(MAX_SCALE);
  });
});
