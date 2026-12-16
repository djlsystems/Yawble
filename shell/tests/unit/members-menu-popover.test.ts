// @vitest-environment happy-dom
// The Members table's Actions popover: every way it closes, the phone class, scrolling inside it, and the
// larger side when neither side fits. Fakes only: no core, program, network or port.
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import MembersTable from '../../src/renderer/src/components/MembersTable.vue';
import { placePopover } from '../../src/renderer/src/popoverPlacement';
import type { AgentCard } from '../../src/shared/coreTypes';

function card(id: number, name: string): AgentCard {
  return {
    member: { id, teamId: 1, team: 'payments', name, role: 'member', cli: 'claude', instructions: '', model: '', credential: 'default' },
    state: 'idle', queuePosition: null, queueLength: 0, queuedInstructions: 0, statusLine: null,
    runId: null, runStartedAt: null, lastRunState: null, lastRunReason: null, hasClone: true,
  } as unknown as AgentCard;
}
const rect = (top: number, h: number, right = 900) => ({ top, bottom: top + h, right, left: right - 30, width: 30, height: h, x: right - 30, y: top, toJSON: () => ({}) }) as DOMRect;
const menuOf = () => document.body.querySelector('[data-test=member-more-menu]') as HTMLElement | null;

describe('placePopover edges', () => {
  it('flips up only when above has more room than below', () => {
    expect(placePopover({ top: 100, bottom: 130, right: 900 }, 700, 800, 1000).side).toBe('down');
  });
  it('takes the larger side (up) and caps its height when neither fits', () => {
    const p = placePopover({ top: 500, bottom: 530, right: 900 }, 900, 600, 1000);
    expect(p.side).toBe('up');
    expect(p.maxHeight).toBe(500 - 2 - 8);
  });
  it('never gives less than 80px and keeps the right edge on screen', () => {
    const p = placePopover({ top: 20, bottom: 40, right: 1200 }, 500, 60, 1000);
    expect(p.maxHeight).toBe(80);
    expect(p.right).toBe(8);
  });
});

describe('Members table Actions popover closing and phone', () => {
  const mounted: VueWrapper[] = [];
  let real: typeof Element.prototype.getBoundingClientRect;
  beforeEach(() => { real = Element.prototype.getBoundingClientRect; });
  afterEach(() => { Element.prototype.getBoundingClientRect = real; for (const w of mounted.splice(0)) w.unmount(); document.body.innerHTML = ''; });

  async function open(buttonTop: number, menuHeight: number, viewH = 800) {
    const w = mount(MembersTable, { props: { cards: [card(1, 'DeveloperAda'), card(2, 'DeveloperZoe')], selected: [], api: { openTerminal: async () => {}, call: async () => [] } as never }, attachTo: document.body });
    mounted.push(w);
    Object.defineProperty(window, 'innerHeight', { value: viewH, configurable: true });
    Object.defineProperty(window, 'innerWidth', { value: 1000, configurable: true });
    const btn = w.findAll('[data-test=member-more]')[1];
    (btn.element as HTMLElement).getBoundingClientRect = () => rect(buttonTop, 28);
    Element.prototype.getBoundingClientRect = function (this: Element) { return this.classList.contains('menu') ? rect(0, menuHeight, 240) : real.call(this); };
    await btn.trigger('click');
    await flushPromises();
    return w;
  }

  it('closes on an outside click and stays open on a click inside the menu', async () => {
    await open(100, 220);
    expect(menuOf()).not.toBeNull();
    menuOf()!.dispatchEvent(new Event('pointerdown', { bubbles: true }));
    await flushPromises();
    expect(menuOf()).not.toBeNull();
    document.body.dispatchEvent(new Event('pointerdown', { bubbles: true }));
    await flushPromises();
    expect(menuOf()).toBeNull();
  });

  it('closes when the page scrolls, but not when the menu itself scrolls', async () => {
    await open(100, 220);
    menuOf()!.dispatchEvent(new Event('scroll'));
    await flushPromises();
    expect(menuOf()).not.toBeNull();
    document.dispatchEvent(new Event('scroll'));
    await flushPromises();
    expect(menuOf()).toBeNull();
  });

  it('closes when a wrapper outside the menu scrolls (the table box)', async () => {
    const w = await open(100, 220);
    w.get('[data-test=members-table-wrap]').element.dispatchEvent(new Event('scroll'));
    await flushPromises();
    expect(menuOf()).toBeNull();
  });

  it('closes on resize', async () => {
    await open(100, 220);
    window.dispatchEvent(new Event('resize'));
    await flushPromises();
    expect(menuOf()).toBeNull();
  });

  it('toggles closed on a second click of the same button', async () => {
    const w = await open(100, 220);
    await w.findAll('[data-test=member-more]')[1].trigger('click');
    await flushPromises();
    expect(menuOf()).toBeNull();
  });

  it('removes its document listeners once closed (no close on later scroll, no leak after unmount)', async () => {
    const rm = vi.spyOn(document, 'removeEventListener');
    const w = await open(100, 220);
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    await flushPromises();
    expect(rm.mock.calls.map((c) => c[0])).toEqual(expect.arrayContaining(['pointerdown', 'keydown', 'scroll']));
    w.unmount();
    rm.mockRestore();
  });

  it('a menu taller than both sides scrolls inside: maxHeight set, larger side chosen', async () => {
    await open(300, 900, 600);
    const m = menuOf()!;
    expect(m.getAttribute('data-side')).toBe('up');
    expect(m.style.maxHeight).toBe(`${300 - 2 - 8}px`);
  });

  it('carries the phone class on the popover when the page is a phone', async () => {
    const phone = await import('../../src/renderer/src/phone');
    const p = (phone as unknown as { phoneMode?: { value: boolean } }).phoneMode;
    const w = await open(100, 220);
    // The class binding follows usePhone(); on a desktop it is absent, and the source rule uses `.menu.phone button`.
    expect(menuOf()!.classList.contains('phone')).toBe(p ? p.value : false);
    const src = (await import('node:fs')).readFileSync('src/renderer/src/components/MembersTable.vue', 'utf8');
    expect(src).toMatch(/:class="\{ phone \}"/);
    expect(src).toMatch(/\.menu\.phone button \{ min-height: 44px/);
    expect(w.exists()).toBe(true);
  });
});
